#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MROToolkit.Hardware;
using MROToolkit.Mode;

namespace MROToolkit.Pulse;

internal record Metric(int Cpu, int Gpu, int Load, int Graphics, int MHz, int GMHz, int Fan, int GFan,
    int Duty, int GDuty, double? Watts, double? GWatts, int Ram, double GB);
internal record Field(string Key, string Title, int? Value, int Min, int Max, bool Enabled, bool Switch = false);
internal record Frame(string Id, string Route, bool Ready, PerfModeDefinition[] Modes, Field[] Fields, Metric Sample)
{
    public int Generation { get; init; }
    public GcuReport? Report { get; init; }
    public PerfModeDefinition? Active => Modes.FirstOrDefault(m => m.Id == Id);
    public bool Same(Frame? other) => other != null && Id == other.Id && Route == other.Route && Ready == other.Ready &&
        Generation == other.Generation && Active?.Settings == other.Active?.Settings && Fields.SequenceEqual(other.Fields);
}
internal enum CheckState { Neutral, Match, Pending, Failed }
internal record Receipt(string Message, string Detail, CheckState State, Frame? Applied = null)
{
    internal int? RequestedMHz { get; init; }
}
internal record LimitCheck(string Text, CheckState State);
internal record GcuReport(long Version, int Slot, int? Spl, int? Sppt, int? Fppt, int? Wall)
{
    public LimitCheck[] Compare(PerfModeSettings saved, long? waitAfter)
    {
        LimitCheck Check(string title, int? actual, int? expected, string unit = " W")
        {
            if (actual == null || Version <= waitAfter) return new(title + " 待刷新", CheckState.Pending);
            string label = $"{title} {actual}{unit}";
            if (expected == null) return new(label + " 未指定", CheckState.Pending);
            return expected == actual ? new(label + " 一致", CheckState.Match)
                : new($"{label} 不一致（档位 {expected}{unit}）", CheckState.Failed);
        }
        return [Check("SPL", Spl, saved.Pl1), Check("sPPT", Sppt, saved.Pl2), Check("fPPT", Fppt, saved.Pl4),
            Check("温度墙", Wall, saved.TccOn == true ? saved.TccTarget : null, " °C")];
    }
}

internal static class Channel
{
    private static PerfModeService Service => PerfModeService.Instance ?? throw new InvalidOperationException("等待性能服务初始化");
    internal static Frame Read()
    {
        var svc = Service;
        var h = svc.Hardware;
        var modes = svc.Modes.ToArray();
        string id = svc.ActiveModeId;
        var active = modes.FirstOrDefault(m => m.Id == id);
        var s = active?.Settings ?? PerfModeSettings.Default;
        bool gcu = TongfangControlModeService.CurrentMode == TongfangControlMode.TongfangGCU;
        bool ready = active != null && gcu && h.IsGcuConnected && string.IsNullOrEmpty(svc.PendingModeId);
        bool amd = h.UsesAmdPowerFields || h.AmdPowerStatusSeen;
        bool editable = ready && active?.IsCustom == true;
        Field Number(string key, string title, int? value, int min, int max, bool available) =>
            new(key, title, value, Math.Max(1, min), max, editable && available && min > 0 && max > min);
        Field[] fields = [
            Number("p1", amd ? "SPL · 持续功耗 W" : "PL1 · 持续功耗 W", s.Pl1, h.Pl1Minimum, h.Pl1Maximum, h.Pl1Adjustable),
            Number("p2", amd ? "sPPT · 短时功耗 W" : "PL2 · 短时功耗 W", s.Pl2, h.Pl2Minimum, h.Pl2Maximum, h.Pl2Adjustable),
            Number("p4", amd ? "fPPT · 峰值功耗 W" : "PL4 · 峰值功耗 W", s.Pl4, h.Pl4Minimum, h.Pl4Maximum, h.Pl4Adjustable),
            new("temp", "温度限制", s.TccOn.HasValue ? (s.TccOn.Value ? 1 : 0) : null, 0, 1, editable && h.TccAdjustable, true),
            Number("t", "CPU 温度墙 °C", s.TccTarget, h.TccMinimum, h.TccMaximum, h.TccAdjustable),
            new("tgp", "GPU TGP · W（只读）", s.GpuTgp, 0, 0, false)
        ];
        var l = HardwareControl.lhm;
        var sample = new Metric(h.CpuTemp, h.GpuTemp, h.CpuUsage, h.GpuUsage, h.CpuFrequency, h.GpuCoreFreq, h.CpuFanRpm,
            h.GpuFanRpm, h.CpuFanDuty, h.GpuFanDuty, l?.CpuPower, l?.GpuPower, h.RamUsage, h.RamUsedGb);
        GcuReport? report = null;
        if (editable && amd)
        {
            var last = h.PulseReport;
            report = last != null && last.Slot == svc.SlotOf(id) && last.Version == h.CustomProfileStatusVersion
                ? last : new(h.CustomProfileStatusVersion, -1, null, null, null, null);
        }
        return new(id, gcu ? "同方 GCU" : "非 GCU · 只读", ready, modes, fields, sample) { Report = report, Generation = h.ConnectionGeneration };
    }

