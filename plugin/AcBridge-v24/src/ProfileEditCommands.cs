using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Editing commands for Civil 3D vertical profiles and profile views:
/// add_pvi, delete_pvi, add_curve, set_grade, get_elevation,
/// check_k_values, profile_view_create, profile_view_band_set.
/// </summary>
public static class ProfileEditCommands
{
  // ─── profileAddPvi ────────────────────────────────────────────────────────

  public static Task<object?> AddPviAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var elevation = PluginRuntime.GetRequiredDouble(parameters, "elevation");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);

      try
      {
        profile.PVIs.AddPVI(station, elevation);
      }
      catch (ArgumentException aex)
      {
        // 2026-12-12 真机：空 layout profile（start=end=0）加 PVI 抛 ArgumentException，
        // 旧路径把它当 INTERNAL_ERROR（“插件崩了”）。实际是“超出 profile 范围”。
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"station {station} is outside profile '{profile.Name}' (start={profile.StartingStation:F3}, end={profile.EndingStation:F3}). " +
          "A layout profile from createLayoutProfile has zero length until geometry is added - create one from a surface first. Detail: " + aex.Message);
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["station"] = station,
        ["elevation"] = elevation,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 该桩号/高程的变坡点真的存在。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, vtx, profileName, OpenMode.ForRead);
      var pvi = FindPviNearStation(profile.PVIs, station);
      var countSeen = profile.PVIs.Count;
      // 2026-12-12 实测：layout profile 刚加完第一个 PVI，ForRead 句柄上的 PVIs 可能还没刷新。
      // 用 ForWrite 句柄再读一次（验证事务不提交，改了也不会落盘）。
      if (pvi == null)
      {
        try
        {
          var writeProfile = CivilObjectUtils.FindProfileByName(alignment, vtx, profileName, OpenMode.ForWrite);
          var pvi2 = FindPviNearStation(writeProfile.PVIs, station);
          if (pvi2 != null) { pvi = pvi2; countSeen = writeProfile.PVIs.Count; }
        }
        catch { /* 回退路径失败不影响主结论 */ }
      }
      var found = pvi != null
                  && MutationEvidence.Near(pvi.Station, station, 0.01)
                  && MutationEvidence.Near(pvi.Elevation, elevation, 1e-3);
      return MutationEvidence.Mark(dict, found,
        found ? null : $"no matching PVI (count={countSeen})",
        new Dictionary<string, object?>
        {
          ["actualPviCount"] = countSeen,
          ["actualStation"] = pvi?.Station,
          ["actualElevation"] = pvi?.Elevation,
        });
    });
  }

  // ─── profileAddPvis (2026-11-12, v1.16.0) ────────────────────────────────
  //
  // 批量加变坡点。动机：本项目 50 条竖曲线，用 profileAddPvi 逐个加 = 50 次 MCP 往返
  // （外加 50 次 profileAddCurve），AI 侧既慢又容易被轮次/超时截断；上次的绕法是拿
  // 12,043 段折线凑精度，代价是廊道重建变慢。这个入口让「50 个 PVI + 50 条竖曲线」一次到位。
  //
  // items: [{station, elevation, curveLength?}] —— 按桩号升序写入；curveLength > 0 时
  // 用对称抛物线设竖曲线（与 profileAddCurve 同一条 API）。
  // 参数全部先校验再进事务：任何一条不合法就整体不动图（不留半成品）。

  public static Task<object?> ProfileAddPvisAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var itemsNode = parameters?["items"] as JsonArray;
    if (itemsNode == null || itemsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "profileAddPvis requires a non-empty items[] array (nothing was changed).");
    }

    var items = new List<(double Station, double Elevation, double CurveLength)>();
    for (var index = 0; index < itemsNode.Count; index++)
    {
      if (itemsNode[index] is not JsonObject item)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"items[{index}] is not an object (nothing was changed).");
      }
      var station = PluginRuntime.GetRequiredDoubleFromNode(item["station"], $"items[{index}].station");
      var elevation = PluginRuntime.GetRequiredDoubleFromNode(item["elevation"], $"items[{index}].elevation");
      var curveLength = 0.0;
      if (item["curveLength"] != null)
      {
        curveLength = PluginRuntime.GetRequiredDoubleFromNode(item["curveLength"], $"items[{index}].curveLength");
        if (curveLength < 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"items[{index}].curveLength must be >= 0 (nothing was changed).");
      }
      items.Add((station, elevation, curveLength));
    }

    var ordered = items.OrderBy(x => x.Station).ToList();

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);

      var written = new List<Dictionary<string, object?>>();
      var curves = new List<Dictionary<string, object?>>();

      // 2026-11-13: 重复桩号预检。原来对已存在的 PVI 调 AddPVI 抛的是非业务异常，
      // 客户端只收到 -32603 "unexpected error"，AI 无法判断该怎么绕（真机就是这样卡死的）。
      foreach (var (station, _, _) in ordered)
      {
        var existing = FindPviNearStation(profile.PVIs, station);
        if (existing != null && Math.Abs(existing.RawStation - station) <= 0.01)
        {
          throw new JsonRpcDispatchException(
            "CIVIL3D.CONFLICT",
            $"PVI already exists near station {station} in profile '{profile.Name}'. Delete it first (profileDeletePvi) or skip that station.");
        }
      }

      foreach (var (station, elevation, curveLength) in ordered)
      {
        profile.PVIs.AddPVI(station, elevation);
        written.Add(new Dictionary<string, object?>
        {
          ["station"] = station,
          ["elevation"] = elevation,
          ["curveLength"] = curveLength,
        });
      }

      foreach (var (station, _, curveLength) in ordered)
      {
        if (curveLength <= 0) continue;
        var pvi = FindPviNearStation(profile.PVIs, station);
        if (pvi == null)
        {
          curves.Add(new Dictionary<string, object?> { ["station"] = station, ["applied"] = false, ["reason"] = "pvi-not-found-after-insert" });
          continue;
        }
        profile.Entities.AddFreeSymmetricParabolaByPVIAndCurveLength(pvi, curveLength);
        curves.Add(new Dictionary<string, object?> { ["station"] = station, ["applied"] = true, ["curveLength"] = curveLength });
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["requested"] = ordered.Count,
        ["pvisAdded"] = written.Count,
        ["curvesRequested"] = ordered.Count(x => x.CurveLength > 0),
        ["curvesApplied"] = curves.Count(x => x["applied"] is true),
        ["items"] = written,
        ["curves"] = curves,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 逐个回读 —— 每个请求的 (station, elevation) 都要能找到对应 PVI。
      //   verified 只在**全部命中**时为 true；部分命中要如实报 missing。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, vtx, profileName, OpenMode.ForRead);
      var matched = 0;
      var missing = new List<string>();
      foreach (var (station, elevation, _) in ordered)
      {
        var pvi = FindPviNearStation(profile.PVIs, station);
        if (pvi != null && MutationEvidence.Near(pvi.Station, station, 0.01) && MutationEvidence.Near(pvi.Elevation, elevation, 1e-3)) matched++;
        else missing.Add(station.ToString("F3"));
      }
      var verified = missing.Count == 0 && matched == ordered.Count;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : "missing stations: " + string.Join(",", missing),
        new Dictionary<string, object?>
        {
          ["actualMatched"] = matched,
          ["actualMissing"] = missing,
          ["actualPviCount"] = profile.PVIs.Count,
        });
    });
  }

  // ─── profileDeletePvi ─────────────────────────────────────────────────────

  public static Task<object?> DeletePviAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var pviCountBefore = -1;

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);

      pviCountBefore = profile.PVIs.Count;
      var targetPvi = FindPviNearStation(profile.PVIs, station)
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", PviNotFoundMessage(profile, station, profileName));
      try
      {
        profile.PVIs.RemoveAt(targetPvi.RawStation, targetPvi.Elevation);
      }
      catch (System.InvalidOperationException ex)
      {
        // 2026-12-16 live: Civil 3D refuses to drop the first or the last PVI ("Cound not remove the first or the last PVI").
        // Map it to INVALID_INPUT instead of letting it bubble up as INTERNAL_ERROR.
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Cannot remove the first or the last PVI of profile '{profileName}' (station {targetPvi.RawStation}): {ex.Message}");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["station"] = station,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, vtx, profileName, OpenMode.ForRead);
      var after = profile.PVIs.Count;
      var ok = pviCountBefore >= 0 && after == pviCountBefore - 1;
      return MutationEvidence.Mark(dict, ok, ok ? null : "PVI count " + after + ", expected " + (pviCountBefore - 1) + " (before " + pviCountBefore + ")",
        new Dictionary<string, object?> { ["actualPviCount"] = after, ["pviCountBefore"] = pviCountBefore });
    });
  }

  // ─── profileAddCurve ──────────────────────────────────────────────────────

  public static Task<object?> AddCurveAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var pviStation = PluginRuntime.GetRequiredDouble(parameters, "pviStation");
    var length = PluginRuntime.GetRequiredDouble(parameters, "length");
    var curveType = PluginRuntime.GetOptionalString(parameters, "curveType") ?? "symmetric_parabola";
    var entitiesBefore = -1;

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);

      if (!string.Equals(curveType, "symmetric_parabola", StringComparison.OrdinalIgnoreCase))
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Curve type '{curveType}' is not implemented. Civil 3D's typed API path currently supports symmetric_parabola only.");
      }

      var targetPvi = FindPviNearStation(profile.PVIs, pviStation);
      if (targetPvi == null)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.OBJECT_NOT_FOUND",
          PviNotFoundMessage(profile, pviStation, profileName));
      }

      entitiesBefore = profile.Entities.Count;
      try
      {
        profile.Entities.AddFreeSymmetricParabolaByPVIAndCurveLength(targetPvi, length);
      }
      catch (System.InvalidOperationException ex)
      {
        // 2026-12-16 live: C3D throws "Cannot find entity before current PVI" for the first/last PVI
        // (or a profile with only endpoint PVIs). Map it to INVALID_INPUT with the real reason.
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Cannot add a free vertical curve at PVI station {targetPvi.RawStation}: {ex.Message} (only interior PVIs can take a curve; first/last PVI cannot).");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["pviStation"] = pviStation,
        ["curveLength"] = length,
        ["curveType"] = curveType,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, vtx, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, vtx, profileName, OpenMode.ForRead);
      var after = profile.Entities.Count;
      var ok = entitiesBefore >= 0 && after == entitiesBefore + 1;
      return MutationEvidence.Mark(dict, ok, ok ? null : "profile entity count " + after + ", expected " + (entitiesBefore + 1) + " (before " + entitiesBefore + ")",
        new Dictionary<string, object?> { ["actualEntityCount"] = after, ["entitiesBefore"] = entitiesBefore });
    });
  }

  // ─── profileSetGrade ──────────────────────────────────────────────────────

  public static Task<object?> SetGradeAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var entityIndex = (int)(PluginRuntime.GetRequiredDouble(parameters, "entityIndex"));
    var grade = PluginRuntime.GetRequiredDouble(parameters, "grade");

    throw new JsonRpcDispatchException(
      "CIVIL3D.NOT_SUPPORTED",
      $"profileSetGrade cannot set grade {grade} on profile entity {entityIndex} in '{profileName}': ProfileTangent.Grade is read-only in the Civil 3D 2026 .NET API. Edit the adjoining PVIs instead (profileAddPvi / profileAddPvis).");
  }

  // ─── profileGetElevation ──────────────────────────────────────────────────

  /// <summary>
  /// Delegates to the same underlying implementation as
  /// ProfileCommands.GetProfileElevationAsync but is exposed as a
  /// dedicated tool per JFS-10 requirements.
  /// </summary>
  public static Task<object?> GetElevationAsync(JsonObject? parameters)
  {
    return ProfileCommands.GetProfileElevationAsync(parameters);
  }

  // ─── profileCheckKValues ──────────────────────────────────────────────────

  public static Task<object?> CheckKValuesAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var designSpeed = PluginRuntime.GetRequiredDouble(parameters, "designSpeed");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForRead);

      var entities = CivilObjectUtils.GetPropertyValue<object>(profile, "Entities");
      if (entities == null)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.TRANSACTION_FAILED",
          $"Profile '{profileName}' does not expose an Entities collection.");
      }

      // AASHTO minimum K values table (metric km/h → K_sag, K_crest)
      // Source: AASHTO Green Book 2011 (stopping sight distance), see BuildAashtoKTable
      var kTable = BuildAashtoKTable();
      var lengthFactor = CivilObjectUtils.LengthFactor(database);
      var (kSagMin, kCrestMin) = LookupKValues(kTable, designSpeed);

      var results = new List<Dictionary<string, object?>>();
      var index = 0;
      foreach (var entity in (System.Collections.IEnumerable)entities)
      {
        var entityType = entity?.GetType().Name ?? string.Empty;
        var isCurve = entityType.ToLowerInvariant().Contains("parabola")
          || entityType.ToLowerInvariant().Contains("curve");
        if (!isCurve)
        {
          index++;
          continue;
        }

        var curveLength = CivilObjectUtils.GetPropertyValue<double?>(entity, "Length") ?? 0;
        var gradeIn = CivilObjectUtils.GetPropertyValue<double?>(entity, "GradeIn")
          ?? CivilObjectUtils.GetPropertyValue<double?>(entity, "StartGrade") ?? 0;
        var gradeOut = CivilObjectUtils.GetPropertyValue<double?>(entity, "GradeOut")
          ?? CivilObjectUtils.GetPropertyValue<double?>(entity, "EndGrade") ?? 0;
        var algebraicDiff = Math.Abs(gradeOut - gradeIn);
        // K is the length in metres per percent of grade change, as in the table; Civil 3D gives grades as ratios (0.03 = 3 %).
        var kValue = algebraicDiff > 1e-10 ? curveLength / lengthFactor / (algebraicDiff * 100.0) : double.PositiveInfinity;

        var isSag = gradeOut > gradeIn;
        var requiredK = isSag ? kSagMin : kCrestMin;
        var passes = kValue >= requiredK - 1e-6 || double.IsPositiveInfinity(kValue);

        results.Add(new Dictionary<string, object?>
        {
          ["entityIndex"] = index,
          ["curveType"] = isSag ? "sag" : "crest",
          ["curveLength"] = curveLength,
          ["gradeIn"] = gradeIn,
          ["gradeOut"] = gradeOut,
          ["algebraicDifference"] = algebraicDiff,
          ["kValue"] = double.IsPositiveInfinity(kValue) ? null : (object?)kValue,
          ["requiredK"] = requiredK,
          ["passes"] = passes,
        });
        index++;
      }

      var allPass = results.All(r => (bool)(r["passes"] ?? false));
      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["designSpeed"] = designSpeed,
        ["kSagMinimum"] = kSagMin,
        ["kCrestMinimum"] = kCrestMin,
        ["curves"] = results,
        ["allPass"] = allPass,
        ["summary"] = allPass
          ? $"All {results.Count} vertical curve(s) meet minimum K values for {designSpeed} design speed."
          : $"{results.Count(r => !(bool)(r["passes"] ?? false))} of {results.Count} curve(s) fail minimum K value requirements.",
      };
    });
  }

  // ─── profileViewCreate ────────────────────────────────────────────────────

  public static Task<object?> ProfileViewCreateAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileViewName = PluginRuntime.GetRequiredString(parameters, "profileViewName");
    // 2026-08-10: insertX/insertY 可选——不传时默认路线起点（比 (0,0) 合理，图框在用户可见处可拖动）；
    // AI 不需要猜坐标/问位置，创建后告知用户实际位置即可
    var insertX = PluginRuntime.GetOptionalDouble(parameters, "insertX");
    var insertY = PluginRuntime.GetOptionalDouble(parameters, "insertY");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      // 2026-08-10: 未指定位置 → 默认路线起点（用户可见、可拖动；AI 无需猜坐标）
      Point3d insertionPoint;
      if (insertX.HasValue && insertY.HasValue)
      {
        insertionPoint = new Point3d(insertX.Value, insertY.Value, 0);
      }
      else
      {
        // 2026-08-10: 25.0.58 Alignment 无 StartingPoint 属性 → 反射兼容 StartPoint/PointAtStart
        try
        {
          var sp = CivilObjectUtils.GetPropertyValue<Point3d?>(alignment, "StartPoint")
                ?? CivilObjectUtils.GetPropertyValue<Point3d?>(alignment, "PointAtStart");
          insertionPoint = sp.HasValue ? new Point3d(sp.Value.X, sp.Value.Y, 0) : new Point3d(0, 0, 0);
        }
        catch { insertionPoint = new Point3d(0, 0, 0); }
      }

      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(
        transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(
        transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      var styleId = LookupUtils.GetProfileViewStyleId(
        civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var bandSetId = LookupUtils.GetProfileViewBandSetId(
        civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "bandSet"));

      // ProfileView.Create 25.0.58 真实签名（api-inspect 反射确认，共 10 个重载）:
      //   简单版: Create(ObjectId alignmentId, Point3d insertPosition)
      //   带样式: Create(ObjectId alignmentId, Point3d insertPosition, string profileViewName, ObjectId profileViewBandSetId, ObjectId profileViewStyleId)
      //   带文档: Create(CivilDocument document, string profileViewName, ObjectId profileViewBandSetId, ObjectId alignmentId, Point3d insertPosition)
      // 注意：带 civilDoc 的重载在事务上下文内调用会抛 TargetInvocationException（2026-08-05 实测）→ 简单版优先，创建后补设名称/样式
      var profileViewType = typeof(ProfileView);
      var pvId = (ObjectId?)(
        CivilObjectUtils.InvokeStaticMethod(profileViewType, "Create",
          alignment.ObjectId, insertionPoint)
        ?? CivilObjectUtils.InvokeStaticMethod(profileViewType, "Create",
          alignment.ObjectId, insertionPoint, profileViewName, bandSetId, styleId)
        ?? CivilObjectUtils.InvokeStaticMethod(profileViewType, "Create",
          civilDoc, profileViewName, bandSetId, alignment.ObjectId, insertionPoint)
        ?? CivilObjectUtils.InvokeStaticMethod(profileViewType, "Create",
          civilDoc, profileViewName, ObjectId.Null, alignment.ObjectId, insertionPoint));

      if (pvId == null || pvId.Value.IsNull)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.TRANSACTION_FAILED",
          "ProfileView.Create returned null — this Civil 3D version may require a different API signature.");
      }

      // 简单版创建后补设名称/样式（默认名/样式可能不对）
      var profileView = CivilObjectUtils.GetRequiredObject<ProfileView>(
        transaction, pvId.Value, OpenMode.ForWrite);
      if (!string.IsNullOrEmpty(profileViewName))
      {
        try { profileView.Name = profileViewName; }
        catch (Exception ex) { PluginLog.Debug("Profile", "setting the profile-view name failed: " + ex.Message); }
      }
      if (!styleId.IsNull)
      {
        try { profileView.StyleId = styleId; }
        catch (Exception ex) { PluginLog.Debug("Profile", "setting the profile-view style failed: " + ex.Message); }
      }
      // 注意：不能手动 Commit —— WriteAsync 外层会自动提交，双重提交会崩 C3D（2026-08-05 实测）

      return new Dictionary<string, object?>
      {
        ["profileViewName"] = profileView.Name,
        ["handle"] = CivilObjectUtils.GetHandle(profileView),
        ["alignmentName"] = alignment.Name,
        ["insertX"] = insertionPoint.X,
        ["insertY"] = insertionPoint.Y,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var h = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      if (!MutationEvidence.TryGetObjectId(database, h, out var id)) return MutationEvidence.Mark(dict, false, "profile view handle '" + h + "' does not resolve after commit");
      var pv = vtx.GetObject(id, OpenMode.ForRead, false) as ProfileView;
      if (pv == null) return MutationEvidence.Mark(dict, false, "object at '" + h + "' is not a ProfileView after commit");
      var nameOk = string.Equals(pv.Name ?? string.Empty, profileViewName, StringComparison.OrdinalIgnoreCase);
      return MutationEvidence.Mark(dict, nameOk, nameOk ? null : "profile view name is '" + pv.Name + "', expected '" + profileViewName + "'",
        new Dictionary<string, object?> { ["actualName"] = pv.Name, ["actualAlignmentName"] = CivilObjectUtils.GetStringProperty(pv, "AlignmentName") });
    });
  }

  // ─── profileViewBandSet ───────────────────────────────────────────────────

  public static Task<object?> ProfileViewBandSetAsync(JsonObject? parameters)
  {
    var profileViewName = PluginRuntime.GetRequiredString(parameters, "profileViewName");
    var bandSetName = PluginRuntime.GetRequiredString(parameters, "bandSetName");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var profileView = FindProfileViewByName(civilDoc, transaction, profileViewName);
      var writeView = CivilObjectUtils.GetRequiredObject<ProfileView>(
        transaction, profileView.ObjectId, OpenMode.ForWrite);

      var bandSetId = LookupUtils.GetProfileViewBandSetId(civilDoc, transaction, bandSetName);

      writeView.Bands.ImportBandSetStyle(bandSetId);

      return new Dictionary<string, object?>
      {
        ["profileViewName"] = profileView.Name,
        ["bandSetName"] = bandSetName,
        ["success"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      ProfileView? pv = null;
      try { pv = FindProfileViewByName(civilDoc, vtx, profileViewName); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (pv == null) return MutationEvidence.Mark(dict, false, "profile view '" + profileViewName + "' not found after commit");
      var bands = CivilObjectUtils.GetPropertyValue<object>(pv, "Bands");
      if (bands == null) return MutationEvidence.Mark(dict, false, "profile view has no Bands collection");
      var top = CivilObjectUtils.InvokeMethod(bands, "GetTopBandItems");
      var bottom = CivilObjectUtils.InvokeMethod(bands, "GetBottomBandItems");
      var topCount = top != null ? Civil3DCompatibility.GetPropertyValue<int?>(top, "Count") ?? 0 : 0;
      var bottomCount = bottom != null ? Civil3DCompatibility.GetPropertyValue<int?>(bottom, "Count") ?? 0 : 0;
      var total = topCount + bottomCount;
      var ok = total > 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "profile view has 0 band items after importing '" + bandSetName + "'",
        new Dictionary<string, object?> { ["actualTopBandCount"] = topCount, ["actualBottomBandCount"] = bottomCount, ["actualRequestedBandSet"] = bandSetName });
    });
  }

  // ─── Private helpers ─────────────────────────────────────────────────────

  private static ProfileView FindProfileViewByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name)
  {
    // Profile views live in model space; enumerate all ProfileView objects
    var database = CivilObjectUtils.GetDatabase(civilDoc);
    var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(
      transaction, database.BlockTableId, OpenMode.ForRead);
    var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(
      transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForRead);

    foreach (ObjectId objectId in modelSpace)
    {
      var obj = transaction.GetObject(objectId, OpenMode.ForRead);
      if (obj is ProfileView pv
        && string.Equals(pv.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return pv;
      }
    }

    throw new JsonRpcDispatchException(
      "CIVIL3D.OBJECT_NOT_FOUND",
      $"Profile view '{name}' was not found in model space.");
  }

  // 2026-12-20 (v1.21.0): 加距离阈值 —— 旧实现「取最近的 PVI」没有上限：桩号打错（比如多写一位）
  // 也会静默命中最近的那一个（删除/改高程/加竖曲线错对象）。现在超出容差一律 null，
  // 由调用方抛 OBJECT_NOT_FOUND 并带最近桩号候选（PviNotFoundMessage）。
  // 容差 0.05 m：桩号读数通常精确到 mm（F3），留一半给 AI 抄数/格式化误差。
  private const double PviStationTolerance = 0.05;
  private static ProfilePVI? FindPviNearStation(ProfilePVICollection pvis, double targetStation)
  {
    ProfilePVI? closest = null;
    var minDist = double.MaxValue;

    foreach (ProfilePVI pvi in pvis)
    {
      var dist = Math.Abs(pvi.RawStation - targetStation);
      if (dist < minDist)
      {
        minDist = dist;
        closest = pvi;
      }
    }

    if (closest == null || minDist > PviStationTolerance) return null;
    return closest;
  }

  // 找不到时的提示：带上最近 3 个 PVI 桩号，让 AI 自己纠错（不是猜一个最近的改掉）。
  private static string PviNotFoundMessage(Profile profile, double station, string profileName)
  {
    var nearest = new List<double>();
    foreach (ProfilePVI pvi in profile.PVIs) nearest.Add(pvi.RawStation);
    var ranked = nearest.OrderBy(x => Math.Abs(x - station)).Take(3).Select(x => x.ToString("F3"));
    var hint = string.Join(", ", ranked);
    return $"No PVI within {PviStationTolerance:G} m of station {station} in profile '{profileName}'"
      + (hint.Length > 0 ? "; nearest station(s): " + hint : "; the profile has no PVIs") + ".";
  }

  /// <summary>
  /// AASHTO minimum K values (metric, km/h).
  /// Returns (K_sag_min, K_crest_min).
  /// Source: AASHTO A Policy on Geometric Design of Highways and Streets, 2011.
  /// Sag: S^2 / (120 + 3.5 S), crest: S^2 / 658, rounded up (but 52.01 to 52), with the stopping
  /// sight distance S of 35, 50, 65, 85, 105, 130, 160, 185, 220, 250 and 285 m.
  /// </summary>
  private static List<(double speed, double kSag, double kCrest)> BuildAashtoKTable() =>
  [
    (30, 6, 2),
    (40, 9, 4),
    (50, 13, 7),
    (60, 18, 11),
    (70, 23, 17),
    (80, 30, 26),
    (90, 38, 39),
    (100, 45, 52),
    (110, 55, 74),
    (120, 63, 95),
    (130, 73, 124),
  ];

  private static (double kSag, double kCrest) LookupKValues(
    List<(double speed, double kSag, double kCrest)> table,
    double designSpeed)
  {
    // Find exact match first
    var exact = table.FirstOrDefault(t => Math.Abs(t.speed - designSpeed) < 0.5);
    if (exact != default)
    {
      return (exact.kSag, exact.kCrest);
    }

    // Interpolate between nearest values
    var lower = table.LastOrDefault(t => t.speed <= designSpeed);
    var upper = table.FirstOrDefault(t => t.speed > designSpeed);

    if (lower == default)
    {
      return (table[0].kSag, table[0].kCrest);
    }

    if (upper == default)
    {
      return (table[^1].kSag, table[^1].kCrest);
    }

    var ratio = (designSpeed - lower.speed) / (upper.speed - lower.speed);
    return (
      lower.kSag + ratio * (upper.kSag - lower.kSag),
      lower.kCrest + ratio * (upper.kCrest - lower.kCrest));
  }
}
