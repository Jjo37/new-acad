// XrefAudit.cs -- 外部参照体检（2026-12-28 · 设计 docs/design/2026-12-28-dependency-layer-baseline.md P1）
//
// 事实（2026-12-27 真机探针，见 knowledge/acad-xref-layerstate-traps.md）：
//   * 活跃文档：BlockTableRecord.XrefStatus 权威 —— 文件在=Resolved、文件删=FileNotFound（零遍历）。
//   * Side DB (ReadDwgFile)：XrefStatus 永远是 Unresolved（文件在不在都一样）→ 不能拿它判缺失，
//     必须按 dwg 所在目录解析相对路径后自己 stat。不调 ResolveXrefs（那是解析尝试，网络盘可能阻塞）。
//   * UNC 路径默认不 stat（网络盘可能长阻塞）→ existsOnDisk=null + note=network-skipped，进 unverified[]。

using Autodesk.AutoCAD.DatabaseServices;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

internal static class XrefAudit
{
  private const string SourceActive = "active";
  private const string SourceFile = "file";

  public static async Task<object?> AuditXrefsAsync(JsonObject? parameters)
  {
    var path = PluginRuntime.GetOptionalString(parameters, "path");
    if (!string.IsNullOrWhiteSpace(path))
    {
      var resolved = FileBoundary.ResolveImportPath(path!, ".dwg");
      // 2026-12-29: side Database / ReadDwgFile must run on the AutoCAD main thread (App.Idle).
      // Called straight from the TCP worker thread it corrupts the native heap: crash dump showed a
      // thread-pool thread inside AcDbDatabase.readDwgFile at the 0xc0000374 (ntdll) detection point.
      return await CivilExecution.ExecuteOnIdleAsync<object?>(() => AuditFile(resolved));
    }
    return await CivilExecution.ReadAsync<object?>((doc, database, transaction) => AuditCore(database, transaction, SourceActive));
  }

  /// <summary>读一个磁盘上的 dwg（Side DB，不打开文档、不激活）。</summary>
  private static Dictionary<string, object?> AuditFile(string resolvedPath)
  {
    var sw = Stopwatch.StartNew();
    try
    {
      var info = new FileInfo(resolvedPath);
      if (!info.Exists)
        throw new JsonRpcDispatchException("CIVIL3D.FILE_NOT_FOUND", "Drawing not found: " + resolvedPath);

      using var side = new Database(false, true);
      side.ReadDwgFile(resolvedPath, FileShare.ReadWrite, true, null);
      using var tr = side.TransactionManager.StartTransaction();
      var report = AuditCore(side, tr, SourceFile, resolvedPath);
      report["elapsedMs"] = sw.ElapsedMilliseconds;
      return report;
    }
    catch (JsonRpcDispatchException) { throw; }
    catch (System.Exception ex)
    {
      return new Dictionary<string, object?>
      {
        ["checked"] = false,
        ["source"] = SourceFile,
        ["drawingPath"] = resolvedPath,
        ["error"] = ex.GetType().Name + ": " + ex.Message,
        ["elapsedMs"] = sw.ElapsedMilliseconds,
      };
    }
  }

