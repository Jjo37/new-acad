using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for Civil 3D Point Group management and point export/transform.
///
/// Uses the documented PointGroup and StandardPointGroupQuery managed APIs.
/// </summary>
public static class PointGroupCommands
{
  // -------------------------------------------------------------------------
  // createPointGroup
  // -------------------------------------------------------------------------

  public static Task<object?> CreatePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? string.Empty;
    var includeNumbers = PluginRuntime.GetOptionalString(parameters, "includeNumbers");
    var excludeNumbers = PluginRuntime.GetOptionalString(parameters, "excludeNumbers");
    var includeDescriptions = PluginRuntime.GetOptionalString(parameters, "includeDescriptions");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var newGroupId = civilDoc.PointGroups.Add(name);
      var newGroup = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, newGroupId, OpenMode.ForWrite);
      newGroup.Description = description;
      ApplyStandardQuery(newGroup, includeNumbers, excludeNumbers, includeDescriptions);

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["handle"] = CivilObjectUtils.GetHandle(newGroup),
        ["created"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      PointGroup? actual = null;
      try { actual = FindPointGroupByName(civilDoc, vtx, name, OpenMode.ForRead); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (actual == null) return MutationEvidence.Mark(dict, false, "point group '" + name + "' not found after commit");
      var descOk = string.IsNullOrEmpty(description) || string.Equals(actual.Description ?? string.Empty, description, StringComparison.Ordinal);
      return MutationEvidence.Mark(dict, descOk, descOk ? null : "description is '" + actual.Description + "', expected '" + description + "'",
        new Dictionary<string, object?> { ["actualDescription"] = actual.Description });
    });
  }

  // -------------------------------------------------------------------------
  // updatePointGroup
  // -------------------------------------------------------------------------

  public static Task<object?> UpdatePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var includeNumbers = PluginRuntime.GetOptionalString(parameters, "includeNumbers");
    var excludeNumbers = PluginRuntime.GetOptionalString(parameters, "excludeNumbers");
    var includeDescriptions = PluginRuntime.GetOptionalString(parameters, "includeDescriptions");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var group = FindPointGroupByName(civilDoc, transaction, name, OpenMode.ForWrite);

      if (description != null) group.Description = description;
      ApplyStandardQuery(group, includeNumbers, excludeNumbers, includeDescriptions);

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["updated"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      PointGroup? actual = null;
      try { actual = FindPointGroupByName(civilDoc, vtx, name, OpenMode.ForRead); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (actual == null) return MutationEvidence.Mark(dict, false, "point group '" + name + "' not found after commit");
      var q = actual.GetQuery() as StandardPointGroupQuery;
      var problems = new List<string>();
      if (description != null && !string.Equals(actual.Description ?? string.Empty, description, StringComparison.Ordinal)) problems.Add("description");
      if (includeNumbers != null && !string.Equals(q?.IncludeNumbers ?? string.Empty, includeNumbers, StringComparison.Ordinal)) problems.Add("includeNumbers");
      if (excludeNumbers != null && !string.Equals(q?.ExcludeNumbers ?? string.Empty, excludeNumbers, StringComparison.Ordinal)) problems.Add("excludeNumbers");
      if (includeDescriptions != null && !string.Equals(q?.IncludeRawDescriptions ?? string.Empty, includeDescriptions, StringComparison.Ordinal)) problems.Add("includeDescriptions");
      var ok = problems.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "read-back differs: " + string.Join(",", problems),
        new Dictionary<string, object?> { ["actualDescription"] = actual.Description, ["actualIncludeNumbers"] = q?.IncludeNumbers, ["actualExcludeNumbers"] = q?.ExcludeNumbers });
    });
  }

  // -------------------------------------------------------------------------
  // deletePointGroup
  // -------------------------------------------------------------------------

  public static Task<object?> DeletePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var group = FindPointGroupByName(civilDoc, transaction, name, OpenMode.ForWrite);
      group.Erase();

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
      try { FindPointGroupByName(civilDoc, vtx, name, OpenMode.ForRead); gone = false; } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      return MutationEvidence.Mark(dict, gone, gone ? null : "point group '" + name + "' still resolvable after commit",
        new Dictionary<string, object?> { ["actualGroupExists"] = !gone });
    });
  }

  // -------------------------------------------------------------------------
  // exportCogoPoints
  // -------------------------------------------------------------------------

  public static Task<object?> ExportCogoPointsAsync(JsonObject? parameters)
  {
    var format = PluginRuntime.GetOptionalString(parameters, "format") ?? "pnezd";
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName");
    var numbersNode = PluginRuntime.GetParameter(parameters, "pointNumbers") as JsonArray;
    var delimiter = PluginRuntime.GetOptionalString(parameters, "delimiter") ?? ",";
    // 2026-11-18 P32: 2405 个点的 pnezd 就 ~50KB，6 万点的项目图上直接吐几 MB ——
    // 超 64KB 会被 ResultSummarizer 砍成一半且形状不定。这里按字节预算只吐前 N 行，并自证截断。
    var byteBudget = BulkResponse.ResolveBudget(parameters);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      HashSet<uint>? allowedNumbers = null;

      if (!string.IsNullOrWhiteSpace(groupName))
      {
        var group = FindPointGroupByName(civilDoc, transaction, groupName!, OpenMode.ForRead);
        allowedNumbers = new HashSet<uint>(group.GetPointNumbers());
      }

      if (numbersNode != null && numbersNode.Count > 0)
      {
        var explicit_ = new HashSet<uint>(numbersNode.Select(n => (uint)PluginRuntime.GetRequiredIntFromNode(n, "pointNumbers[]")).Where(n => n > 0));
        allowedNumbers = allowedNumbers == null ? explicit_ : new HashSet<uint>(allowedNumbers.Intersect(explicit_));
      }

      var sb = new StringBuilder();
      var exportedCount = 0;
      var bytes = 0;
      var truncated = false;
      var selectedCount = 0;

      foreach (ObjectId objectId in civilDoc.CogoPoints)
      {
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
        if (allowedNumbers != null && !allowedNumbers.Contains(point.PointNumber)) continue;
        selectedCount++;

        var line = format switch
        {
          "pnezd" => $"{point.PointNumber}{delimiter}{point.Location.X}{delimiter}{point.Location.Y}{delimiter}{point.Location.Z}{delimiter}{point.RawDescription}",
          "penz" => $"{point.PointNumber}{delimiter}{point.Location.X}{delimiter}{point.Location.Z}{delimiter}{point.Location.Y}{delimiter}{point.RawDescription}",
          "xyzd" => $"{point.Location.X}{delimiter}{point.Location.Y}{delimiter}{point.Location.Z}{delimiter}{point.RawDescription}",
          "xyz" => $"{point.Location.X}{delimiter}{point.Location.Y}{delimiter}{point.Location.Z}",
          "csv" => $"{point.PointNumber}{delimiter}{point.PointName}{delimiter}{point.Location.X}{delimiter}{point.Location.Y}{delimiter}{point.Location.Z}{delimiter}{point.RawDescription}",
          _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported export format: {format}"),
        };

        var lineWithBreak = line + "\n";
        var size = System.Text.Encoding.UTF8.GetByteCount(lineWithBreak);
        if (exportedCount > 0 && bytes + size > byteBudget) { truncated = true; break; }
        sb.Append(lineWithBreak);
        bytes += size;
        exportedCount++;
      }

      var payload = new Dictionary<string, object?>
      {
        ["format"] = format,
        ["selectedCount"] = selectedCount,
        ["exportedCount"] = exportedCount,
        ["count"] = exportedCount,
        ["returned"] = exportedCount,
        ["truncated"] = truncated,
        ["responseByteBudget"] = byteBudget,
        ["data"] = sb.ToString(),
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
      if (truncated)
        payload["hint"] = "Response hit the byte budget - only the first exportedCount of selectedCount points are in data. Narrow with pointNumbers / groupName, or raise maxResponseBytes (fullResult:true lifts the 90% cap).";
      return payload;
    });
  }

  // -------------------------------------------------------------------------
  // transformCogoPoints
  // -------------------------------------------------------------------------

  public static Task<object?> TransformCogoPointsAsync(JsonObject? parameters)
  {
    var numbersNode = PluginRuntime.GetParameter(parameters, "pointNumbers") as JsonArray;
    var translateX = PluginRuntime.GetOptionalDouble(parameters, "translateX") ?? 0;
    var translateY = PluginRuntime.GetOptionalDouble(parameters, "translateY") ?? 0;
    var translateZ = PluginRuntime.GetOptionalDouble(parameters, "translateZ") ?? 0;
    var rotateRadians = PluginRuntime.GetOptionalDouble(parameters, "rotateRadians") ?? 0;
    var scaleFactor = PluginRuntime.GetOptionalDouble(parameters, "scaleFactor") ?? 1.0;
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName");

    // 2026-12-15：提交后回读 —— 每个点的新坐标必须等于「变换前坐标按参数推导」的结果
    var expected = new Dictionary<uint, Point3d>();

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      HashSet<uint>? targetNumbers = null;

      if (numbersNode != null && numbersNode.Count > 0)
      {
        targetNumbers = new HashSet<uint>(numbersNode.Select(n => (uint)PluginRuntime.GetRequiredIntFromNode(n, "pointNumbers[]")).Where(n => n > 0));
      }
      else if (!string.IsNullOrWhiteSpace(groupName))
      {
        var group = FindPointGroupByName(civilDoc, transaction, groupName!, OpenMode.ForRead);
        targetNumbers = new HashSet<uint>(group.GetPointNumbers());
      }

      var transformedCount = 0;
      var sinRot = Math.Sin(rotateRadians);
      var cosRot = Math.Cos(rotateRadians);

      foreach (ObjectId objectId in civilDoc.CogoPoints)
      {
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
        if (targetNumbers != null && !targetNumbers.Contains(point.PointNumber)) continue;

        var writablePoint = transaction.GetObject(objectId, OpenMode.ForWrite) as CogoPoint;
        if (writablePoint == null) continue;

        var x = writablePoint.Location.X;
        var y = writablePoint.Location.Y;
        var z = writablePoint.Location.Z;

        // Scale around origin
        x *= scaleFactor;
        y *= scaleFactor;

        // Rotate around origin
        if (rotateRadians != 0)
        {
          var rx = x * cosRot - y * sinRot;
          var ry = x * sinRot + y * cosRot;
          x = rx;
          y = ry;
        }

        // Translate
        x += translateX;
        y += translateY;
        z += translateZ;

        SetPointCoordinate(writablePoint, x, y, z);
        expected[writablePoint.PointNumber] = new Point3d(x, y, z);
        transformedCount++;
      }

      return new Dictionary<string, object?>
      {
        ["transformedCount"] = transformedCount,
        ["translateX"] = translateX,
        ["translateY"] = translateY,
        ["translateZ"] = translateZ,
        ["rotateRadians"] = rotateRadians,
        ["scaleFactor"] = scaleFactor,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var verifiedPoints = 0; var mismatched = 0; var detail = new List<string>();
      foreach (ObjectId objectId in civilDoc.CogoPoints)
      {
        var pt = CivilObjectUtils.GetRequiredObject<CogoPoint>(vtx, objectId, OpenMode.ForRead);
        if (!expected.TryGetValue(pt.PointNumber, out var exp)) continue;
        if (MutationEvidence.NearPoint(pt.Location, exp, 1e-3)) verifiedPoints++;
        else
        {
          mismatched++;
          detail.Add(pt.PointNumber + ":(" + pt.Location.X.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "," + pt.Location.Y.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ")");
        }
      }
      var missing = expected.Count - verifiedPoints - mismatched;
      if (missing > 0) detail.Add("missing=" + missing);
      var ok = expected.Count > 0 && mismatched == 0 && missing == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "verifiedPoints=" + verifiedPoints + ", expected=" + expected.Count + (detail.Count > 0 ? " [" + string.Join(",", detail) + "]" : ""),
        new Dictionary<string, object?>
        {
          ["actualVerifiedPoints"] = verifiedPoints,
          ["actualExpectedPoints"] = expected.Count,
          ["actualMismatched"] = mismatched + missing,
        });
    });
  }

  // -------------------------------------------------------------------------
  // Private helpers
  // -------------------------------------------------------------------------

  private static PointGroup FindPointGroupByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name,
    OpenMode mode)
  {
    var names = new List<string?>();
    foreach (ObjectId objectId in civilDoc.PointGroups)
    {
      var group = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, objectId, mode);
      names.Add(group.Name);
      if (string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return group;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", CivilObjectUtils.NotFoundHint("Point group", name, names));
  }

  private static void ApplyStandardQuery(
    PointGroup group,
    string? includeNumbers,
    string? excludeNumbers,
    string? includeDescriptions)
  {
    if (includeNumbers == null && excludeNumbers == null && includeDescriptions == null)
    {
      return;
    }

    var existingQuery = group.GetQuery();
    if (existingQuery is not null && existingQuery is not StandardPointGroupQuery)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"Point group '{group.Name}' uses a custom query. Standard filters were not applied because doing so would discard its existing QueryString criteria.");
    }

    var query = existingQuery as StandardPointGroupQuery ?? new StandardPointGroupQuery();
    if (includeNumbers != null) query.IncludeNumbers = includeNumbers;
    if (excludeNumbers != null) query.ExcludeNumbers = excludeNumbers;
    if (includeDescriptions != null) query.IncludeRawDescriptions = includeDescriptions;
    group.SetQuery(query);
    group.Update();
  }

  private static void SetPointCoordinate(CogoPoint point, double x, double y, double z)
  {
    try
    {
      point.Easting = x;
      point.Northing = y;
      point.Elevation = z;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"COGO point {point.PointNumber} could not be moved: {exception.Message}");
    }
  }
}
