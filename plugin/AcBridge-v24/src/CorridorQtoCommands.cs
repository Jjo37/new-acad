using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// computeCorridorMaterials（2026-12-01）—— 原生 QTO 读数通道。
///
/// 结论先说（2026-12-01 真机 + api-inspect 双重核实，别再来一遍）：
///   **托管 API 没有"把廊道挂成样例线源"的入口**：
///     · SampleLineGroup.Create(name, id) 只接受 **Alignment** 的 ObjectId（传 corridor 抛
///       "An ObjectId of type Alignment is excepted"）；
///     · SectionSourceCollection **没有 Add**（只有 Item/Count/枚举器）；
///     · 于是 QTOMaterial.Add(corridorId, shapeCode) 报 "No sampled section source is found for the specified corridor."；
///     · QTOCriteriaNameMapping 的构造参数是 (criteriaId, sampleLineGroupId)，再怎么映射也会报
///       "mappedCorridor should have been sampled by SampleLineGroup."
///   → 唯一可行用法：用户在界面里给廊道建好样例线组（并把廊道加入 Section Sources），
///     把该对象 **handle** 传进来，本方法负责材质表 / 判据映射 / 读数 / CSV。
///
/// 为什么不自己算：断面法已在 qtySectionByRange（面积×长度，两端都实测）。QTO 的价值在于
///   它是行业口径、按桩号断面面积积分（不受廊道曲面弯道跨接影响），可以用来**交叉复核**。
/// </summary>
public static class CorridorQtoCommands
{
  public static Task<object?> ComputeCorridorMaterialsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var groupHandle = PluginRuntime.GetOptionalString(parameters, "sampleLineGroupHandle")
                      ?? PluginRuntime.GetOptionalString(parameters, "handle");
    var criteriaName = PluginRuntime.GetOptionalString(parameters, "quantityTakeoffCriteria");
    var methodText = (PluginRuntime.GetOptionalString(parameters, "method") ?? "AverageEndArea").ToLowerInvariant();
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var overwriteCsv = PluginRuntime.GetAiOverwrite(parameters);   // AI 导出一律不得自行覆盖（统一闸门）
    var debug = PluginRuntime.GetOptionalBool(parameters, "debug") ?? false;

    var materialsNode = PluginRuntime.GetParameter(parameters, "materials") as JsonArray;

    var calcMethod = methodText switch
    {
      "prismoidal" => MaterialVolumeCalculationMethodType.Prismoidal,
      "compositevolume" or "composite" => MaterialVolumeCalculationMethodType.CompositeVolume,
      _ => MaterialVolumeCalculationMethodType.AverageEndArea,
    };

    return CivilExecution.WriteViaIdleAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      var steps = new List<Dictionary<string, object?>>();
      void Step(string name, object? detail) => steps.Add(new Dictionary<string, object?> { ["step"] = name, ["detail"] = detail });

      if (string.IsNullOrWhiteSpace(groupHandle))
      {
        // 不建任何东西，直接如实说清楚（P33 的做法：NOT_SUPPORTED + 界面指路）
        throw new JsonRpcDispatchException("CIVIL3D.NOT_SUPPORTED",
          "Native QTO needs a sample-line group that already samples the corridor, and the managed API cannot create that link " +
          "(SampleLineGroup.Create only accepts an Alignment; SectionSourceCollection has no Add). " +
          "Do this once in Civil 3D: Corridors > Sample Lines > Create Sample Line Group (add the corridor under Section Sources), " +
          "then call computeCorridorMaterials with that group's handle {sampleLineGroupHandle}. " +
          "Until then use qtySectionByRange (section method: measured assembly area x measured region length) as the quantity source.");
      }

