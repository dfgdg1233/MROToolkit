#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MROToolkit.Gpu.NVidia;

namespace MROToolkit.Pulse;

internal sealed class GpuValidation(int target)
{
    private const int WarmupMs = 2000;
    private const int DurationMs = 9000;
    private int samples, high, hits, peak;

    internal void Add(long ms, int mhz, int use)
    {
        if (mhz <= 0 || use is < 0 or > 100)
            throw new InvalidOperationException("GPU 采样异常");
        if (ms < WarmupMs || ms >= DurationMs)
            return;
        samples++;
        peak = Math.Max(peak, mhz);
        if (use < 80)
            return;
        high++;
        if (mhz == target)
            hits++;
    }

    internal LimitCheck Result()
    {
        string detail = $"目标 {target} MHz · 峰值 {(samples == 0 ? "—" : peak.ToString())} MHz · 高负载 {high}/{samples} 次";
        if (peak > target)
            return new("实测超出上限 · " + detail, CheckState.Failed);
        if (high < 20)
            return new("负载不足，待核实 · " + detail, CheckState.Pending);
        if (hits * 2 < high)
            return new("未稳定达到目标，待核实 · " + detail, CheckState.Pending);
        return new("本次负载验证通过 · " + detail, CheckState.Match);
    }

    // Core 的程序集默认搜索范围还包含应用目录；驱动 DLL 仅从 System32 加载。
    private const string Cuda = "nvcuda.dll", Nvml = "nvml.dll";
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlInit_v2();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlShutdown();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetHandleByUUID(string uuid, out IntPtr dev);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint temp);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out ulong rates);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr dev, out ulong reasons);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuInit(int flags);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuDeviceGet(out int dev, int ordinal);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuDeviceGetUuid([Out] byte[] uuid, int dev);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuCtxCreate_v2(out IntPtr ctx, uint flags, int dev);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuCtxDestroy_v2(IntPtr ctx);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuModuleLoadData(out IntPtr module, byte[] data);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuModuleGetFunction(out IntPtr fn, IntPtr module, string name);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuMemAlloc_v2(out ulong ptr, ulong size);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuLaunchKernel(IntPtr fn, uint x, uint y, uint z, uint a, uint b, uint c,
        uint sm, IntPtr stream, IntPtr args, IntPtr extra);
    [DllImport(Cuda), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuCtxSynchronize();

    private static void Check(int rc, [CallerArgumentExpression(nameof(rc))] string call = "")
    {
        if (rc != 0)
            throw new InvalidOperationException($"{call.Split('(')[0]} 返回 {rc}");
    }

    internal static void CheckTemperature(uint temp, ulong reasons, bool starting)
    {
        // NVML 的软件、硬件热降频位分别为 0x20、0x40。
        if (temp is 0 or >= 82 || (reasons & 0x60) != 0)
            throw new InvalidOperationException("GPU 温度异常或触发热保护");
        if (starting && temp >= 74)
            throw new InvalidOperationException("请等待 GPU 降至 74 °C 以下");
    }

    private static (int MHz, int Use, uint Temp) Read(IntPtr gpu, bool starting = false)
    {
        if (SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online)
            throw new InvalidOperationException("请连接交流电源");
        Check(nvmlDeviceGetTemperature(gpu, 0, out var temp));
        Check(nvmlDeviceGetCurrentClocksThrottleReasons(gpu, out var reasons));
        CheckTemperature(temp, reasons, starting);
        Check(nvmlDeviceGetUtilizationRates(gpu, out var rates));
        Check(nvmlDeviceGetClockInfo(gpu, 0, out var mhz));
        // nvmlUtilization_t 在 x64 上由 GPU、显存两个连续的 uint 组成。
        return ((int)mhz, (int)rates, temp);
    }

    internal static LimitCheck Run(string device, int target, CancellationToken token, Action<string> progress)
    {
        token.ThrowIfCancellationRequested();
        Guid expected = GpuCap.ParseDevice(device);
        if (target is <= 0 or >= NvidiaGpuControl.MaxClockLimit)
            throw new ArgumentOutOfRangeException(nameof(target));
        Check(nvmlInit_v2());
        try
        {
            Check(nvmlDeviceGetCount_v2(out var count));
            if (count != 1)
                throw new InvalidOperationException("仅支持单张 NVIDIA 显卡");
            Check(nvmlDeviceGetHandleByUUID(device, out var gpu));
            Read(gpu, starting: true);
            token.ThrowIfCancellationRequested();
            Check(cuInit(0));
            Check(cuDeviceGet(out var dev, 0));
            var id = new byte[16];
            Check(cuDeviceGetUuid(id, dev));
            if (new Guid(id, bigEndian: true) != expected)
                throw new InvalidOperationException("显卡已变化，请重新检测");

            // 专用上下文销毁时一起释放模块和显存，不重置应用的其他 CUDA 上下文。
            token.ThrowIfCancellationRequested();
            Check(cuCtxCreate_v2(out var ctx, 0, dev));
            try
            {
                Check(cuModuleLoadData(out var module, Encoding.ASCII.GetBytes(Kernel + "\0")));
                Check(cuModuleGetFunction(out var fn, module, "pulse"));
                Check(cuMemAlloc_v2(out var ptr, 1024 * 256 * 4));
                return new GpuValidation(target).Sample(gpu, fn, ptr, token, progress);
            }
            finally
            {
                cuCtxDestroy_v2(ctx);
            }
        }
        finally
        {
            nvmlShutdown();
        }
    }

    private unsafe LimitCheck Sample(IntPtr gpu, IntPtr fn, ulong ptr, CancellationToken token, Action<string> progress)
    {
        // CUDA kernelParams 是各实参地址组成的数组，此内核只有一个显存指针实参。
        ulong* destination = &ptr;
        var sw = Stopwatch.StartNew();
        long next = 0;
        while (sw.ElapsedMilliseconds < DurationMs)
        {
            token.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds >= next)
            {
                var v = Read(gpu, starting: next == 0);
                long ms = sw.ElapsedMilliseconds;
                Add(ms, v.MHz, v.Use);
                progress($"{(ms < WarmupMs ? "预热" : "采样")} {ms / 1000.0:F1}/9 秒 · {v.MHz} MHz · GPU {v.Use}% · {v.Temp} °C");
                next = ms + 150;
                token.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds >= DurationMs)
                    break;
            }
            Check(cuLaunchKernel(fn, 1024, 1, 1, 256, 1, 1, 0, IntPtr.Zero, (IntPtr)(&destination), IntPtr.Zero));
            Check(cuCtxSynchronize());
        }
        token.ThrowIfCancellationRequested();
        return Result();
    }

    private static readonly string Kernel = @".version 7.0
.target sm_75
.address_size 64
.visible .entry pulse(.param .u64 dest){
.reg .pred p;
.reg .u32 i,n,t;
.reg .u64 base,off;
.reg .f32 a,b,c,d;
ld.param.u64 base,[dest];
mov.u32 i,%ctaid.x;
mov.u32 t,%tid.x;
mad.lo.u32 i,i,256,t;
mul.wide.u32 off,i,4;
add.u64 base,base,off;
cvt.rn.f32.u32 a,i;
mov.f32 b,0f3f800000;
mov.f32 c,0f3f000000;
mov.f32 d,0f3f400000;
mov.u32 n,256;
loop:
" + string.Concat(Enumerable.Repeat(@"fma.rn.f32 a,a,0f3f7fffe0,b;
fma.rn.f32 b,b,0f3f7fffc0,c;
fma.rn.f32 c,c,0f3f7fffa0,d;
fma.rn.f32 d,d,0f3f7fff80,0f3a800000;
", 16)) + @"sub.u32 n,n,1;
setp.ne.u32 p,n,0;
@p bra loop;
st.global.f32 [base],a;
ret;
}";
}
