using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.EditorInput;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.Runtime;

namespace Civil3DMcpPlugin;

public static partial class AcadCommands
{
  private static List<string> _savedSelection = new();

  public static async Task<object?> SaveSelectionAsync(JsonObject? parameters)
  {
    // 2026-12-09: 走 App.Idle 读实时选择集。
    // 旧实现用 ExecuteAsync（命令上下文）读 SelectImplied —— 在命令上下文里 pickfirst 是被挂起的，
    // 真机实测：面板每次发送都恰好落在这个上下文，于是永远读到空，最终表现为"每发一条消息删一次快照"。
    // 现在：读不到就什么都不写，只回 liveReadable:false + kept{}；要"就按现在这个来"必须显式 discardPrevious:true。
    var discardPrevious = PluginRuntime.GetOptionalBool(parameters, "discardPrevious") ?? false;
    var live = await SelectionSnapshotStore.CaptureLiveAsync(discardPrevious, discardPrevious ? "explicit-discard" : "saveSelection");

    _savedSelection.Clear();
    if (live != null)
    {
      foreach (var item in live.Items) _savedSelection.Add(item.Handle);
      return new Dictionary<string, object?>
      {
        ["count"] = live.Items.Count,
        ["handles"] = live.Items.Select(i => i.Handle).ToList(),
        ["source"] = "implied",
        ["liveReadable"] = true,
        ["discardPrevious"] = discardPrevious,
        ["kept"] = SelectionSnapshotStore.Describe(live),
      };
    }

    var info = SelectionSnapshotStore.Load();
    return new Dictionary<string, object?>
    {
      ["count"] = 0,
      ["handles"] = new List<string>(),
      ["source"] = "none",
      ["liveReadable"] = false,
      ["discardPrevious"] = discardPrevious,
      ["kept"] = SelectionSnapshotStore.Describe(info),
      ["hint"] = "The live selection could not be read at this moment (the panel usually has keyboard focus, and pickfirst is suspended in a command context). The previous snapshot was kept; read getSelectionDetail for its count and age instead of assuming nothing is selected.",
    };
  }

