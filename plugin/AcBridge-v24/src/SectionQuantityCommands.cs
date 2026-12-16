using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;

namespace Civil3DMcpPlugin;

/// <summary>
/// 分段建模与断面量算（2026-12-01）。
///
/// 为什么要有这两个方法（真实项目逼出来的）：
///   · BOBONARO-LOLOTOE 那条路有 374 个断面区间、45 种左右组合，只用 addCorridorRegion
///     一条一条加 = 374 次调用，每次都触发一次 Rebuild（几十秒），实际不可用；
///   · 算量时 AI 只能"横断面面积 x 目测长度"，而曲面积算已被实测证伪（同 200 m 段偏差 +12.7%~+136%）。
///     → 长度必须取 region 的实测桩号差，面积必须取装配几何的实测造型面积，两头都不许估。
///
/// 关键 API（均经 tools/c3d-api-inspect 核实，别改成反射猜名）：
///   BaselineRegionCollection.Add(name, assemblyId, startStation, endStation) -> BaselineRegion
///   BaselineRegion.AppliedAssemblySetting.FrequencyAlongTangents/AlongCurves/AlongSpirals
///   BaselineRegion.StartStation / EndStation / AppliedAssemblyId
///   Corridor.Rebuild()
/// </summary>
public static class SectionQuantityCommands
{
  // -------------------------------------------------------------------------
  // addCorridorRegions（公开入口）—— 2026-12-04 改成 job 通道
  // -------------------------------------------------------------------------
  // 为什么改：30 段整批只 Rebuild 一次，实测 >3 分钟。同步等结果必然撞 30s 桥接超时，
  //   而区域其实已经建好了 —— 面板拿到"失败"就重试或判"无进展"放弃（2026-12-04 实际事故）。
  //   与 rebuildCorridor / addCorridorSurface 统一：立即回 jobId，工作跑在 isJob:true 的长通道里；
  //   relay 会自动轮询 getJobStatus 到完成，AI 无感。
  public static Task<object?> AddCorridorRegionsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var regionsNode = PluginRuntime.GetParameter(parameters, "regions") as JsonArray;
    if (regionsNode == null || regionsNode.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "regions is required: [{assemblyName, startStation, endStation, regionName?, frequency?, frequencyAtCurves?}]");

    var requestId = PluginRuntime.GetCurrentRequestId();
    var job = JobRegistry.Create(
      $"Adding {regionsNode.Count} region(s) to corridor {corridorName}",
      "addCorridorRegions",
      requestId,
      PluginRuntime.GetActiveDrawingIdentity());
    job.CancellationSource = new CancellationTokenSource();
    var cancellationToken = job.CancellationSource.Token;

