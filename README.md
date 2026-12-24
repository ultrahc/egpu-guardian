# eGPU Guardian — 外接显卡监测与无重启热修复守护

![PowerShell](https://img.shields.io/badge/PowerShell-5.1%2B-5391FE?logo=powershell)
![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D4?logo=windows)
![Zero Dependency](https://img.shields.io/badge/dependencies-none-0e9f6e)
![License](https://img.shields.io/badge/license-MIT-2b6de8)

面向 **MacBook Pro A1707 Boot Camp（Windows 10/11）+ 雷电 3 eGPU 盒** 的轻量守护工具：持续监测外接 NVIDIA 显卡是否被正确枚举、驱动是否在线、PCIe 链路与温度负载；一旦掉卡，按 L0→L2 逐级自动热修复，**全程不重启 Windows**。软件修不了的情况会明确告诉你需要给盒子物理断电，而不是让你白重启电脑。

零第三方依赖，只需要系统自带的 PowerShell 5.1、PnP 命令与 `nvidia-smi`。

---

## 适用硬件（重要）

本工具按以下硬件特征识别目标设备，不是通用显卡监测器：

| 锚点 | 含义 |
|---|---|
| `VEN_10DE` + `Display` / NVIDIA 名称 | 盒内 NVIDIA 显卡 |
| `VEN_8086&DEV_15D2` | Mac 端 Intel 雷电 3 主机控制器（预期 2 个） |
| `VEN_8086&DEV_1578&SUBSYS_00011458` | eGPU 盒端雷电桥（Gigabyte 子厂商 ID） |

换用其他型号的雷电盒时，盒桥判定可能失效，但显卡状态监测与 L0/L1 修复仍可工作；需要调整上述 ID 时直接编辑 `eGPU-Guardian.ps1` 的 `Get-GuardianState` 函数。

---

## 快速开始

1. 下载本仓库全部文件到任意文件夹（保持在同一目录）
2. 双击 **`start.bat`** —— 自动请求管理员权限、启动后台守护服务、打开浏览器仪表盘
3. 浏览器访问 `http://127.0.0.1:18765/`
4. 需要停止时双击 **`stop.bat`**

> `start.bat` 默认巡检间隔 15 秒、监听端口 `18765`。要改端口或间隔，请直接调用 PowerShell 脚本（见下）。

---

## 命令行模式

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
| **L0** | `pnputil /scan-devices` 重扫 PnP | 临时枚举丢失 |
| **L1** | 启用异常设备节点 + 重装 DriverStore 中的 `nv_dispsi.inf` | 设备被禁用、驱动未加载、`ConfigManagerErrorCode` 非 0 |
| **L2** | 禁用再启用 Mac 端雷电 3 主机控制器，随后重扫 | 雷电链路状态卡死 |
| **L3** | 判定为盒内 PCIe 下游 / 供电故障，输出物理断电步骤 | 软件无法替代，明确告知**不要重启电脑** |

自动修复有 60 秒冷却时间，避免反复触发设备复位。

### 健康状态四态

| 状态 | 含义 |
|---|---|
| `OK` | 显卡已枚举、无错误码、`nvidia-smi` 正常 |
| `DEGRADED` | 显卡已枚举但驱动 / 设备状态异常 |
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

运行时在脚本所在目录生成：

- `state.json` — 最新一次状态快照
- `logs/guardian.jsonl` — 结构化事件流（JSON Lines）
- `logs/guardian.log` — 纯文本事件日志

这三个路径已写入 `.gitignore`，**本机硬件实例 ID、驱动版本、温度等运行数据不会进入仓库**。日志文件无限增长，长期运行可定期手工清理。

---

## 常见问题

**Q：必须管理员权限吗？**
需要。`Disable-PnpDevice` / `Enable-PnpDevice` 和 `pnputil` 都要求提权，`start.bat` 会自动请求。

**Q：执行热修复会重启电脑吗？**
不会。L0–L2 全部是设备节点级复位，L3 只给物理断电指引。

**Q：盒内显卡彻底不亮，工具能修好吗？**
如果盒端雷电桥也不在线，属于盒子供电或雷电线问题，软件无能为力；工具会直接给出排查顺序（盒电源 → 另一雷电 3 口 → 换 40Gbps 线 → 开盒重插卡）。

**Q：换机器 / 换显卡盒怎么改？**
改 `eGPU-Guardian.ps1` 中 `Get-GuardianState` 里的 `VEN_8086&DEV_15D2` 与 `VEN_8086&DEV_1578&SUBSYS_00011458` 锚点，以及 `Invoke-GuardianRepair` 中 L1 的 `nv_dispsi.inf`（AMD 显卡需自行替换对应 INF 与设备枚举条件）。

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
| HttpListener | .NET 自带的轻量 HTTP 服务，这里只用来给本机浏览器提供仪表盘 |

---

## License

MIT © 2026 Hugo Boost