  /// <summary>核心：枚举块表里所有 xref 记录，读 XrefStatus + stat（不遍历实体）。</summary>
  internal static Dictionary<string, object?> AuditCore(Database database, Transaction transaction, string source, string? drawingPathOverride = null)
  {
    var sw = Stopwatch.StartNew();
    var drawingPath = drawingPathOverride ?? database.Filename ?? "";
    var baseDir = "";
    try { if (!string.IsNullOrWhiteSpace(drawingPath)) baseDir = Path.GetDirectoryName(drawingPath) ?? ""; } catch { /* path shape is reported as-is */ }

    var xrefs = new List<Dictionary<string, object?>>();
    var missing = new List<string>();
    var unverified = new List<string>();

    var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
    foreach (ObjectId id in blockTable)
    {
      BlockTableRecord btr;
      try { btr = (BlockTableRecord)transaction.GetObject(id, OpenMode.ForRead); }
      catch (System.Exception) { continue; /* erased/odd block record: skip, not an xref fact we can report */ }

      XrefStatus status;
      try { status = btr.XrefStatus; }
      catch (System.Exception) { continue; }
      if (status == XrefStatus.NotAnXref) continue;

      string blockName = "";
      string rawPath = "";
      try { blockName = btr.Name ?? ""; } catch { /* name unreadable: keep empty */ }
      try { rawPath = btr.PathName ?? ""; } catch { /* path unreadable: keep empty */ }

      string? fullPath = null;
      if (rawPath.Length > 0)
      {
        try
        {
          fullPath = Path.IsPathRooted(rawPath) ? rawPath : Path.GetFullPath(Path.Combine(baseDir, rawPath));
        }
        catch { fullPath = null; }
      }

      bool? existsOnDisk = null;
      string? note = null;
      if (fullPath == null)
      {
        note = "no path on record";
      }
      else if (IsNetworkPath(fullPath))
      {
        note = "network-skipped";   // UNC stat can block for seconds; not attempted by default
      }
      else if (source == SourceActive && status == XrefStatus.Resolved)
      {
        existsOnDisk = true;        // active drawing status is authoritative
      }
      else if (status == XrefStatus.FileNotFound)
      {
        existsOnDisk = false;
      }
      else
      {
        try { existsOnDisk = File.Exists(fullPath); }
        catch (System.Exception ex) { note = "stat failed: " + ex.GetType().Name; }
      }

      if (existsOnDisk == false) missing.Add(blockName); else if (existsOnDisk == null) unverified.Add(blockName);

      var item = new Dictionary<string, object?>
      {
        ["blockName"] = blockName,
        ["path"] = rawPath,
        ["resolvedPath"] = fullPath,
        ["status"] = status.ToString(),
        ["existsOnDisk"] = existsOnDisk,
      };
      if (note != null) item["note"] = note;
      xrefs.Add(item);
    }

    var report = new Dictionary<string, object?>
    {
      ["checked"] = true,
      ["source"] = source,
      ["drawingPath"] = drawingPath.Length > 0 ? drawingPath : null,
      ["count"] = xrefs.Count,
      ["returned"] = xrefs.Count,
      ["xrefs"] = xrefs,
      ["missing"] = missing,
      ["missingCount"] = missing.Count,
      ["unverified"] = unverified,
      ["unverifiedCount"] = unverified.Count,
      ["truncated"] = false,
      ["elapsedMs"] = sw.ElapsedMilliseconds,
      ["verdict"] = missing.Count > 0 ? "missing-xrefs" : (unverified.Count > 0 ? "unverified-refs" : "ok"),
    };
    if (xrefs.Count == 0)
      report["emptyReason"] = "this drawing has no external references (block table has no xref record)";
    return report;
  }

  // ---------------------------------------------------------------------
  // P4 isolation policy: VISRETAIN switch (explicit, previous -> new, read-back) + bind helper
  // ---------------------------------------------------------------------
  internal static Dictionary<string, object?> RetainReport()
  {
    var v = ReadSysVarInt("VISRETAIN");
    var m = ReadSysVarInt("VISRETAINMODE");
    return new Dictionary<string, object?>
    {
      ["visretain"] = v,
      ["visretainMode"] = m,
      ["meaning"] = "VISRETAIN=1 keeps the host drawing's layer definitions for xref layers (the referenced file cannot override them); 0 lets the xref's definitions win",
      ["verified"] = true,
    };
  }

  public static Task<object?> GetXrefRetainAsync()
  {
    // sysvars are application level (no document transaction needed), but GetSystemVariable must
    // still be called on the AutoCAD main thread — not on the TCP worker thread.
    return CivilExecution.ExecuteOnIdleAsync<object?>(() => RetainReport());
  }

