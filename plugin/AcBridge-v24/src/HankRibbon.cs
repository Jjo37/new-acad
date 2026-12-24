using System;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// 2026-12-21 (Design and Make Marketplace review):
/// "ribbon button is required with F1 help hovering on it".
/// The palette-level F1 is not enough for the reviewer, so we add a dedicated ribbon tab with one
/// big button: click opens the palette (HANK_SHOW), hovering shows the tooltip and F1 opens the
/// bundled user guide (RibbonToolTip.IsHelpEnabled + HelpSource).
/// Everything is created in code (no CUIX) and is idempotent across NETLOAD reloads.
/// </summary>
public static class HankRibbon
{
  internal const string TabId = "HANK_RIBBON_TAB";
  internal const string PanelId = "HANK_RIBBON_PANEL";
  internal const string ButtonId = "HANK_RIBBON_BUTTON";
  private const string ResIcon16 = "Hank.icon16.png";
  private const string ResIcon32 = "Hank.icon32.png";

  private static int _hooked;

  /// <summary>Hook Application.Idle once; the tab is created as soon as the ribbon exists.</summary>
  public static void Install()
  {
    if (System.Threading.Interlocked.Exchange(ref _hooked, 1) == 1) return;
    try
    {
      AcadApp.Idle += OnIdle;
      PluginLog.Info("Ribbon", "ribbon install scheduled (waiting for the ribbon to come up)");
    }
    catch (System.Exception ex)
    {
      PluginLog.Warn("Ribbon", "idle hook failed: " + ex.Message);
    }
  }

  /// <summary>Unhook (called from PluginEntry.Terminate).</summary>
  public static void Uninstall()
  {
    try { AcadApp.Idle -= OnIdle; } catch { /* teardown is best-effort */ }
    System.Threading.Interlocked.Exchange(ref _hooked, 0);
  }

  private static long _lastEnsureTicks;

  private static void OnIdle(object? sender, EventArgs e)
  {
    // 2026-12-24: keep the hook for the lifetime of the plugin. AutoCAD rebuilds the Ribbon when the
    // workspace changes / a template loads — the code-created tab is dropped with it. We used to
    // unhook after the first success, so the tab stayed missing (2025 real host: HANK_RIBBON_STATUS
    // -> "ribbon=ready tab=missing" after a document switch). Re-check on every idle, throttled.
    var now = Environment.TickCount64;
    if (now - _lastEnsureTicks < 500) return;
    _lastEnsureTicks = now;
    try
    {
      Ensure(); // idempotent: true when the tab exists; recreates it when it is missing
    }
    catch (System.Exception ex)
    {
      PluginLog.Warn("Ribbon", "ribbon build failed: " + ex.Message);
    }
  }

