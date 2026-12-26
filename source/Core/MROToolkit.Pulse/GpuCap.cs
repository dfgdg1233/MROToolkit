#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MROToolkit.Gpu.NVidia;

namespace MROToolkit.Pulse;

internal sealed record GpuCap(string Device, int[] Steps)
{
    private static readonly string PresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MROToolkit-Pulse", "gpu-caps.json");

    private static string Query(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 NVIDIA 管理工具");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(6000))
        {
            process.Kill();
            throw new TimeoutException("NVIDIA 响应超时，状态未知");
        }
        string result = output.GetAwaiter().GetResult().Trim();
        string error = errors.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"NVIDIA ({process.ExitCode}) {result} {error}");
        return result;
    }

    internal static Guid ParseDevice(string device)
    {
        if (device.Length != 40 || !device.StartsWith("GPU-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(device.AsSpan(4), "D", out var uuid) || uuid == Guid.Empty)
            throw new InvalidOperationException("仅支持单张具有有效 UUID 的 NVIDIA 显卡");
        return uuid;
    }

    private static string SingleDevice()
    {
        string device = Query("--query-gpu=uuid", "--format=csv,noheader");
        ParseDevice(device);
        return device;
    }

    internal static int[] ParseSteps(string clocks, int minimum)
    {
        // alpha9 将低于最小值或达到 3000 MHz 的请求解释为解除限制。
        var steps = clocks.Split('\n')
            .Select(line => int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mhz) ? mhz : 0)
            .Where(mhz => mhz > 0 && mhz >= minimum && mhz < NvidiaGpuControl.MaxClockLimit)
            .Distinct().Order().ToArray();
        if (steps.Length < 2)
            throw new InvalidOperationException("未取得可用的 GPU 频点");
        return steps;
    }

    private static int[] SupportedSteps(string device) => ParseSteps(
        Query("-i", device, "--query-supported-clocks=gr", "--format=csv,noheader,nounits"), NvidiaGpuControl.MinClockLimit);

    internal static GpuCap Probe()
    {
        string device = SingleDevice();
        using var gpu = new NvidiaGpuControl();
        if (!gpu.IsValid || !gpu.IsNvidia)
            throw new InvalidOperationException("MRT 未识别到 NVIDIA 独显");
        return new(device, SupportedSteps(device));
    }

    internal int Validate(int mhz) => Steps.Contains(mhz) ? mhz : throw new ArgumentException("请选择驱动支持的频点");

    private static Dictionary<string, int> Presets(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? new()
        : new();

    internal int? Load(string id, string? path = null) =>
        Presets(path ?? PresetPath).TryGetValue(Device + "/" + id, out int mhz) && Steps.Contains(mhz) ? mhz : null;

    internal void Save(string id, int mhz, string? path = null)
    {
        Validate(mhz);
        path ??= PresetPath;
        var values = Presets(path);
        values[Device + "/" + id] = mhz;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(values));
        File.Move(path + ".tmp", path, true);
    }

    internal static void Guard(Frame? before, Frame? now, bool reset)
    {
        if (before is not { Ready: true } || now is not { Ready: true, Active: { } active } ||
            !before.Same(now) || (!reset && !active.IsCustom))
            throw new InvalidOperationException("档位、连接或参数已变化，请重新核对");
    }

    internal Receipt Apply(int? mhz, Action check)
    {
        if (mhz.HasValue)
            Validate(mhz.Value);
        using var gpu = new NvidiaGpuControl();
        if (!gpu.IsValid || !gpu.IsNvidia)
            throw new InvalidOperationException("MRT 独显不可用");
        if (gpu.WritesRequireElevation)
            throw new InvalidOperationException("请以管理员身份启动 MROToolkit");
        if (!string.Equals(SingleDevice(), Device, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("显卡已变化，请重新检测");
        if (mhz.HasValue && !SupportedSteps(Device).Contains(mhz.Value))
            throw new InvalidOperationException("驱动支持的频点已变化，请重新检测");

        // alpha9 的 SetMaxGPUClock 由 PowerShell 广播且不检查退出码；用同一命令明确指定已复核的 UUID。
        // GetMaxGPUCLock 读取的是电压锁字段，不能据此判定实际上限。
        check();
        if (mhz is int target)
        {
            string detail = Query("-i", Device, "-lgc", FormattableString.Invariant($"0,{target}"));
            return new Receipt($"已请求上限 {target} MHz · 待负载验证", detail, CheckState.Pending) { RequestedMHz = target };
        }
        string reset = Query("-i", Device, "-rgc");
        return new("已请求恢复默认 · 实际上限未确认", reset, CheckState.Pending);
    }
}
