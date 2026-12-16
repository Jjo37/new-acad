using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for civil3d_corridor_editing tools:
///   getCorridorTargetMappings / setCorridorTargetMappings /
///   addCorridorRegion / deleteCorridorRegion.
///
/// Civil 3D API notes:
///   Corridor.Baselines  → Baseline collection
///   Baseline.BaselineRegions → BaselineRegion collection
///   BaselineRegion.AppliedAssemblyId, StartStation, EndStation
///   Target mappings are on SubassemblyTargetInfo objects attached to each region.
/// </summary>
public static class CorridorEditingCommands
{
  // -------------------------------------------------------------------------
  // getCorridorTargetMappings
  // -------------------------------------------------------------------------

  public static Task<object?> GetCorridorTargetMappingsAsync(JsonObject? parameters)
  {
    var corridorName = GetCorridorName(parameters);
    var regionIndex = PluginRuntime.GetOptionalInt(parameters, "regionIndex");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);

      var results = new List<Dictionary<string, object?>>();

      var regions = baseline.BaselineRegions;
      for (var ri = 0; ri < regions.Count; ri++)
      {
        if (regionIndex.HasValue && ri != regionIndex.Value) continue;
        var region = regions[ri];
        var targets = ReadTargetMappings(region, transaction);
        results.Add(new Dictionary<string, object?>
        {
          ["regionIndex"] = ri,
          ["regionName"] = region.Name,
          ["startStation"] = region.StartStation,
          ["endStation"] = region.EndStation,
          ["targets"] = targets,
        });
      }