  // 2026-08-10: 写选择集快照公共方法（saveSelection / selectByCriteria 共用）——
  // selectByCriteria 用 LISP 异步投递不触发快照事件，必须主动写，否则导出读旧快照
  /// <summary>2026-10-28 (P2.6 S6): 读快照记录的图纸名，供生命周期判定"这份选择集是不是当前图的"。</summary>
  internal static string PeekSelectionSnapshotDocName()
  {
    try
    {
      var selFile = PluginRuntime.SelectionSnapshotPath();
      if (!System.IO.File.Exists(selFile)) return "";
      var obj = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(selFile));
      if (obj is System.Text.Json.Nodes.JsonObject jo && jo.ContainsKey("docName"))
        return PluginRuntime.JsonNodeToString(jo["docName"]) ?? "";
      return "";   // 旧格式（裸数组）：来源未知
    }
    catch (System.Exception ex)
    {
      PluginLog.Debug("Selection", "peek snapshot docName failed: " + ex.Message);
      return "";
    }
  }

  /// <summary>2026-10-28 (P2.6 S6): 丢掉跨图/失效的选择集快照（内存 + 文件一起）。</summary>
  internal static void DropSelectionSnapshot(string reason)
  {
    try
    {
      _savedSelection.Clear();
      var selFile = PluginRuntime.SelectionSnapshotPath();
      if (System.IO.File.Exists(selFile)) System.IO.File.Delete(selFile);
      PluginLog.Info("Selection", "selection snapshot dropped: " + reason);
    }
    catch (System.Exception ex)
    {
      PluginLog.Warn("Selection", "drop selection snapshot failed: " + ex.Message);
    }
  }

  private static void WriteSelectionSnapshot(Autodesk.AutoCAD.ApplicationServices.Document doc, List<Dictionary<string, string?>> entries)
  {
    if (entries == null || entries.Count == 0) return;
    try
    {
      var selFile = PluginRuntime.SelectionSnapshotPath();
      System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(selFile) ?? ".");
      var payload = new Dictionary<string, object?>
      {
        ["docName"] = doc.Name,
        ["savedAt"] = PluginTime.StoredNow(),
        ["items"] = entries,
      };
      FileBoundary.WriteAllTextAtomicInternal(selFile, System.Text.Json.JsonSerializer.Serialize(payload), System.Text.UTF8Encoding.UTF8, "json");
    }
    catch (System.Exception ex)
    {
      PluginLog.Debug("Selection", "write selection snapshot failed: " + ex.Message);
    }
  }

  public static Task<object?> GetSelectionAsync()
  {
    // 2026-12-09: 只读快照 + 报时效；不再因为 docName 不一致就删文件（删除是清理，不是判据）。
    var info = SelectionSnapshotStore.Load();
    if (info != null && info.Exists)
    {
      if (info.Stale)
      {
        return Task.FromResult<object?>(new Dictionary<string, object?>
        {
          ["count"] = 0,
          ["handles"] = new List<string>(),
          ["source"] = "snapshot",
          ["stale"] = true,
          ["provenance"] = SelectionSnapshotStore.Describe(info),
          ["hint"] = "The stored selection snapshot is stale (" + info.StaleReason + ") and is NOT counted as the current selection. Read getSelectionDetail (it re-reads live when stale) or ask the user to reselect.",
        });
      }

      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["count"] = info.Items.Count,
        ["handles"] = info.Items.Select(i => i.Handle).ToList(),
        ["source"] = string.IsNullOrEmpty(info.Source) ? "snapshot" : info.Source,
        ["stale"] = false,
        ["provenance"] = SelectionSnapshotStore.Describe(info),
      });
    }

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["count"] = _savedSelection.Count,
      ["handles"] = new List<string>(_savedSelection),
      ["source"] = "memory",
      ["stale"] = true,
      ["provenance"] = SelectionSnapshotStore.Describe(null),
      ["hint"] = "No selection snapshot exists yet. Select objects in the drawing and send again.",
    });
  }

  public static Task<object?> CreatePolylineAsync(JsonObject? parameters)
  {
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (pointsNode == null || pointsNode.Count < 2)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createPolyline requires at least two points.");
    }

    var closed = PluginRuntime.GetOptionalInt(parameters, "closed") == 1;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      using var polyline = new Polyline();
      var bulgesNode = PluginRuntime.GetParameter(parameters, "bulges") as JsonArray;
      for (var index = 0; index < pointsNode.Count; index++)
      {
        // 2026-11-18 P33: 旧实现只认 {x,y}，传 [x,y] 时 **静默 continue** ——
        // 结果画出一条 0 顶点的空多段线却回 "成功"（真机实测 vertexCount:0 + 有 handle）。
        double x, y2;
        if (pointsNode[index] is JsonObject point)
        {
          x = point["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}] is missing required x.");
          y2 = point["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}] is missing required y.");
        }
        else if (pointsNode[index] is JsonArray pair && pair.Count >= 2)
        {
          x = pair[0]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}][0] is not a number.");
          y2 = pair[1]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}][1] is not a number.");
        }
        else
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"points[{index}] must be {{x,y}} or [x,y]; got {pointsNode[index]?.ToJsonString() ?? "null"}.");
        }
        double bulge = 0;
        if (bulgesNode != null && index < bulgesNode.Count && bulgesNode[index] is JsonValue bulgeValue)
        {
          bulge = bulgeValue.GetValue<double>();
        }
        polyline.AddVertexAt(polyline.NumberOfVertices, new Point2d(x, y2), bulge, 0, 0);
      }

      polyline.Closed = closed;

      if (!string.IsNullOrWhiteSpace(layerName))
      {
        var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
        polyline.LayerId = layerId;
      }

      // 2026-09-23: 支持逐项颜色（[r,g,b] 或 ACI 索引）
      var polyColor = ColorUtils.Parse(PluginRuntime.GetParameter(parameters, "color") as JsonNode);
      if (polyColor != null) polyline.Color = polyColor;

      var polylineId = modelSpace.AppendEntity(polyline);
      transaction.AddNewlyCreatedDBObject(polyline, true);

      var created = CivilObjectUtils.GetRequiredObject<Polyline>(transaction, polylineId, OpenMode.ForRead);

      if (created.NumberOfVertices < 2)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"createPolyline needs at least 2 usable points; only {created.NumberOfVertices} were added.");

      return new Dictionary<string, object?>
      {
        ["handle"] = CivilObjectUtils.GetHandle(created),
        ["vertexCount"] = created.NumberOfVertices,
        ["closed"] = created.Closed,
        ["color"] = created.Color.ToString(),
        ["layer"] = created.Layer,
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 提交后回读 —— 顶点数/闭合/图层对得上才算成功（P33 曾出现 0 顶点还报成功）。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("handle", out var h) ? h as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not Polyline actual)
        return MutationEvidence.Mark(dict, false, "polyline not found after commit (handle=" + (handle ?? "?") + ")");
      var vertexOk = actual.NumberOfVertices == pointsNode.Count;
      var closedOk = actual.Closed == closed;
      var layerOk = string.IsNullOrWhiteSpace(layerName) || string.Equals(actual.Layer, layerName, StringComparison.OrdinalIgnoreCase);
      var ok = vertexOk && closedOk && layerOk;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : $"vertexOk={vertexOk} (expected {pointsNode.Count}, actual {actual.NumberOfVertices}), closedOk={closedOk}, layerOk={layerOk}",
        new Dictionary<string, object?>
        {
          ["actualVertexCount"] = actual.NumberOfVertices,
          ["actualClosed"] = actual.Closed,
          ["actualLayer"] = actual.Layer,
        });
    });
  }

  public static Task<object?> CreateTextAsync(JsonObject? parameters)
  {
    var text = PluginRuntime.GetRequiredString(parameters, "text");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0d;
    var height = PluginRuntime.GetOptionalDouble(parameters, "height") ?? 2.5d;
    var rotation = PluginRuntime.GetOptionalDouble(parameters, "rotation") ?? 0d;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");

    var createdHandle = "";

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      using var dbText = new DBText
      {
        TextString = text,
        Position = new Point3d(x, y, z),
        Height = height,
        Rotation = rotation,
      };

      if (!string.IsNullOrWhiteSpace(layerName))
      {
        var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
        dbText.LayerId = layerId;
      }

      var textId = modelSpace.AppendEntity(dbText);
      transaction.AddNewlyCreatedDBObject(dbText, true);

      var created = CivilObjectUtils.GetRequiredObject<DBText>(transaction, textId, OpenMode.ForRead);

      createdHandle = CivilObjectUtils.GetHandle(created);

      return new Dictionary<string, object?>
      {
        ["handle"] = createdHandle,
        ["text"] = created.TextString,
        ["x"] = created.Position.X,
        ["y"] = created.Position.Y,
        ["z"] = created.Position.Z,
        ["height"] = created.Height,
        ["rotation"] = created.Rotation,
        ["layer"] = created.Layer,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, createdHandle, out var ent) || ent is not DBText read)
        return MutationEvidence.Mark(dict, false, "text entity missing after commit");
      var problems = new List<string>();
      if (!string.Equals(read.TextString, text, StringComparison.Ordinal)) problems.Add("text='" + read.TextString + "'");
      if (!MutationEvidence.Near(read.Height, height)) problems.Add("height=" + read.Height);
      if (!MutationEvidence.NearPoint(read.Position, new Point3d(x, y, z), 1e-4)) problems.Add("position=" + read.Position);
      if (!MutationEvidence.Near(read.Rotation, rotation)) problems.Add("rotation=" + read.Rotation);
      var ok = problems.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "read back differs: " + string.Join(", ", problems),
        new Dictionary<string, object?>
        {
          ["actualText"] = read.TextString,
          ["actualHeight"] = read.Height,
          ["actualPosition"] = new[] { read.Position.X, read.Position.Y, read.Position.Z },
          ["actualRotation"] = read.Rotation,
        });
    });
  }

  public static Task<object?> Create3dPolylineAsync(JsonObject? parameters)
  {
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (pointsNode == null || pointsNode.Count < 2)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "create3dPolyline requires at least two points.");
    }

    var closed = PluginRuntime.GetOptionalInt(parameters, "closed") == 1;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var pointCollection = new Point3dCollection();
      for (var index = 0; index < pointsNode.Count; index++)
      {
        if (pointsNode[index] is not JsonObject point)
        {
          continue;
        }

        var x = point["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing x.");
        var y = point["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing y.");
        var z = point["z"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing z.");
        pointCollection.Add(new Point3d(x, y, z));
      }

      if (pointCollection.Count < 2)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "create3dPolyline requires at least two valid points.");
      }

      using var polyline3d = new Polyline3d(Poly3dType.SimplePoly, pointCollection, closed);

      if (!string.IsNullOrWhiteSpace(layerName))
      {
        var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
        polyline3d.LayerId = layerId;
      }

      var polylineId = modelSpace.AppendEntity(polyline3d);
      transaction.AddNewlyCreatedDBObject(polyline3d, true);

      var created = CivilObjectUtils.GetRequiredObject<Polyline3d>(transaction, polylineId, OpenMode.ForRead);
      var vertexCount = 0;
      foreach (ObjectId vertexId in created)
      {
        _ = vertexId;
        vertexCount++;
      }

      return new Dictionary<string, object?>
      {
        ["handle"] = CivilObjectUtils.GetHandle(created),
        ["vertexCount"] = vertexCount,
        ["closed"] = created.Closed,
        ["layer"] = created.Layer,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not Polyline3d actual)
        return MutationEvidence.Mark(dict, false, "polyline not found after commit (handle=" + (handle ?? "?") + ")");
      var expected = new List<Point3d>();
      for (var i = 0; i < pointsNode.Count; i++)
      {
        if (pointsNode[i] is not JsonObject p) continue;
        expected.Add(new Point3d(p["x"]?.GetValue<double>() ?? 0, p["y"]?.GetValue<double>() ?? 0, p["z"]?.GetValue<double>() ?? 0));
      }
      var got = new List<Point3d>();
      foreach (ObjectId vid in actual)
      {
        if (vtx.GetObject(vid, OpenMode.ForRead) is PolylineVertex3d pv) got.Add(pv.Position);
      }
      var countOk = got.Count == expected.Count;
      var pointsOk = countOk;
      if (pointsOk)
      {
        for (var i = 0; i < expected.Count; i++)
        {
          if (!MutationEvidence.NearPoint(got[i], expected[i], MutationEvidence.PointTol)) { pointsOk = false; break; }
        }
      }
      var closedOk = actual.Closed == closed;
      var layerOk = string.IsNullOrWhiteSpace(layerName) || string.Equals(actual.Layer, layerName, StringComparison.OrdinalIgnoreCase);
      var ok = countOk && pointsOk && closedOk && layerOk;
      return MutationEvidence.Mark(dict, ok, ok ? null : $"verts={got.Count}/{expected.Count} pointsOk={pointsOk} closedOk={closedOk} layerOk={layerOk} actualLayer={actual.Layer}",
        new Dictionary<string, object?>
        {
          ["actualVertexCount"] = got.Count,
          ["actualClosed"] = actual.Closed,
          ["actualLayer"] = actual.Layer,
        });
    });
  }

  public static Task<object?> CreateLineSegmentAsync(JsonObject? parameters)
  {
    var startX = PluginRuntime.GetRequiredDouble(parameters, "startX");
    var startY = PluginRuntime.GetRequiredDouble(parameters, "startY");
    var startZ = PluginRuntime.GetOptionalDouble(parameters, "startZ") ?? 0d;
    var endX = PluginRuntime.GetRequiredDouble(parameters, "endX");
    var endY = PluginRuntime.GetRequiredDouble(parameters, "endY");
    var endZ = PluginRuntime.GetOptionalDouble(parameters, "endZ") ?? 0d;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      using var line = new Line(new Point3d(startX, startY, startZ), new Point3d(endX, endY, endZ));

      if (!string.IsNullOrWhiteSpace(layerName))
      {
        var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
        line.LayerId = layerId;
      }

      var lineId = modelSpace.AppendEntity(line);
      transaction.AddNewlyCreatedDBObject(line, true);

      var created = CivilObjectUtils.GetRequiredObject<Line>(transaction, lineId, OpenMode.ForRead);

      return new Dictionary<string, object?>
      {
        ["lineId"] = CivilObjectUtils.GetHandle(created),
        ["startX"] = created.StartPoint.X,
        ["startY"] = created.StartPoint.Y,
        ["startZ"] = created.StartPoint.Z,
        ["endX"] = created.EndPoint.X,
        ["endY"] = created.EndPoint.Y,
        ["endZ"] = created.EndPoint.Z,
        ["length"] = created.Length,
        ["layer"] = created.Layer,
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 提交后回读 —— 线段的两端点/图层对得上才算成功。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("lineId", out var h) ? h as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not Line actual)
        return MutationEvidence.Mark(dict, false, "line not found after commit (handle=" + (handle ?? "?") + ")");
      var startOk = MutationEvidence.NearPoint(actual.StartPoint, new Point3d(startX, startY, startZ), MutationEvidence.PointTol);
      var endOk = MutationEvidence.NearPoint(actual.EndPoint, new Point3d(endX, endY, endZ), MutationEvidence.PointTol);
      var layerOk = string.IsNullOrWhiteSpace(layerName) || string.Equals(actual.Layer, layerName, StringComparison.OrdinalIgnoreCase);
      var ok = startOk && endOk && layerOk;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : $"startOk={startOk}, endOk={endOk}, layerOk={layerOk}, actualLayer={actual.Layer}",
        new Dictionary<string, object?>
        {
          ["actualStart"] = new[] { actual.StartPoint.X, actual.StartPoint.Y, actual.StartPoint.Z },
          ["actualEnd"] = new[] { actual.EndPoint.X, actual.EndPoint.Y, actual.EndPoint.Z },
          ["actualLayer"] = actual.Layer,
        });
    });
  }

  public static Task<object?> CreateMTextAsync(JsonObject? parameters)
  {
    var text = PluginRuntime.GetRequiredString(parameters, "text");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0d;
    var width = PluginRuntime.GetOptionalDouble(parameters, "width") ?? 0d;
    var textHeight = PluginRuntime.GetOptionalDouble(parameters, "textHeight") ?? 2.5d;
    var rotation = PluginRuntime.GetOptionalDouble(parameters, "rotation") ?? 0d;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");

    var createdHandle = "";

    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      using var mtext = new MText
      {
        Contents = text,
        Location = new Point3d(x, y, z),
        TextHeight = textHeight,
        Rotation = rotation,
      };

      if (width > 0)
      {
        mtext.Width = width;
      }

      if (!string.IsNullOrWhiteSpace(layerName))
      {
        var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
        mtext.LayerId = layerId;
      }

      var mtextId = modelSpace.AppendEntity(mtext);
      transaction.AddNewlyCreatedDBObject(mtext, true);

      var created = CivilObjectUtils.GetRequiredObject<MText>(transaction, mtextId, OpenMode.ForRead);

      createdHandle = CivilObjectUtils.GetHandle(created);

      return new Dictionary<string, object?>
      {
        ["handle"] = createdHandle,
        ["text"] = created.Contents,
        ["x"] = created.Location.X,
        ["y"] = created.Location.Y,
        ["z"] = created.Location.Z,
        ["textHeight"] = created.TextHeight,
        ["rotation"] = created.Rotation,
        ["width"] = created.Width,
        ["layer"] = created.Layer,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, createdHandle, out var ent) || ent is not MText read)
        return MutationEvidence.Mark(dict, false, "mtext entity missing after commit");
      var problems = new List<string>();
      if (!string.Equals(read.Contents, text, StringComparison.Ordinal)) problems.Add("contents='" + read.Contents + "'");
      if (!MutationEvidence.Near(read.TextHeight, textHeight)) problems.Add("textHeight=" + read.TextHeight);
      if (!MutationEvidence.NearPoint(read.Location, new Point3d(x, y, z), 1e-4)) problems.Add("location=" + read.Location);
      if (width > 0 && !MutationEvidence.Near(read.Width, width, 1e-3)) problems.Add("width=" + read.Width);
      var ok = problems.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "read back differs: " + string.Join(", ", problems),
        new Dictionary<string, object?>
        {
          ["actualText"] = read.Contents,
          ["actualTextHeight"] = read.TextHeight,
          ["actualLocation"] = new[] { read.Location.X, read.Location.Y, read.Location.Z },
          ["actualWidth"] = read.Width,
        });
    });
  }

    // 2026-11-09: the 9-branch if/else chain moved to EntityReaders.cs (registry + reflection
  // fallback + common properties). This stays as the dispatcher-visible entry point.
  public static Task<object?> GetEntityInfoAsync(JsonObject? parameters) =>
    EntityInfoCommands.GetEntityInfoAsync(parameters);

  /// <summary>
  /// 读取块引用信息:块名、属性(Attribute)、块定义内文字
  /// </summary>
  public static Task<object?> GetBlockInfoAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var br = transaction.GetObject(id, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.BlockReference;
      if (br == null) return new Dictionary<string, object?> { ["error"] = "not a block reference" };

      var info = new Dictionary<string, object?>
      {
        ["handle"] = handle,
        ["type"] = br.GetRXClass().Name,
        ["layer"] = br.Layer,
        ["color"] = br.Color.ToString(),
        ["blockName"] = br.Name,
      };

      // 属性 (ATTRIB)
      var atts = new List<Dictionary<string, object?>>();
      foreach (ObjectId attId in br.AttributeCollection)
      {
        var att = transaction.GetObject(attId, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.AttributeReference;
        if (att == null) continue;
        atts.Add(new Dictionary<string, object?>
        {
          ["tag"] = att.Tag,
          ["text"] = att.TextString,
        });
      }
      info["attributes"] = atts;

      // 块定义内的文字 (TEXT/MTEXT)
      var defTexts = new List<string>();
      var btr = transaction.GetObject(br.BlockTableRecord, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.BlockTableRecord;
      if (btr != null)
      {
        foreach (ObjectId eid in btr)
        {
          var e = transaction.GetObject(eid, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.Entity;
          if (e == null) continue;
          if (e is Autodesk.AutoCAD.DatabaseServices.DBText dt) defTexts.Add(dt.TextString);
          else if (e is Autodesk.AutoCAD.DatabaseServices.MText mt) defTexts.Add(mt.Contents);
        }
      }
      info["blockTexts"] = defTexts;

      return info;
    });
  }

  public static Task<object?> SetEntityColorAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var colorIndex = PluginRuntime.GetRequiredInt(parameters, "color");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = transaction.GetObject(id, OpenMode.ForWrite) as Autodesk.AutoCAD.DatabaseServices.Entity;
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found" };
      ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)colorIndex);
      return new Dictionary<string, object?> { ["handle"] = handle, ["color"] = colorIndex };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent == null)
        return MutationEvidence.Mark(dict, false, "entity missing after commit");
      var actual = (int)ent.ColorIndex;
      var ok = actual == colorIndex;
      return MutationEvidence.Mark(dict, ok, ok ? null : "color index is " + actual + ", expected " + colorIndex,
        new Dictionary<string, object?> { ["actualColor"] = actual });
    });
  }

  public static Task<object?> MirrorEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var matrix = Matrix3d.Identity;
    Point3d[] probes = Array.Empty<Point3d>();
    var mirroredHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      // 2026-11-04（真机抓到，行 682）: 句柄能解析、但对象已被擦除 -> GetObject 抛 eWasErased，
      // 原来一路冒到顶层变成 unhandled failure（INTERNAL_ERROR）。读一个已经不在的图元应该是
      // 「找不到」，并且明确告诉调用方它是被擦除的。
      Autodesk.AutoCAD.DatabaseServices.Entity? ent = null;
      try { ent = transaction.GetObject(id, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.Entity; }
      catch (Autodesk.AutoCAD.Runtime.Exception ex) when (CivilObjectUtils.IsErasedException(ex))
      {
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle, ["erased"] = true };
      }
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found" };

      MutationEvidence.TryGetProbePoints(ent, out probes);
      var ext = ent.GeometricExtents;
      var midX = (ext.MinPoint.X + ext.MaxPoint.X) / 2.0;
      var mirrorPt1 = new Autodesk.AutoCAD.Geometry.Point3d(midX, ext.MinPoint.Y, 0);
      var mirrorPt2 = new Autodesk.AutoCAD.Geometry.Point3d(midX, ext.MaxPoint.Y, 0);
      var mirrorLine = new Autodesk.AutoCAD.Geometry.Line3d(mirrorPt1, mirrorPt2);
      matrix = Autodesk.AutoCAD.Geometry.Matrix3d.Mirroring(mirrorLine);

      var mirroredEnt = ent.GetTransformedCopy(matrix);
      if (mirroredEnt == null) return new Dictionary<string, object?> { ["error"] = "mirror failed" };

      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.BlockTable;
      if (bt == null) return new Dictionary<string, object?> { ["error"] = "no block table" };
      var ms = transaction.GetObject(bt[Autodesk.AutoCAD.DatabaseServices.BlockTableRecord.ModelSpace], OpenMode.ForWrite) as Autodesk.AutoCAD.DatabaseServices.BlockTableRecord;
      if (ms == null) return new Dictionary<string, object?> { ["error"] = "no model space" };

      ms.AppendEntity(mirroredEnt);
      transaction.AddNewlyCreatedDBObject(mirroredEnt, true);
      mirroredHandle = mirroredEnt.Handle.ToString();

      return new Dictionary<string, object?>
      {
        ["sourceHandle"] = handle,
        ["mirroredHandle"] = mirroredHandle,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, mirroredHandle, matrix, probes);
    });
  }

  public static Task<object?> ExecuteCommandAsync(JsonObject? parameters)
  {
    var command = PluginRuntime.GetRequiredString(parameters, "command");
    // 2026-12-05: a LISP expression is not a CAD command; editor.Command throws eInvalidInput.
    if (command.TrimStart().StartsWith("("))
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["command"] = command,
        ["error"] = "This looks like a LISP expression. executeCommand runs CAD commands; use runLisp for LISP.",
        ["status"] = "Blocked",
      });
    // 交互式命令白名单拦截:这些命令需要用户输入,直接执行会挂起串行队列
    var interactive = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
      "BOX", "PLINE", "LINE", "CIRCLE", "ARC", "RECTANG", "POLYGON", "ELLIPSE",
      "SPLINE", "DONUT", "POINT", "HATCH", "BHATCH", "TEXT", "MTEXT", "DDEDIT",
      "DIM", "DIMLINEAR", "DIMALIGNED", "DIMRADIUS", "DIMDIAMETER", "DIMANGULAR",
      "DIMORDINATE", "DIMCONTINUE", "DIMBASELINE", "MLEADER", "LEADER", "QLEADER",
      "BLOCK", "INSERT", "WBLOCK", "XATTACH", "XREF", "LAYER", "LAYOFF", "LAYFRZ",
      "LAYLCK", "LAYULK", "LAYISO", "LAYMCH", "TRIM", "EXTEND", "FILLET", "CHAMFER",
      "BREAK", "JOIN", "EXPLODE", "OFFSET", "STRETCH", "ARRAY", "ARRAYCLASSIC",
      "ALIGN", "SCALE", "ROTATE", "MOVE", "COPY", "MIRROR", "ERASE", "EXTRUDE",
      "REVOLVE", "LOFT", "SWEEP", "UNION", "SUBTRACT", "INTERSECT", "SLICE",
      "SECTION", "SECTIONPLANE", "3DMOVE", "3DROTATE", "3DMIRROR", "3DARRAY",
      "CONVTOSURFACE", "CONVTOSOLID", "RENDER", "MATERIALATTACH", "3D", "BOX",
      // 2026-08-12 C3 补全: 会话/文件/系统级命令——QUIT/CLOSE 弹保存框挂起, SAVEAS/SAVE 副作用大, SETVAR 可改系统变量, UNDO/REDO 影响历史
      "QUIT", "EXIT", "END", "CLOSE", "SAVE", "SAVEAS", "SAVEALL", "WSAVE", "SETVAR", "FILEDIA",
      "PURGE", "AUDIT", "RECOVER", "RECOVERALL", "PLOT", "PRINT", "PAGESETUP", "EXPORT", "IMPORT",
      "_QUIT", "_CLOSE", "_SAVE", "_SAVEAS"
    };
    // 提取命令名(去掉前缀 _ 和 .)
    var cmdName = command.Trim();
    if (cmdName.StartsWith("_") || cmdName.StartsWith(".") || cmdName.StartsWith("-")) cmdName = cmdName.Substring(1);
    // 去掉参数部分(取第一个空格前)
    var spaceIdx = cmdName.IndexOf(' ');
    if (spaceIdx > 0) cmdName = cmdName.Substring(0, spaceIdx);

    if (interactive.Contains(cmdName))
    {
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["command"] = command,
        ["error"] = Loc.Tk("error.interactiveBlocked2", ("cmd", cmdName)),
        ["status"] = "Blocked",
      });
    }

    // 2026-08-07 修复: 原 WriteAsync + ed.Command = 后台线程持文档锁再要锁 = 永久死锁。改用命令上下文执行(安全通道)
    return CivilExecution.ExecuteInCommandContextAsync(async () =>
    {
      var docPtr = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
      if (docPtr == null) return (object?)new Dictionary<string, object?> { ["error"] = "no active document" };

      var ed = docPtr.Editor;
      var originalCmdEcho = (short)Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("CMDECHO");
      try
      {
        Autodesk.AutoCAD.ApplicationServices.Application.SetSystemVariable("CMDECHO", 0);
        ed.Command(command);
        return (object?)new Dictionary<string, object?>
        {
          ["command"] = command,
          ["status"] = "OK",
        };
      }
      catch (System.Exception ex)
      {
        return (object?)new Dictionary<string, object?>
        {
          ["command"] = command,
          ["error"] = ex.Message,
          ["status"] = "Error",
        };
      }
      finally
      {
        Autodesk.AutoCAD.ApplicationServices.Application.SetSystemVariable("CMDECHO", originalCmdEcho);
      }
    });
  }

      public static Task<object?> RunLispAsync(JsonObject? parameters)
  {
    var lisp = PluginRuntime.GetRequiredString(parameters, "lisp");
    // 2026-12-05: the old implementation called SendStringToExecute inside
    // ExecuteInCommandContextAsync. It returned status=queued but the string was
    // never executed (verified with a LISP that writes a file: file never appeared).
    // SendStringToExecute must run on the idle loop, outside that context.
    if (lisp.Length > 4000)
    {
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["error"] = $"LISP expression is {lisp.Length} characters; the limit is 4000. Put the body in a .lsp file and call runLisp with (load \"C:/path/file.lsp\").",
        ["status"] = "Blocked",
      });
    }
    return CivilExecution.ExecuteOnIdleAsync(() =>
    {
      var doc = App.DocumentManager.MdiActiveDocument;
      if (doc == null)
        return (object?)new Dictionary<string, object?> { ["error"] = "no active document" };
      doc.SendStringToExecute("(" + lisp + ") ", true, false, false);
      return (object?)new Dictionary<string, object?>
      {
        ["lisp"] = lisp.Length > 120 ? lisp.Substring(0, 120) + "..." : lisp,
        ["status"] = "dispatched",
        ["note"] = "Dispatched on the AutoCAD idle loop. There is no return channel; verify the side effect (a file, a new entity, ...) before assuming success.",
      };
    });
  }


  // ========== 实体操作 ==========

  public static Task<object?> DeleteEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var h = new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber));
      var id = database.GetObjectId(false, h, 0);
      if (id.IsNull) return new Dictionary<string, object?> { ["error"] = "not found" };
      Entity? ent;
      try
      {
        ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
      }
      catch (Autodesk.AutoCAD.Runtime.Exception aex) when (aex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.WasErased)
      {
        // 2026-12-12 P1 真机：已擦除的 handle 会让 GetObject 抛 eWasErased，
        // 旧实现直接砸成 INTERNAL_ERROR —— 用户看到「插件崩了」其实只是「已经不在了」。
        return new Dictionary<string, object?> { ["error"] = "not found", ["alreadyErased"] = true };
      }
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found" };
      ent.Erase(true);
      return new Dictionary<string, object?> { ["deleted"] = handle };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 删除后回读 —— handle 真的解析不到才算删成功。
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;   // 本来就找不到，不需要验证
      var gone = MutationEvidence.IsGone(database, vtx, handle);
      return MutationEvidence.Mark(dict, gone, gone ? null : "entity still resolvable after commit",
        new Dictionary<string, object?> { ["actualGone"] = gone });
    });
  }

  public static Task<object?> MoveEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var dx = PluginRuntime.GetRequiredDouble(parameters, "dx");
    var dy = PluginRuntime.GetRequiredDouble(parameters, "dy");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var h = new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber));
      var id = database.GetObjectId(false, h, 0);
      if (id.IsNull) return new Dictionary<string, object?> { ["error"] = "not found" };
      var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found" };
      // 2026-12-12 P1: 记住位移前的外框最小点，提交后用它判断"真的移了 dx,dy"。
      var before = ent.GeometricExtents.MinPoint;
      ent.TransformBy(Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(new Vector3d(dx, dy, 0)));
      return new Dictionary<string, object?> { ["moved"] = handle, ["dx"] = dx, ["dy"] = dy, ["beforeMin"] = new[] { before.X, before.Y, before.Z } };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 提交后回读外框 —— 位移量对得上才算成功。
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent == null)
        return MutationEvidence.Mark(dict, false, "entity missing after commit");
      double[]? beforeArr = null;
      if (dict.TryGetValue("beforeMin", out var bv) && bv is double[] ba) beforeArr = ba;
      if (beforeArr == null || beforeArr.Length < 2)
        return MutationEvidence.Mark(dict, false, "beforeMin missing (cannot verify)");
      Point3d after;
      try { after = ent.GeometricExtents.MinPoint; }
      catch (System.Exception vex) { return MutationEvidence.Mark(dict, false, "extents unavailable: " + vex.GetType().Name); }
      var expect = new Point3d(beforeArr[0] + dx, beforeArr[1] + dy, beforeArr[2]);
      var ok = MutationEvidence.NearPoint(after, expect, 1e-4);
      return MutationEvidence.Mark(dict, ok,
        ok ? null : $"expected min {expect}, actual {after}",
        new Dictionary<string, object?>
        {
          ["actualMinAfter"] = new[] { after.X, after.Y, after.Z },
          ["actualDeltaX"] = after.X - beforeArr[0],
          ["actualDeltaY"] = after.Y - beforeArr[1],
        });
    });
  }

  // ===== 2026-08-08: 批量 2D 编辑(handles 数组一次处理 N 个,减少轮次) =====
  public static Task<object?> CopyEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var dx = PluginRuntime.GetOptionalDouble(parameters, "dx") ?? 0;
    var dy = PluginRuntime.GetOptionalDouble(parameters, "dy") ?? 0;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      var created = new List<Dictionary<string, object?>>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForRead) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          var srcMin = ent.GeometricExtents.MinPoint;
          var copy = (Entity)ent.Clone();
          copy.TransformBy(Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(new Autodesk.AutoCAD.Geometry.Vector3d(dx, dy, 0)));
          var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
          var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForWrite) as BlockTableRecord;
          var copyId = ms!.AppendEntity(copy);
          transaction.AddNewlyCreatedDBObject(copy, true);
          created.Add(new Dictionary<string, object?>
          {
            ["handle"] = copyId.Handle.ToString(),
            ["fromHandle"] = handle,
            ["fromMin"] = new[] { srcMin.X, srcMin.Y, srcMin.Z },
          });
          ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["created"] = created };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 副本必须存在，且外框相对原图元位移了 (dx,dy)。
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.TryGetValue("created", out var cv) && cv is List<Dictionary<string, object?>> createdList)
      {
        var mismatched = new List<string>();
        var checkedCount = 0;
        foreach (var c in createdList)
        {
          var ch = c["handle"] as string;
          if (!MutationEvidence.TryResolve(database, vtx, ch, out var ent) || ent == null) { mismatched.Add((ch ?? "?") + "(missing)"); continue; }
          Point3d after;
          try { after = ent.GeometricExtents.MinPoint; }
          catch { mismatched.Add((ch ?? "?") + "(noExtents)"); continue; }
          if (c["fromMin"] is double[] from)
          {
            checkedCount++;
            if (!MutationEvidence.NearPoint(after, new Point3d(from[0] + dx, from[1] + dy, from[2]), 1e-4)) mismatched.Add((ch ?? "?") + "(offset)");
          }
        }
        var verified = mismatched.Count == 0 && checkedCount == createdList.Count && createdList.Count > 0;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "created list missing (cannot verify)");
    });
  }

  public static Task<object?> MirrorEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      var unverifiable = new List<string>();
      var beforePts = new Dictionary<string, double[]>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          var ext = ent.GeometricExtents;
          var cx = (ext.MinPoint.X + ext.MaxPoint.X) / 2.0;
          // 2026-12-12 P1: 外框镜像后还是自己（包围盒中心不变），所以只能拿**曲线端点**做判据。
          if (ent is Curve c0)
          {
            var sp = c0.StartPoint; var ep = c0.EndPoint;
            beforePts[handle] = new[] { sp.X, sp.Y, sp.Z, ep.X, ep.Y, ep.Z, cx };
          }
          var mirrorMat = Autodesk.AutoCAD.Geometry.Matrix3d.Mirroring(new Autodesk.AutoCAD.Geometry.Line3d(
            new Autodesk.AutoCAD.Geometry.Point3d(cx, ext.MinPoint.Y, 0),
            new Autodesk.AutoCAD.Geometry.Point3d(cx, ext.MaxPoint.Y, 0)));
          ent.TransformBy(mirrorMat);
          ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["beforePts"] = beforePts };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.TryGetValue("beforePts", out var bp) && bp is Dictionary<string, double[]> before)
      {
        var mismatched = new List<string>();
        var checkedCount = 0;
        foreach (var kv in before)
        {
          if (!MutationEvidence.TryResolve(database, vtx, kv.Key, out var ent) || ent is not Curve c) { mismatched.Add(kv.Key + "(missing/non-curve)"); continue; }
          checkedCount++;
          var b = kv.Value;
          var cx = b[6];
          var expStart = new Point3d(2 * cx - b[0], b[1], b[2]);
          var expEnd = new Point3d(2 * cx - b[3], b[4], b[5]);
          var a = c.StartPoint; var d = c.EndPoint;
          // 镜像可能翻转方向 → 端点按集合比对。
          var direct = MutationEvidence.NearPoint(a, expStart, 1e-4) && MutationEvidence.NearPoint(d, expEnd, 1e-4);
          var swapped = MutationEvidence.NearPoint(a, expEnd, 1e-4) && MutationEvidence.NearPoint(d, expStart, 1e-4);
          if (!direct && !swapped) mismatched.Add(kv.Key);
        }
        var verified = mismatched.Count == 0 && checkedCount == before.Count;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "beforePts missing (cannot verify)");
    });
  }

  public static Task<object?> RotateEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var angleDeg = PluginRuntime.GetRequiredDouble(parameters, "angle");
    var cx = PluginRuntime.GetOptionalDouble(parameters, "cx") ?? 0;
    var cy = PluginRuntime.GetOptionalDouble(parameters, "cy") ?? 0;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      var beforePts = new Dictionary<string, double[]>();
      var rad = angleDeg * System.Math.PI / 180.0;
      var rotMat = Autodesk.AutoCAD.Geometry.Matrix3d.Rotation(rad, Autodesk.AutoCAD.Geometry.Vector3d.ZAxis, new Autodesk.AutoCAD.Geometry.Point3d(cx, cy, 0));
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          // 2026-12-12 P1: 旋转是刚体变换，曲线端点必须精确落到旋转后的位置。
          if (ent is Curve c0) { var sp = c0.StartPoint; var ep = c0.EndPoint; beforePts[handle] = new[] { sp.X, sp.Y, sp.Z, ep.X, ep.Y, ep.Z }; }
          ent.TransformBy(rotMat);
          ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["beforePts"] = beforePts };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.TryGetValue("beforePts", out var bp) && bp is Dictionary<string, double[]> before)
      {
        var rad = angleDeg * System.Math.PI / 180.0;
        var cos = System.Math.Cos(rad);
        var sin = System.Math.Sin(rad);
        Point3d Rot(double x, double y, double z) => new Point3d(cx + (x - cx) * cos - (y - cy) * sin, cy + (x - cx) * sin + (y - cy) * cos, z);
        var mismatched = new List<string>();
        var checkedCount = 0;
        foreach (var kv in before)
        {
          if (!MutationEvidence.TryResolve(database, vtx, kv.Key, out var ent) || ent is not Curve c) { mismatched.Add(kv.Key + "(missing/non-curve)"); continue; }
          checkedCount++;
          var b = kv.Value;
          var expStart = Rot(b[0], b[1], b[2]);
          var expEnd = Rot(b[3], b[4], b[5]);
          var a = c.StartPoint; var d = c.EndPoint;
          if (!MutationEvidence.NearPoint(a, expStart, 1e-4) || !MutationEvidence.NearPoint(d, expEnd, 1e-4)) mismatched.Add(kv.Key);
        }
        var verified = mismatched.Count == 0 && checkedCount == before.Count && checkedCount > 0;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "beforePts missing (cannot verify)");
    });
  }

  public static Task<object?> ScaleEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var factor = PluginRuntime.GetRequiredDouble(parameters, "factor");
    var cx = PluginRuntime.GetOptionalDouble(parameters, "cx") ?? 0;
    var cy = PluginRuntime.GetOptionalDouble(parameters, "cy") ?? 0;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      var beforeSizes = new Dictionary<string, double[]>();
      var scaleMat = Autodesk.AutoCAD.Geometry.Matrix3d.Scaling(factor, new Autodesk.AutoCAD.Geometry.Point3d(cx, cy, 0));
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          var eb = ent.GeometricExtents;
          beforeSizes[handle] = new[] { eb.MaxPoint.X - eb.MinPoint.X, eb.MaxPoint.Y - eb.MinPoint.Y };
          ent.TransformBy(scaleMat);
          ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["factor"] = factor, ["beforeSizes"] = beforeSizes };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 缩放后外框尺寸必须变成原来的 |factor| 倍。
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.TryGetValue("beforeSizes", out var bs) && bs is Dictionary<string, double[]> before)
      {
        var ratio = Math.Abs(factor);
        var mismatched = new List<string>();
        var checkedCount = 0;
        foreach (var kv in before)
        {
          if (!MutationEvidence.TryResolve(database, vtx, kv.Key, out var ent) || ent == null) { mismatched.Add(kv.Key + "(missing)"); continue; }
          Autodesk.AutoCAD.DatabaseServices.Extents3d ea;
          try { ea = ent.GeometricExtents; } catch { mismatched.Add(kv.Key + "(noExtents)"); continue; }
          checkedCount++;
          var w = ea.MaxPoint.X - ea.MinPoint.X;
          var h = ea.MaxPoint.Y - ea.MinPoint.Y;
          var wOk = kv.Value[0] <= 1e-9 ? Math.Abs(w) <= 1e-6 : MutationEvidence.Near(w, kv.Value[0] * ratio, 1e-3);
          var hOk = kv.Value[1] <= 1e-9 ? Math.Abs(h) <= 1e-6 : MutationEvidence.Near(h, kv.Value[1] * ratio, 1e-3);
          if (!wOk || !hOk) mismatched.Add(kv.Key);
        }
        var verified = mismatched.Count == 0 && checkedCount == before.Count;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "beforeSizes missing (cannot verify)");
    });
  }

  public static Task<object?> CopyEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var dx = PluginRuntime.GetOptionalDouble(parameters, "dx") ?? 0;
    var dy = PluginRuntime.GetOptionalDouble(parameters, "dy") ?? 0;
    var matrix = Matrix3d.Displacement(new Vector3d(dx, dy, 0));
    Point3d[] probes = Array.Empty<Point3d>();
    var copyHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = transaction.GetObject(id, OpenMode.ForRead) as Entity;
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      MutationEvidence.TryGetProbePoints(ent, out probes);
      var copy = ent.GetTransformedCopy(matrix);
      if (copy == null) return new Dictionary<string, object?> { ["error"] = "copy failed" };
      var bt = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
      var ms = (BlockTableRecord)transaction.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      ms.AppendEntity(copy);
      transaction.AddNewlyCreatedDBObject(copy, true);
      copyHandle = copy.Handle.ToString();
      return new Dictionary<string, object?> { ["source"] = handle, ["copy"] = copyHandle, ["dx"] = dx, ["dy"] = dy };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, copyHandle, matrix, probes);
    });
  }

  public static Task<object?> RotateEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var angleDeg = PluginRuntime.GetRequiredDouble(parameters, "angle");
    var cx = PluginRuntime.GetOptionalDouble(parameters, "cx") ?? 0;
    var cy = PluginRuntime.GetOptionalDouble(parameters, "cy") ?? 0;
    var center = new Point3d(cx, cy, 0);
    var matrix = Matrix3d.Rotation(angleDeg * Math.PI / 180.0, Vector3d.ZAxis, center);
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return new Dictionary<string, object?> { ["rotated"] = handle, ["angle"] = angleDeg, ["cx"] = cx, ["cy"] = cy };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  public static Task<object?> ScaleEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var factor = PluginRuntime.GetRequiredDouble(parameters, "factor");
    var cx = PluginRuntime.GetOptionalDouble(parameters, "cx") ?? 0;
    var cy = PluginRuntime.GetOptionalDouble(parameters, "cy") ?? 0;
    var center = new Point3d(cx, cy, 0);
    var matrix = Matrix3d.Scaling(factor, center);
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
      if (ent == null) return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return new Dictionary<string, object?> { ["scaled"] = handle, ["factor"] = factor, ["cx"] = cx, ["cy"] = cy };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  // ========== 选择 ==========

  public static Task<object?> GetLayersAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      var layers = new List<Dictionary<string, object?>>();
      foreach (ObjectId id in lt)
      {
        var lr = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
        // 2026-12-28 P1: layer definition fields (dependency / layer-baseline audits need them)
        string linetype = "";
        try
        {
          if (!lr.LinetypeObjectId.IsNull)
          {
            var ltr = transaction.GetObject(lr.LinetypeObjectId, OpenMode.ForRead) as LinetypeTableRecord;
            linetype = ltr?.Name ?? "";
          }
        }
        catch { /* unusual linetype record: report empty rather than fail the list */ }
        int transparencyPct = 0;
        try { transparencyPct = (int)Math.Round((255 - lr.Transparency.Alpha) * 100.0 / 255.0); }
        catch { /* transparency unreadable: keep 0 */ }
        string description = "";
        bool plottable = true;
        try { description = lr.Description ?? ""; } catch { /* description unreadable */ }
        try { plottable = lr.IsPlottable; } catch { /* plot flag unreadable */ }
        layers.Add(new Dictionary<string, object?>
        {
          ["name"] = lr.Name,
          ["color"] = lr.Color.ToString(),
          ["linetype"] = linetype,
          ["lineweight"] = (int)lr.LineWeight,
          ["transparency"] = transparencyPct,
          ["plot"] = plottable,
          ["description"] = description,
          ["isOff"] = lr.IsOff,
          ["isFrozen"] = lr.IsFrozen,
          ["isLocked"] = lr.IsLocked,
        });
      }
      return new Dictionary<string, object?> { ["count"] = layers.Count, ["layers"] = layers };
    });
  }


  public static Task<object?> CreateLayerAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var colorIndex = PluginRuntime.GetOptionalInt(parameters, "color") ?? 7;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (lt.Has(name))
        return new Dictionary<string, object?> { ["name"] = name, ["alreadyExists"] = true };
      lt.UpgradeOpen();
      var lr = new LayerTableRecord
      {
        Name = name,
        Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)colorIndex),
      };
      lt.Add(lr);
      transaction.AddNewlyCreatedDBObject(lr, true);
      return new Dictionary<string, object?> { ["name"] = name, ["color"] = colorIndex, ["created"] = true };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var lt = vtx.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
      var rec = lt != null && lt.Has(name) ? vtx.GetObject(lt[name], OpenMode.ForRead) as LayerTableRecord : null;
      if (rec == null) return MutationEvidence.Mark(dict, false, "layer '" + name + "' not found after commit");
      var actualColor = rec.Color.ColorIndex;
      var ok = actualColor == colorIndex;
      return MutationEvidence.Mark(dict, ok, ok ? null : $"layer '{name}' color is {actualColor}, expected {colorIndex}",
        new Dictionary<string, object?> { ["actualColorIndex"] = actualColor });
    });
  }

  // ===== 2026-08-12 P0: 图层属性写（基础 CAD 缺口补齐） =====
  public static Task<object?> SetLayerColorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layer");
    var colorIndex = PluginRuntime.GetRequiredInt(parameters, "color");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)colorIndex);
      return new Dictionary<string, object?> { ["layer"] = name, ["color"] = colorIndex };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, name, r => r.Color.ColorIndex == colorIndex, $"colorIndex={colorIndex}",
      new Dictionary<string, object?> { ["actualColorIndex"] = colorIndex }));
  }

  public static Task<object?> SetLayerLinetypeAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layer");
    var linetype = PluginRuntime.GetRequiredString(parameters, "linetype");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      var linetypeId = LookupUtils.GetLinetypeId(database, transaction, linetype);
      if (linetypeId.IsNull) return new Dictionary<string, object?> { ["error"] = "linetype not found: " + linetype };
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.LinetypeObjectId = linetypeId;
      return new Dictionary<string, object?> { ["layer"] = name, ["linetype"] = linetype };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      var lt2 = (LayerTable)vtx.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt2.Has(name)) return MutationEvidence.Mark(dict, false, "layer vanished after commit");
      var lr2 = (LayerTableRecord)vtx.GetObject(lt2[name], OpenMode.ForRead);
      var actual = "";
      try { actual = ((LinetypeTableRecord)vtx.GetObject(lr2.LinetypeObjectId, OpenMode.ForRead)).Name; } catch { /* optional linetype-name probe; missing name reported as null */ }
      var ok = string.Equals(actual, linetype, StringComparison.OrdinalIgnoreCase);
      return MutationEvidence.Mark(dict, ok, ok ? null : "layer linetype is '" + actual + "', expected '" + linetype + "'",
        new Dictionary<string, object?> { ["actualLinetype"] = actual });
    });
  }

  public static Task<object?> SetLayerLineweightAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layer");
    var lw = PluginRuntime.GetRequiredInt(parameters, "lineweight");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.LineWeight = (LineWeight)lw;
      return new Dictionary<string, object?> { ["layer"] = name, ["lineweight"] = lw };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, name, r => (int)r.LineWeight == lw, $"lineweight={lw}",
      new Dictionary<string, object?> { ["actualLineweight"] = lw }));
  }

  public static Task<object?> SetLayerTransparencyAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layer");
    // 0-100 百分比: 0=不透明, 100=全透明 → alpha 255-0
    var pct = PluginRuntime.GetRequiredInt(parameters, "transparency");
    var alpha = (byte)(255 - Math.Clamp(pct, 0, 100) * 255 / 100);
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.Transparency = new Autodesk.AutoCAD.Colors.Transparency(alpha);
      return new Dictionary<string, object?> { ["layer"] = name, ["transparency"] = pct };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, name, r => Math.Abs(r.Transparency.Alpha - alpha) <= 1, $"transparency={pct}%",
      new Dictionary<string, object?> { ["actualAlpha"] = (int)alpha }));
  }

  public static Task<object?> RenameLayerAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var newName = PluginRuntime.GetRequiredString(parameters, "newName");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      if (lt.Has(newName)) return new Dictionary<string, object?> { ["error"] = "target layer already exists: " + newName };
      lt.UpgradeOpen();
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.Name = newName;
      return new Dictionary<string, object?> { ["oldName"] = name, ["newName"] = newName, ["renamed"] = true };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      var lt = vtx.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
      var oldGone = lt != null && !lt.Has(name);
      var newExists = lt != null && lt.Has(newName);
      var ok = oldGone && newExists;
      return MutationEvidence.Mark(dict, ok, ok ? null : $"oldGone={oldGone}, newExists={newExists}",
        new Dictionary<string, object?> { ["actualOldExists"] = !oldGone, ["actualNewExists"] = newExists });
    });
  }

  public static Task<object?> DeleteLayerAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!lt.Has(name)) return new Dictionary<string, object?> { ["error"] = "layer not found: " + name };
      // 保护：0 层和 Defpoints 不可删
      if (name.Equals("0", StringComparison.OrdinalIgnoreCase) || name.Equals("Defpoints", StringComparison.OrdinalIgnoreCase))
        return new Dictionary<string, object?> { ["error"] = "layer protected: " + name };
      // 2026-08-12 修复: 删除前检查图层是否被实体引用（非空图层直接 Erase 会产生脏状态——图层记录没了但实体还挂着）
      var usedCount = 0;
      var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
      foreach (ObjectId btrId in blockTable)
      {
        var btr = (BlockTableRecord)transaction.GetObject(btrId, OpenMode.ForRead);
        foreach (ObjectId entId in btr)
        {
          var ent = transaction.GetObject(entId, OpenMode.ForRead) as Entity;
          if (ent != null && string.Equals(ent.Layer, name, StringComparison.OrdinalIgnoreCase))
            usedCount++;
        }
      }
      if (usedCount > 0)
        return new Dictionary<string, object?> { ["error"] = "layer not empty: " + usedCount + " entities reference it, move them first (setEntityLayer)", ["name"] = name, ["usedCount"] = usedCount };
      lt.UpgradeOpen();
      var lr = (LayerTableRecord)transaction.GetObject(lt[name], OpenMode.ForWrite);
      lr.Erase();
      return new Dictionary<string, object?> { ["deleted"] = true, ["name"] = name };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      var lt = vtx.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
      var gone = lt != null && !lt.Has(name);
      return MutationEvidence.Mark(dict, gone, gone ? null : "layer '" + name + "' still present after commit",
        new Dictionary<string, object?> { ["actualLayerExists"] = !gone });
    });
  }

  // ========== Phase 1: 编辑操作 ==========

  public static Task<object?> OffsetEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var distance = PluginRuntime.GetRequiredDouble(parameters, "distance");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var curve = CivilObjectUtils.GetRequiredObject<Curve>(transaction, id, OpenMode.ForRead);
      var offsets = curve.GetOffsetCurves(distance);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var newHandles = new List<string>();
      foreach (object? o in offsets)
      {
        if (o is not Entity ent) continue;
        if (!string.IsNullOrWhiteSpace(layerName))
        {
          var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
          ent.LayerId = layerId;
        }
        var newId = modelSpace.AppendEntity(ent);
        transaction.AddNewlyCreatedDBObject(ent, true);
        var created = CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead);
        newHandles.Add(CivilObjectUtils.GetHandle(created));
      }
      return (object?)new Dictionary<string, object?> { ["offset"] = handle, ["distance"] = distance, ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 偏移结果必须在，且与原曲线距离 ≈ |distance|。
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var origEnt) || origEnt is not Curve orig)
        return MutationEvidence.Mark(dict, false, "source curve not resolvable after commit");
      if (dict.TryGetValue("createdHandles", out var chv) && chv is List<string> created && created.Count > 0)
      {
        var expected = Math.Abs(distance);
        var mismatched = new List<string>();
        var distances = new List<double>();
        var checkedCount = 0;
        foreach (var nh in created)
        {
          if (!MutationEvidence.TryResolve(database, vtx, nh, out var ne) || ne is not Curve nc) { mismatched.Add(nh + "(missing)"); continue; }
          checkedCount++;
          try
          {
            var closest = orig.GetClosestPointTo(nc.StartPoint, false);
            var d = closest.DistanceTo(nc.StartPoint);
            distances.Add(d);
            if (!MutationEvidence.Near(d, expected, 1e-3)) mismatched.Add(nh + "(d=" + d.ToString("F4") + ")");
          }
          catch { mismatched.Add(nh + "(measure failed)"); }
        }
        var verified = mismatched.Count == 0 && checkedCount == created.Count;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualDistances"] = distances, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "no offset curve was created");
    });
  }

  public static Task<object?> BreakEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
        double lengthBefore = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var curve = CivilObjectUtils.GetRequiredObject<Curve>(transaction, id, OpenMode.ForRead);
      var breakPoint = new Point3d(x, y, curve.StartPoint.Z);
      lengthBefore = MutationEvidence.CurveLength(curve);
      var split = curve.GetSplitCurves(new Point3dCollection { breakPoint });
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var newHandles = new List<string>();
      foreach (object? o in split)
      {
        if (o is not Entity ent) continue;
        var newId = modelSpace.AppendEntity(ent);
        transaction.AddNewlyCreatedDBObject(ent, true);
        var created = CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead);
        newHandles.Add(CivilObjectUtils.GetHandle(created));
      }
      // 删除原曲线 (2026-08-12 M5: 同事务已 ForRead, 用 UpgradeOpen 避免双开)
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      orig.UpgradeOpen();
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["break"] = handle, ["at"] = "(" + x + "," + y + ")", ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handles = dict.TryGetValue("createdHandles", out var hv) ? hv as System.Collections.Generic.List<string> : null;
      if (handles == null || handles.Count == 0) return MutationEvidence.Mark(dict, false, "response carries no created pieces");
      var total = 0.0;
      var missing = new List<string>();
      foreach (var h in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, h, out var piece) || piece is not Curve pc) { missing.Add(h); continue; }
        total += MutationEvidence.CurveLength(pc);
      }
      var originalGone = MutationEvidence.IsGone(database, vtx, handle);
      var lengthOk = lengthBefore > 0 && MutationEvidence.Near(total, lengthBefore, 1e-4 * Math.Max(1.0, handles.Count));
      var ok = missing.Count == 0 && originalGone && lengthOk;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "pieces=" + handles.Count + ", unresolved=" + string.Join(",", missing) + ", totalLength=" + total + " vs before=" + lengthBefore + ", originalGone=" + originalGone,
        new Dictionary<string, object?> { ["actualPieceCount"] = handles.Count - missing.Count, ["actualTotalLength"] = total, ["lengthBefore"] = lengthBefore, ["actualOriginalGone"] = originalGone });
    });
  }

  public static Task<object?> JoinEntitiesAsync(JsonObject? parameters)
  {
    var handlesNode = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
    if (handlesNode == null || handlesNode.Count < 2)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "JOIN requires at least 2 handles.");
    var handles = handlesNode.Select(n => n?.GetValue<string>() ?? "").Where(h => !string.IsNullOrEmpty(h)).ToList();
        double joinLengthBefore = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var curves = new List<Entity>();
      foreach (var h in handles)
      {
        var id = HandleToObjectId(database, h);
        var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
        if (ent is not Curve c)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "JOIN only supports curve entities (line/arc/polyline).");
        curves.Add(c);
      }
      joinLengthBefore = curves.Sum(c => MutationEvidence.CurveLength((Curve)c));
      if (curves.Count < 2)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "JOIN requires at least 2 valid curve handles.");
      // 直接对数据库实体(ForWrite)执行合并:25.0.58 的 JoinEntities(Entity[]) 原地修改第一个实体并返回被合并索引
      var ents = curves.Cast<Entity>().ToArray();
      Autodesk.AutoCAD.Geometry.IntegerCollection? merged;
      try
      {
        merged = ents[0].JoinEntities(ents)!;
      }
      catch (Autodesk.AutoCAD.Runtime.Exception ex)
      {
        // 2026-12-14: 真实复现（两条端对端共线的直线）——底层 JoinEntities 抛 eInvalidInput，
        // 原来一路冒到顶层变成 INTERNAL_ERROR，看起来像插件崩了。这里如实说是几何不满足合并条件。
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "JOIN failed: the curves cannot be merged into the first one (" + ex.Message + "). Check that they share endpoints and form a continuous chain.");
      }
      if (merged == null || merged.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "JOIN failed: curves are not connected at endpoints.");
      var mergedSet = new HashSet<int>();
      foreach (int i in merged) mergedSet.Add(i);
      if (mergedSet.Contains(0))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "JOIN failed: could not merge into first curve.");
      // ents[0] 保留为合并结果;被合并的曲线删除
      var erased = new List<string>();
      for (int i = 1; i < ents.Length; i++)
      {
        if (mergedSet.Contains(i))
        {
          ents[i].Erase();
          erased.Add(handles[i]);
        }
      }
      return (object?)new Dictionary<string, object?> { ["joined"] = string.Join(",", handles), ["handle"] = handles[0], ["erased"] = erased };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var target = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      if (string.IsNullOrEmpty(target)) return MutationEvidence.Mark(dict, false, "response carries no merged handle");
      if (!MutationEvidence.TryResolve(database, vtx, target, out var merged) || merged is not Curve mc)
        return MutationEvidence.Mark(dict, false, "merged curve missing after commit");
      var erasedList = dict.TryGetValue("erased", out var ev) ? ev as System.Collections.Generic.List<string> : null;
      var stillThere = new List<string>();
      if (erasedList != null) foreach (var h in erasedList) if (!MutationEvidence.IsGone(database, vtx, h)) stillThere.Add(h);
      var lengthOk = joinLengthBefore > 0 && MutationEvidence.Near(MutationEvidence.CurveLength(mc), joinLengthBefore, 1e-4 * Math.Max(1.0, handles.Count));
      var ok = lengthOk && stillThere.Count == 0;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "mergedLength=" + MutationEvidence.CurveLength(mc) + " vs inputs=" + joinLengthBefore + ", sourcesStillPresent=" + string.Join(",", stillThere),
        new Dictionary<string, object?> { ["actualLength"] = MutationEvidence.CurveLength(mc), ["lengthBefore"] = joinLengthBefore, ["actualSourcesGone"] = stillThere.Count == 0 });
    });
  }

  public static Task<object?> ExplodeEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var exploded = new DBObjectCollection();
      ent.Explode(exploded);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var newHandles = new List<string>();
      foreach (object? o in exploded)
      {
        if (o is not Entity e) continue;
        var newId = modelSpace.AppendEntity(e);
        transaction.AddNewlyCreatedDBObject(e, true);
        var created = CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead);
        newHandles.Add(CivilObjectUtils.GetHandle(created));
      }
      // 删除原实体
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["exploded"] = handle, ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 原图元没了，拆出来的图元都在。
      return VerifyExplodeEvidence(database, vtx, raw, handle);
    });
  }

  public static Task<object?> FilletEntitiesAsync(JsonObject? parameters)
  {
    // 2026-10-10 6.2 API 化：原走 _.FILLET 命令（投递即返回）→ 几何自研（同步返回）
    return EditCommands.FilletLinesGeoAsync(parameters);
  }

  public static Task<object?> ChamferEntitiesAsync(JsonObject? parameters)
  {
    // 2026-10-10 6.2 API 化：原走 _.CHAMFER 命令 → 几何自研（同步返回）
    return EditCommands.ChamferLinesGeoAsync(parameters);
  }

  public static Task<object?> TrimEntityAsync(JsonObject? parameters)
  {
    // 2026-10-24: retired. The old shell dispatched (command "_.TRIM" ...) and answered "queued",
    // so the caller could never tell whether anything was trimmed. trimEntityGeo computes the
    // result synchronously (Curve.IntersectWith + GetSplitCurves) -- same call as OVERKILL above.
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["deprecated"] = true,
      ["status"] = "not_dispatched",
      ["use"] = "trimEntityGeo",
      ["note"] = "Deprecated: no command is dispatched. Use trimEntityGeo for a synchronous trim with a real result.",
    });
  }

  public static Task<object?> ExtendEntityAsync(JsonObject? parameters)
  {
    // 2026-10-24: retired for the same reason -- "queued" is not a result.
    // extendEntityGeo computes it (Curve.IntersectWith(ExtendThis) + Curve.Extend).
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["deprecated"] = true,
      ["status"] = "not_dispatched",
      ["use"] = "extendEntityGeo",
      ["note"] = "Deprecated: no command is dispatched. Use extendEntityGeo for a synchronous extend with a real result.",
    });
  }

  public static Task<object?> StretchEntityAsync(JsonObject? parameters)
  {
    // 2026-10-10 6.2 API 化：原走 _.STRETCH 命令 → 几何自研（同步返回）
    return EditCommands.StretchGeoAsync(parameters);
  }

  public static Task<object?> ArrayEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var type = PluginRuntime.GetRequiredString(parameters, "type"); // rect | polar
    var count = PluginRuntime.GetRequiredInt(parameters, "count");
    var dx = PluginRuntime.GetOptionalDouble(parameters, "dx") ?? 0.0;
    var dy = PluginRuntime.GetOptionalDouble(parameters, "dy") ?? 0.0;
    var rows = PluginRuntime.GetOptionalInt(parameters, "rows") ?? 1;
    var cols = PluginRuntime.GetOptionalInt(parameters, "cols") ?? 1;
        Point3d[] arrayProbes = Array.Empty<Point3d>();
    var arrayPlaced = new List<Dictionary<string, object?>>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      MutationEvidence.TryGetProbePoints(ent, out arrayProbes);
      var newHandles = new List<string>();
      if (type == "polar")
      {
        for (int i = 1; i < count; i++)
        {
          var angle = (Math.PI * 2.0 * i) / count;
          var placeMatrix = Matrix3d.Rotation(angle, Vector3d.ZAxis, Point3d.Origin);
          var clone = (Entity)ent.Clone();
          clone.TransformBy(placeMatrix);
          var newId = modelSpace.AppendEntity(clone);
          transaction.AddNewlyCreatedDBObject(clone, true);
          arrayPlaced.Add(new Dictionary<string, object?> { ["matrix"] = (object?)placeMatrix });
          newHandles.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead)));
        }
      }
      else
      {
        for (int r = 0; r < rows; r++)
        {
          for (int c = 0; c < cols; c++)
          {
            if (r == 0 && c == 0) continue;
            var placeMatrix = Matrix3d.Displacement(new Vector3d(dx * c, dy * r, 0));
            var clone = (Entity)ent.Clone();
            clone.TransformBy(placeMatrix);
            var newId = modelSpace.AppendEntity(clone);
            transaction.AddNewlyCreatedDBObject(clone, true);
            arrayPlaced.Add(new Dictionary<string, object?> { ["matrix"] = (object?)placeMatrix });
            newHandles.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead)));
          }
        }
      }
      return (object?)new Dictionary<string, object?> { ["arrayed"] = handle, ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (arrayProbes.Length == 0) return MutationEvidence.Mark(dict, false, "no probe points were captured before arraying");
      var handles = dict.TryGetValue("createdHandles", out var hv) ? hv as System.Collections.Generic.List<string> : null;
      if (handles == null) return MutationEvidence.Mark(dict, false, "response carries no createdHandles list");
      var problems = new List<string>();
      var checkedCount = 0;
      foreach (var h in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, h, out var clone) || clone == null) { problems.Add(h + "(missing)"); continue; }
        if (!MutationEvidence.TryGetProbePoints(clone, out var afterPts)) { problems.Add(h + "(geometry unreadable)"); continue; }
        if (afterPts.Length != arrayProbes.Length) { problems.Add(h + "(probe count " + afterPts.Length + ")"); continue; }
        var matched = false;
        foreach (var place in arrayPlaced)
        {
          var matrix = (Autodesk.AutoCAD.Geometry.Matrix3d)place["matrix"]!;
          var okAll = true;
          for (var i = 0; i < afterPts.Length; i++)
            if (!MutationEvidence.NearPoint(arrayProbes[i].TransformBy(matrix), afterPts[i], 1e-4)) { okAll = false; break; }
          if (okAll) { matched = true; break; }
        }
        if (matched) checkedCount++; else problems.Add(h + "(geometry does not match any requested array slot)");
      }
      var ok = problems.Count == 0 && checkedCount == handles.Count && handles.Count > 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : string.Join("; ", problems),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualCreated"] = handles.Count });
    });
  }

  public static Task<object?> AlignEntityAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var srcX = PluginRuntime.GetRequiredDouble(parameters, "srcX");
    var srcY = PluginRuntime.GetRequiredDouble(parameters, "srcY");
    var dstX = PluginRuntime.GetRequiredDouble(parameters, "dstX");
    var dstY = PluginRuntime.GetRequiredDouble(parameters, "dstY");
    var displacement = new Vector3d(dstX - srcX, dstY - srcY, 0);
    var matrix = Matrix3d.Displacement(displacement);
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return (object?)new Dictionary<string, object?> { ["aligned"] = handle, ["dx"] = displacement.X, ["dy"] = displacement.Y };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  public static Task<object?> OverkillEntitiesAsync(JsonObject? parameters)
  {
    // 2026-10-20 审计 D08：原实现用 (command "_.OVERKILL" ...) 经 SendStringToExecute 投递，
    // 但 C3D 2025 的 OVERKILL 提示序列与老版不同，命令收不到终止输入 → CMDACTIVE 长期为真，
    // AutoCAD 停在命令提示符里。实测：调用后 cmdActive=32 持续存在，之后任何走串行门的调用
    // 都 8s 超时（OPERATION_TIMEOUT），面板/工具链瘫痪到有人按 ESC。
    // 该方法早已标记 [DEPRECATED]，替代品 overkillGeo 是自研同步实现 → 这里不再投递任何命令。
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["deprecated"] = true,
      ["status"] = "not_dispatched",
      ["use"] = "overkillGeo",
      ["note"] = "Deprecated: no command is dispatched (the old OVERKILL command shell left Civil 3D stuck in an active command). Use overkillGeo for synchronous geometric dedup.",
    });
  }

  // ========== Phase 2: 图层操作(API 版,2026-07-31 重写,替代 LAYOFF/LAYFRZ 等交互命令) ==========

  private static LayerTableRecord GetLayerRecordForWrite(Transaction transaction, Database database, string layerName)
  {
    var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
    if (!layerTable.Has(layerName))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Layer not found: " + layerName);
    }
    return CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, layerTable[layerName], OpenMode.ForWrite);
  }

  private static ObjectId HandleToObjectId(Database database, string handle)
  {
    try
    {
      return database.GetObjectId(false, new Handle(Convert.ToInt64(handle, 16)), 0);
    }
    catch (System.Exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Invalid handle: " + handle);
    }
  }

  public static Task<object?> LayerOffAsync(JsonObject? parameters)
  {
    var layerName = PluginRuntime.GetRequiredString(parameters, "layerName");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var rec = GetLayerRecordForWrite(transaction, database, layerName);
      rec.IsOff = true;
      return (object?)new Dictionary<string, object?> { ["layerOff"] = layerName };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, layerName, r => r.IsOff, "IsOff=true",
      new Dictionary<string, object?> { ["actualIsOff"] = true }));
  }

  public static Task<object?> LayerFreezeAsync(JsonObject? parameters)
  {
    var layerName = PluginRuntime.GetRequiredString(parameters, "layerName");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var rec = GetLayerRecordForWrite(transaction, database, layerName);
      rec.IsFrozen = true;
      return (object?)new Dictionary<string, object?> { ["layerFreeze"] = layerName };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, layerName, r => r.IsFrozen, "IsFrozen=true",
      new Dictionary<string, object?> { ["actualIsFrozen"] = true }));
  }

  public static Task<object?> LayerLockAsync(JsonObject? parameters)
  {
    var layerName = PluginRuntime.GetRequiredString(parameters, "layerName");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var rec = GetLayerRecordForWrite(transaction, database, layerName);
      rec.IsLocked = true;
      return (object?)new Dictionary<string, object?> { ["layerLock"] = layerName };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, layerName, r => r.IsLocked, "IsLocked=true",
      new Dictionary<string, object?> { ["actualIsLocked"] = true }));
  }

  public static Task<object?> LayerUnlockAsync(JsonObject? parameters)
  {
    var layerName = PluginRuntime.GetRequiredString(parameters, "layerName");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var rec = GetLayerRecordForWrite(transaction, database, layerName);
      rec.IsLocked = false;
      return (object?)new Dictionary<string, object?> { ["layerUnlock"] = layerName };
    }, (database, vtx, raw) => VerifyLayerEvidence(database, vtx, raw, layerName, r => !r.IsLocked, "IsLocked=false",
      new Dictionary<string, object?> { ["actualIsLocked"] = false }));
  }

  public static Task<object?> LayerIsolateAsync(JsonObject? parameters)
  {
    var handles = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
        var isolateKept = new List<string>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      // 收集需要保留的图层名(选中图元所在图层)
      var keepLayers = new HashSet<string>();
      if (handles != null)
      {
        foreach (var n in handles)
        {
          var h = n?.GetValue<string>();
          if (string.IsNullOrEmpty(h)) continue;
          var id = HandleToObjectId(database, h);
          if (id.IsNull) continue;
          var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
          keepLayers.Add(ent.Layer);
        }
      }

      // 关闭所有非保留图层
      var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
      var turnedOff = new List<string>();
      foreach (ObjectId layerId in layerTable)
      {
        var rec = CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, layerId, OpenMode.ForWrite);
        if (rec.IsOff || rec.IsFrozen || rec.IsLocked) continue;
        if (!keepLayers.Contains(rec.Name))
        {
          rec.IsOff = true;
          turnedOff.Add(rec.Name);
        }
      }

      isolateKept = keepLayers.ToList();
      return (object?)new Dictionary<string, object?> { ["layerIsolate"] = "done", ["turnedOff"] = turnedOff, ["kept"] = isolateKept };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var lt = (LayerTable)vtx.GetObject(database.LayerTableId, OpenMode.ForRead);
      var stillOn = new List<string>();
      var turnedOffList = dict.TryGetValue("turnedOff", out var tov) ? tov as System.Collections.Generic.List<string> : null;
      var offCount = 0;
      foreach (ObjectId lid in lt)
      {
        var rec = (LayerTableRecord)vtx.GetObject(lid, OpenMode.ForRead);
        if (!rec.IsOff) continue;
        offCount++;
        if (turnedOffList != null && !turnedOffList.Contains(rec.Name) && !isolateKept.Contains(rec.Name)) stillOn.Add(rec.Name);
      }
      var keptStillVisible = true;
      foreach (var kn in isolateKept)
      {
        if (lt.Has(kn)) { var kr = (LayerTableRecord)vtx.GetObject(lt[kn], OpenMode.ForRead); if (kr.IsOff) keptStillVisible = false; }
      }
      var ok = (turnedOffList == null || turnedOffList.Count == 0 ? true : offCount > 0) && keptStillVisible;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "off layers=" + offCount + ", keptStillVisible=" + keptStillVisible + (stillOn.Count > 0 ? ", unexpected off: " + string.Join(",", stillOn) : ""),
        new Dictionary<string, object?> { ["actualOffLayerCount"] = offCount, ["actualKeptStillOn"] = keptStillVisible });
    });
  }

  public static Task<object?> LayerMatchAsync(JsonObject? parameters)
  {
    var sourceHandle = PluginRuntime.GetRequiredString(parameters, "sourceHandle");
    var targetHandle = PluginRuntime.GetRequiredString(parameters, "targetHandle");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var sourceId = HandleToObjectId(database, sourceHandle);
      var targetId = HandleToObjectId(database, targetHandle);
      var source = CivilObjectUtils.GetRequiredObject<Entity>(transaction, sourceId, OpenMode.ForRead);
      var target = CivilObjectUtils.GetRequiredObject<Entity>(transaction, targetId, OpenMode.ForWrite);
      target.Layer = source.Layer;
      return (object?)new Dictionary<string, object?> { ["layerMatch"] = targetHandle, ["layer"] = source.Layer };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 目标图元的图层名真等于源图元。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var wanted = dict.TryGetValue("layer", out var lv) ? lv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, targetHandle, out var targetEnt) || targetEnt == null)
        return MutationEvidence.Mark(dict, false, "target entity not found after commit");
      var ok = !string.IsNullOrEmpty(wanted) && string.Equals(targetEnt.Layer, wanted, StringComparison.OrdinalIgnoreCase);
      return MutationEvidence.Mark(dict, ok, ok ? null : $"target layer is '{targetEnt.Layer}', expected '{wanted}'",
        new Dictionary<string, object?> { ["actualLayer"] = targetEnt.Layer });
    });
  }

  // ========== Phase 3: 块操作==========

  public static Task<object?> CreateBlockAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var handles = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0;
        var addedCount = 0;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForWrite);
      if (blockTable.Has(name))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Block already exists: " + name);
      var btr = new BlockTableRecord();
      btr.Name = name;
      btr.Origin = new Point3d(x, y, 0);
      var btrId = blockTable.Add(btr);
      transaction.AddNewlyCreatedDBObject(btr, true);
      var added = new List<string>();
      if (handles != null)
      {
        foreach (var n in handles)
        {
          var h = n?.GetValue<string>();
          if (string.IsNullOrEmpty(h)) continue;
          var id = HandleToObjectId(database, h);
          var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
          var clone = (Entity)ent.Clone();
          // 世界坐标 → 块局部坐标(相对基点)
          clone.TransformBy(Matrix3d.Displacement(new Vector3d(-x, -y, 0)));
          btr.AppendEntity(clone);
          transaction.AddNewlyCreatedDBObject(clone, true);
          added.Add(h);
          // BLOCK 命令默认删除源实体
          var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
          orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
          orig.Erase();
        }
      }
      var created = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, btrId, OpenMode.ForRead);
      addedCount = added.Count;
      return (object?)new Dictionary<string, object?> { ["block"] = name, ["handle"] = CivilObjectUtils.GetHandle(created), ["entities"] = added };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var bt = (BlockTable)vtx.GetObject(database.BlockTableId, OpenMode.ForRead);
      if (!bt.Has(name)) return MutationEvidence.Mark(dict, false, "block definition is not in the block table after commit");
      var btr = (BlockTableRecord)vtx.GetObject(bt[name], OpenMode.ForRead);
      var entityCount = 0;
      foreach (ObjectId oid in btr) entityCount++;
      var originOk = MutationEvidence.NearPoint(btr.Origin, new Point3d(x, y, 0), 1e-4);
      var sourcesGone = true;
      if (handles != null) foreach (var n in handles) { var h = n?.GetValue<string>(); if (!string.IsNullOrEmpty(h) && !MutationEvidence.IsGone(database, vtx, h)) sourcesGone = false; }
      var ok = entityCount == addedCount && originOk && sourcesGone;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "entities in block=" + entityCount + " expected " + addedCount + ", originOk=" + originOk + ", sourcesGone=" + sourcesGone,
        new Dictionary<string, object?> { ["actualEntityCount"] = entityCount, ["actualOrigin"] = new[] { btr.Origin.X, btr.Origin.Y, btr.Origin.Z }, ["actualSourcesGone"] = sourcesGone });
    });
  }

  public static Task<object?> InsertBlockAsync(JsonObject? parameters)
  {
    var blockName = PluginRuntime.GetRequiredString(parameters, "blockName");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var scale = PluginRuntime.GetOptionalDouble(parameters, "scale") ?? 1.0;
    var rotation = PluginRuntime.GetOptionalDouble(parameters, "rotation") ?? 0.0;
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      if (!blockTable.Has(blockName))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Block not found: " + blockName);
      }
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var br = new BlockReference(new Point3d(x, y, 0), blockTable[blockName]);
      br.ScaleFactors = new Scale3d(scale, scale, scale);
      br.Rotation = rotation;
      if (!string.IsNullOrWhiteSpace(layerName)) br.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var newId = modelSpace.AppendEntity(br);
      transaction.AddNewlyCreatedDBObject(br, true);
      var created = CivilObjectUtils.GetRequiredObject<BlockReference>(transaction, newId, OpenMode.ForRead);
      return (object?)new Dictionary<string, object?> { ["insert"] = blockName, ["handle"] = CivilObjectUtils.GetHandle(created) };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 块参照真的在、块名对得上、插入点对得上。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not BlockReference br)
        return MutationEvidence.Mark(dict, false, "block reference not found after commit");
      var nameOk = string.Equals(CivilObjectUtils.GetName(vtx.GetObject(br.BlockTableRecord, OpenMode.ForRead)) ?? "", blockName, StringComparison.OrdinalIgnoreCase);
      var posOk = MutationEvidence.NearPoint(br.Position, new Point3d(x, y, 0), 1e-4);
      var scaleOk = MutationEvidence.Near(br.ScaleFactors.X, scale, 1e-4);
      var ok = nameOk && posOk && scaleOk;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : $"nameOk={nameOk}, posOk={posOk}, scaleOk={scaleOk}",
        new Dictionary<string, object?>
        {
          ["actualPosition"] = new[] { br.Position.X, br.Position.Y, br.Position.Z },
          ["actualScale"] = br.ScaleFactors.X,
        });
    });
  }

  public static Task<object?> ExplodeBlockAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var exploded = new DBObjectCollection();
      ent.Explode(exploded);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var newHandles = new List<string>();
      foreach (object? o in exploded)
      {
        if (o is not Entity e) continue;
        var newId = modelSpace.AppendEntity(e);
        transaction.AddNewlyCreatedDBObject(e, true);
        var created = CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead);
        newHandles.Add(CivilObjectUtils.GetHandle(created));
      }
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["explodedBlock"] = handle, ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 原块参照没了，拆出来的图元都在。
      return VerifyExplodeEvidence(database, vtx, raw, handle);
    });
  }

  public static Task<object?> WriteBlockAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var filePath = PluginRuntime.GetRequiredString(parameters, "filePath");
    return CivilExecution.WriteAsync<object?>((doc, database, transaction) =>
    {
      var dir = Path.GetDirectoryName(filePath);
      if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Directory not found: " + dir);
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      using var wblockDb = new Database(true, true);
      database.Wblock(wblockDb, new ObjectIdCollection { id }, new Point3d(0, 0, 0), DuplicateRecordCloning.Replace);
      wblockDb.SaveAs(filePath, DwgVersion.Current);
      // 2026-12-12 P1: 回读文件本体 —— 写块（WBLOCK）必须真的落盘。
      var result = (Dictionary<string, object?>)new Dictionary<string, object?> { ["wblock"] = filePath, ["saved"] = true };
      try
      {
        var fi = new System.IO.FileInfo(filePath);
        result["verified"] = fi.Exists && fi.Length > 0;
        result["fileBytes"] = fi.Exists ? fi.Length : 0;
        if (!fi.Exists) result["verificationDetail"] = "wblock file was not found on disk: " + filePath;
        else if (fi.Length == 0) result["verificationDetail"] = "wblock file exists but is empty: " + filePath;
      }
      catch (System.Exception vex)
      {
        result["verified"] = false;
        result["verificationDetail"] = "file check failed: " + vex.GetType().Name;
      }
      return (object?)result;
    });
  }

  // ========== Phase 4: 标注 ==========

  public static Task<object?> DimLinearAsync(JsonObject? parameters)
  {
    var x1 = PluginRuntime.GetRequiredDouble(parameters, "x1"); var y1 = PluginRuntime.GetRequiredDouble(parameters, "y1");
    var x2 = PluginRuntime.GetRequiredDouble(parameters, "x2"); var y2 = PluginRuntime.GetRequiredDouble(parameters, "y2");
    var dimX = PluginRuntime.GetRequiredDouble(parameters, "dimX"); var dimY = PluginRuntime.GetRequiredDouble(parameters, "dimY");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
        var dimHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var dim = new AlignedDimension();
      dim.XLine1Point = new Point3d(x1, y1, 0);
      dim.XLine2Point = new Point3d(x2, y2, 0);
      dim.DimLinePoint = new Point3d(dimX, dimY, 0);
      if (!string.IsNullOrWhiteSpace(layerName)) dim.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var id = modelSpace.AppendEntity(dim);
      transaction.AddNewlyCreatedDBObject(dim, true);
      var created = CivilObjectUtils.GetRequiredObject<AlignedDimension>(transaction, id, OpenMode.ForRead);
      dimHandle = CivilObjectUtils.GetHandle(created);
      return (object?)new Dictionary<string, object?> { ["dimLinear"] = dimHandle, ["measurement"] = created.Measurement };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, dimHandle, out var ent) || ent is not AlignedDimension dim)
        return MutationEvidence.Mark(dict, false, "dimension entity missing after commit");
      var expected = System.Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
      var problems = new List<string>();
      if (!MutationEvidence.Near(dim.Measurement, expected, 1e-4)) problems.Add("measurement=" + dim.Measurement + " expected " + expected);
      if (!MutationEvidence.NearPoint(dim.XLine1Point, new Point3d(x1, y1, 0), 1e-4)) problems.Add("XLine1Point=" + dim.XLine1Point);
      if (!MutationEvidence.NearPoint(dim.XLine2Point, new Point3d(x2, y2, 0), 1e-4)) problems.Add("XLine2Point=" + dim.XLine2Point);
      var ok = problems.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : string.Join("; ", problems),
        new Dictionary<string, object?> { ["actualMeasurement"] = dim.Measurement, ["expectedMeasurement"] = expected });
    });
  }

  public static Task<object?> DimAlignedAsync(JsonObject? parameters)
  {
    var x1 = PluginRuntime.GetRequiredDouble(parameters, "x1"); var y1 = PluginRuntime.GetRequiredDouble(parameters, "y1");
    var x2 = PluginRuntime.GetRequiredDouble(parameters, "x2"); var y2 = PluginRuntime.GetRequiredDouble(parameters, "y2");
    var dimX = PluginRuntime.GetRequiredDouble(parameters, "dimX"); var dimY = PluginRuntime.GetRequiredDouble(parameters, "dimY");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var dim = new AlignedDimension();
      dim.XLine1Point = new Point3d(x1, y1, 0);
      dim.XLine2Point = new Point3d(x2, y2, 0);
      dim.DimLinePoint = new Point3d(dimX, dimY, 0);
      if (!string.IsNullOrWhiteSpace(layerName)) dim.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var id = modelSpace.AppendEntity(dim);
      transaction.AddNewlyCreatedDBObject(dim, true);
      var created = CivilObjectUtils.GetRequiredObject<AlignedDimension>(transaction, id, OpenMode.ForRead);
      return (object?)new Dictionary<string, object?> { ["dimAligned"] = CivilObjectUtils.GetHandle(created) };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 标注实测值 = 两点距离，且起点对得上。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("dimAligned", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not AlignedDimension dim)
        return MutationEvidence.Mark(dict, false, "aligned dimension not found after commit");
      var expected = new Point3d(x1, y1, 0).DistanceTo(new Point3d(x2, y2, 0));
      var startOk = MutationEvidence.NearPoint(dim.XLine1Point, new Point3d(x1, y1, 0), 1e-4);
      var ok = startOk && MutationEvidence.Near(dim.Measurement, expected, 1e-3);
      return MutationEvidence.Mark(dict, ok,
        ok ? null : $"measurement={dim.Measurement:F4}, expected={expected:F4}, startOk={startOk}",
        new Dictionary<string, object?> { ["actualMeasurement"] = dim.Measurement, ["expectedMeasurement"] = expected });
    });
  }

  public static Task<object?> DimRadiusAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    // 2026-08-12 修复: dimX/dimY 改为可选(默认右侧), 语义=标注方向, 不参与测量。
    // 旧版把 ChordPoint 直接当任意坐标点 → Measurement=圆心到标注点距离, 标注点放远就标错(1500 事故)
    var dimX = PluginRuntime.GetOptionalDouble(parameters, "dimX");
    var dimY = PluginRuntime.GetOptionalDouble(parameters, "dimY");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var circle = CivilObjectUtils.GetRequiredObject<Circle>(transaction, id, OpenMode.ForRead);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var dim = new RadialDimension();
      dim.Center = circle.Center;
      // 标注方向: 默认 (1,0) 右侧; 传了 dimX/dimY 则取"圆心→该点"方向
      var dir = new Vector3d(1, 0, 0);
      if (dimX.HasValue && dimY.HasValue)
      {
        var v = new Point3d(dimX.Value, dimY.Value, 0) - circle.Center;
        if (v.Length > 1e-9) dir = v.GetNormal();
      }
      dim.ChordPoint = circle.Center + dir * circle.Radius; // 钳制到圆周 → Measurement 恒=真实半径
      dim.LeaderLength = Math.Max(circle.Radius * 0.5, 1.0);
      if (!string.IsNullOrWhiteSpace(layerName)) dim.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var newId = modelSpace.AppendEntity(dim);
      transaction.AddNewlyCreatedDBObject(dim, true);
      var created = CivilObjectUtils.GetRequiredObject<RadialDimension>(transaction, newId, OpenMode.ForRead);
      return (object?)new Dictionary<string, object?> { ["dimRadius"] = CivilObjectUtils.GetHandle(created), ["measurement"] = created.Measurement, ["radius"] = circle.Radius };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 标注实测值必须等于该圆的真实半径（P28 那条 1500 事故的副产物）。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle = dict.TryGetValue("dimRadius", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not RadialDimension dim)
        return MutationEvidence.Mark(dict, false, "radial dimension not found after commit");
      var radius = dict.TryGetValue("radius", out var rv) && rv is double rd ? rd : double.NaN;
      var ok2 = MutationEvidence.Near(dim.Measurement, radius, 1e-3);
      return MutationEvidence.Mark(dict, ok2,
        ok2 ? null : ("measurement=" + dim.Measurement.ToString("F4") + ", radius=" + radius.ToString("F4")),
        new Dictionary<string, object?> { ["actualMeasurement"] = dim.Measurement });
    });
  }

  public static Task<object?> DimDiameterAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    // 2026-08-12 修复: 同 dimRadius, dimX/dimY 可选=方向; 弦点/远弦点钳制到直径两端 → Measurement 恒=2×半径
    var dimX = PluginRuntime.GetOptionalDouble(parameters, "dimX");
    var dimY = PluginRuntime.GetOptionalDouble(parameters, "dimY");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var circle = CivilObjectUtils.GetRequiredObject<Circle>(transaction, id, OpenMode.ForRead);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var dim = new DiametricDimension();
      var dir = new Vector3d(1, 0, 0);
      if (dimX.HasValue && dimY.HasValue)
      {
        var v = new Point3d(dimX.Value, dimY.Value, 0) - circle.Center;
        if (v.Length > 1e-9) dir = v.GetNormal();
      }
      dim.ChordPoint = circle.Center + dir * circle.Radius;
      dim.FarChordPoint = circle.Center - dir * circle.Radius;
      dim.LeaderLength = Math.Max(circle.Radius * 0.5, 1.0);
      if (!string.IsNullOrWhiteSpace(layerName)) dim.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var newId = modelSpace.AppendEntity(dim);
      transaction.AddNewlyCreatedDBObject(dim, true);
      var created = CivilObjectUtils.GetRequiredObject<DiametricDimension>(transaction, newId, OpenMode.ForRead);
      return (object?)new Dictionary<string, object?> { ["dimDiameter"] = CivilObjectUtils.GetHandle(created), ["measurement"] = created.Measurement, ["diameter"] = circle.Radius * 2 };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 直径标注实测值必须等于 2×半径。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var handle2 = dict.TryGetValue("dimDiameter", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryResolve(database, vtx, handle2, out var ent) || ent is not DiametricDimension dim2)
        return MutationEvidence.Mark(dict, false, "diametric dimension not found after commit");
      var diameter = dict.TryGetValue("diameter", out var dv) && dv is double d ? d : double.NaN;
      var ok = MutationEvidence.Near(dim2.Measurement, diameter, 1e-3);
      return MutationEvidence.Mark(dict, ok,
        ok ? null : ("measurement=" + dim2.Measurement.ToString("F4") + ", diameter=" + diameter.ToString("F4")),
        new Dictionary<string, object?> { ["actualMeasurement"] = dim2.Measurement });
    });
  }

  // 2026-08-12 新增: 读取标注实体真实测量值, 供 AI 创建后自检(防"报了实测值实际没读")
  public static Task<object?> GetDimensionInfoAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var dim = CivilObjectUtils.GetRequiredObject<Dimension>(transaction, id, OpenMode.ForRead);
      var info = new Dictionary<string, object?>
      {
        ["handle"] = handle,
        ["type"] = dim.GetType().Name,
        ["measurement"] = dim.Measurement,
        ["dimensionText"] = string.IsNullOrEmpty(dim.DimensionText) ? null : dim.DimensionText,
        ["textPosition"] = new[] { dim.TextPosition.X, dim.TextPosition.Y },
      };
      if (dim is RadialDimension rd)
      {
        info["center"] = new[] { rd.Center.X, rd.Center.Y };
        info["chordPoint"] = new[] { rd.ChordPoint.X, rd.ChordPoint.Y };
        info["measurementKind"] = "radius";
      }
      else if (dim is DiametricDimension dd)
      {
        info["chordPoint"] = new[] { dd.ChordPoint.X, dd.ChordPoint.Y };
        info["farChordPoint"] = new[] { dd.FarChordPoint.X, dd.FarChordPoint.Y };
        info["measurementKind"] = "diameter";
      }
      else if (dim is AlignedDimension ad)
      {
        info["xLine1"] = new[] { ad.XLine1Point.X, ad.XLine1Point.Y };
        info["xLine2"] = new[] { ad.XLine2Point.X, ad.XLine2Point.Y };
        info["dimLinePoint"] = new[] { ad.DimLinePoint.X, ad.DimLinePoint.Y };
        info["measurementKind"] = "length";
      }
      return info;
    });
  }

  public static Task<object?> DimAngularAsync(JsonObject? parameters)
  {
    // 2026-10-10 6.2 API 化：原走 _.DIMANGULAR 命令（无 AngularDimension 类）→ 自研圆弧+文字（同步返回）
    return EditCommands.DimAngularGeoAsync(parameters);
  }


  // ========== Phase 5: 文字与外部参照==========

    public static Task<object?> EditTextAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var newText = PluginRuntime.GetRequiredString(parameters, "newText");
    var useRawContents = PluginRuntime.GetOptionalBool(parameters, "rawContents") ?? false;
    return CivilExecution.WriteAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      if (id.IsNull)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No object with handle {handle}.");
      var ent = transaction.GetObject(id, OpenMode.ForWrite);
      string before;
      string after;
      string kind;
      var formattingLost = false;
      switch (ent)
      {
        case MText mt:
          before = mt.Text ?? "";
          formattingLost = !string.Equals(mt.Contents ?? before, before, StringComparison.Ordinal);
          mt.Contents = useRawContents ? newText : TextTargets.ToMTextContents(newText);
          after = mt.Text ?? "";
          kind = "MText";
          break;
        case MLeader ml:
        {
          var mlText = ml.MText;
          if (mlText == null)
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"MLeader {handle} has no MText content.");
          before = mlText.Text ?? "";
          formattingLost = !string.Equals(mlText.Contents ?? before, before, StringComparison.Ordinal);
          mlText.Contents = useRawContents ? newText : TextTargets.ToMTextContents(newText);
          ml.MText = mlText;
          after = ml.MText.Text ?? "";
          kind = "MLeader";
          break;
        }
        case DBText txt:
          before = txt.TextString ?? "";
          txt.TextString = newText;
          after = txt.TextString ?? "";
          kind = txt is AttributeReference ? "AttributeReference" : (txt is AttributeDefinition ? "AttributeDefinition" : "DBText");
          break;
        default:
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Handle {handle} is {ent.GetRXClass().Name}, not a text object. editText supports DBText, MText, AttributeReference and AttributeDefinition.");
      }
      var verified = string.Equals(after, newText, StringComparison.Ordinal) ||
                     string.Equals(after.Replace("\r\n", "\n"), newText.Replace("\r\n", "\n"), StringComparison.Ordinal);
      return (object?)new Dictionary<string, object?>
      {
        ["editedText"] = handle,
        ["kind"] = kind,
        ["previousText"] = before,
        ["newText"] = after,
        ["requestedText"] = newText,
        ["verified"] = verified,
        ["formattingLost"] = formattingLost,
      };
    });
  }


    public static Task<object?> ScaleTextAsync(JsonObject? parameters)
  {
    var handles = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
    var scaleFactor = PluginRuntime.GetRequiredDouble(parameters, "scaleFactor");
    if (scaleFactor <= 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "scaleFactor must be greater than zero.");
    return CivilExecution.WriteAsync<object?>((doc, database, transaction) =>
    {
      var scaled = new List<string>();
      var failed = new List<Dictionary<string, object?>>();
      if (handles != null)
      {
        foreach (var n in handles)
        {
          var h = n?.GetValue<string>();
          if (string.IsNullOrEmpty(h)) continue;
          var id = HandleToObjectId(database, h!);
          if (id.IsNull) { failed.Add(new Dictionary<string, object?> { ["handle"] = h, ["reason"] = "not found" }); continue; }
          try
          {
            var ent = transaction.GetObject(id, OpenMode.ForWrite);
            double before;
            double after;
            switch (ent)
            {
              case MText mt:
                before = mt.TextHeight;
                mt.TextHeight = before * scaleFactor;
                after = mt.TextHeight;
                break;
              case MLeader ml when ml.MText != null:
              {
                var mlText = ml.MText;
                before = mlText.TextHeight;
                mlText.TextHeight = before * scaleFactor;
                ml.MText = mlText;
                after = ml.MText.TextHeight;
                break;
              }
              case DBText txt:
                before = txt.Height;
                txt.Height = before * scaleFactor;
                after = txt.Height;
                break;
              default:
                failed.Add(new Dictionary<string, object?> { ["handle"] = h, ["reason"] = "not a text object: " + ent.GetRXClass().Name });
                continue;
            }
            if (Math.Abs(after - before * scaleFactor) <= 1e-9)
              scaled.Add(h!);
            else
              failed.Add(new Dictionary<string, object?> { ["handle"] = h, ["reason"] = "read-back mismatch", ["expected"] = before * scaleFactor, ["actual"] = after });
          }
          catch (System.Exception ex)
          {
            failed.Add(new Dictionary<string, object?> { ["handle"] = h, ["reason"] = ex.Message });
          }
        }
      }
      return (object?)new Dictionary<string, object?>
      {
        ["scaleText"] = scaleFactor,
        ["scaled"] = scaled,
        ["scaledCount"] = scaled.Count,
        ["failedCount"] = failed.Count,
        ["failed"] = failed,
      };
    });
  }


  public static Task<object?> AttachXrefAsync(JsonObject? parameters)
  {
    var filePath = PluginRuntime.GetRequiredString(parameters, "filePath");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var scale = PluginRuntime.GetOptionalDouble(parameters, "scale") ?? 1.0;
    var rotation = PluginRuntime.GetOptionalDouble(parameters, "rotation") ?? 0.0;
    // 2026-12-15：提交后回读 —— 引用块必须是外部参照、名字/位置/比例/旋转对得上
    var blockName = Path.GetFileNameWithoutExtension(filePath);
    var xrefHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!File.Exists(filePath))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "File not found: " + filePath);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForWrite);
      ObjectId xrefId;
      if (blockTable.Has(blockName))
        xrefId = blockTable[blockName];
      else
        xrefId = database.AttachXref(filePath, blockName);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      using var br = new BlockReference(new Point3d(x, y, 0), xrefId);
      br.ScaleFactors = new Scale3d(scale, scale, scale);
      br.Rotation = rotation;
      var newId = modelSpace.AppendEntity(br);
      transaction.AddNewlyCreatedDBObject(br, true);
      var created = CivilObjectUtils.GetRequiredObject<BlockReference>(transaction, newId, OpenMode.ForRead);
      xrefHandle = CivilObjectUtils.GetHandle(created);
      return (object?)new Dictionary<string, object?> { ["xref"] = filePath, ["handle"] = xrefHandle };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, xrefHandle, out var ent) || ent is not BlockReference actual)
        return MutationEvidence.Mark(dict, false, "xref block reference " + xrefHandle + " not found after commit");
      var btr = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(vtx, actual.BlockTableRecord, OpenMode.ForRead);
      var isXref = btr.IsFromExternalReference;
      var nameOk = string.Equals(btr.Name, blockName, StringComparison.OrdinalIgnoreCase);
      var posOk = MutationEvidence.NearPoint(actual.Position, new Point3d(x, y, 0), 1e-4);
      var sf = actual.ScaleFactors;
      var scaleOk = Math.Abs(sf.X - scale) < 1e-6 && Math.Abs(sf.Y - scale) < 1e-6 && Math.Abs(sf.Z - scale) < 1e-6;
      var rotOk = Math.Abs(actual.Rotation - rotation) < 1e-6;
      var ok = isXref && nameOk && posOk && scaleOk && rotOk;
      return MutationEvidence.Mark(dict, ok, ok ? null : "isXref=" + isXref + ", nameOk=" + nameOk + ", posOk=" + posOk + ", scaleOk=" + scaleOk + ", rotOk=" + rotOk,
        new Dictionary<string, object?>
        {
          ["actualIsXref"] = isXref,
          ["actualXrefName"] = btr.Name,
          ["actualPosition"] = new[] { actual.Position.X, actual.Position.Y, actual.Position.Z },
          ["actualScale"] = new[] { sf.X, sf.Y, sf.Z },
          ["actualRotation"] = actual.Rotation,
        });
    });
  }

  // ========== Phase 6: 查询(API 版,2026-07-31 重写,替代 DIST/AREA 命令) ==========

  public static Task<object?> MeasureDistAsync(JsonObject? parameters)
  {
    var x1 = PluginRuntime.GetRequiredDouble(parameters, "x1"); var y1 = PluginRuntime.GetRequiredDouble(parameters, "y1");
    var x2 = PluginRuntime.GetRequiredDouble(parameters, "x2"); var y2 = PluginRuntime.GetRequiredDouble(parameters, "y2");
    var z1 = PluginRuntime.GetOptionalDouble(parameters, "z1") ?? 0.0;
    var z2 = PluginRuntime.GetOptionalDouble(parameters, "z2") ?? 0.0;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var dx = x2 - x1; var dy = y2 - y1; var dz = z2 - z1;
      var distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
      var horizontal = Math.Sqrt(dx * dx + dy * dy);
      return (object?)new Dictionary<string, object?>
      {
        ["distance"] = distance,
        ["horizontal"] = horizontal,
        ["deltaX"] = dx,
        ["deltaY"] = dy,
        ["deltaZ"] = dz,
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  public static Task<object?> MeasureAreaAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var typeName = ent.GetType().Name;

      // 3D 实体:返回体积(非面积)
      if (ent is Solid3d solid)
      {
        return (object?)new Dictionary<string, object?>
        {
          ["handle"] = handle,
          ["type"] = typeName,
          ["volume"] = solid.MassProperties.Volume,
          ["units"] = CivilObjectUtils.LinearUnits(database) + "3",
          ["note"] = "3D solid; volume returned",
        };
      }

      // 2026-09-23: 填充（Hatch）也有面积 —— 此前 measureArea 对非曲线直接报错
      if (ent is Hatch hatchEnt)
      {
        return (object?)new Dictionary<string, object?>
        {
          ["handle"] = handle,
          ["type"] = typeName,
          ["area"] = hatchEnt.Area,
          ["pattern"] = hatchEnt.PatternName,
          ["isSolid"] = string.Equals(hatchEnt.PatternName, "SOLID", StringComparison.OrdinalIgnoreCase) || hatchEnt.IsSolidFill,
          ["loopCount"] = hatchEnt.NumberOfLoops,
          ["units"] = CivilObjectUtils.LinearUnits(database) + "2",
        };
      }

      if (ent is not Curve curve)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Entity is not a curve or 3D solid: " + typeName);
      }

      // Curve 没有直接的 GetArea;封闭曲线可转为 Region 求面积,或按类型分派
      double area = 0;
      if (curve is Polyline pl && pl.Closed)
      {
        // 用鞋带公式(shoelace)计算闭合多段线面积(平面投影)
        var pts = new List<Point2d>();
        for (int i = 0; i < pl.NumberOfVertices; i++) pts.Add(pl.GetPoint2dAt(i));
        if (pts.Count >= 3)
        {
          double sum = 0;
          for (int i = 0; i < pts.Count; i++)
          {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += (a.X * b.Y) - (b.X * a.Y);
          }
          area = Math.Abs(sum) / 2.0;
        }
      }
      else if (curve is Circle c)
      {
        area = Math.PI * c.Radius * c.Radius;
      }
      else if (curve is Ellipse el)
      {
        area = Math.PI * el.MajorRadius * el.MinorRadius;
      }
      else
      {
        try
        {
          using var region = Autodesk.AutoCAD.DatabaseServices.Region.CreateFromCurves(new DBObjectCollection { curve });
          if (region != null && region.Count > 0)
          {
            var reg = (Autodesk.AutoCAD.DatabaseServices.Region)region[0];
            area = reg.Area;
          }
        }
        catch (System.Exception)
        {
          area = 0;
        }
      }

      return (object?)new Dictionary<string, object?>
      {
        ["handle"] = handle,
        ["type"] = typeName,
        ["area"] = area,
        ["units"] = CivilObjectUtils.LinearUnits(database) + "2",
      };
    });
  }

  // ========== Phase 7A: 3D 实体创建(API 版,2026-07-31 新增) ==========

  // 2026-12-12 P1: 实体创建后的回读 —— 尺寸/位置对得上才算建成（以前只回一个 handle）。
  private static object? VerifySolidEvidence(Database database, Transaction vtx, object? raw, string kind,
    double expectedSizeX, double expectedSizeY, double expectedSizeZ, Point3d expectedMin)
  {
    if (raw is not Dictionary<string, object?> dict) return raw;
    var handle = dict.TryGetValue("handle", out var h) ? h as string : null;
    if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent is not Solid3d)
      return MutationEvidence.Mark(dict, false, kind + " not found after commit (handle=" + (handle ?? "?") + ")");
    Autodesk.AutoCAD.DatabaseServices.Extents3d e;
    try { e = ent.GeometricExtents; }
    catch (System.Exception vex) { return MutationEvidence.Mark(dict, false, "extents unavailable: " + vex.GetType().Name); }
    var sx = e.MaxPoint.X - e.MinPoint.X;
    var sy = e.MaxPoint.Y - e.MinPoint.Y;
    var sz = e.MaxPoint.Z - e.MinPoint.Z;
    var sizeOk = MutationEvidence.Near(sx, expectedSizeX, 1e-3)
              && MutationEvidence.Near(sy, expectedSizeY, 1e-3)
              && MutationEvidence.Near(sz, expectedSizeZ, 1e-3);
    var posOk = MutationEvidence.NearPoint(e.MinPoint, expectedMin, 1e-3);
    var ok = sizeOk && posOk;
    return MutationEvidence.Mark(dict, ok,
      ok ? null : $"size actual=({sx:F3},{sy:F3},{sz:F3}) expected=({expectedSizeX:F3},{expectedSizeY:F3},{expectedSizeZ:F3}); min={e.MinPoint}",
      new Dictionary<string, object?>
      {
        ["actualSize"] = new[] { sx, sy, sz },
        ["actualMin"] = new[] { e.MinPoint.X, e.MinPoint.Y, e.MinPoint.Z },
      });
  }

  // 2026-12-12 P1: 拆解类写操作的回读 —— 原对象消失 + 拆出的图元全部可解析。
  private static object? VerifyExplodeEvidence(Database database, Transaction vtx, object? raw, string originalHandle)
  {
    if (raw is not Dictionary<string, object?> dict) return raw;
    var originalGone = MutationEvidence.IsGone(database, vtx, originalHandle);
    var created = dict.TryGetValue("createdHandles", out var cv) && cv is List<string> list ? list : new List<string>();
    var resolved = 0;
    var missing = new List<string>();
    foreach (var h in created)
    {
      if (MutationEvidence.TryResolve(database, vtx, h, out _)) resolved++;
      else missing.Add(h);
    }
    var ok = originalGone && created.Count > 0 && missing.Count == 0;
    return MutationEvidence.Mark(dict, ok,
      ok ? null : $"originalGone={originalGone}, created={created.Count}, resolved={resolved}",
      new Dictionary<string, object?>
      {
        ["actualOriginalGone"] = originalGone,
        ["actualCreatedCount"] = created.Count,
        ["actualResolvedCount"] = resolved,
      });
  }

  // 2026-12-12 P1: 图层属性写操作的回读（以前只回一个 {layerOff: name}，不证明真关掉了）。
  private static object? VerifyLayerEvidence(Database database, Transaction vtx, object? raw, string layerName,
    Func<LayerTableRecord, bool> predicate, string expectation, IDictionary<string, object?> actual)
  {
    if (raw is not Dictionary<string, object?> dict) return raw;
    if (dict.ContainsKey("error")) return raw;   // 图层/线型不存在，本来就不需验证
    LayerTableRecord? rec = null;
    try
    {
      var lt = (LayerTable)vtx.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (lt.Has(layerName)) rec = (LayerTableRecord)vtx.GetObject(lt[layerName], OpenMode.ForRead);
    }
    catch { rec = null; }
    if (rec == null) return MutationEvidence.Mark(dict, false, "layer '" + layerName + "' not found after commit");
    bool ok;
    try { ok = predicate(rec); }
    catch (System.Exception vex) { return MutationEvidence.Mark(dict, false, "read-back failed: " + vex.GetType().Name); }
    return MutationEvidence.Mark(dict, ok, ok ? null : $"layer '{layerName}' does not match {expectation} after commit", actual);
  }

  // 通用:把 Solid3d 追加到模型空间
  private static Dictionary<string, object?> AppendSolid(Transaction transaction, Database database, Solid3d solid, string? layerName)
  {
    var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
    var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

    if (!string.IsNullOrWhiteSpace(layerName))
    {
      var layerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      solid.LayerId = layerId;
    }

    var id = modelSpace.AppendEntity(solid);
    transaction.AddNewlyCreatedDBObject(solid, true);
    var created = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, id, OpenMode.ForRead);
    return new Dictionary<string, object?>
    {
      ["handle"] = CivilObjectUtils.GetHandle(created),
      ["type"] = "Solid3d",
    };
  }

  public static Task<object?> CreateBoxAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var length = PluginRuntime.GetRequiredDouble(parameters, "length");
    var width = PluginRuntime.GetRequiredDouble(parameters, "width");
    var height = PluginRuntime.GetRequiredDouble(parameters, "height");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateBox(length, width, height);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "box", length, width, height, new Point3d(x - length / 2, y - width / 2, z - height / 2)));
  }

  public static Task<object?> CreateCylinderAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var radius = PluginRuntime.GetRequiredDouble(parameters, "radius");
    var height = PluginRuntime.GetRequiredDouble(parameters, "height");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateFrustum(height, radius, radius, radius);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "cylinder", radius * 2, radius * 2, height, new Point3d(x - radius, y - radius, z - height / 2)));
  }

  public static Task<object?> CreateSphereAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var radius = PluginRuntime.GetRequiredDouble(parameters, "radius");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateSphere(radius);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "sphere", radius * 2, radius * 2, radius * 2, new Point3d(x - radius, y - radius, z - radius)));
  }

  public static Task<object?> CreateConeAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var radius = PluginRuntime.GetRequiredDouble(parameters, "radius");
    var height = PluginRuntime.GetRequiredDouble(parameters, "height");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateFrustum(height, radius, radius, 0.0);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "cone", radius * 2, radius * 2, height, new Point3d(x - radius, y - radius, z - height / 2)));
  }

  public static Task<object?> CreateWedgeAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var length = PluginRuntime.GetRequiredDouble(parameters, "length");
    var width = PluginRuntime.GetRequiredDouble(parameters, "width");
    var height = PluginRuntime.GetRequiredDouble(parameters, "height");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateWedge(length, width, height);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "wedge", length, width, height, new Point3d(x - length / 2, y - width / 2, z - height / 2)));
  }

  public static Task<object?> CreateTorusAsync(JsonObject? parameters)
  {
    var x = PluginRuntime.GetOptionalDouble(parameters, "x") ?? 0.0;
    var y = PluginRuntime.GetOptionalDouble(parameters, "y") ?? 0.0;
    var z = PluginRuntime.GetOptionalDouble(parameters, "z") ?? 0.0;
    var majorRadius = PluginRuntime.GetRequiredDouble(parameters, "majorRadius");
    var minorRadius = PluginRuntime.GetRequiredDouble(parameters, "minorRadius");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      using var solid = new Solid3d();
      solid.CreateTorus(majorRadius, minorRadius);
      solid.TransformBy(Matrix3d.Displacement(new Vector3d(x, y, z)));
      return AppendSolid(transaction, database, solid, layerName);
    }, (database, vtx, raw) => VerifySolidEvidence(database, vtx, raw, "torus",
      (majorRadius + minorRadius) * 2, (majorRadius + minorRadius) * 2, minorRadius * 2,
      new Point3d(x - majorRadius - minorRadius, y - majorRadius - minorRadius, z - minorRadius)));
  }

