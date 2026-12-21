#nullable enable
using System;
using System.Threading;
using MROToolkit.Hardware;
using Xunit;

namespace MROToolkit.Tests;

public class IsolatedThermalZoneSamplerTests
{
    [Fact]
    public void CompletedSampleIsPublishedAsynchronously()
    {
        using var sampler = new IsolatedThermalZoneSampler(() => 42, 500);
        Assert.Equal(0, sampler.RequestSample());
        int value = 0;
        var deadline = Environment.TickCount64 + 2000;
        while (value == 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
            value = sampler.RequestSample();
        }
        Assert.Equal(42, value);
        Assert.False(sampler.IsQuarantined);
    }

    [Fact]
    public void BlockingSampleIsAbandonedQuarantinedAndNeverRetried()
    {
        using var gate = new ManualResetEventSlim(false);
        int calls = 0;
        using var sampler = new IsolatedThermalZoneSampler(() =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(5000);
            return 55;
        }, 40);
        Assert.Equal(0, sampler.RequestSample()); // starts the only worker
        Assert.Equal(0, sampler.RequestSample()); // still in flight, caller returns immediately
        Thread.Sleep(120);
        Assert.Equal(0, sampler.RequestSample()); // sees timeout, quarantines, never waits
        Assert.True(sampler.IsQuarantined);
        gate.Set();
        Thread.Sleep(80);
        Assert.Equal(0, sampler.RequestSample());
        Assert.Equal(1, Volatile.Read(ref calls));
    }
}
