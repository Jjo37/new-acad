// LayerBaseline.cs -- 图层基线三件套（2026-12-28 · 设计 docs/design/2026-12-28-dependency-layer-baseline.md §6 C2）
//
// 事实（2026-12-27 真机探针，knowledge/acad-xref-layerstate-traps.md）：
//   * SaveLayerState(name, LayerStateMasks mask, ObjectId id) —— ObjectId.Null 可用（视口=无）。
//   * CompareLayerStateToDb(name, ObjectId.Null) 只回 bool（无明细）→ 明细只能自己读。
//   * ExportLayerState(name, file) 出 ASCII .las（8 名 / 62 颜色 / 370 线宽 / 6 线型 / 2 打印样式 / 440 透明度 / 90 flags）。
//   * RestoreLayerState(name, ObjectId.Null, 0, mask) 实测能把颜色改回去。
//   * 基线默认来源 = 项目模板图（.dwg/.dwt 层表）：checkLayerBaseline {templatePath} 只读对比，不 import。
//
// 口径：capture/restore 是写（走 WriteVerifiedAsync，改前记旧值、改后回读）；check 是读。

using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

internal static class LayerBaseline
{
  private const int DefaultMask = 1519; // On|Frozen|Locked|Plot|Color|LineType|LineWeight|PlotStyle|Transparency
  private const int MaxListedDrift = 200;

