#nullable enable
using System;
using MROToolkit.Gpu;
using MROToolkit.Gpu.NVidia;
using Xunit;

namespace MROToolkit.Tests;

/// <summary>
/// Regression for the whole-app safety boundary: unless the operator explicitly
/// opts in, every NVIDIA vendor entry point must fail closed without calling
/// NVAPI/NVML/nvidia-smi. These tests use the default-deny branch only and do
/// not touch real hardware.
/// </summary>
public class NvidiaRuntimePolicyTests
{
    [Theory]
    [InlineData(null, 0, false)]
    [InlineData(null, 1, true)]
    [InlineData("", 0, false)]
    [InlineData("0", 1, false)]
    [InlineData("false", 1, false)]
    [InlineData("off", 1, false)]
    [InlineData("1", 0, true)]
    [InlineData("true", 0, true)]
    [InlineData(" ON ", 0, true)]
    [InlineData("yes", 0, true)]
    public void OptInRequiresExplicitTruthyValue(string? env, int config, bool expected)
    {
        Assert.Equal(expected, NvidiaRuntimePolicy.IsOptedIn(env, config));
    }

    [Fact]
    public void ExplicitDenyOverridesConfigAndCanBeRestored()
    {
        string? previous = Environment.GetEnvironmentVariable(NvidiaRuntimePolicy.EnvironmentVariable);
        Environment.SetEnvironmentVariable(NvidiaRuntimePolicy.EnvironmentVariable, "0");
        NvidiaRuntimePolicy.SetForTests(null);
        try
        {
            // 本机可能为了使用显卡调校而把配置 opt-in 设为 1；环境变量 "0" 必须优先并覆盖它。
            Assert.False(NvidiaRuntimePolicy.IsEnabled);
            NvidiaRuntimePolicy.SetForTests(true);
            Assert.True(NvidiaRuntimePolicy.IsEnabled);
        }
        finally
        {
            NvidiaRuntimePolicy.SetForTests(null);
            Environment.SetEnvironmentVariable(NvidiaRuntimePolicy.EnvironmentVariable, previous);
            NvidiaRuntimePolicy.SetForTests(null);
        }
        Assert.Equal(previous is null ? null : previous, Environment.GetEnvironmentVariable(NvidiaRuntimePolicy.EnvironmentVariable));
    }

    [Fact]
    public void PowerLimitWritesRemainDeniedWhenPolicyDenies()
    {
        NvidiaRuntimePolicy.SetForTests(false);
        try
        {
            // Read-only telemetry is intentionally allowed (needed to label RTX readings correctly);
            // GPU power-limit changes and all other write/control surfaces stay denied by default.
            Assert.False(NvmlHelper.TrySetPowerLimitWatts(120, out int applied));
            Assert.Equal(0, applied);
        }
        finally
        {
            NvidiaRuntimePolicy.SetForTests(null);
        }
    }

    [Fact]
    public void NvapiPStatesEntriesFailBeforeOpeningDriverWhenPolicyDenies()
    {
        NvidiaRuntimePolicy.SetForTests(false);
        try
        {
            Assert.False(NvapiPStates.TryGetP0Offsets(out int core, out int mem));
            Assert.Equal(0, core);
            Assert.Equal(0, mem);
            Assert.Contains("安全策略", NvapiPStates.LastError);

            Assert.False(NvapiPStates.TryGetP0OffsetRange(out int coreMin, out int coreMax, out int memMin, out int memMax));
            Assert.Equal(0, coreMin);
            Assert.Equal(0, coreMax);
            Assert.Equal(0, memMin);
            Assert.Equal(0, memMax);
            Assert.Contains("安全策略", NvapiPStates.LastError);

            Assert.False(NvapiPStates.TrySetP0Offsets(50, 0, out int appliedCore, out int appliedMem));
            Assert.Equal(0, appliedCore);
            Assert.Equal(0, appliedMem);
            Assert.Contains("安全策略", NvapiPStates.LastError);
        }
        finally
        {
            NvidiaRuntimePolicy.SetForTests(null);
        }
    }

    [Fact]
    public void NvidiaGpuControlIsInertWhenPolicyDenies()
    {
        NvidiaRuntimePolicy.SetForTests(false);
        try
        {
            using var control = new NvidiaGpuControl(() => true);
            Assert.False(control.IsValid);
            Assert.False(control.IsNvidia);
            Assert.False(control.IsAvailable);
            Assert.False(control.Refresh());
            Assert.Null(control.ReadCurrentTemperature());
            Assert.Null(control.GetCurrentTemperature());
            Assert.Null(control.GetGpuUse());
            Assert.Null(control.GetGpuPower());
            Assert.Null(control.GetVramInfo());
            Assert.Equal(-1, control.GetMaxGPUCLock());
            Assert.Equal(-1, control.SetMaxGPUClock(1900));
            Assert.False(control.SetCoreOffset(50));
            Assert.False(control.SetMemoryOffset(0));
            Assert.Equal(-1, control.SetClocks(50, 0));
            control.KillGPUApps(); // must be a no-op, not touch active app list

            Assert.Null(NvidiaGpuControl.TryCreateOverclockControl(() => true));
            Assert.False(NvidiaGpuControl.TryGetActiveDgpuApplications(out var apps));
            Assert.Empty(apps);
        }
        finally
        {
            NvidiaRuntimePolicy.SetForTests(null);
        }
    }
}