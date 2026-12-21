using System;
using System.Threading;

namespace MROToolkit.Gpu;

/// <summary>
/// Process-wide safety boundary for every NVIDIA vendor path (NVAPI, NVML,
/// nvidia-smi and GPU overclock helpers). The default is deny: a stock build
/// must not load vendor DLLs or start nvidia-smi unless an operator explicitly
/// opts in for this process.
///
/// Opt in with either:
///   * environment variable MROTOOLKIT_ENABLE_NVIDIA=1 (takes precedence), or
///   * config key enable_nvidia_driver_stack = 1.
/// False/off/unset always means deny. The decision is cached for the process;
/// changing it requires a restart so code paths cannot race a mid-flight write.
/// </summary>
internal static class NvidiaRuntimePolicy
{
    internal const string EnvironmentVariable = "MROTOOLKIT_ENABLE_NVIDIA";
    internal const string ConfigKey = "enable_nvidia_driver_stack";

    private const int Unknown = -1;
    private const int Deny = 0;
    private const int Allow = 1;
    private static int _state = Unknown;

    internal static bool IsEnabled
    {
        get
        {
            int state = Volatile.Read(ref _state);
            if (state != Unknown) return state == Allow;
            state = Evaluate() ? Allow : Deny;
            return Interlocked.CompareExchange(ref _state, state, Unknown) == Unknown ? state == Allow : Volatile.Read(ref _state) == Allow;
        }
    }

    internal static string DisabledReason =>
        "NVIDIA 驱动栈已被安全策略禁用（默认）。不会调用 NVAPI/NVML/nvidia-smi；如确需启用，请设置 " + EnvironmentVariable + "=1 或配置 " + ConfigKey + "=1 后重启。";

    /// <summary>Pure opt-in parser used by policy and tests.</summary>
    internal static bool IsOptedIn(string? environmentValue, int configValue)
    {
        if (!string.IsNullOrWhiteSpace(environmentValue))
        {
            string v = environmentValue.Trim();
            if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            // An explicit false/off value wins over a config opt-in.
            return false;
        }
        return configValue == 1;
    }

    private static bool Evaluate()
    {
        string? env = null;
        try { env = Environment.GetEnvironmentVariable(EnvironmentVariable); } catch { }
        if (!string.IsNullOrWhiteSpace(env)) return IsOptedIn(env, 0);
        int config = 0;
        try { config = AppConfig.Get(ConfigKey, 0); } catch { }
        return IsOptedIn(null, config);
    }

    /// <summary>Test hook; pass null to discard the cached decision.</summary>
    internal static void SetForTests(bool? enabled) => Volatile.Write(ref _state, enabled.HasValue ? (enabled.Value ? Allow : Deny) : Unknown);
}
