using System;
using Microsoft.Win32;
using MROToolkit;
using MROToolkit.Gpu;

namespace MROToolkit.Desktop.Services;

/// <summary>
/// NVIDIA 写/控制路径默认拒绝；只读遥测仍通过带超时的 nvidia-smi 子进程工作，
/// 不恢复任何 NVAPI 写入或 GPU 调校能力。
/// </summary>
internal static class NvmlSafetyPolicy
{
    internal static void Apply()
    {
        if (!NvidiaRuntimePolicy.IsEnabled)
        {
            // 只拒绝写/控制路径；只读遥测保留，否则 GPU 监控会把核显数据误标成 RTX。
            Logger.WriteLine("NVIDIA 运行策略：写入/控制路径默认拒绝（需显式 opt-in）；允许受控只读遥测。");
            return;
        }
        Logger.WriteLine("NVIDIA 运行策略：已显式 opt-in；GPU 写入/控制入口恢复可用。");
    }

    private static string ReadBiosValue(string name)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return key?.GetValue(name) as string ?? "";
    }
}