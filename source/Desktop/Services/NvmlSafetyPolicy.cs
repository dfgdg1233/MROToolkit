using System;
using Microsoft.Win32;
using MROToolkit;
using MROToolkit.Gpu;

namespace MROToolkit.Desktop.Services;

/// <summary>
/// 已知会让 NVML 原生调用 0xc0000005 的机型：在 WPF 进程内永久停用 NVML，
/// GPU 温度/占用率/频率走 GCU，功耗/显存频率走 nvidia-smi 子进程。
/// </summary>
internal static class NvmlSafetyPolicy
{
    internal static void Apply()
    {
        if (!NvidiaRuntimePolicy.IsEnabled)
        {
            // 安全优先：整机所有 NVIDIA 厂商入口默认关闭，主程序不再加载 NVAPI/NVML。
            // 这是进程级门控；只有显式 opt-in 后才允许上方各边界的真实调用。
            NvmlHelper.DisableNativeForProcess(NvidiaRuntimePolicy.DisabledReason);
            Logger.WriteLine("NVIDIA 运行策略：" + NvidiaRuntimePolicy.DisabledReason);
            return;
        }
        Logger.WriteLine("NVIDIA 运行策略：已显式 opt-in；GPU 遥测/调校入口恢复可用。");
    }

    private static string ReadBiosValue(string name)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return key?.GetValue(name) as string ?? "";
    }
}
