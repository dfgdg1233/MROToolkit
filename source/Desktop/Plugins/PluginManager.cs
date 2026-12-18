using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MROToolkit.Contracts;
using MROToolkit.Desktop;
using MROToolkit.Desktop.Services;
using MROToolkit.Gpu.NVidia;
using MROToolkit.Hardware;
using MROToolkit.Mode;
using PawnIO;

namespace MROToolkit.Plugins;

/// <summary>Discovers, initializes, and hosts third-party MROToolkit plugins.</summary>
public static class PluginManager
{
    private sealed class Entry
    {
        public required IPlugin Plugin { get; init; }
        public required PluginHost Host { get; init; }
        public bool ViewCreated { get; set; }
    }

    private static readonly List<Entry> _entries = new();
    private static readonly List<string> _probeDirectories = new();
    private static readonly object _gate = new();
    private static bool _initialized;
    private static bool _resolverRegistered;

    public static event Action? PluginsLoaded;

    public static IReadOnlyList<IPlugin> Plugins
    {
        get
        {
            lock (_gate)
            {
                return _entries.Select(e => e.Plugin).ToList();
            }
        }
    }

    public static void Initialize(OriginalStyleWindow owner)
    {
        lock (_gate)
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
        }

        if (!_resolverRegistered)
        {
            AssemblyLoadContext.Default.Resolving += ResolvePluginDependency;
            _resolverRegistered = true;
        }

        string pluginRoot = Path.Combine(AppContext.BaseDirectory, "Plugins");
        Logger.WriteLine("[plugin] 插件目录：" + pluginRoot);
        if (!Directory.Exists(pluginRoot))
        {
            return;
        }