// ========== Phase 7: 3D 建模 ==========

  // 从闭合曲线/Region 创建 Region(内存对象,调用方负责 using 释放)
  private static Autodesk.AutoCAD.DatabaseServices.Region? CreateRegionFromEntity(Entity ent)
  {
    if (ent is Autodesk.AutoCAD.DatabaseServices.Region region) return region;
    if (ent is Curve curve)
    {
      using var curves = new DBObjectCollection();
      curves.Add(curve);
      var regions = Autodesk.AutoCAD.DatabaseServices.Region.CreateFromCurves(curves);
      if (regions != null && regions.Count > 0)
      {
        var first = (Autodesk.AutoCAD.DatabaseServices.Region)regions[0];
        for (int i = 1; i < regions.Count; i++) regions[i].Dispose();
        return first;
      }
    }
    return null;
  }

  public static Task<object?> ExtrudeSolidAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var height = PluginRuntime.GetRequiredDouble(parameters, "height");
    var taperAngle = PluginRuntime.GetOptionalDouble(parameters, "taperAngle") ?? 0.0;
        double profileArea = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      using var reg = CreateRegionFromEntity(ent);
      if (reg != null) profileArea = reg.Area;
      if (reg == null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "EXTRUDE requires a closed curve (polyline/circle/ellipse).");
      using var solid = new Solid3d();
      solid.Extrude(reg, height, taperAngle * Math.PI / 180.0);
      var result = AppendSolid(transaction, database, solid, null);
      // EXTRUDE 命令默认删除原闭合曲线(DELOBJ=1),保持一致
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["extrude"] = handle, ["height"] = height, ["solidHandle"] = result["handle"] };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sh) ? sh as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no solid handle");
      var expected = taperAngle == 0 ? profileArea * height : -1;
      var marked = expected > 0
        ? MutationEvidence.MarkSolidVolume(dict, database, vtx, solidHandle, expected, "extrude")
        : MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, solidHandle, 0.0, 1e12, "extrude");
      var originalGone = MutationEvidence.IsGone(database, vtx, handle);
      if (marked.TryGetValue("verified", out var v) && v is bool bv && bv && !originalGone)
        return MutationEvidence.Mark(marked, false, "solid is correct but the source profile was not consumed (EXTRUDE deletes it by default)");
      return marked;
    });
  }

  public static Task<object?> RevolveSolidAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var axisX1 = PluginRuntime.GetRequiredDouble(parameters, "axisX1"); var axisY1 = PluginRuntime.GetRequiredDouble(parameters, "axisY1");
    var axisX2 = PluginRuntime.GetRequiredDouble(parameters, "axisX2"); var axisY2 = PluginRuntime.GetRequiredDouble(parameters, "axisY2");
    // 2026-10-29: axis z was hardcoded to 0, so a profile could only be revolved about an axis
    // lying in the XY plane. Optional axisZ1/axisZ2 make the axis arbitrary in 3D.
    var axisZ1 = PluginRuntime.GetOptionalDouble(parameters, "axisZ1") ?? 0;
    var axisZ2 = PluginRuntime.GetOptionalDouble(parameters, "axisZ2") ?? 0;
    var angle = PluginRuntime.GetRequiredDouble(parameters, "angle");
        double revolveArea = -1;
    double axisMinDist = -1;
    double axisMaxDist = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      using var reg = CreateRegionFromEntity(ent);
      if (reg != null)
      {
        revolveArea = reg.Area;
        var box = reg.GeometricExtents;
        axisMinDist = double.MaxValue;
        axisMaxDist = 0;
        foreach (var sx in new[] { box.MinPoint.X, box.MaxPoint.X })
          foreach (var sy in new[] { box.MinPoint.Y, box.MaxPoint.Y })
            foreach (var sz in new[] { box.MinPoint.Z, box.MaxPoint.Z })
            {
              var d = MutationEvidence.DistanceToAxis(new Point3d(sx, sy, sz), new Point3d(axisX1, axisY1, axisZ1), new Vector3d(axisX2 - axisX1, axisY2 - axisY1, axisZ2 - axisZ1));
              if (d < axisMinDist) axisMinDist = d;
              if (d > axisMaxDist) axisMaxDist = d;
            }
      }
      if (reg == null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "REVOLVE requires a closed curve (polyline/circle/ellipse).");
      var axisPt = new Point3d(axisX1, axisY1, axisZ1);
      var axisVec = new Vector3d(axisX2 - axisX1, axisY2 - axisY1, axisZ2 - axisZ1);
      if (axisVec.Length < 1e-9)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "revolveSolid: the two axis points coincide, the axis has no direction.");
      using var solid = new Solid3d();
      try
      {
        solid.Revolve(reg, axisPt, axisVec.GetNormal(), angle * Math.PI / 180.0);
      }
      catch (Autodesk.AutoCAD.Runtime.Exception ex)
      {
        // 2026-10-29: the native call fails with a bare eInvalidInput when the geometry is not
        // revolve-able (axis not coplanar with the profile, axis crossing the profile, degenerate
        // angle). Without this the caller saw "unexpected error" and could not tell what to fix.
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "revolveSolid: AutoCAD rejected the revolve (" + ex.ErrorStatus + "). The axis must lie in the profile's plane, must not pass through the profile, and 0 < angle < 360.");
      }
      var result = AppendSolid(transaction, database, solid, null);
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["revolve"] = handle, ["solidHandle"] = result["handle"] };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sh) ? sh as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no solid handle");
      if (revolveArea <= 0 || axisMaxDist <= 0) return MutationEvidence.Mark(dict, false, "could not measure the profile, so the revolve cannot be verified");
      var sweep = System.Math.Abs(angle) * System.Math.PI / 180.0;
      var lower = axisMinDist * sweep * revolveArea * 0.999;
      var upper = axisMaxDist * sweep * revolveArea * 1.001;
      return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, solidHandle, lower, upper, "revolve");
    });
  }

  public static Task<object?> LoftSolidAsync(JsonObject? parameters)
  {
    // 2026-08-11 重写：命令壳(SendStringToExecute) → CreateLoftedSolid 真 API（反射确认 25.0.58 存在）
    // 参数：crossSections[handle...] 必填≥2（闭合 Polyline/Circle/Ellipse/闭合Spline）
    //       guides[handle...] 可选引导线 | path handle 可选路径 | keepProfiles bool 默认false(删截面)
    //       ruled?/closed?/draftStart?/draftEnd?(度)/thickness?=1/bothSides?=false
    // 2026-08-11 实测结论：Solid3d.CreateLoftedSolid 在 25.0.58 托管包装内部 NRE（Circle/Region/LoftProfile 三种传法全崩）
    //   → 改用 LoftedSurface.CreateLoftedSurface（放样曲面，真 API）+ Surface.Thicken（加厚成实体，已验证）
    // 2026-12-15：提交后回读 —— 实体体积必须 > 0，剖面按 keepProfiles 验证已消耗/仍存在
    var crossArr = PluginRuntime.GetParameter(parameters, "crossSections") as JsonArray;
    if (crossArr == null || crossArr.Count < 2)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "LOFT requires crossSections array with at least 2 closed curves (polyline/circle/ellipse).");
    var guideArr = PluginRuntime.GetParameter(parameters, "guides") as JsonArray;
    var pathHandle = PluginRuntime.GetOptionalString(parameters, "path");
    var keepProfiles = PluginRuntime.GetOptionalBool(parameters, "keepProfiles") ?? false;
    var ruled = PluginRuntime.GetOptionalBool(parameters, "ruled") ?? false;
    var closed = PluginRuntime.GetOptionalBool(parameters, "closed") ?? false;
    var draftStart = PluginRuntime.GetOptionalDouble(parameters, "draftStart") ?? 0.0;
    var draftEnd = PluginRuntime.GetOptionalDouble(parameters, "draftEnd") ?? 0.0;
    var thickness = PluginRuntime.GetOptionalDouble(parameters, "thickness") ?? 1.0;
    var bothSides = PluginRuntime.GetOptionalBool(parameters, "bothSides") ?? false;
    if (thickness <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "thickness must be > 0.");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var sections = new Entity[crossArr.Count];
      for (int i = 0; i < crossArr.Count; i++)
      {
        var h = PluginRuntime.JsonNodeToString(crossArr[i]);
        if (string.IsNullOrEmpty(h))
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "crossSections[" + i + "] is empty.");
        sections[i] = CivilObjectUtils.GetRequiredObject<Entity>(transaction, HandleToObjectId(database, h), OpenMode.ForRead);
      }
      Entity[]? guides = null;
      if (guideArr != null && guideArr.Count > 0)
      {
        var list = new List<Entity>();
        foreach (var n in guideArr)
        {
          var h = PluginRuntime.JsonNodeToString(n);
          if (string.IsNullOrEmpty(h)) continue;
          list.Add(CivilObjectUtils.GetRequiredObject<Entity>(transaction, HandleToObjectId(database, h), OpenMode.ForRead));
        }
        if (list.Count > 0) guides = list.ToArray();
      }
      Entity? path = null;
      if (!string.IsNullOrEmpty(pathHandle))
        path = CivilObjectUtils.GetRequiredObject<Entity>(transaction, HandleToObjectId(database, pathHandle), OpenMode.ForRead);

      using var lofted = new LoftedSurface();
      var builder = new LoftOptionsBuilder();
      builder.Ruled = ruled;
      builder.Closed = closed;
      builder.DraftStart = draftStart;
      builder.DraftEnd = draftEnd;
      using var opts = builder.ToLoftOptions();
      lofted.CreateLoftedSurface(sections, guides, path, opts);
      using var solid = lofted.Thicken(thickness, bothSides);
      var result = AppendSolid(transaction, database, solid, null);
      // 与 EXTRUDE/REVOLVE 一致：默认删除原截面曲线（DELOBJ=1 语义），keepProfiles=true 保留
      if (!keepProfiles)
      {
        foreach (var n in crossArr)
        {
          var h = PluginRuntime.JsonNodeToString(n);
          if (string.IsNullOrEmpty(h)) continue;
          try
          {
            var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, HandleToObjectId(database, h), OpenMode.ForWrite);
            orig.Erase();
          }
          catch {
            /* by design: the entity may have been erased already */
          }
        }
      }
      return (object?)new Dictionary<string, object?> { ["loft"] = "done", ["solidHandle"] = result["handle"] };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sh) ? sh?.ToString() : null;
      if (!MutationEvidence.TryGetSolidInfo(database, vtx, solidHandle, out var volume, out var box))
        return MutationEvidence.Mark(dict, false, "lofted solid " + (solidHandle ?? "?") + " is unreadable after commit");
      var checkedProfiles = 0; var profilesMismatched = 0;
      foreach (var n in crossArr)
      {
        var h = PluginRuntime.JsonNodeToString(n);
        if (string.IsNullOrEmpty(h)) continue;
        checkedProfiles++;
        var gone = MutationEvidence.IsGone(database, vtx, h);
        if (keepProfiles ? gone : !gone) profilesMismatched++;
      }
      var ok = volume > 0 && profilesMismatched == 0 && checkedProfiles > 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "loft volume=" + volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ", profilesMismatched=" + profilesMismatched,
        new Dictionary<string, object?>
        {
          ["actualVolume"] = volume,
          ["actualProfilesChecked"] = checkedProfiles,
          ["actualProfilesMismatched"] = profilesMismatched,
          ["actualBoundingBox"] = new[] { box.MinPoint.X, box.MinPoint.Y, box.MinPoint.Z, box.MaxPoint.X, box.MaxPoint.Y, box.MaxPoint.Z },
        });
    });
  }

  public static Task<object?> CreateNurbsSurfaceAsync(JsonObject? parameters)
  {
    // 2026-08-11 新增：NURBS 自由曲面（反射确认 25.0.58 NurbSurface 带参构造 + KnotCollection.Add 可用）
    // 参数：uDegree?/vDegree? 默认3 | uCount/vCount 必填 | points:[[x,y,z]...] 必填(u优先遍历, uCount*vCount个)
    //       weights?:[double...] 默认全1 | layer?
    var uDeg = PluginRuntime.GetOptionalInt(parameters, "uDegree") ?? 3;
    var vDeg = PluginRuntime.GetOptionalInt(parameters, "vDegree") ?? 3;
    var uCnt = PluginRuntime.GetRequiredInt(parameters, "uCount");
    var vCnt = PluginRuntime.GetRequiredInt(parameters, "vCount");
    var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
    if (uDeg < 1 || vDeg < 1) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "uDegree/vDegree must be >= 1.");
    if (uCnt < uDeg + 1 || vCnt < vDeg + 1) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "uCount/uCnt must be >= degree+1.");
    var ptsArr = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (ptsArr == null || ptsArr.Count < uCnt * vCnt)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "points array must contain uCount*vCount [x,y,z] entries.");
        var nurbsInput = new List<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ctrlPts = new Point3dCollection();
      for (int i = 0; i < uCnt * vCnt; i++)
      {
        var p = ptsArr[i] as JsonArray;
        if (p == null || p.Count < 3) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "points[" + i + "] must be [x,y,z].");
        var cp = new Point3d(p[0].GetValue<double>(), p[1].GetValue<double>(), p[2].GetValue<double>());
        ctrlPts.Add(cp);
        nurbsInput.Add(cp);
      }
      var weights = new DoubleCollection();
      var wArr = PluginRuntime.GetParameter(parameters, "weights") as JsonArray;
      for (int i = 0; i < uCnt * vCnt; i++)
        weights.Add(wArr != null && i < wArr.Count ? wArr[i].GetValue<double>() : 1.0);
      // Clamped 均匀 knots：前 d+1 个 0、中间均匀、后 d+1 个 1，共 n+d+1 个
      var uKnots = BuildClampedKnots(uCnt, uDeg);
      var vKnots = BuildClampedKnots(vCnt, vDeg);
      using var surf = new Autodesk.AutoCAD.DatabaseServices.NurbSurface(uDeg, vDeg, false, uCnt, vCnt, ctrlPts, weights, uKnots, vKnots);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      if (!string.IsNullOrWhiteSpace(layerName))
        surf.LayerId = LookupUtils.GetLayerId(database, transaction, layerName, strict: true);
      var id = modelSpace.AppendEntity(surf);
      transaction.AddNewlyCreatedDBObject(surf, true);
      var created = CivilObjectUtils.GetRequiredObject<Autodesk.AutoCAD.DatabaseServices.NurbSurface>(transaction, id, OpenMode.ForRead);
      return (object?)new Dictionary<string, object?> { ["nurbsSurface"] = "done", ["handle"] = CivilObjectUtils.GetHandle(created) };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var sh = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      if (string.IsNullOrEmpty(sh)) return MutationEvidence.Mark(dict, false, "response carries no surface handle");
      if (!MutationEvidence.TryResolve(database, vtx, sh, out var ent2) || ent2 is not Autodesk.AutoCAD.DatabaseServices.NurbSurface ns)
        return MutationEvidence.Mark(dict, false, "NURBS surface missing after commit");
      var countOk = ns.NumberOfControlPointsInU == uCnt && ns.NumberOfControlPointsInV == vCnt;
      var pending = new List<Point3d>(nurbsInput);
      var unmatched = 0;
      for (var uu = 0; uu < ns.NumberOfControlPointsInU; uu++)
        for (var vv = 0; vv < ns.NumberOfControlPointsInV; vv++)
        {
          var got = ns.GetControlPointAt(uu, vv);
          var hit = -1;
          for (var k = 0; k < pending.Count; k++) if (MutationEvidence.NearPoint(pending[k], got, 1e-4)) { hit = k; break; }
          if (hit >= 0) pending.RemoveAt(hit); else unmatched++;
        }
      var ok = countOk && unmatched == 0 && pending.Count == 0;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "control net mismatch: uCount=" + ns.NumberOfControlPointsInU + " vCount=" + ns.NumberOfControlPointsInV + " unmatched=" + unmatched + " leftover=" + pending.Count,
        new Dictionary<string, object?> { ["actualControlPoints"] = ns.NumberOfControlPointsInU * ns.NumberOfControlPointsInV, ["requestedControlPoints"] = nurbsInput.Count, ["actualUnmatched"] = unmatched });
    });
  }

  private static KnotCollection BuildClampedKnots(int n, int d)
  {
    var knots = new KnotCollection();
    for (int i = 0; i <= d; i++) knots.Add(0.0);
    int mid = n - d - 1;
    for (int i = 1; i <= mid; i++) knots.Add((double)i / (mid + 1));
    for (int i = 0; i <= d; i++) knots.Add(1.0);
    return knots;
  }

  public static Task<object?> EditNurbsControlPointsAsync(JsonObject? parameters)
  {
    // 2026-08-11 新增：编辑 NURBS 曲面控制点
    // 参数：handle 必填 | moves:[[u,v,dx,dy,dz]...] 相对移动 | points:[[u,v,x,y,z]...] 绝对设置（优先）
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var ptsArr = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    var movesArr = PluginRuntime.GetParameter(parameters, "moves") as JsonArray;
    if ((ptsArr == null || ptsArr.Count == 0) && (movesArr == null || movesArr.Count == 0))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Need points or moves array.");
        var nurbsExpect = new List<(int U, int V, Point3d Want)>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var surf = CivilObjectUtils.GetRequiredObject<Autodesk.AutoCAD.DatabaseServices.NurbSurface>(transaction, id, OpenMode.ForWrite);
      int edited = 0;
      if (ptsArr != null)
      {
        foreach (var n in ptsArr)
        {
          var p = n as JsonArray;
          if (p == null || p.Count < 5) continue;
          var u = PluginRuntime.GetRequiredIntFromNode(p[0], "u"); var v = PluginRuntime.GetRequiredIntFromNode(p[1], "v");
          var abs = new Point3d(PluginRuntime.GetRequiredDoubleFromNode(p[2], "x"), PluginRuntime.GetRequiredDoubleFromNode(p[3], "y"), PluginRuntime.GetRequiredDoubleFromNode(p[4], "z"));
          surf.SetControlPointAt(u, v, abs);
          nurbsExpect.Add((u, v, abs));
          edited++;
        }
      }
      if (movesArr != null)
      {
        foreach (var n in movesArr)
        {
          var p = n as JsonArray;
          if (p == null || p.Count < 5) continue;
          var u = PluginRuntime.GetRequiredIntFromNode(p[0], "u"); var v = PluginRuntime.GetRequiredIntFromNode(p[1], "v");
          var cur = surf.GetControlPointAt(u, v);
          surf.SetControlPointAt(u, v, cur + new Vector3d(PluginRuntime.GetRequiredDoubleFromNode(p[2], "dx"), PluginRuntime.GetRequiredDoubleFromNode(p[3], "dy"), PluginRuntime.GetRequiredDoubleFromNode(p[4], "dz")));
          edited++;
        }
      }
      return (object?)new Dictionary<string, object?> { ["editNurbsControlPoints"] = "done", ["edited"] = edited };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent2) || ent2 is not Autodesk.AutoCAD.DatabaseServices.NurbSurface ns2)
        return MutationEvidence.Mark(dict, false, "NURBS surface missing after commit");
      if (nurbsExpect.Count == 0) return MutationEvidence.Mark(dict, false, "no absolute control point edits were requested (relative moves need a before/after snapshot)");
      var bad = new List<string>();
      foreach (var e in nurbsExpect)
      {
        var got = ns2.GetControlPointAt(e.U, e.V);
        if (!MutationEvidence.NearPoint(got, e.Want, 1e-4)) bad.Add("(" + e.U + "," + e.V + ")=[" + got.X + "," + got.Y + "," + got.Z + "]");
      }
      var ok = bad.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "control points did not stick: " + string.Join(" ", bad),
        new Dictionary<string, object?> { ["actualVerifiedPoints"] = nurbsExpect.Count - bad.Count, ["requestedPoints"] = nurbsExpect.Count });
    });
  }

  public static Task<object?> ThickenSurfaceAsync(JsonObject? parameters)
  {
    // 2026-08-11 新增：NURBS 曲面加厚成实体（薄壁壳）
    // 参数：handle 必填 | thickness 必填(>0) | bothSides? 默认 false
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var thickness = PluginRuntime.GetRequiredDouble(parameters, "thickness");
    var bothSides = PluginRuntime.GetOptionalBool(parameters, "bothSides") ?? false;
    if (thickness <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "thickness must be > 0.");
        double thickenArea = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      // 2026-08-11：NurbSurface → Surface 基类（兼容 LoftedSurface 等所有曲面）
      var surf = CivilObjectUtils.GetRequiredObject<Autodesk.AutoCAD.DatabaseServices.Surface>(transaction, id, OpenMode.ForRead);
      try { thickenArea = surf.GetArea(); } catch { thickenArea = -1; }
      using var solid = surf.Thicken(thickness, bothSides);
      var result = AppendSolid(transaction, database, solid, null);
      return (object?)new Dictionary<string, object?> { ["thickenSurface"] = "done", ["solidHandle"] = result["handle"] };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sv) ? sv as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no solid handle");
      if (thickenArea <= 0) return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, solidHandle, 0.0, 1e12, "thicken (surface area unknown)");
      return MutationEvidence.MarkSolidVolume(dict, database, vtx, solidHandle, thickenArea * thickness, "thicken (area x thickness)", 5e-2);
    });
  }

  public static Task<object?> SweepSolidAsync(JsonObject? parameters)
  {
    var profileHandle = PluginRuntime.GetRequiredString(parameters, "profileHandle");
    var pathHandle = PluginRuntime.GetRequiredString(parameters, "pathHandle");
        double sweepArea = -1;
    double pathLength = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var profileId = HandleToObjectId(database, profileHandle);
      var pathId = HandleToObjectId(database, pathHandle);
      var profileEnt = CivilObjectUtils.GetRequiredObject<Entity>(transaction, profileId, OpenMode.ForRead);
      using var reg = CreateRegionFromEntity(profileEnt);
      if (reg != null) sweepArea = reg.Area;
      if (reg == null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "SWEEP requires a closed profile curve.");
      var path = CivilObjectUtils.GetRequiredObject<Curve>(transaction, pathId, OpenMode.ForRead);
      pathLength = MutationEvidence.CurveLength(path);
      using var solid = new Solid3d();
      solid.CreateSweptSolid(reg, path, new SweepOptions());
      var result = AppendSolid(transaction, database, solid, null);
      var orig = CivilObjectUtils.GetRequiredObject<Entity>(transaction, profileId, OpenMode.ForRead);
      orig.UpgradeOpen(); // 2026-08-12 M5: 同事务已 ForRead, 避免双开
      orig.Erase();
      return (object?)new Dictionary<string, object?> { ["sweep"] = "done", ["solidHandle"] = result["handle"] };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sh) ? sh as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no solid handle");
      if (sweepArea <= 0 || pathLength <= 0) return MutationEvidence.Mark(dict, false, "could not measure profile/path, so the sweep cannot be verified");
      return MutationEvidence.MarkSolidVolume(dict, database, vtx, solidHandle, sweepArea * pathLength, "sweep", 2e-2);
    });
  }

    public static Task<object?> BooleanUnionAsync(JsonObject? parameters)
  {
    var handles = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
    if (handles == null || handles.Count < 2)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "booleanUnion requires at least 2 handles.");
        double unionOperandVolume = -1;
    double unionIntersectionVolume = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var solids = new List<Solid3d>();
      foreach (var n in handles)
      {
        var h = n?.GetValue<string>();
        if (string.IsNullOrEmpty(h)) continue;
        var id = HandleToObjectId(database, h);
        solids.Add(CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, id, OpenMode.ForWrite));
      }
      if (solids.Count < 2)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "booleanUnion requires at least 2 solid handles.");
      var first = solids[0];
      unionOperandVolume = 0;
      foreach (var s in solids) unionOperandVolume += s.MassProperties.Volume;
      unionIntersectionVolume = 0;
      try
      {
        using var probeA = (Solid3d)first.Clone();
        using var probeB = (Solid3d)solids[1].Clone();
        probeA.BooleanOperation(BooleanOperationType.BoolIntersect, probeB);
        unionIntersectionVolume = probeA.MassProperties.Volume;
      }
      catch { unionIntersectionVolume = -1; }
      for (int i = 1; i < solids.Count; i++)
      {
        first.BooleanOperation(BooleanOperationType.BoolUnite, solids[i]);
        solids[i].Erase(); // 布尔运算后 other 被消耗,删除残留
      }
      return (object?)new Dictionary<string, object?> { ["union"] = "done", ["handle"] = CivilObjectUtils.GetHandle(first) };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("handle", out var sh) ? sh as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no merged handle");
      if (unionOperandVolume <= 0) return MutationEvidence.Mark(dict, false, "could not measure the operands, so the union cannot be verified");
      if (unionIntersectionVolume >= 0)
      {
        var expected = unionOperandVolume - unionIntersectionVolume;
        return MutationEvidence.MarkSolidVolume(dict, database, vtx, solidHandle, expected, "union (sum - intersection)");
      }
      return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, solidHandle, unionOperandVolume * 0.0, unionOperandVolume, "union (intersection unknown, bounds only)");
    });
  }


    public static Task<object?> BooleanSubtractAsync(JsonObject? parameters)
  {
    var mainHandle = PluginRuntime.GetRequiredString(parameters, "mainHandle");
    var toolHandle = PluginRuntime.GetRequiredString(parameters, "toolHandle");
        double subtractVolume = -1;
    double subtractIntersection = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var main = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, HandleToObjectId(database, mainHandle), OpenMode.ForWrite);
      var tool = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, HandleToObjectId(database, toolHandle), OpenMode.ForWrite);
      subtractVolume = main.MassProperties.Volume;
      subtractIntersection = 0;
      try
      {
        using var probeA = (Solid3d)main.Clone();
        using var probeB = (Solid3d)tool.Clone();
        probeA.BooleanOperation(BooleanOperationType.BoolIntersect, probeB);
        subtractIntersection = probeA.MassProperties.Volume;
      }
      catch { subtractIntersection = -1; }
      main.BooleanOperation(BooleanOperationType.BoolSubtract, tool);
      tool.Erase(); // 布尔运算后 tool 被消耗
      return (object?)new Dictionary<string, object?> { ["subtract"] = mainHandle };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (subtractVolume <= 0) return MutationEvidence.Mark(dict, false, "could not measure the main solid, so the subtraction cannot be verified");
      if (subtractIntersection >= 0)
      {
        var expected = subtractVolume - subtractIntersection;
        if (expected <= 1e-9) return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, mainHandle, 0.0, 1e-6, "subtract (tool covers the main solid)");
        return MutationEvidence.MarkSolidVolume(dict, database, vtx, mainHandle, expected, "subtract (main - intersection)");
      }
      return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, mainHandle, subtractVolume * 0.0, subtractVolume, "subtract (intersection unknown, bounds only)");
    });
  }


  public static Task<object?> Move3dAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var dx = PluginRuntime.GetRequiredDouble(parameters, "dx");
    var dy = PluginRuntime.GetRequiredDouble(parameters, "dy");
    var dz = PluginRuntime.GetRequiredDouble(parameters, "dz");
    var matrix = Matrix3d.Displacement(new Vector3d(dx, dy, dz));
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return (object?)new Dictionary<string, object?> { ["move3d"] = handle, ["dx"] = dx, ["dy"] = dy, ["dz"] = dz };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  public static Task<object?> Mirror3dAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var p1x = PluginRuntime.GetRequiredDouble(parameters, "p1x"); var p1y = PluginRuntime.GetRequiredDouble(parameters, "p1y"); var p1z = PluginRuntime.GetRequiredDouble(parameters, "p1z");
    var p2x = PluginRuntime.GetRequiredDouble(parameters, "p2x"); var p2y = PluginRuntime.GetRequiredDouble(parameters, "p2y"); var p2z = PluginRuntime.GetRequiredDouble(parameters, "p2z");
    var p1 = new Point3d(p1x, p1y, p1z);
    var p2 = new Point3d(p2x, p2y, p2z);
    // 以 p1-p2 线段为镜像轴(XY 平面内)
    var mirrorVec = (p2 - p1).GetNormal();
    var normal = mirrorVec.CrossProduct(Vector3d.ZAxis).GetNormal();
    var plane = new Plane(p1, normal);
    var matrix = Matrix3d.Mirroring(plane);
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return (object?)new Dictionary<string, object?> { ["mirror3d"] = handle };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  public static Task<object?> Rotate3dAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var ax = PluginRuntime.GetRequiredDouble(parameters, "ax"); var ay = PluginRuntime.GetRequiredDouble(parameters, "ay"); var az = PluginRuntime.GetRequiredDouble(parameters, "az");
    var bx = PluginRuntime.GetRequiredDouble(parameters, "bx"); var by = PluginRuntime.GetRequiredDouble(parameters, "by"); var bz = PluginRuntime.GetRequiredDouble(parameters, "bz");
    var angleDeg = PluginRuntime.GetRequiredDouble(parameters, "angle");
    var axisStart = new Point3d(ax, ay, az);
    var axisEnd = new Point3d(bx, by, bz);
    var axis = (axisEnd - axisStart).GetNormal();
    var matrix = Matrix3d.Rotation(angleDeg * Math.PI / 180.0, axis, axisStart);
    Point3d[] probes = Array.Empty<Point3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      if (!MutationEvidence.TryGetObjectId(database, handle, out var id))
        return new Dictionary<string, object?> { ["error"] = "not found", ["handle"] = handle };
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
      MutationEvidence.TryGetProbePoints(ent, out probes);
      ent.TransformBy(matrix);
      return (object?)new Dictionary<string, object?> { ["rotate3d"] = handle, ["angle"] = angleDeg };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      return MutationEvidence.VerifyTransform(dict, database, vtx, handle, matrix, probes);
    });
  }

  public static Task<object?> Array3dAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var type = PluginRuntime.GetRequiredString(parameters, "type"); // rect | polar
    var count = PluginRuntime.GetRequiredInt(parameters, "count");
    var rows = PluginRuntime.GetOptionalInt(parameters, "rows") ?? 1;
    var cols = PluginRuntime.GetOptionalInt(parameters, "cols") ?? 1;
    var levels = PluginRuntime.GetOptionalInt(parameters, "levels") ?? 1;
    var dx = PluginRuntime.GetOptionalDouble(parameters, "dx") ?? 1.0;
    var dy = PluginRuntime.GetOptionalDouble(parameters, "dy") ?? 1.0;
    var dz = PluginRuntime.GetOptionalDouble(parameters, "dz") ?? 1.0;
        Point3d[] a3Probes = Array.Empty<Point3d>();
    var a3Placed = new List<Matrix3d>();
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      MutationEvidence.TryGetProbePoints(ent, out a3Probes);
      var newHandles = new List<string>();
      if (type == "polar")
      {
        // 绕 Z 轴(过原点)旋转 count 份
        for (int i = 1; i < count; i++)
        {
          var angle = (Math.PI * 2.0 * i) / count;
          var clone = (Entity)ent.Clone();
          var a3m = Matrix3d.Rotation(angle, Vector3d.ZAxis, Point3d.Origin);
          clone.TransformBy(a3m);
          a3Placed.Add(a3m);
          var newId = modelSpace.AppendEntity(clone);
          transaction.AddNewlyCreatedDBObject(clone, true);
          newHandles.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead)));
        }
      }
      else
      {
        for (int l = 0; l < levels; l++)
          for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
              if (l == 0 && r == 0 && c == 0) continue;
              var clone = (Entity)ent.Clone();
              var a3m2 = Matrix3d.Displacement(new Vector3d(dx * c, dy * r, dz * l));
              clone.TransformBy(a3m2);
              a3Placed.Add(a3m2);
              var newId = modelSpace.AppendEntity(clone);
              transaction.AddNewlyCreatedDBObject(clone, true);
              newHandles.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<Entity>(transaction, newId, OpenMode.ForRead)));
            }
      }
      return (object?)new Dictionary<string, object?> { ["array3d"] = handle, ["createdHandles"] = newHandles };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (a3Probes.Length == 0) return MutationEvidence.Mark(dict, false, "no probe points were captured before arraying");
      var handles = dict.TryGetValue("createdHandles", out var hv) ? hv as System.Collections.Generic.List<string> : null;
      if (handles == null) return MutationEvidence.Mark(dict, false, "response carries no createdHandles list");
      var problems = new List<string>();
      var checkedCount = 0;
      foreach (var h in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, h, out var clone) || clone == null) { problems.Add(h + "(missing)"); continue; }
        if (!MutationEvidence.TryGetProbePoints(clone, out var afterPts)) { problems.Add(h + "(unreadable)"); continue; }
        var matched = false;
        foreach (var mtx in a3Placed)
        {
          var okAll = afterPts.Length == a3Probes.Length;
          if (okAll) for (var i = 0; i < afterPts.Length; i++) if (!MutationEvidence.NearPoint(a3Probes[i].TransformBy(mtx), afterPts[i], 1e-4)) { okAll = false; break; }
          if (okAll) { matched = true; break; }
        }
        if (matched) checkedCount++; else problems.Add(h + "(not in any requested slot)");
      }
      var ok = problems.Count == 0 && checkedCount == handles.Count && handles.Count > 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : string.Join("; ", problems),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualCreated"] = handles.Count });
    });
  }

  public static Task<object?> SliceSolidAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var p1x = PluginRuntime.GetRequiredDouble(parameters, "p1x"); var p1y = PluginRuntime.GetRequiredDouble(parameters, "p1y");
    var p2x = PluginRuntime.GetRequiredDouble(parameters, "p2x"); var p2y = PluginRuntime.GetRequiredDouble(parameters, "p2y");
    var p3x = PluginRuntime.GetRequiredDouble(parameters, "p3x"); var p3y = PluginRuntime.GetRequiredDouble(parameters, "p3y");
    // 2026-10-29: the first version read only x/y and pinned every point to z=0, so the "plane"
    // through three points in the XY plane WAS the XY plane -- an arbitrary cut was impossible.
    var p1z = PluginRuntime.GetOptionalDouble(parameters, "p1z") ?? 0;
    var p2z = PluginRuntime.GetOptionalDouble(parameters, "p2z") ?? 0;
    var p3z = PluginRuntime.GetOptionalDouble(parameters, "p3z") ?? 0;
    var keepBoth = PluginRuntime.GetOptionalBool(parameters, "keepBoth") ?? false;
        double sliceVolumeBefore = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var solid = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, id, OpenMode.ForWrite);
      var p1 = new Point3d(p1x, p1y, p1z);
      var p2 = new Point3d(p2x, p2y, p2z);
      var p3 = new Point3d(p3x, p3y, p3z);
      var n1 = p2 - p1;
      var n2 = p3 - p1;
      var normal = n1.CrossProduct(n2);
      if (normal.Length < 1e-9)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "sliceSolid: the three points are collinear, they do not define a plane.");
      var plane = new Plane(p1, p2, p3);
      sliceVolumeBefore = solid.MassProperties.Volume;
      if (keepBoth)
      {
        // Slice(plane, true) returns the other half as a memory object; both halves end up in the drawing.
        var other = solid.Slice(plane, true);
        if (other != null)
        {
          var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
          var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
          var newId = modelSpace.AppendEntity(other);
          transaction.AddNewlyCreatedDBObject(other, true);
          var created = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, newId, OpenMode.ForRead);
          return (object?)new Dictionary<string, object?>
          {
            ["slice"] = handle,
            ["createdHandle"] = CivilObjectUtils.GetHandle(created),
            ["normal"] = new[] { Math.Round(normal.X, 9), Math.Round(normal.Y, 9), Math.Round(normal.Z, 9) },
          };
        }
      }
      else
      {
        solid.Slice(plane);
      }
      return (object?)new Dictionary<string, object?>
      {
        ["slice"] = handle,
        ["normal"] = new[] { Math.Round(normal.X, 9), Math.Round(normal.Y, 9), Math.Round(normal.Z, 9) },
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!keepBoth) return MutationEvidence.MarkSolidVolumeBetween(dict, database, vtx, handle, 0.0, sliceVolumeBefore > 0 ? sliceVolumeBefore : 1e12, "slice (one half kept)");
      var createdHandle = dict.TryGetValue("createdHandle", out var ch) ? ch as string : null;
      if (string.IsNullOrEmpty(createdHandle)) return MutationEvidence.Mark(dict, false, "keepBoth was requested but no second handle came back");
      if (sliceVolumeBefore <= 0) return MutationEvidence.Mark(dict, false, "could not measure the solid before slicing");
      if (!MutationEvidence.TryGetSolidInfo(database, vtx, handle, out var v1, out _) || !MutationEvidence.TryGetSolidInfo(database, vtx, createdHandle, out var v2, out _))
        return MutationEvidence.Mark(dict, false, "one of the two halves is unreadable after commit");
      var sum = v1 + v2;
      var ok = System.Math.Abs(sum - sliceVolumeBefore) <= System.Math.Max(5e-3 * sliceVolumeBefore, 1e-6);
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "halves add up to " + sum + ", the solid was " + sliceVolumeBefore,
        new Dictionary<string, object?> { ["actualVolume"] = sum, ["expectedVolume"] = sliceVolumeBefore, ["actualHalfVolumes"] = new[] { v1, v2 } });
    });
  }

  public static Task<object?> SectionPlaneAsync(JsonObject? parameters)
  {
    // 2026-10-10 6.2 API 化：原走 _.SECTIONPLANE 命令 → 真 API Section（同步返回）
    return EditCommands.SectionPlaneGeoAsync(parameters);
  }

  public static Task<object?> InterferenceCheckAsync(JsonObject? parameters)
  {
    var handle1 = PluginRuntime.GetRequiredString(parameters, "handle1");
    var handle2 = PluginRuntime.GetRequiredString(parameters, "handle2");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var s1 = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, HandleToObjectId(database, handle1), OpenMode.ForRead);
      var s2 = CivilObjectUtils.GetRequiredObject<Solid3d>(transaction, HandleToObjectId(database, handle2), OpenMode.ForRead);
      var interferes = s1.CheckInterference(s2);
      return (object?)new Dictionary<string, object?> { ["interference"] = interferes };
    });
  }

  public static Task<object?> ConvertToSurfaceAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    // 2026-10-10 6.2 API 化：原走 `_.CONVTOSURFACE` 命令（投递即返回、无结果）→ 改真 API `Surface.CreateFrom(Entity)`
    // 实测（api-inspect 25.0.58）：Surface.CreateFrom(Entity) 存在。
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
      var src = CivilObjectUtils.GetRequiredObject<Entity>(transaction, HandleToObjectId(database, handle), OpenMode.ForRead);
      using var surface = Autodesk.AutoCAD.DatabaseServices.Surface.CreateFrom(src);
      if (surface == null)
        throw new JsonRpcDispatchException("CIVIL3D.CONVERSION_FAILED", Loc.Tk("error.convToSurfaceFailed"));
      modelSpace.AppendEntity(surface);
      transaction.AddNewlyCreatedDBObject(surface, true);
      return (object?)new Dictionary<string, object?>
      {
        ["sourceHandle"] = handle,
        ["surfaceType"] = surface.GetType().Name,
        ["surfaceHandle"] = surface.Handle.ToString(),
        ["status"] = "created",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var sh = dict.TryGetValue("surfaceHandle", out var sv) ? sv as string : null;
      if (string.IsNullOrEmpty(sh)) return MutationEvidence.Mark(dict, false, "response carries no surface handle");
      if (!MutationEvidence.TryResolve(database, vtx, sh, out var created) || created == null)
        return MutationEvidence.Mark(dict, false, "converted surface is missing after commit");
      var isSurface = created is Autodesk.AutoCAD.DatabaseServices.Surface;
      var sourceAlive = !MutationEvidence.IsGone(database, vtx, handle);
      var ok = isSurface && sourceAlive;
      return MutationEvidence.Mark(dict, ok, ok ? null : "created=" + created.GetType().Name + ", sourceAlive=" + sourceAlive,
        new Dictionary<string, object?> { ["actualType"] = created.GetType().Name, ["actualSourceAlive"] = sourceAlive });
    });
  }

  public static Task<object?> ConvertToSolidAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    // 2026-10-10 6.2 API 化：原走 `_.CONVTOSOLID` 命令（投递即返回、无结果）→ Region.CreateFromCurves + Solid3d.Extrude（同步返回）
        double profileArea = -1;
    double convertThickness = -1;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      // 25.0.58 无 Entity/Curve.Thickness（API 精简），故高度由 height 指定（缺省 1.0）
      var thickness = PluginRuntime.GetOptionalDouble(parameters, "height") ?? 1.0;
      convertThickness = thickness;
      using var reg = CreateRegionFromEntity(ent);
      if (reg != null) profileArea = reg.Area;
      if (reg == null)
        throw new JsonRpcDispatchException("CIVIL3D.CONVERSION_FAILED", Loc.Tk("error.convToSolidFailed"));
      if (System.Math.Abs(thickness) < 1e-9)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", Loc.Tk("error.heightZero"));
      using var solid = new Solid3d();
      solid.Extrude(reg, thickness, 0.0);
      var result = AppendSolid(transaction, database, solid, null);
      return (object?)new Dictionary<string, object?>
      {
        ["sourceHandle"] = handle,
        ["solidHandle"] = result["handle"],
        ["height"] = thickness,
        ["note"] = PluginRuntime.GetOptionalDouble(parameters, "height") == null ? "No height given; extruded with the default 1.0" : null,
        ["method"] = "geometry",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var solidHandle = dict.TryGetValue("solidHandle", out var sh) ? sh as string : null;
      if (string.IsNullOrEmpty(solidHandle)) return MutationEvidence.Mark(dict, false, "response carries no solid handle");
      return MutationEvidence.MarkSolidVolume(dict, database, vtx, solidHandle, profileArea * System.Math.Abs(convertThickness), "convertToSolid");
    });
  }

  public static Task<object?> RenderSceneAsync(JsonObject? parameters)
  {
    // 2026-08-07 P1-5: App.Invoke 后台线程全坏 → SendStringToExecute 入队;返回语义变化:无同步结果。
    return CivilExecution.ExecuteInCommandContextAsync(async () =>
    {
      var doc = App.DocumentManager.MdiActiveDocument;
      if (doc == null) return (object?)new Dictionary<string, object?> { ["error"] = "no active document" };
      var lisp = "(command \"_.RENDER\")";
      doc.SendStringToExecute(lisp + " ", true, false, false);
      return (object?)new Dictionary<string, object?> { ["render"] = "started", ["status"] = "queued", ["note"] = "Command queued (asynchronous; no synchronous result)" };
    });
  }

  public static Task<object?> AssignMaterialAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var materialName = PluginRuntime.GetRequiredString(parameters, "materialName");
    // 2026-12-15：提交后回读 —— 实体的 Material 字段必须等于请求值
    var assignedHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForWrite);
      try { ent.Material = materialName; }
      catch (Autodesk.AutoCAD.Runtime.Exception ex) { throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "assignMaterial could not set material '" + materialName + "' on entity " + handle + " (" + ex.ErrorStatus + "). Use a material that exists in this drawing (e.g. Global or ByLayer)."); }
      assignedHandle = CivilObjectUtils.GetHandle(ent);
      return (object?)new Dictionary<string, object?> { ["material"] = materialName };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, assignedHandle, out var ent))
        return MutationEvidence.Mark(dict, false, "entity " + assignedHandle + " not found after commit");
      var actual = (ent as Entity)?.Material ?? "";
      var ok = string.Equals(actual, materialName, StringComparison.OrdinalIgnoreCase);
      return MutationEvidence.Mark(dict, ok, ok ? null : "available .Material reads '" + actual + "', expected '" + materialName + "'",
        new Dictionary<string, object?> { ["actualMaterial"] = actual });
    });
  }

  // 2026-08-07 P1: 切换视觉样式(VSCURRENT 命令,后台线程安全入队)
  public static Task<object?> SetVisualStyleAsync(JsonObject? parameters)
  {
    var style = PluginRuntime.GetRequiredString(parameters, "style");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var opt = style.ToLowerInvariant() switch
      {
        "xray" or "x射线" or "x-ray" or "x光" => "_X",
        "wireframe" or "线框" or "3d线框" => "_3",
        "2dwireframe" or "2d线框" or "二维线框" => "_2",
        "hidden" or "隐藏" or "三维隐藏" => "_H",
        "realistic" or "真实" => "_R",
        "conceptual" or "概念" => "_C",
        "shaded" or "着色" => "_S",
        "shadededges" or "带边缘着色" or "着色带边缘" => "_E",
        "gray" or "灰度" or "灰度渐变" => "_G",
        "sketchy" or "勾画" => "_K",
        _ => style
      };
      doc.Editor.WriteMessage("\n" + Loc.Tk("status.visualStyleQueued", ("style", opt)));
      doc.SendStringToExecute("VSCURRENT " + opt + " ", true, false, false);
      LastRequestedVisualStyle = style;
      return (object?)new Dictionary<string, object?> { ["style"] = style, ["command"] = "VSCURRENT " + opt, ["note"] = "Command queued; it takes effect shortly (read it back with getVisualStyle)" };
    });
  }

  // 2026-10-10 (批次6.3): 视觉样式回读通道。
  // setVisualStyle 走命令投递(入队、无同步结果)，这里提供对应的读回：
  //   ① 优先读 VSCURRENT 系统变量(若当前 CAD 支持)；② 否则回退到“最近一次请求的样式”——
  //   至少让 AI/用户能区分“投递了什么”与“当前是否可用回读”。
  private static string? LastRequestedVisualStyle;

  public static Task<object?> GetVisualStyleAsync(JsonObject? parameters)
  {
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      object? vscurrent = null;
      string? readError = null;
      try { vscurrent = App.GetSystemVariable("VSCURRENT"); }
      catch (System.Exception ex) { readError = ex.Message; }
      var readable = vscurrent != null && !(vscurrent is string s && s.Length == 0);
      return (object?)new Dictionary<string, object?>
      {
        ["visualStyle"] = readable ? vscurrent!.ToString() : null,
        ["source"] = readable ? "VSCURRENT" : "unavailable",
        ["readError"] = readError,
        ["lastRequestedStyle"] = LastRequestedVisualStyle,
        ["note"] = readable ? null : "VSCURRENT is not exposed in this CAD build, so the actual visual style cannot be read back. lastRequestedStyle shows the most recent setVisualStyle request (the command is dispatched asynchronously and may not have taken effect yet).",
      };
    });
  }

  // 2026-08-07 P1: 按图层枚举 ModelSpace 实体(含坐标)- CASS 高程点/范围线导出场景
  public static Task<object?> GetEntitiesByLayerAsync(JsonObject? parameters)
  {
    var layer = PluginRuntime.GetRequiredString(parameters, "layer");
    var maxCount = PluginRuntime.GetOptionalCount(parameters) ?? 500;
    // 2026-08-10: offset 分页--配合 maxCount 分批取全量(原来只能取前 N 条,大图层数据拿不全)
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    // 2026-08-13: z 范围过滤（服务端筛异常点，AI 不用拉全量被截断）——如 minZ=-1 maxZ=3 找异常低点
    var minZ = PluginRuntime.GetOptionalDouble(parameters, "minZ");
    var maxZ = PluginRuntime.GetOptionalDouble(parameters, "maxZ");
    // 2026-11-18 P35: 客户拿不到"这层到底有多少个"就只能一页页翻到 hasMore=false。
    // 默认做一次全量计数（一个图层扫描一遍）；超大图可传 includeTotal:false 只取本页。
    var includeTotal = PluginRuntime.GetOptionalBool(parameters, "includeTotal") ?? true;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      // 2026-11-16 P10: 图层不存在时必须说出来。以前按名过滤模型空间，
      //   拼错图层名和"图层是空的"返回完全一样的 {count:0, entities:[]}，
      //   客户/面板 AI 会得出"这图层没东西"的错误结论。
      var layerTable = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
      var allLayers = new List<string>();
      var layerExists = false;
      if (layerTable != null)
      {
        foreach (ObjectId lid in layerTable)
        {
          var ltr = transaction.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
          if (ltr == null) continue;
          allLayers.Add(ltr.Name);
          if (string.Equals(ltr.Name, layer, StringComparison.OrdinalIgnoreCase)) layerExists = true;
        }
      }
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var results = new List<Dictionary<string, object?>>();
      // 2026-11-18 P35: 旧实现凑够 maxCount 就 break —— 于是 matchedCount 永远等于"本页条数"，
      // 客户无法知道这层实际有多少、要翻几页。现在扫一遍：计数走全量，行只收集 [offset, offset+maxCount)。
      var matchedOnLayer = 0;      // 该图层上的实体总数（不含 z 过滤）
      var matchedAfterFilters = 0; // 套用 minZ/maxZ 之后的实体总数（= 分页空间的大小）
      var collectedThrough = offset + maxCount;
      foreach (ObjectId id in ms!)
      {
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null || ent.Layer != layer) continue;
        matchedOnLayer++;

        Point3d? pos = null;
        if (minZ != null || maxZ != null)
        {
          pos = GetEntityPosition(ent);
          if (pos == null) continue; // 无位置实体在 z 过滤下跳过（无法判断 z）
          if (minZ != null && pos.Value.Z < minZ.Value) continue;
          if (maxZ != null && pos.Value.Z > maxZ.Value) continue;
        }
        matchedAfterFilters++;

        var index = matchedAfterFilters - 1;             // 过滤后序列里的下标
        if (index < offset) continue;                    // offset 之前不取
        if (index >= collectedThrough)                     // 本页之外：只要计数，不必收集
        {
          if (!includeTotal) break;                        // 明确不要总量时提前收工
          continue;
        }
        if (results.Count >= maxCount) continue;

        var info = new Dictionary<string, object?>
        {
          ["handle"] = ent.Handle.ToString(),
          ["type"] = ent.GetRXClass().Name,
          ["layer"] = ent.Layer
        };
        if (pos == null) pos = GetEntityPosition(ent);
        if (pos != null) { info["x"] = pos.Value.X; info["y"] = pos.Value.Y; info["z"] = pos.Value.Z; }
        if (ent is DBText t1) info["text"] = t1.TextString;
        else if (ent is MText t2) info["text"] = t2.Contents;
        results.Add(info);
      }
      // 2026-11-17 P24: 自己按字节预算裁（保留前 N 条，翻页顺序不变），不交给 ResultSummarizer 切半
      var bulkBudget = BulkResponse.ResolveBudget(parameters);
      var (keptCount, byteLimited) = BulkResponse.Trim(results, bulkBudget);
      var nextOffset = offset + keptCount;
      var total = includeTotal ? matchedAfterFilters : -1;
      return (object?)new Dictionary<string, object?>
      {
        ["count"] = results.Count,
        ["returnedCount"] = keptCount,
        // 2026-11-18 P35: 「选到多少」和「这次给你多少」必须分开（P25 教训）
        ["matchedCount"] = total,
        ["matchedOnLayerCount"] = includeTotal ? matchedOnLayer : -1,
        ["totalKnown"] = includeTotal,
        ["offsetApplied"] = offset,
        ["nextOffset"] = nextOffset,
        ["hasMore"] = includeTotal ? nextOffset < matchedAfterFilters : results.Count >= maxCount,
        ["byteLimited"] = byteLimited,
        ["responseByteBudget"] = bulkBudget,
        ["filtersApplied"] = new Dictionary<string, object?>
        {
          ["minZ"] = minZ,
          ["maxZ"] = maxZ,
          ["includeTotal"] = includeTotal,
        },
        ["layerExists"] = layerExists,
        ["layerName"] = layer,
        ["similarLayers"] = layerExists ? null : (allLayers.Count == 0 ? new List<string>() : allLayers
          .Where(n => n.IndexOf(layer, StringComparison.OrdinalIgnoreCase) >= 0)
          .OrderBy(n => n).Take(8).ToList()),
        ["hint"] = layerExists ? null : $"Layer '{layer}' does not exist in this drawing ({allLayers.Count} layers total); similarLayers shows the closest names — check the spelling before assuming the layer is empty.",
        ["offset"] = offset,
        ["truncated"] = (includeTotal ? nextOffset < matchedAfterFilters : results.Count >= maxCount) || byteLimited,
        ["entities"] = results
      };
    });
  }

  // 2026-08-07 P1: 按块名枚举 ModelSpace 块参照(含插入点坐标)- CASS 高程点块场景
  public static Task<object?> GetEntitiesByBlockAsync(JsonObject? parameters)
  {
    var block = PluginRuntime.GetRequiredString(parameters, "blockName");
    var maxCount = PluginRuntime.GetOptionalCount(parameters) ?? 500;
    // 2026-11-17 P24: 补 offset —— 以前只有 maxCount，块参照超过预算就只能靠猜下一页
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var results = new List<Dictionary<string, object?>>();
      var skippedMatches = 0;
      foreach (ObjectId id in ms!)
      {
        if (results.Count >= maxCount) break;
        if (transaction.GetObject(id, OpenMode.ForRead, false) is BlockReference br && br.Name == block)
        {
          if (skippedMatches++ < offset) continue;
          results.Add(new Dictionary<string, object?>
          {
            ["handle"] = br.Handle.ToString(),
            ["type"] = "BlockReference",
            ["layer"] = br.Layer,
            ["x"] = br.Position.X,
            ["y"] = br.Position.Y,
            ["z"] = br.Position.Z
          });
        }
      }
      // 2026-11-16 P12: 块名写错同样要自证（以前和"块确实没有实例"一样返回 count:0）
      var blockExists = false;
      var similarBlocks = new List<string>();
      {
        var blockTable = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
        var allBlockNames = new List<string>();
        if (blockTable != null)
        {
          foreach (ObjectId bid in blockTable)
          {
            var btr = transaction.GetObject(bid, OpenMode.ForRead) as BlockTableRecord;
            if (btr == null) continue;
            allBlockNames.Add(btr.Name);
            if (string.Equals(btr.Name, block, StringComparison.OrdinalIgnoreCase)) blockExists = true;
          }
        }
        if (!blockExists)
          similarBlocks = allBlockNames.Where(n => n.IndexOf(block, StringComparison.OrdinalIgnoreCase) >= 0).Take(8).ToList();
      }
      // 2026-11-17 P24: 字节预算 + 翻页指针（同 getEntitiesByLayer）
      var reachedMax = results.Count >= maxCount;
      var bulkBudget = BulkResponse.ResolveBudget(parameters);
      var (keptCount, byteLimited) = BulkResponse.Trim(results, bulkBudget);
      return (object?)new Dictionary<string, object?>
      {
        ["count"] = results.Count,
        ["returnedCount"] = keptCount,
        ["offset"] = offset,
        ["nextOffset"] = offset + keptCount,
        ["hasMore"] = reachedMax || byteLimited,
        ["byteLimited"] = byteLimited,
        ["responseByteBudget"] = bulkBudget,
        ["truncated"] = reachedMax || byteLimited,
        ["blockExists"] = blockExists,
        ["blockName"] = block,
        ["similarBlocks"] = similarBlocks,
        ["hint"] = blockExists ? null : $"Block definition '{block}' does not exist in this drawing; similarBlocks lists the closest names.",
        ["entities"] = results
      };
    });
  }

  // 2026-11-15: 读「块定义内部」图元几何——标准图/图签类图纸的详图线条常在块定义里，
  //   模型空间枚举（getEntitiesByLayer / getEntitiesByBlock）只能看到块参照，块内一条线都拿不到。
  //   复用 EntityReaders.Read：直线 start/end、多段线 vertices(含 bulge)、圆弧/圆/填充/标注全覆盖。
  //   嵌套块参照原样返回（name/position/rotation），客户端可再按 blockName 递归取下一层。
  public static Task<object?> GetBlockDefinitionGeometryAsync(JsonObject? parameters)
  {
    var blockName = PluginRuntime.GetRequiredString(parameters, "blockName");
    var maxCount = PluginRuntime.GetOptionalCount(parameters) ?? 200;
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      if (bt == null || !bt.Has(blockName))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "Block definition not found: " + blockName);
      var btr = transaction.GetObject(bt[blockName], OpenMode.ForRead) as BlockTableRecord;
      if (btr == null)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "Block definition unreadable: " + blockName);

      var results = new List<Dictionary<string, object?>>();
      int total = 0, skipped = 0;
      foreach (ObjectId id in btr)
      {
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null || ent.IsErased) continue;
        total++;
        if (skipped++ < offset) continue;
        if (results.Count >= maxCount) continue;
        results.Add(EntityReaders.Read(ent, transaction)); // 完整几何，字段与 getEntityInfo 一致
      }

      // 2026-11-17 P24: 块内几何单条就很大（含 vertices），必须自己按字节裁
      var bulkBudget = BulkResponse.ResolveBudget(parameters);
      var (keptCount, byteLimited) = BulkResponse.Trim(results, bulkBudget);
      var result = new Dictionary<string, object?>
      {
        ["blockName"] = blockName,
        ["isAnonymous"] = btr.IsAnonymous,
        ["isDynamicBlock"] = btr.IsDynamicBlock,
        ["basePoint"] = new Dictionary<string, object?> { ["x"] = btr.Origin.X, ["y"] = btr.Origin.Y, ["z"] = btr.Origin.Z },
        ["total"] = total,
        ["offset"] = offset,
        ["count"] = results.Count,
        ["returnedCount"] = keptCount,
        ["nextOffset"] = offset + keptCount,
        ["hasMore"] = offset + keptCount < total,
        ["byteLimited"] = byteLimited,
        ["responseByteBudget"] = bulkBudget,
        ["truncated"] = offset + results.Count < total,
        ["entities"] = results
      };
      if (results.Count == 0) result["emptyReason"] = total == 0
        ? "block definition '" + blockName + "' contains no entity"
        : "offset " + offset + " is at or past the block's total of " + total + " entity(ies)";
      return (object?)result;
    });
  }

  // 2026-08-07 P1: 选中集完整几何快照(跨图纸重建 / 复杂任务防丢选中)
  // 2026-08-07 框架: 数据出口--选中集完整几何写文件(大数据不经过 LLM 上下文,AI readFile 摘要)
  // 2026-08-08: 程序化选中--把指定 handle 设为 CAD 当前选择集(用户能看到虚线选中)
  // 2026-08-19: batch read block attributes by layer (getBlocksByLayer)
  // why: getEntitiesByLayer returns coords/text only, NOT block attrs;
  //      getBlockInfo reads attrs but ONE handle per call (758 points => 60+ calls).
  //      this returns all blocks on a layer with attrs in ONE call.
  public static Task<object?> GetBlocksByLayerAsync(JsonObject? parameters)
  {
    var layer = PluginRuntime.GetRequiredString(parameters, "layer");
    var maxCount = PluginRuntime.GetOptionalCount(parameters) ?? 500;
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    var blockName = PluginRuntime.GetOptionalString(parameters, "blockName"); // optional filter
    var minZ = PluginRuntime.GetOptionalDouble(parameters, "minZ");
    var maxZ = PluginRuntime.GetOptionalDouble(parameters, "maxZ");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var results = new List<Dictionary<string, object?>>();
      int skipped = 0;
      foreach (ObjectId id in ms!)
      {
        if (results.Count >= maxCount) break;
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null || ent.Layer != layer) continue;
        if (ent is not BlockReference br) continue;
        if (!string.IsNullOrEmpty(blockName) && br.Name != blockName) continue;
        if (skipped++ < offset) continue;
        if (minZ != null || maxZ != null)
        {
          var z = br.Position.Z;
          if (minZ != null && z < minZ.Value) continue;
          if (maxZ != null && z > maxZ.Value) continue;
        }
        var info = new Dictionary<string, object?>
        {
          ["handle"] = br.Handle.ToString(),
          ["type"] = "BlockReference",
          ["layer"] = br.Layer,
          ["blockName"] = br.Name,
          ["x"] = br.Position.X,
          ["y"] = br.Position.Y,
          ["z"] = br.Position.Z,
          ["rotation"] = br.Rotation,
        };
        // attributes (ATTRIB tag/text) - elevation often stored here
        var atts = new List<Dictionary<string, object?>>();
        foreach (ObjectId attId in br.AttributeCollection)
        {
          var att = transaction.GetObject(attId, OpenMode.ForRead, false) as AttributeReference;
          if (att == null) continue;
          atts.Add(new Dictionary<string, object?> { ["tag"] = att.Tag, ["text"] = att.TextString });
        }
        info["attributes"] = atts;
        // block definition texts (some CAD point blocks store value in def text)
        var defTexts = new List<string>();
        var btr = transaction.GetObject(br.BlockTableRecord, OpenMode.ForRead, false) as BlockTableRecord;
        if (btr != null)
        {
          foreach (ObjectId eid in btr)
          {
            var e = transaction.GetObject(eid, OpenMode.ForRead, false) as Entity;
            if (e == null) continue;
            if (e is DBText dt) defTexts.Add(dt.TextString);
            else if (e is MText mt) defTexts.Add(mt.Contents);
          }
        }
        info["blockTexts"] = defTexts;
        results.Add(info);
      }
      var reachedMax = results.Count >= maxCount;
      var matchedBeforeOffset = skipped;
      var bulkBudget = BulkResponse.ResolveBudget(parameters);
      var (keptCount, byteLimited) = BulkResponse.Trim(results, bulkBudget);
      var result = new Dictionary<string, object?>
      {
        ["count"] = results.Count,
        ["returnedCount"] = keptCount,
        ["offset"] = offset,
        ["nextOffset"] = offset + keptCount,
        ["hasMore"] = reachedMax || byteLimited,
        ["byteLimited"] = byteLimited,
        ["responseByteBudget"] = bulkBudget,
        ["truncated"] = reachedMax || byteLimited,
        ["blocks"] = results
      };
      if (results.Count == 0)
      {
        var layerTable = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
        var layerExists = false;
        var similarLayers = new List<string>();
        if (layerTable != null)
        {
          foreach (ObjectId lid in layerTable)
          {
            var ltr = transaction.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
            if (ltr == null) continue;
            if (string.Equals(ltr.Name, layer, StringComparison.OrdinalIgnoreCase)) layerExists = true;
            else if (ltr.Name.IndexOf(layer, StringComparison.OrdinalIgnoreCase) >= 0) similarLayers.Add(ltr.Name);
          }
        }
        result["similarLayers"] = similarLayers.Take(8).ToList();
        result["emptyReason"] = !layerExists
          ? "layer '" + layer + "' does not exist in this drawing (similarLayers lists the closest names) - a typo here returns 0 blocks and looks like an empty layer"
          : offset > 0 && matchedBeforeOffset > 0
            ? "offset " + offset + " is past the last matching block reference (" + matchedBeforeOffset + " matched before offset)"
            : !string.IsNullOrEmpty(blockName) || minZ != null || maxZ != null
              ? "layer '" + layer + "' has no block reference matching the blockName / Z-range filters"
              : "layer '" + layer + "' has no block reference in model space";
      }
      return (object?)result;
    });
  }


  // 2026-11-19 P2：selectByCriteria 通过 LISP 投递 ssget，CAD 的选择集是**全部命中**（不受 maxCount 限制）；
  //   而 ImpliedSelectionChanged 事件会把这个全量选择集写回 _sel.json，把 selectByCriteria 刚写的
  //   maxCount 限定快照覆盖成全层 —— 调用方说“选了 3 条”然后导出，拿到的却是 2354 条。
  //   这里记下“程序化选择”的窗口和预期条数：事件里如果条数正好对得上，就别覆盖我们的快照；
  //   用户自己重新选择（条数不同）照常更新。
  private static DateTime _programmaticSelectionUntilUtc = DateTime.MinValue;
  private static int _programmaticSelectionCount = -1;

  internal static bool ShouldSkipImpliedSelectionSave(int selectionCount)
  {
    if (DateTime.UtcNow > _programmaticSelectionUntilUtc) return false;
    return selectionCount == _programmaticSelectionCount;
  }

  private static void MarkProgrammaticSelection(int selectionCount)
  {
    _programmaticSelectionCount = selectionCount;
    _programmaticSelectionUntilUtc = DateTime.UtcNow.AddSeconds(15);
  }

  public static Task<object?> SelectEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    // 2026-11-19 P2 修复：以前 >500 返回 {selected:2000, total:2000, error:"..."} ——
    //   形状是"成功"、选择集却是空的，只读 selected 的调用方会以为选中了。
    //   超限是调用错误，就该按错误返回，并且别让 CAD 做无谓的 LISP 投递。
    if (handles.Count > 500)
      throw new JsonRpcDispatchException("CIVIL3D.TOO_MANY_HANDLES", Loc.Tk("error.tooManyHandles", ("n", handles.Count)));
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var ids = new List<ObjectId>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (!id.IsNull) ids.Add(id);
        }
        catch (System.Exception ex) { PluginLog.Warn("Acad", "failed to resolve handle (skipping this entity in the selection): " + ex.Message); }
      }
      if (ids.Count > 0)
      {
        // 2026-08-08: 改用 LISP sssetfirst 投递(命令上下文里的 SetImpliedSelection 会被 CAD 清掉;
        // SendStringToExecute 投递的 LISP 在命令结束后执行,选择集保持)
                // 2026-08-08 修复: 组码5只匹配单handle, 多handle用 <OR> 组合(原逗号拼接实际失效)
        var selFilter = handles.Count == 1
          ? "'((5 . \"" + handles[0] + "\"))"
          : "'((-4 . \"<OR\") " + string.Join(" ", handles.Select(h => "(5 . \"" + h + "\")")) + " (-4 . \"OR>\"))";
        doc.SendStringToExecute("(sssetfirst nil (ssget \"_X\" " + selFilter + ")) ", true, false, false);
      }
      return (object?)new Dictionary<string, object?> { ["selected"] = ids.Count, ["total"] = handles.Count, ["note"] = "Selection dispatched; switch back to CAD to see the dashed highlight (count = ModelSpace matches; the actual selection may also include entities on frozen or locked layers)", ["countSource"] = "modelspace" };
    });
  }

  // 2026-08-08: 按条件筛实体并设为 CAD 选择集(条件可选组合,不硬编码--加条件只需加一个 if)
  public static Task<object?> SelectByCriteriaAsync(JsonObject? parameters)
  {
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    // 2026-08-13: 多图层支持——layers 数组/逗号分隔字符串均可（与 layer 单值可同时传，合并去重）
    var layers = PluginRuntime.GetOptionalStringArray(parameters, "layers");
    var layerFilter = layers;
    if (layer != null)
      layerFilter = layerFilter == null ? [layer] : layerFilter.Append(layer).ToArray();
    var blockName = PluginRuntime.GetOptionalString(parameters, "blockName");
    var typeName = PluginRuntime.GetOptionalString(parameters, "type");
    // 2026-08-13: 多类型支持——types 数组/逗号分隔字符串（与 type 单值可同时传，合并去重）
    var types = PluginRuntime.GetOptionalStringArray(parameters, "types");
    var typeFilter = types;
    if (typeName != null)
      typeFilter = typeFilter == null ? [typeName] : typeFilter.Append(typeName).ToArray();
    var color = PluginRuntime.GetOptionalInt(parameters, "color");
    var maxCount = PluginRuntime.GetOptionalInt(parameters, "maxCount") ?? 5000;
    // 2026-11-14: offset 分页 —— 原来只有 maxCount（默认 5000），模型空间超过就永久取不全，
    //   实测 43k 条线的图层只能拿到前 5000（AI 因此做不了全量坡率统计）。与 getEntitiesByLayer 对齐。
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    var skippedByOffset = 0;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var ids = new List<ObjectId>();
      var handles = new List<string>();
      var entries = new List<Dictionary<string, string?>>();  // 2026-08-10: 同步写快照用
      // 2026-11-17 P25: 以前 `selected` 就是"收了多少条"，maxCount 之外的匹配项从未被数过 ——
      //   调用方会以为"这层只有 2000 个"。现在把「匹配总数」和「交给你的条数」分开：
      //   matchedCount 全量扫描（不提前 break），selected 仍是本次收集/写快照的条数。
      var matchedCount = 0;
      foreach (ObjectId id in ms!)
      {
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null) continue;
        if (layerFilter != null && !layerFilter.Contains(ent.Layer, StringComparer.OrdinalIgnoreCase)) continue;
        if (typeFilter != null && !typeFilter.Any(t => MatchesType(ent, t))) continue;
        if (color != null && ent.ColorIndex != color.Value) continue;
        if (blockName != null && (ent is not BlockReference br || !string.Equals(br.Name, blockName, StringComparison.OrdinalIgnoreCase))) continue;
        matchedCount++;
        if (ids.Count >= maxCount) continue;   // 继续数匹配总数，但不再收进本次结果
        if (skippedByOffset < offset) { skippedByOffset++; continue; }   // 跳页只跳「匹配项」，不是模型空间前 N 个
        ids.Add(id);
        handles.Add(ent.Handle.ToString());
        entries.Add(new Dictionary<string, string?> { { "handle", ent.Handle.ToString() }, { "rxClass", ent.GetRXClass().Name } });
      }
      // 2026-08-10: LISP 投递不触发快照事件 → 主动写快照（否则 selectByCriteria 后 exportSelectionToFile 读到旧数据）
      // 2026-11-19 P1/P2 修复：0 命中时必须把旧快照清掉。WriteSelectionSnapshot 对空集合是直接 return，
      //   于是"这层没有实体"之后导出会把**上一次**的 2354 条又导一遍，还报 complete=true（审计真机复现）。
      if (entries.Count > 0) WriteSelectionSnapshot(doc, entries);
      else DropSelectionSnapshot("selectByCriteria: zero matches");
      if (ids.Count > 0)
      {
        // 2026-08-08: LISP sssetfirst 投递(命令上下文 SetImpliedSelection 会被清;ssget 全图按条件过滤)
        // 2026-08-13: 多图层用 DXF 组码 8 逗号分隔(ssget filter 原生支持多值匹配)
        var filters = new List<string>();
        if (layerFilter != null) filters.Add("(8 . \"" + string.Join(",", layerFilter) + "\")");
        if (typeFilter != null) filters.Add("(0 . \"" + string.Join(",", typeFilter.Select(MapTypeToDxf)) + "\")");
        if (color != null) filters.Add("(62 . " + color + ")");
        if (blockName != null) filters.Add("(2 . \"" + blockName + "\")");
        var lisp = "(sssetfirst nil (ssget \"_X\" '(" + string.Join(" ", filters) + ")))";
        MarkProgrammaticSelection(matchedCount);
        doc.SendStringToExecute(lisp + " ", true, false, false);
      }
      // 2026-11-16 P12: 图层名写错时不能只说"选到 0 个" —— 和 getEntitiesByLayer 同一个坑。
      var unknownLayers = new List<string>();
      var similarLayers = new List<string>();
      if (layerFilter != null)
      {
        var layerTable = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
        var allLayerNames = new List<string>();
        if (layerTable != null)
        {
          foreach (ObjectId lid in layerTable)
          {
            var ltr = transaction.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
            if (ltr != null) allLayerNames.Add(ltr.Name);
          }
        }
        foreach (var want in layerFilter)
        {
          if (allLayerNames.Any(n => string.Equals(n, want, StringComparison.OrdinalIgnoreCase))) continue;
          unknownLayers.Add(want);
          similarLayers.AddRange(allLayerNames.Where(n => n.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0).Take(3));
        }
      }
      // 2026-11-17 P25: handles 自己按字节预算裁；selected（真的选中多少）与 handlesReturned（给了你多少）分开报。
      //   注意：CAD 里的选择集由 ssget 用同一套过滤条件建立，不受 maxCount 限制 —— note 里写清这点。
      var handlesBudget = BulkResponse.ResolveBudget(parameters);
      var (handlesKept, handlesByteLimited) = BulkResponse.TrimStrings(handles, handlesBudget);
      var handlesCappedByMaxCount = matchedCount > offset + ids.Count;
      return (object?)new Dictionary<string, object?>
      {
        ["selected"] = ids.Count,
        // 2026-11-19 P2：快照里到底放了几条（= selected，maxCount/offset 已生效）。
        //   以前调用方拿 selected 去猜导出条数，而 CAD 选择集由 ssget 建立、不受 maxCount 限制，两个数天然不同。
        ["snapshotItems"] = entries.Count,
        ["matchedCount"] = matchedCount,
        ["handlesTotal"] = ids.Count,
        ["handlesReturned"] = handlesKept,
        ["handlesOmitted"] = ids.Count - handlesKept,
        ["handlesTruncated"] = handlesCappedByMaxCount || handlesByteLimited,
        ["byteLimited"] = handlesByteLimited,
        ["responseByteBudget"] = handlesBudget,
        ["offset"] = offset,
        ["nextOffset"] = offset + ids.Count,
        ["handles"] = handles,
        ["appliedToCad"] = ids.Count > 0,
        ["filters"] = new { layer, layers, typeName, types, color, blockName },
        ["unknownLayers"] = unknownLayers,
        ["similarLayers"] = similarLayers.Distinct().Take(8).ToList(),
        ["hint"] = unknownLayers.Count > 0
          ? $"Layer(s) not in this drawing: {string.Join(", ", unknownLayers)}. similarLayers lists the closest names — a typo here returns 0 entities and looks like an empty layer."
          : null,
        ["note"] = "The CAD selection set is built by ssget with the same filters and is NOT limited by maxCount (it can hold every match, including entities on frozen or locked layers). matchedCount = matches in ModelSpace; selected/snapshotItems = entities collected into the snapshot that exportSelectionToFile reads by default (maxCount/offset apply to these); handlesReturned = handles handed back in this response (the byte budget applies to this list only).",
        ["countSource"] = "modelspace",
      };
    });
  }

  // 2026-08-13: 类型匹配修复——"AcDbBlockReference".Contains("INSERT")=false 导致 type=INSERT 永远选 0。
  // 改用类型映射: 已知类型按实体类型判断(INSERT/block→BlockReference, TEXT→DBText/MText, POINT→DBPoint...), 未知类型透传 RXClass 包含匹配。
  private static bool MatchesType(Entity ent, string typeName)
  {
    var rx = ent.GetRXClass().Name;
    if (rx.Contains(typeName, StringComparison.OrdinalIgnoreCase)) return true;
    return typeName.ToLowerInvariant() switch
    {
      "insert" or "block" or "blockreference" or "blockref" => ent is BlockReference,
      "text" => ent is DBText or MText,
      "point" => ent is DBPoint,
      "polyline" or "lwpolyline" => ent is Polyline,
      "polyline3d" or "3dpolyline" or "3d polyline" => ent is Polyline3d,
      "line" => ent is Line,
      "circle" => ent is Circle,
      "arc" => ent is Arc,
      "hatch" => ent is Hatch,
      "spline" => ent is Spline,
      "dimension" or "dim" => ent is Dimension,
      _ => false,
    };
  }

  // 2026-08-08: 图纸概况--AI 的心智模型(图层/块/类型分布动态统计,不硬编码任何名字)
  // 2026-08-08: 类型名→DXF 组码 0 映射(常见类型映射 + 未识别透传大写,不硬编码死)
  private static string MapTypeToDxf(string typeName)
  {
    return typeName.ToLowerInvariant() switch
    {
      "circle" => "CIRCLE",
      "polyline" or "lwpolyline" => "LWPOLYLINE",
      "3dpolyline" or "polyline3d" => "POLYLINE",
      "line" => "LINE",
      "text" => "TEXT",
      "mtext" => "MTEXT",
      "block" or "insert" or "blockreference" => "INSERT",
      "arc" => "ARC",
      "point" => "POINT",
      "hatch" => "HATCH",
      "spline" => "SPLINE",
      "dimension" or "dim" => "DIMENSION",
      _ => typeName.ToUpperInvariant(),
    };
  }

  public static Task<object?> GetDrawingOverviewAsync(JsonObject? parameters)
  {
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var layers = new Dictionary<string, int>();
      var blocks = new Dictionary<string, int>();
      var types = new Dictionary<string, int>();
      int total = 0;
      foreach (ObjectId id in ms!)
      {
        total++;
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null) continue;
        var layer = ent.Layer;
        layers.TryGetValue(layer, out var lc); layers[layer] = lc + 1;
        var rx = ent.GetRXClass().Name;
        types.TryGetValue(rx, out var tc); types[rx] = tc + 1;
        if (ent is BlockReference br)
        {
          var bn = br.Name;
          blocks.TryGetValue(bn, out var bc); blocks[bn] = bc + 1;
        }
      }
      int selCount = 0;
      try { var sr = doc.Editor.SelectImplied(); selCount = (sr.Status == PromptStatus.OK && sr.Value != null) ? sr.Value.Count : 0; } catch (System.Exception ex) { PluginLog.Warn("AcadCommands", "SelectImplied failed (selection count reported as 0): " + ex.Message); }
      return (object?)new Dictionary<string, object?>
      {
        ["docName"] = doc.Name,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["totalEntities"] = total,
        ["layers"] = layers.OrderByDescending(kv => kv.Value).Take(30).ToDictionary(kv => kv.Key, kv => kv.Value),
        ["blockTypes"] = blocks.OrderByDescending(kv => kv.Value).Take(30).ToDictionary(kv => kv.Key, kv => kv.Value),
        ["entityTypes"] = types.OrderByDescending(kv => kv.Value).Take(30).ToDictionary(kv => kv.Key, kv => kv.Value),
        ["currentSelectionCount"] = selCount,
      };
    });
  }

  // 2026-08-13: 图层画像——AI 判断"这层画的是什么"的心智模型（治不规范画法）
  // 返回 type 分布/块名 Top/文字抽样+数字比例/z≠0 占比，AI 据此决定过滤条件(types/blockName/layer 组合)，不用瞎猜
  public static Task<object?> AnalyzeLayerAsync(JsonObject? parameters)
  {
    var layer = PluginRuntime.GetRequiredString(parameters, "layer");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var bt = transaction.GetObject(database.BlockTableId, OpenMode.ForRead) as BlockTable;
      var ms = transaction.GetObject(bt![BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
      var typeCounts = new Dictionary<string, int>();
      var blockNames = new Dictionary<string, int>();
      var textSamples = new List<string>();
      int textTotal = 0, textNumeric = 0;
      int positioned = 0, zNonZero = 0;
      int total = 0;
      foreach (ObjectId id in ms!)
      {
        var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
        if (ent == null || !string.Equals(ent.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;
        total++;
        var rx = ent.GetRXClass().Name;
        typeCounts.TryGetValue(rx, out var tc); typeCounts[rx] = tc + 1;
        if (ent is BlockReference br)
        {
          blockNames.TryGetValue(br.Name, out var bc); blockNames[br.Name] = bc + 1;
        }
        if (ent is DBText t1)
        {
          textTotal++;
          if (double.TryParse(t1.TextString, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) textNumeric++;
          if (textSamples.Count < 5) textSamples.Add(t1.TextString);
        }
        else if (ent is MText m1)
        {
          textTotal++;
          var txt = m1.Text.Trim();
          if (double.TryParse(txt, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) textNumeric++;
          if (textSamples.Count < 5) textSamples.Add(txt);
        }
        var pos = GetEntityPosition(ent);
        if (pos != null) { positioned++; if (pos.Value.Z != 0) zNonZero++; }
      }
      var result = (Dictionary<string, object?>)new Dictionary<string, object?>
      {
        ["layer"] = layer,
        ["total"] = total,
        ["count"] = total,
        ["types"] = typeCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
        ["blockNames"] = blockNames.OrderByDescending(kv => kv.Value).Take(15).ToDictionary(kv => kv.Key, kv => kv.Value),
        ["text"] = new { total = textTotal, numericRatio = textTotal > 0 ? Math.Round((double)textNumeric / textTotal, 2) : 0, samples = textSamples },
        ["z"] = new { positioned, zNonZeroRatio = positioned > 0 ? Math.Round((double)zNonZero / positioned, 2) : 0, note = "Low z≠0 ratio → elevation may live in block attributes or text content; do not filter by z" },
      };
      // 2026-12-12 P1: 0 个对象必须区分“图层不存在”和“图层存在但模型空间里没东西”。
      if (total == 0)
      {
        var layerExists = false;
        try
        {
          // 2026-12-12 真机：LookupUtils.GetLayerId(strict:false) 对不存在的图层也会返回非空 id（回退），
          // 判存在必须直接查 LayerTable。
          var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
          layerExists = layerTable.Has(layer);
        }
        catch { layerExists = false; }
        result["emptyReason"] = layerExists
          ? "layer '" + layer + "' exists but has no entities in model space"
          : "layer '" + layer + "' does not exist in this drawing";
      }
      return (object?)result;
    });
  }

  // 2026-08-13: 只读文件通道——发布版 AI 的"眼睛"（listDirectory 看清单 / readTextFile 看格式）
  // 安全: 绝对路径 + FileBoundary.AssertReadablePath（L1/L2 敏感黑名单）+ 二进制检测 + 大小/行数限制
  public static Task<object?> ListDirectoryAsync(JsonObject? parameters)
  {
    var path = PluginRuntime.GetRequiredString(parameters, "path");
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      if (!Path.IsPathFullyQualified(path))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Path must be absolute: {path}");
      var full = Path.GetFullPath(path);
      FileBoundary.AssertReadablePath(full);
      if (!Directory.Exists(full))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Directory not found: {full}");
      var dirs = new List<object?>();
      foreach (var d in Directory.GetDirectories(full))
        dirs.Add(new Dictionary<string, object?> { ["name"] = Path.GetFileName(d), ["dir"] = true });
      var files = new List<object?>();
      foreach (var f in Directory.GetFiles(full))
        files.Add(new Dictionary<string, object?> { ["name"] = Path.GetFileName(f), ["size"] = new FileInfo(f).Length, ["dir"] = false });
      var result = new Dictionary<string, object?>
      {
        ["path"] = full,
        ["dirs"] = dirs,
        ["files"] = files,
        ["count"] = dirs.Count + files.Count,
      };
      if (dirs.Count == 0 && files.Count == 0) result["emptyReason"] = "directory exists but is empty (no subdirectories or files)";
      return (object?)result;
    });
  }

  // 2026-08-13: 共享读（FileShare.ReadWrite）——允许读被 C3D/CAD/Word 打开的文件；锁定/IO 错误转明确错误码
  private static byte[] ReadAllBytesShared(string full)
  {
    try
    {
      using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var bytes = new byte[fs.Length];
      int read = 0;
      while (read < bytes.Length) read += fs.Read(bytes, read, bytes.Length - read);
      return bytes;
    }
    catch (IOException ex)
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"File is locked by another process: {full} ({ex.Message})");
    }
  }

  public static Task<object?> ReadTextFileAsync(JsonObject? parameters)
  {
    var path = PluginRuntime.GetRequiredString(parameters, "path");
    var maxLines = PluginRuntime.GetOptionalInt(parameters, "maxLines") ?? 20;
    var maxBytes = PluginRuntime.GetOptionalInt(parameters, "maxBytes") ?? 4096;
    // 2026-08-13: startLine 行偏移——AI 分页读大文件（读中段/末尾，不再"放大参数读全文"被截断）
    var startLine = PluginRuntime.GetOptionalInt(parameters, "startLine") ?? 0;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      if (!Path.IsPathFullyQualified(path))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Path must be absolute: {path}");
      var full = Path.GetFullPath(path);
      FileBoundary.AssertReadablePath(full);
      if (!File.Exists(full))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"File not found: {full}");
      var info = new FileInfo(full);
      if (info.Length > 5 * 1024 * 1024)
        throw new JsonRpcDispatchException("CIVIL3D.FILE_TOO_LARGE", $"File too large to read ({info.Length} bytes, limit 5MB): {full}");
      var bytes = ReadAllBytesShared(full);
      if (Array.IndexOf(bytes, (byte)0) >= 0)
        throw new JsonRpcDispatchException("CIVIL3D.FILE_TYPE_NOT_ALLOWED", $"Binary file is not readable as text: {full}");
      var text = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
      // 2026-11-16 P14: 空文件以前报 totalLines=1（"".Split 返回一个空串），
      //   客户会以为里面有一行空内容。真空就是 0 行 0 字节。
      var allLines = string.IsNullOrEmpty(text)
        ? new List<string>()
        : text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
      var lines = allLines.Skip(startLine).Take(maxLines).ToList();
      var joined = string.Join("\n", lines);
      var content = joined;
      if (System.Text.Encoding.UTF8.GetByteCount(joined) > maxBytes)
      {
        // 按字节截断（防超长行撑爆上下文）
        var sb = new System.Text.StringBuilder();
        foreach (var l in lines)
        {
          var candidate = sb.Length == 0 ? l : sb.ToString() + "\n" + l;
          if (System.Text.Encoding.UTF8.GetByteCount(candidate) > maxBytes) break;
          sb.Append(sb.Length == 0 ? l : "\n" + l);
        }
        content = sb.ToString();
      }
      return (object?)new Dictionary<string, object?>
      {
        ["path"] = full,
        ["totalBytes"] = bytes.Length,
        ["totalLines"] = allLines.Count,
        ["startLine"] = startLine,
        ["lineCount"] = lines.Count,
        ["truncated"] = content != joined,
        ["content"] = content,
        ["note"] = "File content is sent to your AI model provider for processing; sensitive files are blocked by the blacklist; read large files page by page with startLine",
      };
    });
  }

  // 2026-08-13: 用户明示路径写文件（AI 生成笔记/报告到用户指定位置）——安全语义同 exportSelectionToFile
  // 用户说"生成到 X"= 授权写 X；但【只新建不覆盖】已有文件 + 敏感路径禁写 + 可执行扩展名禁写 + 2MB 限制
  public static Task<object?> WriteTextFileAsync(JsonObject? parameters)
  {
    var path = PluginRuntime.GetRequiredString(parameters, "path");
    var content = PluginRuntime.GetOptionalString(parameters, "content") ?? "";
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      if (!Path.IsPathFullyQualified(path))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Path must be absolute: {path}");
      var full = Path.GetFullPath(path);
      FileBoundary.AssertReadablePath(full); // 敏感路径（config.json/.env/密钥/.git 等）禁写
      var ext = Path.GetExtension(full).ToLowerInvariant();
      var blocked = new HashSet<string> { ".exe", ".bat", ".cmd", ".ps1", ".dll", ".scr", ".vbs", ".js", ".mjs", ".cjs", ".sh", ".py", ".com", ".msi", ".reg", ".wsf", ".jar" };
      if (blocked.Contains(ext))
        throw new JsonRpcDispatchException("CIVIL3D.FILE_TYPE_NOT_ALLOWED", Loc.Tk("error.extNotAllowed", ("ext", ext)));
      if (File.Exists(full))
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", Loc.Tk("error.fileExists", ("path", full)));
      var bytes = System.Text.Encoding.UTF8.GetBytes(content);
      if (bytes.Length > 2 * 1024 * 1024)
        throw new JsonRpcDispatchException("CIVIL3D.FILE_TOO_LARGE", $"Content too large ({bytes.Length} bytes, limit 2MB)");
      var dir = Path.GetDirectoryName(full);
      if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
      File.WriteAllBytes(full, bytes);
      return (object?)new Dictionary<string, object?> { ["path"] = full, ["created"] = true, ["bytes"] = bytes.Length };
    });
  }

  public static Task<object?> ExportSelectionToFileAsync(JsonObject? parameters)
  {
    var path = PluginRuntime.GetRequiredString(parameters, "path");
    // 2026-08-08: 格式决策(AI 判断用户意图)--json=完整属性(AI用)/csv|txt=坐标表(用户用)
    var format = (PluginRuntime.GetOptionalString(parameters, "format") ?? "json").ToLowerInvariant();
    var delimiter = PluginRuntime.GetOptionalString(parameters, "delimiter");
    var header = PluginRuntime.GetOptionalBool(parameters, "header") ?? false;
    // 2026-11-18 P36: 长操作进度（可选）。给了 operationId 就能从 getCivil3DHealth.operations 读到进度。
    var operationId = PluginRuntime.GetOptionalString(parameters, "operationId");
    // 2026-11-19 P1 修复：快照可能陈旧（selectByCriteria 命中 0 条时不刷新），
    // 允许调用方直接给 handles，导出就完全不用猜选择集。
    var explicitHandles = PluginRuntime.GetParameter(parameters, "handles") as JsonArray;
    if (format != "json" && format != "csv" && format != "txt")
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", Loc.Tk("error.formatUnsupported", ("format", format)));
    if (string.IsNullOrEmpty(delimiter)) delimiter = format == "csv" ? "," : " ";
    // 2026-08-08: 用户指示的导出 = 已授权写该路径,允许覆盖(writeFile 工具红线不变)--修复"连续导出同路径被拒"
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var selFile = PluginRuntime.SelectionSnapshotPath();
      var handles = new List<string>();
      string docName = "";
      string selectionSource = "snapshot";
      if (explicitHandles != null && explicitHandles.Count > 0)
      {
        selectionSource = "explicit";
        foreach (var node in explicitHandles)
        {
          var h = PluginRuntime.JsonNodeToString(node);
          if (!string.IsNullOrWhiteSpace(h)) handles.Add(h!);
        }
      }
      else if (System.IO.File.Exists(selFile))
      {
        try
        {
          var obj = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(selFile));
          if (obj is System.Text.Json.Nodes.JsonObject jo && jo.ContainsKey("items"))
          {
            docName = PluginRuntime.JsonNodeToString(jo["docName"]) ?? "";
            var arr = jo["items"] as System.Text.Json.Nodes.JsonArray;
            if (arr != null)
              foreach (var it in arr)
                if (it is System.Text.Json.Nodes.JsonObject item)
                {
                  var h = PluginRuntime.JsonNodeToString(item["handle"]);
                  if (!string.IsNullOrWhiteSpace(h)) handles.Add(h!);
                }
          }
        }
        catch (System.Exception ex) { PluginLog.Warn("AcadCommands", "handle list unreadable (exporting from the current selection only): " + ex.Message); }
      }
      // 2026-11-19 P1-2：快照属于另一张图时，宁可报错也别把别的图纸的选择集当本次结果导出去
      if (selectionSource == "snapshot" && !string.IsNullOrEmpty(docName) && !string.Equals(docName, doc.Name, StringComparison.OrdinalIgnoreCase))
      {
        handles.Clear();
        selectionSource = "snapshot-other-drawing";
      }
      // 2026-11-19 P1-2：选择集空的时候必须说清楚，不能"写个空文件 + complete=true"
      if (handles.Count == 0)
      {
        if (!string.IsNullOrWhiteSpace(operationId))
          OperationProgress.Fail(operationId!, "empty selection (source: " + selectionSource + ")");
        throw new JsonRpcDispatchException("CIVIL3D.EMPTY_SELECTION", Loc.Tk("error.emptySelection", ("source", selectionSource)));
      }
      var entities = new List<Dictionary<string, object?>>();
      // 2026-11-17 P26: 解析失败的句柄以前只写日志 —— 客户拿到 CSV 会以为"选择集全在里面"。
      //   现在逐个记下来，导出结束如实报 exported / skipped / selectionTotal。
      var skippedHandles = new List<string>();
      // 2026-11-18 P36: 6 万条导出约 1 分钟，期间客户只能干等 —— 逐步上报进度。
      if (!string.IsNullOrWhiteSpace(operationId))
        OperationProgress.Begin(operationId!, "exportSelectionToFile", handles.Count);
      var processedCount = 0;
      foreach (var handle in handles)
      {
        processedCount++;
        if (!string.IsNullOrWhiteSpace(operationId) && processedCount % 200 == 0)
          OperationProgress.Step(operationId!, processedCount);
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { skippedHandles.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
          if (ent == null) { skippedHandles.Add(handle); continue; }
          var info = new Dictionary<string, object?>
          {
            ["handle"] = handle,
            ["type"] = ent.GetRXClass().Name,
            ["layer"] = ent.Layer,
            ["color"] = ent.Color.ToString(),
          };
          var pos = GetEntityPosition(ent);
          if (pos != null) { info["x"] = pos.Value.X; info["y"] = pos.Value.Y; info["z"] = pos.Value.Z; }
          if (ent is DBText t1) { info["text"] = t1.TextString; info["height"] = t1.Height; }
          else if (ent is MText t2) info["text"] = t2.Contents;
          else if (ent is Polyline pl)
          {
            info["vertexCount"] = pl.NumberOfVertices; info["closed"] = pl.Closed;
            info["area"] = pl.Area; info["length"] = pl.Length;
            var verts = new List<Dictionary<string, double?>>();
            for (int vi = 0; vi < pl.NumberOfVertices; vi++)
              verts.Add(new Dictionary<string, double?> { ["x"] = pl.GetPoint2dAt(vi).X, ["y"] = pl.GetPoint2dAt(vi).Y });
            info["vertices"] = verts;
          }
          else if (ent is Circle ci) { info["diameter"] = ci.Diameter; }
          entities.Add(info);
        }
        catch (System.Exception ex)
        {
          skippedHandles.Add(handle);
          PluginLog.Warn("Acad", "failed to resolve handle (skipping this entity in the export): " + handle + ": " + ex.Message);
        }
      }
      var csvRowsWritten = 0;
      var csvNoCoordEntities = 0;
      if (format == "json")
      {
        var payload = new Dictionary<string, object?>
        {
          ["docName"] = docName,
          ["selectionTotal"] = handles.Count,
          ["count"] = entities.Count,
          ["skippedCount"] = skippedHandles.Count,
          ["entities"] = entities,
        };
        FileBoundary.WriteAllTextAtomic(path, System.Text.Json.JsonSerializer.Serialize(payload), System.Text.UTF8Encoding.UTF8, overwrite: false, "json", "csv", "txt");
      }
      else
      {
        // csv/txt: 坐标表(块/文字/圆取位置点;多段线取全部顶点)--用户可直接用/导入
        var sb = new System.Text.StringBuilder();
        csvRowsWritten = 0;
        csvNoCoordEntities = 0;
        if (header) sb.Append("x").Append(delimiter).Append("y").Append(delimiter).Append("z").Append('\n');
        foreach (var e in entities)
        {
          if (e.TryGetValue("vertices", out var vertsObj) && vertsObj is List<Dictionary<string, double?>> verts)
          {
            foreach (var v in verts)
            {
              var x = v.TryGetValue("x", out var xv) ? (xv ?? 0) : 0;
              var y = v.TryGetValue("y", out var yv) ? (yv ?? 0) : 0;
              sb.Append(x.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(delimiter)
                .Append(y.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(delimiter).Append('0').Append('\n');
              csvRowsWritten++;
            }
          }
          else if (e.TryGetValue("x", out var xv) && e.TryGetValue("y", out var yv))
          {
            // 2026-08-10: 修复 CSV 报"内部错误"--x/y/z 是 double,原代码强转 JsonValue 抛 InvalidCastException(块引用必崩)
            sb.Append(CoordCsv(xv)).Append(delimiter)
              .Append(CoordCsv(yv)).Append(delimiter)
              .Append(e.TryGetValue("z", out var zv) ? CoordCsv(zv) : "0").Append('\n');
            csvRowsWritten++;
          }
          else
          {
            // 没有任何坐标可写的实体（例如 COGO 点在 CSV 模式下取不到 x/y）——如实计数，别让它变成"成功"
            csvNoCoordEntities++;
          }
        }
        FileBoundary.WriteAllTextAtomic(path, sb.ToString(), System.Text.UTF8Encoding.UTF8, overwrite: false, "csv", "txt", "json");
      }
      // 2026-11-17 P26: 返回值说清"文件里到底有多少行"——count 是导出条数，selectionTotal 是选择集条数
      // 2026-11-19 P1 修复：CSV 模式下"实体有坐标才写行"，以前整批无坐标时文件只有表头（甚至 3 字节），
      // 却照样回 count=实体数 + complete=true（真机：2354 个 COGO 点 → 3 字节空文件）。
      var rowsWritten = format == "json" ? entities.Count : csvRowsWritten;
      var noCoordinatesCount = format == "json" ? 0 : csvNoCoordEntities;
      var result = new Dictionary<string, object?>
      {
        ["path"] = path,
        ["format"] = format,
        ["count"] = entities.Count,
        ["rowsWritten"] = rowsWritten,
        ["noCoordinatesCount"] = noCoordinatesCount,
        ["selectionTotal"] = handles.Count,
        ["selectionSource"] = selectionSource,
        ["skippedCount"] = skippedHandles.Count,
        ["complete"] = skippedHandles.Count == 0 && entities.Count == handles.Count && noCoordinatesCount == 0,
      };
      // 无坐标的实体必须给出可行动的解释，别让用户对着空文件猜
      if (noCoordinatesCount > 0)
      {
        result["hint"] = "CSV export only writes entities that have coordinates (vertices or an insert/position point). "
          + noCoordinatesCount + " of " + entities.Count + " selected entities have no exportable coordinates "
          + "(e.g. COGO points / Civil objects). Use format=json for those, or export them with exportCogoPoints.";
      }
      if (!string.IsNullOrWhiteSpace(operationId))
      {
        if (entities.Count == 0 && skippedHandles.Count > 0)
          OperationProgress.Fail(operationId!, "no entity could be resolved from the selection (" + skippedHandles.Count + " handles failed)");
        else
          // 2026-11-19：进度账本必须和返回值同一套判据 —— 审计就是发现 summary 把"2354 条 / complete"
          //   原样记进账本，错误信息一路传到面板。CSV 无坐标实体也算未完成。
          OperationProgress.Finish(operationId!, new Dictionary<string, object?>
          {
            ["path"] = path,
            ["format"] = format,
            ["count"] = entities.Count,
            ["rowsWritten"] = rowsWritten,
            ["noCoordinatesCount"] = noCoordinatesCount,
            ["selectionTotal"] = handles.Count,
            ["skippedCount"] = skippedHandles.Count,
            ["complete"] = skippedHandles.Count == 0 && entities.Count == handles.Count && noCoordinatesCount == 0,
          });
      }

      if (skippedHandles.Count > 0)
      {
        result["skippedHandles"] = skippedHandles.Take(20).ToList();
        result["hint"] = skippedHandles.Count + " handle(s) could not be resolved (deleted objects / proxies) and are NOT in the file. "
          + "complete=false means the export is a subset of the selection — check skippedHandles before treating the file as the whole selection.";
      }
      return (object?)result;
    });
  }

  // 2026-08-10: CSV 坐标格式化容错(double / JsonValue / null 都处理),防类型强转崩溃
  private static string CoordCsv(object? v)
  {
    return v switch
    {
      double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
      System.Text.Json.Nodes.JsonValue jv => jv.ToString() ?? "0",
      null => "0",
      _ => v.ToString() ?? "0"
    };
  }

  public static async Task<object?> GetSelectionDetailAsync(JsonObject? parameters)
  {
    // 2026-11-17 P25: 补 offset/maxCount —— 选择集可能有几千条，以前只能一次全给然后被裁
    var detailOffset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    var detailMaxCount = PluginRuntime.GetOptionalInt(parameters, "maxCount");

    // 2026-12-09: 快照只是缓存。缺失 / 过期 / 跨图 → 先在 App.Idle 现读一次再说；
    // 读不到就如实报 liveReadable=false，不再替用户宣布"你没选东西"。
    var info = SelectionSnapshotStore.Load();
    if (info == null || info.Stale)
    {
      var live = await SelectionSnapshotStore.CaptureLiveAsync();
      if (live != null) info = live;
    }
    var provenance = SelectionSnapshotStore.Describe(info);

    var handles = info == null ? new List<string>() : info.Items.Select(i => i.Handle).ToList();
    var handlesTotal = handles.Count;
    IEnumerable<string> selectedHandles = handles;
    if (detailOffset > 0) selectedHandles = selectedHandles.Skip(detailOffset);
    if (detailMaxCount.HasValue && detailMaxCount.Value > 0) selectedHandles = selectedHandles.Take(detailMaxCount.Value);
    var page = selectedHandles.ToList();
    var snapshotDocName = info?.DocName ?? "";

    return await CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var entities = new List<Dictionary<string, object?>>();
      foreach (var handle in page)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) continue;
          var ent = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
          if (ent == null) continue;
          var item = new Dictionary<string, object?>
          {
            ["handle"] = handle,
            ["type"] = ent.GetRXClass().Name,
            ["layer"] = ent.Layer,
            ["color"] = ent.Color.ToString(),
          };
          var pos = GetEntityPosition(ent);
          if (pos != null) { item["x"] = pos.Value.X; item["y"] = pos.Value.Y; item["z"] = pos.Value.Z; }
          if (ent is DBText t1) { item["text"] = t1.TextString; item["height"] = t1.Height; }
          else if (ent is MText t2) item["text"] = t2.Contents;
          else if (ent is Polyline pl)
          {
            item["vertexCount"] = pl.NumberOfVertices; item["closed"] = pl.Closed;
            item["area"] = pl.Area; item["length"] = pl.Length;
            var verts = new List<Dictionary<string, double?>>();
            for (int vi = 0; vi < pl.NumberOfVertices; vi++)
              verts.Add(new Dictionary<string, double?> { ["x"] = pl.GetPoint2dAt(vi).X, ["y"] = pl.GetPoint2dAt(vi).Y });
            item["vertices"] = verts;
          }
          else if (ent is Circle ci) { item["diameter"] = ci.Diameter; }
          entities.Add(item);
        }
        catch (System.Exception ex) { PluginLog.Warn("Acad", "failed to resolve handle (skipping this entity in the details): " + ex.Message); }
      }

      // 2026-11-17 P24: 大选择集同样按字节预算裁（前 N 条），并回翻页需要的字段
      var bulkBudget = BulkResponse.ResolveBudget(parameters);
      var (keptCount, byteLimited) = BulkResponse.Trim(entities, bulkBudget);
      return (object?)new Dictionary<string, object?>
      {
        ["docName"] = snapshotDocName,
        ["selectionTotal"] = handlesTotal,
        ["offset"] = detailOffset,
        ["count"] = entities.Count,
        ["returnedCount"] = keptCount,
        ["nextOffset"] = detailOffset + keptCount,
        ["hasMore"] = detailOffset + keptCount < handlesTotal,
        ["byteLimited"] = byteLimited,
        ["responseByteBudget"] = bulkBudget,
        ["truncated"] = byteLimited,
        ["provenance"] = provenance,
        ["hint"] = handlesTotal == 0
          ? "No selection could be read: neither a fresh snapshot nor the live selection set. Ask the user to select objects, then send again."
          : null,
        ["entities"] = entities,
      };
    });
  }

  // ===== 2026-08-07 P1: 批量方法(一次处理 N 个,减少工具循环轮次) =====
  public static Task<object?> SetEntitiesColorAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var color = PluginRuntime.GetRequiredInt(parameters, "color");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          ent.ColorIndex = color; ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 逐个回读 ColorIndex。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var mismatched = new List<string>();
      var checkedCount = 0;
      foreach (var handle in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent == null) { mismatched.Add(handle + "(missing)"); continue; }
        checkedCount++;
        if (ent.ColorIndex != color) mismatched.Add(handle + "->" + ent.ColorIndex);
      }
      var verified = mismatched.Count == 0 && checkedCount == handles.Count;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : "mismatched: " + string.Join(",", mismatched),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
    });
  }

  // ===== 2026-08-12 P0: 图元属性写（批量，基础 CAD 缺口补齐） =====
  public static Task<object?> SetEntityLayerAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var layer = PluginRuntime.GetRequiredString(parameters, "layer");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var layerId = LookupUtils.GetLayerId(database, transaction, layer, strict: true); // 2026-08-12 M3: 用户指定图层必须存在
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          ent.LayerId = layerId; ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["layer"] = layer };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 提交后逐个回读图层。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var mismatched = new List<string>();
      var checkedCount = 0;
      foreach (var handle in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent) || ent == null) { mismatched.Add(handle + "(missing)"); continue; }
        checkedCount++;
        if (!string.Equals(ent.Layer, layer, StringComparison.OrdinalIgnoreCase)) mismatched.Add(handle + "->" + ent.Layer);
      }
      var ok = mismatched.Count == 0 && checkedCount == handles.Count;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "mismatched: " + string.Join(",", mismatched),
        new Dictionary<string, object?>
        {
          ["actualChecked"] = checkedCount,
          ["actualMismatched"] = mismatched,
        });
    });
  }

  public static Task<object?> SetEntityLinetypeAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var linetype = PluginRuntime.GetRequiredString(parameters, "linetype");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var linetypeId = LookupUtils.GetLinetypeId(database, transaction, linetype);
      if (linetypeId.IsNull && !linetype.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) && !linetype.Equals("ByBlock", StringComparison.OrdinalIgnoreCase))
        return new Dictionary<string, object?> { ["error"] = "linetype not found: " + linetype };
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          ent.LinetypeId = linetypeId; ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["linetype"] = linetype };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.ContainsKey("error")) return raw;
      var expectedId = LookupUtils.GetLinetypeId(database, vtx, linetype);
      var checkedCount = 0; var matched = 0; var mismatch = new List<string>();
      foreach (var handle in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent)) { mismatch.Add(handle + ":missing"); continue; }
        checkedCount++;
        if (ent!.LinetypeId == expectedId) matched++; else mismatch.Add(handle);
      }
      var ok2 = checkedCount > 0 && matched == checkedCount;
      return MutationEvidence.Mark(dict, ok2, ok2 ? null : "checked=" + checkedCount + " matched=" + matched + " mismatch=" + string.Join(",", mismatch.Take(4)),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMatched"] = matched });
    });
  }

  public static Task<object?> SetEntityLineweightAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var lw = PluginRuntime.GetRequiredInt(parameters, "lineweight");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          ent.LineWeight = (LineWeight)lw; ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["lineweight"] = lw };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var expected = (LineWeight)lw;
      var checkedCount = 0; var matched = 0; var mismatch = new List<string>();
      foreach (var handle in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent)) { mismatch.Add(handle + ":missing"); continue; }
        checkedCount++;
        if (ent!.LineWeight == expected) matched++; else mismatch.Add(handle + ":" + ent.LineWeight);
      }
      var ok2 = checkedCount > 0 && matched == checkedCount;
      return MutationEvidence.Mark(dict, ok2, ok2 ? null : "checked=" + checkedCount + " matched=" + matched + " mismatch=" + string.Join(",", mismatch.Take(4)),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMatched"] = matched });
    });
  }

  public static Task<object?> SetEntityTransparencyAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    // 0-100 百分比: 0=不透明, 100=全透明 → alpha 255-0
    var pct = PluginRuntime.GetRequiredInt(parameters, "transparency");
    var alpha = (byte)(255 - Math.Clamp(pct, 0, 100) * 255 / 100);
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          ent.Transparency = new Autodesk.AutoCAD.Colors.Transparency(alpha); ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["transparency"] = pct };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var checkedCount = 0; var matched = 0; var mismatch = new List<string>();
      foreach (var handle in handles)
      {
        if (!MutationEvidence.TryResolve(database, vtx, handle, out var ent)) { mismatch.Add(handle + ":missing"); continue; }
        checkedCount++;
        if (Math.Abs(ent!.Transparency.Alpha - alpha) <= 1) matched++; else mismatch.Add(handle + ":" + ent.Transparency.Alpha);
      }
      var ok2 = checkedCount > 0 && matched == checkedCount;
      return MutationEvidence.Mark(dict, ok2, ok2 ? null : "checked=" + checkedCount + " matched=" + matched + " mismatch=" + string.Join(",", mismatch.Take(4)),
        new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMatched"] = matched });
    });
  }

  public static Task<object?> MoveEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    var dx = PluginRuntime.GetRequiredDouble(parameters, "dx");
    var dy = PluginRuntime.GetRequiredDouble(parameters, "dy");
    var dz = PluginRuntime.GetOptionalDouble(parameters, "dz") ?? 0.0;
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      var beforeMins = new Dictionary<string, double[]>();
      var disp = Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(new Autodesk.AutoCAD.Geometry.Vector3d(dx, dy, dz));
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          var ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity;
          if (ent == null) { failed.Add(handle); continue; }
          // 2026-12-12 P1: 位移前外框最小点，提交后用来核对 "真的移了 (dx,dy,dz)"。
          var before = ent.GeometricExtents.MinPoint;
          ent.TransformBy(disp); ok++;
          beforeMins[handle] = new[] { before.X, before.Y, before.Z };
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed, ["beforeMins"] = beforeMins };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (dict.TryGetValue("beforeMins", out var bm) && bm is Dictionary<string, double[]> before)
      {
        var mismatched = new List<string>();
        var checkedCount = 0;
        foreach (var kv in before)
        {
          if (!MutationEvidence.TryResolve(database, vtx, kv.Key, out var ent) || ent == null) { mismatched.Add(kv.Key + "(missing)"); continue; }
          Point3d after;
          try { after = ent.GeometricExtents.MinPoint; }
          catch { mismatched.Add(kv.Key + "(noExtents)"); continue; }
          checkedCount++;
          var expect = new Point3d(kv.Value[0] + dx, kv.Value[1] + dy, kv.Value[2] + dz);
          if (!MutationEvidence.NearPoint(after, expect, 1e-4)) mismatched.Add(kv.Key);
        }
        var verified = mismatched.Count == 0 && checkedCount == before.Count;
        return MutationEvidence.Mark(dict, verified,
          verified ? null : "mismatched: " + string.Join(",", mismatched),
          new Dictionary<string, object?> { ["actualChecked"] = checkedCount, ["actualMismatched"] = mismatched });
      }
      return MutationEvidence.Mark(dict, false, "beforeMins missing (cannot verify)");
    });
  }

  public static Task<object?> DeleteEntitiesAsync(JsonObject? parameters)
  {
    var handles = ParseHandleArray(parameters, "handles");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, database, transaction) =>
    {
      var ok = 0; var failed = new List<string>();
      foreach (var handle in handles)
      {
        try
        {
          var id = database.GetObjectId(false, new Handle(long.Parse(handle, System.Globalization.NumberStyles.HexNumber)), 0);
          if (id.IsNull) { failed.Add(handle); continue; }
          Entity? ent;
          try { ent = transaction.GetObject(id, OpenMode.ForWrite) as Entity; }
          catch (Autodesk.AutoCAD.Runtime.Exception aex) when (aex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.WasErased) { failed.Add(handle); continue; }
          if (ent == null) { failed.Add(handle); continue; }
          ent.Erase(true); ok++;
        }
        catch { failed.Add(handle); }
      }
      return (object?)new Dictionary<string, object?> { ["ok"] = ok, ["failed"] = failed };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 批量删除后逐个回读 —— 还在的算没删掉。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var stillThere = new List<string>();
      var goneCount = 0;
      foreach (var handle in handles)
      {
        if (MutationEvidence.IsGone(database, vtx, handle)) goneCount++;
        else stillThere.Add(handle);
      }
      var verified = stillThere.Count == 0;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : "still resolvable: " + string.Join(",", stillThere),
        new Dictionary<string, object?> { ["actualGone"] = goneCount, ["actualStillThere"] = stillThere });
    });
  }

  private static List<string> ParseHandleArray(JsonObject? parameters, string name)
  {
    var list = new List<string>();
    if (PluginRuntime.GetParameter(parameters, name) is System.Text.Json.Nodes.JsonArray arr)
      foreach (var it in arr)
      {
        var s = PluginRuntime.JsonNodeToString(it);
        if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
      }
    if (list.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", Loc.Tk("error.nameRequired", ("name", name)));
    return list;
  }

  private static Autodesk.AutoCAD.Geometry.Point3d? GetEntityPosition(Entity ent)
  {
    switch (ent)
    {
      case DBText t: return t.Position;
      case MText m: return m.Location;
      case BlockReference b: return b.Position;
      case Circle c: return c.Center;
      case Polyline p: return new Autodesk.AutoCAD.Geometry.Point3d(p.GetPoint2dAt(0).X, p.GetPoint2dAt(0).Y, 0);
      case Line l: return l.StartPoint;
      default:
        try
        {
          var pts = new Autodesk.AutoCAD.Geometry.Point3dCollection();
          ent.GetGripPoints(pts, new Autodesk.AutoCAD.Geometry.IntegerCollection(), new Autodesk.AutoCAD.Geometry.IntegerCollection());
          return pts.Count > 0 ? pts[0] : null;
        }
        catch { return null; }
    }
  }

  // -------------------------------------------------------------------------
  // probeGeometry (2026-09-09): non-destructive geometry probe. Explodes an entity
  // in memory (never appended to modelspace, never erased) and recursively expands
  // block references to collect the visible geometric primitives (circle=point
  // marker, line/arc/polyline=link, hatch=shape). Used to read the real geometry
  // of Civil 3D subassemblies/assemblies, whose SAC Points/Links/Shapes collections
  // stay empty at runtime for .NET generators.
  // -------------------------------------------------------------------------
  public static Task<object?> ProbeGeometryAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var maxDepth = PluginRuntime.GetOptionalInt(parameters, "maxDepth") ?? 12;
    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var id = HandleToObjectId(database, handle);
      var ent = CivilObjectUtils.GetRequiredObject<Entity>(transaction, id, OpenMode.ForRead);
      var collector = new List<Dictionary<string, object?>>();
      ExplodeCollect(ent, collector, 0, maxDepth, new HashSet<string>());
      var result = new Dictionary<string, object?>
      {
        ["sourceHandle"] = handle,
        ["sourceType"] = ent.GetRXClass().Name,
        ["items"] = collector,
        ["itemCount"] = collector.Count,
        ["count"] = collector.Count,
      };
      if (collector.Count == 0) result["emptyReason"] = "explode traversal produced no sub-item within maxDepth=" + maxDepth + " (a plain entity with no components)";
      return (object?)result;
    });
  }

  internal static void ExplodeCollect(Entity ent, List<Dictionary<string, object?>> collector, int depth, int maxDepth, HashSet<string> seen)
  {
    if (depth > maxDepth) return;
    DBObjectCollection? exploded = null;
    try
    {
      exploded = new DBObjectCollection();
      ent.Explode(exploded);
      foreach (object? o in exploded)
      {
        if (o is not Entity e) continue;
        var entry = new Dictionary<string, object?> { ["type"] = e.GetRXClass().Name };
        try { entry["layer"] = e.Layer; } catch {
          /* best-effort: layer may be unreadable for this exploded object; the type is still reported */
        }
        try { entry["color"] = e.Color.ToString(); } catch {
          /* best-effort: color may be unreadable; the type is still reported */
        }
        CollectEntityGeometry(e, entry);
        collector.Add(entry);
        // recurse into nested block references (in-memory only)
        if (e is BlockReference br)
        {
          var key = "br:" + depth + ":" + br.Handle.Value;
          if (!seen.Add(key)) continue;
          entry["nested"] = new List<Dictionary<string, object?>>();
          var sub = (List<Dictionary<string, object?>>)entry["nested"];
          var prev = collector;
          collector = sub;
          ExplodeCollect(br, collector, depth + 1, maxDepth, seen);
          collector = prev;
        }
      }
    }
    catch {
      /* by design: the entity is not explosive; keep the parent only */
    }
    finally
    {
      exploded?.Dispose();
    }
  }

  internal static void CollectEntityGeometry(Entity e, Dictionary<string, object?> entry)
  {
    try
    {
      switch (e)
      {
        case Circle c:
          entry["center"] = Pt(c.Center);
          entry["radius"] = c.Radius;
          break;
        case Arc a:
          entry["center"] = Pt(a.Center);
          entry["radius"] = a.Radius;
          entry["startAngle"] = a.StartAngle;
          entry["endAngle"] = a.EndAngle;
          break;
        case Line l:
          entry["start"] = Pt(l.StartPoint);
          entry["end"] = Pt(l.EndPoint);
          entry["length"] = l.Length;
          break;
        case Polyline pl:
          var verts = new List<Dictionary<string, object?>>();
          for (int i = 0; i < pl.NumberOfVertices; i++)
          {
            var v = pl.GetPoint2dAt(i);
            verts.Add(new Dictionary<string, object?> { ["x"] = v.X, ["y"] = v.Y });
          }
          entry["vertices"] = verts;
          entry["vertexCount"] = verts.Count;
          entry["closed"] = pl.Closed;
          break;
        case DBPoint dp:
          entry["position"] = Pt(dp.Position);
          break;
        case BlockReference br:
          entry["blockName"] = br.Name;
          entry["position"] = Pt(br.Position);
          break;
        case Hatch h:
          entry["area"] = h.Area;
          break;
      }
    }
    catch {
      /* by design: geometry not readable; keep the type only */
    }
  }

  private static Dictionary<string, object?> Pt(Autodesk.AutoCAD.Geometry.Point3d p)
  {
    return new Dictionary<string, object?> { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };
  }

}
