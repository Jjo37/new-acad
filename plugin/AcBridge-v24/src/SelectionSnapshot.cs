using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;

namespace Civil3DMcpPlugin;

/// <summary>
/// 选择集快照的唯一读写入口（2026-12-09）。
///
/// 真机事故：面板每发送一条消息都会先调 SaveSelectionAsync，而这一刻焦点已经离开图纸，
/// <c>Editor.SelectImplied()</c> 返回空是常态。旧实现把"空"解释成"用户取消了选择"，
/// 直接把 _sel.json 删掉 —— 于是紧接着的三条读法（getSelection / getSelectionDetail /
/// listSelectedTexts）全都只看到 0 条，AI 只能对用户说"你没选东西"。
/// 日志证据：17:21:55 saved 225 → 17:21:57.102 dropped → 17:21:57.111 count 0。
///
/// 原则（Bro 2026-12-09 定）：
///   1) **删除属于生命周期/清理，不属于"读不到"**。读不到时什么都不写，绝不拿空去覆盖。
///   2) **正确性靠 provenance + 时效**（savedAtMs / docSessionId / source / ageSeconds），
///      不靠"文件还在不在"。过期就标 stale，绝不静默变成"0 条"。
///   3) **单一写入方**：只有插件写这个文件，relay 只读（以前 relay 会因为"插件说 0"把它写成空）。
///
/// 8-07 与 11-19 两次修复各选了一边（不许覆盖 / 必须清掉），所以必然互相推翻；
/// 这一版把"清理"和"正确性"拆成两件事：文件永远只有一份（新覆盖旧，天然不膨胀），
/// 读的人自己按 savedAtMs 判断新旧。
/// </summary>
internal static class SelectionSnapshotStore
{
  /// <summary>超过这个年龄的快照只当参考，不当"当前选择"。</summary>
  public const int StaleAfterSeconds = 120;

  internal sealed class SnapshotInfo
  {
    public bool Exists;
    public string DocName = "";
    public string DocSessionId = "";
    public string Source = "";
    public long SavedAtMs;
    public bool LiveReadable;
    public bool ParseError;
    public string? ParseErrorDetail;
    public List<(string Handle, string RxClass)> Items = new();
    public bool Stale;
    public string? StaleReason;
    public double AgeSeconds;
  }

  private static string FilePath => PluginRuntime.SelectionSnapshotPath();

  public static SnapshotInfo? Load()
  {
    string path;
    try { path = FilePath; } catch (Exception ex) { PluginLog.Warn("Selection", "snapshot path unavailable: " + ex.Message); return null; }
    if (!System.IO.File.Exists(path)) return null;

    var info = new SnapshotInfo { Exists = true };
    try
    {
      var raw = System.IO.File.ReadAllText(path);
      var node = JsonNode.Parse(raw);
      if (node is not JsonObject jo)
      {
        info.ParseError = true;
        info.ParseErrorDetail = "top-level is not an object (legacy array format?)";
        return Evaluate(info);
      }

      info.DocName = PluginRuntime.JsonNodeToString(jo["docName"]) ?? "";
      info.DocSessionId = PluginRuntime.JsonNodeToString(jo["docSessionId"]) ?? "";
      info.Source = PluginRuntime.JsonNodeToString(jo["source"]) ?? "";
      if (jo["savedAtMs"] is JsonValue ms && long.TryParse(ms.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) info.SavedAtMs = v;
      if (jo["liveReadable"] is JsonValue lr) info.LiveReadable = string.Equals(lr.ToJsonString(), "true", StringComparison.OrdinalIgnoreCase);

      if (jo["items"] is JsonArray arr)
      {
        foreach (var it in arr)
        {
          if (it is not JsonObject item) continue;
          var h = PluginRuntime.JsonNodeToString(item["handle"]);
          var c = PluginRuntime.JsonNodeToString(item["rxClass"]) ?? "";
          if (!string.IsNullOrWhiteSpace(h)) info.Items.Add((h!, c));
        }
      }

      // 旧格式没有 savedAtMs：退回文件修改时间（宁可用文件时间也不编一个"现在"）
      if (info.SavedAtMs <= 0)
      {
        try { info.SavedAtMs = new DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeMilliseconds(); } catch { /* file timestamp fallback when savedAtMs missing */ }
      }
      return Evaluate(info);
    }
    catch (Exception ex)
    {
      info.ParseError = true;
      info.ParseErrorDetail = ex.Message;
      return Evaluate(info);
    }
  }

  /// <summary>年龄 + 文档身份判定。任何一项对不上就标 stale，而不是把条目当"当前的"。</summary>
  public static SnapshotInfo Evaluate(SnapshotInfo info)
  {
    info.AgeSeconds = info.SavedAtMs > 0
      ? Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - info.SavedAtMs) / 1000.0)
      : -1;

    if (info.ParseError)
    {
      info.Stale = true;
      info.StaleReason = "snapshot unreadable: " + (info.ParseErrorDetail ?? "unknown");
      return info;
    }

    if (info.AgeSeconds > StaleAfterSeconds)
    {
      info.Stale = true;
      info.StaleReason = "age " + info.AgeSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s > " + StaleAfterSeconds + "s";
      return info;
    }

    Document? doc = null;
    try { doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument; } catch (Exception ex) { PluginLog.Debug("Selection", "current doc unavailable: " + ex.Message); }
    if (doc == null) return info;

    var currentName = "";
    var currentSession = "";
    try { currentName = PluginRuntime.GetDrawingIdentity(doc) ?? ""; } catch { /* identity probe; empty string means unknown */ }
    try { currentSession = DocumentLifecycle.DocIdFor(doc) ?? ""; } catch { /* identity probe; empty string means unknown */ }