        foreach (string directory in Directory.GetDirectories(pluginRoot))
        {
            try
            {
                LoadFromDirectory(owner, directory);
            }
            catch (Exception ex)
            {
                Logger.WriteLine("[plugin] 加载插件目录失败 " + directory + "：" + ex.GetType().Name + " " + ex.Message);
            }
        }
        try
        {
            PluginsLoaded?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.WriteLine("[plugin] 通知插件加载完成失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void LoadFromDirectory(OriginalStyleWindow owner, string directory)
    {
        if (!_probeDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
        {
            _probeDirectories.Add(directory);
        }

        string preferred = Path.Combine(directory, Path.GetFileName(directory) + ".dll");
        IEnumerable<string> candidates = File.Exists(preferred)
            ? new[] { preferred }
            : Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);

        foreach (string dll in candidates)
        {
            Assembly assembly;
            try
            {
                assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(dll));
            }
            catch (Exception ex)
            {
                Logger.WriteLine("[plugin] 跳过程序集 " + Path.GetFileName(dll) + "：" + ex.Message);
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray()!;
            }
            catch (Exception ex)
            {
                Logger.WriteLine("[plugin] 枚举类型失败 " + Path.GetFileName(dll) + "：" + ex.Message);
                continue;
            }

            foreach (Type type in types)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(IPlugin).IsAssignableFrom(type))
                {
                    continue;
                }
                try
                {
                    if (Activator.CreateInstance(type) is not IPlugin plugin)
                    {
                        continue;
                    }
                    string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MROToolkit", "Plugins", plugin.Id);
                    Directory.CreateDirectory(dataDir);
                    PluginHost host = new PluginHost(owner, plugin.Id, dataDir, Path.GetFullPath(directory));
                    plugin.Initialize(host);
                    lock (_gate)
                    {
                        _entries.Add(new Entry { Plugin = plugin, Host = host });
                    }
                    host.Start();
                    Logger.WriteLine("[plugin] 已加载：" + plugin.Name + " (" + plugin.Id + ") v" + host.HostVersion);
                }
                catch (Exception ex)
                {
                    Logger.WriteLine("[plugin] 初始化插件失败 " + type.FullName + "：" + ex.GetType().Name + " " + ex.Message);
                }
            }
        }
    }

    private static Assembly? ResolvePluginDependency(AssemblyLoadContext context, AssemblyName name)
    {
        if (string.IsNullOrEmpty(name.Name))
        {
            return null;
        }
        string fileName = name.Name + ".dll";
        foreach (string dir in _probeDirectories.ToArray())
        {
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                try
                {
                    return context.LoadFromAssemblyPath(candidate);
                }
                catch
                {
                }
            }
        }
        return null;
    }

    public static FrameworkElement? CreateView(string id)
    {
        Entry? entry = FindEntry(id);
        if (entry == null)
        {
            return null;
        }
        try
        {
            FrameworkElement? view = entry.Plugin.CreateView();
            entry.ViewCreated = view != null;
            return view;
        }
        catch (Exception ex)
        {
            Logger.WriteLine("[plugin] 创建视图失败 " + id + "：" + ex.GetType().Name + " " + ex.Message);
            return null;
        }
    }

    public static void NotifyViewReleased(string id)
    {
        Entry? entry = FindEntry(id);
        if (entry != null)
        {
            entry.ViewCreated = false;
        }
    }

    public static void Shutdown()
    {
        List<Entry> entries;
        lock (_gate)
        {
            entries = _entries.ToList();
            _entries.Clear();
            _initialized = false;
        }
        foreach (Entry entry in entries)
        {
            try
            {
                entry.Plugin.Shutdown();
            }
            catch (Exception ex)
            {
                Logger.WriteLine("[plugin] 关闭插件失败 " + entry.Plugin.Id + "：" + ex.GetType().Name + " " + ex.Message);
            }
            try
            {
                entry.Host.Dispose();
            }
            catch
            {
            }
        }
    }

    private static Entry? FindEntry(string id)
    {
        lock (_gate)
        {
            return _entries.FirstOrDefault(e => string.Equals(e.Plugin.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class PluginHost : IPluginHost, IDisposable
    {
        private readonly OriginalStyleWindow _owner;
        private readonly DispatcherTimer _timer;
        private readonly string _id;
        private int _activeOemBase = -1;
        private string _activeModeId = "";
        private string _activeModeName = "";
        private bool _started;
        private readonly object _tuneGate = new object();
        private readonly object _ioGate = new object();
        private PluginTuningState? _tuneCache;
        private DateTime _tuneAt = DateTime.MinValue;
        private int _cpuProbeTicks;
        private DateTime _coProbeAt = DateTime.MinValue;
        private bool _coProbeDirty = true;
        private bool _coCanWrite;
        private int _coCurrent;
        private NvidiaGpuControl? _gpuClock;
        private bool _gpuClockInit;
        private DateTime _gpuClockAt = DateTime.MinValue;
        private int _gpuClockValue = -1;
        private string _gpuClockDetail = "";
        private DateTime _lastTuningPoll = DateTime.MinValue;
        private int _tuningPollBusy;
        private string _tuningSignature = "";
        private int _internalTuningWrites;

        public PluginHost(OriginalStyleWindow owner, string id, string dataDirectory, string pluginDirectory)
        {
            _owner = owner;
            _id = id;
            DataDirectory = dataDirectory;
            PluginDirectory = pluginDirectory;
            HostVersion = typeof(PluginManager).Assembly.GetName().Version?.ToString() ?? "unknown";
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };
            _timer.Tick += (_, _) => Poll();
        }

        public string DataDirectory { get; }
        public string PluginDirectory { get; }
        public string HostVersion { get; }
        public int ActiveOemBase => _activeOemBase;
        public string ActiveModeId => _activeModeId;
        public string ActiveModeName => _activeModeName;
        public event Action? ModeChanged;
        public event Action? TuningChanged;

        public IReadOnlyList<PluginModeInfo> Modes
        {
            get
            {
                try
                {
                    PerfModeService? service = PerfModeService.Instance;
                    if (service == null)
                    {
                        return Array.Empty<PluginModeInfo>();
                    }
                    return service.Modes.Select(m => new PluginModeInfo(m.Id, PerfModeText.Name(m), MapOemBase(m.Kind), m.IsCustom, !m.IsCustom)).ToList();
                }
                catch (Exception ex)
                {
                    Log("读取模式列表失败：" + ex.Message);
                    return Array.Empty<PluginModeInfo>();
                }
            }
        }

        public void Start()
        {
            if (_started)
            {
                return;
            }
            _started = true;
            CpuTuningService.Changed += OnCpuTuningChanged;
            Poll();
            _timer.Start();
        }

        private void Poll()
        {
            try
            {
                PerfModeService? service = PerfModeService.Instance;
                if (service == null)
                {
                    WpfBackend.EnsurePerfModeService();
                    service = PerfModeService.Instance;
                }
                if (service == null)
                {
                    return;
                }
                PerfModeDefinition? active = service.Active;
                _activeModeId = active?.Id ?? "";
                _activeModeName = active != null ? PerfModeText.Name(active) : "";
                int baseMode = active != null ? MapOemBase(active.Kind) : -1;
                if (baseMode != _activeOemBase)
                {
                    _activeOemBase = baseMode;
                    if (baseMode >= 0)
                    {
                        try
                        {
                            ModeChanged?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            Log("ModeChanged 处理异常：" + ex.GetType().Name + " " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("轮询性能模式失败：" + ex.GetType().Name + " " + ex.Message);
            }
            PollTuning();
        }

        private void OnCpuTuningChanged()
        {
            _coProbeDirty = true;
            InvalidateTuning();
            if (Volatile.Read(ref _internalTuningWrites) == 0)
            {
                RaiseTuningChanged();
            }
        }

        private void InvalidateTuning()
        {
            lock (_tuneGate)
            {
                _tuneAt = DateTime.MinValue;
            }
        }

        private void RaiseTuningChanged()
        {
            Task.Run(delegate
            {
                try
                {
                    TuningChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    Log("TuningChanged 处理异常：" + ex.GetType().Name + " " + ex.Message);
                }
            });
        }

        private void PollTuning()
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastTuningPoll < TimeSpan.FromSeconds(2L) || Interlocked.CompareExchange(ref _tuningPollBusy, 1, 0) != 0)
            {
                return;
            }
            _lastTuningPoll = now;
            Task.Run(delegate
            {
                try
                {
                    PluginTuningState state = ReadTuning();
                    string signature = $"{state.CpuAvailable}|{state.StapmLimit:F1}|{state.FastLimit:F1}|{state.SlowLimit:F1}|{state.TctlLimit:F0}|{state.CoAvailable}|{state.CoAll}|{state.GpuOffsetAvailable}|{state.GpuOffset}|{state.GpuClockLockAvailable}|{state.GpuMaxClock}";
                    bool changed = !string.Equals(signature, _tuningSignature, StringComparison.Ordinal);
                    if (changed)
                    {
                        _tuningSignature = signature;
                    }
                    if (changed && _started && Volatile.Read(ref _internalTuningWrites) == 0)
                    {
                        RaiseTuningChanged();
                    }
                }
                catch (Exception ex)
                {
                    Log("轮询调校状态失败：" + ex.GetType().Name + " " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _tuningPollBusy, 0);
                }
            });
        }

        public PluginTuningState ReadTuning()
        {
            lock (_tuneGate)
            {
                if (_tuneCache != null && DateTime.UtcNow - _tuneAt < TimeSpan.FromMilliseconds(1200))
                {
                    return _tuneCache;
                }
            }
            lock (_ioGate)
            {
                lock (_tuneGate)
                {
                    if (_tuneCache != null && DateTime.UtcNow - _tuneAt < TimeSpan.FromMilliseconds(1200))
                    {
                        return _tuneCache;
                    }
                }
                PluginTuningState state = ComputeTuning();
                lock (_tuneGate)
                {
                    _tuneCache = state;
                    _tuneAt = DateTime.UtcNow;
                }
                return state;
            }
        }

        private PluginTuningState ComputeTuning()
        {
            bool cpuOk = false;
            string cpuDetail = "";
            double stapm = 0.0;
            double fast = 0.0;
            double slow = 0.0;
            double tctl = 0.0;
            try
            {
                RyzenSmuService? smu = ModeControl.SharedSmu;
                if (smu == null)
                {
                    cpuDetail = "RyzenSMU 不可用（PawnIO 未安装或 CPU 不受支持）";
                }
                else
                {
                    SmuPowerSnapshot? snapshot = smu.GetPowerSnapshot(writeLog: false);
                    if (snapshot == null)
                    {
                        cpuDetail = "无法读取 SMU 功耗表";
                    }
                    else
                    {
                        cpuOk = true;
                        stapm = snapshot.Stapm;
                        fast = snapshot.Fast;
                        slow = snapshot.Slow;
                        tctl = snapshot.TctlTemp;
                    }
                }
            }
            catch (Exception ex)
            {
                cpuDetail = "SMU 读取失败：" + ex.GetType().Name + " " + ex.Message;
            }

            try
            {
                if (_coProbeDirty || DateTime.UtcNow - _coProbeAt > TimeSpan.FromSeconds(15L))
                {
                    _coProbeDirty = false;
                    _coProbeAt = DateTime.UtcNow;
                    CpuTuningProbe probe = CpuTuningService.Probe();
                    CpuTuningOption? option = probe.Options.FirstOrDefault(o => string.Equals(o.Id, "amd-co", StringComparison.OrdinalIgnoreCase));
                    if (option != null)
                    {
                        _coCanWrite = option.CanWrite;
                        _coCurrent = option.Current.HasValue ? (int)Math.Round(option.Current.Value) : (CpuTuningService.LoadSavedAllCore() ?? 0);
                    }
                    else
                    {
                        _coCanWrite = false;
                    }
                }
            }
            catch (Exception ex)
            {
                _coCanWrite = false;
                Log("读取 CPU Curve Optimizer 失败：" + ex.Message);
            }

            bool gpuOffsetOk = false;
            int gpuOffset = 0;
            int gpuMin = 0;
            int gpuMax = 0;
            string gpuDetail = "";
            try
            {
                MechrevoHw? hw = _owner.Services?.Backend.Hw;
                if (hw == null)
                {
                    gpuDetail = "硬件服务不可用";
                }
                else if (!hw.EnsureDirectGpuOverclock() || !hw.DirectGpuCoreRangeAvailable || !hw.DirectGpuOverclockAvailable)
                {
                    gpuDetail = "直接 GPU 超频通道不可用（NVAPI 需管理员权限）";
                }
                else
                {
                    gpuOffsetOk = true;
                    gpuOffset = hw.EffectiveGpuCoreClockOffset;
                    gpuMin = hw.GpuCoreOffsetUserMinimum;
                    gpuMax = hw.GpuCoreOffsetUserMaximum;
                    gpuDetail = "NVAPI 直接超频";
                }
            }
            catch (Exception ex)
            {
                gpuDetail = "GPU 偏移读取失败：" + ex.Message;
            }

            bool gpuLockOk = false;
            int gpuClock = 0;
            try
            {
                EnsureGpuClockControl();
                if (_gpuClock != null && _gpuClock.IsValid)
                {
                    if (DateTime.UtcNow - _gpuClockAt > TimeSpan.FromSeconds(15L))
                    {
                        _gpuClockValue = _gpuClock.GetMaxGPUCLock();
                        _gpuClockAt = DateTime.UtcNow;
                    }
                    if (_gpuClockValue >= 0)
                    {
                        gpuLockOk = true;
                        gpuClock = _gpuClockValue;
                    }
                    else
                    {
                        _gpuClockDetail = "无法读取 NVIDIA 锁频状态";
                    }
                }
                else
                {
                    _gpuClockDetail = "NVIDIA GPU 或 NVAPI 不可用";
                }
            }
            catch (Exception ex)
            {
                _gpuClockDetail = "GPU 锁频读取失败：" + ex.Message;
            }

            return new PluginTuningState(cpuOk, cpuDetail, stapm, fast, slow, tctl, _coCanWrite, _coCurrent, gpuOffsetOk, gpuOffset, gpuMin, gpuMax, gpuLockOk, gpuClock, gpuLockOk ? "nvidia-smi 锁频" : _gpuClockDetail);
        }

        private void EnsureGpuClockControl()
        {
            if (_gpuClockInit)
            {
                return;
            }
            lock (_ioGate)
            {
                if (_gpuClockInit)
                {
                    return;
                }
                try
                {
                    NvidiaGpuControl ctrl = new NvidiaGpuControl();
                    ctrl.Refresh();
                    _gpuClock = ctrl;
                }
                catch (Exception ex)
                {
                    _gpuClock = null;
                    _gpuClockDetail = "NVIDIA 控制初始化失败：" + ex.Message;
                }
                _gpuClockInit = true;
            }
        }

        public PluginTuningResult ApplyTuning(string reason, PluginTuningRequest request)
        {
            List<string> ok = new List<string>();
            List<string> errors = new List<string>();
            int? appliedStapm = null;
            int? appliedFast = null;
            int? appliedSlow = null;
            int? appliedTctl = null;
            int? appliedGpuOffset = null;
            Interlocked.Increment(ref _internalTuningWrites);
            try
            {
                lock (_ioGate)
                {
                    if (request.StapmW.HasValue || request.FastW.HasValue || request.SlowW.HasValue || request.TctlC.HasValue)
                    {
                        RyzenSmuService? smu = ModeControl.SharedSmu;
                        if (smu == null)
                        {
                            errors.Add("RyzenSMU 不可用（PawnIO 未安装或 CPU 不受支持）");
                        }
                        else
                        {
                            if (request.TctlC.HasValue)
                            {
                                int value = Math.Clamp(request.TctlC.Value, 60, 100);
                                SmuStatus status = smu.SetTctlTemp(value);
                                if (status == SmuStatus.OK)
                                {
                                    appliedTctl = value;
                                    ok.Add("Tctl=" + value);
                                }
                                else
                                {
                                    errors.Add("Tctl 写入失败：" + status);
                                }
                            }
                            if (request.FastW.HasValue)
                            {
                                int value2 = Math.Clamp(request.FastW.Value, 5, 120);
                                SmuStatus status2 = smu.SetFastLimit(value2);
                                if (status2 == SmuStatus.OK)
                                {
                                    appliedFast = value2;
                                    ok.Add("Fast=" + value2);
                                }
                                else
                                {
                                    errors.Add("Fast 写入失败：" + status2);
                                }
                            }
                            if (request.SlowW.HasValue)
                            {
                                int value3 = Math.Clamp(request.SlowW.Value, 5, 115);
                                SmuStatus status3 = smu.SetSlowLimit(value3);
                                if (status3 == SmuStatus.OK)
                                {
                                    appliedSlow = value3;
                                    ok.Add("Slow=" + value3);
                                }
                                else
                                {
                                    errors.Add("Slow 写入失败：" + status3);
                                }
                            }
                            if (request.StapmW.HasValue)
                            {
                                int value4 = Math.Clamp(request.StapmW.Value, 5, 110);
                                SmuStatus status4 = smu.SetStapmLimit(value4);
                                if (status4 == SmuStatus.OK)
                                {
                                    appliedStapm = value4;
                                    ok.Add("Stapm=" + value4);
                                }
                                else
                                {
                                    errors.Add("Stapm 写入失败：" + status4);
                                }
                            }
                        }
                    }
                    if (request.CoAll.HasValue)
                    {
                        try
                        {
                            (int Minimum, int Maximum) range = CpuTuningService.CoRange();
                            int co = Math.Clamp(request.CoAll.Value, range.Minimum, range.Maximum);
                            CpuTuningResult result = CpuTuningService.Apply("amd-co", co);
                            if (result.Success)
                            {
                                int cores = CpuTuningService.PerCoreCapacity;
                                int[] perCore = new int[cores];
                                for (int i = 0; i < cores; i++)
                                {
                                    perCore[i] = co;
                                }
                                CpuTuningService.SaveSettings(perCore, co);
                                ok.Add("CO=" + co);
                            }
                            else
                            {
                                errors.Add("CO 写入失败：" + result.Detail);
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add("CO 写入异常：" + ex.Message);
                        }
                    }
                    if (request.GpuOffset.HasValue)
                    {
                        try
                        {
                            MechrevoHw? hw = _owner.Services?.Backend.Hw;
                            if (hw == null || !hw.EnsureDirectGpuOverclock())
                            {
                                errors.Add("GPU 偏移写入失败：直接 GPU 超频通道不可用");
                            }
                            else
                            {
                                int offset = Math.Clamp(request.GpuOffset.Value, hw.GpuCoreOffsetUserMinimum, hw.GpuCoreOffsetUserMaximum);
                                if (hw.TrySetDirectGpuOverclockField("GpuCoreClockOffsetOC", offset))
                                {
                                    appliedGpuOffset = offset;
                                    ok.Add("GPU偏移=" + offset);
                                }
                                else
                                {
                                    errors.Add("GPU 偏移写入失败：NVAPI 拒绝或范围无效");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add("GPU 偏移写入异常：" + ex.Message);
                        }
                    }
                    if (request.GpuMaxClk.HasValue)
                    {
                        try
                        {
                            EnsureGpuClockControl();
                            if (_gpuClock == null || !_gpuClock.IsValid)
                            {
                                errors.Add("GPU 锁频失败：NVIDIA GPU 或 NVAPI 不可用");
                            }
                            else
                            {
                                int wanted = request.GpuMaxClk.Value;
                                if (wanted < NvidiaGpuControl.MinClockLimit || wanted >= NvidiaGpuControl.MaxClockLimit)
                                {
                                    wanted = 0;
                                }
                                _gpuClock.SetMaxGPUClock(wanted);
                                _gpuClockAt = DateTime.MinValue;
                                int readback = _gpuClock.GetMaxGPUCLock();
                                _gpuClockValue = readback;
                                _gpuClockAt = DateTime.UtcNow;
                                if (wanted == 0)
                                {
                                    if (readback <= 0)
                                    {
                                        ok.Add("GPU锁频=解除");
                                    }
                                    else
                                    {
                                        errors.Add("GPU 解除锁频失败：当前锁频 " + readback + "MHz");
                                    }
                                }
                                else if (readback == wanted)
                                {
                                    ok.Add("GPU锁频=" + wanted + "MHz");
                                }
                                else
                                {
                                    errors.Add($"GPU 锁频回读不一致：请求 {wanted}MHz，实际 {readback}MHz");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add("GPU 锁频异常：" + ex.Message);
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _internalTuningWrites);
                InvalidateTuning();
            }
            SyncActiveCustomProfile(appliedSlow, appliedStapm, appliedFast, appliedTctl, appliedGpuOffset);
            PluginTuningState? state = null;
            try
            {
                state = ReadTuning();
            }
            catch
            {
            }
            bool success = errors.Count == 0;
            string detail = (success ? "已应用：" : "部分失败：") + string.Join("，", ok.Concat(errors));
            if (string.IsNullOrEmpty(detail) || detail == "已应用：")
            {
                detail = "没有可写入的参数";
            }
            Log("[调校] " + reason + " → " + detail);
            if (_started)
            {
                RaiseTuningChanged();
            }
            return new PluginTuningResult(success, detail, state);
        }

        public PluginTuningResult ResetTuning(string reason)
        {
            return ApplyTuning(reason, new PluginTuningRequest(null, null, null, null, 0, 0, 0));
        }

        private void SyncActiveCustomProfile(int? slowW, int? stapmW, int? fastW, int? tctlC, int? gpuOffset)
        {
            if (!slowW.HasValue && !stapmW.HasValue && !fastW.HasValue && !tctlC.HasValue && !gpuOffset.HasValue)
            {
                return;
            }
            try
            {
                PerfModeService? service = PerfModeService.Instance;
                PerfModeDefinition? active = service?.Active;
                if (service == null || active == null || !active.IsCustom)
                {
                    return;
                }
                string id = active.Id;
                Task<PerfApplyOutcome?> task = service.UpdateAsync(id, s => s with
                {
                    Pl1 = stapmW ?? s.Pl1,
                    Pl2 = slowW ?? s.Pl2,
                    Pl4 = fastW ?? s.Pl4,
                    TccOn = tctlC.HasValue ? true : s.TccOn,
                    TccTarget = tctlC ?? s.TccTarget,
                    GpuOverclockOn = gpuOffset.HasValue ? gpuOffset.Value != 0 : s.GpuOverclockOn,
                    GpuCoreOffset = gpuOffset ?? s.GpuCoreOffset
                }, "plugin-ccx", applyHardware: false);
                task.GetAwaiter().GetResult();
                Log($"[调校] 已同步当前自定义档 {id} 配置：STAPM={stapmW?.ToString() ?? "-"} Slow={slowW?.ToString() ?? "-"} Fast={fastW?.ToString() ?? "-"} Tctl={tctlC?.ToString() ?? "-"} GPU偏移={gpuOffset?.ToString() ?? "-"}");
            }
            catch (Exception ex)
            {
                Log("[调校] 同步当前自定义档配置失败：" + ex.Message);
            }
        }

        public Task<bool> SwitchOemBaseAsync(int oemBase, string reason)
        {
            Application? app = Application.Current;
            if (app == null)
            {
                return Task.FromResult(false);
            }
            if (app.Dispatcher.CheckAccess())
            {
                return SwitchCoreAsync(oemBase, reason);
            }
            TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    tcs.TrySetResult(await SwitchCoreAsync(oemBase, reason));
                }
                catch (Exception ex)
                {
                    Log("切换模式异常：" + ex.GetType().Name + " " + ex.Message);
                    tcs.TrySetResult(false);
                }
            }));
            return tcs.Task;
        }

        private async Task<bool> SwitchCoreAsync(int oemBase, string reason)
        {
            if (oemBase < 0 || oemBase > 3)
            {
                return false;
            }
            try
            {
                if (PerfModeService.Instance == null)
                {
                    WpfBackend.EnsurePerfModeService();
                }
                PerfModeService? service = PerfModeService.Instance;
                if (service == null)
                {
                    Log("性能模式服务不可用");
                    return false;
                }
                string? id = oemBase switch
                {
                    0 => PerfModeDefinition.BuiltInId(PerfModeKind.Silent),
                    1 => PerfModeDefinition.BuiltInId(PerfModeKind.Balanced),
                    2 => PerfModeDefinition.BuiltInId(PerfModeKind.Turbo),
                    3 => service.Modes.FirstOrDefault(m => m.IsCustom)?.Id ?? service.AddCustom("balanced")?.Id,
                    _ => null,
                };
                if (string.IsNullOrEmpty(id))
                {
                    Log("没有可用的自定义/基础模式");
                    return false;
                }
                PerfApplyOutcome? outcome = await service.ActivateAsync(id, string.IsNullOrWhiteSpace(reason) ? "plugin-ccx" : reason, forceParameters: true);
                if (outcome == null)
                {
                    Log("切换模式失败：没有返回结果");
                    return false;
                }
                return !outcome.AnyFailed;
            }
            catch (Exception ex)
            {
                Log("切换模式失败：" + ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }

        public PluginSensorData ReadSensors()
        {
            try
            {
                SensorSnapshot s = _owner.Services?.Sensors.Read() ?? SensorSnapshot.Empty;
                return new PluginSensorData(s.HardwareAvailable, s.CpuTempC, s.GpuTempC, s.CpuFanRpm, s.GpuFanRpm, s.CpuUsagePercent, s.GpuUsagePercent, s.CpuFanDutyPercent, s.GpuFanDutyPercent, s.CpuFrequencyMhz, s.GpuCoreFrequencyMhz, s.CpuPowerWatts, s.GpuPowerWatts, s.GpuMemoryClockMhz, s.RamUsagePercent, s.RamUsedMb);
            }
            catch
            {
                return new PluginSensorData(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, 0, 0);
            }
        }

        public void Log(string message)
        {
            Logger.WriteLine("[plugin:" + _id + "] " + message);
        }

        private static int MapOemBase(PerfModeKind kind)
        {
            return kind switch
            {
                PerfModeKind.Silent => 0,
                PerfModeKind.Balanced => 1,
                PerfModeKind.SilentTurbo => 2,
                PerfModeKind.Turbo => 2,
                PerfModeKind.Custom => 3,
                _ => -1,
            };
        }

        public void Dispose()
        {
            _timer.Stop();
            CpuTuningService.Changed -= OnCpuTuningChanged;
            _started = false;
            try
            {
                _gpuClock?.Dispose();
            }
            catch
            {
            }
        }
    }
}
