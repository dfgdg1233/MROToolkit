# MROToolkit 插件宿主修改与 CCXEnhanced 发行包

本 fork 基于 [xmsjx/MROToolkit](https://github.com/xmsjx/MROToolkit)（GPL-3.0-only），在上游 `0.1.0` 源码上增加了通用插件宿主与宿主调校桥接。
`release/CCXEnhanced/` 是可直接安装的 `CCXEnhanced` 插件二进制发行包；插件源码不包含在本仓库中。

## 1. 宿主改动

- `source/Desktop/Plugins/PluginContracts.cs`：定义 `IPlugin`、`IPluginHost` 及模式、传感器、调校相关的数据类型。
- `source/Desktop/Plugins/PluginManager.cs`：
  - 从程序目录 `Plugins/<目录>/<目录>.dll` 扫描并加载插件（`AssemblyLoadContext`），依赖从插件目录解析；
  - 为每个插件创建数据目录 `%ProgramData%\MROToolkit\Plugins\<插件 Id>`；
  - 轮询宿主当前性能模式并通知插件，提供 OEM 基础档位切换（0 办公 / 1 游戏 / 2 野兽 / 3 自定义）；
  - 提供传感器读取、Ryzen SMU 功耗墙读写、全核 CO、GPU 偏移与显存/核心锁频的桥接；
  - 插件写入成功后，同步更新 MROToolkit 当前自定义档配置（`Pl1=STAPM`、`Pl2=Slow`、`Pl4=Fast`、`TccTarget`、`GpuCoreOffset`/`GpuOverclockOn`）。
- `App.xaml.cs`、`MainWindow.xaml(.cs)`、`MainWindow.Pages.cs`：启动时加载插件、动态添加导航按钮、插件页面宿主、退出时关闭插件。
- `Services/CpuTuningService.cs`：新增 `Changed` 事件，用于主程序与插件之间的 CO/调校状态同步。
- `MROToolkit.csproj`：版本提升为 `0.1.1`（程序集版本 `0.1.1.0`），与当前 `CCXEnhanced` 插件二进制所引用的 MROToolkit 程序集版本一致。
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
2. 在本仓库根目录构建宿主：

   ```powershell
   dotnet build source/Desktop/MROToolkit.csproj -c Release -p:EnableSourceControlManagerQueries=false
   ```

   `EnableSourceControlManagerQueries=false` 用于本地采用 SHA-256 对象格式的 Git 仓库；普通克隆可省略。
3. 先完全退出正在运行的 MROToolkit：点击界面左下角「退出」。**只点窗口右上角关闭按钮只是最小化/隐藏到托盘，不会退出进程。**
4. 将第 2 步输出目录（`source/Desktop/bin/Release/net10.0-windows10.0.19041.0`）中的文件覆盖到现有 MROToolkit 安装目录（通常为 `C:\Program Files\MROToolkit`），**保留**安装目录原有的 `Assets`、`Fonts`、`GCU`、`Language`、`Resources`、`PawnIO`、`UWACPIDriver` 等目录。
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

## 7. 验证情况

- 宿主在 Windows 11 / .NET 10 下编译通过（0 错误），在 `reveng\fork_test` 以合并后的 0.1.1alpha5 运行资源启动，成功加载 CCXEnhanced 并完成开机自动应用；
- 官方安装版 0.1.1alpha5（程序集版本同为 0.1.1.0）也能加载该插件，已实测模式切换、调校、CO、GPU 锁频/偏移、遥测、基准测试、自动调校与退出清理。
