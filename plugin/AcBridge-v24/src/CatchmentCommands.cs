using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Backend commands for Civil 3D catchment management.
/// Uses the verified Autodesk.Civil.DatabaseServices.Catchment class from AeccDbMgd.dll.
/// CatchmentGroup collection access uses reflection for forward-compatibility with 2023+ API.
/// </summary>
public static class CatchmentCommands
{
  // ──────────────────────────────────────────────
  //  List Catchment Groups
  // ──────────────────────────────────────────────
  public static Task<object?> ListCatchmentGroupsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupIds = GetCatchmentGroupIds(civilDoc, database);
      var groups = new List<Dictionary<string, object?>>();

      foreach (var groupId in groupIds)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        if (groupObj == null) continue;

        var name = CivilObjectUtils.GetName(groupObj) ?? "(unnamed)";
        var handle = CivilObjectUtils.GetHandle(groupObj);

        // Enumerate catchments in this group
        var catchmentIds = GetCatchmentIdsInGroup(groupObj);
        var catchmentNames = new List<string>();
        foreach (var cId in catchmentIds)
        {
          var cObj = transaction.GetObject(cId, OpenMode.ForRead);
          var cName = CivilObjectUtils.GetName(cObj);
          if (cName != null) catchmentNames.Add(cName);
        }