  // ---------------------------------------------------------------------
  // captureLayerBaseline {name, mask?, overwrite?}
  // ---------------------------------------------------------------------
  public static Task<object?> CaptureLayerBaselineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var mask = PluginRuntime.GetOptionalInt(parameters, "mask") ?? DefaultMask;
    // 2026-12-28: param named replaceExisting (not overwrite) — the overwrite guard reserves "overwrite" for file exports (GetAiOverwrite)
    var replaceExisting = PluginRuntime.GetOptionalBool(parameters, "replaceExisting") ?? false;

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lsm = new LayerStateManager(database);
      if (lsm.HasLayerState(name))
      {
        if (!replaceExisting)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            "layer state '" + name + "' already exists; pass replaceExisting:true to replace it, or pick another name (saved states: " + JoinNames(StateNames(lsm)) + ")");
        lsm.DeleteLayerState(name);
      }
      lsm.SaveLayerState(name, (LayerStateMasks)mask, ObjectId.Null);
      return new Dictionary<string, object?> { ["name"] = name, ["mask"] = mask, ["replaced"] = replaceExisting };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      try
      {
        var lsm = new LayerStateManager(database);
        var exists = lsm.HasLayerState(name);
        var count = exists ? lsm.GetLayerStateLayers(name, false).Count : 0;
        var actual = new Dictionary<string, object?> { ["actualStateExists"] = exists, ["actualLayerCount"] = count };
        return MutationEvidence.Mark(dict, exists && count > 0,
          exists ? "state present with " + count + " layer(s)" : "saved state not found on read-back", actual);
      }
      catch (System.Exception ex)
      {
        return MutationEvidence.Mark(dict, false, "read-back failed: " + ex.GetType().Name + ": " + ex.Message);
      }
    });
  }

  // ---------------------------------------------------------------------
  // checkLayerBaseline {name? | templatePath?, mask?}
  //   name         -> in-drawing layer state snapshot diff (read-only)
  //   templatePath -> external baseline: template dwg/dwt layer table diff (side DB, read-only)
  // ---------------------------------------------------------------------
  public static async Task<object?> CheckLayerBaselineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetOptionalString(parameters, "name");
    var templatePath = PluginRuntime.GetOptionalString(parameters, "templatePath");
    var mask = PluginRuntime.GetOptionalInt(parameters, "mask") ?? DefaultMask;

    var hasName = !string.IsNullOrWhiteSpace(name);
    var hasTemplate = !string.IsNullOrWhiteSpace(templatePath);
    if (hasName == hasTemplate)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "checkLayerBaseline needs exactly one baseline source: {name} (layer state saved in this drawing) or {templatePath} (a template .dwg/.dwt compared read-only)");
    if (hasTemplate) return await CheckTemplateAsync(templatePath!, mask);

    return await CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var sw = Stopwatch.StartNew();
      var lsm = new LayerStateManager(database);
      var states = StateNames(lsm);
      if (!lsm.HasLayerState(name!))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          "layer state '" + name + "' not found in this drawing; saved states: " + JoinNames(states) +
          " (create a baseline with captureLayerBaseline, or compare against a template with {templatePath})");

      var lasPath = Path.Combine(Path.GetTempPath(), "hank-layerstate-" + Guid.NewGuid().ToString("N") + ".las");
      try
      {
        lsm.ExportLayerState(name!, lasPath);
        var baseline = ParseLas(lasPath);
        var current = ReadLayerDefs(transaction, database);

        var drift = new List<Dictionary<string, object?>>();
        var compared = 0;
        var notInDrawing = new List<string>();
        foreach (var kv in baseline)
        {
          if (!current.TryGetValue(kv.Key, out var cur)) { notInDrawing.Add(kv.Key); continue; }
          compared++;
          var baseProps = kv.Value;
          AddDrift(drift, kv.Key, "color", baseProps["color"], cur["color"]);
          AddDrift(drift, kv.Key, "linetype", baseProps["linetype"], cur["linetype"]);
          AddDrift(drift, kv.Key, "lineweight", baseProps["lineweight"], cur["lineweight"]);
        }

        var equal = false;
        try { equal = lsm.CompareLayerStateToDb(name!, ObjectId.Null); }
        catch (System.Exception ex) { throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "CompareLayerStateToDb failed: " + ex.Message); }

        var listed = drift.Count > MaxListedDrift ? drift.GetRange(0, MaxListedDrift) : drift;
        var result = new Dictionary<string, object?>
        {
          ["checked"] = true,
          ["baseline"] = "layerState",
          ["name"] = name,
          ["mask"] = mask,
          ["compareEqual"] = equal,
          ["comparedLayers"] = compared,
          ["baselineLayers"] = baseline.Count,
          ["deviationCount"] = drift.Count,
          ["drift"] = listed,
          ["truncated"] = drift.Count > MaxListedDrift,
          ["verdict"] = (drift.Count == 0 && equal) ? "ok" : "drift",
          ["elapsedMs"] = sw.ElapsedMilliseconds,
        };
        if (notInDrawing.Count > 0) result["notInDrawing"] = notInDrawing;
        if (drift.Count == 0 && !equal)
          result["note"] = "CompareLayerStateToDb says the drawing differs from the snapshot, but color/linetype/lineweight all match — the difference is in other mask properties (e.g. on/frozen/locked/plotstyle/transparency)";
        return result;
      }
      finally
      {
        try { if (File.Exists(lasPath)) File.Delete(lasPath); } catch { /* temp cleanup only */ }
      }
    });
  }

  // ---------------------------------------------------------------------
  // restoreLayerBaseline {name, mask?, confirm}
  // ---------------------------------------------------------------------
  public static Task<object?> RestoreLayerBaselineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var mask = PluginRuntime.GetOptionalInt(parameters, "mask") ?? DefaultMask;
    var confirm = PluginRuntime.GetOptionalBool(parameters, "confirm") ?? false;
    if (!confirm)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "restoreLayerBaseline overwrites layer properties; pass confirm:true to apply (nothing was changed)");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lsm = new LayerStateManager(database);
      if (!lsm.HasLayerState(name))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          "layer state '" + name + "' not found in this drawing; saved states: " + JoinNames(StateNames(lsm)));

      var before = new List<Dictionary<string, object?>>();
      try
      {
        // best-effort pre-image: export the state, diff current against it (same reader as checkLayerBaseline)
        var lasPath = Path.Combine(Path.GetTempPath(), "hank-layerstate-" + Guid.NewGuid().ToString("N") + ".las");
        try
        {
          lsm.ExportLayerState(name, lasPath);
          var baseline = ParseLas(lasPath);
          var current = ReadLayerDefs(transaction, database);
          foreach (var kv in baseline)
          {
            if (!current.TryGetValue(kv.Key, out var cur)) continue;
            AddDrift(before, kv.Key, "color", cur["color"], kv.Value["color"]);          // actual vs baseline (what will be changed)
            AddDrift(before, kv.Key, "linetype", cur["linetype"], kv.Value["linetype"]);
            AddDrift(before, kv.Key, "lineweight", cur["lineweight"], kv.Value["lineweight"]);
          }
        }
        finally { try { if (File.Exists(lasPath)) File.Delete(lasPath); } catch { /* temp cleanup only */ } }
      }
      catch { /* pre-image is best-effort; restore still proceeds and is verified afterwards */ }

      lsm.RestoreLayerState(name, ObjectId.Null, 0, (LayerStateMasks)mask);
      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["mask"] = mask,
        ["changedBefore"] = before.Count,
        ["changedSample"] = before.Count > MaxListedDrift ? before.GetRange(0, MaxListedDrift) : before,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      try
      {
        var lsm = new LayerStateManager(database);
        var equal = lsm.CompareLayerStateToDb(name, ObjectId.Null);
        return MutationEvidence.Mark(dict, equal, equal ? "layer state equals the saved snapshot after restore" : "properties still differ from the saved snapshot after restore",
          new Dictionary<string, object?> { ["actualMatchesBaseline"] = equal });
      }
      catch (System.Exception ex)
      {
        return MutationEvidence.Mark(dict, false, "read-back failed: " + ex.GetType().Name + ": " + ex.Message);
      }
    });
  }

  // ---------------------------------------------------------------------
  // auditLayerConflicts {templatePath, maxBlocks?, maxEntities?, maxBudgetMs?, sampleBlocks?}
  //   P3: block-definition -> layer dependency map, cross-checked against the template layer table.
  //   Skips xref BTRs, layout blocks and anonymous blocks (*U / *D / ...); skips layer 0 / Defpoints
  //   and xref-dependent layers (name contains |). Synchronous + capped: measured block walks on
  //   1.2-6.6 MB demo drawings were ~0 ms, so a job envelope is not needed yet; exceeding the caps
  //   returns a partial result with truncated:true (never hangs).
  // ---------------------------------------------------------------------
  public static async Task<object?> AuditLayerConflictsAsync(JsonObject? parameters)
  {
    var templatePath = PluginRuntime.GetRequiredString(parameters, "templatePath");
    var maxBlocks = Math.Max(1, PluginRuntime.GetOptionalInt(parameters, "maxBlocks") ?? 500);
    var maxEntities = Math.Max(0, PluginRuntime.GetOptionalInt(parameters, "maxEntities") ?? 200000);
    var maxBudgetMs = Math.Max(0, PluginRuntime.GetOptionalInt(parameters, "maxBudgetMs") ?? 4000);
    var sampleBlocks = Math.Max(1, PluginRuntime.GetOptionalInt(parameters, "sampleBlocks") ?? 8);

    var resolved = FileBoundary.ResolveImportPath(templatePath, ".dwg", ".dwt");
    if (!File.Exists(resolved)) throw new JsonRpcDispatchException("CIVIL3D.FILE_NOT_FOUND", "Template drawing not found: " + resolved);

    // 2026-12-29: side Database / ReadDwgFile must run on the AutoCAD main thread (App.Idle).
    // Called from the TCP worker thread it corrupts the native heap (crash dump: thread pool thread
    // inside AcDbDatabase.readDwgFile at the 0xc0000374/ntdll detection point).
    var baseline = await CivilExecution.ExecuteOnIdleAsync(() =>
    {
      using var side = new Database(false, true);
      side.ReadDwgFile(resolved, FileShare.ReadWrite, true, null);
      using var tr = side.TransactionManager.StartTransaction();
      return ReadLayerDefs(tr, side);
    });

    return await CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var sw = Stopwatch.StartNew();
      var layerBlocks = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
      var scannedBlocks = 0;
      var scannedEntities = 0;
      var omittedBlocks = 0;
      var omittedEntities = 0;
      string? cappedBy = null;
      var truncated = false;

      var bt = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
      foreach (ObjectId bid in bt)
      {
        if (sw.ElapsedMilliseconds >= maxBudgetMs) { cappedBy = "maxBudgetMs"; truncated = true; break; }
        BlockTableRecord btr;
        try { btr = (BlockTableRecord)transaction.GetObject(bid, OpenMode.ForRead); }
        catch (System.Exception) { continue; /* unreadable block record: not part of the dependency map */ }

        bool isXref = false;
        try { isXref = btr.XrefStatus != XrefStatus.NotAnXref; } catch { /* treat as ordinary block when the status is unreadable */ }
        if (isXref) continue;
        if (btr.IsLayout) continue;
        var bname = "";
        try { bname = btr.Name ?? ""; } catch { /* keep empty */ }
        if (bname.Length == 0 || bname.StartsWith("*", StringComparison.Ordinal)) continue; // anonymous blocks: *U, *D, *T ...

        if (scannedBlocks >= maxBlocks) { truncated = true; cappedBy = cappedBy ?? "maxBlocks"; omittedBlocks++; continue; }
        scannedBlocks++;

        System.Collections.IEnumerable? ents = null;
        try { ents = btr; } catch { /* block without entities: nothing to map */ }
        if (ents == null) continue;
        foreach (ObjectId eid in btr)
        {
          if (sw.ElapsedMilliseconds >= maxBudgetMs) { cappedBy = "maxBudgetMs"; truncated = true; break; }
          if (scannedEntities >= maxEntities) { cappedBy = cappedBy ?? "maxEntities"; truncated = true; omittedEntities++; continue; }
          Entity? ent;
          try { ent = transaction.GetObject(eid, OpenMode.ForRead) as Entity; }
          catch { continue; /* erased / unusual entity: skip */ }
          if (ent == null) continue;
          scannedEntities++;
          var layer = "";
          try { layer = ent.Layer ?? ""; } catch { /* layer unreadable: skip this entity */ }
          if (layer.Length == 0) continue;
          if (layer == "0" || string.Equals(layer, "Defpoints", StringComparison.OrdinalIgnoreCase)) continue;
          if (layer.Contains('|')) continue; // xref-dependent layer
          if (!layerBlocks.TryGetValue(layer, out var set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); layerBlocks[layer] = set; }
          set.Add(bname);
        }
      }

      var conflicts = new List<Dictionary<string, object?>>();
      foreach (var kv in layerBlocks.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
      {
        var layer = kv.Key;
        Dictionary<string, object?>? baseDef = null;
        var conflictProps = new List<string>();
        var baseOut = new Dictionary<string, object?>();
        var actualOut = new Dictionary<string, object?>();
        if (!baseline.TryGetValue(layer, out baseDef))
        {
          conflictProps.Add("not-in-baseline");
        }
        else
        {
          Dictionary<string, object?>? cur = null;
          try
          {
            var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
            if (lt.Has(layer))
            {
              var lr = (LayerTableRecord)transaction.GetObject(lt[layer], OpenMode.ForRead);
              cur = DefOf(transaction, lr);
            }
          }
          catch { /* layer row unreadable: reported as not comparable below */ }
          if (cur == null)
          {
            conflictProps.Add("layer-missing-in-drawing");
          }
          else
          {
            foreach (var prop in new[] { "color", "linetype", "lineweight" })
            {
              baseOut[prop] = baseDef[prop];
              actualOut[prop] = cur[prop];
              if (!SameValue(baseDef[prop], cur[prop])) conflictProps.Add(prop);
            }
          }
        }
        if (conflictProps.Count == 0) continue;
        var blocks = kv.Value.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        conflicts.Add(new Dictionary<string, object?>
        {
          ["layer"] = layer,
          ["blockCount"] = blocks.Count,
          ["blocks"] = blocks.Count > sampleBlocks ? blocks.GetRange(0, sampleBlocks) : blocks,
          ["blocksTruncated"] = blocks.Count > sampleBlocks,
          ["conflictProperties"] = conflictProps,
          ["baseline"] = baseDef == null ? null : baseOut,
          ["actual"] = actualOut,
        });
      }

      var result = new Dictionary<string, object?>()
      {
        ["checked"] = true,
        ["baseline"] = resolved,
        ["scannedBlocks"] = scannedBlocks,
        ["scannedEntities"] = scannedEntities,
        ["omittedBlocks"] = omittedBlocks,
        ["omittedEntities"] = omittedEntities,
        ["cappedBy"] = cappedBy,
        ["truncated"] = truncated,
        ["dependencyLayerCount"] = layerBlocks.Count,
        ["conflictCount"] = conflicts.Count,
        ["count"] = conflicts.Count,
        ["conflicts"] = conflicts,
        ["verdict"] = conflicts.Count == 0 ? "ok" : "conflicts",
        ["elapsedMs"] = sw.ElapsedMilliseconds,
      };
      if (layerBlocks.Count == 0) result["emptyReason"] = "no ordinary block definition references a non-zero layer (xref / layout / anonymous blocks are not scanned)";
      return result;
    });
  }

  private static bool SameValue(object? a, object? b)
  {
    if (Equals(a, b)) return true;
    if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);
    return false;
  }

  private static Dictionary<string, object?> DefOf(Transaction transaction, LayerTableRecord lr)
  {
    string linetype = "";
    try
    {
      if (!lr.LinetypeObjectId.IsNull)
      {
        var ltr = transaction.GetObject(lr.LinetypeObjectId, OpenMode.ForRead) as LinetypeTableRecord;
        linetype = ltr?.Name ?? "";
      }
    }
    catch { /* unusual linetype record: leave empty */ }
    return new Dictionary<string, object?>
    {
      ["color"] = (int)lr.Color.ColorIndex,
      ["linetype"] = linetype,
      ["lineweight"] = (int)lr.LineWeight,
    };
  }


  // ---------------------------------------------------------------------
  // template comparison (external baseline, read-only)
  // ---------------------------------------------------------------------
  private static async Task<object?> CheckTemplateAsync(string templatePath, int mask)
  {
    var sw = Stopwatch.StartNew();
    var resolved = FileBoundary.ResolveImportPath(templatePath, ".dwg", ".dwt");
    if (!File.Exists(resolved)) throw new JsonRpcDispatchException("CIVIL3D.FILE_NOT_FOUND", "Template drawing not found: " + resolved);

    // 2026-12-29: side Database / ReadDwgFile must run on the AutoCAD main thread (App.Idle).
    // Called from the TCP worker thread it corrupts the native heap (same crash family as above).
    var template = await CivilExecution.ExecuteOnIdleAsync(() =>
    {
      using var side = new Database(false, true);
      side.ReadDwgFile(resolved, FileShare.ReadWrite, true, null);
      using var tr = side.TransactionManager.StartTransaction();
      return ReadLayerDefs(tr, side);
    });

    // current drawing
    return await CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var current = ReadLayerDefs(transaction, database);
      var drift = new List<Dictionary<string, object?>>();
      var missingInDrawing = new List<string>();
      var compared = 0;
      foreach (var kv in template)
      {
        var layerName = kv.Key;
        if (layerName.Contains('|')) continue; // xref-dependent layer in the template: not a host baseline item
        if (!current.TryGetValue(layerName, out var cur)) { missingInDrawing.Add(layerName); continue; }
        compared++;
        AddDrift(drift, layerName, "color", kv.Value["color"], cur["color"]);
        AddDrift(drift, layerName, "linetype", kv.Value["linetype"], cur["linetype"]);
        AddDrift(drift, layerName, "lineweight", kv.Value["lineweight"], cur["lineweight"]);
        AddDrift(drift, layerName, "transparency", kv.Value["transparency"], cur["transparency"]);
        AddDrift(drift, layerName, "plot", kv.Value["plot"], cur["plot"]);
      }
      var extra = new List<string>();
      foreach (var kv in current)
      {
        if (kv.Key.Contains('|')) continue;                  // xref layers are not part of the host baseline
        if (!template.ContainsKey(kv.Key)) extra.Add(kv.Key);
      }
      extra.Sort(StringComparer.OrdinalIgnoreCase);

      var ok = drift.Count == 0 && missingInDrawing.Count == 0;
      return new Dictionary<string, object?>
      {
        ["checked"] = true,
        ["baseline"] = "template",
        ["templatePath"] = resolved,
        ["mask"] = mask,
        ["comparedLayers"] = compared,
        ["templateLayers"] = template.Count,
        ["deviationCount"] = drift.Count,
        ["drift"] = drift.Count > MaxListedDrift ? drift.GetRange(0, MaxListedDrift) : drift,
        ["missingInDrawing"] = missingInDrawing.Count > MaxListedDrift ? missingInDrawing.GetRange(0, MaxListedDrift) : missingInDrawing,
        ["missingInDrawingCount"] = missingInDrawing.Count,
        ["extraInDrawingCount"] = extra.Count,
        ["extraInDrawingSample"] = extra.Count > MaxListedDrift ? extra.GetRange(0, MaxListedDrift) : extra,
        ["extraIsNotAViolation"] = "extra layers in the drawing are reported for information only (not counted as drift)",
        ["truncated"] = drift.Count > MaxListedDrift || missingInDrawing.Count > MaxListedDrift || extra.Count > MaxListedDrift,
        ["verdict"] = ok ? "ok" : "drift",
        ["elapsedMs"] = sw.ElapsedMilliseconds,
      };
    });
  }

  // ---------------------------------------------------------------------
  // helpers
  // ---------------------------------------------------------------------

  /// <summary>Current layer table as name -> definition dict (same fields as getLayers).</summary>
  private static Dictionary<string, Dictionary<string, object?>> ReadLayerDefs(Transaction transaction, Database database)
  {
    var map = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
    var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
    foreach (ObjectId id in lt)
    {
      var lr = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
      string linetype = "";
      try
      {
        if (!lr.LinetypeObjectId.IsNull)
        {
          var ltr = transaction.GetObject(lr.LinetypeObjectId, OpenMode.ForRead) as LinetypeTableRecord;
          linetype = ltr?.Name ?? "";
        }
      }
      catch { /* unusual linetype record: leave empty */ }
      int transparency = 0;
      try { transparency = (int)Math.Round((255 - lr.Transparency.Alpha) * 100.0 / 255.0); } catch { /* keep 0 */ }
      int colorIndex = 7;
      try { colorIndex = lr.Color.ColorIndex; } catch { /* keep default */ }
      bool plot = true;
      try { plot = lr.IsPlottable; } catch { /* keep default */ }
      map[lr.Name] = new Dictionary<string, object?>
      {
        ["color"] = colorIndex,
        ["linetype"] = linetype,
        ["lineweight"] = (int)lr.LineWeight,
        ["transparency"] = transparency,
        ["plot"] = plot,
      };
    }
    return map;
  }

  /// <summary>Parse an exported .las (ASCII DXF pairs): layer name -> {color, linetype, lineweight, transparency}.</summary>
  private static Dictionary<string, Dictionary<string, object?>> ParseLas(string path)
  {
    var map = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
    var lines = File.ReadAllLines(path);
    string? curName = null;
    Dictionary<string, object?>? cur = null;
    for (int i = 0; i + 1 < lines.Length; i += 2)
    {
      var code = lines[i].Trim();
      var val = lines[i + 1].Trim();
      if (code == "8")
      {
        curName = val;
        cur = new Dictionary<string, object?>
        {
          ["color"] = 7, ["linetype"] = "Continuous", ["lineweight"] = -3, ["transparency"] = 0,
        };
        map[curName] = cur;
        continue;
      }
      if (cur == null) continue; // header fields (state name / mask / description) before the first layer
      if (code == "62" && int.TryParse(val, out var c))
      {
        // negative ACI = layer OFF; keep the absolute index (on/off handled by flags/compare separately)
        cur["color"] = Math.Abs(c);
      }
      else if (code == "6") cur["linetype"] = val;
      else if (code == "370" && int.TryParse(val, out var lw)) cur["lineweight"] = lw;
      else if (code == "440" && int.TryParse(val, out var tr)) cur["transparency"] = tr; // raw LAS value (opaque = 0)
    }
    return map;
  }

  /// <summary>Add drift rows when a property differs (baseline vs actual by the caller's ordering).</summary>
  private static void AddDrift(List<Dictionary<string, object?>> drift, string layer, string property, object? baselineValue, object? actualValue)
  {
    if (Equals(baselineValue, actualValue)) return;
    if (baselineValue is string bs && actualValue is string asx && string.Equals(bs, asx, StringComparison.OrdinalIgnoreCase)) return;
    drift.Add(new Dictionary<string, object?>
    {
      ["layer"] = layer,
      ["property"] = property,
      ["baseline"] = baselineValue,
      ["actual"] = actualValue,
    });
  }

  private static List<string> StateNames(LayerStateManager lsm)
  {
    var names = new List<string>();
    try
    {
      foreach (var o in lsm.GetLayerStateNames(true, true))
      {
        var s = o?.ToString() ?? "";
        if (s.Length > 0) names.Add(s);
      }
    }
    catch { /* names list unavailable: callers fall back to a plain not-found message */ }
    names.Sort(StringComparer.OrdinalIgnoreCase);
    return names;
  }

  private static string JoinNames(IEnumerable<string> names)
  {
    var list = names.ToList();
    if (list.Count == 0) return "(none)";
    var head = string.Join(", ", list.Take(12));
    return list.Count > 12 ? head + ", … (+" + (list.Count - 12) + ")" : head;
  }
}