    _ = Task.Run(async () =>
    {
      try
      {
        await PluginRuntime.RunWithRequestContextAsync(
          "addCorridorRegions",
          $"{requestId ?? "job"}:job:{job.JobId}",
          cancellationToken,
          job.DrawingIdentity,
          async () =>
          {
            cancellationToken.ThrowIfCancellationRequested();
            JobRegistry.Progress(job.JobId, 10, $"Adding {regionsNode.Count} region(s) to {corridorName}", null);
            var result = await RunAddCorridorRegionsCoreAsync(parameters);
            JobRegistry.Complete(job.JobId, result);
            return result;
          },
          isJob: true);   // 2026-12-04: 长通道（300s），Rebuild 本来就是分钟级
      }
      catch (OperationCanceledException)
      {
        JobRegistry.AcknowledgeCancellation(job.JobId);
      }
      catch (Exception ex)
      {
        try
        {
          JobRegistry.Fail(job.JobId, ex.Message, ex is JsonRpcDispatchException jrde ? jrde.Code : null);
        }
        catch (Exception failEx)
        {
          try { PluginLog.Error("Corridor", "Unable to mark addCorridorRegions job as failed: " + failEx.Message); } catch { }
        }
        try { PluginLog.Error("Corridor", "addCorridorRegions job failed: " + ex.Message); } catch { }
      }
      finally
      {
        try { job.CancellationSource?.Dispose(); } catch(ObjectDisposedException) { /* idempotent dispose */ }
        job.CancellationSource = null;
      }
    }, CancellationToken.None);

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["jobId"] = job.JobId,
      ["state"] = "running",
      ["corridorName"] = corridorName,
      ["requestedCount"] = regionsNode.Count,
      ["message"] = $"Adding {regionsNode.Count} region(s) to '{corridorName}' and rebuilding the corridor once. Poll getJobStatus with the jobId; the finished result carries createdCount/failedCount/regions/totalLength/rebuilt.",
    });
  }

  // -------------------------------------------------------------------------
  // addCorridorRegions（实现）—— 按分段表批量建廊道区域（一次 Rebuild）
  // -------------------------------------------------------------------------
  // 入参：
  //   corridorName, baselineIndex?, frequency?, frequencyAtCurves?,
  //   regions: [{ assemblyName, startStation, endStation, regionName?, frequency?, frequencyAtCurves? }]
  // 行为：
  //   · 建之前先做区间自检：start < end、不与已有 region 重叠、新表内部也不重叠
  //     （C3D 自己会抛，但抛出来的话你不知道是哪一条，前置检查能直接点名）
  //   · 单条失败不中断整批（continue），最后一次性报告 created / failed 与耗时
  //   · 全部建完只 Rebuild 一次（这是这个方法存在的核心理由）
  private static Task<object?> RunAddCorridorRegionsCoreAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var defaultFrequency = PluginRuntime.GetOptionalDouble(parameters, "frequency") ?? 10.0;
    var defaultCurveFrequency = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtCurves");
    // 2026-12-01: createCorridor 总会先留一个默认全长 region（Region-1 / 0-全长），
    //   不改掉的话“按分段表重建”永远撞重叠。replaceOverlapping=true 先删掉被覆盖的旧 region 再加新的。
    var replaceOverlapping = PluginRuntime.GetOptionalBool(parameters, "replaceOverlapping") ?? false;

    var regionsNode = PluginRuntime.GetParameter(parameters, "regions") as JsonArray;
    if (regionsNode == null || regionsNode.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "regions is required: [{assemblyName, startStation, endStation, regionName?, frequency?, frequencyAtCurves?}]");

        var batchRegionsBefore = -1;
    var batchRemoved = 0;

    return CivilExecution.WriteViaIdleVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);
      batchRegionsBefore = baseline.BaselineRegions.Count;

      // 已有区间（用于重叠检查）
      var occupied = new List<(double Start, double End, string Name)>();
      foreach (BaselineRegion r in baseline.BaselineRegions)
        occupied.Add((r.StartStation, r.EndStation, r.Name));

      // 先把请求里的合法区间算出来，才能知道要替换哪些旧 region
      var requested = new List<(int Index, string AssemblyName, ObjectId AssemblyId, double Start, double End, string RegionName, double Freq, double CurveFreq)>();
      var failed = new List<Dictionary<string, object?>>();
      var assemblyIdsPre = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
      foreach (ObjectId aid in civilDoc.AssemblyCollection)
      {
        var asmPre = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, aid, OpenMode.ForRead);
        if (!string.IsNullOrWhiteSpace(asmPre.Name)) assemblyIdsPre[asmPre.Name] = aid;
      }
      for (var i = 0; i < regionsNode.Count; i++)
      {
        if (regionsNode[i] is not JsonObject item)
        {
          failed.Add(new Dictionary<string, object?> { ["index"] = i, ["error"] = "regions[i] must be an object" });
          continue;
        }
        try
        {
          var assemblyName = PluginRuntime.GetRequiredString(item, "assemblyName");
          var start = PluginRuntime.GetRequiredDouble(item, "startStation");
          var end = PluginRuntime.GetRequiredDouble(item, "endStation");
          if (!(end > start))
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"endStation ({end}) must be greater than startStation ({start}).");
          if (!assemblyIdsPre.TryGetValue(assemblyName, out var assemblyId))
            throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Assembly '{assemblyName}' was not found.");
          var regionName = PluginRuntime.GetOptionalString(item, "regionName") ?? $"R{i + 1}-{assemblyName}";
          var freq = PluginRuntime.GetOptionalDouble(item, "frequency") ?? defaultFrequency;
          var curveFreq = PluginRuntime.GetOptionalDouble(item, "frequencyAtCurves") ?? defaultCurveFrequency ?? freq;
          requested.Add((i, assemblyName, assemblyId, start, end, regionName, freq, curveFreq));
        }
        catch (Exception ex)
        {
          failed.Add(new Dictionary<string, object?>
          {
            ["index"] = i,
            ["error"] = ex is JsonRpcDispatchException jrde ? jrde.Message : ex.Message,
          });
        }
      }

      // 替换：删掉与请求区间相交的旧 region
      var replaced = new List<string>();
      if (replaceOverlapping && requested.Count > 0)
      {
        var toRemove = new List<string>();
        foreach (var occ in occupied)
        {
          foreach (var req in requested)
          {
            if (req.Start < occ.End - 1e-6 && req.End > occ.Start + 1e-6) { toRemove.Add(occ.Name); break; }
          }
        }
        foreach (var name in toRemove.Distinct())
        {
          if (baseline.BaselineRegions.Remove(name)) replaced.Add(name);
        }
        occupied = occupied.Where(o => !replaced.Contains(o.Name)).ToList();
      }

      var created = new List<Dictionary<string, object?>>();
      var planned = new List<(double Start, double End, string Name)>();

      foreach (var req in requested)
      {
        try
        {
          var start = req.Start;
          var end = req.End;
          var regionName = req.RegionName;
          foreach (var occ in occupied)
            if (start < occ.End - 1e-6 && end > occ.Start + 1e-6)
              throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
                $"stations {start:F3}-{end:F3} overlap the existing region '{occ.Name}' ({occ.Start:F3}-{occ.End:F3}). Pass replaceOverlapping=true to replace it.");
          foreach (var occ in planned)
            if (start < occ.End - 1e-6 && end > occ.Start + 1e-6)
              throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
                $"stations {start:F3}-{end:F3} overlap '{occ.Name}' in the same request.");

          var region = baseline.BaselineRegions.Add(regionName, req.AssemblyId, start, end);
          var applied = region.AppliedAssemblySetting;
          if (applied != null && req.Freq > 0)
          {
            applied.FrequencyAlongTangents = req.Freq;
            applied.FrequencyAlongCurves = req.CurveFreq > 0 ? req.CurveFreq : req.Freq;
            applied.FrequencyAlongSpirals = req.CurveFreq > 0 ? req.CurveFreq : req.Freq;
            applied.AppliedAtHorizontalGeometryPoints = true;
            applied.AppliedAtProfileGeometryPoints = true;
          }
          planned.Add((start, end, regionName));
          created.Add(new Dictionary<string, object?>
          {
            ["index"] = req.Index,
            ["regionName"] = regionName,
            ["assemblyName"] = req.AssemblyName,
            ["startStation"] = Math.Round(region.StartStation, 4),
            ["endStation"] = Math.Round(region.EndStation, 4),
            ["length"] = Math.Round(region.EndStation - region.StartStation, 4),
            ["frequencyAlongTangents"] = applied?.FrequencyAlongTangents,
            ["frequencyAlongCurves"] = applied?.FrequencyAlongCurves,
          });
        }
        catch (Exception ex)
        {
          failed.Add(new Dictionary<string, object?>
          {
            ["index"] = req.Index,
            ["error"] = ex is JsonRpcDispatchException jrde ? jrde.Message : ex.Message,
          });
        }
      }

      // 一次 Rebuild（失败也要报，别把"没重建"说成成功）
      var rebuilt = false;
      try { if (created.Count > 0) { corridor.Rebuild(); rebuilt = true; } }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
          $"Regions were added ({created.Count}) but corridor.Rebuild() failed: {ex.Message}. The corridor may need a manual rebuild.");
      }

      var totalLength = created.Sum(c => (double)(c["length"] ?? 0.0));
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["requestedCount"] = regionsNode.Count,
        ["createdCount"] = created.Count,
        ["failedCount"] = failed.Count,
        ["totalLength"] = Math.Round(totalLength, 4),
        ["rebuilt"] = rebuilt,
        ["replacedRegions"] = replaced,
        ["regions"] = created,
        ["failed"] = failed,
        ["note"] = "one Rebuild for the whole batch; failures are reported per index and do not abort the rest; replaceOverlapping=true deletes the regions the request overlaps first (createCorridor always leaves a full-length default region)",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, vtx, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);
      var after = baseline.BaselineRegions.Count;
      var created = dict.TryGetValue("createdCount", out var cc) && cc is int c1 ? c1 : -1;
      var replaced = 0;
      if (dict.TryGetValue("replacedRegions", out var rr))
      {
        if (rr is int r1) replaced = r1;
        else if (rr is System.Collections.ICollection rc) replaced = rc.Count;
      }
      var expected = batchRegionsBefore + created - replaced;
      var ok = batchRegionsBefore >= 0 && created >= 0 && after == expected;
      return MutationEvidence.Mark(dict, ok,
        ok ? null : "region count is " + after + ", expected " + expected + " (before " + batchRegionsBefore + ", created " + created + ", replaced " + replaced + ")",
        new Dictionary<string, object?> { ["actualRegionCount"] = after, ["regionsBefore"] = batchRegionsBefore, ["expectedRegionCount"] = expected });
    });
  }

  // -------------------------------------------------------------------------
  // qtySectionByRange —— 断面法算量：装配实测造型面积 × region 实测长度
  // -------------------------------------------------------------------------
  // 口径（不许改）：长度 = BaselineRegion.EndStation - StartStation（实测，不是桩号表抄的）；
  //   面积 = 该 region 所用装配的造型面积（内存 Explode 读 hatch，与 verifyAssemblyGeometry 同源）。
  //   廊道曲面**不参与**算量 —— 实测偏差 +12.7%~+136%，只能做可视化。
  public static Task<object?> QtySectionByRangeAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex");
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var overwriteCsv = PluginRuntime.GetAiOverwrite(parameters);   // AI 导出一律不得自行覆盖（统一闸门）

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);

      // 装配造型面积缓存（同一装配只炸一次）
      var areaCache = new Dictionary<ObjectId, List<double>>();
      var layerCodeCache = new Dictionary<ObjectId, List<string>>();

      var rows = new List<Dictionary<string, object?>>();
      var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
      double totalLength = 0;

      var baselineList = new List<Baseline>();
      for (var bi = 0; bi < corridor.Baselines.Count; bi++)
      {
        if (baselineIndex.HasValue && baselineIndex.Value != bi) continue;
        baselineList.Add(corridor.Baselines[bi]);
      }

      foreach (var baseline in baselineList)
      {
        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          var assemblyId = region.AssemblyId;
          if (assemblyId.IsNull) continue;

          if (!areaCache.ContainsKey(assemblyId))
          {
            var areas = new List<double>();
            var codes = new List<string>();
            var assembly = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, assemblyId, OpenMode.ForRead);
            foreach (ObjectId subId in GetSubassemblyIds(assembly))
            {
              var sub = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, subId, OpenMode.ForRead);
              if (sub is not Autodesk.AutoCAD.DatabaseServices.Entity ent) continue;
              var collector = new List<Dictionary<string, object?>>();
              AcadCommands.ExplodeCollect(ent, collector, 0, 15, new HashSet<string>());
              var flat = new List<Dictionary<string, object?>>();
              void Flatten(List<Dictionary<string, object?>> items)
              {
                foreach (var it in items)
                {
                  flat.Add(it);
                  if (it.TryGetValue("nested", out var nv) && nv is List<Dictionary<string, object?>> nested) Flatten(nested);
                }
              }
              Flatten(collector);
              foreach (var h in flat.Where(x => x.GetValueOrDefault("type")?.ToString() == "AcDbHatch"))
              {
                if (!h.TryGetValue("area", out var av)) continue;
                var a = ToDouble(av);
                if (a == null) continue;
                // 两个侧向部件面积相加；造型码取 hatch 所在图层后缀（分层口径用得到）
                areas.Add(a.Value);
                codes.Add(h.GetValueOrDefault("layer")?.ToString() ?? "");
              }
            }
            areaCache[assemblyId] = areas;
            layerCodeCache[assemblyId] = codes;
          }

          var asm = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, assemblyId, OpenMode.ForRead);
          var length = Math.Round(region.EndStation - region.StartStation, 4);
          var areas2 = areaCache[assemblyId];
          var areaSum = areas2.Sum();
          var volume = Math.Round(areaSum * length, 4);
          totalLength += length;

          var key = asm.Name;
          totals[key] = Math.Round(totals.TryGetValue(key, out var t) ? t + volume : volume, 4);

          rows.Add(new Dictionary<string, object?>
          {
            ["baseline"] = baseline.Name,
            ["regionName"] = region.Name,
            ["assemblyName"] = asm.Name,
            ["startStation"] = Math.Round(region.StartStation, 4),
            ["endStation"] = Math.Round(region.EndStation, 4),
            ["length"] = length,
            ["shapeCount"] = areas2.Count,
            ["sectionArea"] = Math.Round(areaSum, 6),
            ["shapeAreas"] = areas2.Select(a => Math.Round(a, 6)).ToList(),
            ["volume"] = volume,
          });
        }
      }

      var csvPath = "";
      if (!string.IsNullOrWhiteSpace(outputPath))
      {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("baseline,region,assembly,startStation,endStation,length,shapeCount,sectionArea,volume");
        foreach (var r in rows)
        {
          sb.AppendLine(string.Join(",", new[]
          {
            Csv(r["baseline"]), Csv(r["regionName"]), Csv(r["assemblyName"]),
            Csv(r["startStation"]), Csv(r["endStation"]), Csv(r["length"]),
            Csv(r["shapeCount"]), Csv(r["sectionArea"]), Csv(r["volume"]),
          }));
        }
        // 2026-12-01: 走 FileBoundary（导出边界 + 原子写），不自己手写落盘 ——
        //   生成物写入必须过 FileBoundary，手写会让安全边界单测判红。
        csvPath = FileBoundary.WriteAllTextAtomic(outputPath!, sb.ToString(), new System.Text.UTF8Encoding(false), overwriteCsv, ".csv");
      }

      var result = new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["regionCount"] = rows.Count,
        ["count"] = rows.Count,
        ["totalLength"] = Math.Round(totalLength, 4),
        ["volumeByAssembly"] = totals,
        ["totalVolume"] = Math.Round(totals.Values.Sum(), 4),
        ["outputPath"] = string.IsNullOrWhiteSpace(csvPath) ? null : csvPath,
        ["rows"] = rows,
        ["method"] = "section-area x region-length",
        ["note"] = "length = measured region station span; area = scanned hatch areas of the assembly in use; the corridor surface is NOT used for quantities (measured error +12.7%~+136%)",
      };
      // 2026-12-12 P1: 0 行必须说得清为什么（没区域 / 装配里没有可量面积的图形）。
      if (rows.Count == 0) result["emptyReason"] = "corridor '" + corridorName + "' produced no quantity rows (no regions, or the assemblies in use have no measurable hatch shapes)";
      return result;
    });
  }

  // ---------------- helpers ----------------

  private static string Csv(object? v)
  {
    var s = v?.ToString() ?? "";
    return s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
  }

  private static double? ToDouble(object? v)
  {
    if (v == null) return null;
    if (v is double d) return d;
    if (v is JsonValue jv) { try { return jv.GetValue<double>(); } catch { return null; } }
    if (v is IConvertible c) { try { return c.ToDouble(System.Globalization.CultureInfo.InvariantCulture); } catch { return null; } }
    return null;
  }

  private static List<ObjectId> GetSubassemblyIds(CivilAssembly assembly)
  {
    return assembly.Groups
      .SelectMany(g => g.GetSubassemblyIds().Cast<ObjectId>())
      .Where(id => !id.IsNull)
      .Distinct()
      .ToList();
  }

  private static Baseline GetBaseline(Corridor corridor, int index)
  {
    if (corridor.Baselines.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Corridor '{corridor.Name}' has no baselines.");
    if (index < 0 || index >= corridor.Baselines.Count)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"baselineIndex {index} out of range (0..{corridor.Baselines.Count - 1}).");
    return corridor.Baselines[index];
  }
}
