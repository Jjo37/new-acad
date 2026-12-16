using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

public static class AlignmentCommands
{
  public static Task<object?> ListAlignmentsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignments = new List<Dictionary<string, object?>>();
      foreach (ObjectId objectId in civilDoc.GetAlignmentIds())
      {
        var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, objectId, OpenMode.ForRead);
        alignments.Add(ToAlignmentSummary(alignment));
      }

      var result = new Dictionary<string, object?>
      {
        ["alignments"] = alignments,
        ["count"] = alignments.Count,
      };
      // 2026-12-12 P1: 空结果必须说得清「为什么空」——没建过 vs 读不到。
      if (alignments.Count == 0) result["emptyReason"] = "no alignment in this drawing";
      return result;
    });
  }

  public static Task<object?> GetAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var entities = new List<Dictionary<string, object?>>();
      var entityCollection = CivilObjectUtils.GetPropertyValue<object>(alignment, "Entities");
      if (entityCollection is System.Collections.IEnumerable enumerable)
      {
        var index = 0;
        foreach (var entity in enumerable)
        {
          entities.Add(new Dictionary<string, object?>
          {
            ["index"] = index++,
            ["type"] = MapAlignmentEntityType(CivilObjectUtils.GetStringProperty(entity, "EntityType") ?? entity?.GetType().Name),
            ["startStation"] = CivilObjectUtils.GetPropertyValue<double?>(entity, "StartStation") ?? 0,
            ["endStation"] = CivilObjectUtils.GetPropertyValue<double?>(entity, "EndStation") ?? 0,
            ["length"] = CivilObjectUtils.GetPropertyValue<double?>(entity, "Length") ?? 0,
          });
        }
      }

      var dependentProfiles = alignment.GetProfileIds()
        .Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead).Name)
        .ToList();

      return new Dictionary<string, object?>
      {
        ["name"] = alignment.Name,
        ["handle"] = CivilObjectUtils.GetHandle(alignment),
        ["type"] = MapAlignmentType(CivilObjectUtils.GetStringProperty(alignment, "AlignmentType") ?? alignment.GetType().Name),
        ["style"] = CivilObjectUtils.GetName(transaction.GetObject(alignment.StyleId, OpenMode.ForRead)) ?? string.Empty,
        ["layer"] = alignment.Layer,
        ["length"] = alignment.Length,
        ["startStation"] = alignment.StartingStation,
        ["endStation"] = alignment.EndingStation,
        ["entityCount"] = entities.Count,
        ["entities"] = entities,
        ["dependentProfiles"] = dependentProfiles,
        ["dependentCorridors"] = new List<string>(),
        ["isReference"] = CivilObjectUtils.GetPropertyValue<bool?>(alignment, "IsReferenceObject") ?? false,
      };
    });
  }

  public static Task<object?> StationToPointAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var offset = PluginRuntime.GetOptionalDouble(parameters, "offset") ?? 0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      double x = 0;
      double y = 0;
      alignment.PointLocation(station, offset, ref x, ref y);

      return new Dictionary<string, object?>
      {
        ["x"] = x,
        ["y"] = y,
        ["station"] = station,
        ["offset"] = offset,
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  public static Task<object?> SampleStationsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var offset = PluginRuntime.GetOptionalDouble(parameters, "offset") ?? 0;
    var stationsNode = PluginRuntime.GetParameter(parameters, "stations") as JsonArray;
    if (stationsNode == null || stationsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "alignmentSampleStations requires at least one station.");
    }
    if (stationsNode.Count > 200)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "alignmentSampleStations accepts at most 200 stations.");
    }

    var stations = stationsNode.Select(node =>
      PluginRuntime.GetRequiredDoubleFromNode(node, "stations[]"))
      .ToArray();

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var units = CivilObjectUtils.LinearUnits(database);
      var samples = new List<Dictionary<string, object?>>(stations.Length);

      foreach (var station in stations)
      {
        double x = 0;
        double y = 0;
        alignment.PointLocation(station, offset, ref x, ref y);
        samples.Add(new Dictionary<string, object?>
        {
          ["x"] = x,
          ["y"] = y,
          ["station"] = station,
          ["offset"] = offset,
          ["units"] = units,
        });
      }

      return new Dictionary<string, object?> { ["samples"] = samples, ["count"] = samples.Count, ["returned"] = samples.Count };
    });
  }

  public static Task<object?> PointToStationAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      double station = 0;
      double offset = 0;
      alignment.StationOffset(x, y, ref station, ref offset);

      return new Dictionary<string, object?>
      {
        ["station"] = station,
        ["offset"] = offset,
        ["distanceFromAlignment"] = Math.Abs(offset),
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  public static Task<object?> CreateAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    // 支持两种模式：
    //  1) handle 模式：直接引用图中已有 polyline（保留弧段 bulge，不删原线）
    //  2) points 模式：传顶点坐标新建（可选 bulges）
    var existingHandle = PluginRuntime.GetOptionalString(parameters, "handle");
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (string.IsNullOrWhiteSpace(existingHandle) && (pointsNode == null || pointsNode.Count < 2))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createAlignment requires 'handle' (existing polyline) or at least two 'points'.");
    }

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      ObjectId polylineId;
      if (!string.IsNullOrWhiteSpace(existingHandle))
      {
        // 引用已有 polyline（保留弧段）
        var existingId = database.GetObjectId(false, new Handle(Convert.ToInt64(existingHandle, 16)), 0);
        var existing = CivilObjectUtils.GetRequiredObject<Polyline>(transaction, existingId, OpenMode.ForRead);
        polylineId = existingId;
      }
      else
      {
        using var polyline = new Polyline();
        var bulgesNode = PluginRuntime.GetParameter(parameters, "bulges") as JsonArray;
        for (var index = 0; index < pointsNode!.Count; index++)
        {
          // 2026-12-12 真机：旧实现只认 {x,y} 对象，传 [x,y] 时 **静默 continue** →
          // 建出一条 0 顶点的多段线 → 空路线（length 0, entityCount 0）却回 created:true。
          // createPolyline 在 P33 已经修过同样的问题，这里是对齐。
          double px, py;
          if (pointsNode[index] is JsonObject point)
          {
            px = PluginRuntime.GetRequiredDoubleFromNode(point["x"], $"points[{index}].x");
            py = PluginRuntime.GetRequiredDoubleFromNode(point["y"], $"points[{index}].y");
          }
          else if (pointsNode[index] is JsonArray arr && arr.Count >= 2)
          {
            px = PluginRuntime.GetRequiredDoubleFromNode(arr[0], $"points[{index}][0]");
            py = PluginRuntime.GetRequiredDoubleFromNode(arr[1], $"points[{index}][1]");
          }
          else
          {
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"points[{index}] must be {{x,y}} or [x,y] (nothing was created).");
          }

          double bulge = 0;
          if (bulgesNode != null && index < bulgesNode.Count)
          {
            bulge = PluginRuntime.GetRequiredDoubleFromNode(bulgesNode[index], $"bulges[{index}]");
          }
          polyline.AddVertexAt(polyline.NumberOfVertices, new Point2d(px, py), bulge, 0, 0);
        }

        if (polyline.NumberOfVertices < 2)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"createAlignment needs at least 2 usable points; only {polyline.NumberOfVertices} were parsed (nothing was created).");
        }

        polylineId = modelSpace.AppendEntity(polyline);
        transaction.AddNewlyCreatedDBObject(polyline, true);
      }

      var polylineOptions = new PolylineOptions
      {
        // 必须 false：true 会把 polyline 直线段当切线自动重算圆曲线，
        // 忽略原始 bulge 圆弧 → 带弧多段线转路线后圆弧丢失（2026-08-05 实测）
        AddCurvesBetweenTangents = false,
        EraseExistingEntities = string.IsNullOrWhiteSpace(existingHandle),
        PlineId = polylineId,
      };

      var layerId = LookupUtils.GetLayerId(database, transaction, PluginRuntime.GetOptionalString(parameters, "layer"));
      var styleId = LookupUtils.GetAlignmentStyleId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var labelSetId = LookupUtils.GetAlignmentLabelSetId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "labelSet"));
      var siteId = LookupUtils.GetSiteId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "site"));

      var alignmentId = Alignment.Create(civilDoc, polylineOptions, name, siteId, layerId, styleId, labelSetId);
      var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignmentId, OpenMode.ForRead);

      return new Dictionary<string, object?>
      {
        ["name"] = alignment.Name,
        ["handle"] = CivilObjectUtils.GetHandle(alignment),
        ["created"] = true,
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 路线里真的右几何（有实体且长度 > 0）。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var created = CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, name);
      var entityCount = created.Entities.Count;
      var length = created.Length;
      var verified = entityCount >= 1 && length > 0;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : $"entityCount={entityCount}, length={length}",
        new Dictionary<string, object?>
        {
          ["actualEntityCount"] = entityCount,
          ["actualLength"] = length,
        });
    });
  }

  public static Task<object?> DeleteAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var writeAlignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignment.ObjectId, OpenMode.ForWrite);
      writeAlignment.Erase();

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["deleted"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var gone = true;
      try { CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, name); gone = false; } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      return MutationEvidence.Mark(dict, gone, gone ? null : "alignment '" + name + "' still resolvable after commit",
        new Dictionary<string, object?> { ["actualAlignmentExists"] = !gone });
    });
  }

  private static Dictionary<string, object?> ToAlignmentSummary(Alignment alignment)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = alignment.Name,
      ["handle"] = CivilObjectUtils.GetHandle(alignment),
      ["type"] = MapAlignmentType(CivilObjectUtils.GetStringProperty(alignment, "AlignmentType") ?? alignment.GetType().Name),
      ["length"] = alignment.Length,
      ["startStation"] = alignment.StartingStation,
      ["endStation"] = alignment.EndingStation,
      ["site"] = CivilObjectUtils.GetStringProperty(alignment, "SiteName"),
      ["profileCount"] = alignment.GetProfileIds().Count,
      ["isReference"] = CivilObjectUtils.GetPropertyValue<bool?>(alignment, "IsReferenceObject") ?? false,
    };
  }

  private static string MapAlignmentType(string? value)
  {
    var text = value?.ToLowerInvariant() ?? string.Empty;
    if (text.Contains("offset"))
    {
      return "offset";
    }

    if (text.Contains("rail"))
    {
      return "rail";
    }

    if (text.Contains("curb"))
    {
      return "curb_return";
    }

    return "centerline";
  }

  private static string MapAlignmentEntityType(string? value)
  {
    var text = value?.ToLowerInvariant() ?? string.Empty;
    if (text.Contains("spiral"))
    {
      return "spiral";
    }

    if (text.Contains("curve") || text.Contains("arc"))
    {
      return "arc";
    }

    return "line";
  }
}
