# NVIDIA 运行时安全边界（默认拒绝）

本分支将宿主进程内所有 NVIDIA 厂商调用收拢到一个进程级、默认拒绝的安全边界。它不是一个新开关插件，而是对主程序、Core、调校/模式后端和插件宿主共用的底层约束。

## 原因

现场小型转储与完整内核转储指向 `DRIVER_POWER_STATE_FAILURE (0x9F, Arg1=3)`：阻塞 IRP 的设备栈为 HDAudBus → NVHDA → ksthunk，属于 NVIDIA HD Audio 的设备电源请求。新一次转储发生时 CCX 插件已关闭、GPU 锁频/核心偏移均为 0，说明仅修复 CCX 的默认开关或残留清零不足以保护主程序。主程序自身同时存在多条 NVIDIA 访问路径（pstate 偏移写入、nvidia-smi 子进程、遥测、EC GPU 功耗查询等），因此先做全局门控，再谈逐步恢复功能。

## 默认行为

`MROToolkit.Gpu.NvidiaRuntimePolicy` 的默认值为 **deny**：

| opt-in 来源 | 值 | 结果 |
|---|---|---|
| 环境变量 `MROTOOLKIT_ENABLE_NVIDIA` | `1` / `true` / `on` / `yes` | allow（优先） |
| 环境变量 | `0` / `false` / `off` / 任何非真值 | deny（覆盖配置文件） |
| 配置键 `enable_nvidia_driver_stack` | `1` | allow |
| 两者缺省 | — | deny |

决策在进程内缓存；变更环境变量或配置后必须重启。没有运行时热切换，避免“写一半被禁用”的新竞态。opt-in 是显式的实验性恢复，不应默认开启。

## 被门控的入口

- `source/Core/NvmlHelper.cs`：遥测读取、带功耗上限读写、nvidia-smi 解析。策略拒绝时在 PnP probe / 子进程启动前返回空快照，并让 `Unavailable`、`DisabledReason` 反映策略原因。
- `source/Core/MROToolkit.Gpu/NvapiPStates.cs`：三个 P0 偏移读写入口在加锁/加载 nvapi 前拒绝，`LastError` 给出同一策略原因。
- `source/Core/MROToolkit.Gpu.NVidia/NvidiaGpuControl.cs`：NVAPI 物理 GPU 枚举、刷新、温度/占用/显存读取、偏移/锁频写入、NVIDIA 服务操作；策略拒绝时构造器不调用 `PhysicalGPU.GetPhysicalGPUs()`，对象保持 `IsValid=false`，写方法返回失败。
- `source/Core/MROToolkit.Hardware/MechrevoHw.cs`：直接 GPU 超频的初始化、读回、异步写入（覆盖插件宿主与自定义模式后端使用的 Direct OC 路径）。
- `source/Core/MROToolkit.Hardware/EcGpuPower.cs`：显卡联动功耗范围、直接 nvidia-smi 查询与后续 EC 写入。
- `source/Desktop/Services/NvmlSafetyPolicy.cs`：启动时立即调用 `NvmlHelper.DisableNativeForProcess` 并记录策略；即使某条新路径没有经过 Core 封装，也已处于禁用状态。
- 既有 LHM GPU 跳过逻辑保持 fail-closed：检测到 NVIDIA、状态不明或探测异常时均不启用其 GPU 分支。

## 未改变的内容

- 没有改 EC/PawnIO、风扇、灯效、屏幕、电池等非 NVIDIA 子系统；没有改上电时序或内核驱动。
- 没有安装新版本到本机。本分支仅准备源码与离线验证，实机部署需另行授权。
- 没有移除旧 UI 的 GPU 选项；它们会在能力探测时显示为不可用/失败。后续应基于本策略补统一禁用说明，而不是重新悄悄启用。
- 这不是对 20 万行代码的逐文件重写。它是横切所有 NVIDIA 调校/遥测路径的第一层安全重构，后续可以在策略 opts-in 后按调用点逐项迁移并建立可观测性。

## 验证

- `tests/NvidiaRuntimePolicyTests.cs`：10 组 opt-in 解析；默认拒绝/测试态可恢复；遥测与功耗上下限 fail-closed；三个 NvapiPStates 入口拒绝并给出原因；NvidiaGpuControl 构造/刷新/各类读取与写入均不触达硬件。
- 全解 `dotnet build MROToolkit.slnx -c Release -warnaserror` 通过；xUnit 205/205（基线 191 + 新增 14）。
- `LayerGuard` 的既有 PluginManager 硬件直读违规是 fork 基线已存在的问题（本次仅删一行未用字段，不引入新越界）；CI 若要全绿，需后续把这些调用迁入 WpfBackend，而不是扩大基线豁免。

## opt-in 的风险

即使 opt-in，NVIDIA HD Audio 的 0x9F 仍可能由驱动自身、其他工具或未门控的第三方组件触发。该边界降低 MRO 进程触碰问题驱动的概率，不是对驱动缺陷的修复，也不能替代音频设备/驱动对照测试。
