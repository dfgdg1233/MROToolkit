using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;

namespace MROToolkit.Plugins;

/// <summary>OEM/EC performance base, matching the firmware operating mode index.</summary>
public enum PluginOemBase
{
    Office = 0,
    Gaming = 1,
    Turbo = 2,
    Custom = 3,
}

public sealed record PluginModeInfo(string Id, string Name, int OemBase, bool IsCustom, bool IsBuiltIn);

public sealed record PluginSensorData(
    bool HardwareAvailable,
    int CpuTempC,
    int GpuTempC,
    int CpuFanRpm,
    int GpuFanRpm,
    int CpuUsagePercent,
    int GpuUsagePercent,
    int CpuFanDutyPercent,
    int GpuFanDutyPercent,
    int CpuFrequencyMhz,
    int GpuCoreFrequencyMhz,
    double? CpuPowerWatts,
    double? GpuPowerWatts,
    int? GpuMemoryClockMhz,
    int RamUsagePercent,
    int RamUsedMb);

/// <summary>Hardware tuning request forwarded through MROToolkit's own PawnIO/SMU, CPU-tuning and NVAPI channels.</summary>
public sealed record PluginTuningRequest(
    int? StapmW,
    int? FastW,
    int? SlowW,
    int? TctlC,
    int? CoAll,
    int? GpuMaxClk,
    int? GpuOffset);

/// <summary>Live hardware tuning state as seen by MROToolkit (PawnIO/RyzenSMU, CPU tuning, NVAPI).</summary>
public sealed record PluginTuningState(
    bool CpuAvailable,
    string CpuDetail,
    double StapmLimit,
    double FastLimit,
    double SlowLimit,
    double TctlLimit,
    bool CoAvailable,
    int CoAll,
    bool GpuOffsetAvailable,
    int GpuOffset,
    int GpuOffsetMinimum,
    int GpuOffsetMaximum,
    bool GpuClockLockAvailable,
    int GpuMaxClock,
    string GpuDetail);

public sealed record PluginTuningResult(bool Success, string Detail, PluginTuningState? State);

public interface IPluginHost
{
    string DataDirectory { get; }
    string HostVersion { get; }
    int ActiveOemBase { get; }
    string ActiveModeId { get; }
    string ActiveModeName { get; }
    IReadOnlyList<PluginModeInfo> Modes { get; }
    event Action? ModeChanged;
    event Action? TuningChanged;
    Task<bool> SwitchOemBaseAsync(int oemBase, string reason);
    PluginSensorData ReadSensors();
    PluginTuningState ReadTuning();
    PluginTuningResult ApplyTuning(string reason, PluginTuningRequest request);
    PluginTuningResult ResetTuning(string reason);
    void Log(string message);
}

public interface IPlugin
{
    string Id { get; }
    string Name { get; }
    string NavTitle { get; }
    void Initialize(IPluginHost host);
    FrameworkElement CreateView();
    void Shutdown();
}
