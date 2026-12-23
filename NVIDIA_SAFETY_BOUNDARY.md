# NVIDIA 写/控制安全边界（默认拒绝）

本分支基于上游 **0.1.1alpha11**（`64033fd3aceb`）并保留通用插件宿主/CCXEnhanced v3。NVIDIA 的写/控制路径统一置于进程级安全边界之后，同时保留**受控的只读遥测**。起初默认拒绝覆盖了整个 NVIDIA 栈（包括 nvidia-smi 遥测），实测导致 GPU 压力测试界面把核显的 2 W / 800 MHz 显示成 RTX 4060 的数据；已改为“写默认拒绝、读遥测保留”。没有恢复任何默认写入或调校能力。

## 默认行为

`MROToolkit.Gpu.NvidiaRuntimePolicy` 是写/控制的显式 opt-in：

| 来源 | 值 | 写/控制 |
|---|---|---|
| 环境变量 `MROTOOLKIT_ENABLE_NVIDIA` | `1/true/on/yes` | allow（优先） |
| 环境变量 | 其他非空值（如 `0/false/off`） | deny |
| 配置键 `enable_nvidia_driver_stack` | `1` | allow |
| 两者缺省 | — | deny |

决定在进程内缓存，变更后需重启；不做运行时热切换。

**只读遥测不需要 opt-in。** `NvmlHelper` 继续通过限时 `nvidia-smi` 子进程读取温度、功耗、频率、显存用量，使界面读到的是 RTX 4060 的真实数值，而不是其他 GPU。读取失败/超时只让读数不可用，不显示伪造数值。

## 仍默认拒绝的入口

- `NvmlHelper.TrySetPowerLimitWatts`：写功耗上限仍需 opt-in；普通 `ReadTelemetry`/只读 getter 与上下限读取可用。
- `NvapiPStates`：P0 偏移读/范围/写入仍全部拒绝（写边界；这些 API 不用于显示).
- `NvidiaGpuControl`：NVAPI 构造、刷新、读、写与服务操作在默认策略下仍不调用；插件调校拿不到此写后端。主显示遥测走 `NvmlHelper` 只读通道。
- `MechrevoHw` Direct GPU OC 初始化/回读/写入仍拒绝。
- `EcGpuPower` 的联动功耗与直接 nvidia-smi 查询/GPU 功耗写入仍拒绝。
- 启动的 `NvmlSafetyPolicy` 只记录写策略，不再调用 `DisableNativeForProcess`（否则会误关只读遥测）。

## 采样泵与热区隔离（alpha11 已合并官方修复）

实机抓栈曾确认 CPU 频率冻结来自 PDH 热区温度查询阻塞采样泵并占住 `lhmLock`；fork 曾用独立 `IsolatedThermalZoneSampler` 包装隔离。合并 0.1.1alpha11 后采用上游更完整的修复并移除了该重复包装：

- `ThermalZoneSampler.Sample(waitMs: 0)` 在后台执行 PDH 查询，泵只读已完成的值，永不等待。
- 同一时刻最多一次查询在途；超时允许放弃旧令牌重发，读取失败/等待新基线时清旧值；统一使用 `UnbiasedTime`，避免睡眠时长计入超时。
- 主泵 watchdog 不再把 `powercfg` 等后台等待误判为 NVML 卡死；仅在 NVML 实际适用时才隔离它。
- 实机 00:30 的旧修复已验证泵不冻结；本次采用上游版本，仍需在该机复验频率与温度。

## 验证

- `tests/NvidiaRuntimePolicyTests.cs`：opt-in 解析、默认写拒绝、功耗上限写入拒绝、NvapiPStates 三入口拒绝、NvidiaGpuControl inert。
- 全解 `dotnet build MROToolkit.slnx -c Release -warnaserror`：0 警告 0 错误；xUnit **237/237** 通过（含合并后的 alpha11 新测试；旧 fork 独立隔离器的 2 项测试随重复实现一并移除）。
- `LayerGuard` 仍报告 fork 既有的 PluginManager 直读违规，此分支未新增或放宽基线。

## 未改变 / 风险

- 不改 EC/PawnIO、风扇、灯效、屏幕、电池等非 NVIDIA 子系统；不改驱动。它降低 MRO 自己写 NVIDIA 驱动的风险，不是对 0x9F 的修复；多份新转储在写门控和只读遥测恢复前都仍是 HDAudBus→NVHDA→ksthunk。
- 不是约 20 万行代码的逐文件重写，而是横切宿主的边界重构；UI 的 GPU 调校选项在默认策略下会不可用/失败。
- 只读 `nvidia-smi` 仍是厂商查询，不修改 GPU 状态；如未来证实读取本身有害，可用显式禁用通道收紧。