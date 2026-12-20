# MROToolkit 插件宿主修改与 CCXEnhanced 发行包

本 fork 基于 [xmsjx/MROToolkit](https://github.com/xmsjx/MROToolkit)（GPL-3.0-only），当前基于上游 `dev` 的 `0.1.1alpha9`（提交 `375bba47`）合并了通用插件宿主与宿主调校桥接。
`release/CCXEnhanced/` 是可直接安装的 `CCXEnhanced` 插件二进制发行包；插件源码不包含在本仓库中。

## 本分支更新 · CCXEnhanced V2

插件包沿用 CCXEnhanced-0.1.1.0.zip 文件名。V2 是此 fork 基于原插件二进制重新构建的实验版，宿主程序集版本为 0.1.1.0，插件程序集版本仍为 1.0.0.0。

- 每五分钟核对宿主报告的全核 CO、GPU 锁频和偏移。仅在至少一项已设置且可读的值不一致时，才按原逻辑重新应用整组参数。宿主可能返回缓存或保存值，读数不可用的项目不会单独触发写入。唤醒恢复、功耗墙持续偏差处理和三分钟启动保护保持原样。
- 隐藏调校页时跳过该页状态控件刷新。插件 V2 已通过七项离线判断测试，尚未完成实机调校写入和长期稳定性验证。
- CPU 频率与占用率修复属于 Core。仅解压插件包不会更新 Core，需按下文构建本分支并部署匹配的宿主及 Core。启动后最初几秒可能显示标称频率，随后采样读数会随负载变化。

已有兼容宿主时，先完全退出程序并将原插件目录备份到 Plugins 之外。把 ZIP 中的 Plugins/CCXEnhanced 目录复制至安装目录的 Plugins 下。若需回退，退出程序后恢复备份目录。请勿用旧版本备份覆盖不匹配的新宿主。

V2 的 CCXEnhanced.dll 校验值（SHA-256）为 D1CDF5E2334B18E6C811330ECF190B89DAE043745FC55D2372B065116F88ADE5。

## 1. 宿主改动

- `source/Desktop/Plugins/PluginContracts.cs`：定义 `IPlugin`、`IPluginHost` 及模式、传感器、调校相关的数据类型。
- `source/Desktop/Plugins/PluginManager.cs`：
  - 从程序目录 `Plugins/<目录>/<目录>.dll` 扫描并加载插件（`AssemblyLoadContext`），依赖从插件目录解析；
  - 为每个插件创建数据目录 `%ProgramData%\MROToolkit\Plugins\<插件 Id>`；
  - 轮询宿主当前性能模式并通知插件，提供 OEM 基础档位切换（0 办公 / 1 游戏 / 2 野兽 / 3 自定义）；
  - 提供传感器读取、Ryzen SMU 功耗墙读写、全核 CO、GPU 偏移与显存/核心锁频的桥接；
  - 插件写入成功后，同步更新 MROToolkit 当前自定义档配置（`Pl1=STAPM`、`Pl2=Slow`、`Pl4=Fast`、`TccTarget`、`GpuCoreOffset`/`GpuOverclockOn`）。
- `App.xaml.cs`、`MainWindow.xaml(.cs)`、`MainWindow.Pages.cs`：启动时加载插件、动态添加导航按钮、插件页面宿主、退出时关闭插件。
- `MainWindow.xaml.cs`：修正插件页关闭时的缓存键，改用 `"plugin:" + key`，与 `ReleasePageView` 的前缀判断一致。
- `Services/CpuTuningService.cs`：新增 `Changed` 事件，用于主程序与插件之间的 CO/调校状态同步。
- `MROToolkit.csproj`：沿用上游 `0.1.1alpha9` 的版本信息，程序集版本为 `0.1.1.0`，与当前 `CCXEnhanced` 插件二进制所引用的 MROToolkit 程序集版本一致。
- `.gitignore`：将根目录 `plugins/` 规则改为 `/plugins/`，使 `source/Desktop/Plugins/` 可入库。

插件系统不依赖任何第三方宿主进程；所有硬件能力都通过 MROToolkit 自身已有的 PawnIO/RyzenSMU、CpuTuningService、MechrevoHw（NVAPI）与 NvidiaGpuControl（nvidia-smi）通道完成。

## 2. CCXEnhanced 插件发行包

`release/CCXEnhanced/` 共 14 个文件，可直接复制到 MROToolkit 安装目录下的 `Plugins\CCXEnhanced\`。
该目录不包含 `WinRing0x64.dll/.sys`、`inpoutx64.dll` 或 `libryzenadj.dll`，也不包含任何内核驱动；插件通过宿主通道访问硬件。

主要功能：

- 静音 / 均衡 / 性能 / 最佳（自动调校结果）/ 定制模式，模式切换自动映射到 MROToolkit 的性能档位（OEM Base 0/1/2/3）；
- CPU：STAPM、Slow、Fast、Tctl 温度墙、全核 Curve Optimizer（CO）；
- GPU：核心锁频、核心电压/频率偏移（+Offset）；
- 实时遥测（温度、功耗、频率、风扇、电压、显存、内存）与 60 秒温度曲线；
- 开机自动应用、3 分钟稳定保护、安全模式回退；
- 自动调校（CPU 15–65 W 扫描、GPU 锁频/偏移扫描，保存为「最佳」模式）；
- 基准测试（CPU 单核/多核/全套、GPU 30 秒、压力测试）；
- 主程序 ↔ 插件双向同步：主程序切换模式或编辑自定义档时，插件跟随更新；插件应用设置时，同步写回主程序自定义档。

## 3. 安装

> CCXEnhanced 二进制要求 MROToolkit 主程序集版本为 `0.1.1.0`。本仓库构建出的宿主即为 `0.1.1.0`。

1. 安装 .NET 10 SDK（仅构建宿主时需要）。
2. 在本仓库根目录构建宿主。alpha9 桌面项目依赖固定的 TopLapRGB 源码，可先准备上游 CI 使用的提交 `4b0c154f5494e5fdd0dec4a5da6e2ba59ed1a511`，再执行：

   ```powershell
   dotnet publish source/Desktop/MROToolkit.csproj -c Release -o ci-publish `
     -p:TopLapRgbRoot="C:\path\to\TopLapRGB\" -p:NoWarn=WFO1000%3BCA1416
   ```

   上游 `0.1.1alpha9` 还会要求 `Microsoft.AspNetCore.App 10.0` 运行时；仅安装 .NET Desktop Runtime 不足以启动该版本的宿主。
3. 先完全退出正在运行的 MROToolkit：点击界面左下角「退出」。**只点窗口右上角关闭按钮只是最小化/隐藏到托盘，不会退出进程。**
4. 将第 2 步输出目录（上例为 `ci-publish`）中需要更新的文件复制到现有 MROToolkit 安装目录（通常为 `C:\Program Files\MROToolkit`），**保留**安装目录原有的 `Assets`、`Fonts`、`GCU`、`Language`、`Resources`、`PawnIO`、`UWACPIDriver` 等目录。只更新本 fork 修改过的宿主文件时，至少需要替换 `MROToolkit.dll`（连同同名的 `.pdb` 便于排查）；不要用整个发布目录覆盖官方安装目录中已有的 `TopLapRgb`、`PawnIO` 等资源布局。
5. 将 `release/CCXEnhanced` 整个目录复制为 `<MROToolkit安装目录>\Plugins\CCXEnhanced`。
6. 重新启动 MROToolkit，左侧导航出现「CCX 增强」即安装成功。

插件运行数据位于 `%ProgramData%\MROToolkit\Plugins\CCXEnhanced\`：`config.json`（模式、开机应用、自定义/最佳设置）、`helper.log`、`bench.json`（测试历史）。

### 关于 GCU 与 EC 直控

MROToolkit 推荐连接官方 `GCUBridge` 服务（端口 13688）；它提供完整的风扇/控制模式能力。若本机没有安装 GCU 服务，MROToolkit 启动时会提示「GCU 连接失败」，选择「是」可切换到本机 EC 直控模式，并在配置中写入 `gcu_ec_direct=1`。两种模式下 CCXEnhanced 的 CPU/GPU 调校与遥测都可工作。

## 4. 卸载

1. 点击 MROToolkit 左下角「退出」完全退出程序。
2. 删除 `<安装目录>\Plugins\CCXEnhanced`。
3. 如不再需要插件设置与历史，删除 `%ProgramData%\MROToolkit\Plugins\CCXEnhanced`。
4. 如需恢复官方宿主，可用自己备份的官方 MROToolkit 程序文件覆盖安装目录。注意：插件写入的 `custom1` 自定义档参数（CPU PL/温度墙、GPU 超频等）已同步保存在 `%APPDATA%\MROToolkit\config.json` 与 `%ProgramData%\MROToolkit\config.json` 中，恢复后请在「自定义性能」页确认或重新设置。

## 5. 调试与日志

- 默认配置 `log_level=error` 时，宿主 `[plugin]` 信息级日志不会写入主日志。调试时可在启动前设置环境变量：

  ```powershell
  $env:LMECHREVO_LOG_LEVEL = 'all'
  & 'C:\Program Files\MROToolkit\MROToolkit.exe'
  ```

- 主日志：`%APPDATA%\MROToolkit\log.txt`；插件日志：`%ProgramData%\MROToolkit\Plugins\CCXEnhanced\helper.log`。

## 6. 兼容性与风险提示

- 本仓库只包含 MROToolkit 宿主修改与 CCXEnhanced 二进制，不包含 CCXEnhanced 插件源码，也不包含反编译的机械革命控制中心代码。
- CCXEnhanced 通过 MROToolkit 的 PawnIO/RyzenSMU、NVAPI 和 nvidia-smi 通道工作，不安装 WinRing0 等驱动；但 PawnIO/RyzenSMU 仍属内核级硬件访问，**无法保证不被 Easy Anti-Cheat 等反作弊系统检测**，在带反作弊的游戏中启用调校的风险由使用者自行承担。
- 自动调校与压力测试会让 CPU 运行在 15–65 W、GPU 锁定最高 2550 MHz 并叠加最高 +250 MHz 偏移，请确保外接电源与散热正常。
- 上游 MROToolkit 更新会覆盖本 fork 的宿主文件（官方安装器更新后插件宿主功能会丢失），更新后需要重新构建/安装本 fork。
- MROToolkit 源码许可为 GPL-3.0-only；`release/CCXEnhanced/` 内第三方 DLL（Vortice、SharpGen.Runtime、System.IO.Hashing 等）版权归各自作者所有，遵循其各自许可。

## 7. 历史验证情况（V2 更新前）

- 合并了插件宿主的 `0.1.1alpha9` 宿主在 Windows 11 / .NET SDK 10.0.405 下编译通过（0 错误）。
- 在官方 `0.1.1alpha9` 安装版（程序集版本 `0.1.1.0`）上实测：合并后的宿主成功加载 `CCXEnhanced 0.1.1.0`，「CCX 增强」页面可以打开，调校控件与读数正常，「重新读取当前状态」可用；开机自动应用成功（CO=-30、STAPM 40W、Slow 44W、Fast 48W、Tctl 90°C、GPU 锁频 2610MHz），并通过 3 分钟稳定检查后解除保护标记。
- 警告：官方 alpha9 安装器会覆盖 `MROToolkit.dll`，导致本 fork 的插件宿主丢失；重新安装或升级官方版本后，需要用本仓库源码重新构建并部署宿主。