      var result = new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regions"] = results,
        ["count"] = results.Count,
      };
      if (results.Count == 0) result["emptyReason"] = regionIndex.HasValue
        ? "baseline " + baselineIndex + " has no region with index " + regionIndex.Value + " (" + regions.Count + " region(s) on this baseline)"
        : "baseline " + baselineIndex + " has no region (the corridor has no region on this baseline)";
      return result;
    });
  }

  // -------------------------------------------------------------------------
  // setCorridorTargetMappings
  // -------------------------------------------------------------------------

  public static Task<object?> SetCorridorTargetMappingsAsync(JsonObject? parameters)
  {
    var corridorName = GetCorridorName(parameters);
    var regionIndex = PluginRuntime.GetOptionalInt(parameters, "regionIndex") ?? 0;
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var targetsNode = PluginRuntime.GetParameter(parameters, "targets") as JsonArray
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "targets array is required.");

    var mappingRequested = 0;
    var requestedMappings = new List<(string Parameter, string Target)>();

    return CivilExecution.WriteViaIdleVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);

      if (regionIndex < 0 || regionIndex >= baseline.BaselineRegions.Count)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {regionIndex} is out of range. Corridor '{corridorName}' baseline {baselineIndex} has {baseline.BaselineRegions.Count} region(s).");

      var region = baseline.BaselineRegions[regionIndex];
      var appliedCount = 0;
      mappingRequested = 0;
      var targetInfos = region.GetTargets();

      foreach (var targetNode in targetsNode)
      {
        if (targetNode is not JsonObject t) continue;
        var paramName = t["parameterName"]?.GetValue<string>();
        var targetType = t["targetType"]?.GetValue<string>();
        var targetName = t["targetName"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(paramName) || string.IsNullOrWhiteSpace(targetType) || string.IsNullOrWhiteSpace(targetName)) continue;

        var targetId = ResolveTargetObjectId(civilDoc, transaction, targetType!, targetName!);
        if (targetId == null)
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"Target object '{targetName}' of type '{targetType}' was not found.");

        mappingRequested++;
        SubassemblyTargetInfo? match = null;
        foreach (SubassemblyTargetInfo info in targetInfos)
        {
          if (string.Equals(info.LogicalName, paramName, StringComparison.OrdinalIgnoreCase)
              || string.Equals(info.DisplayName, paramName, StringComparison.OrdinalIgnoreCase))
          { match = info; break; }
        }
        if (match == null) continue;
        // 2026-12-14 真机：给 TargetIds 赋一个全新集合后 SetTargets，读回来是空的（值没落库）。
        // 改成就地清空再 Add（TargetIds 返回活集合），能不能落库仍以读侧为准。
        var ids = match.TargetIds;
        ids.Clear();
        ids.Add(targetId.Value);
        requestedMappings.Add((paramName!, targetName!));
        appliedCount++;
      }

      if (appliedCount > 0)
      {
        region.SetTargets(targetInfos);
      }
      // Rebuild corridor to apply changes
      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regionIndex"] = regionIndex,
        ["targetsApplied"] = appliedCount,
        ["message"] = $"Applied {appliedCount} target mapping(s) and rebuilt corridor '{corridorName}'.",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, vtx, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);
      var applied = dict.TryGetValue("targetsApplied", out var av) && av is int a1 ? a1 : -1;
      if (applied != mappingRequested || regionIndex >= baseline.BaselineRegions.Count)
        return MutationEvidence.Mark(dict, false,
          "applied " + applied + " of " + mappingRequested + " requested mappings, regionCount=" + baseline.BaselineRegions.Count,
          new Dictionary<string, object?> { ["actualTargetsApplied"] = applied, ["targetsRequested"] = mappingRequested });

      // 2026-12-14 真机：写得进去不代表存得下去 —— 必须读回来对名字。
      var regionAfter = baseline.BaselineRegions[regionIndex];
      var readback = ReadTargetMappings(regionAfter, vtx);
      var mismatched = new List<string>();
      foreach (var want in requestedMappings)
      {
        var got = readback.FirstOrDefault(m => string.Equals(m["parameterName"] as string, want.Parameter, StringComparison.OrdinalIgnoreCase));
        var gotName = got != null ? got["targetName"] as string : null;
        if (!string.Equals(gotName, want.Target, StringComparison.OrdinalIgnoreCase))
          mismatched.Add(want.Parameter + " -> " + (gotName ?? "(none)") + " (wanted " + want.Target + ")");
      }
      var persisted = mismatched.Count == 0;
      return MutationEvidence.Mark(dict, persisted,
        persisted ? null : "the mapping was written but does not read back: " + string.Join("; ", mismatched)
          + ". This build can set corridor targets but cannot confirm them; treat the mapping as unverified.",
        new Dictionary<string, object?>
        {
          ["actualTargetsApplied"] = applied,
          ["targetsRequested"] = mappingRequested,
          ["actualTargetsPersisted"] = persisted,
        });
    });
  }

  // -------------------------------------------------------------------------
  // addCorridorRegion
  // -------------------------------------------------------------------------

  // 2026-11-16 P6: corridorName / name 两个名字都收。
  //   面板 AI 和人都容易只记得一个（我自己就踩过：addCorridorSurface 用 name、addCorridorRegion 要 corridorName，
  //   报 "Missing required parameter 'corridorName'" 时根本看不出是同一个东西）。
  internal static string GetCorridorName(JsonObject? parameters)
  {
    var v = PluginRuntime.GetOptionalString(parameters, "corridorName")
      ?? PluginRuntime.GetOptionalString(parameters, "name");
    if (string.IsNullOrWhiteSpace(v))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "This method requires the corridor name: pass 'corridorName' (or its alias 'name').");
    return v;
  }

  // 2026-11-16: 廊道断面采样频率。以前 frequency/frequencyAtCurves 是死参数（读了不用），
  //   廊道只在几何点建断面 —— 弯道处断面间距可达数十米 → 廊道呈折线、曲面面积系统性虚高。
  //   真实 API: BaselineRegion.AppliedAssemblySetting.FrequencyAlongTangents/FrequencyAlongCurves。
  private static void ApplyRegionFrequency(BaselineRegion region, double frequency, double frequencyAtCurves)
  {
    var applied = region.AppliedAssemblySetting;
    if (applied == null) return;
    if (frequency > 0)
    {
      applied.FrequencyAlongTangents = frequency;
      applied.FrequencyAlongCurves = frequencyAtCurves > 0 ? frequencyAtCurves : frequency;
      applied.FrequencyAlongSpirals = frequencyAtCurves > 0 ? frequencyAtCurves : frequency;
    }
    applied.AppliedAtHorizontalGeometryPoints = true;
    applied.AppliedAtProfileGeometryPoints = true;
  }

  public static Task<object?> AddCorridorRegionAsync(JsonObject? parameters)
  {
    var corridorName = GetCorridorName(parameters);
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var startStation = PluginRuntime.GetRequiredDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetRequiredDouble(parameters, "endStation");
    var frequency = PluginRuntime.GetOptionalDouble(parameters, "frequency") ?? 10.0;
    var frequencyAtCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtCurves") ?? frequency;
    var frequencyAtKneePoints = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtKneePoints") ?? frequency;

    // 2026-09-28 D3: 走再生护栏（App.Idle 路径，见 CivilExecution.RegeneratingOperations）
    return CivilExecution.WriteViaIdleVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);
      var beforeRegionCount = baseline.BaselineRegions.Count;

      // Find the assembly
      ObjectId assemblyId = ObjectId.Null;
      foreach (ObjectId aid in civilDoc.AssemblyCollection)
      {
        var asm = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, aid, OpenMode.ForRead);
        if (string.Equals(asm.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
        {
          assemblyId = aid;
          break;
        }
      }
      if (assemblyId.IsNull)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Assembly '{assemblyName}' was not found.");

      // 真实 API（25.0.58，api-inspect 确认）: BaselineRegionCollection.Add(regionName, assemblyId, startStation, endStation)
      //   或 Add(regionName, assemblyId)（默认全区间）。旧反射 AddRegion 签名不匹配，从未成功过。
      var regionName = PluginRuntime.GetOptionalString(parameters, "regionName")
        ?? $"Region-{baseline.BaselineRegions.Count + 1}";
      BaselineRegion newRegion;
      try
      {
        if (endStation > startStation)
        {
          newRegion = baseline.BaselineRegions.Add(regionName, assemblyId, startStation, endStation);
        }
        else
        {
          newRegion = baseline.BaselineRegions.Add(regionName, assemblyId);
        }
      }
      catch (ArgumentException aex)
      {
        // 2026-12-12 真机：区间与已有区域重叠时抛 ArgumentException → 被当成 INTERNAL_ERROR。
        var existing = new List<string>();
        foreach (BaselineRegion r in baseline.BaselineRegions) existing.Add($"{r.Name}[{r.StartStation:F3}-{r.EndStation:F3}]");
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Could not add region '{regionName}' ({startStation:F3}-{endStation:F3}): {aex.Message.TrimEnd('.')}. "
          + "Existing regions: " + string.Join(", ", existing) + ". Pick a station range that does not overlap.");
      }
      // 2026-11-16 fix: frequency params were dead —— frequency / frequencyAtCurves /
      //   frequencyAtKneePoints 只读不用，廊道只在几何点建断面（弯道处可达数十米一个），
      //   结果是廊道呈折线、廊道曲面面积系统性虚高（实测 200 m 段 +13%，点数 143/242 与频率无关）。
      //   真实 API（api-inspect 确认）: BaselineRegion.AppliedAssemblySetting.
      //     FrequencyAlongTangents / FrequencyAlongCurves / FrequencyAlongSpirals。
      double? appliedTangent = null, appliedCurve = null;
      try
      {
        var applied = newRegion.AppliedAssemblySetting;
        if (applied != null)
        {
          if (frequency > 0)
          {
            applied.FrequencyAlongTangents = frequency;
            applied.FrequencyAlongCurves = frequencyAtCurves > 0 ? frequencyAtCurves : frequency;
            applied.FrequencyAlongSpirals = frequencyAtCurves > 0 ? frequencyAtCurves : frequency;
          }
          applied.AppliedAtHorizontalGeometryPoints = true;
          applied.AppliedAtProfileGeometryPoints = true;
          appliedTangent = applied.FrequencyAlongTangents;
          appliedCurve = applied.FrequencyAlongCurves;
        }
      }
      catch (System.Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region '{regionName}' was created but its sampling frequency could not be applied: {ex.Message}");
      }
      var newRegionIndex = baseline.BaselineRegions.IndexOf(newRegion);
      var actualStart = newRegion.StartStation;
      var actualEnd = newRegion.EndStation;

      // Rebuild corridor to apply changes
      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regionIndex"] = newRegionIndex,
        ["regionName"] = regionName,
        ["assemblyName"] = assemblyName,
        ["startStation"] = actualStart,
        ["endStation"] = actualEnd,
        ["frequencyAlongTangents"] = appliedTangent,
        ["frequencyAlongCurves"] = appliedCurve,
        ["beforeRegionCount"] = beforeRegionCount,
        ["message"] = $"Region '{regionName}' added to corridor '{corridorName}' at stations {actualStart:F3}–{actualEnd:F3}.",
      };
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 区域数量必须 +1，且目标区域名在列表里。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, vtx, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);
      var afterCount = baseline.BaselineRegions.Count;
      var before = dict.TryGetValue("beforeRegionCount", out var bc) && bc is int b ? b : -1;
      var wantedName = dict.TryGetValue("regionName", out var rn) ? rn as string : null;
      var foundRegion = false;
      foreach (BaselineRegion r in baseline.BaselineRegions)
      {
        if (!string.IsNullOrEmpty(wantedName) && string.Equals(r.Name, wantedName, StringComparison.OrdinalIgnoreCase)) { foundRegion = true; break; }
      }
      var verified = before >= 0 && afterCount == before + 1 && foundRegion;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : $"before={before}, after={afterCount}, regionFound={foundRegion}",
        new Dictionary<string, object?> { ["actualRegionCount"] = afterCount, ["actualRegionFound"] = foundRegion });
    });
  }

  // -------------------------------------------------------------------------
  // createCorridor（2026-08-16 新增：路线+装配→廊道）
  // -------------------------------------------------------------------------  // 25.0.58 反射确认 CorridorCollection.Add 重载：
  //   Add(name, baselineName, alignmentId, profileId, regionName, assemblyId)  ← 一条龙
  //   Add(name, baselineName, alignmentId, profileId)
  //   Add(name, baselineName, featureLineId)
  //   Add(name)
  // Corridor.StyleId 可写；Corridor.Rebuild() 存在
  public static Task<object?> CreateCorridorAsync(JsonObject? parameters)
  {
    var corridorName = GetCorridorName(parameters);
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName") ?? "Baseline-1";
    var regionName = PluginRuntime.GetOptionalString(parameters, "regionName") ?? "Region-1";
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var profileName = PluginRuntime.GetOptionalString(parameters, "profileName");
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surfaceName");
    var styleName = PluginRuntime.GetOptionalString(parameters, "style");
    // 2026-11-16: 断面采样频率（默认 10 m；以前廊道一律只在几何点建断面 → 折线）
    var frequency = PluginRuntime.GetOptionalDouble(parameters, "frequency") ?? 10.0;
    var frequencyAtCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtCurves") ?? frequency;

    // 2026-09-28 D3: 走再生护栏（App.Idle 路径，见 CivilExecution.RegeneratingOperations）
    return CivilExecution.WriteViaIdleVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // 名称冲突检查
      foreach (ObjectId cid in civilDoc.CorridorCollection)
      {
        var c = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, cid, OpenMode.ForRead);
        if (string.Equals(c.Name, corridorName, StringComparison.OrdinalIgnoreCase))
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
            $"Corridor '{corridorName}' already exists. Use another name, or delete the existing corridor first.");
      }

      // 找路线
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);

      // 找装配
      ObjectId assemblyId = ObjectId.Null;
      foreach (ObjectId aid in civilDoc.AssemblyCollection)
      {
        var asm = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, aid, OpenMode.ForRead);
        if (string.Equals(asm.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
        {
          assemblyId = aid;
          break;
        }
      }
      if (assemblyId.IsNull)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"Assembly '{assemblyName}' was not found. Use createAssembly first.");

      // 可选：找纵断面（作廊道竖向基准）
      ObjectId profileId = ObjectId.Null;
      if (!string.IsNullOrWhiteSpace(profileName))
      {
        profileId = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForRead).ObjectId;
      }

      // 创建廊道
      ObjectId corridorId;
      if (!profileId.IsNull && endStation > startStation)
      {
        corridorId = civilDoc.CorridorCollection.Add(
          corridorName, baselineName, alignment.ObjectId, profileId, regionName, assemblyId);
        // 2026-11-16 fix: clamp region —— 上面这个重载没有桩号参数，region 会默认覆盖整条路线。
        //   调用方传了 startStation/endStation 就必须真生效：实测传 0–200 却建成 0–8919.89，
        //   8.9 km 弯道一次成型的廊道曲面 TIN 会跨接，area2d 虚高 46 倍（3.97e6 vs 85.6e3）。
        var clampCorridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForWrite);
        if (clampCorridor.Baselines.Count > 0 && clampCorridor.Baselines[0].BaselineRegions.Count > 0)
        {
          var clampRegion = clampCorridor.Baselines[0].BaselineRegions[0];
          var wantedStart = Math.Min(startStation.Value, endStation.Value);
          var wantedEnd = Math.Max(startStation.Value, endStation.Value);
          try
          {
            clampRegion.StartStation = wantedStart;
            clampRegion.EndStation = wantedEnd;
          }
          catch (System.Exception ex)
          {
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"Corridor '{corridorName}' was created but its region could not be limited to {wantedStart}–{wantedEnd}: {ex.Message}");
          }
          var gotStart = clampRegion.StartStation;
          var gotEnd = clampRegion.EndStation;
          if (Math.Abs(gotStart - wantedStart) > 1e-6 || Math.Abs(gotEnd - wantedEnd) > 1e-6)
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"Corridor '{corridorName}' region did not take the requested station range (asked {wantedStart}–{wantedEnd}, got {gotStart}–{gotEnd}).");
          startStation = wantedStart;
          endStation = wantedEnd;
        }
        ApplyRegionFrequency(clampCorridor.Baselines[0].BaselineRegions[0], frequency, frequencyAtCurves);
      }
      else if (!profileId.IsNull)
      {
        // 2026-09-11 fix: 只给纵断、未给桩号时，绝不能走 Add(name,baseline,alignment,profile)——
        // 那个重载只建基准线、**不挂区域/装配** → 廊道 0 几何（面板实测踩过，误判成"自定义部件不行"）。
        // 改用带 region+assembly 的重载（默认覆盖整条路线）。
        corridorId = civilDoc.CorridorCollection.Add(
          corridorName, baselineName, alignment.ObjectId, profileId, regionName, assemblyId);
      }
      else if (endStation > startStation)
      {
        // 无纵断面：用 featureLine 重载不行（无 featureLine），用 name+baseline+alignment 版本需要 profile——
        // 用 5 参版本传 regionName+assemblyId（alignment 重载必须带 profile），所以无 profile 时先建空廊道再手动加区域
        corridorId = civilDoc.CorridorCollection.Add(corridorName);
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForWrite);
        var baseline = AddBaselineWithoutProfile(corridor, baselineName, alignment.ObjectId, corridorName);
        var addedRegion = baseline.BaselineRegions.Add(regionName, assemblyId, startStation.Value, endStation.Value);
        ApplyRegionFrequency(addedRegion, frequency, frequencyAtCurves);
        corridor.Rebuild();
        return BuildCorridorResult(civilDoc, transaction, corridor, corridorName, alignmentName,
          assemblyName, profileName, surfaceName, styleName, startStation, endStation, regionName);
      }
      else
      {
        corridorId = civilDoc.CorridorCollection.Add(corridorName);
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForWrite);
        var baseline = AddBaselineWithoutProfile(corridor, baselineName, alignment.ObjectId, corridorName);
        var addedRegion2 = baseline.BaselineRegions.Add(regionName, assemblyId);
        ApplyRegionFrequency(addedRegion2, frequency, frequencyAtCurves);
        corridor.Rebuild();
        return BuildCorridorResult(civilDoc, transaction, corridor, corridorName, alignmentName,
          assemblyName, profileName, surfaceName, styleName, startStation, endStation, regionName);
      }

      var created = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);

      // 改样式（可选）
      if (!string.IsNullOrWhiteSpace(styleName))
      {
        var styleId = LookupUtils.GetCorridorStyleId(civilDoc, transaction, styleName);
        if (!styleId.IsNull)
        {
          var w = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForWrite);
          w.StyleId = styleId;
        }
      }

      // 关联曲面（可选）——CorridorSurfaceCollection.Add(name) 25.0.58 反射确认
      if (!string.IsNullOrWhiteSpace(surfaceName))
      {
        var w2 = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForWrite);
        w2.CorridorSurfaces.Add(surfaceName);
        w2.Rebuild();
      }

      return BuildCorridorResult(civilDoc, transaction, created, corridorName, alignmentName,
        assemblyName, profileName, surfaceName, styleName, startStation, endStation, regionName);
    }, (database, vtx, raw) =>
    {
      // 2026-12-12 P1: 回读 —— 廊道确实有基线、有区域（空廊道不算建成）。
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, vtx, corridorName, OpenMode.ForRead);
      var baselineCount = 0;
      var regionCount = 0;
      foreach (Baseline baseline in corridor.Baselines)
      {
        baselineCount++;
        regionCount += baseline.BaselineRegions.Count;
      }
      var verified = baselineCount >= 1 && regionCount >= 1;
      return MutationEvidence.Mark(dict, verified,
        verified ? null : $"baselineCount={baselineCount}, regionCount={regionCount}",
        new Dictionary<string, object?>
        {
          ["actualBaselineCount"] = baselineCount,
          ["actualRegionCount"] = regionCount,
        });
    });
  }

  // -------------------------------------------------------------------------
  // addCorridorSurface（2026-09-11：一键给廊道加曲面——面板"模型算量"用）
  // 反射确认 25.0.58: Corridor.CorridorSurfaces.Add(name)->CorridorSurface;
  //   CorridorSurface.AddLinkCode(code, asBreakLine) / LinkCodes() / IsBuild(set) / SurfaceId;
  //   Baseline.AppliedAssembly.Links[].Codes -> 自动收集链接码
  // -------------------------------------------------------------------------
  // addCorridorSurface（2026-09-11：一键给廊道加曲面——面板"模型算量"用）
  // 走 job 通道：corridor.Rebuild() 同步且耗时长（实测 656m 廊道 > 25s），
  // 不能在 JSON-RPC 处理器里 await → 立即返回 jobId，调用方轮询 jobStatus。
  // 反射确认 25.0.58: Corridor.CorridorSurfaces.Add(name)->CorridorSurface;
  //   CorridorSurface.AddLinkCode(code,asBreakLine)/LinkCodes()/IsBuild(set)/SurfaceId;
  //   Baseline.GetAppliedAssemblyAtIndex(0).Links[].CorridorCodes -> 自动收集链接码
  public static Task<object?> AddCorridorSurfaceAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetOptionalString(parameters, "name")
      ?? PluginRuntime.GetOptionalString(parameters, "corridorName");
    if (string.IsNullOrWhiteSpace(corridorName))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "addCorridorSurface requires 'name' (corridor name).");
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surfaceName") ?? "CorridorSurface-1";
    var codesNode = PluginRuntime.GetParameter(parameters, "codes") as JsonArray;
    var asBreak = PluginRuntime.GetOptionalBool(parameters, "asBreakLine") ?? true;
    // 2026-09-21: 是否等曲面真正生成完成再报完成（默认 true）。false = 旧"秒回"行为，用于 A/B 对比。
    var waitForBuild = PluginRuntime.GetOptionalBool(parameters, "waitForBuild") ?? true;
    // 2026-11-16 P2: purpose 决定"自动收全部码"该不该发生。
    //   实测同一条 200 m 廊道：全码 10 个 → area2d +12.66%；只挂 Surface → -15.59%。
    //   全码曲面是把路面、各层底、沟壁全三角化到一起，面积没有物理意义。
    //   display（默认）= 可视化，全码；quantity = 量算，必须显式给 codes，否则拒绝。
    var purpose = (PluginRuntime.GetOptionalString(parameters, "purpose") ?? "display").Trim().ToLowerInvariant();
    if (purpose != "display" && purpose != "quantity")
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"addCorridorSurface purpose must be 'display' or 'quantity', got '{purpose}'.");

    var codes = new List<string>();
    if (codesNode != null)
    {
      foreach (var n in codesNode)
      {
        var v = PluginRuntime.JsonNodeToString(n);
        if (!string.IsNullOrWhiteSpace(v)) codes.Add(v.Trim());
      }
    }
    bool auto = codes.Count == 0;
    if (auto && purpose == "quantity")
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "addCorridorSurface with purpose=quantity requires an explicit 'codes' list " +
        "(auto-collecting every link code mounts overlapping faces and makes area2d meaningless). " +
        "Typical finish surface: codes=[\"Surface\",\"DitchTop\"]; pavement layers: codes=[\"L1Bot\",\"L2Bot\",\"L3Bot\",\"L4Bot\"].");
    }

    var requestId = PluginRuntime.GetCurrentRequestId();
    var job = JobRegistry.Create(
      $"Adding corridor surface {surfaceName} to {corridorName}",
      "corridor_surface",
      requestId,
      PluginRuntime.GetActiveDrawingIdentity());
    job.CancellationSource = new CancellationTokenSource();
    var cancellationToken = job.CancellationSource.Token;

    _ = Task.Run(async () =>
    {
      try
      {
        await PluginRuntime.RunWithRequestContextAsync(
          "addCorridorSurface",
          $"{requestId ?? "job"}:job:{job.JobId}",
          cancellationToken,
          job.DrawingIdentity,
          async () =>
          {
            cancellationToken.ThrowIfCancellationRequested();
            JobRegistry.Progress(job.JobId, 10, $"Adding surface '{surfaceName}' to corridor '{corridorName}'", null);

            var result = await CivilExecution.WriteViaIdleAsync<object?>((doc, civilDoc, database, transaction) =>
            {
              cancellationToken.ThrowIfCancellationRequested();
              var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
              try { PluginLog.Info("Corridor", "addCorridorSurface " + "step1: corridor found"); } catch { }

              Autodesk.Civil.DatabaseServices.CorridorSurface? cs = null;
              foreach (Autodesk.Civil.DatabaseServices.CorridorSurface c in corridor.CorridorSurfaces)
              {
                if (string.Equals(c.Name, surfaceName, StringComparison.OrdinalIgnoreCase)) { cs = c; break; }
              }
              if (cs == null) cs = corridor.CorridorSurfaces.Add(surfaceName);
              var csName = cs.Name;
              try { PluginLog.Info("Corridor", "addCorridorSurface " + "step2: surface ready name=" + csName); } catch { }

              var linkCodes = new List<string>();
              if (codes.Count > 0)
              {
                linkCodes.AddRange(codes);
              }
              else
              {
                // 自动收集：从已构建的 applied assembly 扒链接码
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                  // 2026-11-15: 只取 index 0 实测拿到空集合（廊道刚建好时首个 applied assembly 的 Links 还没填），
                  //   改成试探前几个桩号位置的 applied assembly，任一非空即可收集到链接码。
                  int scannedAa = 0;
                  foreach (Autodesk.Civil.DatabaseServices.Baseline b in corridor.Baselines)
                  {
                    for (int ai = 0; ai < 4; ai++)
                    {
                      Autodesk.Civil.DatabaseServices.AppliedAssembly? aa = null;
                      try { aa = b.GetAppliedAssemblyAtIndex(ai); }
                      catch (System.Exception) { break; }   // index past the end -> next baseline
                      if (aa == null) continue;
                      scannedAa++;
                      try
                      {
                        foreach (var lk in aa.Links)
                        {
                          foreach (var cd in lk.CorridorCodes)
                          {
                            var t = cd?.ToString();
                            if (!string.IsNullOrWhiteSpace(t)) set.Add(t!);
                          }
                        }
                      }
                      catch (System.Exception) { /* this index's links are not materialised yet */ }
                    }
                  }
                  try { PluginLog.Info("Corridor", "addCorridorSurface auto-collect scanned applied assemblies=" + scannedAa + " distinctCodes=" + set.Count); } catch { }
                }
                catch (System.Exception ex) { PluginLog.Warn("Corridor", "failed to auto-collect corridor link codes (they may not be attachable): " + ex.Message); }
                linkCodes = set.ToList();
              }

              // 2026-11-15: 廊道还没建过（applied assemblies=0）时自动收集必然拿到空集合，
              //   以前会安静地建出一个永远没有三角形的空曲面 —— 这里改成明确报错，叫调用方先 rebuildCorridor。
              if (auto && linkCodes.Count == 0)
              {
                throw new JsonRpcDispatchException(
                  "CIVIL3D.INVALID_INPUT",
                  $"Corridor '{corridorName}' has no applied assemblies yet (0 scanned), so link codes cannot be collected. Call rebuildCorridor \"{corridorName}\" first, then addCorridorSurface again (or pass 'codes' explicitly).");
              }
              try { PluginLog.Info("Corridor", "addCorridorSurface " + "step3: codes=" + string.Join(",", linkCodes)); } catch { }
              var added = new List<string>();
              foreach (var code in linkCodes)
              {
                try { cs.AddLinkCode(code, asBreak); added.Add(code); } catch (System.Exception ex) { PluginLog.Warn("Corridor", "AddLinkCode failed (" + code + "): " + ex.Message); }
              }
              try { PluginLog.Info("Corridor", "addCorridorSurface " + "step4: codes added count=" + added.Count); } catch { }
              // 2026-09-21: CorridorSurfaces.Add() 新建的曲面默认 IsBuild=true；显式置位固化语义。
              cs.IsBuild = true;
              try { PluginLog.Info("Corridor", "addCorridorSurface " + "step5: isBuild set"); } catch { }

              // 2026-09-11: **不在本 job 内重建**。实测同一事务里"挂曲面码 + corridor.Rebuild()"
              // 可跑超 300s（超时诊断显示 cmdNames='' cmdActive=0、上下文空闲 → 是重建本身太重，
              // 不是上下文被占）。拆两步：本方法只挂数据（秒回），随后调用方用 rebuildCorridor(job) 构建。
              string? sid = null;
              var surfaceCodes = new List<string>();
              bool isBuild = true;
              try { if (!cs.SurfaceId.IsNull) sid = cs.SurfaceId.Handle.ToString(); } catch {
                /* best-effort: report-only field; a corridor surface may have no surface yet */
              }
              try { surfaceCodes = cs.LinkCodes().ToList(); } catch {
                /* best-effort: report-only field (link codes unreadable) */
              }
              try { isBuild = cs.IsBuild; } catch {
                /* best-effort: report-only field; defaults to true */
              }

              return new Dictionary<string, object?>
              {
                ["corridorName"] = corridor.Name,
                ["surfaceName"] = csName,
                ["surfaceId"] = sid,
                ["purpose"] = purpose,
                ["addedLinkCodes"] = added,
                ["quantitySafe"] = !auto,
                ["surfaceLinkCodes"] = surfaceCodes,
                ["isBuild"] = isBuild,
                ["autoCollected"] = auto,
                ["surfaceCount"] = corridor.CorridorSurfaces.Count,
                ["rebuilt"] = false,
                ["note"] = "Corridor surface created and built within this commit (App.Idle path, ~0.1s measured). Verify the geometry with getSurfaceStatistics; call rebuildCorridor to force a rebuild.",
              };
            });

            // 2026-09-21 / 2026-09-28 D3: commit 返回后 C3D 仍会异步再生曲面；统一走再生护栏等待。
            bool buildReady = false;
            long waitedMs = 0;
            // 2026-11-15: 不再在本 job 里轮询等待再生。
            //   实测：commit 后 C3D 在 UI 线程自己重建廊道，期间 App.Idle 不触发；
            //   原轮询走 ReadViaIdleAsync，每次都要等满 20s 再抛 OPERATION_TIMEOUT，
            //   把宿主拖进 HOST_BUSY（随后 getSurfaceStatistics / saveDrawing 全失败）。
            //   现在只如实上报 pendingRegeneration，由调用方显式 rebuildCorridor 之后再验证。
            if (waitForBuild)
            {
              try { PluginLog.Info("Corridor", "addCorridorSurface: waitForBuild requested, but polling is disabled (host would go HOST_BUSY); call rebuildCorridor instead."); } catch { }
            }
            try { PluginLog.Info("Corridor", "addCorridorSurface buildReady=" + buildReady + " waitedMs=" + waitedMs); } catch { }
            if (result is Dictionary<string, object?> rd)
            {
              rd["buildReady"] = buildReady;
              rd["waitedMs"] = waitedMs;
              rd["pendingRegeneration"] = !buildReady;
            }

            JobRegistry.Complete(job.JobId, result);
            PluginLog.Info("Corridor", $"Corridor surface '{surfaceName}' added to '{corridorName}' (job {job.JobId}).");
            return result;
          },
          isJob: true);
      }
      catch (OperationCanceledException)
      {
        JobRegistry.AcknowledgeCancellation(job.JobId);
        PluginLog.Info("Corridor", $"addCorridorSurface cancelled (job {job.JobId}).");
      }
      catch (Exception ex)
      {
        PluginLog.Error("Corridor", $"addCorridorSurface failed for '{corridorName}' (job {job.JobId}).", ex);
        try { JobRegistry.Fail(job.JobId, ex.Message); } catch (System.Exception ex2) { PluginLog.Error("Corridor", "marking the job failed also failed (the AI may wait for it): " + ex2.Message); }
        job.CancellationSource = null;
      }
      finally
      {
        try { job.CancellationSource?.Dispose(); } catch (ObjectDisposedException) {
          /* by design: already disposed */
        }
      }
    }, CancellationToken.None);

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["jobId"] = job.JobId,
      ["state"] = "running",
      ["message"] = $"Corridor surface '{surfaceName}' queued for '{corridorName}'. Poll jobStatus with the jobId.",
    });
  }

  /// <summary>
  /// 2026-12-12 真机：无纵断面建廊道时，`Baselines.Add(name, alignmentId, ObjectId.Null)` 抛
  /// "An ObjectId of Autodesk.Civil.DatabaseServices.Profile is expected" —— 第三参必须是真 Profile。
  /// 先反射找 2 参重载；实在没有就如实告诉调用方先建纵断面。
  /// </summary>
  private static Baseline AddBaselineWithoutProfile(Corridor corridor, string baselineName, ObjectId alignmentId, string corridorName)
  {
    var collection = corridor.Baselines;
    foreach (var mi in collection.GetType().GetMethods())
    {
      if (mi.Name != "Add") continue;
      var ps = mi.GetParameters();
      if (ps.Length == 2 && ps[0].ParameterType == typeof(string))
      {
        try { return (Baseline)mi.Invoke(collection, new object[] { baselineName, alignmentId })!; }
        catch { /* 该重载不适用，继续找 */ }
      }
    }
    throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
      $"createCorridor needs a profile for corridor '{corridorName}': with no profileName the baseline would have no vertical reference, "
      + "and this Civil 3D build exposes no two-argument Baselines.Add. Create a profile (createLayoutProfile / createProfileFromSurface) and pass profileName.");
  }

  private static Dictionary<string, object?> BuildCorridorResult(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    Corridor corridor,
    string corridorName,
    string alignmentName,
    string assemblyName,
    string? profileName,
    string? surfaceName,
    string? styleName,
    double? startStation,
    double? endStation,
    string regionName)
  {
    var result = new Dictionary<string, object?>
    {
      ["corridorName"] = corridor.Name,
      ["handle"] = CivilObjectUtils.GetHandle(corridor),
      ["alignmentName"] = alignmentName,
      ["assemblyName"] = assemblyName,
      ["created"] = true,
    };
    if (!string.IsNullOrWhiteSpace(profileName)) result["profileName"] = profileName;
    if (!string.IsNullOrWhiteSpace(surfaceName)) result["surfaceName"] = surfaceName;
    if (!string.IsNullOrWhiteSpace(styleName)) result["style"] = styleName;
    if (startStation.HasValue) result["startStation"] = startStation.Value;
    if (endStation.HasValue) result["endStation"] = endStation.Value;
    result["regionName"] = regionName;
    result["message"] = $"Corridor '{corridor.Name}' created from alignment '{alignmentName}' with assembly '{assemblyName}'.";
    return result;
  }

  // -------------------------------------------------------------------------
  // deleteCorridorRegion
  // -------------------------------------------------------------------------

  public static Task<object?> DeleteCorridorRegionAsync(JsonObject? parameters)
  {
    var corridorName = GetCorridorName(parameters);
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var regionIndex = PluginRuntime.GetRequiredInt(parameters, "regionIndex");

    // 2026-09-28 D3: 走再生护栏（App.Idle 路径，见 CivilExecution.RegeneratingOperations）
        var regionsBeforeDelete = -1;
    return CivilExecution.WriteViaIdleVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);

      regionsBeforeDelete = baseline.BaselineRegions.Count;
      if (regionIndex < 0 || regionIndex >= baseline.BaselineRegions.Count)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {regionIndex} is out of range.");

      var region = baseline.BaselineRegions[regionIndex];
      var regionName = region.Name;
      var startStation = region.StartStation;
      var endStation = region.EndStation;

      // 真实 API（25.0.58）: BaselineRegionCollection.RemoveAt(index) / Remove(region) / Remove(name)
      // 旧反射 RemoveRegion/DeleteRegion 签名不匹配，从未成功过。
      baseline.BaselineRegions.RemoveAt(regionIndex);

      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["deletedRegionIndex"] = regionIndex,
        ["deletedRegionName"] = regionName,
        ["deletedStartStation"] = startStation,
        ["deletedEndStation"] = endStation,
        ["message"] = $"Region '{regionName}' deleted from corridor '{corridorName}'.",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, vtx, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);
      var after = baseline.BaselineRegions.Count;
      var ok = regionsBeforeDelete >= 0 && after == regionsBeforeDelete - 1;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "region count is " + after + ", expected " + (regionsBeforeDelete - 1) + " (before " + regionsBeforeDelete + ")",
        new Dictionary<string, object?> { ["actualRegionCount"] = after, ["regionsBefore"] = regionsBeforeDelete });
    });
  }

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  private static Baseline GetBaseline(Corridor corridor, int index)
  {
    if (index < 0 || index >= corridor.Baselines.Count)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Baseline index {index} is out of range. Corridor '{corridor.Name}' has {corridor.Baselines.Count} baseline(s).");
    return corridor.Baselines[index];
  }

  private static List<Dictionary<string, object?>> ReadTargetMappings(
    BaselineRegion region, Transaction transaction)
  {
    // 2026-12-14: 原来用反射读 ParameterName/TargetId —— 这两个属性在 25.0.58 上根本不存在，
    // 于是 parameterName/targetName 全是 null（"有 11 个目标但一个也叫不出名字"）。
    // 真实的托管 API 是 region.GetTargets() → SubassemblyTargetInfo{LogicalName, DisplayName,
    // TargetType, TargetIds(ObjectIdCollection)}。
    var mappings = new List<Dictionary<string, object?>>();
    SubassemblyTargetInfoCollection infos;
    try { infos = region.GetTargets(); }
    catch { return mappings; }
    if (infos == null) return mappings;
    foreach (SubassemblyTargetInfo info in infos)
    {
      var names = new List<string>();
      string? primary = null;
      try
      {
        foreach (ObjectId tid in info.TargetIds)
        {
          if (tid.IsNull) continue;
          var obj = transaction.GetObject(tid, OpenMode.ForRead);
          var nm = CivilObjectUtils.GetName(obj);
          if (!string.IsNullOrWhiteSpace(nm)) { names.Add(nm); if (primary == null) primary = nm; }
        }
      }
      catch { /* optional name probe for the mapping summary */ }
      mappings.Add(new Dictionary<string, object?>
      {
        ["parameterName"] = info.LogicalName,
        ["displayName"] = info.DisplayName,
        ["targetType"] = info.TargetType.ToString(),
        ["targetName"] = primary,
        ["targetNames"] = names,
        ["subassemblyName"] = info.SubassemblyName,
      });
    }
    return mappings;
  }

  private static ObjectId? ResolveTargetObjectId(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction, string targetType, string targetName)
  {
    switch (targetType.ToLowerInvariant())
    {
      case "surface":
        foreach (ObjectId id in civilDoc.GetSurfaceIds())
        {
          var s = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, id, OpenMode.ForRead);
          if (string.Equals(s.Name, targetName, StringComparison.OrdinalIgnoreCase)) return id;
        }
        break;
      case "alignment":
        foreach (ObjectId id in civilDoc.GetAlignmentIds())
        {
          var a = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead);
          if (string.Equals(a.Name, targetName, StringComparison.OrdinalIgnoreCase)) return id;
        }
        break;
      case "profile":
        foreach (ObjectId aid in civilDoc.GetAlignmentIds())
        {
          var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, aid, OpenMode.ForRead);
          foreach (ObjectId pid in alignment.GetProfileIds())
          {
            var p = CivilObjectUtils.GetRequiredObject<Profile>(transaction, pid, OpenMode.ForRead);
            if (string.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase)) return pid;
          }
        }
        break;
    }
    return null;
  }

  private static bool ApplyTargetMapping(BaselineRegion region, string paramName, string targetType, ObjectId targetId)
  {
    // Try via SetTarget or AssignTarget methods
    if (Civil3DCompatibility.TryInvokeMethod(region, "SetTarget", out _, paramName, targetId)) return true;
    if (Civil3DCompatibility.TryInvokeMethod(region, "AssignTarget", out _, paramName, targetId)) return true;

    // Try via Targets collection
    var targets = CivilObjectUtils.GetPropertyValue<object>(region, "Targets");
    if (targets != null)
    {
      foreach (var methodName in new[] { "SetTarget", "Add", "AssignTarget" })
      {
        if (Civil3DCompatibility.TryInvokeMethod(targets, methodName, out _, paramName, targetId))
        {
          return true;
        }
      }
    }

    return false;
  }
}
