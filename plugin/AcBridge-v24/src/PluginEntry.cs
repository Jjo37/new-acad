using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(Civil3DMcpPlugin.PluginEntry))]
[assembly: CommandClass(typeof(Civil3DMcpPlugin.PluginEntry))]

namespace Civil3DMcpPlugin;

public sealed class PluginEntry : IExtensionApplication
{
  private static int _initialized;

  public void Initialize()
  {
    // 2026-12-06: AutoCAD can load the same assembly twice (registry autoload + a LISP NETLOAD).
    // A second Initialize used to add a second App.Idle handler -> the palette could open on its
    // own even when ui.showOnStartup=false. Make initialization idempotent.
    if (System.Threading.Interlocked.Exchange(ref _initialized, 1) == 1)
    {
      PluginLog.Info("PluginEntry", "duplicate Initialize ignored (assembly already initialized)");
      return;
    }
    try
    {
      PluginRuntime.StartServer();

      // 2026-12-21 (Marketplace review): a ribbon button is required, with F1 help on hover.
      // HankRibbon creates the "Hank" tab once the ribbon host exists (idle hook, idempotent).
      HankRibbon.Install();

      // 2026-10-28 (P2.6 S6): 换图/关图的唯一处置点（清撤回日志 + 丢跨图选择集快照）
      DocumentLifecycle.Start();

      // 选择监听：跟随文档生命周期，避免 C3D 启动早期文档未就绪导致绑定失败
      App.DocumentManager.DocumentCreated += OnDocumentCreated;
      try
      {
        var doc = App.DocumentManager.MdiActiveDocument;
        if (doc != null) doc.ImpliedSelectionChanged += DrawingCommands.OnSelectionChanged;
      }
      catch (System.Exception ex) { PluginLog.Warn("PluginEntry", "ImpliedSelectionChanged subscribe failed (selection tracking degraded): " + ex.Message); }

      // MCP 懒启动（方案 B）：探测 :3000，没监听才启动。
      // 不在开机自启，随 C3D 首次加载拉起，避免不用 C3D 时白占 ~108MB。
      EnsureMcpRunning();

      // 2026-09-14 上架改造 D1：relay 也由插件自己拉起——商店版不再依赖 install.ps1 注册的计划任务。
      // 端口监听 + launcher 锁文件双重防重复；失败不阻塞 C3D 启动。
      PluginRuntime.EnsureRelayRunning();

      // 2026-09-14：旧版（GitHub/解压版）安装残留检测 → 命令行 + 日志提示（避免双副本抢端口）
      try
      {
        var legacy = PluginRuntime.DetectLegacyInstall();
        if (!string.IsNullOrEmpty(legacy))
        {
          PluginRuntime.LegacyWarning = legacy;
          PluginLog.Warn("PluginEntry", legacy);
          WriteMessage(legacy);
        }
      }
      catch (System.Exception ex) { PluginLog.Warn("PluginEntry", "post-startup init step failed: " + ex.Message); }

      PluginLog.Info("PluginEntry", $"Civil3D MCP plugin initialized on port {PluginRuntime.Port}. Host: {CivilSupport.HostProduct()} (civilAvailable={CivilSupport.Available}). Log file: {PluginLog.LogFilePath}");
      WriteMessage("Civil3D MCP plugin initialized.");

      // C3D 加载完毕后自动显示聊天面板
      App.Idle += OnIdleShowPalette;
    }
    catch (System.Exception ex)
    {
      PluginLog.Error("PluginEntry", "Plugin failed to initialize", ex);
      WriteMessage($"Civil3D MCP plugin failed to initialize: {ex.Message}");
    }
  }

  /// <summary>
  /// MCP 懒启动：探测 127.0.0.1:mcpPort，未监听则启动 sacred-mcp.js（独立进程，不阻塞 C3D 启动）。
  /// 失败不影响插件初始化（MCP 可稍后手动 start-mcp.bat）。
  /// </summary>
  private static void EnsureMcpRunning()
  {
    try
    {
      using (var probe = new System.Net.Sockets.TcpClient())
      {
        var task = probe.ConnectAsync("127.0.0.1", PluginRuntime.McpPort);
        if (task.Wait(500) && probe.Connected)
        {
          PluginLog.Debug("PluginEntry", $"MCP already running on :{PluginRuntime.McpPort}, skip lazy start.");
          return;
        }
      }
    }
    catch {
      /* by design: nothing is listening on :mcpPort -> start it below */
    }

    try
    {
      // 2026-09-14: 统一走 PluginRuntime.ProjectRoot()（探测式，兼容 bundle 与 dev/zip 两种布局）
      var root = PluginRuntime.ProjectRoot();
      var mcpScript = System.IO.Path.Combine(root, "server", "sacred-mcp.js");
      if (!System.IO.File.Exists(mcpScript))
      {
        PluginLog.Debug("PluginEntry", $"MCP script not found: {mcpScript}");
        return;
      }
      var nodeCmd = System.IO.Path.Combine(root, "node.exe");
      if (!System.IO.File.Exists(nodeCmd)) nodeCmd = "node";
      var psi = new System.Diagnostics.ProcessStartInfo
      {
        FileName = nodeCmd,
        Arguments = "\"" + mcpScript + "\"",
        WorkingDirectory = System.IO.Path.GetDirectoryName(mcpScript) ?? root,
        UseShellExecute = false,
        CreateNoWindow = true,
      };
      System.Diagnostics.Process.Start(psi);
      PluginLog.Info("PluginEntry", $"MCP lazy-started: {nodeCmd} {mcpScript}");
    }
    catch (System.Exception ex)
    {
      PluginLog.Debug("PluginEntry", "MCP lazy start failed: " + ex.Message);
    }
  }