        groups.Add(new Dictionary<string, object?>
        {
          ["name"] = name,
          ["handle"] = handle,
          ["catchmentCount"] = catchmentNames.Count,
          ["catchmentNames"] = catchmentNames,
        });
      }

      var result = new Dictionary<string, object?>
      {
        ["groups"] = groups,
        ["count"] = groups.Count,
        ["totalGroups"] = groups.Count,
      };
      if (groups.Count == 0) result["emptyReason"] = "no catchment group in this drawing";
      return result;
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Group (detailed)
  // ──────────────────────────────────────────────
  public static Task<object?> GetCatchmentGroupAsync(JsonObject? parameters)
  {
    var groupName = PluginRuntime.GetRequiredString(parameters, "groupName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupId = FindCatchmentGroupByName(civilDoc, database, transaction, groupName);
      var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
      var catchmentIds = GetCatchmentIdsInGroup(groupObj);

      var catchments = new List<Dictionary<string, object?>>();
      foreach (var cId in catchmentIds)
      {
        var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, OpenMode.ForRead);
        catchments.Add(ToCatchmentSummary(catchment));
      }

      return new Dictionary<string, object?>
      {
        ["groupName"] = CivilObjectUtils.GetName(groupObj),
        ["handle"] = CivilObjectUtils.GetHandle(groupObj!),
        ["catchments"] = catchments,
        ["catchmentCount"] = catchments.Count,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  List All Catchments (across all groups)
  // ──────────────────────────────────────────────
  public static Task<object?> ListCatchmentsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupIds = GetCatchmentGroupIds(civilDoc, database);
      var allCatchments = new List<Dictionary<string, object?>>();

      foreach (var groupId in groupIds)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        var groupName = CivilObjectUtils.GetName(groupObj) ?? "(unnamed)";
        var catchmentIds = GetCatchmentIdsInGroup(groupObj);

        foreach (var cId in catchmentIds)
        {
          var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, OpenMode.ForRead);
          var summary = ToCatchmentSummary(catchment);
          summary["groupName"] = groupName;
          allCatchments.Add(summary);
        }
      }

      var result = new Dictionary<string, object?>
      {
        ["catchments"] = allCatchments,
        ["count"] = allCatchments.Count,
        ["totalCatchments"] = allCatchments.Count,
      };
      if (allCatchments.Count == 0) result["emptyReason"] = groupIds.Count == 0
        ? "no catchment group in this drawing (catchments live inside catchment groups)"
        : "no catchment in the " + groupIds.Count + " catchment group(s) of this drawing";
      return result;
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Properties (detailed)
  // ──────────────────────────────────────────────
  public static Task<object?> GetCatchmentPropertiesAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead);
      return ToCatchmentDetail(catchment, transaction);
    });
  }

  // ──────────────────────────────────────────────
  //  Set Catchment Properties (edit)
  // ──────────────────────────────────────────────
  public static Task<object?> SetCatchmentPropertiesAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    // Optional editable properties
    var runoffCoefficient = PluginRuntime.GetOptionalDouble(parameters, "runoffCoefficient");
    var manningsCoefficient = PluginRuntime.GetOptionalDouble(parameters, "manningsCoefficient");
    var curveNumber = PluginRuntime.GetOptionalDouble(parameters, "curveNumber");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var newName = PluginRuntime.GetOptionalString(parameters, "newName");

    // 2026-12-15：提交后回读 —— 每个请求改的属性必须读回成请求值
    var targetHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForWrite);
      var changes = new List<string>();

      if (runoffCoefficient.HasValue)
      {
        catchment.RunoffCoefficient = runoffCoefficient.Value;
        changes.Add($"RunoffCoefficient={runoffCoefficient.Value}");
      }

      if (manningsCoefficient.HasValue)
      {
        TrySetDeprecatedProperty(catchment, manningsCoefficient.Value, "ManningsCoefficient");
        changes.Add($"ManningsCoefficient={manningsCoefficient.Value}");
      }

      if (curveNumber.HasValue)
      {
        TrySetDeprecatedProperty(catchment, (int)Math.Round(curveNumber.Value), "CompositeCurveNumber", "CurveNumber");
        changes.Add($"CurveNumber={curveNumber.Value}");
      }

      if (!string.IsNullOrWhiteSpace(description))
      {
        catchment.Description = description;
        changes.Add($"Description={description}");
      }

      if (!string.IsNullOrWhiteSpace(newName))
      {
        catchment.Name = newName;
        changes.Add($"Name={newName}");
      }

      if (changes.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "setCatchmentProperties requires at least one property to change (runoffCoefficient, manningsCoefficient, curveNumber, description, newName).");
      }

      targetHandle = CivilObjectUtils.GetHandle(catchment);
      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchment.Name,
        ["handle"] = targetHandle,
        ["changes"] = changes,
        ["updatedProperties"] = ToCatchmentSummary(catchment),
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, targetHandle, out var ent) || ent is not Catchment actual)
        return MutationEvidence.Mark(dict, false, "catchment " + (targetHandle ?? "?") + " not found after commit");
      var mismatches = new List<string>();
      if (runoffCoefficient.HasValue && Math.Abs(actual.RunoffCoefficient - runoffCoefficient.Value) > 1e-6)
        mismatches.Add("RunoffCoefficient=" + actual.RunoffCoefficient.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture));
      if (manningsCoefficient.HasValue)
      {
        var v = SafeGetDouble(actual, "ManningsCoefficient");
        if (!v.HasValue || Math.Abs(v.Value - manningsCoefficient.Value) > 1e-6)
          mismatches.Add("ManningsCoefficient=" + (v.HasValue ? v.Value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) : "null"));
      }
      if (curveNumber.HasValue)
      {
        var v = SafeGetDouble(actual, "CompositeCurveNumber", "CurveNumber");
        if (!v.HasValue || Math.Abs(v.Value - (int)Math.Round(curveNumber.Value)) > 1e-6)
          mismatches.Add("CurveNumber=" + (v.HasValue ? v.Value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) : "null"));
      }
      if (!string.IsNullOrWhiteSpace(description) && !string.Equals(actual.Description ?? "", description, StringComparison.Ordinal))
        mismatches.Add("Description=" + actual.Description);
      if (!string.IsNullOrWhiteSpace(newName) && !string.Equals(actual.Name, newName, StringComparison.Ordinal))
        mismatches.Add("Name=" + actual.Name);
      var ok = mismatches.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "read-back mismatch: " + string.Join("; ", mismatches),
        new Dictionary<string, object?>
        {
          ["actualRunoffCoefficient"] = SafeGet(() => actual.RunoffCoefficient),
          ["actualManningsCoefficient"] = SafeGetDouble(actual, "ManningsCoefficient"),
          ["actualCurveNumber"] = SafeGetDouble(actual, "CompositeCurveNumber", "CurveNumber"),
          ["actualDescription"] = actual.Description,
          ["actualName"] = actual.Name,
        });
    });
  }

  // ──────────────────────────────────────────────
  //  Copy Catchment To Group
  // ──────────────────────────────────────────────
  public static Task<object?> CopyCatchmentToGroupAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");
    var targetGroupName = PluginRuntime.GetRequiredString(parameters, "targetGroupName");

    // 2026-12-15：提交后回读 —— 副本必须在新组里、源对象还在、面积一致
    var createdHandle = "";
    var sourceHandle = "";
    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead);
      var targetGroupId = FindCatchmentGroupByName(civilDoc, database, transaction, targetGroupName);

      // Catchment.CreateCopy is a static method: Catchment.CreateCopy(ObjectId catchmentId, ObjectId groupId)
      var newCatchmentId = Catchment.CreateCopy(catchment.ObjectId, targetGroupId);
      var newCatchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, newCatchmentId, OpenMode.ForRead);
      createdHandle = CivilObjectUtils.GetHandle(newCatchment);
      sourceHandle = CivilObjectUtils.GetHandle(catchment);

      return new Dictionary<string, object?>
      {
        ["sourceCatchment"] = catchmentName,
        ["targetGroup"] = targetGroupName,
        ["newCatchmentName"] = newCatchment.Name,
        ["newCatchmentHandle"] = createdHandle,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      if (!MutationEvidence.TryResolve(database, vtx, createdHandle, out var ent) || ent is not Catchment created)
        return MutationEvidence.Mark(dict, false, "copied catchment " + (createdHandle ?? "?") + " not found after commit");
      var source = MutationEvidence.TryResolve(database, vtx, sourceHandle, out var se) ? se as Catchment : null;
      var groupObj = vtx.GetObject(created.ContainingGroupId, OpenMode.ForRead);
      var groupName = CivilObjectUtils.GetName(groupObj) ?? "";
      var inTarget = string.Equals(groupName, targetGroupName, StringComparison.OrdinalIgnoreCase);
      var sourceAlive = source != null;
      var areaOk = source != null && Math.Abs(created.Area2d - source.Area2d) <= Math.Max(1e-6, Math.Abs(source.Area2d) * 1e-6);
      var ok = inTarget && sourceAlive && areaOk;
      return MutationEvidence.Mark(dict, ok, ok ? null : "group=" + groupName + ", sourceAlive=" + sourceAlive + ", area=" + created.Area2d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + (source != null ? " vs " + source.Area2d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : ""),
        new Dictionary<string, object?>
        {
          ["actualGroup"] = groupName,
          ["actualSourceAlive"] = sourceAlive,
          ["actualArea2d"] = created.Area2d,
        });
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Flow Path
  // ──────────────────────────────────────────────
  public static Task<object?> GetCatchmentFlowPathAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead);

      var flowPath = CivilObjectUtils.GetPropertyValue<object>(catchment, "FlowPath")
        ?? CivilObjectUtils.InvokeMethod(catchment, "GetFlowPath");
      if (flowPath == null)
      {
        return new Dictionary<string, object?>
        {
          ["catchmentName"] = catchmentName,
          ["hasFlowPath"] = false,
          ["points"] = new List<object>(),
        };
      }

      // Extract flow path points via reflection since FlowPath might be an entity with geometry
      var points = new List<Dictionary<string, double>>();
      try
      {
        // Try to get points from the flow path object
        var pointsCollection = Civil3DCompatibility.GetPropertyValue(flowPath, "Points");
        if (pointsCollection != null)
        {
          if (pointsCollection is Point3dCollection pt3dCol)
          {
            foreach (Point3d pt in pt3dCol)
            {
              points.Add(new Dictionary<string, double>
              {
                ["x"] = pt.X,
                ["y"] = pt.Y,
                ["z"] = pt.Z,
              });
            }
          }
        }
      }
      catch
      {
        // Flow path geometry extraction failed — return empty
      }

      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchmentName,
        ["hasFlowPath"] = true,
        ["pointCount"] = points.Count,
        ["points"] = points,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Boundary
  // ──────────────────────────────────────────────
  public static Task<object?> GetCatchmentBoundaryAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead);

      var points2d = new List<Dictionary<string, double>>();
      try
      {
        var boundary2d = catchment.BoundaryPolyline2d;
        if (boundary2d != null)
        {
          foreach (Point2d pt in boundary2d)
          {
            points2d.Add(new Dictionary<string, double>
            {
              ["x"] = pt.X,
              ["y"] = pt.Y,
            });
          }
        }
      }
      catch
      {
        // Boundary extraction failed
      }

      var points3d = new List<Dictionary<string, double>>();
      try
      {
        var boundary3d = catchment.BoundaryPolyline3d;
        if (boundary3d != null)
        {
          foreach (Point3d pt in boundary3d)
          {
            points3d.Add(new Dictionary<string, double>
            {
              ["x"] = pt.X,
              ["y"] = pt.Y,
              ["z"] = pt.Z,
            });
          }
        }
      }
      catch
      {
        // 3D boundary extraction failed
      }

      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchmentName,
        ["boundary2dPointCount"] = points2d.Count,
        ["boundary2dPoints"] = points2d,
        ["boundary3dPointCount"] = points3d.Count,
        ["boundary3dPoints"] = points3d,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Helpers
  // ──────────────────────────────────────────────

  /// <summary>
  /// Gets catchment group ObjectIds from CivilDocument.GetCatchmentGroups() via reflection
  /// for forward-compatibility. Falls back to Database extension method.
  /// </summary>
  private static List<ObjectId> GetCatchmentGroupIds(object civilDoc, Database database)
  {
    var ids = new List<ObjectId>();
    if (Civil3DCompatibility.TryInvokeMethod(civilDoc, "GetCatchmentGroups", out var result))
    {
      foreach (var id in CivilObjectUtils.ToObjectIds(result))
      {
        ids.Add(id);
      }
    }

    if (ids.Count > 0) return ids;

    if (Civil3DCompatibility.TryInvokeLoadedStaticMethod(
      "GetCivilCatchmentGroups", typeof(Database), out result, database))
    {
      foreach (var id in CivilObjectUtils.ToObjectIds(result))
      {
        ids.Add(id);
      }
    }

    return ids;
  }

  /// <summary>
  /// Gets catchment ObjectIds from a group object. Group typically has a method or
  /// property to enumerate its child catchment IDs.
  /// </summary>
  private static List<ObjectId> GetCatchmentIdsInGroup(AcDbObject? groupObj)
  {
    if (groupObj == null) return new List<ObjectId>();

    var ids = new List<ObjectId>();

    // 2026-12-15 真机（空白图自建汇水区）：CatchmentGroup 的真实成员是 GetAllCatchmentIds()，
    // 旧写法找 GetCatchmentIds / CatchmentIds 都不存在 → 永远空列表。
    if (Civil3DCompatibility.TryInvokeMethod(groupObj, "GetAllCatchmentIds", out var result))
    {
      foreach (var id in CivilObjectUtils.ToObjectIds(result))
      {
        ids.Add(id);
      }
    }

    if (ids.Count > 0) return ids;

    if (Civil3DCompatibility.TryInvokeMethod(groupObj, "GetCatchmentIds", out result))
    {
      foreach (var id in CivilObjectUtils.ToObjectIds(result))
      {
        ids.Add(id);
      }
    }

    if (ids.Count > 0) return ids;

    result = Civil3DCompatibility.GetPropertyValue(groupObj, "CatchmentIds");
    if (result != null)
    {
      foreach (var id in CivilObjectUtils.ToObjectIds(result))
      {
        ids.Add(id);
      }
    }

    return ids;
  }

  private static ObjectId FindCatchmentGroupByName(object civilDoc, Database database, Transaction transaction, string name)
  {
    var groupIds = GetCatchmentGroupIds(civilDoc, database);
    var names = new List<string?>();
    foreach (var gId in groupIds)
    {
      var groupObj = transaction.GetObject(gId, OpenMode.ForRead);
      var gName = CivilObjectUtils.GetName(groupObj);
      names.Add(gName);
      if (string.Equals(gName, name, StringComparison.OrdinalIgnoreCase))
      {
        return gId;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", CivilObjectUtils.NotFoundHint("Catchment group", name, names));
  }

  private static Catchment FindCatchmentByName(object civilDoc, Database database, Transaction transaction, string name, OpenMode openMode)
  {
    var groupIds = GetCatchmentGroupIds(civilDoc, database);
    var names = new List<string?>();
    foreach (var gId in groupIds)
    {
      var groupObj = transaction.GetObject(gId, OpenMode.ForRead);
      var catchmentIds = GetCatchmentIdsInGroup(groupObj);

      foreach (var cId in catchmentIds)
      {
        var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, openMode);
        names.Add(catchment.Name);
        if (string.Equals(catchment.Name, name, StringComparison.OrdinalIgnoreCase))
        {
          return catchment;
        }
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", CivilObjectUtils.NotFoundHint("Catchment", name, names));
  }

  private static Dictionary<string, object?> ToCatchmentSummary(Catchment catchment)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = catchment.Name,
      ["handle"] = CivilObjectUtils.GetHandle(catchment),
      ["area2d"] = SafeGet(() => catchment.Area2d),
      ["perimeter2d"] = SafeGet(() => catchment.Perimeter2d),
      ["runoffCoefficient"] = SafeGet(() => catchment.RunoffCoefficient),
      ["curveNumber"] = SafeGetDouble(catchment, "CompositeCurveNumber", "CurveNumber"),
      ["timeOfConcentration"] = SafeGet(() => catchment.TimeOfConcentration),
      ["referenceSurfaceName"] = SafeGetStr(() => catchment.ReferenceSurfaceName),
    };
  }

  private static Dictionary<string, object?> ToCatchmentDetail(Catchment catchment, Transaction transaction)
  {
    var detail = ToCatchmentSummary(catchment);

    // Additional detailed properties
    detail["description"] = SafeGetStr(() => catchment.Description);
    detail["manningsCoefficient"] = SafeGetDouble(catchment, "ManningsCoefficient");
    detail["imperviousArea"] = SafeGet(() => catchment.ImperviousArea);
    detail["unconnectedImperviousArea"] = SafeGetDouble(catchment, "UnconnectedImperviousArea");
    detail["hydrologicalSoilGroup"] = SafeGetEnumText(catchment, "HydrologicalSoilGroup");
    detail["hydrologicallyMostDistantLength"] = SafeGetDouble(catchment, "FlowPathLength", "HydrologicallyMostDistantLength");
    detail["antecedentWetness"] = SafeGetEnumText(catchment, "AntecedentWetness");
    detail["exclusionary"] = SafeGet(() => catchment.Exclusionary);
    detail["referencePipeNetworkName"] = SafeGetStr(() => catchment.ReferencePipeNetworkName);
    detail["referencePipeNetworkStructureName"] = SafeGetStringProperty(catchment, "ReferenceDischargeObjectName", "ReferencePipeNetworkStructureName");
    detail["timeOfConcentrationCalculationMethod"] = SafeGetEnumText(catchment, "TimeOfConcentrationCalculationMethod");

    // Discharge point
    try
    {
      var dp = catchment.DischargePoint;
      detail["dischargePoint"] = new Dictionary<string, double>
      {
        ["x"] = dp.X,
        ["y"] = dp.Y,
        ["z"] = dp.Z,
      };
    }
    catch
    {
      detail["dischargePoint"] = null;
    }

    // Hydrologically most distant point
    try
    {
      var hmdp = catchment.HydrologicallyMostDistantPoint;
      detail["hydrologicallyMostDistantPoint"] = new Dictionary<string, double>
      {
        ["x"] = hmdp.X,
        ["y"] = hmdp.Y,
        ["z"] = hmdp.Z,
      };
    }
    catch
    {
      detail["hydrologicallyMostDistantPoint"] = null;
    }

    // Containing group name
    try
    {
      var groupId = catchment.ContainingGroupId;
      if (!groupId.IsNull)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        detail["containingGroupName"] = CivilObjectUtils.GetName(groupObj);
      }
    }
    catch
    {
      detail["containingGroupName"] = null;
    }

    return detail;
  }

  private static double? SafeGet(Func<double> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static bool? SafeGet(Func<bool> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static string? SafeGetStr(Func<string?> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static double? SafeGetDouble(object target, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      var value = CivilObjectUtils.GetDoubleProperty(target, propertyName);
      if (value.HasValue)
        return value.Value;
    }

    return null;
  }

  private static string? SafeGetStringProperty(object target, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      var value = CivilObjectUtils.GetStringProperty(target, propertyName);
      if (!string.IsNullOrWhiteSpace(value))
        return value;
    }

    return null;
  }

  private static string? SafeGetEnumText(object target, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      var value = Civil3DCompatibility.GetPropertyValue(target, propertyName);
      if (value != null) return value.ToString();
    }

    return null;
  }

  private static void TrySetDeprecatedProperty(object target, object value, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      if (Civil3DCompatibility.TrySetProperty(target, propertyName, value)) return;
    }
  }
}
