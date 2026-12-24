// HankPalette.cs - with status indicators
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.Windows;
using System;
using System.Drawing;
using System.Net.Http;
using System.Text;

using System.Windows.Forms;
using SysExc = System.Exception;

[assembly: CommandClass(typeof(Civil3DMcpPlugin.HankPalette))]

namespace Civil3DMcpPlugin;

public static partial class HankPalette
{

    /// <summary>
    /// Optional extension point: one extra row appended to the model config area.
    /// Null in the open-source build, so nothing extra is rendered there.
    /// </summary>
    internal static System.Func<System.Windows.Forms.Panel, System.Drawing.Font, int, System.Windows.Forms.Control?>? AdditionalCfgRowFactory;
    private static PaletteSet ps;
    // 2026-12-06 (field): something still opens the palette right after load even when the user
    // turned the startup switch off. Suppress that first show and log who asked for it, so the
    // preference always wins and the caller ends up in plugin.log.
    internal static DateTime InitUtc = DateTime.UtcNow;
    private static bool startupShowSuppressed;

    /// <summary>
    /// 2026-11-24 (Bro 用户诉求): 面板要像官方「特性」那样记住上次的 位置/尺寸/停靠边。
    /// AutoCAD 的机制是按 PaletteSet 的 GUID 在用户 profile（Profile.aws）里持久化这些状态；
    /// 以前这里传 new Guid() 每次都是新身份，所以永远回到代码默认值。
    /// 这个 GUID 一旦发版就不能再改 —— 改了等于换了一块新面板，用户原有位置全部丢失。
    /// </summary>
    private static readonly Guid PaletteId = new Guid("3F2A8C41-9D6B-4E17-B5A2-7C1E9D4F8B30");
    private static RichTextBox msgs;
    private static TextBox input;
    private static Label statusLbl;
    private static HttpClient hc = NewLocalHttpClient(TimeSpan.FromSeconds(3));
    private static string relayUrl = "http://127.0.0.1:" + PluginRuntime.RelayPort;
    // 2026-11-30 (客户报 0xE5 之后定): 本地回环请求一律不走系统/环境代理。
    // 实测 .NET 8：设了 HTTP_PROXY 时默认 handler 连 127.0.0.1 也会转发出去，
    // 代理回一句中文 -> JsonDocument.Parse 抛「0xE5 is an invalid start of a value」。
    // 面板和 relay 都在本机，走代理毫无意义。
    internal static HttpClient NewLocalHttpClient(TimeSpan timeout)
    {
        var handler = new System.Net.Http.SocketsHttpHandler { UseProxy = false };
        return new HttpClient(handler, true) { Timeout = timeout };
    }

