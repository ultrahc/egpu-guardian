using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace eGPUGuardian
{
    internal static class Program
    {
        private static readonly string Root = AppContext.BaseDirectory;
        private static readonly string Ps1 = Path.Combine(Root, "eGPU-Guardian.ps1");
        private static readonly string Dashboard = Path.Combine(Root, "dashboard.html");
        private static readonly string StateFile = Path.Combine(Root, "state.json");
        private static readonly string LogDir = Path.Combine(Root, "logs");
        private static readonly string LogJsonl = Path.Combine(LogDir, "guardian.jsonl");
        private static readonly string LogText = Path.Combine(LogDir, "guardian.log");
        private const int Port = 18765;
        private const string TaskName = "eGPU Guardian";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Regex NvidiaNameRx = new Regex("GeForce|RTX|GTX|Quadro|Tesla|NVIDIA|VGA", RegexOptions.IgnoreCase);

        private static NotifyIcon _tray;
        private static ToolStripMenuItem _statusItem;
        private static ToolStripMenuItem _startupItem;
        private static HttpListener _listener;
        private static readonly Dictionary<string, Icon> Icons = new Dictionary<string, Icon>();

        private static string _lastStateJson = "{\"health\":\"BOOT\",\"reason\":\"正在检测\",\"gpu\":{\"name\":\"\",\"driverVersion\":\"\",\"tempC\":\"\"},\"thunderbolt\":{\"hostControllers\":0,\"boxBridge\":0,\"hostOk\":false},\"intervalSec\":15,\"ts\":\"\"}";
        private static string _lastHealth = "BOOT";
        private static DateTime _lastRepair = DateTime.MinValue;
        private static int _intervalSec = 15;
        private static bool _shuttingDown;
        private static readonly object repairLock = new object();

        // nvidia-smi 低频刷新缓存（巡检不派生 PowerShell 子进程，避免被安全策略节流）
        private static int _checkCount;
        private static bool _smiOk;
        private static string _smiDriver = "", _smiVram = "", _smiPciBus = "", _smiLinkGen = "", _smiLinkWidth = "", _smiTempC = "", _smiUtilPct = "";

        private sealed class PnpDeviceInfo
        {
            public string Id = "";
            public string Name = "";
            public string Status = "";
            public uint Code = 999;
            public string PnpClass = "";
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (mode == "-uninstall")
            {
                UninstallTask();
                PostShutdown();
                return 0;
            }
            if (mode == "-install")
            {
                InstallTask();
                PostShutdown();
                StartSelf();
                OpenDashboard();
                return 0;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "eGPU_Guardian_SingleInstance", out createdNew))
            {
                if (!createdNew) return 0;

                if (!Directory.Exists(LogDir)) Directory.CreateDirectory(LogDir);
                LoadCachedSmi();
                BuildIcons();
                BuildTray();
                WriteEvent("INFO", "START", "eGPU Guardian EXE 已启动 (托盘常驻, 原生WMI巡检)");

                Task.Run(() => HttpLoop());
                Task.Run(() => MonitorLoop());

                Application.Run();

                _shuttingDown = true;
                try { _listener?.Stop(); } catch { }
                try { _tray.Visible = false; _tray.Dispose(); } catch { }
                foreach (var ic in Icons.Values) { try { ic.Dispose(); } catch { } }
                return 0;
            }
        }

        private static void LoadCachedSmi()
        {
            try
            {
                if (!File.Exists(StateFile)) return;
                using (var doc = JsonDocument.Parse(File.ReadAllText(StateFile, Encoding.UTF8)))
                {
                    var gpu = doc.RootElement.GetProperty("gpu");
                    _smiOk = gpu.TryGetProperty("smiOk", out var ok) && ok.GetBoolean();
                    _smiDriver = GetStr(gpu, "driverVersion");
                    _smiVram = GetStr(gpu, "vramMiB");
                    _smiPciBus = GetStr(gpu, "pciBus");
                    _smiLinkGen = GetStr(gpu, "linkGen");
                    _smiLinkWidth = GetStr(gpu, "linkWidth");
                    _smiTempC = GetStr(gpu, "tempC");
                    _smiUtilPct = GetStr(gpu, "utilPct");
                }
            }
            catch { }
        }

        private static string GetStr(JsonElement obj, string name)
        {
            return obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
        }

        private static void RefreshSmi()
        {
            try
            {
                var psi = new ProcessStartInfo("nvidia-smi",
                    "--query-gpu=name,driver_version,memory.total,pci.bus_id,pcie.link.gen.current,pcie.link.width.current,temperature.gpu,utilization.gpu --format=csv,noheader,nounits")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    string line = (p.StandardOutput.ReadToEnd() ?? "").Split('\n')[0].Trim();
                    p.WaitForExit(5000);
                    var f = line.Split(',').Select(x => x.Trim()).ToArray();
                    if (f.Length >= 8 && !line.Contains("failed", StringComparison.OrdinalIgnoreCase) &&
                        !line.Contains("permission", StringComparison.OrdinalIgnoreCase))
                    {
                        _smiDriver = f[1]; _smiVram = f[2]; _smiPciBus = f[3];
                        _smiLinkGen = f[4]; _smiLinkWidth = f[5]; _smiTempC = f[6]; _smiUtilPct = f[7];
                        _smiOk = true;
                        return;
                    }
                }
            }
            catch { }
            _smiOk = false;
        }

        private static JsonObject GetGuardianStateNative()
        {
            var devices = new List<PnpDeviceInfo>();
            using (var searcher = new ManagementObjectSearcher("SELECT DeviceID,Name,Status,ConfigManagerErrorCode,PNPClass FROM Win32_PnPEntity"))
            using (var coll = searcher.Get())
            {
                foreach (ManagementObject obj in coll)
                {
                    try
                    {
                        devices.Add(new PnpDeviceInfo
                        {
                            Id = obj["DeviceID"] as string ?? "",
                            Name = obj["Name"] as string ?? "",
                            Status = obj["Status"] as string ?? "",
                            Code = obj["ConfigManagerErrorCode"] is uint u ? u : 999u,
                            PnpClass = obj["PNPClass"] as string ?? ""
                        });
                    }
                    catch { }
                }
            }

            var nvidia = devices.Where(d =>
                d.Id.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (NvidiaNameRx.IsMatch(d.Name) || d.PnpClass == "Display")).ToList();
            var gpu = nvidia.FirstOrDefault(d => d.PnpClass == "Display" || NvidiaNameRx.IsMatch(d.Name));

            int tbHost = devices.Count(d => d.Id.IndexOf("VEN_8086&DEV_15D2", StringComparison.OrdinalIgnoreCase) >= 0);
            int boxBridge = devices.Count(d => d.Id.IndexOf("VEN_8086&DEV_1578&SUBSYS_00011458", StringComparison.OrdinalIgnoreCase) >= 0);
            int tbOk = devices.Count(d => d.Id.IndexOf("VEN_8086&DEV_15D2", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                          d.Status == "OK" && d.Code == 0);

            bool present = gpu != null;
            uint code = present ? gpu.Code : 999u;
            string devStatus = present ? gpu.Status : "Absent";

            string health = "OK";
            string reason = "eGPU 已正常枚举并加载";
            string actionHint = "";

            if (!present)
            {
                if (boxBridge > 0)
                {
                    health = "HARDWARE_ACTION_REQUIRED";
                    reason = "雷电链路与 eGPU 盒控制芯片在线，但盒内显卡未被枚举（盒内 PCIe 下游未训练）";
                    actionHint = "软件热修复无法替代盒内供电/PCIe 复位：给 eGPU 盒断电 30 秒（拔电源+拔雷电线），先上电等 5 秒再插雷电线；无需重启电脑。";
                }
                else
                {
                    health = "FAULT";
                    reason = "eGPU 显卡与盒端雷电桥均未被枚举（雷电链路或盒子供电异常）";
                    actionHint = "检查盒子电源、雷电 3 线与电脑另一 Thunderbolt 3 口；无需重启电脑。";
                }
            }
            else if (code != 0 || devStatus != "OK")
            {
                health = "DEGRADED";
                string codeText = code switch
                {
                    1 => "设备无法启动(Code 1)",
                    18 => "驱动未正确安装(Code 18)",
                    22 => "设备被禁用(Code 22)",
                    28 => "未安装驱动(Code 28)",
                    31 => "驱动无法加载(Code 31)",
                    43 => "设备报错(Code 43)",
                    _ => "故障码 " + code
                };
                reason = $"显卡已枚举但驱动/设备状态异常：{codeText}, Status={devStatus}, nvidia-smi={_smiOk}";
                actionHint = "可执行热修复：启用设备节点 + 重建设备树 + 重装 DriverStore 中的 NVIDIA 驱动。";
            }

            return new JsonObject
            {
                ["ts"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["health"] = health,
                ["reason"] = reason,
                ["actionHint"] = actionHint,
                ["intervalSec"] = _intervalSec,
                ["gpu"] = new JsonObject
                {
                    ["present"] = present,
                    ["name"] = present ? gpu.Name : "",
                    ["instanceId"] = present ? gpu.Id : "",
                    ["status"] = devStatus,
                    ["problemCode"] = (int)code,
                    ["driverVersion"] = _smiDriver,
                    ["vramMiB"] = _smiVram,
                    ["pciBus"] = _smiPciBus,
                    ["linkGen"] = _smiLinkGen,
                    ["linkWidth"] = _smiLinkWidth,
                    ["tempC"] = _smiTempC,
                    ["utilPct"] = _smiUtilPct,
                    ["smiOk"] = _smiOk
                },
                ["thunderbolt"] = new JsonObject
                {
                    ["hostControllers"] = tbHost,
                    ["boxBridge"] = boxBridge,
                    ["hostOk"] = tbOk == 2
                }
            };
        }

        private static void BuildIcons()
        {
            Icons["OK"] = MakeIcon(Color.FromArgb(14, 159, 110));
            Icons["DEGRADED"] = MakeIcon(Color.FromArgb(217, 119, 6));
            Icons["FAULT"] = MakeIcon(Color.FromArgb(217, 119, 6));
            Icons["HARDWARE_ACTION_REQUIRED"] = MakeIcon(Color.FromArgb(220, 38, 38));
            Icons["BOOT"] = MakeIcon(Color.FromArgb(43, 109, 232));
        }

        private static Icon MakeIcon(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(new SolidBrush(color), 2, 2, 28, 28);
                g.DrawEllipse(new Pen(Color.White, 2.5f), 8, 8, 16, 16);
                g.FillEllipse(new SolidBrush(Color.White), 14, 14, 4, 4);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        private static void BuildTray()
        {
            _tray = new NotifyIcon
            {
                Icon = Icons["BOOT"],
                Visible = true,
                Text = "eGPU Guardian 启动中…"
            };
            _tray.DoubleClick += (s, e) => OpenDashboard();

            _statusItem = new ToolStripMenuItem("状态检测中…") { Enabled = false };
            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("立即检测", null, (s, e) => Task.Run(() => CheckOnce()));
            menu.Items.Add("立即热修复（不重启）", null, (s, e) => Task.Run(() => RunRepair()));
            menu.Items.Add("打开看板", null, (s, e) => OpenDashboard());
            menu.Items.Add(new ToolStripSeparator());
            _startupItem = new ToolStripMenuItem("开机自启") { Checked = IsTaskInstalled() };
            _startupItem.Click += (s, e) =>
            {
                if (IsTaskInstalled()) UninstallTask(); else InstallTask();
                _startupItem.Checked = IsTaskInstalled();
            };
            menu.Items.Add(_startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出守护", null, (s, e) => Application.Exit());
            _tray.ContextMenuStrip = menu;
        }

        private static void UpdateTray()
        {
            try
            {
                using (var doc = JsonDocument.Parse(_lastStateJson))
                {
                    var root = doc.RootElement;
                    string health = root.TryGetProperty("health", out var h) ? h.GetString() : "BOOT";
                    string gpu = "";
                    string temp = "";
                    if (root.TryGetProperty("gpu", out var g))
                    {
                        if (g.TryGetProperty("name", out var n)) gpu = n.GetString() ?? "";
                        if (g.TryGetProperty("tempC", out var t)) temp = t.GetString() ?? "";
                    }
                    _lastHealth = health;
                    string label = health == "OK" ? "正常" :
                                   health == "DEGRADED" ? "驱动异常" :
                                   health == "FAULT" ? "链路异常" :
                                   health == "HARDWARE_ACTION_REQUIRED" ? "需盒体断电" : "检测中";
                    _tray.Icon = Icons.ContainsKey(health) ? Icons[health] : Icons["BOOT"];
                    _tray.Text = string.IsNullOrEmpty(gpu) ? $"eGPU Guardian - {label}" : $"eGPU Guardian - {label} | {gpu} {temp}C";
                    _statusItem.Text = _tray.Text;
                }
            }
            catch { }
        }

        private static string RunPowerShellArgs(string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass " + args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using (var p = Process.Start(psi))
            {
                var errTask = Task.Run(() => p.StandardError.ReadToEnd());
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException("PowerShell 执行超时");
                }
                string stderr = errTask.GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(stderr) && stdout.IndexOf('{') < 0)
                    return stderr + "\n" + stdout;
                return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            }
        }

        private static string RunPowerShell(string script, int timeoutMs = 120000)
        {
            if (!Directory.Exists(LogDir)) Directory.CreateDirectory(LogDir);
            string tmp = Path.Combine(LogDir, "_tmp_" + Guid.NewGuid().ToString("N") + ".ps1");
            try
            {
                File.WriteAllText(tmp, script, new UTF8Encoding(true));
                return RunPowerShellArgs("-File \"" + tmp + "\"", timeoutMs);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        private static string RunPs1Mode(string mode)
        {
            if (!File.Exists(Ps1)) throw new FileNotFoundException("缺少核心脚本 eGPU-Guardian.ps1", Ps1);
            return RunPowerShellArgs("-File \"" + Ps1 + "\" -Mode " + mode, 180000);
        }

        private static void CheckOnce()
        {
            try
            {
                if (_checkCount++ % 4 == 0) RefreshSmi();
                string candidate = GetGuardianStateNative().ToJsonString();
                string prev = _lastHealth;
                _lastStateJson = candidate;
                try { File.WriteAllText(StateFile, candidate, Utf8); } catch { }
                UpdateTray();
                if (prev != _lastHealth) WriteEvent("INFO", "STATE_CHANGE", "状态变化: " + prev + " -> " + _lastHealth);
                if (_lastHealth != "OK" && (DateTime.Now - _lastRepair).TotalSeconds >= 60)
                {
                    RunRepair();
                }
            }
            catch (Exception ex)
            {
                WriteEvent("ERROR", "MONITOR_ERR", ex.Message);
            }
        }

        private static void RunRepair()
        {
            lock (repairLock)
            {
                _lastRepair = DateTime.Now;
                if (_lastHealth == "OK")
                {
                    CheckOnce();
                    WriteEvent("INFO", "EXE_REPAIR", "eGPU 状态正常，无需修复");
                    return;
                }
                try
                {
                    string json = RunPs1Mode("Repair");
                    int idx = json.IndexOf('{');
                    if (idx >= 0)
                    {
                        string candidate = json.Substring(idx).Trim();
                        using (var doc = JsonDocument.Parse(candidate))
                        {
                            if (doc.RootElement.TryGetProperty("final", out var final))
                            {
                                _lastStateJson = final.GetRawText();
                                UpdateTray();
                            }
                            string msg = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : "修复完成";
                            WriteEvent(doc.RootElement.TryGetProperty("success", out var ok) && ok.GetBoolean() ? "INFO" : "WARN", "EXE_REPAIR", msg);
                        }
                    }
                    else
                    {
                        // 修复脚本受策略阻断时，至少原生刷新一次状态
                        CheckOnce();
                        WriteEvent("WARN", "EXE_REPAIR", "修复脚本无 JSON 输出，已回退原生状态检测");
                    }
                }
                catch (Exception ex)
                {
                    WriteEvent("ERROR", "REPAIR_ERR", ex.Message);
                }
            }
        }

        private static void MonitorLoop()
        {
            while (!_shuttingDown)
            {
                CheckOnce();
                for (int i = 0; i < _intervalSec * 4 && !_shuttingDown; i++) Thread.Sleep(250);
            }
        }

        private static void HttpLoop()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
            }
            catch (Exception ex)
            {
                WriteEvent("ERROR", "HTTP_START_FAIL", ex.Message);
                return;
            }
            while (!_shuttingDown)
            {
                try
                {
                    var ctx = _listener.GetContext();
                    Task.Run(() => Handle(ctx));
                }
                catch { break; }
            }
        }

        private static void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            bool isHead = req.HttpMethod == "HEAD";
            res.Headers.Add("Cache-Control", "no-store");
            string path = req.Url.AbsolutePath;
            string query = req.Url.Query;
            try
            {
                if (path == "/" || path == "/dashboard.html")
                {
                    if (File.Exists(Dashboard))
                        Send(res, File.ReadAllBytes(Dashboard), "text/html; charset=utf-8", isHead);
                    else res.StatusCode = 404;
                }
                else if (path == "/api/status")
                {
                    int n = 12;
                    var payload = "{\"state\":" + _lastStateJson + ",\"history\":" + ReadHistory(n) + "}";
                    Send(res, Utf8.GetBytes(payload), "application/json; charset=utf-8", isHead);
                }
                else if (path == "/api/history")
                {
                    int n = 60;
                    var m = Regex.Match(query, "n=(\\d+)");
                    if (m.Success) n = Math.Clamp(int.Parse(m.Groups[1].Value), 1, 200);
                    Send(res, Utf8.GetBytes(ReadHistory(n)), "application/json; charset=utf-8", isHead);
                }
                else if (path == "/api/repair" && req.HttpMethod == "POST")
                {
                    string body;
                    if (_lastHealth == "OK")
                    {
                        body = "{\"success\":true,\"action\":\"NONE\",\"message\":\"eGPU 状态正常，无需修复\"}";
                    }
                    else
                    {
                        string json = RunPs1Mode("Repair");
                        int idx = json.IndexOf('{');
                        body = idx >= 0 ? json.Substring(idx).Trim() : "{\"success\":false,\"message\":\"修复脚本无输出，请检查安装目录 eGPU-Guardian.ps1\"}";
                        if (idx < 0) CheckOnce();
                    }
                    Send(res, Utf8.GetBytes(body), "application/json; charset=utf-8", isHead);
                }
                else if (path == "/api/interval" && req.HttpMethod == "POST")
                {
                    using (var reader = new StreamReader(req.InputStream, Utf8))
                    {
                        string body = reader.ReadToEnd();
                        var m = Regex.Match(body, "sec=(\\d+)");
                        if (m.Success) _intervalSec = Math.Clamp(int.Parse(m.Groups[1].Value), 5, 600);
                    }
                    Send(res, Utf8.GetBytes("{\"intervalSec\":" + _intervalSec + "}"), "application/json; charset=utf-8", isHead);
                }
                else if (path == "/api/shutdown" && req.HttpMethod == "POST")
                {
                    Send(res, Utf8.GetBytes("{\"ok\":true}"), "application/json; charset=utf-8", isHead);
                    try { res.OutputStream.Close(); } catch { }
                    WriteEvent("INFO", "STOP", "守护服务已手动停止");
                    Application.Exit();
                    return;
                }
                else res.StatusCode = 404;
            }
            catch (Exception ex)
            {
                try
                {
                    res.StatusCode = 500;
                    Send(res, Utf8.GetBytes("{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}"), "application/json; charset=utf-8", isHead);
                }
                catch { }
            }
            try { res.OutputStream.Close(); } catch { }
        }

        private static void Send(HttpListenerResponse res, byte[] bytes, string contentType, bool isHead)
        {
            res.ContentType = contentType;
            res.ContentLength64 = bytes.Length;
            if (!isHead) res.OutputStream.Write(bytes, 0, bytes.Length);
        }

        private static string ReadHistory(int n)
        {
            if (!File.Exists(LogJsonl)) return "[]";
            var lines = File.ReadAllLines(LogJsonl, Encoding.UTF8).Where(x => !string.IsNullOrWhiteSpace(x)).TakeLast(n).ToList();
            var items = new List<string>();
            foreach (var line in lines)
            {
                try { using (var d = JsonDocument.Parse(line)) { items.Add(d.RootElement.GetRawText()); } }
                catch { }
            }
            return "[" + string.Join(",", items) + "]";
        }

        private static void WriteEvent(string level, string action, string message)
        {
            try
            {
                if (!Directory.Exists(LogDir)) Directory.CreateDirectory(LogDir);
                string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string safeMsg = message == null ? "" : message.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'");
                string line = "{\"ts\":\"" + ts + "\",\"level\":\"" + level + "\",\"action\":\"" + action + "\",\"message\":\"" + safeMsg + "\",\"detail\":null}";
                File.AppendAllText(LogJsonl, line + "\n", Utf8);
                File.AppendAllText(LogText, $"[{ts}] [{level}] {action} - {safeMsg}\n", Utf8);
            }
            catch { }
        }

        private static bool IsTaskInstalled()
        {
            try
            {
                string r = RunPowerShell($"(Get-ScheduledTask -TaskName '{TaskName}' -ErrorAction SilentlyContinue) -ne $null", 30000);
                return r.Trim().StartsWith("True");
            }
            catch { return false; }
        }

        private static void InstallTask()
        {
            string exe = Environment.ProcessPath ?? Path.Combine(Root, "eGPU-Guardian.exe");
            string user = Environment.UserName;
            string script =
                "$ErrorActionPreference='Stop';" +
                "$action = New-ScheduledTaskAction -Execute '" + exe.Replace("'", "''") + "';" +
                "$trigger = New-ScheduledTaskTrigger -AtLogOn -User '" + user.Replace("'", "''") + "';" +
                "$principal = New-ScheduledTaskPrincipal -UserId '" + user.Replace("'", "''") + "' -LogonType Interactive -RunLevel Highest;" +
                "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Days 365) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1);" +
                "Register-ScheduledTask -TaskName '" + TaskName + "' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'eGPU Guardian EXE 开机自启守护' -Force | Out-Null;";
            string output = RunPowerShell(script, 60000);
            if (IsTaskInstalled())
            {
                WriteEvent("INFO", "TASK_INSTALL", "已注册开机自启计划任务: " + exe);
            }
            else
            {
                string err = output.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'");
                if (err.Length > 400) err = err.Substring(0, 400);
                WriteEvent("ERROR", "TASK_INSTALL_FAIL", "计划任务注册失败: " + err);
            }
        }

        private static void UninstallTask()
        {
            RunPowerShell($"Unregister-ScheduledTask -TaskName '{TaskName}' -Confirm:$false -ErrorAction SilentlyContinue", 30000);
            WriteEvent("INFO", "TASK_UNINSTALL", "已移除开机自启计划任务");
        }

        private static void StartSelf()
        {
            string exe = Environment.ProcessPath ?? Path.Combine(Root, "eGPU-Guardian.exe");
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch { }
        }

        private static void PostShutdown()
        {
            try
            {
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) })
                {
                    http.PostAsync($"http://127.0.0.1:{Port}/api/shutdown", new System.Net.Http.StringContent("")).GetAwaiter().GetResult();
                }
            }
            catch { }
        }

        private static void OpenDashboard()
        {
            try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{Port}/") { UseShellExecute = true }); }
            catch { }
        }
    }
}