    if (!string.IsNullOrEmpty(info.DocName) && !string.IsNullOrEmpty(currentName)
        && !string.Equals(info.DocName, currentName, StringComparison.OrdinalIgnoreCase))
    {
      info.Stale = true;
      info.StaleReason = "snapshot belongs to '" + info.DocName + "', current drawing is '" + currentName + "'";
      return info;
    }

    if (!string.IsNullOrEmpty(info.DocSessionId) && !string.IsNullOrEmpty(currentSession)
        && !string.Equals(info.DocSessionId, currentSession, StringComparison.OrdinalIgnoreCase))
    {
      info.Stale = true;
      info.StaleReason = "snapshot belongs to document session " + info.DocSessionId + ", current is " + currentSession + " (file reopened?)";
      return info;
    }

    return info;
  }

  public static void Save(Document doc, string source, bool liveReadable, IEnumerable<(string Handle, string RxClass)> items)
  {
    try
    {
      var path = FilePath;
      System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? ".");
      var array = new JsonArray();
      foreach (var (handle, rxClass) in items)
      {
        array.Add(new JsonObject { ["handle"] = handle, ["rxClass"] = rxClass });
      }

      var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      var payload = new JsonObject
      {
        ["docName"] = doc.Name ?? "",
        ["docSessionId"] = SafeSessionId(doc),
        ["savedAt"] = PluginTime.StoredNow(),     // 兼容老读法
        ["savedAtMs"] = nowMs,                    // 2026-12-09: 时效判定用它，别用字符串比
        ["source"] = source,
        ["liveReadable"] = liveReadable,
        ["items"] = array,
      };
      // 无 BOM：这份文件也会被 relay（Node）读；带 BOM 时 JSON.parse 会直接抛。
      FileBoundary.WriteAllTextAtomicInternal(path, payload.ToJsonString(), new UTF8Encoding(false), "json");
      PluginLog.Debug("Selection", "snapshot saved: " + array.Count + " items, source=" + source + ", liveReadable=" + liveReadable);
    }
    catch (Exception ex)
    {
      PluginLog.Warn("Selection", "snapshot save failed: " + ex.Message);
    }
  }

  /// <summary>
  /// 现状读法：快照缺失或已过期时，用 App.Idle 现读一次（并顺手刷新快照）。
  /// 读不到就返回 null —— 调用方必须如实说"读不到"，不许当成"0 条"。
  /// </summary>
  public static Task<SnapshotInfo?> CaptureLiveAsync(bool saveEvenIfEmpty = false, string source = "live-read")
  {
    return CivilExecution.ReadViaIdleAsync<SnapshotInfo?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var res = doc.Editor.SelectImplied();
        if (res.Status != PromptStatus.OK || res.Value == null)
        {
          PluginLog.Debug("Selection", "live capture: SelectImplied unreadable (status=" + res.Status + ")");
          return null;
        }

        var items = new List<(string, string)>();
        foreach (SelectedObject so in res.Value)
        {
          try
          {
            var obj = transaction.GetObject(so.ObjectId, OpenMode.ForRead);
            if (obj == null) continue;
            items.Add((obj.Handle.ToString(), obj.GetRXClass().Name));
          }
          catch (Exception ex) { PluginLog.Debug("Selection", "live capture item skipped: " + ex.Message); }
        }

        if (items.Count == 0 && !saveEvenIfEmpty)
        {
          PluginLog.Debug("Selection", "live capture: selection is empty, snapshot left untouched");
          return null;
        }

        Save(doc, source, true, items);
        return Load();
      }
      catch (Exception ex)
      {
        PluginLog.Warn("Selection", "live capture failed: " + ex.Message);
        return null;
      }
    });
  }

  /// <summary>三个读法共用的 provenance 块 —— 让 AI 能区分"没选"和"读不到"。</summary>
  public static Dictionary<string, object?> Describe(SnapshotInfo? info)
  {
    if (info == null || !info.Exists)
    {
      return new Dictionary<string, object?>
      {
        ["source"] = "none",
        ["stale"] = true,
        ["savedAtMs"] = null,
        ["ageSeconds"] = null,
        ["staleReason"] = "no snapshot exists",
        ["note"] = "No selection snapshot on disk. It is written when the user selects objects or when the panel captures the selection at send time.",
      };
    }

    return new Dictionary<string, object?>
    {
      ["source"] = string.IsNullOrEmpty(info.Source) ? "snapshot" : info.Source,
      ["stale"] = info.Stale,
      ["staleReason"] = info.StaleReason,
      ["savedAtMs"] = info.SavedAtMs,
      ["savedAt"] = info.SavedAtMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(info.SavedAtMs).UtcDateTime.ToString("o") : null,
      ["ageSeconds"] = Math.Round(info.AgeSeconds, 1),
      ["docName"] = info.DocName,
      ["docSessionId"] = info.DocSessionId,
      ["liveReadable"] = info.LiveReadable,
      ["snapshotCount"] = info.Items.Count,
      ["staleAfterSeconds"] = StaleAfterSeconds,
      ["note"] = info.Stale
        ? "This snapshot is NOT the current selection: " + (info.StaleReason ?? "unknown") + ". Re-read live or ask the user to reselect; do not treat it as 0 or as current."
        : "Snapshot captured " + Math.Round(info.AgeSeconds, 1) + "s ago; treat as the current selection.",
    };
  }

  private static string SafeSessionId(Document doc)
  {
    try { return DocumentLifecycle.DocIdFor(doc) ?? ""; } catch { return ""; }
  }
}