    // 2026-11-30: 错误里带上响应体前 80 字。以前只把 .NET 的字节错误甩给用户，
    // 客户和我都看不出是哪一环、对面回的是什么。
    private static string DescribeBody(string body)
    {
        var s = (body ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
        return s.Length > 80 ? s.Substring(0, 80) + "..." : s;
    }

    internal static System.Text.Json.JsonDocument ParseRelayJson(string body, string what, int status)
    {
        try { return System.Text.Json.JsonDocument.Parse(body); }
        catch (System.Text.Json.JsonException)
        {
            throw new SysExc(Loc.T(
                what + " 返回的不是 JSON（HTTP " + status + "，前 80 字：" + DescribeBody(body) + "）。多半是端口被别的程序占用，或本机代理/安全软件劫持了 127.0.0.1 请求。",
                what + " did not return JSON (HTTP " + status + ", first 80 chars: " + DescribeBody(body) + "). Usually another program holds the port, or a local proxy/VPN is hijacking 127.0.0.1."));
        }
    }


    // 2026-11-02 (P2.5): 信任豁免的「本会话」= CAD 会话（Bro 选 B）。
    // 这个 id 在 CAD 进程启动时生成：关 CAD 再开就换新 id → 豁免自动失效；
    // relay 自己重启不影响（id 在面板这边，不在 relay 内存里）。
    internal static readonly string cadSessionId = Guid.NewGuid().ToString("N").Substring(0, 12);

    // 带会话头的 GET：/trust 系列要能认出是哪一次 CAD 会话
    internal static async System.Threading.Tasks.Task<(bool ok, string body)> RelayGetWithSessionAsync(string path)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, relayUrl + path);
            req.Headers.TryAddWithoutValidation("x-cad-session", cadSessionId);
            using var resp = await hc.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            return (resp.IsSuccessStatusCode, body);
        }
        catch (System.Exception ex)
        {
            return (false, ex.Message);
        }
    }
    private static System.Timers.Timer statusTimer;
    private static long kbLastCheckMs;   // 2026-12-11: 知识库过期复查节流（60s）
    // 2026-09-14: 状态栏拆「base(在线/模式/模型/CAD) + progress(进度)」两段；
    // 进度改成 relay 通过 /replies/stream 实时推送，10s 轮询降级为兜底
    private static string statusBase = "";
    private static string progressText = "";
    private static HttpClient sseHc = NewLocalHttpClient(System.Threading.Timeout.InfiniteTimeSpan);
    private static System.Threading.CancellationTokenSource sseCts;
    private static int waitSeq = 0;

    // 模型配置 UI（2026-08-06 发布版：面板内选模型 + 填 key）
    private static ComboBox providerCbo;
    private static ComboBox modelCbo;
    private static TextBox apiKeyBox;
    private static TextBox baseUrlBox;
    private static TextBox turnsBox;   // 2026-08-10: 工具轮数上限（0=无限）
    private static ComboBox thinkingCbo;   // 2026-11-06: 思考深度（auto/off/low/medium/high/max）

    private static ComboBox projectBox;
    private static Panel cfgPanel;
    private static bool cfgLoaded = false;  // 预设加载完成标记（后续可用）

    // 2026-10-22 (Bro): an explicit entry for the tools pane, so "open it" does not depend on
    // whatever mode the inline view was left in.
    [CommandMethod("HANK_TOOLS")]
    public static void ShowTools()
    {
        try
        {
            Show();
            EnsureToolsViewVisible();
        }
        catch (System.Exception ex)
        {
            PluginLog.Error("Palette", "HANK_TOOLS failed", ex);
            throw;
        }
    }

    /// <summary>
    /// 2026-10-28 (P2.6 S1 接线): 门禁专用入口 —— 把工具页切到指定视图。
    /// 用法（LISP）：(command "HANK_VIEW" "journal")；参数 stream / catalog / workflows / journal / hide。
    /// </summary>
    [CommandMethod("HANK_VIEW")]
    public static void GateSetToolsView()
    {
        var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var pr = doc.Editor.GetString("\nview [stream|catalog|workflows|journal|hide]: ");
        if (pr.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;
        var landed = ApplyGateView(pr.StringResult);
        PluginLog.Info("Palette", "gate view -> " + landed);
    }

    [CommandMethod("HANK_SHOW")]
    public static void Show()
    {
        if (!startupShowSuppressed && (DateTime.UtcNow - InitUtc).TotalSeconds < 8 && !ShowOnStartupEnabled())
        {
            startupShowSuppressed = true;
            PluginLog.Info("Palette", "startup show suppressed (preference=false) caller=" + CallerFrames(4));
            return;
        }
        // 2026-10-11: this entry point failed silently before (callers swallow too),
        // which made "palette does not show" undiagnosable. Log both outcomes.
        try
        {
            if (ps != null && ps.Visible) return;
            BuildUI();
            StartTimers();
            PluginLog.Info("Palette", "palette shown");
            // 2026-11-04: 预热方法目录。以前只在打开「工具」页时才拉 427 条，结果新装机上
            // `palette.catalogLoaded` 一直是 false（纯 CAD 冒烟因此 7/8）。这里开面板就拉一次，
            // 失败不报错——工具页打开时仍会重试（EnsureCatalogLoaded 自己幂等）。
            try { EnsureCatalogLoaded(); } catch { /* the tools page retries */ }
        }
        catch (System.Exception ex)
        {
            PluginLog.Error("Palette", "HANK_SHOW/BuildUI failed", ex);
            throw;
        }
    }

    private static UserControl? rootUc;
    private static bool f1FilterAdded;

    // ===== 2026-11-24 (Bro: 体验优先) 面板位置/尺寸自己持久化 =====
    // AutoCAD 按 PaletteSet GUID 在 Profile.aws 里记 FloatInfo/DockInfo，但只在"面板被关闭(点 ×)"
    // 时落盘；面板开着直接关 CAD 不记。所以自己存一份 config.json 的 ui.palette，
    // 显示后用 Win32 SetWindowPos 精确恢复（C# 侧 ps.Size 会被 PaletteSet 布局覆盖，实测无效）。
    private static System.Windows.Forms.Timer paletteStateTimer;
    private static bool paletteStateApplying;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    private const int GWL_STYLE = -16;
    private const int WS_CHILD = 0x40000000;
    private const uint SWP_NOZORDER = 0x0004;

    /// <summary>窗口带 WS_CHILD 就是被 AutoCAD 停靠（父窗口是框架），否则是浮动。</summary>
    private static bool IsPaletteDocked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) { return false; }
        try { return (GetWindowLongW(hwnd, GWL_STYLE) & WS_CHILD) != 0; } catch { return false; }
    }
    private const uint SWP_NOACTIVATE = 0x0010;

    private static IntPtr PaletteHwnd()
    {
        try { return FindWindowW(null, "HANK_SHOW"); } catch { return IntPtr.Zero; }
    }

    private static string CallerFrames(int n)
    {
        try
        {
            var st = new System.Diagnostics.StackTrace(1, false);
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < st.FrameCount && i < n; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                if (m != null) sb.Append(m.DeclaringType?.Name).Append(".").Append(m.Name).Append(" <- ");
            }
            return sb.ToString();
        }
        catch { return "?"; }
    }
    /// <summary>
    /// 2026-12-05（用户诉求）: 启动时是否自动弹面板。默认 true（保持老行为）；
    /// 只跳过 Show()，MCP(3000)/relay(19876) 照常自启。
    /// 2026-12-06（Bro 实测：勾选没生效）: 启动判断不能依赖 config.json 的解析路径。
    ///   config.json 在 bundle / 安装目录 / relay 各有副本，插件初始化时 relay 可能还没起来，
    ///   同一份设置在“读”和“写”时可能落到不同文件 → 用户看到勾选无效。
    ///   现在权威存储 = %LOCALAPPDATA%\Civil3DMcpPlugin\ui-prefs.json（固定路径、与 root 无关），
    ///   config.json 的 ui.showOnStartup 仍会同步写，作为文档/兼容回退。
    /// </summary>
    public static bool ShowOnStartupEnabled()
    {
        try
        {
            var prefPath = StartupPrefPath();
            if (System.IO.File.Exists(prefPath))
            {
                var pref = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(prefPath)) as System.Text.Json.Nodes.JsonObject;
                var pv = pref?["showOnStartup"];
                if (pv != null)
                {
                    try
                    {
                        var b = pv.GetValue<bool>();
                        PluginLog.Info("Palette", "startup-pref read path=" + prefPath + " value=" + b + " source=prefs");
                        return b;
                    }
                    catch { /* 落回 config.json */ }
                }
            }
        }
        catch { /* 读不到 prefs → 走 config */ }

        try
        {
            var cfgPath = RelayConfigPath();
            if (!System.IO.File.Exists(cfgPath)) return true;
            var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(cfgPath)) as System.Text.Json.Nodes.JsonObject;
            var v = (root?["ui"] as System.Text.Json.Nodes.JsonObject)?["showOnStartup"];
            if (v == null) return true;
            try
            {
                var b = v.GetValue<bool>();
                PluginLog.Info("Palette", "startup-pref read path=" + cfgPath + " value=" + b + " source=config");
                return b;
            }
            catch { return true; }
        }
        catch { return true; }   // 配置坏了也要能开面板，不能把用户挡在外面
    }

    /// <summary>固定位置（与安装 root / bundle / relay 都无关）的启动偏好文件。</summary>
    private static string StartupPrefPath()
    {
        var dir = Environment.GetEnvironmentVariable("CIVIL3D_MCP_LOG_DIR");
        if (string.IsNullOrWhiteSpace(dir))
            dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin");
        return System.IO.Path.Combine(dir, "ui-prefs.json");
    }

    private static void SaveShowOnStartup(bool value)
    {
        var prefOk = false;
        try
        {
            var prefPath = StartupPrefPath();
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(prefPath) ?? ".");
            var obj = new System.Text.Json.Nodes.JsonObject { ["showOnStartup"] = value };
            // security_boundary test: direct writes in this file must match the whitelisted
            // "WriteAllText(tmp, json ...)" pattern (atomic tmp + move, path from LOCALAPPDATA).
            var json = obj.ToJsonString();
            var tmp = prefPath + ".tmp";
            System.IO.File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(false));
            System.IO.File.Move(tmp, prefPath, true);
            prefOk = true;
        }
        catch(SysExc) { /* prefs file save is best-effort; config save below still runs and is logged */ }
        var cfgOk = SaveConfigSection(RelayConfigPath(), "ui.showOnStartup", System.Text.Json.Nodes.JsonValue.Create(value));
        PluginLog.Info("Palette", "ui.showOnStartup=" + value + " prefsSaved=" + prefOk + " configSaved=" + cfgOk + " prefs=" + StartupPrefPath());
    }

    private static (string Dock, int X, int Y, int W, int H) LoadPaletteState()
    {
        try
        {
            var cfgPath = RelayConfigPath();
            if (!System.IO.File.Exists(cfgPath)) { return ("", 0, 0, 0, 0); }
            var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(cfgPath)) as System.Text.Json.Nodes.JsonObject;
            var pal = ((root?["ui"] as System.Text.Json.Nodes.JsonObject)?["palette"]) as System.Text.Json.Nodes.JsonObject;
            if (pal == null) { return ("", 0, 0, 0, 0); }
            int x, y, w, h;
            int.TryParse(pal["x"]?.ToString() ?? "0", out x);
            int.TryParse(pal["y"]?.ToString() ?? "0", out y);
            int.TryParse(pal["width"]?.ToString() ?? "0", out w);
            int.TryParse(pal["height"]?.ToString() ?? "0", out h);
            return (pal["dock"]?.ToString() ?? "", x, y, w, h);
        }
        catch { return ("", 0, 0, 0, 0); }
    }

    private static void SavePaletteStateNow()
    {
        if (paletteStateApplying) { return; }
        try
        {
            if (ps == null) { return; }
            var hwnd = PaletteHwnd();
            if (hwnd == IntPtr.Zero) { return; }
            var docked = IsPaletteDocked(hwnd);
            var dock = docked ? "Docked" : "Floating";   // 注意：不能拿 ps.Dock 判断（它是允许停靠的 flags，不是当前状态）
            var x = 0; var y = 0; var w = 0; var h = 0;
            WinRect r;
            if (GetWindowRect(hwnd, out r))
            {
                x = r.Left; y = r.Top; w = r.Right - r.Left; h = r.Bottom - r.Top;
            }
            if (w == 0 || h == 0)
            {
                try { w = ps.Size.Width; h = ps.Size.Height; } catch { /* palette size probe fallback */ }
            }
            if (w < 120 || h < 120) { return; }    // 折叠/最小化时不覆盖
            var pal = new System.Text.Json.Nodes.JsonObject();
            pal["dock"] = dock;
            if (!docked) { pal["x"] = x; pal["y"] = y; }
            pal["width"] = w;
            pal["height"] = h;
            if (SaveConfigSection(RelayConfigPath(), "ui.palette", pal))
            {
                PluginLog.Info("Palette", "state saved: dock=" + dock + " " + w + "x" + h + " @" + x + "," + y);
            }
        }
        catch { /* 保存失败不影响使用 */ }
    }

    private static void MarkPaletteStateDirty()
    {
        if (paletteStateApplying) { return; }
        try
        {
            if (paletteStateTimer == null)
            {
                paletteStateTimer = new System.Windows.Forms.Timer { Interval = 900 };
                paletteStateTimer.Tick += (_, __) => { paletteStateTimer.Stop(); SavePaletteStateNow(); };
            }
            paletteStateTimer.Stop();
            paletteStateTimer.Start();
        }
        catch { /* best-effort UI timer wiring */ }
    }

    // 显示之后调用：等窗口真正建好再恢复（必须在 UI 线程 + Idle）
    private static void SchedulePaletteStateApply()
    {
        // 2026-11-24: 第一版挂 Application.Idle，实测 Idle 触发时窗口还没建（FindWindow 返回 0，
        // 直接 return，日志里连 "state applied" 都没有）→ 改用 Timer 延迟 900ms，等 PaletteSet 窗口建好。
        try
        {
            var t = new System.Windows.Forms.Timer { Interval = 900 };
            t.Tick += (_, __) =>
            {
                t.Stop();
                try { t.Dispose(); } catch { /* best-effort timer dispose */ }
                ApplyPaletteStateNow();
            };
            t.Start();
        }
        catch { /* best-effort UI timer setup */ }
    }

    // 2026-12-21 (hi-DPI): device scale factor (1.0 at 96 dpi, 1.5 on a 150% display).
    private static float UiScale()
    {
        try
        {
            using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero))
            {
                var dpi = g.DpiX;
                if (dpi > 0) return Math.Max(1f, dpi / 96f);
            }
        }
        catch { /* best-effort DPI probe */ }
        return 1f;
    }

    // 2026-12-21: default panel size for this display. Width gets 12% headroom because the
    // status-bar row is built from fixed-width buttons; height does not (a taller default
    // would run past the bottom of the screen at 150%). Clamped to the work area.
    private static Size DefaultPaletteSize()
    {
        var s = UiScale();
        var w = (int)(440 * s * 1.12f);
        var h = (int)(570 * s);
        try
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            w = Math.Min(w, Math.Max(320, wa.Width - 40));
            h = Math.Min(h, Math.Max(470, wa.Height - 90));
        }
        catch { /* best-effort screen probe */ }
        return new Size(w, h);
    }

    private static void ApplyPaletteStateNow()
    {
        try
        {
            var st = LoadPaletteState();
            var hwnd = PaletteHwnd();
            if (hwnd == IntPtr.Zero) { return; }
            if (string.IsNullOrEmpty(st.Dock))
            {
                // Fresh profile: PaletteSet.Size is overwritten by the palette host on first show
                // (comment above), so apply the DPI-scaled default size here, once, while floating.
                if (!IsPaletteDocked(hwnd))
                {
                    var ds = DefaultPaletteSize();
                    var w = ds.Width; var h = ds.Height;
                    SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE | 0x0002 /* SWP_NOMOVE */);
                    PluginLog.Info("Palette", "state: no saved state -> default size " + w + "x" + h + " (scale " + UiScale().ToString("0.##") + ")");
                }
                return;
            }
            paletteStateApplying = true;
            try
            {
                if (IsPaletteDocked(hwnd))
                {
                    // 已经停靠：位置/尺寸由 AutoCAD 按 GUID 管（Profile.aws），不碰它
                    PluginLog.Info("Palette", "state: docked, let AutoCAD restore (saved " + st.W + "x" + st.H + ")");
                    return;
                }
                if (st.W > 120 && st.H > 120 && !string.Equals(st.Dock, "Docked", System.StringComparison.OrdinalIgnoreCase))
                {
                    SetWindowPos(hwnd, IntPtr.Zero, st.X, st.Y, st.W, st.H, SWP_NOZORDER | SWP_NOACTIVATE);
                    PluginLog.Info("Palette", "state applied (floating): " + st.W + "x" + st.H + " @" + st.X + "," + st.Y);
                }
                else
                {
                    PluginLog.Info("Palette", "state: saved when docked, skip win32 (" + st.Dock + ")");
                }
            }
            finally { paletteStateApplying = false; }
        }
        catch (System.Exception ex) { PluginLog.Warn("Palette", "state apply failed: " + ex.Message); }
    }


    /// <summary>
    /// 2026-11-24 (Design and Make Marketplace): F1 contextual help inside the palette.
    /// 只在焦点属于面板控件树时吞掉 F1 —— 绘图区按 F1 仍走 AutoCAD 自己的帮助，不抢全局。
    /// </summary>
    private sealed class PaletteF1Filter : System.Windows.Forms.IMessageFilter
    {
        public bool PreFilterMessage(ref System.Windows.Forms.Message m)
        {
            if (m.Msg != 0x0100 && m.Msg != 0x0104) { return false; }   // WM_KEYDOWN / WM_SYSKEYDOWN
            if (m.WParam.ToInt32() != 0x70) { return false; }           // VK_F1
            var uc = rootUc;
            if (uc == null) { return false; }
            var c = System.Windows.Forms.Control.FromHandle(m.HWnd);
            if (c == null) { return false; }
            if (c != uc && !uc.Contains(c)) { return false; }
            OpenUserManual();
            return true;
        }
    }

    private static void BuildUI()
    {
        Loc.Init();   // 2026-09-14: 语言来源 config.json(locale)；auto = 跟随系统
        if (ps == null)
        {
            // 2026-12-21 (hi-DPI): WinForms lays the control tree out at DeviceDpi/96 (1.5x on a
            // 150% display) but the PaletteSet size was hard-coded in 96-dpi pixels, so the
            // status-bar buttons and the settings rows were clipped on scaled displays.
            // Scale the default size (and the minimum) by the same factor.
            var ds = DefaultPaletteSize();   // DPI-scaled, clamped to the work area
            ps = new PaletteSet("HANK_SHOW", PaletteId) { Size = ds, MinimumSize = new Size((int)(320 * UiScale()), (int)(470 * UiScale())),
                Style = PaletteSetStyles.ShowAutoHideButton | PaletteSetStyles.ShowCloseButton };
            rootUc = new UserControl { Dock = DockStyle.Fill };
            rootUc.BackColor = Color.FromArgb(30, 30, 46);
            // 2026-11-24 (Marketplace requirement): F1 contextual help.
            // setfunhelp in the autoload LISP only fires while a command is prompting, and our
            // commands are non-interactive (open palette and return), so F1 must be handled here:
            // when the palette has focus, F1 opens the bundled manual. Unhandled F1 elsewhere in
            // AutoCAD still goes to the default help.
            // 2026-11-24: 面板内 F1 -> 使用手册（winforms KeyDown 不冒泡到父控件，
            // 焦点在输入框里就收不到；改用 message filter，只在焦点确实落在面板控件树内时拦 WM_KEYDOWN+VK_F1）
            if (!f1FilterAdded)
            {
                System.Windows.Forms.Application.AddMessageFilter(new PaletteF1Filter());
                f1FilterAdded = true;
            }
            ps.Add("", rootUc);
            // 用户拖动/停靠 -> 900ms 防抖后落盘
            try
            {
                rootUc.Resize += (_, __) => MarkPaletteStateDirty();
                ps.StateChanged += (_, __) => MarkPaletteStateDirty();
            }
            catch { /* best-effort palette event wiring */ }
        }
        RebuildContentPreservingChat();   // 2026-10-21: BuildContent 非幂等，重复 HANK_SHOW 会叠控件
        ps.Visible = true;
        SchedulePaletteStateApply();   // 窗口建好后再按 config 恢复位置/尺寸（Win32）
        Add("", Loc.T("汉克就绪", "Hank ready"));
        _ = LoadLlmOptionsAsync();  // 异步拉服务商预设
    }

    // 2026-10-21: BuildContent 不是幂等的（每次都 new statusBar + split + toolsView）。
    // 面板被 × 关闭后再 HANK_SHOW，BuildUI 会再走一次 BuildContent → 旧控件留在下层、新控件叠在上面；
    // 用户点到的是旧面板的按钮，而按钮读的是新面板里那个空输入框 → 表现为"发送按钮失灵"。
    // 统一入口：先清空（Dispose）再建，保留对话文本。
    private static void RebuildContentPreservingChat()
    {
        if (rootUc == null) return;
        var hist = msgs?.Text ?? "";
        while (rootUc.Controls.Count > 0)
        {
            var cc = rootUc.Controls[0];
            rootUc.Controls.RemoveAt(0);
            try { cc.Dispose(); } catch {
                /* best-effort: control disposal during teardown must not abort the rebuild */
            }
        }
        BuildContent(rootUc);
        if (!string.IsNullOrEmpty(hist))
        {
            try { msgs!.Text = hist; msgs!.SelectionStart = msgs!.TextLength; msgs!.ScrollToCaret(); } catch (System.Exception ex) { PluginLog.Warn("Palette", "restoring the chat text after rebuild failed: " + ex.Message); }
        }
    }

    // 2026-09-14 语言热切换：清空并重建面板内容（保留对话文本，控件全量 Dispose 防 GDI 泄漏）
    private static void RebuildUi()
    {
        if (ps == null || rootUc == null) return;
        try { StopTimers(); } catch (System.Exception ex) { PluginLog.Warn("Palette", "StopTimers failed during rebuild: " + ex.Message); }
        cfgFolded = false;   // 重建后配置区一律展开（否则折叠按钮状态与画面不一致）
        RebuildContentPreservingChat();
        // 2026-09-14 修复（Bro 实机反馈）：重建后必须重新拉「服务商预设 + 当前配置 + 项目列表」，
        // 否则 BuildContent 新建的 providerCbo / projectBox 始终空白（首次构建走 BuildUI 里那次调用，
        // 重建这条路径漏了 → 点一次语言，两个下拉就全空）。
        _ = LoadLlmOptionsAsync();
        try { StartTimers(); } catch (System.Exception ex) { PluginLog.Warn("Palette", "StartTimers failed after rebuild: " + ex.Message); }
    }

    // 2026-09-14 语言切换：写 config.json(locale) + 热重建面板
    private static async System.Threading.Tasks.Task SwitchLocaleAsync(string target)
    {
        try
        {
            await hc.PostAsync(relayUrl + "/locale", new StringContent("{\"locale\":\"" + target + "\"}", Encoding.UTF8, "application/json"));
        }
        catch (SysExc ex) { PluginLog.Warn("Palette", "POST /locale failed (locale applied locally only): " + ex.Message); }
        Loc.Apply(target);
        RebuildUi();
    }

    private static void BuildContent(UserControl c)
    {
        // 2026-10-21: 可观测性——重复构建会叠控件（表现为"状态栏多一行""发送失灵"）。
        // 这两行让"面板到底被建了几次、建之前有没有残留"从日志就能看出来，不用靠眼睛。
        PluginLog.Info("Palette", "content build start (existing children=" + (c == null ? -1 : c.Controls.Count) + ")");

        // Status bar at top（2026-08-10: 外层加 statusBar，右侧挂"重启服务"按钮）
        var statusBar = new Panel { Dock = DockStyle.Top, Height = 24, BackColor = Color.FromArgb(49, 50, 68) };
        statusLbl = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(166, 227, 161),
            Font = new Font("Microsoft YaHei", 8), Padding = new Padding(8, 0, 0, 0), Text = Loc.T("  ● 就绪", "  ● Ready") };
        var bRestart = new Button { Text = Loc.T("重启服务", "Restart"), Dock = DockStyle.Right, AutoSize = true,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(249, 226, 175),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bRestart.Click += async (_, _) => await RestartRelayAsync();
        // 2026-08-13 P3-B: 端口诊断按钮（位于“重启服务”左侧，statusLbl 不动）。AutoSize=true 按内容定宽，任意 DPI 不截断/不碰撞
        var bPorts = new Button { Text = Loc.T("端口", "Ports"), Dock = DockStyle.Right, AutoSize = true,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(166, 227, 161),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bPorts.Click += (_, _) => ShowPortStatus();
        // 2026-08-17: 折叠按钮移到状态栏最右（cfgPanel 里会被行布局干扰不可见；statusBar 是顶层 Dock Top 永远可见）
        var bFold = new Button { Text = "▲", Dock = DockStyle.Right, AutoSize = true,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(205, 214, 244),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bFold.Click += (_, _) => ToggleCfgPanel(bFold);
        // 2026-10-21: 工具页签开关（对话 ↔ 工具调用可视化）。放状态栏右侧，AutoSize 不截断
        var bTools = new Button { Text = Loc.T("工具", "Tools"), Dock = DockStyle.Right, AutoSize = true,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(137, 180, 250),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bTools.Click += (_, _) => ToggleToolsView();
        // 2026-10-23 (Bro): this status-bar entry opens the call-stream view (the table with the tcp channel column).
        var bWf = new Button { Text = Loc.T("\u8c03\u7528\u6d41", "Call stream"), Dock = DockStyle.Right, AutoSize = true,
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(249, 226, 175),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bWf.Click += (_, _) => OpenCallStreamView();
        toolsToggleBtn = bTools;
        statusBar.Controls.Add(bFold);
        statusBar.Controls.Add(bRestart);
        statusBar.Controls.Add(bPorts);
        statusBar.Controls.Add(bTools);
        statusBar.Controls.Add(bWf);
        statusBar.Controls.Add(statusLbl);

        msgs = new RichTextBox { Dock = DockStyle.Fill, BackColor = Color.FromArgb(30, 30, 46),
            ForeColor = Color.FromArgb(205, 214, 244), ReadOnly = true, WordWrap = true,
            BorderStyle = BorderStyle.None, Font = new Font("Microsoft YaHei", 10) };
        // 输入区（SplitContainer Panel2 内 Fill）: 左侧可拉高输入框 + 右侧竖排按钮
        var p = new Panel { Dock = DockStyle.Fill };
        p.BackColor = Color.FromArgb(49, 50, 68);
        input = new TextBox { Dock = DockStyle.Fill, Multiline = true, WordWrap = true, AcceptsReturn = false,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(30, 30, 46), ForeColor = Color.FromArgb(205, 214, 244),
            BorderStyle = BorderStyle.FixedSingle, Font = new Font("Microsoft YaHei", 10) };
        input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { Send(); e.SuppressKeyPress = true; }
            // 2026-08-10: 拦截 ESC——不拦会冒泡给 AutoCAD，焦点丢出面板后
            // AutoHide 模式下面板整条收起，输入框"消失"，只能重新调出面板
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; }
        };
        // 2026-08-10: 按钮改横排（原竖排 4 按钮 120px，输入区只有 ~50px 时必然溢出打架）——
        // 按钮行 Dock Bottom 40px，输入框占剩余，任何面板尺寸都不会重叠
        var btnRow = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 40, ColumnCount = 6, Padding = new Padding(6, 5, 6, 3), BackColor = Color.FromArgb(49, 50, 68) };
        // 2026-09-22: 5 列 → 6 列（新增「上传文件」）；仍横排一行，不碰竖排溢出那颗雷
        for (int ci = 0; ci < 6; ci++) btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 6f));
        var b = new Button { Text = Loc.T("发送", "Send"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(137, 180, 250), ForeColor = Color.FromArgb(30, 30, 46),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 9, FontStyle.Bold) };
        b.Click += (_, _) => Send();
        var bCancel = new Button { Text = Loc.T("取消任务", "Cancel task"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(243, 139, 168), ForeColor = Color.FromArgb(30, 30, 46),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 9, FontStyle.Bold) };
        bCancel.Click += async (_, _) =>
        {
            try
            {
                await hc.PostAsync(relayUrl + "/cancel", new StringContent("{}", Encoding.UTF8, "application/json"));
                SetStatus(Loc.T("● 已取消", "● Cancelled"), Color.FromArgb(249, 226, 175));
            }
            catch (SysExc) { SetStatus(Loc.T("● 取消失败", "● Cancel failed"), Color.FromArgb(243, 139, 168)); }
        };
        var bClear = new Button { Text = Loc.T("清理会话", "Clear chat"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(205, 214, 244),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 9, FontStyle.Bold) };
        bClear.Click += async (_, _) => await ClearScope("chat");
        // 2026-08-11: 「清空任务」= 清 activePlan（用户主动放弃任务）；与取消任务(停执行保计划)/清理会话(清聊天保计划)语义区分
        var bPlan = new Button { Text = Loc.T("清空任务", "Clear plan"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(249, 226, 175), ForeColor = Color.FromArgb(30, 30, 46),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 9, FontStyle.Bold) };
        bPlan.Click += async (_, _) =>
        {
            // 2026-10-28 (P2.6 S4): 清计划会丢掉正在进行的任务计划，属于不可逆 —— 两击确认。
            if (destructiveGuard.Request("plan-clear") != GuardDecision.Confirmed)
            {
                SetStatus(Loc.T("\u25cf \u518d\u70b9\u4e00\u6b21\u300c\u6e05\u7a7a\u4efb\u52a1\u300d\u786e\u8ba4\uff08\u5f53\u524d\u8ba1\u5212\u4f1a\u88ab\u653e\u5f03\uff09", "\u25cf Click Clear plan once more to confirm (the current plan is dropped)"), Color.FromArgb(249, 226, 175));
                return;
            }
            try
            {
                var resp = await hc.PostAsync(relayUrl + "/plan/clear", new StringContent("{}", Encoding.UTF8, "application/json"));
                var body = await resp.Content.ReadAsStringAsync();
                bool cleared = false;
                try { var j = System.Text.Json.JsonDocument.Parse(body); cleared = j.RootElement.TryGetProperty("cleared", out var c) && c.GetBoolean(); } catch (System.Exception ex) { PluginLog.Info("Palette", "plan/clear response unparsable: " + ex.Message); }
                SetStatus(cleared ? Loc.T("● 任务计划已清空", "● Task plan cleared") : Loc.T("● 任务计划已清空（本无计划）", "● Task plan cleared (was empty)"), Color.FromArgb(249, 226, 175));
            }
            catch (SysExc) { SetStatus(Loc.T("● 清空失败", "● Clear failed"), Color.FromArgb(243, 139, 168)); }
        };
        var bMore = new Button { Text = Loc.T("更多", "More"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(38, 39, 56), ForeColor = Color.FromArgb(166, 227, 161),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        var moreMenu = new ContextMenuStrip { Font = new Font("Microsoft YaHei", 9) };
        moreMenu.Items.Add(Loc.T("打开知识库文件夹", "Open knowledge folder"), null, (_, _) => OpenKnowledgeFolder());
        moreMenu.Items.Add(Loc.T("知识源设置…（只读引用）", "Knowledge sources… (read-only)"), null, (_, _) => OpenKnowledgeSourcesDialog());
        moreMenu.Items.Add(Loc.T("打开配置文件（高级）", "Open config file (advanced)"), null, (_, _) => OpenKnowledgeConfig());
        moreMenu.Items.Add(Loc.T("查看 AI 记忆", "View AI memory"), null, (_, _) => ViewAiMemory());
        // 2026-10-23 (Bro): open the manual that was actually installed -- offline, same folder as node.exe
        moreMenu.Items.Add(Loc.T("使用手册", "User Guide"), null, (_, _) => OpenUserManual());
        moreMenu.Items.Add(new ToolStripSeparator());
        moreMenu.Items.Add(Loc.T("清理日志（relay.log 等）", "Clean logs (relay.log etc.)"), null, async (_, _) => await ClearScope("logs"));
        moreMenu.Items.Add(Loc.T("清理缓存文件（选择集/跨图）", "Clean cache (selection / cross-drawing)"), null, async (_, _) => await ClearScope("cache"));
        moreMenu.Items.Add(Loc.T("清理 MISSING 报告", "Clean MISSING reports"), null, async (_, _) => await ClearScope("reports"));
        moreMenu.Items.Add(new ToolStripSeparator());
        moreMenu.Items.Add(Loc.T("全部清理（含任务计划，长期记忆保留）", "Clean everything (incl. plan; long-term memory kept)"), null, async (_, _) => await ClearScope("all"));
        bMore.Click += (_, _) => moreMenu.Show(bMore, new Point(0, bMore.Height));
        // 2026-09-22: 「上传文件」入口——不做粘贴图片，只把本地文件路径交给模型（readFile/readImage/traceImage 自行读取）
        var bFile = new Button { Text = Loc.T("上传文件", "Upload"), Dock = DockStyle.Fill, Margin = new Padding(2),
            BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(166, 227, 161),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 8, FontStyle.Bold) };
        bFile.Click += (_, _) => PickAndAttachFile();
        var fileTip = new ToolTip();
        fileTip.SetToolTip(bFile, Loc.T("选择本地文件，把路径填进输入框；补充说明后发送。模型会自己读取（图片可直接描成 CAD 线条）",
            "Pick a local file and put its path in the input box; add a note then Send. The model reads it (images can be traced into CAD)."));
        btnRow.Controls.Add(b, 0, 0); btnRow.Controls.Add(bFile, 1, 0); btnRow.Controls.Add(bCancel, 2, 0);
        btnRow.Controls.Add(bClear, 3, 0); btnRow.Controls.Add(bPlan, 4, 0); btnRow.Controls.Add(bMore, 5, 0);
        // 先加按钮行再输入框：Dock 逆序布局 → 输入框被按钮行挤到上部，按钮固定底部
        p.Controls.Add(btnRow);
        p.Controls.Add(input);

        // SplitContainer: 消息区 / 输入区 可拖动分隔（输入栏高度可拉）
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5,
            Panel1MinSize = 100, Panel2MinSize = 130, BackColor = Color.FromArgb(49, 50, 68) };
        msgs.Dock = DockStyle.Fill;
        split.Panel1.Controls.Add(msgs);
        BuildToolsView(split.Panel1);   // 2026-10-21: 工具页签住在消息区里（默认隐藏），与 msgs 互换
        // 2026-08-08: 配置区移到输入区上方（Panel2 内 Top），不再占对话区上口空间——
        // 对话区上口直接贴状态栏下口，彻底治“首句被遮挡”。
        BuildCfgPanel();
        var panel2 = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(49, 50, 68) };
        cfgPanel.Dock = DockStyle.Top;
        p.Dock = DockStyle.Fill;
        panel2.Controls.Add(p);
        panel2.Controls.Add(cfgPanel);
        split.Panel2.Controls.Add(panel2);
        // 2026-08-08: SplitterDistance 按剩余高度动态分配：消息区 72%，输入区+配置区至少 130。
        // 2026-08-10: Panel2MinSize 不能在构造时设 155（Width 未布局时 SplitterDistance 越界 → 面板崩溃），
        // 等 Resize 拿到真实宽度后再提升下限（防用户把输入区拖没）
        bool p2MinSet = false;
        bool layoutLogged = false;
        c.Resize += (_, _) =>
        {
            try
            {
                if (!layoutLogged && split.IsHandleCreated && split.Height > 50)
                {
                    layoutLogged = true;
                    PluginLog.Info("Palette", "layout probe: statusBarBottom=" + (statusBar.Top + statusBar.Height) +
                        " splitTop=" + split.Top + " splitH=" + split.Height +
                        " panel1H=" + split.Panel1.Height + " toolsTop=" + (toolsView != null && !toolsView.IsDisposed ? toolsView.Top : -1));
                }
                if (!p2MinSet && split.Width > 50) { split.Panel2MinSize = AdditionalCfgRowFactory != null ? 348 : 314; p2MinSet = true; }   // 2026-09-14: 配置区 200→234（加语言行）→ 下限 280→314
                var avail = split.Height - split.SplitterWidth;
                var target = (int)(avail * 0.72);
                target = Math.Max(split.Panel1MinSize, Math.Min(target, avail - (AdditionalCfgRowFactory != null ? 348 : 314)));
                if (Math.Abs(split.SplitterDistance - target) > 4 && target > 0)
                    split.SplitterDistance = target;
            }
            catch {
                /* best-effort: layout math during resize must never throw into the UI loop */
            }
        };

        // 2026-10-21: WinForms 按 z-order 反序停靠 —— **后加入的先停靠**。
        // 原来先加 statusBar 再加 split：split(Fill) 先吃掉整块，statusBar(Top) 只能叠在它上面，
        // 于是画布顶部 24px 永远被状态栏压着（这正是工具条第一行被挡住的真因）。
        // 正确顺序：先加 Fill，再加 Top，各自拿到自己的空间。
        c.Controls.Add(split);
        c.Controls.Add(statusBar);
        PluginLog.Info("Palette", "content build done (children=" + c.Controls.Count + ")");
    }

    // 构建模型配置区（状态栏下方，可折叠显示当前模型）
    private static void BuildCfgPanel()
    {
        cfgPanel = new Panel { Dock = DockStyle.Top, Height = 310, BackColor = Color.FromArgb(38, 39, 56) };
        var font = new Font("Microsoft YaHei", 8);
        // 2026-08-17: 配置区改 5 个自适应行（TableLayoutPanel + Anchor L|R）——面板任意宽度不溢出不碰撞，按钮 AutoSize 文字完整
        var lblP = new Label { Text = Loc.T("选择模型", "Provider"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        var lblM = new Label { Text = Loc.T("模型", "Model"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        providerCbo = new ComboBox { Dock = DockStyle.Fill, Margin = new Padding(2), DropDownStyle = ComboBoxStyle.DropDownList, Font = font };
        modelCbo = new ComboBox { Dock = DockStyle.Fill, Margin = new Padding(2), DropDownStyle = ComboBoxStyle.DropDown, Font = font };   // 2026-11-30: 允许手输模型名（自建/校内网关不保证有 /models）
        StyleCombo(providerCbo);
        StyleCombo(modelCbo);
        apiKeyBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(2), UseSystemPasswordChar = true, BackColor = Color.FromArgb(30, 30, 46), ForeColor = Color.FromArgb(205, 214, 244), BorderStyle = BorderStyle.FixedSingle, Font = font, PlaceholderText = "API Key" };
        baseUrlBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(2), BackColor = Color.FromArgb(30, 30, 46), ForeColor = Color.FromArgb(205, 214, 244), BorderStyle = BorderStyle.FixedSingle, Font = font, PlaceholderText = "BaseURL", Visible = false };
        var btnSave = new Button { Text = Loc.T("保存", "Save"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2),
            BackColor = Color.FromArgb(137, 180, 250), ForeColor = Color.FromArgb(30, 30, 46), FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei", 9, FontStyle.Bold) };
        var btnShow = new Button { Text = Loc.T("显示", "Show"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(205, 214, 244), Font = new Font("Microsoft YaHei", 8) };
        // 2026-10-15: 清除/重置已保存的 AI 配置（换服务商、清 Key）
        var btnClear = new Button { Text = Loc.T("清除配置", "Clear"), Dock = DockStyle.Right, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(243, 139, 168), Font = new Font("Microsoft YaHei", 8) };
        new ToolTip().SetToolTip(btnClear, Loc.T("清除已保存的 AI 配置（服务商 / 模型 / Key）", "Clear the saved AI config (provider / model / key)"));
        // 2026-11-06: 思考深度 —— 比 temperature 更贴近用户意图的旋钮（越高越准、越慢、越费 token）。
        // 不支持的档位由 relay 侧能力层归一化或忽略；面板不猜，只把用户意图传下去。
        var lblThink = new Label { Text = Loc.T("思考深度", "Thinking"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        thinkingCbo = new ComboBox { Dock = DockStyle.Fill, Margin = new Padding(2), DropDownStyle = ComboBoxStyle.DropDownList, Font = font };
        StyleCombo(thinkingCbo);
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("auto", Loc.T("自动（推荐）", "Auto (recommended)")));
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("off", Loc.T("关（部分模型不支持）", "Off (not all models)")));
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("low", Loc.T("低（更快更省）", "Low (faster)")));
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("medium", Loc.T("中", "Medium")));
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("high", Loc.T("高", "High")));
        thinkingCbo.Items.Add(new KeyValuePair<string, string>("max", Loc.T("最深（最准最慢）", "Max (slowest)")));
        thinkingCbo.DisplayMember = "Value";
        thinkingCbo.SelectedIndex = 0;
        new ToolTip().SetToolTip(thinkingCbo, Loc.T("思考深度：越高越准，但更慢也更费 token。「自动」= 完全按服务商默认（等于旧版行为）。", "Thinking depth: higher = more accurate but slower and pricier. Auto = provider default (same as before)."));
        // 2026-08-10: 第 4 行——AI 操作步数上限（默认 20；0 = 不限）
        var lblT = new Label { Text = Loc.T("操作上限", "Step limit"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        turnsBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(2), Text = "20", BackColor = Color.FromArgb(30, 30, 46), ForeColor = Color.FromArgb(205, 214, 244), BorderStyle = BorderStyle.FixedSingle, Font = font };
        var row1 = new TableLayoutPanel { Location = new Point(6, 6), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 2, BackColor = Color.FromArgb(38, 39, 56) };
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row1.Controls.Add(lblP, 0, 0); row1.Controls.Add(providerCbo, 1, 0);
        var row2 = new TableLayoutPanel { Location = new Point(6, 44), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 2, BackColor = Color.FromArgb(38, 39, 56) };
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row2.Controls.Add(lblM, 0, 0); row2.Controls.Add(modelCbo, 1, 0);
        var row3 = new TableLayoutPanel { Location = new Point(6, 82), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 3, BackColor = Color.FromArgb(38, 39, 56) };
        row3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        row3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        row3.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row3.Controls.Add(apiKeyBox, 0, 0); row3.Controls.Add(baseUrlBox, 1, 0); row3.Controls.Add(btnShow, 2, 0);
        // 2026-11-06: 「测试连接」放这一行（测试→保存同一动作流）。
        // 之前塞在 API Key 那行：那行 ColumnCount=3，第 4 列不存在 → 按钮根本不渲染。《—— 实测踩过
        var btnTest = new Button { Text = Loc.T("测试", "Test"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(137, 180, 250), Font = new Font("Microsoft YaHei", 8) };
        new ToolTip().SetToolTip(btnTest, Loc.T("测试连接：真发一次最小请求（含工具调用），结果显示在状态栏", "Test connection: sends one minimal request with a tool call"));
        btnTest.Click += async (_, _) => { await TestLlmConnectionAsync(); };
        var row4 = new TableLayoutPanel { Location = new Point(6, 120), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 5, BackColor = Color.FromArgb(38, 39, 56) };
        row4.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        row4.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        row4.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row4.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row4.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row4.Controls.Add(lblT, 0, 0); row4.Controls.Add(turnsBox, 1, 0); row4.Controls.Add(btnTest, 2, 0); row4.Controls.Add(btnClear, 3, 0); row4.Controls.Add(btnSave, 4, 0);
        // project row (2026-08-17)：自适应布局——按钮 AutoSize 按文字自适应（拉宽面板文字始终完整），下拉占剩余宽度
        var projRow = new TableLayoutPanel { Location = new Point(6, 158), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 5, BackColor = Color.FromArgb(38, 39, 56) };
        projRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        projRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        projRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        projRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        projRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var lblProj = new Label { Text = Loc.T("\u9879\u76EE\u540D", "Project"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        projectBox = new ComboBox { Dock = DockStyle.Fill, Margin = new Padding(2), DropDownStyle = ComboBoxStyle.DropDown, BackColor = Color.FromArgb(30, 30, 46), ForeColor = Color.FromArgb(205, 214, 244), FlatStyle = FlatStyle.Flat, Font = font };
        var btnOpenProj = new Button { Text = Loc.T("\u6253\u5F00", "Open"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(166, 227, 161), Font = new Font("Microsoft YaHei", 8) };
        var btnCreateProj = new Button { Text = Loc.T("\u5EFA\u7ACB", "Create"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(137, 180, 250), ForeColor = Color.FromArgb(30, 30, 46), Font = new Font("Microsoft YaHei", 8) };
        var btnClearProj = new Button { Text = Loc.T("\u6E05\u7406", "Clear"), Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(4, 2, 4, 2), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(49, 50, 68), ForeColor = Color.FromArgb(243, 139, 168), Font = new Font("Microsoft YaHei", 8) };
        projRow.Controls.Add(lblProj, 0, 0); projRow.Controls.Add(projectBox, 1, 0);
        projRow.Controls.Add(btnOpenProj, 2, 0); projRow.Controls.Add(btnCreateProj, 3, 0); projRow.Controls.Add(btnClearProj, 4, 0);
        var tipProj = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400, ReshowDelay = 200, ShowAlways = true };
        var projTip = Loc.T("\u5F53\u524D\u753B\u56FE\u9879\u76EE\u540D\n\u4E0B\u62C9\u9009\u4E2D\u5DF2\u6709\u9879\u76EE = \u76F4\u63A5\u5207\u6362\u8FC7\u53BB\uFF0C\u5404\u9879\u76EE\u6570\u636E\u4E92\u4E0D\u5E72\u6270\n\u300C\u6253\u5F00\u300D\uFF1A\u5728\u8D44\u6E90\u7BA1\u7406\u5668\u6253\u5F00\u5F53\u524D\u9879\u76EE\u6587\u4EF6\u5939\uFF08\u65E0\u9879\u76EE = \u5168\u5C40\u5DE5\u4F5C\u533A\uFF09\n\u65B0\u9879\u76EE\uFF1A\u8F93\u5165\u540D\u5B57\u2192\u70B9\u300C\u5EFA\u7ACB\u300D\u521B\u5EFA\u6587\u4EF6\u5939\u5E76\u5207\u6362\n\u300C\u6E05\u7406\u300D\uFF1A\u5220\u9664\u8BE5\u9879\u76EE\u5168\u90E8\u6570\u636E\uFF08\u4E0D\u53EF\u6062\u590D\uFF09\n\u4E0D\u586B\u4E14\u4E0D\u5EFA\u7ACB\uFF1A\u5168\u5C40\u6A21\u5F0F\uFF0C\u6240\u6709\u56FE\u7EB8\u6570\u636E\u653E\u4E00\u8D77", "Current drawing project\nPick an existing project to switch over (each project keeps its own data)\nOpen: reveal the project folder in Explorer (no project = global workspace)\nNew project: type a name, then click Create\nClear: delete all data of that project (irreversible)\nLeave empty and do not create: global mode, all drawings share one workspace");
        tipProj.SetToolTip(projectBox, projTip);
        tipProj.SetToolTip(btnOpenProj, projTip);
        tipProj.SetToolTip(btnCreateProj, projTip);
        tipProj.SetToolTip(btnClearProj, projTip);
        projectBox.GotFocus += (_, _) => tipProj.Show(projTip, projectBox, new Point(0, projectBox.Height + 4));
        projectBox.LostFocus += (_, _) => tipProj.Hide(projectBox);
        // 「打开」：资源管理器打开当前项目文件夹（2026-08-17）
        btnOpenProj.Click += async (_, _) =>
        {
            try
            {
                var resp = await hc.GetAsync(relayUrl + "/project");
                var txt = await resp.Content.ReadAsStringAsync();
                var doc = System.Text.Json.JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("dir", out var dv) && !string.IsNullOrEmpty(dv.GetString()))
                {
                    var dir = dv.GetString()!;
                    if (System.IO.Directory.Exists(dir))
                    {
                        System.Diagnostics.Process.Start("explorer.exe", dir);
                        SetStatus(Loc.T("\u25CF \u5DF2\u6253\u5F00: ", "● Opened: ") + dir, Color.FromArgb(166, 227, 161));
                    }
                    else SetStatus(Loc.T("\u25CF \u76EE\u5F55\u4E0D\u5B58\u5728: ", "● Directory not found: ") + dir, Color.FromArgb(249, 226, 175));
                }
                else SetStatus(Loc.T("\u25CF \u65E0\u53EF\u6253\u5F00\u7684\u9879\u76EE\u76EE\u5F55", "● No project directory to open"), Color.FromArgb(249, 226, 175));
            }
            catch (System.Exception ex) { SetStatus(Loc.T("\u25CF \u6253\u5F00\u5931\u8D25: ", "● Open failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
        };
        btnCreateProj.Click += async (_, _) =>
        {
            var name = (projectBox.Text ?? "").Trim();
            if (name == "" || name == GlobalModeLabel)
            {
                SetStatus(Loc.T("\u25CF \u8BF7\u5148\u8F93\u5165\u9879\u76EE\u540D", "● Enter a project name first"), Color.FromArgb(249, 226, 175));
                return;
            }
            try
            {
                var payload = new System.Collections.Generic.Dictionary<string, string> { ["project"] = name };
                var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                var resp = await hc.PostAsync(relayUrl + "/project/create", content);
                var txt = await resp.Content.ReadAsStringAsync();
                var doc = System.Text.Json.JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                {
                    SetStatus(Loc.T("\u25CF \u9879\u76EE\u5DF2\u5EFA\u7ACB: ", "● Project created: ") + name, Color.FromArgb(166, 227, 161));
                    await LoadProjectListAsync();
                    projectBox.Text = name;
                }
                else SetStatus(Loc.T("\u25CF \u5EFA\u7ACB\u5931\u8D25: ", "● Create failed: ") + (doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : Loc.T("\u672A\u77E5", "unknown")), Color.FromArgb(243, 139, 168));
            }
            catch (System.Exception ex) { SetStatus(Loc.T("\u25CF \u5EFA\u7ACB\u5931\u8D25: ", "● Create failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
        };
        // 下拉选中已有项目 → 自动切换（2026-08-17：无需点按钮；2026-08-19: “（全局模式）”=回全局）
        projectBox.SelectedIndexChanged += async (_, _) =>
        {
            if (loadingProjects) return;
            var sel = projectBox.SelectedItem as string;
            if (string.IsNullOrEmpty(sel)) return;
            try
            {
                var projName = sel == GlobalModeLabel ? "" : sel;   // 全局模式 → 空名回全局
                var payload = new System.Collections.Generic.Dictionary<string, string> { ["project"] = projName };
                var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                await hc.PostAsync(relayUrl + "/project", content);
                SetStatus(projName == "" ? Loc.T("\u25CF \u5DF2\u5207\u6362: \u5168\u5C40\u6A21\u5F0F\uFF08\u65E0\u9879\u76EE\uFF09", "● Switched: global mode (no project)") : Loc.T("\u25CF \u5DF2\u5207\u6362\u9879\u76EE: ", "● Switched project: ") + sel, Color.FromArgb(166, 227, 161));
            }
            catch (System.Exception ex) { SetStatus(Loc.T("\u25CF \u5207\u6362\u5931\u8D25: ", "● Switch failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
        };
        btnClearProj.Click += async (_, _) =>
        {
            var name = (projectBox.Text ?? "").Trim();
            if (name == "" || name == GlobalModeLabel)
            {
                var mb = System.Windows.Forms.MessageBox.Show(Loc.T("\u8BF7\u5148\u5728\u4E0A\u65B9\u9009\u62E9/\u8F93\u5165\u8981\u6E05\u7406\u7684\u9879\u76EE\u540D\u3002", "Select or type the name of the project to clear above."), Loc.T("\u6E05\u7406\u9879\u76EE", "Clear project"), System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
                return;
            }
            var confirm = System.Windows.Forms.MessageBox.Show(Loc.T($"\u786E\u8BA4\u6E05\u7406\u9879\u76EE\u300C{name}\u300D\uFF1F\n\u5C06\u5220\u9664\u8BE5\u9879\u76EE\u7684\u5168\u90E8\u6570\u636E\uFF08\u9009\u62E9\u7F13\u5B58 + AI \u4E34\u65F6\u6587\u4EF6\uFF09\uFF0C\u4E0D\u53EF\u6062\u590D\u3002", $"Clear project \"{name}\"?\nAll of its data (selection cache + AI temp files) will be deleted. This cannot be undone."), Loc.T("\u6E05\u7406\u9879\u76EE", "Clear project"), System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Warning);
            if (confirm != System.Windows.Forms.DialogResult.Yes) return;
            try
            {
                var payload = new System.Collections.Generic.Dictionary<string, string> { ["project"] = name };
                var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                var resp = await hc.PostAsync(relayUrl + "/project/clear", content);
                var txt = await resp.Content.ReadAsStringAsync();
                var doc = System.Text.Json.JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                {
                    SetStatus(Loc.T("\u25CF \u5DF2\u6E05\u7406: ", "● Cleared: ") + name, Color.FromArgb(166, 227, 161));
                    await LoadProjectListAsync();
                    // 清理的是当前项目 → 回全局
                    projectBox.Text = "";
                }
                else SetStatus(Loc.T("\u25CF \u6E05\u7406\u5931\u8D25: ", "● Clear failed: ") + (doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : Loc.T("\u672A\u77E5", "unknown")), Color.FromArgb(243, 139, 168));
            }
            catch (System.Exception ex) { SetStatus(Loc.T("\u25CF \u6E05\u7406\u5931\u8D25: ", "● Clear failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
        };
        var tip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400, ReshowDelay = 200, ShowAlways = true };
        var turnsTip = Loc.T("AI 自动执行的操作次数上限\n0 = 不限（一直干到完成）\n中途可随时点「取消任务」停止", "Max number of AI actions per task\n0 = unlimited (keep going until done)\nYou can click \"Cancel task\" at any time");
        tip.SetToolTip(turnsBox, turnsTip);
        turnsBox.GotFocus += (_, _) => tip.Show(turnsTip, turnsBox, new Point(0, turnsBox.Height + 4));
        turnsBox.LostFocus += (_, _) => tip.Hide(turnsBox);
        btnShow.Click += (_, _) =>
        {
            apiKeyBox.UseSystemPasswordChar = !apiKeyBox.UseSystemPasswordChar;
            btnShow.Text = apiKeyBox.UseSystemPasswordChar ? Loc.T("显示", "Show") : Loc.T("隐藏", "Hide");
        };
        btnSave.Click += async (_, _) => await SaveLlmConfigAsync();
        btnClear.Click += async (_, _) => await ClearLlmConfigAsync();
        providerCbo.SelectedIndexChanged += async (_, _) =>
        {
            // 服务商切换 → 先填预设模型，再尝试动态拉取（失败则沿用预设）
            var tag = providerCbo.SelectedItem as KeyValuePair<string, string>? ?? default;
            var id = tag.Key;
            baseUrlBox.Visible = (id == "custom");
            modelCbo.Items.Clear();
            var models = GetModelsForProvider(id);
            foreach (var m in models) modelCbo.Items.Add(m);
            if (modelCbo.Items.Count > 0) modelCbo.SelectedIndex = 0;
            // 2026-11-30: 自定义服务商（自建 DeepSeek / 校内网关）不保证有 /models，模型名必须能手输
            if (id == "custom")
            {
                modelCbo.Text = "";
                if (string.IsNullOrEmpty(baseUrlBox.Text.Trim()))
                    SetStatus(Loc.T("● 填 baseUrl + Key 后点「测试」会自动拉模型；也可以直接手输模型名",
                                     "● Fill baseUrl + key then press Test to fetch models; you can also type a model name"),
                              Color.FromArgb(249, 226, 175));
            }
            // 2026-10-15: 动态拉取（用当前已保存的 key；先填 key 再切服务商时也能用到）
            if (id != "custom" || !string.IsNullOrEmpty(baseUrlBox.Text.Trim()))
                await RefreshModelsDynamicAsync(id, id == "custom" ? baseUrlBox.Text.Trim() : GetBaseUrlFor(id), apiKeyBox.Text.Trim());
        };
        // 2026-09-14: 第 6 行——界面语言（自动=跟随系统 / 中文 / English）。选择即写 config.json(locale) 并热重建面板
        var lblLang = new Label { Text = Loc.T("界面语言", "Language"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        langCbo = new ComboBox { Dock = DockStyle.Fill, Margin = new Padding(2), DropDownStyle = ComboBoxStyle.DropDownList, Font = font };
        StyleCombo(langCbo);
        loadingLang = true;
        langCbo.Items.Add(new KeyValuePair<string, string>(Loc.Auto, Loc.T("自动（跟随系统）", "Automatic")));
        langCbo.Items.Add(new KeyValuePair<string, string>(Loc.Zh, Loc.Tk("panel.languageZh")));
        langCbo.Items.Add(new KeyValuePair<string, string>(Loc.En, "English"));
        langCbo.DisplayMember = "Value";
        for (int li = 0; li < langCbo.Items.Count; li++)
            if (((KeyValuePair<string, string>)langCbo.Items[li]).Key == Loc.Current) { langCbo.SelectedIndex = li; break; }
        loadingLang = false;
        langCbo.SelectedIndexChanged += async (_, _) =>
        {
            if (loadingLang) return;   // 回显/重建期间不触发
            if (langCbo.SelectedItem is not KeyValuePair<string, string> lkv) return;
            await SwitchLocaleAsync(lkv.Key);
        };
        // 2026-11-06: 第 5 行 = 思考深度（原来 196 的 langRow 下移到 234，cfgPanel 高度 234→272）
        var thinkRow = new TableLayoutPanel { Location = new Point(6, 196), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 2, BackColor = Color.FromArgb(38, 39, 56) };
        thinkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        thinkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        thinkRow.Controls.Add(lblThink, 0, 0); thinkRow.Controls.Add(thinkingCbo, 1, 0);
        var langRow = new TableLayoutPanel { Location = new Point(6, 234), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 2, BackColor = Color.FromArgb(38, 39, 56) };
        langRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        langRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        langRow.Controls.Add(lblLang, 0, 0); langRow.Controls.Add(langCbo, 1, 0);
        cfgPanel.Controls.Add(row1); cfgPanel.Controls.Add(row2); cfgPanel.Controls.Add(row3); cfgPanel.Controls.Add(row4);
        cfgPanel.Controls.Add(projRow); cfgPanel.Controls.Add(thinkRow); cfgPanel.Controls.Add(langRow);
        // 2026-12-05: 启动行为（用户诉求：只跑 MCP 的人不想每次都被面板挡一下）。
        //   默认勾选 = 现状；取消勾选只影响"启动时弹不弹"，MCP/relay 与 HANK_SHOW 都不受影响。
        var startupRow = new TableLayoutPanel { Location = new Point(6, 272), Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 34, ColumnCount = 2, BackColor = Color.FromArgb(38, 39, 56) };
        startupRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        startupRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var lblStartup = new Label { Text = Loc.T("启动行为", "On startup"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(166, 227, 161), Font = font };
        var chkShowOnStartup = new CheckBox
        {
            Text = Loc.T("启动时显示面板", "Show the panel at startup"),
            Checked = ShowOnStartupEnabled(),
            Dock = DockStyle.Fill,
            Font = font,
            ForeColor = Color.FromArgb(205, 214, 244),
        };
        StartupCheckbox = chkShowOnStartup;
        chkShowOnStartup.CheckedChanged += (_, _) => { if (loadingStartupPref) return; SaveShowOnStartup(chkShowOnStartup.Checked); };
        startupRow.Controls.Add(lblStartup, 0, 0); startupRow.Controls.Add(chkShowOnStartup, 1, 0);
        cfgPanel.Controls.Add(startupRow);
        // 2026-10-11: optional extra config row (null in the open-source build -> layout unchanged).
        var extraRow = AdditionalCfgRowFactory?.Invoke(cfgPanel, font, 310);
        if (extraRow != null) { cfgPanel.Height = 344; cfgPanel.Controls.Add(extraRow); }
        // 全部子控件引用存起来，折叠时统一隐藏/显示
        cfgChildren = extraRow != null
            ? new System.Windows.Forms.Control[] { row1, row2, row3, row4, projRow, thinkRow, langRow, startupRow, extraRow }
            : new System.Windows.Forms.Control[] { row1, row2, row3, row4, projRow, thinkRow, langRow, startupRow };
        cfgExpandedHeight = cfgPanel.Height;   // 2026-11-06: 记下真实展开高度，折叠逻辑不再写死数字
    }

    private static System.Windows.Forms.Control[] cfgChildren = Array.Empty<System.Windows.Forms.Control>();
    private static bool cfgFolded = false;
    // 2026-11-06: 展开态高度的**单一来源**。构造完 UI 时按实际内容设定，折叠/展开只读它。
    // 起因：展开高度在构造处写 272、在 ToggleCfgPanel 里写死 234，加了「思考深度」那行后
    // 折叠一次再展开就少 38px，最后一行被切掉（Bro 实测报障）。
    private static int cfgExpandedHeight = 310;
    private static CheckBox? StartupCheckbox;      // 2026-12-05: 启动时显示面板（写 config.json ui.showOnStartup）
    private static bool loadingStartupPref = false;
    private static ComboBox? langCbo;         // 2026-09-14: 界面语言下拉（自动/中文/English）
    private static bool loadingLang = false;  // 语言下拉回显/重建期间抑制 SelectedIndexChanged

    // 折叠/展开配置区：折叠后只留一条 28px 标题条（输入区获得更多空间）
    private static void ToggleCfgPanel(Button btnFold)
    {
        cfgFolded = !cfgFolded;
        cfgPanel.Height = cfgFolded ? 28 : cfgExpandedHeight;   // 2026-11-06: 不再写死 234
        foreach (var ctl in cfgChildren)
        {
            if (ctl == btnFold) continue;
            // 2026-08-08: baseUrlBox 仅 custom 服务商可见，展开时也要按原规则恢复，不能无条件显示
            if (ctl == baseUrlBox)
            {
                ctl.Visible = !cfgFolded && currentProvider == "custom";
                continue;
            }
            ctl.Visible = !cfgFolded;
        }
        btnFold.Text = cfgFolded ? "▼" : "▲";
        // 折叠后配置区里塞一条当前模型摘要，展开时移除
        var old = cfgPanel.Controls.Find("cfgSummary", false).FirstOrDefault();
        if (cfgFolded)
        {
            if (old == null)
            {
                var summary = new Label { Text = "  ⚙ " + (string.IsNullOrEmpty(currentModel) ? Loc.T("未配置", "Not configured") : currentModel), Location = new Point(8, 4), Size = new Size(300, 20),
                    ForeColor = Color.FromArgb(166, 227, 161), Font = new Font("Microsoft YaHei", 8) };
                summary.Name = "cfgSummary";
                cfgPanel.Controls.Add(summary);
            }
            else old.Text = "  ⚙ " + (string.IsNullOrEmpty(currentModel) ? Loc.T("未配置", "Not configured") : currentModel);
        }
        else if (old != null) cfgPanel.Controls.Remove(old);
    }

    // 深色主题 ComboBox：主区 Flat 深色 + 下拉列表自绘深色（避免白色系统控件）
    private static void StyleCombo(ComboBox cbo)
    {
        cbo.FlatStyle = FlatStyle.Flat;
        cbo.BackColor = Color.FromArgb(30, 30, 46);
        cbo.ForeColor = Color.FromArgb(205, 214, 244);
        cbo.DrawMode = DrawMode.OwnerDrawFixed;
        cbo.DrawItem += (s, e) =>
        {
            if (e.Index < 0) return;
            var sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (var bg = new SolidBrush(sel ? Color.FromArgb(137, 180, 250) : Color.FromArgb(30, 30, 46)))
                e.Graphics.FillRectangle(bg, e.Bounds);
            var txt = cbo.GetItemText(cbo.Items[e.Index]);
            TextRenderer.DrawText(e.Graphics, txt, cbo.Font, e.Bounds,
                sel ? Color.FromArgb(30, 30, 46) : Color.FromArgb(205, 214, 244),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
    }

    private static System.Collections.Generic.List<string> GetModelsForProvider(string id)
    {
        foreach (var kv in llmPresets)
            if (kv.Key == id) return kv.Value ?? new System.Collections.Generic.List<string>();
        return new System.Collections.Generic.List<string>();
    }

    private static System.Collections.Generic.List<KeyValuePair<string, System.Collections.Generic.List<string>>> llmPresets = new();
    private static string currentProvider = "";
    private static string currentModel = "";
    private static string currentBaseUrl = "";

    // 拉取服务商预设 + 当前配置（启动时异步）
    private static async System.Threading.Tasks.Task LoadLlmOptionsAsync()
    {
        try
        {
            var resp = await hc.GetAsync(relayUrl + "/llm/options");
            var optBody = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                // 2026-11-30: 以前这里静默 return -> 客户看到的就是「服务商/模型下拉全空，且没有任何原因」
                SetStatus(Loc.T("● 读不到 AI 配置（HTTP " + (int)resp.StatusCode + "）：" + DescribeBody(optBody),
                                 "● Cannot read the AI config (HTTP " + (int)resp.StatusCode + "): " + DescribeBody(optBody)),
                          Color.FromArgb(243, 139, 168));
                PluginLog.Warn("Palette", "GET /llm/options failed: HTTP " + (int)resp.StatusCode + " body=" + DescribeBody(optBody));
                return;
            }
            var doc = ParseRelayJson(optBody, "GET /llm/options", (int)resp.StatusCode);
            if (!doc.RootElement.TryGetProperty("presets", out var presets)) return;
            llmPresets.Clear();
            providerCbo.Items.Clear();
            foreach (var pr in presets.EnumerateArray())
            {
                var id = pr.GetProperty("id").GetString() ?? "";
                var name = pr.GetProperty("name").GetString() ?? id;
                var models = new System.Collections.Generic.List<string>();
                if (pr.TryGetProperty("models", out var mArr))
                    foreach (var m in mArr.EnumerateArray()) models.Add(m.GetString() ?? "");
                llmPresets.Add(new KeyValuePair<string, System.Collections.Generic.List<string>>(id, models));
                providerCbo.Items.Add(new KeyValuePair<string, string>(id, name));
            }
            providerCbo.DisplayMember = "Value";
            // 回显当前配置
            if (doc.RootElement.TryGetProperty("current", out var cur) && cur.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                currentProvider = cur.GetProperty("provider").GetString() ?? "";
                currentModel = cur.GetProperty("model").GetString() ?? "";
                // key 不回显（安全）
                currentBaseUrl = cur.GetProperty("baseUrl").GetString() ?? "";
                for (int i = 0; i < providerCbo.Items.Count; i++)
                    if (((KeyValuePair<string, string>)providerCbo.Items[i]).Key == currentProvider) { providerCbo.SelectedIndex = i; break; }
                if (modelCbo.Items.Count > 0)
                    for (int i = 0; i < modelCbo.Items.Count; i++)
                        if ((string)modelCbo.Items[i] == currentModel) { modelCbo.SelectedIndex = i; break; }
                apiKeyBox.Text = "";
                baseUrlBox.Text = currentBaseUrl;
                // 2026-08-10: 回显轮数上限（0=无限；旧 relay 无此字段则保持默认 20）
                if (cur.TryGetProperty("maxTurns", out var mt))
                    turnsBox.Text = mt.ValueKind == System.Text.Json.JsonValueKind.Number ? mt.GetInt32().ToString() : (mt.GetString() ?? "20");
                // 2026-11-06: 回显思考深度（旧 relay 无此字段 → 保持「自动」）
                if (cur.TryGetProperty("thinking", out var th))
                {
                    var tv2 = th.GetString() ?? "auto";
                    for (int i = 0; i < thinkingCbo.Items.Count; i++)
                        if (((KeyValuePair<string, string>)thinkingCbo.Items[i]).Key == tv2) { thinkingCbo.SelectedIndex = i; break; }
                }

                // project echo (2026-08-17)
                try
                {
                    var pr = await hc.GetAsync(relayUrl + "/project");
                    var pt = await pr.Content.ReadAsStringAsync();
                    var pj = System.Text.Json.JsonDocument.Parse(pt);
                    if (pj.RootElement.TryGetProperty("project", out var pv))
                        projectBox.Text = pv.GetString() ?? "";
                }
                catch (System.Exception ex) { PluginLog.Warn("Palette", "failed to read the current project (GET /project): " + ex.Message); }
                // 项目列表（2026-08-17：下拉可编辑，选已有/输新名）
                try { await LoadProjectListAsync(); } catch (System.Exception ex) { PluginLog.Warn("Palette", "loading the project list failed: " + ex.Message); }
            }
            cfgLoaded = true;
        }
        catch (System.Exception ex)
        {
            PluginLog.Warn("Palette", "loading the palette config failed: " + ex.Message);
            SetStatus("● " + ex.Message, Color.FromArgb(243, 139, 168));   // 2026-11-30: 配置加载失败必须可见
        }
    }

    // 加载已有项目列表到下拉（2026-08-17：GET /projects）
    private static async System.Threading.Tasks.Task LoadProjectListAsync()
    {
        loadingProjects = true;
        try
        {
            var keep = projectBox.Text ?? "";
            projectBox.Items.Clear();
            projectBox.Items.Add(GlobalModeLabel);   // 2026-08-19: 固定项——无项目普通模式
            var resp = await hc.GetAsync(relayUrl + "/projects");
            var txt = await resp.Content.ReadAsStringAsync();
            var doc = System.Text.Json.JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("projects", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    var s = it.GetString();
                    if (!string.IsNullOrEmpty(s)) projectBox.Items.Add(s);
                }
            }
            // 当前无项目 → 显示“（全局模式）”；否则回显当前项目名
            projectBox.Text = string.IsNullOrEmpty(keep) ? GlobalModeLabel : keep;
        }
        finally { loadingProjects = false; }
    }

    // 下拉选中已有项目 → 自动切换（2026-08-17：无需点按钮）
    private static bool loadingProjects = false;
    private static string GlobalModeLabel => Loc.T("（全局模式）", "(Global mode)");   // 2026-08-19: 下拉固定项=无项目普通模式

    // 2026-11-06: 「测试连接」—— 真发一次最小请求（含一个 dummy 工具），把服务端原文错误显示给用户。
    // 为什么要带工具：用户真正会撞的坑是"这个模型不带工具调用"，不带 tools 的探测测不出来。
    private static async System.Threading.Tasks.Task TestLlmConnectionAsync()
    {
        if (providerCbo.SelectedItem is not KeyValuePair<string, string> prov) { SetStatus(Loc.T("● 请选服务商", "● Select a provider"), Color.FromArgb(249, 226, 175)); return; }
        // 2026-11-30: 模型框现在可编辑，Text 才是用户真正选的/输入的
        var model = (modelCbo.Text ?? "").Trim();
        if (model.Length == 0) model = modelCbo.SelectedItem as string;
        if (string.IsNullOrEmpty(model)) { SetStatus(Loc.T("● 请选模型", "● Select a model"), Color.FromArgb(249, 226, 175)); return; }
        var payload = new System.Collections.Generic.Dictionary<string, string>
        {
            ["provider"] = prov.Key,
            ["model"] = model,
            ["baseUrl"] = prov.Key == "custom" ? baseUrlBox.Text.Trim() : GetBaseUrlFor(prov.Key)
        };
        var key = apiKeyBox.Text.Trim();
        if (!string.IsNullOrEmpty(key)) payload["apiKey"] = key;
        if (thinkingCbo.SelectedItem is KeyValuePair<string, string> tk) payload["thinking"] = tk.Key;
        SetStatus(Loc.T("… 正在测试连接", "… testing connection"), Color.FromArgb(249, 226, 175));
        try
        {
            var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
            var resp = await hc.PostAsync(relayUrl + "/llm/test", content);
            var txt = await resp.Content.ReadAsStringAsync();
            var doc = System.Text.Json.JsonDocument.Parse(txt);
            var ok = doc.RootElement.TryGetProperty("ok", out var okv) && okv.GetBoolean();
            if (ok)
            {
                var ep = doc.RootElement.TryGetProperty("endpoint", out var epv) ? (epv.GetString() ?? "chat") : "chat";
                var ms = doc.RootElement.TryGetProperty("latencyMs", out var msv) ? msv.GetInt32() : 0;
                SetStatus(Loc.T("● 连接正常 ", "● OK ") + ep + " " + ms + "ms", Color.FromArgb(166, 227, 161));
            }
            else
            {
                var err = doc.RootElement.TryGetProperty("error", out var e1) ? (e1.GetString() ?? "") : "";
                var hint = doc.RootElement.TryGetProperty("hint", out var e2) ? (e2.GetString() ?? "") : "";
                SetStatus(Loc.T("● 测试失败: ", "● Failed: ") + hint, Color.FromArgb(243, 139, 168));
                PluginLog.Warn("Palette", "LLM probe failed: " + err);
            }
        }
        catch (System.Exception ex)
        {
            SetStatus(Loc.T("● 测试异常: ", "● Test error: ") + ex.Message, Color.FromArgb(243, 139, 168));
        }
    }

    // 保存模型+key → POST /llm/config（热更新）
    private static async System.Threading.Tasks.Task SaveLlmConfigAsync()
    {
        if (providerCbo.SelectedItem is not KeyValuePair<string, string> prov) { SetStatus(Loc.T("● 请选服务商", "● Select a provider"), Color.FromArgb(249, 226, 175)); return; }
        // 2026-11-30: 模型框现在可编辑，Text 才是用户真正选的/输入的
        var model = (modelCbo.Text ?? "").Trim();
        if (model.Length == 0) model = modelCbo.SelectedItem as string;
        if (string.IsNullOrEmpty(model)) { SetStatus(Loc.T("● 请选模型", "● Select a model"), Color.FromArgb(249, 226, 175)); return; }
        var key = apiKeyBox.Text.Trim();
        // 2026-08-10: key 可为空——仅改轮数等配置时无需重填（relay 端: 空 key 且无历史配置才报错）
        // 2026-08-10: 轮数校验（空=不改；需 ≥0 整数；0=无限）
        var turnsText = turnsBox.Text.Trim();
        int tv = 20;
        if (turnsText != "")
        {
            if (!int.TryParse(turnsText, out tv) || tv < 0)
            { SetStatus(Loc.T("● 上限需为 ≥0 的数字", "● Limit must be a number ≥ 0"), Color.FromArgb(249, 226, 175)); return; }
        }
        var payload = new System.Collections.Generic.Dictionary<string, string>
        {
            ["provider"] = prov.Key,
            ["model"] = model,
            ["baseUrl"] = prov.Key == "custom" ? baseUrlBox.Text.Trim() : GetBaseUrlFor(prov.Key)
        };
        if (!string.IsNullOrEmpty(key)) payload["apiKey"] = key;
        if (turnsText != "") payload["maxTurns"] = tv.ToString();
        // 2026-11-06: 思考深度（统一档位，具体参数由 relay 侧能力层映射）
        payload["thinking"] = thinkingCbo.SelectedItem is KeyValuePair<string, string> tk ? tk.Key : "auto";
        try
        {
            var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
            var resp = await hc.PostAsync(relayUrl + "/llm/config", content);

            // project save (2026-08-17)
            try
            {
                var projText = (projectBox.Text ?? "").Trim();
                var projPayload = new System.Collections.Generic.Dictionary<string, string> { ["project"] = projText == GlobalModeLabel ? "" : projText };
                var projContent = new StringContent(System.Text.Json.JsonSerializer.Serialize(projPayload), System.Text.Encoding.UTF8, "application/json");
                await hc.PostAsync(relayUrl + "/project", projContent);
            }
            catch (System.Exception ex) { PluginLog.Warn("Palette", "failed to switch project (POST /project): " + ex.Message); }
            var txt = await resp.Content.ReadAsStringAsync();
            var doc = System.Text.Json.JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            {
                SetStatus(Loc.T("● 已保存: ", "● Saved: ") + (doc.RootElement.TryGetProperty("model", out var mdl) ? mdl.GetString() : prov.Key + "/" + model), Color.FromArgb(166, 227, 161));
                apiKeyBox.Text = "";  // 保存后清空 key（不回显）
                await RefreshModelsDynamicAsync(prov.Key, payload["baseUrl"], "");  // 2026-10-15 保存后刷新模型列表
            }
            else SetStatus(Loc.T("● 保存失败: ", "● Save failed: ") + (doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : Loc.T("未知", "unknown")), Color.FromArgb(243, 139, 168));
        }
        catch (System.Exception e) { SetStatus(Loc.T("● 保存失败: ", "● Save failed: ") + e.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-10-15: 动态拉取服务商模型（POST /llm/models）—— 成功则替换下拉，失败则静默保留预设
    private static async System.Threading.Tasks.Task RefreshModelsDynamicAsync(string providerId, string baseUrl, string apiKey)
    {
        try
        {
            var payload = new System.Collections.Generic.Dictionary<string, string> { ["provider"] = providerId };
            if (!string.IsNullOrEmpty(baseUrl)) payload["baseUrl"] = baseUrl;
            if (!string.IsNullOrEmpty(apiKey)) payload["apiKey"] = apiKey;
            var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
            var resp = await hc.PostAsync(relayUrl + "/llm/models", content);
            var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!(doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean()) || !doc.RootElement.TryGetProperty("models", out var arr)) return;
            var cur = modelCbo.SelectedItem as string;
            var ids = new System.Collections.Generic.List<string>();
            foreach (var m in arr.EnumerateArray()) { var mid = m.TryGetProperty("id", out var iv) ? iv.GetString() : null; if (!string.IsNullOrEmpty(mid)) ids.Add(mid); }
            if (ids.Count == 0) return;
            modelCbo.Items.Clear();
            foreach (var m in ids) modelCbo.Items.Add(m);
            if (!string.IsNullOrEmpty(cur) && ids.Contains(cur)) modelCbo.SelectedItem = cur;
            else modelCbo.SelectedIndex = 0;
        }
        catch (System.Exception ex)
        {
            PluginLog.Warn("Palette", "failed to fetch models dynamically (POST /llm/models); using presets: " + ex.Message);
            SetStatus(Loc.T("● 拉模型列表失败: ", "● Fetching the model list failed: ") + ex.Message, Color.FromArgb(249, 226, 175));   // 2026-11-30: 拉不到要说出来，别静默留空
        }
    }

    // 2026-10-15: 清除已保存的 AI 配置（服务商/模型/Key）
    private static async System.Threading.Tasks.Task ClearLlmConfigAsync()
    {
        var ans = MessageBox.Show(
            Loc.T("确定清除已保存的 AI 配置（服务商 / 模型 / Key）？清除后需重新填写。", "Clear the saved AI config (provider / model / key)? You will need to enter it again."),
            Loc.T("确认清除", "Confirm clear"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (ans != DialogResult.OK) return;
        try
        {
            var content = new StringContent("{\"clear\":true}", System.Text.Encoding.UTF8, "application/json");
            var resp = await hc.PostAsync(relayUrl + "/llm/config", content);
            var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("ok", out var okk) && okk.GetBoolean())
            {
                apiKeyBox.Text = "";
                baseUrlBox.Text = "";
                SetStatus(Loc.T("● 已清除 AI 配置（可重新选服务商并填 Key）", "● AI config cleared (pick a provider and enter a key again)"), Color.FromArgb(249, 226, 175));
            }
            else SetStatus(Loc.T("● 清除失败: ", "● Clear failed: ") + (doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : "?"), Color.FromArgb(243, 139, 168));
        }
        catch (System.Exception e) { SetStatus(Loc.T("● 清除失败: ", "● Clear failed: ") + e.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-10-15: 用户直达路径——知识库文件夹 / AI 记忆（以前没有入口）
    private static string PanelRootDir() { try { return PluginRuntime.ProjectRoot(); } catch { return ""; } }
    private static void OpenKnowledgeFolder()
    {
        try
        {
            // 知识库目录跟 relay 同源（configPath 的上级目录），否则会和实际摄取目录不一致
            var kb = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(RelayConfigPath()) ?? PanelRootDir(), "user-knowledge");
            System.IO.Directory.CreateDirectory(kb);
            System.Diagnostics.Process.Start("explorer.exe", kb);
            SetStatus(Loc.T("● 把规范/PDF/Excel 放进这个文件夹，再对我说「整理知识库」", "● Put specs / PDF / Excel in this folder, then tell me “organize the knowledge base”"), Color.FromArgb(166, 227, 161));
        }
        catch (System.Exception ex) { SetStatus(Loc.T("● 打开失败: ", "● Open failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-10-23 (Bro): the manual ships next to node.exe / config.json. Open THAT copy (offline,
    // matches the installed version) instead of a web link. Fall back to the autoloader help page
    // when an older install has no manual at the root.
    // 2026-12-21 (Marketplace review): single lookup shared by the palette F1 filter and the
    // ribbon button tooltip (F1 on hover needs the same help file). Returns null when no manual
    // can be found, so callers can degrade instead of throwing.
    internal static string? FindUserManualPath()
    {
        var candidates = new System.Collections.Generic.List<string>();
        try
        {
            var relayDir = System.IO.Path.GetDirectoryName(RelayConfigPath()) ?? "";
            if (relayDir.Length > 0) candidates.Add(System.IO.Path.Combine(relayDir, "\u4f7f\u7528\u624b\u518c.html"));
            var root = PanelRootDir();
            if (root.Length > 0)
            {
                candidates.Add(System.IO.Path.Combine(root, "\u4f7f\u7528\u624b\u518c.html"));
                candidates.Add(System.IO.Path.Combine(root, "help.html"));
            }
            try
            {
                var appPlugins = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Autodesk", "ApplicationPlugins");
                // bundle folders: current name first, then the historical one (older installs)
                candidates.Add(System.IO.Path.Combine(appPlugins, "Hank.bundle", "Contents", "Help", "index.html"));
                candidates.Add(System.IO.Path.Combine(appPlugins, "Hank.bundle", "Contents", "Help", "index.html"));
            }
            catch { /* optional help index path probe */ }
        }
        catch { /* best-effort path probing */ }
        foreach (var path in candidates)
        {
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path)) return path;
        }
        return null;
    }

    private static void OpenUserManual()
    {
        try
        {
            var path = FindUserManualPath();
            if (path != null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                PluginLog.Info("Palette", "user manual opened: " + path);
                SetStatus(Loc.T("● 已打开使用手册", "● User guide opened"), Color.FromArgb(166, 227, 161));
                return;
            }
            SetStatus(Loc.T("● 未找到使用手册（安装目录下的 使用手册.html）", "● User guide not found (the manual file is missing from the install folder)"), Color.FromArgb(249, 226, 175));
        }
        catch (System.Exception ex) { SetStatus(Loc.T("● 打开失败: ", "● Open failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-10-19: 多源只读知识库——打开 config.json 让用户加 knowledgeSources
    //   （源目录只读引用，不复制不搬文件；派生缓存仍落 user-knowledge/.cache/）
    private static void OpenKnowledgeConfig()
    {
        try
        {
            var cfg = RelayConfigPath();
            if (!System.IO.File.Exists(cfg))
            {
                SetStatus(Loc.T("● 找不到 config.json（先让面板初始化一次）", "● config.json not found (run the palette once to initialise)"), Color.FromArgb(249, 226, 175));
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo(cfg) { UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
            SetStatus(Loc.T("● 在 knowledgeSources 里加文件夹路径（只读，不搬文件），改完说「整理知识库」", "● Add folder paths under knowledgeSources (read-only, nothing copied), then say “organize the knowledge base”"), Color.FromArgb(166, 227, 161));
        }
        catch (System.Exception ex) { SetStatus(Loc.T("● 打开失败: ", "● Open failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-10-19: 权威 config.json 路径 = **relay 正在读的那一份**
    //   坑：bundle 里也有一份 config.json，ProjectRoot() 在 bundle 布局下会指到 Contents，
    //   于是面板把知识源写进 bundle 副本，而 relay/agent 读的是 D:\new-acad → 用户操作静默失效。
    private static string RelayConfigPath()
    {
        try
        {
            var url = "http://127.0.0.1:" + PluginRuntime.RelayPort + "/health";
            var body = System.Threading.Tasks.Task.Run(() =>
            {
                using var http = NewLocalHttpClient(TimeSpan.FromSeconds(2));
                return http.GetStringAsync(url).GetAwaiter().GetResult();
            }).GetAwaiter().GetResult();
            var node = System.Text.Json.Nodes.JsonNode.Parse(body);
            if (node is System.Text.Json.Nodes.JsonObject jo && jo["configPath"] is System.Text.Json.Nodes.JsonValue v)
            {
                var cp = v.ToString();
                if (!string.IsNullOrWhiteSpace(cp)) return cp;
            }
        }
        catch { /* relay 不可达 → 回退 */ }
        return System.IO.Path.Combine(PanelRootDir(), "config.json");
    }

    // 2026-10-19: 普通用户不该手改 JSON —— 知识源设置对话框（添加/移除文件夹）
    private sealed class HandleOwner : IWin32Window
    {
        public IntPtr Handle { get; }
        public HandleOwner(IntPtr h) { Handle = h; }
    }

    private static string ValidateSourcePath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return Loc.T("路径为空", "empty path");
        if (!System.IO.Path.IsPathRooted(p)) return Loc.T("必须是绝对路径", "must be an absolute path");
        if (p.StartsWith(@"\\?\") || p.StartsWith(@"\\.\")) return Loc.T("不支持设备路径", "device paths are not supported");
        if (p.StartsWith(@"\\")) return Loc.T("不支持网络路径（请先映射盘符）", "network paths are not supported (map a drive first)");
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var sys32 = System.IO.Path.Combine(windir, "System32");
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var lp = p.TrimEnd('\\').ToLowerInvariant();
        foreach (var d in new[] { windir, sys32, pf, pf86 })
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            var dl = d.TrimEnd('\\').ToLowerInvariant();
            if (lp == dl || lp.StartsWith(dl + "\\")) return Loc.T("系统目录不能作为知识源", "system folders are not allowed");
        }
        if (!System.IO.Directory.Exists(p)) return Loc.T("文件夹不存在", "folder does not exist");
        return "";
    }

    /// <summary>
    /// 2026-11-24: 统一的 config.json 写入口（读全量 -> 改一段 -> 备份 .bak -> 写 .tmp -> 原子替换）。
    /// 走的是 security_boundary 白名单里允许的 "WriteAllText(tmp, json" 模式，
    /// 不允许各处自己直接写 cfgPath —— 那条测试会拦。
    /// section 支持 "ui.palette" 这种点路径。
    /// </summary>
    // 2026-12-05: 载荷放宽到 JsonNode —— 布尔/字符串这类叶子值也要能写（ui.showOnStartup）。
    //   注意：中间节点仍按段建对象，不会覆盖同级其它键。
    private static bool SaveConfigSection(string cfgPath, string section, System.Text.Json.Nodes.JsonNode payload)
    {
        try
        {
            System.Text.Json.Nodes.JsonObject jo;
            if (System.IO.File.Exists(cfgPath))
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(cfgPath));
                jo = node as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            }
            else { jo = new System.Text.Json.Nodes.JsonObject(); }

            var parts = section.Split('.');
            var cur = jo;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (cur[parts[i]] is not System.Text.Json.Nodes.JsonObject nxt)
                {
                    nxt = new System.Text.Json.Nodes.JsonObject();
                    cur[parts[i]] = nxt;
                }
                cur = nxt;
            }
            cur[parts[parts.Length - 1]] = payload;

            var json = jo.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            try { if (System.IO.File.Exists(cfgPath)) System.IO.File.Copy(cfgPath, cfgPath + ".bak", true); } catch { /* backup copy is best-effort; the write below still lands */ }
            var tmp = cfgPath + ".tmp";
            System.IO.File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(false));
            System.IO.File.Move(tmp, cfgPath, true);
            return true;
        }
        catch (SysExc) { return false; }
    }

    private static bool SaveKnowledgeSources(string cfgPath, System.Collections.Generic.List<(string Path, string Label)> items)
    {
        try
        {
            System.Text.Json.Nodes.JsonObject jo;
            if (System.IO.File.Exists(cfgPath))
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(cfgPath));
                if (node is not System.Text.Json.Nodes.JsonObject obj)
                    throw new SysExc(Loc.Tk("error.configNotObject"));
                jo = obj;
            }
            else jo = new System.Text.Json.Nodes.JsonObject();

            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var it in items)
            {
                var o = new System.Text.Json.Nodes.JsonObject();
                o["path"] = it.Path;
                o["label"] = it.Label;
                arr.Add(o);
            }
            jo["knowledgeSources"] = arr;
            var json = jo.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            // 写前备份，出问题可回滚（只保留一份 .bak）
            try { if (System.IO.File.Exists(cfgPath)) System.IO.File.Copy(cfgPath, cfgPath + ".bak", true); } catch { /* backup copy is best-effort; the write below still lands */ }
            var tmp = cfgPath + ".tmp";
            System.IO.File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(false));
            System.IO.File.Move(tmp, cfgPath, true);
            return true;
        }
        catch (SysExc ex)
        {
            SetStatus(Loc.T("● 保存失败: ", "● Save failed: ") + ex.Message, Color.FromArgb(243, 139, 168));
            return false;
        }
    }

    private static void OpenKnowledgeSourcesDialog()
    {
        try
        {
            var cfgPath = RelayConfigPath();
            var items = new System.Collections.Generic.List<(string Path, string Label)>();

            // 读现有配置（解析失败 → 只读展示空表，且保存时也走保护）
            try
            {
                if (System.IO.File.Exists(cfgPath))
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(cfgPath));
                    if (node is System.Text.Json.Nodes.JsonObject jo0 && jo0["knowledgeSources"] is System.Text.Json.Nodes.JsonArray arr0)
                    {
                        foreach (var it in arr0)
                        {
                            string path = null, label = null;
                            if (it is System.Text.Json.Nodes.JsonValue v) path = v.ToString();
                            else if (it is System.Text.Json.Nodes.JsonObject o2 && o2["path"] is System.Text.Json.Nodes.JsonValue pv)
                            {
                                path = pv.ToString();
                                label = (o2["label"] as System.Text.Json.Nodes.JsonValue)?.ToString();
                            }
                            if (string.IsNullOrWhiteSpace(path)) continue;
                            if (string.IsNullOrWhiteSpace(label)) label = System.IO.Path.GetFileName(path.TrimEnd('\\'));
                            items.Add((path, label));
                        }
                    }
                }
            }
            catch { /* 读不到就当空表 */ }

            var dlg = new Form
            {
                Text = Loc.T("知识源设置（只读引用）", "Knowledge sources (read-only)"),
                Width = 720, Height = 480,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false,
                Font = new Font("Microsoft YaHei", 9),
                BackColor = Color.FromArgb(30, 31, 44), ForeColor = Color.FromArgb(205, 214, 244),
            };

            var tipText = Loc.T(
                    "把你已有的规范 / 资料文件夹加进来，AI 就能按需引用。\n→ 源文件夹只读：不会修改、不会移动、不会复制原文件。\n→ 为了能检索，抽取出的文本会缓存到 user-knowledge\\.cache\\（可随时点“清空缓存”）。\n→ 保存后会自动建立/更新索引（增量，源目录始终只读）。",
                    "Add your existing spec / reference folders so the AI can cite them on demand.\n→ Source folders are read-only: nothing is modified, moved or copied.\n→ To make them searchable, extracted text is cached in user-knowledge\\.cache\\ (use “Clear cache” anytime).\n→ Saving rebuilds the index automatically (incremental; sources stay read-only).");
            // 2026-10-19: 说明改成**只读文本框**——可滚动、可选中复制，中英文任意长度都不会被裁
            var tip = new TextBox
            {
                Dock = DockStyle.Top,
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(24, 24, 37),
                ForeColor = Color.FromArgb(166, 227, 161),
                Font = new Font("Microsoft YaHei", 9),
                Height = 104,
                TabStop = false,
                ShortcutsEnabled = true,
                Text = tipText.Replace("\n", "\r\n"),
            };

            var lv = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(24, 24, 37),
                ForeColor = Color.FromArgb(205, 214, 244),
            };
            lv.Columns.Add(Loc.T("文件夹（只读）", "Folder (read-only)"), 470);
            lv.Columns.Add(Loc.T("标签", "Label"), 160);

            void Refill()
            {
                lv.BeginUpdate();
                lv.Items.Clear();
                foreach (var it in items)
                {
                    var li = new ListViewItem(it.Path);
                    li.SubItems.Add(it.Label);
                    li.Tag = it.Path;
                    lv.Items.Add(li);
                }
                lv.EndUpdate();
            }
            Refill();

            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(8, 8, 8, 8) };
            var bAdd = new Button { Text = Loc.T("添加文件夹…", "Add folder…"), Width = 130, Height = 30 };
            var bDel = new Button { Text = Loc.T("移除选中", "Remove selected"), Width = 120, Height = 30 };
            var bClear = new Button { Text = Loc.T("清空缓存", "Clear cache"), Width = 110, Height = 30 };
            var bSave = new Button { Text = Loc.T("保存并使用", "Save & use"), Width = 130, Height = 30 };
            var bCancel = new Button { Text = Loc.T("取消", "Cancel"), Width = 90, Height = 30 };

            bAdd.Click += (_, _) =>
            {
                using var fb = new FolderBrowserDialog { Description = Loc.T("选择要作为知识源的文件夹（只读，不会被修改）", "Pick a folder to use as a read-only knowledge source"), ShowNewFolderButton = false };
                if (fb.ShowDialog(dlg) != DialogResult.OK) return;
                var why = ValidateSourcePath(fb.SelectedPath);
                if (why != "") { SetStatus("● " + why, Color.FromArgb(243, 139, 168)); return; }
                foreach (var it in items)
                    if (string.Equals(it.Path.TrimEnd('\\'), fb.SelectedPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    { SetStatus(Loc.T("● 这个文件夹已经加过了", "● That folder is already in the list"), Color.FromArgb(249, 226, 175)); return; }
                items.Add((fb.SelectedPath, System.IO.Path.GetFileName(fb.SelectedPath.TrimEnd('\\'))));
                Refill();
            };

            bDel.Click += (_, _) =>
            {
                if (lv.SelectedItems.Count == 0) return;
                var path = lv.SelectedItems[0].Tag as string;
                items.RemoveAll(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                Refill();
            };

            // 2026-12-10: 抽取的文本会缓存到 user-knowledge\.cache\；这里给用户一个清空入口，
            // 免得“只读、不复制”的说明被缓存打脸（源文件不动，缓存可重建）。
            bClear.Click += (_, _) =>
            {
                var kbDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(cfgPath) ?? PanelRootDir(), "user-knowledge");
                var ask = Loc.T(
                    "清空知识库缓存（user-knowledge\\.cache\\ 里抽取的文本，不含源文件）？",
                    "Clear the knowledge cache (extracted text in user-knowledge\\.cache\\; source files are not touched)?");
                if (System.Windows.Forms.MessageBox.Show(dlg, ask, Loc.T("确认", "Confirm"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                var del = 0;
                try
                {
                    var cacheDir = System.IO.Path.Combine(kbDir, ".cache");
                    if (System.IO.Directory.Exists(cacheDir))
                    {
                        del = System.IO.Directory.GetFiles(cacheDir, "*", System.IO.SearchOption.AllDirectories).Length;
                        // 2026-12-10: 整目录删（只删文件会留下空的 <sourceId> 子目录，看着像没清干净）
                        try { System.IO.Directory.Delete(cacheDir, true); } catch { /* cache cleanup is best-effort */ }
                    }
                    var idx = System.IO.Path.Combine(kbDir, "_index.md");
                    if (System.IO.File.Exists(idx)) { try { System.IO.File.Delete(idx); } catch { /* cache cleanup is best-effort */ } }
                    SetStatus(Loc.T("● 已清空知识库缓存（" + del + " 个文件），正在重建索引…", "● Cache cleared (" + del + " files); rebuilding the index…"), Color.FromArgb(249, 226, 175));
                    StartKbAutoIndex();
                }
                catch (System.Exception ex) { SetStatus("● " + ex.Message, Color.FromArgb(243, 139, 168)); }
            };

            bSave.Click += (_, _) =>
            {
                if (SaveKnowledgeSources(cfgPath, items))
                {
                    SetStatus(Loc.T("● 已保存 " + items.Count + " 个知识源，正在建立索引…", "● Saved " + items.Count + " source(s); building the index…"), Color.FromArgb(249, 226, 175));
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                    // 2026-12-11: 保存后自动重建索引（直接走 relay，不经 LLM，不烧 token）
                    StartKbAutoIndex();
                }
            };
            bCancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

            bar.Controls.Add(bAdd);
            bar.Controls.Add(bDel);
            bar.Controls.Add(bClear);
            bar.Controls.Add(bSave);
            bar.Controls.Add(bCancel);

            dlg.Controls.Add(lv);
            dlg.Controls.Add(bar);
            dlg.Controls.Add(tip);
            dlg.AcceptButton = null;
            dlg.CancelButton = bCancel;

            var mainH = IntPtr.Zero;
            try { mainH = Autodesk.AutoCAD.ApplicationServices.Application.MainWindow?.Handle ?? IntPtr.Zero; } catch { /* main window handle probe; falls back to modeless dialog */ }
            if (mainH != IntPtr.Zero) dlg.ShowDialog(new HandleOwner(mainH));
            else dlg.ShowDialog();
        }
        catch (SysExc ex)
        {
            SetStatus(Loc.T("● 打开设置失败: ", "● Failed to open settings: ") + ex.Message, Color.FromArgb(243, 139, 168));
        }
    }

    private static void ViewAiMemory()
    {
        try
        {
            var f = System.IO.Path.Combine(PanelRootDir(), "server", "memory", "agent-memory.md");
            if (!System.IO.File.Exists(f)) { SetStatus(Loc.T("● 还没有记忆内容", "● No memory yet"), Color.FromArgb(249, 226, 175)); return; }
            System.Diagnostics.Process.Start("notepad.exe", f);
        }
        catch (System.Exception ex) { SetStatus(Loc.T("● 打开失败: ", "● Open failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    private static string GetBaseUrlFor(string id)
    {
        return GetPresetBaseUrl(id);
    }

    private static string GetPresetBaseUrl(string id)
    {
        // 服务商默认 baseUrl（与 relay LLM_PRESETS 一致；custom 用输入框）
        switch (id)
        {
            case "deepseek": return "https://api.deepseek.com/v1";
            case "openai": return "https://api.openai.com/v1";
            case "qwen": return "https://dashscope.aliyuncs.com/compatible-mode/v1";
            case "kimi": return "https://api.moonshot.cn/v1";
            case "zhipu": return "https://open.bigmodel.cn/api/paas/v4";
            case "minimax": return "https://api.minimax.chat/v1";
            case "openrouter": return "https://openrouter.ai/api/v1";
            case "xai": return "https://api.x.ai/v1";
            default: return "";
        }
    }

    internal static void SetStatus(string text, Color color)
    {
        // 2026-08-12 M4: 控件句柄销毁后 Invoke 抛异常(定时器线程未处理异常→进程崩)——加 IsHandleCreated 保护
        if (statusLbl == null || !statusLbl.IsHandleCreated) return;
        try
        {
            statusLbl.Invoke(new Action(() => {
                if (statusLbl == null || statusLbl.IsDisposed) return;
                statusLbl.Text = "  " + text;
                statusLbl.ForeColor = color;
            }));
        }
        catch {
            /* best-effort: the status label may be disposed while a background thread updates it */
        }
    }

    private static void Add(string who, string t, string? ts = null)
    {
        var prefix = who == "me" ? " \u25b6 " : who == "hank" ? " \u25c0 " : "  ";
        // 时间: 优先传入的（relay 返回的 AI 完成时刻），否则本地当前时刻（用户发送时刻）
        var timeStr = ts ?? DateTime.Now.ToString("HH:mm:ss");
        // 2026-08-08: 首条也加前导换行——"汉克就绪"下移一行，避开状态栏下沿的 1px 裁切
        msgs.AppendText("\n");
        // 时间戳用灰色独立着色，和正文区分（RichTextBox 按 SelectionColor 分段着色）
        var tsColor = who == "me" ? Color.FromArgb(137, 180, 250) : Color.FromArgb(147, 153, 178);
        msgs.SelectionColor = tsColor;
        msgs.AppendText("[" + timeStr + "]");
        msgs.SelectionColor = who == "me" ? Color.FromArgb(249, 226, 175) : Color.FromArgb(205, 214, 244);
        msgs.AppendText(prefix + t);
        msgs.SelectionStart = msgs.TextLength;
        msgs.ScrollToCaret();
    }

    private static void AddSafe(string who, string t, string? ts = null)
    {
        if (msgs != null && msgs.IsHandleCreated)
            msgs.Invoke(new Action(() => Add(who, t, ts)));
    }

    // ISO 时间 → HH:mm:ss（本地时区）
    private static string? FormatRelayTime(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return null;
        // 2026-10-23: parse round-trip kind first -- DateTime.Parse follows the machine locale and
        // throws for an ISO string on some cultures (e.g. de-DE), which silently blanked the time.
        try
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (DateTime.TryParse(iso, inv, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                return dt.ToLocalTime().ToString("HH:mm:ss", inv);
            if (DateTimeOffset.TryParse(iso, inv, System.Globalization.DateTimeStyles.RoundtripKind, out var dto))
                return dto.ToLocalTime().ToString("HH:mm:ss", inv);
            return "";
        }
        catch { return null; }
    }

    private static void StartTimers()
    {
        // 防重：重复 Show（Hide 后再 Show）不再叠加创建 Timer，旧 Timer 先停并释放
        StopTimers();

        statusTimer = new System.Timers.Timer(10000);
        statusTimer.Elapsed += (_, _) => CheckRelay();
        statusTimer.AutoReset = true;
        statusTimer.Start();

        // 2026-08-12: SSE 实时回复（替代 2s 轮询 /replies，断线 3s 自动重连）
        StartRepliesSse();
        StartToolsTimer();   // 2026-10-21: 工具事件合并刷新（200ms，UI 线程）
    }

    // 2026-08-12 M4: 插件卸载时调用——停 Timer + SSE
    public static void StopForUnload()
    {
        try { StopTimers(); } catch {
            /* by design: unload teardown is best-effort */
        }
        try { StopRepliesSse(); } catch {
            /* by design: unload teardown is best-effort */
        }
    }

    private static void StopTimers()
    {
        StopRepliesSse();
        StopToolsTimer();   // 2026-10-21
        if (statusTimer != null)
        {
            statusTimer.Stop();
            statusTimer.Dispose();
            statusTimer = null!;
        }
    }

    // 2026-12-11: 知识库自动索引 —— 保存知识源 / 清空缓存后直接走 relay（不经 LLM），
    // 面板启动若发现索引过期也走这里。全程在后台线程，失败只影响状态栏提示。
    private static void StartKbAutoIndex()
    {
        _ = Task.Run(() =>
        {
            try
            {
                kbLastCheckMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                using var http = NewLocalHttpClient(TimeSpan.FromMinutes(10));
                using var resp = http.PostAsync(relayUrl + "/kb/reindex", new StringContent("{}", Encoding.UTF8, "application/json")).Result;
                var body = resp.Content.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("busy", out var busy) && busy.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    SetStatus(Loc.T("● 知识库正在索引中…", "● Knowledge index is already running…"), Color.FromArgb(249, 226, 175));
                    return;
                }
                if (root.TryGetProperty("ok", out var okv) && okv.ValueKind == System.Text.Json.JsonValueKind.True && root.TryGetProperty("report", out var rep))
                {
                    var files = rep.TryGetProperty("files", out var f) ? f.GetInt32() : 0;
                    var extracted = rep.TryGetProperty("extracted", out var newCount) ? newCount.GetInt32() : 0;
                    var errs = (rep.TryGetProperty("errors", out var er) && er.ValueKind == System.Text.Json.JsonValueKind.Array) ? er.GetArrayLength() : 0;
                    SetStatus(Loc.T("● 知识库索引完成：" + files + " 篇（新抽取 " + extracted + (errs > 0 ? "，失败 " + errs : "") + "）",
                                    "● Knowledge base indexed: " + files + " file(s), " + extracted + " new" + (errs > 0 ? ", " + errs + " failed" : "")),
                              errs > 0 ? Color.FromArgb(249, 226, 175) : Color.FromArgb(166, 227, 161));
                }
                else
                {
                    var err = root.TryGetProperty("error", out var e2) ? e2.GetString() : "";
                    SetStatus(Loc.T("● 知识库索引失败: ", "● Knowledge index failed: ") + (err ?? ""), Color.FromArgb(243, 139, 168));
                }
            }
            catch (System.Exception ex)
            {
                SetStatus(Loc.T("● 知识库索引失败: ", "● Knowledge index failed: ") + ex.Message, Color.FromArgb(243, 139, 168));
            }
        });
    }

    private static void CheckKbStaleness()
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var http = NewLocalHttpClient(TimeSpan.FromSeconds(60));
                var body = http.GetStringAsync(relayUrl + "/kb/status").Result;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("stale", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    var ch = root.TryGetProperty("changedSources", out var c) ? c.GetInt32() : 0;
                    SetStatus(Loc.T("● 知识库索引已过期（" + ch + " 个源有变化），正在重建…", "● Knowledge index is stale (" + ch + " source(s) changed); rebuilding…"), Color.FromArgb(249, 226, 175));
                    StartKbAutoIndex();
                }
            }
            catch { /* relay 未起 / 解析失败 → 等下次 */ }
        });
    }
    private static void CheckRelay()
    {
        try
        {
            // 修复: 改用 /health 只查状态，不再 GET /replies（/replies 是取走即清空，
            // 状态检查会静默吞掉 AI 回复导致面板"发了没反应"）
            var resp = hc.GetAsync(relayUrl + "/status").Result;
            if (resp.IsSuccessStatusCode)
            {
                var json = resp.Content.ReadAsStringAsync().Result;
                var doc = System.Text.Json.JsonDocument.Parse(json);
                var state = doc.RootElement.TryGetProperty("state", out var st) ? st.GetString() : "";
                var mode = doc.RootElement.TryGetProperty("mode", out var md) ? md.GetString() : "";
                var model = doc.RootElement.TryGetProperty("model", out var ml) ? ml.GetString() : "";
                var cad = doc.RootElement.TryGetProperty("cadSession", out var cs) && cs.GetBoolean();
                var progress = doc.RootElement.TryGetProperty("progress", out var pg) ? pg.GetString() : "";
                // 状态栏: ● 在线 | 模式/模型 | CAD ｜实时进度
                var label = "●" + (state == "thinking" ? Loc.T("思考中", "Thinking") : state == "queued" ? Loc.T("排队中", "Queued") : Loc.T("在线", "Online"));
                if (!string.IsNullOrEmpty(mode)) label += " | " + mode + (string.IsNullOrEmpty(model) ? "" : "/" + model);
                if (cad) label += " | CAD";
                statusBase = label;
                progressText = progress ?? "";   // 轮询只作兜底；正常由 SSE progress 事件实时刷新
                RenderStatus();
                var nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;   // 2026-12-11: 每 60s 复查知识库是否过期（会话内也能发现源目录改动）
                if (nowMs - kbLastCheckMs > 60000) { kbLastCheckMs = nowMs; CheckKbStaleness(); }
            }
            else SetStatus(Loc.T("● 异常", "● Error"), Color.FromArgb(249, 226, 175));
        }
        catch { SetStatus(Loc.T("● 离线", "● Offline"), Color.FromArgb(243, 139, 168)); }
    }

    /// <summary>状态栏渲染：base + ｜进度（进度非空时用黄色高亮）。可在任意线程调用（SetStatus 内部 Invoke 回 UI 线程）。</summary>
    private static void RenderStatus()
    {
        var label = string.IsNullOrEmpty(statusBase) ? "●" : statusBase;   // base 未就绪时别只画半截
        if (!string.IsNullOrEmpty(progressText))
        {
            label += " ｜" + (progressText.Length > 18 ? progressText.Substring(0, 18) + "…" : progressText);
            SetStatus(label, Color.FromArgb(249, 226, 175));
        }
        else SetStatus(label, Color.FromArgb(166, 227, 161));
    }

    // 2026-08-12: SSE 实时回复通道（替代 2s 轮询 /replies）
    // relay /replies/stream: 连接即重放积压回复，之后实时推送；30s heartbeat 保活；断线 3s 自动重连
    private static void StartRepliesSse()
    {
        StopRepliesSse();
        sseCts = new System.Threading.CancellationTokenSource();
        var ct = sseCts.Token;
        _ = Task.Run(() => RepliesSseLoop(ct), ct);
    }

    private static void StopRepliesSse()
    {
        var cts = sseCts;
        sseCts = null;
        if (cts != null) { cts.Cancel(); cts.Dispose(); }
    }

    private static async Task RepliesSseLoop(System.Threading.CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, relayUrl + "/replies/stream");
                using var resp = await sseHc.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? evt = null;
                var data = new System.Text.StringBuilder();
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break; // 连接关闭 → 外层重连
                    if (line.Length == 0)
                    {
                        // 事件结束
                        if (evt == "reply" && data.Length > 0)
                        {
                            try
                            {
                                var doc = System.Text.Json.JsonDocument.Parse(data.ToString());
                                var text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                                var time = doc.RootElement.TryGetProperty("time", out var tm) ? FormatRelayTime(tm.GetString()) : null;
                                if (!string.IsNullOrEmpty(text))
                                {
                                    AddSafe("hank", text, time);
                                    SetStatus(Loc.T("● 有回复", "● Replied"), Color.FromArgb(166, 227, 161));
                                }
                            }
                            catch (System.Exception ex) { PluginLog.Warn("Palette", "failed to parse an SSE reply (the user will not see it): " + ex.Message); }
                        }
                        // 2026-10-21: 工具调用事件（面板「工具」页签数据源；解析在 SSE 线程，UI 侧只入队）
                        else if (evt == "tool" && data.Length > 0)
                        {
                            OnToolEventSse(data.ToString());
                        }
                        // 2026-10-21: 会话被清空 -> 工具记录一起清（relay 广播）
                        else if (evt == "tool_reset")
                        {
                            ResetToolHistory(false);   // came FROM the relay: do not echo back
                        }
                        // 2026-09-14: relay 实时进度（空字符串 = 任务结束，清进度）
                        else if (evt == "progress" && data.Length > 0)
                        {
                            try
                            {
                                var doc = System.Text.Json.JsonDocument.Parse(data.ToString());
                                progressText = doc.RootElement.TryGetProperty("text", out var pt) ? pt.GetString() ?? "" : "";
                                RenderStatus();
                            }
                            catch (System.Exception ex) { PluginLog.Warn("Palette", "failed to parse SSE progress: " + ex.Message); }
                        }
                        evt = null;
                        data.Clear();
                        continue;
                    }
                    if (line.StartsWith(":")) continue; // 心跳/注释行
                    if (line.StartsWith("event:")) { evt = line.Substring(6).Trim(); continue; }
                    if (line.StartsWith("data:")) { data.Append(line.Substring(5).Trim()); data.Append('\n'); continue; }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (System.Exception ex) { PluginLog.Warn("Palette", "SSE reply stream error (will retry in 3s): " + ex.Message); }
            // 断线重连：等 3s
            try { await Task.Delay(3000, ct); } catch { break; }
        }
    }

    private static async System.Threading.Tasks.Task RestartRelayAsync()
    {
        SetStatus(Loc.T("● 重启中...", "● Restarting..."), Color.FromArgb(249, 226, 175));
        try
        {
            var resp = await hc.PostAsync(relayUrl + "/restart", new StringContent("{}", Encoding.UTF8, "application/json"));
            if (resp.IsSuccessStatusCode)
            {
                // relay 退出后 launcher 3s 自动拉起；等它恢复（最多 ~12s）
                for (int i = 0; i < 6; i++)
                {
                    await System.Threading.Tasks.Task.Delay(2000);
                    try
                    {
                        var s = await hc.GetAsync(relayUrl + "/status");
                        if (s.IsSuccessStatusCode) { SetStatus(Loc.T("● 已重启", "● Restarted"), Color.FromArgb(166, 227, 161)); return; }
                    }
                    catch {
                        /* by design: poll until the relay answers; the daemon start below is the fallback */
                    }
                }
            }
        }
        catch (SysExc) {
            /* by design: no answer from the relay -> fall through and start the daemon below */
        }
        // relay 彻底无响应 → 本地拉起 launcher（守护）
        try
        {
            // 2026-09-14 上架改造 D1：不再依赖计划任务（AcBridge-Relay）——插件直接拉起守护 launcher。
            // 优点：商店版没有计划任务也能自愈；任意安装路径都正确；端口/锁双重防重复（见 PluginRuntime）。
            var started = PluginRuntime.EnsureRelayRunning();
            SetStatus(started
                    ? Loc.T("● 守护进程已拉起", "● Daemon started")
                    : Loc.T("● 拉起未生效（详见 server\\relay-launcher.log）", "● Start had no effect (see server\\relay-launcher.log)"),
                started ? Color.FromArgb(166, 227, 161) : Color.FromArgb(249, 226, 175));
        }
        catch (SysExc ex) { SetStatus(Loc.T("● 重启失败: ", "● Restart failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    /// <summary>端口状态诊断对话框（2026-08-13 P3-B）：插件端口从 PluginRuntime（P0 可配置化），relay/mcp 从 config.json。</summary>
    private static void ShowPortStatus()
    {
        try
        {
            var bridge = PluginRuntime.Port;
            var (relay, mcp, gateway) = ReadServicePorts();
            var root = LocateProjectRoot();
            // 2026-11-04: 把 config.json 里写的 bridgePort 也传进去 —— 改了配置但没重启 CAD 时，
            // 对话框要能说清「实际绑的」与「配置写的」两个值（否则看着像配置失效）。
            var bridgeCfg = ReadConfigBridgePort(root);
            using var form = new PortStatusForm(bridge, relay, mcp, gateway, root, bridgeCfg);
            form.ShowDialog();
        }
        catch (SysExc ex) { PluginLog.Debug("Palette", "port status diagnostics failed: " + ex.Message); }   // 2026-09-15: 不再静默吞异常
    }

    // 2026-11-05: 改为 internal —— 端口诊断对话框点「刷新」时要自己重读一遍 config.json
    internal static (int relay, int mcp, int gateway) ReadServicePorts()
    {
        int relay = 19876, mcp = 3000, gateway = 18789;
        try
        {
            var root = LocateProjectRoot();
            var cfg = Path.Combine(root, "config.json");
            if (File.Exists(cfg))
            {
                var jo = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cfg)) as System.Text.Json.Nodes.JsonObject;
                if (jo != null)
                {
                    if (int.TryParse(PluginRuntime.JsonNodeToString(jo["relayPort"]), out var r) && r > 0) relay = r;
                    if (int.TryParse(PluginRuntime.JsonNodeToString(jo["mcpPort"]), out var m) && m > 0) mcp = m;
                    if (int.TryParse(PluginRuntime.JsonNodeToString(jo["gatewayPort"]), out var g) && g > 0) gateway = g;
                }
            }
        }
        catch (System.Exception ex) { PluginLog.Warn("Palette", "failed to read ports from config.json: " + ex.Message); }
        return (relay, mcp, gateway);
    }

    /// <summary>config.json 里写的 bridgePort（0 = 没写/读不到）；用来和本会话实际绑定的端口对照显示。</summary>
    // 2026-11-05: 改为 internal（同上，供端口对话框刷新时重读）
    internal static int ReadConfigBridgePort(string root)
    {
        try
        {
            var cfg = Path.Combine(root, "config.json");
            if (!File.Exists(cfg)) return 0;
            var jo = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cfg)) as System.Text.Json.Nodes.JsonObject;
            if (jo == null) return 0;
            return int.TryParse(PluginRuntime.JsonNodeToString(jo["bridgePort"]), out var p) && p > 0 && p < 65536 ? p : 0;
        }
        catch (System.Exception ex)
        {
            PluginLog.Debug("Palette", "failed to read bridgePort for the port dialog: " + ex.Message);
            return 0;
        }
    }

    private static string LocateProjectRoot()
    {
        // 2026-09-15: 统一走 PluginRuntime.ProjectRoot() 探测式解析。
        // 旧实现硬用 asmDir\..\..：dev 布局（DLL 在 <root>\plugin\AcBridge-v24\）恰好正确，
        // 但 Autoloader bundle（DLL 在 <bundle>\Contents\Windows\）差一级 → 根目录落到 bundle 本身，
        // tools\port-config.bat / config.json 全找不到 → 「端口 → 打开配置向导」静默无反应。
        try { return PluginRuntime.ProjectRoot(); } catch { return ""; }
    }

    // 2026-09-22: 上传文件入口——选定文件后把本地绝对路径插入输入框（模型用 readFile/readImage/traceImage 自行读取）
    private static void PickAndAttachFile()
    {
        try
        {
            using var dlg = new System.Windows.Forms.OpenFileDialog
            {
                Title = Loc.T("选择要交给 AI 的文件", "Choose a file for the AI"),
                Filter = Loc.T("常用文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.pdf;*.docx;*.doc;*.xlsx;*.xls;*.pptx;*.csv;*.txt;*.json;*.zip;*.dwg|图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|所有文件|*.*", "Common|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.pdf;*.docx;*.doc;*.xlsx;*.xls;*.pptx;*.csv;*.txt;*.json;*.zip;*.dwg|Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All files|*.*"),
                CheckFileExists = true,
                Multiselect = true,
            };
            var owner = input.FindForm();
            var picked = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            if (picked != System.Windows.Forms.DialogResult.OK || dlg.FileNames.Length == 0) return;
            var sb = new StringBuilder();
            foreach (var f in dlg.FileNames)
            {
                if (sb.Length > 0) sb.Append(Environment.NewLine);
                sb.Append(f);
            }
            var paths = sb.ToString();
            var cur = input.Text ?? "";
            input.Text = string.IsNullOrWhiteSpace(cur)
                ? Loc.T("看一下这个文件：", "Take a look at this file: ") + paths
                : cur.TrimEnd() + Environment.NewLine + paths;
            input.SelectionStart = input.Text.Length;
            input.Focus();
            SetStatus(Loc.T("● 已附加文件路径（可补充说明后点发送）", "● File path attached (add a note, then Send)"), Color.FromArgb(166, 227, 161));
        }
        catch (SysExc ex) { SetStatus(Loc.T("● 选择文件失败: ", "● Pick file failed: ") + ex.Message, Color.FromArgb(243, 139, 168)); }
    }

    // 2026-09-22: 清理会话 / 全部清理 的二次确认——聊天记录现在真删（不可恢复），先报条数再问
    private static async Task<bool> ConfirmClearAsync(string scope)
    {
        int total = 0, current = 0;
        var curName = Loc.T("全局", "global");
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
            var resp = await hc.GetAsync(relayUrl + "/chat/scopes", cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("current", out var cn) && cn.ValueKind == System.Text.Json.JsonValueKind.String) curName = cn.GetString() ?? curName;
            if (root.TryGetProperty("scopes", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var row in arr.EnumerateArray())
                {
                    var m = row.TryGetProperty("messages", out var mm) ? mm.GetInt32() : 0;
                    total += m;
                    var sname = row.TryGetProperty("scope", out var ss) ? (ss.GetString() ?? "") : "";
                    if (sname == curName) current = m;
                }
            }
        }
        catch {
            /* best-effort: stats only; a generic prompt is shown instead */
        }

        string zh, en;
        if (scope == "all")
        {
            zh = "全部清理会真删：所有作用域的聊天记录（当前共 " + total + " 条）+ 任务计划 + 工具调用记录 + 日志/缓存/MISSING 报告。\n\n不可恢复，确定继续？";
            en = "Clean everything permanently deletes all chat records (" + total + " messages), the task plan, the tool call history and logs/cache/reports.\n\nThis cannot be undone. Continue?";
        }
        else
        {
            zh = "清理会话会真删：当前作用域「" + curName + "」的聊天记录 " + current + " 条 + 会话上下文。\n\n不可恢复，确定继续？";
            en = "Clear chat permanently deletes the current scope \"" + curName + "\" chat records (" + current + " messages) and the session context.\n\nThis cannot be undone. Continue?";
        }
        return MessageBox.Show(Loc.T(zh, en), Loc.T("确认清理", "Confirm clean"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private static async Task ClearScope(string scope)
    {
        try
        {
            // 2026-09-22: 聊天记录真删（跟着按钮走）→ 先二次确认
            if ((scope == "chat" || scope == "all") && !await ConfirmClearAsync(scope)) return;
            var json = "{\"scope\":\"" + scope + "\"}";
            await hc.PostAsync(relayUrl + "/clear", new StringContent(json, Encoding.UTF8, "application/json"));
            if (scope == "chat") { msgs.Clear(); Add("", Loc.T("对话已清空", "Chat cleared")); }
            SetStatus(Loc.T("● 已清理: ", "● Cleared: ") + scope, Color.FromArgb(166, 227, 161));
        }
        catch (SysExc) { SetStatus(Loc.T("● 清理失败", "● Clear failed"), Color.FromArgb(243, 139, 168)); }
    }

    private static async void Send()
    {
        if (string.IsNullOrWhiteSpace(input.Text)) return;
        var msg = input.Text.Trim(); input.Clear(); Add("me", msg);
        waitSeq++;
        var mySeq = waitSeq;
        SetStatus(Loc.T("● 发送中...", "● Sending..."), Color.FromArgb(249, 226, 175));
        try
        {
            // 发送前先捕获当前选择集：钉住“用户发指令这一刻”的选择。
            // 必须 await 而非 .Wait()：Wait() 阻塞 UI 线程 → 主线程消息循环停转 →
            // 插件文档队列（靠 Idle 驱动）永远不处理 → 死锁卡死 C3D（2026-08-05 踩坑）
            try { await AcadCommands.SaveSelectionAsync(null); }
            catch {
                /* by design: a failed selection capture must not block sending */
            }

            var json = "{\"message\":\"" + System.Text.Json.JsonEncodedText.Encode(msg) + "\"}";
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            await hc.PostAsync(relayUrl + "/send", content);
            SetStatus(Loc.T("● 已发送", "● Sent"), Color.FromArgb(166, 227, 161));
        }
        catch (SysExc ex) { Add("", "ERR: " + ex.Message); SetStatus(Loc.T("● 发送失败", "● Send failed"), Color.FromArgb(243, 139, 168)); }
    }
}