    internal static PerfModeSettings Edit(PerfModeSettings original, Frame frame, Dictionary<string, int> patch)
    {
        if (!frame.Ready || frame.Active?.IsCustom != true || patch.Count == 0)
            throw new InvalidOperationException("请先选择就绪的自定义档并修改参数");
        foreach (var (key, value) in patch)
        {
            var field = frame.Fields.SingleOrDefault(f => f.Key == key);
            if (field == null || !field.Enabled || key == "tgp" || value < field.Min || value > field.Max)
                throw new ArgumentException($"{field?.Title ?? key} 不可修改或超出硬件范围");
        }
        int? Value(string key, int? old) => patch.TryGetValue(key, out int n) ? n : old;
        var result = original with {
            Pl1 = Value("p1", original.Pl1), Pl2 = Value("p2", original.Pl2), Pl4 = Value("p4", original.Pl4),
            TccOn = patch.TryGetValue("temp", out int enabled) ? enabled == 1 : original.TccOn,
            TccTarget = Value("t", original.TccTarget)
        };
        if (patch.ContainsKey("t") && result.TccOn != true) throw new ArgumentException("请先启用温度限制");
        if (patch.Keys.Any(k => k is "p1" or "p2" or "p4") && (result.Pl1 > result.Pl2 || result.Pl2 > result.Pl4))
            throw new ArgumentException("功耗须满足持续 ≤ 短时 ≤ 峰值");
        return result;
    }

    internal static async Task<Receipt> Submit(Frame baseline, string target, Dictionary<string, int>? patch)
    {
        var svc = Service;
        var now = Read();
        if (!now.Ready || !baseline.Same(now) || !now.Modes.Any(m => m.Id == target))
            throw new InvalidOperationException("档位或通道已变化，请重新读取");
        PerfApplyOutcome? result;
        if (patch == null) result = await svc.ActivateAsync(target, "Pulse.Switch");
        else
        {
            var prior = now.Active!.Settings;
            result = await svc.UpdateAsync(target, old => {
                if (target != now.Id || old != prior || !now.Same(Read()))
                    throw new InvalidOperationException("档位、参数或连接已变，取消写入");
                var next = Edit(old, now, patch);
                if (!AppConfig.TryFlush()) throw new IOException("无法保存当前配置以备份，已取消修改");
                var config = AppConfig.ExportableConfigFiles().First().SourcePath;
                File.Copy(config, config + ".pulse.bak", true);
                return next;
            }, "Pulse.Edit", true);
        }
        string detail = result?.Describe() ?? "未收到执行结果";
        var after = Read();
        if (result == null || after.Generation != now.Generation || after.Id != target || result.ModeId != target || result.AnyFailed || result.Stale.Count > 0 ||
            patch?.Any(p => after.Fields.Single(f => f.Key == p.Key).Value != p.Value) == true)
            return new("未确认应用成功，配置可能已保存，请核对原生档位。", detail, CheckState.Failed);
        if (!after.Ready || after.Report == null) return new("配置已保存 · 硬件值待核实", detail, CheckState.Pending);
        // 在写入完成后划定回读基线，不能拿写入前的旧数据作确认。
        try { await svc.Hardware.RequestCustomModePageStateAsync(); }
        catch (Exception ex) { detail += "\n回读请求失败：" + ex.Message; }
        return new("配置已同步 · 实际值见 GCU 回读", detail, CheckState.Neutral, after);
    }
}