      // ---- 1) 解析用户给的样例线组 ----
      SampleLineGroup group;
      try
      {
        var h = new Handle(Convert.ToInt64(groupHandle, 16));
        var oid = database.GetObjectId(false, h, 0);
        if (oid.IsNull)
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"no object with handle {groupHandle}");
        group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, oid, OpenMode.ForWrite);
      }
      catch (JsonRpcDispatchException) { throw; }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"handle '{groupHandle}' is not a SampleLineGroup ({ex.Message}).");
      }
      Step("sampleLineGroup", new Dictionary<string, object?>
      {
        ["handle"] = CivilObjectUtils.GetHandle(group),
        ["sampleLineCount"] = TryCount(group),
      });

      // ---- 2) 材质定义 ----
      var materialDefs = new List<(string Name, List<string> Codes)>();
      if (materialsNode != null)
      {
        foreach (var node in materialsNode)
        {
          if (node is not JsonObject mo) continue;
          var name = PluginRuntime.GetOptionalString(mo, "name");
          if (string.IsNullOrWhiteSpace(name)) continue;
          var codes = new List<string>();
          if (mo["shapeCodes"] is JsonArray arr) foreach (var c in arr) codes.Add(PluginRuntime.JsonNodeToString(c) ?? "");
          if (mo["codes"] is JsonArray arr2) foreach (var c in arr2) codes.Add(PluginRuntime.JsonNodeToString(c) ?? "");
          materialDefs.Add((name!, codes.Where(x => !string.IsNullOrWhiteSpace(x)).ToList()));
        }
      }
      if (materialDefs.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "materials is required: [{name, shapeCodes:[...]}] - the subassembly Shapes collection is empty at runtime for .NET generators, so shape codes cannot be discovered automatically.");

      // ---- 3) 材质表：走 criteria 映射（它才是原生口径）----
      var lists = group.MaterialLists;
      try { lists.VolumeCalculationMethodType = calcMethod; } catch (Exception ex) { Step("volumeMethod", "set failed: " + ex.Message); }

      var criteriaId = ResolveCriteriaId(civilDoc, transaction, criteriaName);
      var mapping = new QTOCriteriaNameMapping(criteriaId, group.ObjectId);
      foreach (var (matName, codes) in materialDefs)
        foreach (var code in (codes.Count > 0 ? codes : new List<string> { matName }))
          mapping.MapCorridorShape(matName, corridor.ObjectId, code);

      QTOMaterialList list;
      try
      {
        list = lists.ImportCriteria(mapping);
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.NOT_SUPPORTED",
          "the sample-line group you passed does not sample this corridor (native error: " + ex.Message + "). " +
          "In Civil 3D open the sample line group's properties and add the corridor under Section Sources, then retry.");
      }
      Step("materialList", new Dictionary<string, object?> { ["name"] = list.Name, ["guid"] = list.Guid.ToString() });

      // ---- 4) 读数 ----
      var materials = new List<Dictionary<string, object?>>();
      var rows = new List<Dictionary<string, object?>>();
      foreach (var (matName, _) in materialDefs)
      {
        QTOMaterial? mat = null;
        for (var i = 0; i < list.Count; i++)
        {
          var cand = list[i];
          if (cand != null && string.Equals(cand.Name, matName, StringComparison.OrdinalIgnoreCase)) { mat = cand; break; }
        }
        if (mat == null) { materials.Add(new Dictionary<string, object?> { ["name"] = matName, ["error"] = "material not present in the imported list" }); continue; }

        QuantityTakeoffResult qr;
        try { qr = group.GetTotalVolumeResultDataForMaterialList(mat.Guid); }
        catch (Exception ex) { materials.Add(new Dictionary<string, object?> { ["name"] = matName, ["error"] = ex.Message }); continue; }
        var sections = qr.GetResultsAlongSampleLines();

        var cutA = 0.0; var fillA = 0.0; var usableA = 0.0;
        var cutV = 0.0; var fillV = 0.0; var usableV = 0.0;
        foreach (var s in sections)
        {
          var ar = s.AreaResult;
          var ca = ar == null ? 0 : SafeNum(() => ar.CutArea);
          var fa = ar == null ? 0 : SafeNum(() => ar.FillArea);
          var ua = ar == null ? 0 : SafeNum(() => ar.FactoredUsableArea);
          var vr = s.VolumeResult;
          var cv = vr == null ? 0 : SafeNum(() => vr.CumulativeCutVolume);
          var fv = vr == null ? 0 : SafeNum(() => vr.CumulativeFillVolume);
          var uv = vr == null ? 0 : SafeNum(() => vr.CumulativeUsableVolume);
          cutA += ca; fillA += fa; usableA += ua;
          cutV = cv; fillV = fv; usableV = uv;
          rows.Add(new Dictionary<string, object?>
          {
            ["material"] = matName,
            ["station"] = Math.Round(s.Station, 4),
            ["cutArea"] = Math.Round(ca, 6),
            ["fillArea"] = Math.Round(fa, 6),
            ["usableArea"] = Math.Round(ua, 6),
            ["cumulativeCut"] = Math.Round(cv, 6),
            ["cumulativeFill"] = Math.Round(fv, 6),
            ["cumulativeUsable"] = Math.Round(uv, 6),
          });
        }
        materials.Add(new Dictionary<string, object?>
        {
          ["name"] = matName,
          ["sampleLineCount"] = sections.Length,
          ["cutAreaSum"] = Math.Round(cutA, 6),
          ["fillAreaSum"] = Math.Round(fillA, 6),
          ["usableAreaSum"] = Math.Round(usableA, 6),
          ["cumulativeCut"] = Math.Round(cutV, 6),
          ["cumulativeFill"] = Math.Round(fillV, 6),
          ["cumulativeUsable"] = Math.Round(usableV, 6),
        });
      }

      var csvPath = "";
      if (!string.IsNullOrWhiteSpace(outputPath))
      {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("material,station,cutArea,fillArea,usableArea,cumulativeCut,cumulativeFill,cumulativeUsable");
        foreach (var r in rows)
          sb.AppendLine(string.Join(",", new[]
          {
            Csv(r["material"]), Csv(r["station"]), Csv(r["cutArea"]), Csv(r["fillArea"]), Csv(r["usableArea"]),
            Csv(r["cumulativeCut"]), Csv(r["cumulativeFill"]), Csv(r["cumulativeUsable"]),
          }));
        // 2026-12-01: 走 FileBoundary（导出边界 + 原子写），不自己手写落盘 ——
        //   生成物写入必须过 FileBoundary，手写会让安全边界单测判红。
        csvPath = FileBoundary.WriteAllTextAtomic(outputPath!, sb.ToString(), new System.Text.UTF8Encoding(false), overwriteCsv, ".csv");
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["sampleLineGroupHandle"] = CivilObjectUtils.GetHandle(group),
        ["volumeCalculationMethod"] = calcMethod.ToString(),
        ["materialCount"] = materials.Count,
        ["materials"] = materials,
        ["outputPath"] = string.IsNullOrWhiteSpace(csvPath) ? null : csvPath,
        ["method"] = "native Quantity Takeoff (user-created sample line group + imported criteria)",
        ["note"] = "cross-check every number against qtySectionByRange (section method); the two must agree per region before the quantities are used",
        ["steps"] = debug ? steps : null,
      };
    });
  }

  // ---------------- helpers ----------------

  private static int TryCount(object obj)
  {
    try
    {
      var c = Civil3DCompatibility.GetPropertyValue<int?>(obj, "Count");
      return c ?? -1;
    }
    catch { return -1; }
  }

  private static string Csv(object? v)
  {
    var s = v?.ToString() ?? "";
    return s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
  }

  private static double SafeNum(Func<double> f)
  {
    try { return f(); } catch { return 0; }
  }

  private static ObjectId ResolveCriteriaId(CivilDocument civilDoc, Transaction transaction, string? wantedName)
  {
    var styles = civilDoc.Styles.QuantityTakeoffCriterias;
    var names = new List<string>();
    ObjectId first = ObjectId.Null;
    foreach (ObjectId id in styles)
    {
      var st = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Styles.QuantityTakeoffCriteria>(transaction, id, OpenMode.ForRead);
      names.Add(st.Name);
      if (first.IsNull) first = id;
      if (!string.IsNullOrWhiteSpace(wantedName) && string.Equals(st.Name, wantedName, StringComparison.OrdinalIgnoreCase)) return id;
    }
    if (!string.IsNullOrWhiteSpace(wantedName))
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"QuantityTakeoffCriteria '{wantedName}' was not found. Available: {(names.Count > 0 ? string.Join(", ", names) : "(none)")}");
    if (!first.IsNull) return first;
    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
      "this drawing has no QuantityTakeoffCriteria style - create one in the UI (Toolspace > Settings) and retry.");
  }
}