  private static void OnDocumentCreated(object? sender, DocumentCollectionEventArgs e)
  {
    try
    {
      var doc = e.Document;
      if (doc == null) return;
      doc.ImpliedSelectionChanged -= DrawingCommands.OnSelectionChanged; // 防重复
      doc.ImpliedSelectionChanged += DrawingCommands.OnSelectionChanged;
      PluginLog.Debug("PluginEntry", "Selection listener attached to document: " + doc.Name);
    }
    catch (System.Exception ex)
    {
      PluginLog.Debug("PluginEntry", "Failed to attach selection listener: " + ex.Message);
    }
  }

  public void Terminate()
  {
    try
    {
      try { App.Idle -= OnIdleShowPalette; } catch {
        /* by design: unhooking handlers during Terminate is best-effort */
      }
      try { DocumentLifecycle.Stop(); } catch {
        /* by design: unhooking handlers during Terminate is best-effort */
      }
      try { App.DocumentManager.DocumentCreated -= OnDocumentCreated; } catch {
        /* by design: unhooking handlers during Terminate is best-effort */
      }
      try { App.DocumentManager.MdiActiveDocument.ImpliedSelectionChanged -= DrawingCommands.OnSelectionChanged; } catch {
        /* by design: unhooking handlers during Terminate is best-effort */
      }
      // 2026-08-12 M4: 卸载时停面板 Timer/SSE, 防后台线程继续跑
      try { HankPalette.StopForUnload(); } catch {
        /* by design: unload teardown is best-effort */
      }
      try { HankRibbon.Uninstall(); } catch {
        /* by design: unload teardown is best-effort */
      }

      PluginLog.Info("PluginEntry", "Civil3D MCP plugin terminated cleanly.");
    }
    catch (System.Exception ex)
    {
      PluginLog.Error("PluginEntry", "Error during plugin termination", ex);
    }
  }

  [CommandMethod("C3DMCPSTART")]
  public void StartCommand()
  {
    PluginRuntime.StartServer();
    WriteMessage($"Civil3D MCP listener started on port {PluginRuntime.Port}.");
  }

  [CommandMethod("C3DMCPSTOP")]
  public void StopCommand()
  {
    PluginRuntime.StopServer();
    WriteMessage("Civil3D MCP listener stopped.");
  }

  /// <summary>
  /// 2026-12-21: read-only ribbon state for verification (tab / button / tooltip / F1 help source).
  /// Evidence is data, not a screenshot: the reviewer's F1 requirement is checked from this string.
  /// </summary>
  [CommandMethod("HANK_RIBBON_STATUS")]
  public void RibbonStatusCommand()
  {
    var state = HankRibbon.Describe();
    WriteMessage(state);
    PluginLog.Info("Ribbon", "status: " + state);
  }

  [CommandMethod("C3DMCPSTATUS")]
  public void StatusCommand()
  {
    var status = PluginRuntime.GetStatus();
    WriteMessage($"Civil3D MCP listener running: {status.IsRunning}; pending: {status.QueueDepth}; active: {status.OperationInProgress}; current: {status.CurrentOperation ?? "<none>"}");
  }

  private static void OnIdleShowPalette(object? sender, EventArgs e)
  {
    App.Idle -= OnIdleShowPalette;
    // 2026-12-05（用户诉求）: 「启动时显示 Hank 面板」可关。MCP(3000)/relay(19876) 在这之前
    //   已经各自启好，关掉面板不影响它们；HANK_SHOW 仍可手动打开。
    if (HankPalette.ShowOnStartupEnabled())
    {
      try { HankPalette.Show(); } catch (System.Exception ex) { PluginLog.Error("Palette", "auto-show on idle failed", ex); }
    }
    else
    {
      PluginLog.Info("Palette", "auto-show skipped (config ui.showOnStartup=false)");
      WriteMessage("Hank panel hidden at startup (ui.showOnStartup=false). MCP bridge is still running; run HANK_SHOW to open the panel.");
    }
    // 2026-10-27: warm the method catalog once, independent of whether the user opens the tool page
    try { HankPalette.PreloadCatalog(); } catch { /* the page retries on open */ }
  }

  private static void WriteMessage(string message)
  {
    var doc = App.DocumentManager.MdiActiveDocument;
    doc?.Editor.WriteMessage($"\n{message}");
  }
}