  /// <summary>
  /// Create the Hank tab if it is not there yet. Returns true when the ribbon exists (tab present
  /// now or created by an earlier pass), false while the ribbon host is not ready.
  /// </summary>
  public static bool Ensure()
  {
    var ribbon = ComponentManager.Ribbon;
    if (ribbon == null) return false;
    if (ribbon.FindTab(TabId) != null) return true;

    var helpPath = HankPalette.FindUserManualPath();

    var button = new RibbonButton
    {
      Id = ButtonId,
      Name = "Hank",
      Text = "Hank",   // brand names are not localised
      ShowText = true,
      ShowImage = true,
      Size = RibbonItemSize.Large,
      Orientation = System.Windows.Controls.Orientation.Vertical,
      KeyTip = "H",
      Image = LoadIcon(ResIcon16),
      LargeImage = LoadIcon(ResIcon32),
      CommandHandler = new ShowPaletteCommand(),
      CommandParameter = "HANK_SHOW",
      IsEnabled = true,
      Description = Loc.T("打开汉克 AI 助手面板", "Open the Hank assistant palette"),
      IsToolTipEnabled = true,
    };

    var tip = new RibbonToolTip
    {
      Title = "Hank",
      Content = Loc.T("打开汉克 AI 助手面板", "Open the Hank assistant palette"),
      ExpandedContent = Loc.T(
        "用日常语言和图纸对话：读图、建图、算量。\n悬停时按 F1 打开使用手册。",
        "Talk to the drawing in plain language: read, build, quantify.\nPress F1 while hovering this button for the user guide."),
      Command = "HANK_SHOW",
      HelpTopic = "HANK_SHOW",   // non-empty topic: AutoCAD only resolves F1 help when a topic is set
      IsHelpEnabled = helpPath != null,
    };
    if (helpPath != null)
    {
      try
      {
        var uri = new Uri(helpPath);
        tip.HelpSource = uri;
        button.HelpSource = uri;   // RibbonItem-level fallback (same field AutoCAD checks)
        button.HelpTopic = "HANK_SHOW";
      }
      catch (System.Exception ex) { PluginLog.Warn("Ribbon", "help uri build failed: " + ex.Message); }
    }
    button.ToolTip = tip;

    var source = new RibbonPanelSource { Id = PanelId, Title = "Hank", Name = "Hank" };
    source.Items.Add(button);

    var panel = new RibbonPanel { Source = source };

    var tab = new RibbonTab
    {
      Id = TabId,
      Title = "Hank",
      Name = "Hank",
      KeyTip = "HN",
      Description = Loc.T("汉克 AI 助手", "Hank AI assistant"),
    };
    tab.Panels.Add(panel);
    ribbon.Tabs.Add(tab);

    PluginLog.Info("Ribbon", $"tab created: id={TabId}, button={ButtonId}, helpEnabled={(tip.IsHelpEnabled ? 1 : 0)}, helpSource={(helpPath ?? "<none>")}");
    return true;
  }

  /// <summary>Read-only state snapshot used by verification (`HANK_RIBBON_STATUS`).</summary>
  public static string Describe()
  {
    try
    {
      var ribbon = ComponentManager.Ribbon;
      if (ribbon == null) return "ribbon=<null>";
      var tab = ribbon.FindTab(TabId);
      if (tab == null) return "ribbon=ready tab=missing";
      var btn = tab.FindItem(ButtonId);
      if (btn is RibbonButton rb)
      {
        var tip = rb.ToolTip as RibbonToolTip;
        return $"ribbon=ready tab=present title={tab.Title} button=present text={rb.Text} size={rb.Size} "
             + $"tooltip={(tip != null ? "present" : "missing")} helpEnabled={(tip != null && tip.IsHelpEnabled ? "true" : "false")} "
             + $"helpSource={(tip?.HelpSource?.ToString() ?? "<none>")} helpTopic={(tip?.HelpTopic ?? "<none>")}";
      }
      return $"ribbon=ready tab=present button={(btn != null ? "present" : "missing")}";
    }
    catch (System.Exception ex) { return "ribbon=error " + ex.Message; }
  }

  private static ImageSource? LoadIcon(string resourceName)
  {
    try
    {
      var asm = typeof(HankRibbon).Assembly;
      using var s = asm.GetManifestResourceStream(resourceName);
      if (s == null)
      {
        PluginLog.Warn("Ribbon", "icon resource missing: " + resourceName);
        return null;
      }
      var bmp = new BitmapImage();
      bmp.BeginInit();
      bmp.StreamSource = s;
      bmp.CacheOption = BitmapCacheOption.OnLoad;
      bmp.EndInit();
      bmp.Freeze();
      return bmp;
    }
    catch (System.Exception ex)
    {
      PluginLog.Warn("Ribbon", "icon load failed (" + resourceName + "): " + ex.Message);
      return null;
    }
  }

  private sealed class ShowPaletteCommand : ICommand
  {
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
      PluginLog.Info("Ribbon", "button clicked (parameter=" + (parameter ?? "<null>") + ")");
      try
      {
        var doc = AcadApp.DocumentManager.MdiActiveDocument;
        if (doc != null)
        {
          // Same entry point as the typed command, so command-line history and any LISP hooks agree.
          doc.SendStringToExecute("HANK_SHOW ", true, false, false);
        }
        else
        {
          HankPalette.Show();
        }
      }
      catch (System.Exception ex)
      {
        PluginLog.Warn("Ribbon", "HANK_SHOW invoke failed: " + ex.Message);
      }
    }
  }
}
