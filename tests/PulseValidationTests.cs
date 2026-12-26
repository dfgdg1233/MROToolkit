#nullable enable
using System;
using System.IO;
using System.Threading;
using MROToolkit.Mode;
using MROToolkit.Pulse;
using Xunit;

namespace MROToolkit.Tests;

public sealed class PulseValidationTests
{
    private const string Device = "GPU-01234567-89ab-cdef-0123-456789abcdef";
    private const int Target = 1500;

    [Fact]
    public void OldGcuReportCannotConfirmWritesAndMissingValuesStayPending()
    {
        var saved = PerfModeSettings.Default with { Pl1 = 42, Pl2 = 44, Pl4 = 44, TccOn = true, TccTarget = 90 };
        var report = new GcuReport(7, 1, 42, 45, null, 90);
        Assert.All(report.Compare(saved, 7), c => Assert.Equal(CheckState.Pending, c.State));
        var current = report.Compare(saved, 6);
        Assert.Equal(CheckState.Match, current[0].State);
        Assert.Equal(CheckState.Failed, current[1].State);
        Assert.Equal(CheckState.Pending, current[2].State);
        Assert.Equal(CheckState.Match, current[3].State);
    }

    [Fact]
    public void CpuChangesPreserveTgpAndRejectInvalidRangesOrReconnections()
    {
        var saved = PerfModeSettings.Default with { Pl1 = 42, Pl2 = 44, Pl4 = 44, GpuTgp = 80 };
        var mode = new PerfModeDefinition("custom1", PerfModeKind.Custom, null, saved);
        var frame = new Frame(mode.Id, "GCU", true, [mode], [new("p1", "SPL", 42, 10, 60, true),
            new("tgp", "TGP", 80, 0, 100, false)], new(50, 40, 0, 0, 0, 0, 0, 0, 0, 0, null, null, 0, 0));
        Assert.Equal(saved with { Pl1 = 40 }, Channel.Edit(saved, frame, new() { ["p1"] = 40 }));
        Assert.Throws<ArgumentException>(() => Channel.Edit(saved, frame, new() { ["tgp"] = 75 }));
        Assert.Throws<ArgumentException>(() => Channel.Edit(saved, frame, new() { ["p1"] = 45 }));
        Assert.Throws<ArgumentException>(() => Channel.Edit(saved, frame, new() { ["p1"] = 9 }));
        Assert.Throws<InvalidOperationException>(() => GpuCap.Guard(frame, frame with { Generation = 1 }, false));
    }

    [Fact]
    public void ExactlyTwentyHighLoadSamplesWithHalfAtTargetPass()
    {
        var data = new GpuValidation(Target);
        data.Add(1999, Target + 1, 100);
        for (int i = 0; i < 20; i++)
            data.Add(2000 + i * 150, i < 10 ? Target : Target - 15, 80);
        data.Add(9000, Target + 1, 100);
        Assert.Equal(CheckState.Match, data.Result().State);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(19, 19)]
    [InlineData(20, 9)]
    [InlineData(21, 10)]
    public void InsufficientLoadOrTooFewHitsRemainPending(int high, int hits)
    {
        var data = new GpuValidation(Target);
        for (int i = 0; i < high; i++)
            data.Add(2000 + i * 150, i < hits ? Target : Target - 15, 100);
        data.Add(8999, Target, 79);
        Assert.Equal(CheckState.Pending, data.Result().State);
    }

    [Theory]
    [InlineData(2000, 0)]
    [InlineData(8999, 20)]
    public void EvenOneLowLoadOvershootFailsRegardlessOfHitCount(int time, int hits)
    {
        var data = new GpuValidation(Target);
        for (int i = 0; i < hits; i++)
            data.Add(2000 + i * 150, Target, 100);
        data.Add(time, Target + 1, 0);
        Assert.Equal(CheckState.Failed, data.Result().State);
    }

    [Theory]
    [InlineData(0, 80)]
    [InlineData(-1, 80)]
    [InlineData(Target, -1)]
    [InlineData(Target, 101)]
    public void InvalidTelemetryAbortsEvenDuringWarmup(int mhz, int use)
    {
        var data = new GpuValidation(Target);
        Assert.Throws<InvalidOperationException>(() => data.Add(0, mhz, use));
    }

    [Fact]
    public void TemperatureLimitsDifferAtStartupAndDuringLoad()
    {
        GpuValidation.CheckTemperature(73, 0, true);
        GpuValidation.CheckTemperature(81, 0, false);
        Assert.Throws<InvalidOperationException>(() => GpuValidation.CheckTemperature(74, 0, true));
        Assert.Throws<InvalidOperationException>(() => GpuValidation.CheckTemperature(82, 0, false));
        Assert.Throws<InvalidOperationException>(() => GpuValidation.CheckTemperature(0, 0, false));
        Assert.Throws<InvalidOperationException>(() => GpuValidation.CheckTemperature(60, 0x20, false));
        Assert.Throws<InvalidOperationException>(() => GpuValidation.CheckTemperature(60, 0x40, false));
    }

    [Fact]
    public void CancellationPrecedesDriverInitialization()
    {
        Assert.Throws<OperationCanceledException>(() =>
            GpuValidation.Run(Device, Target, new CancellationToken(true), _ => { }));
    }

    [Fact]
    public void DeviceMustBeOneCompleteNvidiaUuid()
    {
        Assert.Equal(Guid.Parse(Device[4..]), GpuCap.ParseDevice(Device));
        Assert.Throws<InvalidOperationException>(() => GpuCap.ParseDevice(Device + "\r\n" + Device));
        Assert.Throws<InvalidOperationException>(() => GpuCap.ParseDevice("GPU-" + Guid.Empty));
        Assert.Throws<InvalidOperationException>(() => GpuCap.ParseDevice(Device[..^1]));
        Assert.Throws<InvalidOperationException>(() => GpuCap.ParseDevice("MIG-" + Device[4..]));
    }

    [Fact]
    public void OnlyDistinctSupportedClockStepsBelowResetThresholdAreSelectable()
    {
        int[] steps = GpuCap.ParseSteps("3001\r\n3000\r\n2999\r\n400\r\n399\r\n400\r\nN/A", 400);
        Assert.Equal(new[] { 400, 2999 }, steps);
        Assert.Throws<InvalidOperationException>(() => GpuCap.ParseSteps("400\n400\n3000", 400));
        Assert.Throws<ArgumentException>(() => new GpuCap(Device, steps).Validate(401));
    }

    [Fact]
    public void PresetsRespectDeviceProfileAndCurrentSupportedSteps()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "gpu-caps.json");
            var cap = new GpuCap(Device, [Target, 1515]);
            cap.Save("custom1", Target, path);
            cap.Save("custom2", 1515, path);
            Assert.Throws<ArgumentException>(() => cap.Save("custom1", 3000, path));
            Assert.Equal(Target, cap.Load("custom1", path));
            Assert.Equal(1515, cap.Load("custom2", path));
            Assert.Null(cap.Load("custom3", path));
            Assert.Null(new GpuCap(Device[..^1] + "0", cap.Steps).Load("custom1", path));
            Assert.Null(new GpuCap(Device, [1515, 1530]).Load("custom1", path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