  public static Task<object?> SetXrefRetainAsync(JsonObject? parameters)
  {
    var visretain = PluginRuntime.GetOptionalInt(parameters, "visretain");
    var mode = PluginRuntime.GetOptionalInt(parameters, "visretainMode");
    if (visretain == null && mode == null)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "setXrefRetain needs visretain (0|1) and/or visretainMode (0-3); read the current values with getXrefRetain");
    if (visretain != null && (visretain < 0 || visretain > 1))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "visretain must be 0 or 1 (got " + visretain + ")");
    if (mode != null && (mode < 0 || mode > 3))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "visretainMode must be 0-3 (got " + mode + ")");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var beforeRetain = ReadSysVarInt("VISRETAIN");
      var beforeMode = ReadSysVarInt("VISRETAINMODE");
      if (visretain != null) Autodesk.AutoCAD.ApplicationServices.Application.SetSystemVariable("VISRETAIN", (short)visretain.Value);
      if (mode != null) Autodesk.AutoCAD.ApplicationServices.Application.SetSystemVariable("VISRETAINMODE", (short)mode.Value);
      return new Dictionary<string, object?>
      {
        ["visretainBefore"] = beforeRetain,
        ["visretainModeBefore"] = beforeMode,
        ["requestedVisretain"] = visretain,
        ["requestedVisretainMode"] = mode,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var afterRetain = ReadSysVarInt("VISRETAIN");
      var afterMode = ReadSysVarInt("VISRETAINMODE");
      var wantRetain = dict.TryGetValue("requestedVisretain", out var wr) && wr != null ? Convert.ToInt32(wr) : (int?)null;
      var wantMode = dict.TryGetValue("requestedVisretainMode", out var wm) && wm != null ? Convert.ToInt32(wm) : (int?)null;
      var okRetain = wantRetain == null || afterRetain == wantRetain.Value;
      var okMode = wantMode == null || afterMode == wantMode.Value;
      dict["visretainAfter"] = afterRetain;
      dict["visretainModeAfter"] = afterMode;
      dict["changed"] = (dict["visretainBefore"] != null && Convert.ToInt32(dict["visretainBefore"]) != afterRetain) || (dict["visretainModeBefore"] != null && Convert.ToInt32(dict["visretainModeBefore"]) != afterMode);
      return MutationEvidence.Mark(dict, okRetain && okMode, okRetain && okMode ? null : "sysvar read-back differs from the requested value",
        new Dictionary<string, object?> { ["actualVisretain"] = afterRetain, ["actualVisretainMode"] = afterMode });
    });
  }

  public static Task<object?> BindXrefAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var insert = PluginRuntime.GetOptionalBool(parameters, "insert") ?? false;
    var xbind = PluginRuntime.GetOptionalBool(parameters, "xbind") ?? false;
    var confirm = PluginRuntime.GetOptionalBool(parameters, "confirm") ?? false;
    if (!confirm)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "bindXref merges the xref into this drawing (layers/blocks are rewritten); pass confirm:true to apply");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var bt = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
      if (!bt.Has(name))
      {
        var have = string.Join(", ", AvailableXrefs(database, transaction));
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          "no block definition named '" + name + "' in this drawing; external references here: " + (have.Length == 0 ? "(none)" : have));
      }
      var btr = (BlockTableRecord)transaction.GetObject(bt[name], OpenMode.ForRead);
      XrefStatus st;
      try { st = btr.XrefStatus; } catch { st = XrefStatus.NotAnXref; }
      if (st == XrefStatus.NotAnXref)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "'" + name + "' is an ordinary block definition, not an external reference");
      if (st == XrefStatus.FileNotFound || st == XrefStatus.Unresolved)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "'" + name + "' is not resolved right now (" + st + "); fix or reload the reference before binding (a missing xref cannot be bound)");
      var ids = new ObjectIdCollection();
      ids.Add(bt[name]);
      if (xbind) database.XBindXrefs(ids, insert);
      else database.BindXrefs(ids, insert);
      return new Dictionary<string, object?> { ["name"] = name, ["insert"] = insert, ["xbind"] = xbind };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      try
      {
        var bt2 = (BlockTable)vtx.GetObject(database.BlockTableId, OpenMode.ForRead);
        var still = bt2.Has(name);
        // AutoCAD keeps a block definition under the same name after BIND, but it is no longer an xref:
        // the real evidence is XrefStatus flipping to NotAnXref (or the record disappearing).
        var stillXref = false;
        if (still)
        {
          try
          {
            var b2 = (BlockTableRecord)vtx.GetObject(bt2[name], OpenMode.ForRead);
            stillXref = b2.XrefStatus != XrefStatus.NotAnXref;
          }
          catch { stillXref = true; /* unreadable after bind: do not claim success */ }
        }
        var ok2 = !still || !stillXref;
        return MutationEvidence.Mark(dict, ok2, ok2 ? "the block definition is no longer an external reference after bind" : "the block definition is still an xref after bind",
          new Dictionary<string, object?> { ["actualStillInBlockTable"] = still, ["actualStillXref"] = stillXref });
      }
      catch (System.Exception ex)
      {
        return MutationEvidence.Mark(dict, false, "read-back failed: " + ex.GetType().Name + ": " + ex.Message);
      }
    });
  }

  private static List<string> AvailableXrefs(Database database, Transaction transaction)
  {
    var names = new List<string>();
    try
    {
      var bt = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
      foreach (ObjectId id in bt)
      {
        try
        {
          var b = (BlockTableRecord)transaction.GetObject(id, OpenMode.ForRead);
          if (b.XrefStatus != XrefStatus.NotAnXref) names.Add(b.Name);
        }
        catch { /* unreadable block record: skip */ }
      }
    }
    catch { /* block table unreadable: report empty */ }
    names.Sort(StringComparer.OrdinalIgnoreCase);
    return names;
  }

  private static int ReadSysVarInt(string sysvar)
  {
    try { return Convert.ToInt32(Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable(sysvar)); }
    catch { return -1; }
  }

  private static bool IsNetworkPath(string path)
    => path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
}
