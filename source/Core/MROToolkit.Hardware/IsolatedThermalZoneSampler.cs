using System;
using System.Threading;

namespace MROToolkit.Hardware;

/// <summary>
/// Runs a potentially blocking PDH thermal-zone sample on one dedicated
/// background thread. The UI/sampling-pump thread only reads the last
/// completed value and never waits on PDH.
///
/// If a request does not complete within the timeout the source is quarantined
/// permanently for this process. The stuck background thread is abandoned
/// (it has no shared state with the pump); no further PDH requests are made.
/// This was added after a live managed-stack capture showed the sampling pump
/// blocked inside ThermalZoneSampler.Sample (PDH thermal-zone WMI call).
/// </summary>
internal sealed class IsolatedThermalZoneSampler : IDisposable
{
    private readonly Func<int> _sample;
    private readonly int _timeoutMs;
    private readonly object _startLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _worker;
    private int _busy;
    private int _quarantined;
    private int _requested;
    private int _lastCelsius;
    private long _requestStartedTick;
    private int _disposed;

    internal IsolatedThermalZoneSampler(Func<int> sample, int timeoutMs = 8000)
    {
        _sample = sample ?? throw new ArgumentNullException(nameof(sample));
        _timeoutMs = Math.Max(1, timeoutMs);
    }

    internal bool IsQuarantined => Volatile.Read(ref _quarantined) != 0;

    internal int RequestSample()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _quarantined) != 0)
            return 0;

        long now = Environment.TickCount64;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            Interlocked.Exchange(ref _requestStartedTick, now);
            Interlocked.Exchange(ref _requested, 1);
            EnsureWorker();
            _wake.Set();
            return Volatile.Read(ref _lastCelsius);
        }

        long started = Interlocked.Read(ref _requestStartedTick);
        if (started != 0 && now - started >= _timeoutMs && Interlocked.Exchange(ref _quarantined, 1) == 0)
        {
            Volatile.Write(ref _lastCelsius, 0);
            Logger.WriteError("[cpu-temp] ThermalZoneSampler (PDH) 超过 " + _timeoutMs + " ms 未返回 ⇒ 已隔离该温度源；主采样泵继续，频率不再因它冻结");
        }
        return Volatile.Read(ref _quarantined) != 0 ? 0 : Volatile.Read(ref _lastCelsius);
    }

    private void EnsureWorker()
    {
        if (_worker != null) return;
        lock (_startLock)
        {
            if (_worker != null) return;
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "MRO.ThermalZoneSampler"
            };
            _worker = thread;
            thread.Start();
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            _wake.WaitOne();
            if (Volatile.Read(ref _disposed) != 0) return;
            int celsius = 0;
            try
            {
                if (Volatile.Read(ref _requested) != 0)
                {
                    Interlocked.Exchange(ref _requested, 0);
                    celsius = _sample();
                }
            }
            catch (Exception ex)
            {
                Logger.WriteLineThrottled("thermal-zone-worker", "[cpu-temp] ThermalZoneSampler 后台调用异常: " + ex.Message, 30000);
            }
            finally
            {
                if (Volatile.Read(ref _quarantined) == 0)
                    Volatile.Write(ref _lastCelsius, celsius);
                Interlocked.Exchange(ref _requestStartedTick, 0L);
                Interlocked.Exchange(ref _busy, 0);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _wake.Set(); } catch { }
        _wake.Dispose();
    }
}
