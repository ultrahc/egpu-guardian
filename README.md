# eGPU Guardian — 外接显卡监测与无重启热修复守护

![Version](https://img.shields.io/badge/version-v2.0.0-2b6de8)
![PowerShell](https://img.shields.io/badge/PowerShell-5.1%2B-5391FE?logo=powershell)
![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D4?logo=windows)
![License](https://img.shields.io/badge/license-MIT-0e9f6e)

面向 **MacBook Pro A1707 Boot Camp（Windows 10/11）+ 雷电 3 eGPU 盒** 的轻量守护工具：持续监测外接 NVIDIA 显卡是否被正确枚举、驱动是否在线、PCIe 链路与温度负载；一旦掉卡，按 L0→L2 逐级自动热修复，**全程不重启 Windows**。软件修不了的情况会明确告诉你需要给盒子物理断电，而不是让你白重启电脑。

v2.0.0 新增 **托盘常驻 EXE + 一键安装器 + 强化热修复链**，并提供完全零依赖的 PowerShell 脚本模式作为备选。

---

## 下载

| 文件 | 说明 |
|---|---|
| `eGPU-Guardian-Setup.exe` | **推荐**：一键安装器，自动装到 `%LOCALAPPDATA%\eGPU-Guardian` 并注册开机自启 |
| `egpu-guardian-v2.0.0-portable.zip` | 免安装便携版：EXE + 核心脚本 + 看板 + 启动/停止脚本 |

GitHub Release 页面：https://github.com/ultrahc/egpu-guardian/releases/latest

---

## 运行前提（重要）

| 模式 | 运行要求 |
|---|---|
| **托盘 EXE（v2.0 默认）** | Windows 10/11 x64 + **.NET 10 Desktop Runtime (x64)**；EXE 为框架依赖单文件，未内置 .NET 运行时 |
| **脚本模式（start.bat）** | **零第三方依赖**，仅需系统自带 PowerShell 5.1、PnP 命令与 `nvidia-smi` |

如果目标机器未安装 .NET 10 Desktop Runtime，请改用脚本模式，或先从微软官网安装运行时再运行安装器。

---

## 快速开始

### 方式 A：一键安装器（推荐）

1. 下载并双击 **`eGPU-Guardian-Setup.exe`**（自动请求管理员权限）
2. 自动完成：解压到 `%LOCALAPPDATA%\eGPU-Guardian` → 注册登录自启计划任务 → 启动托盘守护 → 打开看板
3. 浏览器访问 `http://127.0.0.1:18765/`
4. 卸载：运行安装目录下的 **`uninstall.bat`**（或托盘右键「退出守护」后删除目录）

托盘常驻图标按健康状态变色：绿色正常 / 橙色驱动或链路异常 / 红色需盒体断电 / 蓝色启动中。右键菜单提供「立即检测」「立即热修复（不重启）」「打开看板」「开机自启」「退出守护」。

### 方式 B：免安装脚本模式

1. 下载便携版 zip 或本仓库文件到同一目录
2. 双击 **`start.bat`** —— 自动提权、启动后台守护、打开看板
3. 停止时双击 **`stop.bat`**

> 默认巡检间隔 15 秒、监听端口 `18765`（仅绑定 `127.0.0.1`）。

---

## v2.0.0 新特性

| 项 | v1.0.0 | v2.0.0 |
|---|---|---|
| 守护形态 | PowerShell 服务进程 | **托盘常驻 EXE**，状态图标 + 右键菜单 + 单实例互斥 |
| 巡检方式 | 每轮派生子进程 | **原生 WMI 查询**；`nvidia-smi` 每 4 轮刷新一次并缓存，避免被安全策略节流 |
| 健康判据 | 同时要求 `nvidia-smi` 成功 | **以 WMI 设备状态 / 故障码为准**，`nvidia-smi` 仅作展示，避免驱动刚启动误判 |
| Code 22 处理 | `Enable-PnpDevice` | 改用 `pnputil /enable-device` |
| 驱动异常修复 | 启用设备 + 重装 INF | 增加 **重建设备树**（`/remove-device` + `/add-driver /install`） |
| 就绪等待 | 固定 2 秒 | **多轮等待**（每轮 3 秒，最多 3–4 轮） |
| 日志 | 起止与结果事件 | 新增 `STATE_CHANGE` / `REPAIR_STEP`，逐步记录每级修复后的状态与故障码 |
| 自启任务 | 基础注册 | 增加异常自动重启 3 次、电池供电也启动、365 天执行上限 |

---

## 适用硬件（重要）

本工具按以下硬件特征识别目标设备，不是通用显卡监测器：

| 锚点 | 含义 |
|---|---|
| `VEN_10DE` + `Display` / NVIDIA 名称 | 盒内 NVIDIA 显卡 |
| `VEN_8086&DEV_15D2` | Mac 端 Intel 雷电 3 主机控制器（预期 2 个） |
| `VEN_8086&DEV_1578&SUBSYS_00011458` | eGPU 盒端雷电桥（Gigabyte 子厂商 ID） |

换用其他型号的雷电盒时，盒桥判定可能失效，但显卡状态监测与 L0/L1 修复仍可工作；需要调整上述 ID 时同时编辑 `src/Program.cs`（`GetGuardianStateNative`）和 `eGPU-Guardian.ps1`（`Get-GuardianState`）。

---

## 命令行模式

### 托盘 EXE

```bat
eGPU-Guardian.exe            :: 启动托盘守护（默认）
eGPU-Guardian.exe -install   :: 注册开机自启、停止旧实例、启动守护、打开看板
eGPU-Guardian.exe -uninstall :: 移除开机自启并通知旧实例退出
```

### 核心修复脚本

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\eGPU-Guardian.ps1 -Mode Once
```

| `-Mode` | 作用 |
|---|---|
| `Server` | 默认：启动 HTTP 守护 + 定时巡检与自动热修复 |
| `Once` / `Status` | 检测一次，输出 JSON 状态 |
| `Repair` | 立即执行一次热修复，输出步骤报告 |
| `InstallTask` | 注册登录自启计划任务（管理员权限） |
| `UninstallTask` | 移除自启计划任务 |

可选参数：

| 参数 | 默认值 | 说明 |
|---|---|---|
| `-Interval` | `15` | 巡检间隔（秒） |
| `-Port` | `18765` | 本地监听端口，仅绑定 `127.0.0.1` |
| `-NoRepair` | 关 | 只监测、不自动修复 |
| `-SkipThunderboltReset` | 关 | 跳过 L2 雷电控制器热复位 |

---

## 修复策略（逐级升级，不重启系统）

| 层级 | 动作 | 覆盖范围 |
|---|---|---|
| **L0** | `pnputil /scan-devices` 重扫 PnP + 3 轮就绪等待 | 临时枚举丢失、驱动延迟加载 |
| **L1** | Code 22 用 `pnputil /enable-device`；其余异常执行 `/remove-device` 重建设备树 + 重装 DriverStore 中的 `nv_dispsi.inf` | 设备被禁用、驱动未加载或故障码非 0 |
| **L2** | 禁用再启用 Mac 端雷电 3 主机控制器，随后重扫 + 4 轮就绪等待 | 雷电链路状态卡死 |
| **L3** | 判定为盒内 PCIe 下游 / 供电故障，输出物理断电步骤 | 软件无法替代，明确告知**不要重启电脑** |

自动修复有 60 秒冷却时间，避免反复触发设备复位；每级执行结果写入 `REPAIR_STEP` 事件。

### 健康状态四态

| 状态 | 含义 |
|---|---|
| `OK` | 设备状态 `OK` 且 `ConfigManagerErrorCode = 0` |
| `DEGRADED` | 显卡已枚举但驱动 / 设备状态异常（含 Code 1/18/22/28/31/43 中文解读） |
| `FAULT` | 显卡与盒端雷电桥均未枚举 |
| `HARDWARE_ACTION_REQUIRED` | 盒桥在线但盒内显卡未枚举 → 需拔盒电源 + 雷电线放电 30 秒，先上电再热插 |

---

## 本地 API

服务只在 `127.0.0.1` 监听，不对外网开放。

| 端点 | 方法 | 说明 |
|---|---|---|
| `/` | GET | 仪表盘页面 |
| `/api/status` | GET | 当前状态 + 最近 12 条事件 |
| `/api/history?n=60` | GET | 最近 N 条事件（上限 200） |
| `/api/repair` | POST | 立即执行热修复 |
| `/api/interval` | POST | 修改巡检间隔，body 为 `sec=30` |
| `/api/shutdown` | POST | 停止守护服务 |

---

## 数据与日志

安装器模式下数据位于 `%LOCALAPPDATA%\eGPU-Guardian\`，脚本模式下位于脚本所在目录：

- `state.json` — 最新一次状态快照
- `logs/guardian.jsonl` — 结构化事件流（JSON Lines）
- `logs/guardian.log` — 纯文本事件日志

这三个路径已写入 `.gitignore`，**本机硬件实例 ID、驱动版本、温度等运行数据不会进入仓库**。日志文件无限增长，长期运行可定期手工清理。

---

## 从源码构建

```bash
dotnet build src/eGPU-Guardian.csproj -c Release
```

- C# 托盘守护：`src/Program.cs`，目标框架 `net10.0-windows`，依赖 `System.Management 9.0.0`
- 安装器打包材料在 `pkg/`：`install.bat` / `uninstall.bat` / `config.txt`（7-Zip SFX 配置）

---

## 常见问题

**Q：必须管理员权限吗？**
需要。设备启用、重建节点与驱动重装都要求提权，安装器与 `start.bat` 会自动请求。

**Q：执行热修复会重启电脑吗？**
不会。L0–L2 全部是设备节点级复位，L3 只给物理断电指引。

**Q：双击 EXE 提示缺少 .NET 运行时怎么办？**
安装 .NET 10 Desktop Runtime (x64)，或改用零依赖的脚本模式（`start.bat`）。

**Q：盒内显卡彻底不亮，工具能修好吗？**
如果盒端雷电桥也不在线，属于盒子供电或雷电线问题，软件无能为力；工具会直接给出排查顺序（盒电源 → 另一雷电 3 口 → 换 40Gbps 线 → 开盒重插卡）。

**Q：换机器 / 换显卡盒怎么改？**
改 `src/Program.cs` 与 `eGPU-Guardian.ps1` 中的雷电控制器 / 盒桥硬件 ID，以及 L1 的 `nv_dispsi.inf`（AMD 显卡需自行替换对应 INF 与设备枚举条件）。

---

## 术语补完

| 词 | 一句话讲清 |
|---|---|
| eGPU | 外接显卡：通过雷电/USB4 线连到笔记本的独立显卡盒 |
| Boot Camp | 苹果官方在 Intel Mac 上安装 Windows 的工具（术语补完：让 Mac 能双系统跑 Windows 的「翻译官」） |
| 雷电 3（Thunderbolt 3） | 40Gbps 高速接口，能同时传 PCIe 显卡数据、供电和显示器信号 |
| PnP（Plug and Play） | 即插即用：Windows 自动发现并配置新硬件的机制 |
| PnP 重扫 | 让 Windows 重新点一遍硬件清单，看看有没有设备重新冒出来 |
| `nvidia-smi` | NVIDIA 官方命令行工具，用来读显卡驱动、显存、温度、利用率 |
| DriverStore | Windows 存放所有已认证驱动包的系统仓库 |
| `ConfigManagerErrorCode` | 设备管理器里的「错误代码」，0 表示正常，其他数字代表具体故障 |
| `InstanceId` | Windows 给每台硬件设备分配的唯一身份证号 |
| WMI | Windows Management Instrumentation：Windows 自带的「硬件状态查询接口」 |
| 托盘常驻 | 程序最小化到任务栏右下角图标，不占窗口，右键即可操作 |
| 单实例互斥（Mutex） | 系统级的「只准开一个」门锁，防止重复双击启动两个守护 |
| SFX 自解压 | 把压缩包和解压执行程序拼成一个 exe，双击自动解压并运行安装脚本 |
| 框架依赖单文件 | 只把程序本身打成一个 exe，运行时库需要目标机器预先安装 |
| HttpListener | .NET 自带的轻量 HTTP 服务，这里只用来给本机浏览器提供仪表盘 |

---

## License

MIT © 2026 Hugo Boost
