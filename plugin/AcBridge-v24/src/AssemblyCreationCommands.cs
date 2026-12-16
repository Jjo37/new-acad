using System.Text.Json.Nodes;
using System.IO;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.SubassemblyComposer.FileAccess;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Assembly operations implemented with the documented Civil 3D 2026 API.
/// Dynamic stock-subassembly parameters are the only compatibility access.
/// </summary>
public static class AssemblyCreationCommands
{
  // 2026-08-16: C3D stock 子装配类名目录（解析自 C3D Metric Tool Catalogs .atc 文件）
  // ImportStockSubassembly 第二参数 = 这些类名。带注释的是道路结构层常用件。
  private static readonly Dictionary<string, string[]> StockSubassemblyCatalog = new()
  {
    ["Basic"] = new[] { "Subassembly.BasicBarrier", "Subassembly.BasicCurb", "Subassembly.BasicCurbAndGutter", "Subassembly.BasicGuardrail", "Subassembly.BasicLane", "Subassembly.BasicLaneTransition", "Subassembly.BasicShoulder", "Subassembly.BasicSideSlopeCutDitch", "Subassembly.BasicSidewalk" },
    ["Lanes"] = new[] { "Subassembly.LaneSuperelevationAOR", "Subassembly.CrownedLane", "Subassembly.GenericPavementStructure", "Subassembly.LaneBrokenBack", "Subassembly.LaneFromTaperedMedian1", "Subassembly.LaneFromTaperedMedian2", "Subassembly.LaneInsideSuperLayerVaryingWidth", "Subassembly.LaneInsideSuperMultiLayer", "Subassembly.LaneOutsideSuperLayerVaryingWidth", "Subassembly.LaneOutsideSuperMultiLayer", "Subassembly.LaneOutsideSuperWithWidening", "Subassembly.LaneParabolic", "Subassembly.ShapeTrapezoidal" },
    ["Shoulders"] = new[] { "Subassembly.ShoulderExtendAll", "Subassembly.ShoulderExtendSubbase", "Subassembly.ShoulderMultiLayer", "Subassembly.ShoulderMultiSurface", "Subassembly.ShoulderMultilayerVaryingWidth", "Subassembly.ShoulderVerticalSubbase", "Subassembly.ShoulderWidening", "Subassembly.ShoulderWithSubbaseInterlaced", "Subassembly.ShoulderWithSubbaseInterlacedAndDitch" },
    ["Daylight"] = new[] { "Subassembly.DaylightBasin", "Subassembly.DaylightBasin2", "Subassembly.DaylightBench", "Subassembly.DaylightGeneral", "Subassembly.DaylightInsideROW", "Subassembly.DaylightMaxOffset", "Subassembly.DaylightMaxWidth", "Subassembly.DaylightMinOffset", "Subassembly.DaylightMinWidth", "Subassembly.DaylightMultiIntercept", "Subassembly.DaylightMultipleSurface", "Subassembly.DaylightRockCut", "Subassembly.DaylightStandard", "Subassembly.DaylightToOffset", "Subassembly.DaylightToROW", "Subassembly.StrippingPavement", "Subassembly.StrippingTopSoil" },
    ["CurbAndGutters"] = new[] { "Subassembly.UrbanCurbGutterGeneral", "Subassembly.UrbanCurbGutterValley1", "Subassembly.UrbanCurbGutterValley2", "Subassembly.UrbanCurbGutterValley3", "Subassembly.UrbanReplaceCurbGutter1", "Subassembly.UrbanReplaceCurbGutter2", "Subassembly.UrbanReplaceSidewalk", "Subassembly.UrbanSidewalk" },
    ["Generic"] = new[] { "Subassembly.LinkMulti", "Subassembly.LinkOffsetAndElevation", "Subassembly.LinkOffsetAndSlope", "Subassembly.LinkOffsetOnSurface", "Subassembly.LinkSlopeAndVerticalDeflection", "Subassembly.LinkSlopeToElevation", "Subassembly.LinkSlopeToSurface", "Subassembly.LinkSlopesBetweenPoints", "Subassembly.LinkToMarkedPoint", "Subassembly.LinkToMarkedPoint2", "Subassembly.LinkVertical", "Subassembly.LinkWidthAndSlope", "Subassembly.LotGrade", "Subassembly.MarkPoint" },
    ["Medians"] = new[] { "Subassembly.MedianConstantSlopeWithBarrier", "Subassembly.MedianDepressed", "Subassembly.MedianDepressedShoulderExt", "Subassembly.MedianDepressedShoulderVert", "Subassembly.MedianFlushWithBarrier", "Subassembly.MedianRaisedConstantSlope", "Subassembly.MedianRaisedWithCrown" },
    ["Conditional"] = new[] { "Subassembly.ConditionalCutOrFill", "Subassembly.ConditionalHorizontalTarget" },
    ["ChannelAndTrenchPipe"] = new[] { "Subassembly.Channel", "Subassembly.ChannelParabolicBottom", "Subassembly.Ditch", "Subassembly.SideDitch", "Subassembly.SideDitchUShape", "Subassembly.SideDitchWithLid", "Subassembly.TrenchPipe1", "Subassembly.TrenchPipe2", "Subassembly.TrenchPipe3", "Subassembly.TrenchWithPipe" },
    ["RetainingWall"] = new[] { "Subassembly.RetainWallTapered", "Subassembly.RetainWallTaperedWide", "Subassembly.RetainWallTieToDitch", "Subassembly.RetainWallToLowSide", "Subassembly.RetainWallVertical", "Subassembly.SimpleNoiseBarrier" },
    ["Bridge"] = new[] { "Subassembly.BridgeBoxGirder1", "Subassembly.BridgeBoxGirder2" },
    ["Rehab"] = new[] { "Subassembly.OverlayBrokenBackBetweenEdges", "Subassembly.OverlayBrokenBackOverGutters", "Subassembly.OverlayCrownBetweenEdges", "Subassembly.OverlayMedianAsymmetrical", "Subassembly.OverlayMedianSymmetrical", "Subassembly.OverlayMillAndLevel1", "Subassembly.OverlayMillAndLevel2", "Subassembly.OverlayParabolic", "Subassembly.OverlayWidenFromCurb", "Subassembly.OverlayWidenMatchSlope1", "Subassembly.OverlayWidenMatchSlope2", "Subassembly.OverlayWidenWithSuper1" },
  };

  public static Task<object?> ListStockSubassembliesAsync(JsonObject? parameters)
  {
    var category = PluginRuntime.GetOptionalString(parameters, "category");
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["catalog"] = string.IsNullOrWhiteSpace(category)
        ? StockSubassemblyCatalog
        : StockSubassemblyCatalog
            .Where(kv => kv.Key.Equals(category, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
      ["hint"] = "subassemblyType must be one of the Subassembly class names (with the Subassembly. prefix, e.g. Subassembly.BasicLane). Common road components: Subassembly.BasicLane / Subassembly.LaneSuperelevationAOR (pavement), Subassembly.ShoulderExtendAll (shoulder), Subassembly.DaylightStandard (daylight).",
    });
  }

  // -------------------------------------------------------------------------
  // importSACSubassembly（2026-08-16 新增：导入 SAC 自定义部件 .pkt 文件）
  // -------------------------------------------------------------------------
  // 25.0.58 反射确认: SubassemblyCollection.ImportSACSubassembly(name, pktFilePath, location) -> ObjectId
  // 用途: 用户有 Subassembly Composer 做好的 .pkt 部件文件（如花岗岩平石/侧石/边石），
  //       导入后即可像标准部件一样加入装配。
  public static Task<object?> BuildSACSubassemblyAsync(JsonObject? parameters)
  {
    // ============================================================
    // buildSACSubassembly（2026-08-16：AI 生成 SAC 部件核心方法）
    //   AI 给 XAML 工作流内容（+可选 atc/category 信息）→ 插件自动生成
    //   cfg/emd/pvd 最小模板 → PktFileAccess.CreatePktFile 打包 → 返回 .pkt 路径
    // 实测边界（PoC）：最小可导入组合 = xaml + atc + cfg + emd + pvd（png 可选）
    // ============================================================
    var subassemblyName = PluginRuntime.GetRequiredString(parameters, "subassemblyName");
    var xamlContent = PluginRuntime.GetRequiredString(parameters, "xamlContent");
    var categoryName = PluginRuntime.GetOptionalString(parameters, "categoryName") ?? "HankCustom";
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? $"{subassemblyName} (AI-generated SAC subassembly)";
    var atcContent = PluginRuntime.GetOptionalString(parameters, "atcContent");
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");

    // 参数列表（AI 可选传；从 xaml 的 x:Members 提取或默认空）
    var paramsText = PluginRuntime.GetOptionalString(parameters, "paramsXml");

    var guid = Guid.NewGuid().ToString("N");
    var workDir = Path.Combine(Path.GetTempPath(), "hank_sac", guid);
    Directory.CreateDirectory(workDir);

    try
    {
      // 1) 写 xaml
      var xamlFile = Path.Combine(workDir, guid + ".xaml");
      File.WriteAllText(xamlFile, xamlContent, new System.Text.UTF8Encoding(false));

      // 2) 写 cfg（固定模板）
      var cfgFile = Path.Combine(workDir, guid + ".cfg");
      File.WriteAllText(cfgFile,
        "<?xml version=\"1.0\"?>\n" +
        "<Configuration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <CreatedWith>\n" +
        "    <ProductName>Autodesk Subassembly Composer</ProductName>\n" +
        "    <Version>ForMatterhorn</Version>\n" +
        "    <VersionNumber>12.0.842.0</VersionNumber>\n" +
        "  </CreatedWith>\n" +
        "</Configuration>\n", new System.Text.UTF8Encoding(false));

      // 3) 写 atc（AI 传了就用，否则自动生成最小版）
      var atcFile = Path.Combine(workDir, guid + ".atc");
      if (string.IsNullOrWhiteSpace(atcContent))
      {
        var paramsXml = string.IsNullOrWhiteSpace(paramsText)
          ? $"<Side DataType=\"long\" TypeInfo=\"16\" DisplayName=\"Side\" Description=\"Side\">0<Enum><Left DisplayName=\"Left\">1</Left><Right DisplayName=\"Right\">0</Right></Enum></Side>"
          : paramsText;
        atcContent =
          "<?xml version=\"1.0\"?>\n" +
          "<Category xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
          "  <ItemID idValue=\"{63282f13-63e3-4f65-a83e-514e21ecb030}\" />\n" +
          "  <Properties><ItemName>" + categoryName + "</ItemName><Images><Image cx=\"93\" cy=\"123\" /></Images></Properties>\n" +
          "  <CustomData /><Source /><Palettes /><Packages />\n" +
          "  <Tools>\n" +
          "    <Tool Name=\"" + subassemblyName + "\">\n" +
          "      <ItemID idValue=\"{" + Guid.NewGuid().ToString("D") + "}\" />\n" +
          "      <Properties><ItemName>" + subassemblyName + "</ItemName><Images><Image cx=\"64\" cy=\"64\" /></Images>" +
          "<Description>" + description + "</Description><Help><HelpFile /><HelpCommand /><HelpData /></Help></Properties>\n" +
          "      <Source /><StockToolRef idValue=\"{7F55AAC0-0256-48D7-BFA5-914702663FDE}\" />\n" +
          "      <Data>\n" +
          "        <AeccDbSubassembly>\n" +
          "          <GeometryGenerateMode>UseDotNet</GeometryGenerateMode>\n" +
          "          <DotNetClass Assembly=\"" + guid + ".dll\">Subassembly." + subassemblyName + "</DotNetClass>\n" +
          "          <Params>" + paramsXml + "</Params>\n" +
          "        </AeccDbSubassembly>\n" +
          "        <Units>m</Units>\n" +
          "      </Data>\n" +
          "    </Tool>\n" +
          "  </Tools>\n" +
          "  <StockTools />\n" +
          "</Category>\n";
      }
      File.WriteAllText(atcFile, atcContent, new System.Text.UTF8Encoding(false));

      // 4) 写 emd（最小模板，无枚举组）
      var emdFile = Path.Combine(workDir, guid + ".emd");
      File.WriteAllText(emdFile,
        "<?xml version=\"1.0\"?>\n" +
        "<EnumData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <EnumDatas><Groups /></EnumDatas>\n" +
        "  <DefinedVariables />\n" +
        "</EnumData>\n", new System.Text.UTF8Encoding(false));

      // 5) 写 pvd（最小模板）
      var pvdFile = Path.Combine(workDir, guid + ".pvd");
      File.WriteAllText(pvdFile,
        "<?xml version=\"1.0\"?>\n" +
        "<PreviewData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <Superelevation><CrossSlopes /></Superelevation>\n" +
        "  <Cant><CantParams /></Cant>\n" +
        "</PreviewData>\n", new System.Text.UTF8Encoding(false));

      // 6) 构造 PktStructure 调 CreatePktFile
      var pktPath = string.IsNullOrWhiteSpace(outputPath)
        ? Path.Combine(workDir, subassemblyName + ".pkt")
        : outputPath;
      if (!pktPath.EndsWith(".pkt", StringComparison.OrdinalIgnoreCase)) pktPath += ".pkt";

      PktFileAccess.CreatePktFile(new PktStructure
      {
        Guid = guid,
        XamlFile = xamlFile,
        AtcFile = atcFile,
        CfgFile = cfgFile,
        EnumDataFile = emdFile,
        PreviewDataFile = pvdFile,
        WorkingFolder = workDir,
        // ImageFile = 可选；CodeDataFile = 不需要（C3D 导入时实时编译 xaml）
      }, pktPath);

      // 2026-12-15：自证 —— .pkt 必须真的落盘、非空、且是 ZIP 容器（PK 签名）
      var pktExists = File.Exists(pktPath);
      var pktSize = pktExists ? new FileInfo(pktPath).Length : 0;
      var pktIsZip = false;
      if (pktExists && pktSize >= 2)
      {
        try {
          using var pktStream = File.OpenRead(pktPath);
          var sig = new byte[2];
          pktStream.Read(sig, 0, 2);
          pktIsZip = sig[0] == 0x50 && sig[1] == 0x4B;
        } catch { pktIsZip = false; }
      }
      var builtResult = new Dictionary<string, object?>
      {
        ["pktFilePath"] = pktPath,
        ["subassemblyName"] = subassemblyName,
        ["size"] = pktSize,
        ["built"] = true,
        ["hint"] = "Import it with importSACSubassembly {subassemblyName, pktFilePath} and it can then be used like a stock subassembly",
      };
      return Task.FromResult<object?>(MutationEvidence.Mark(builtResult, pktExists && pktSize > 0 && pktIsZip,
        pktExists ? (pktIsZip ? null : "pkt file is not a ZIP container (bad signature)") : "pkt file missing after CreatePktFile",
        new Dictionary<string, object?> { ["actualPktExists"] = pktExists, ["actualPktSize"] = pktSize, ["actualPktIsZip"] = pktIsZip }));
    }
    catch (Exception ex)
    {
      // 清理临时目录
      try { Directory.Delete(workDir, true); } catch {
        /* best-effort: temp work dir cleanup on the failure path */
      }
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "buildSACSubassembly failed: " + ex.Message);
    }
  }

  public static Task<object?> ImportSACSubassemblyAsync(JsonObject? parameters)
  {
    var subassemblyName = PluginRuntime.GetRequiredString(parameters, "subassemblyName");
    var pktFilePath = PluginRuntime.GetRequiredString(parameters, "pktFilePath");
    var insertX = PluginRuntime.GetOptionalDouble(parameters, "insertX") ?? 0;
    var insertY = PluginRuntime.GetOptionalDouble(parameters, "insertY") ?? 0;
    var assemblyName = PluginRuntime.GetOptionalString(parameters, "assemblyName"); // 2026-08-16: 可选，导入后自动挂装配

    if (!File.Exists(pktFilePath))
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"SAC file not found: '{pktFilePath}'.");
    if (!pktFilePath.EndsWith(".pkt", StringComparison.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Not a .pkt SAC file: '{pktFilePath}'.");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var subassemblyId = civilDoc.SubassemblyCollection.ImportSACSubassembly(
        subassemblyName, pktFilePath, new Point3d(insertX, insertY, 0));

      // 可选：挂到指定装配
      if (!string.IsNullOrWhiteSpace(assemblyName))
      {
        var asm = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
        asm.AddSubassembly(subassemblyId);
      }

      var subassembly = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, subassemblyId, OpenMode.ForRead);
      return new Dictionary<string, object?>
      {
        ["name"] = CivilObjectUtils.GetName(subassembly) ?? subassemblyName,
        ["handle"] = CivilObjectUtils.GetHandle(subassembly),
        ["pktFilePath"] = pktFilePath,
        ["attachedToAssembly"] = string.IsNullOrWhiteSpace(assemblyName) ? null : assemblyName,
        ["imported"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var h = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      var resolves = MutationEvidence.TryGetObjectId(database, h, out var oid) && !oid.IsNull;
      var attachedOk = true;
      if (!string.IsNullOrWhiteSpace(assemblyName))
      {
        attachedOk = false;
        try
        {
          var asm = FindAssemblyByName(civilDoc, vtx, assemblyName!, OpenMode.ForRead);
          foreach (var id in GetSubassemblyIds(asm))
            if (string.Equals(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead)), h, StringComparison.OrdinalIgnoreCase)) { attachedOk = true; break; }
        }
        catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      }
      var ok = resolves && attachedOk;
      return MutationEvidence.Mark(dict, ok, ok ? null : "subassembly handle '" + h + "' resolves=" + resolves + " attached=" + attachedOk,
        new Dictionary<string, object?> { ["actualResolved"] = resolves, ["actualAttached"] = attachedOk });
    });
  }

  public static Task<object?> ListAssembliesAsync(JsonObject? parameters)
  {
    // 2026-11-16 P8: includeSubassemblies=true 时一次把"装配库"列全 ——
    //   以前客户/AI 要 getAssembly 逐个查才知道每个装配里有什么部件、参数是多少，
    //   十几套装配就是十几次调用（还得先 listAssemblies 拿名字）。
    var includeSubassemblies = PluginRuntime.GetOptionalBool(parameters, "includeSubassemblies") ?? false;
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assemblies = civilDoc.AssemblyCollection
        .Select(id => CivilObjectUtils.GetRequiredObject<Assembly>(transaction, id, OpenMode.ForRead))
        .Select(assembly =>
        {
          var summary = ToAssemblySummary(assembly);
          summary["usedByCorridors"] = new List<string>();
          if (includeSubassemblies)
          {
            var subs = GetSubassemblies(assembly, transaction);
            summary["subassemblies"] = subs;
            // 参数键名给一份扁平的，便于直接比对不同装配的差异
            summary["parameterKeys"] = subs
              .SelectMany(s => (s["parameters"] as Dictionary<string, object?>)?.Keys ?? Enumerable.Empty<string>())
              .Distinct()
              .OrderBy(k => k)
              .ToList();
          }
          return summary;
        })
        .ToList();

      var result = new Dictionary<string, object?>
      {
        ["assemblyCount"] = assemblies.Count,
        ["count"] = assemblies.Count,
        ["includeSubassemblies"] = includeSubassemblies,
        ["assemblies"] = assemblies,
      };
      if (assemblies.Count == 0) result["emptyReason"] = "no assembly in this drawing";
      return result;
    });
  }

  // -------------------------------------------------------------------------
  // createCustomSubassembly（2026-08-16 新增：编程创建自定义子装配几何）
  // 2026-09-09 重写：不再用 ImportStockSubassembly(BasicLane) 载体 + proxy Add
  // （.NET 生成器几何由编译代码生成，运行时 Points/Links/Shapes 集合为空，
  //  炸开永远显示 BasicLane 默认几何——旧实现实测失效）。
  // 新实现：把 points/links/shapes 翻译成 SAC XAML 工作流 → 打包 .pkt →
  //  ImportSACSubassembly 导入（C3D 实时编译 XAML）→ 几何真生成，
  //  实测 0.5x0.15 矩形 probe 出 4 circle + 4 line + 1 hatch(area=0.075) ✓
  // 用途: 无 .pkt 文件时直接定义断面几何（平石/侧石/边石等）
  public static Task<object?> CreateCustomSubassemblyAsync(JsonObject? parameters)
  {
    var subassemblyName = PluginRuntime.GetRequiredString(parameters, "subassemblyName");
    var assemblyName = PluginRuntime.GetOptionalString(parameters, "assemblyName");
    var categoryName = PluginRuntime.GetOptionalString(parameters, "categoryName") ?? "HankCustom";
    var insertX = PluginRuntime.GetOptionalDouble(parameters, "insertX") ?? 0;
    var insertY = PluginRuntime.GetOptionalDouble(parameters, "insertY") ?? 0;
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createCustomSubassembly requires 'points' array.");
    var linksNode = PluginRuntime.GetParameter(parameters, "links") as JsonArray ?? new JsonArray();
    var shapesNode = PluginRuntime.GetParameter(parameters, "shapes") as JsonArray ?? new JsonArray();

    if (pointsNode.Count < 2)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "At least 2 points are required.");

    // 1) 翻译成 SAC XAML（C3D 实时编译，几何真生成）
    // 2026-09-11: autoLinkCodes 默认开——廊道曲面由**链接码**生成（形状码只进材料表），
    // 链接无码 → 用所属形状的码，仍无 → Link{n}；保证 addCorridorSurface 自动收集不为空。
    // 2026-10-22: side is now honoured. The advertised side? parameter was never read and the
    // generated SAC XAML hardcoded Subassembly.Side = Right, so every custom subassembly landed on
    // the right side. A real run (wf-20261022-111505) thrashed 4 rounds removing/re-adding them.
    var side = PluginRuntime.GetOptionalString(parameters, "side") ?? "Right";
    if (!new[] { "Left", "Right", "Both" }.Contains(side, StringComparer.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "side must be Left, Right, or Both.");

    var autoLinkCodes = PluginRuntime.GetOptionalBool(parameters, "autoLinkCodes") ?? true;
    var requestedSides = side.Equals("Both", StringComparison.OrdinalIgnoreCase)
      ? new[] { "Left", "Right" }
      : new[] { side };

    // Compile + pack once per side: Side changes how SAC mirrors the geometry, so it has to be
    // baked into the XAML instead of only patched on the object afterwards.
    var plans = new List<(string Side, string Name, string Pkt, List<string> AutoCodes)>();
    foreach (var requestedSide in requestedSides)
    {
      var nameForSide = requestedSides.Length > 1 && requestedSide == "Left" ? subassemblyName + "-L" : subassemblyName;
      string xamlContent;
      List<string> autoCodedLinkCodes;
      try
      {
        xamlContent = PointsToSacXaml(nameForSide, pointsNode, linksNode, shapesNode, autoLinkCodes, requestedSide, out autoCodedLinkCodes);
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createCustomSubassembly XAML translation failed: " + ex.Message);
      }
      var pktForSide = PackSacPkt(nameForSide, xamlContent, categoryName,
        $"{nameForSide} (generated from points/links/shapes)");
      plans.Add((requestedSide, nameForSide, pktForSide, autoCodedLinkCodes));
    }

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      ObjectId assemblyId = ObjectId.Null;
      if (!string.IsNullOrWhiteSpace(assemblyName))
      {
        assemblyId = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite).ObjectId;
      }

      var created = new List<Dictionary<string, object?>>();
      foreach (var plan in plans)
      {
        var subassemblyId = civilDoc.SubassemblyCollection.ImportSACSubassembly(
          plan.Name, plan.Pkt, new Point3d(insertX, insertY, 0));

        if (!assemblyId.IsNull)
        {
          var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, assemblyId, OpenMode.ForWrite);
          assembly.AddSubassembly(subassemblyId);
        }

        var subassembly = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, subassemblyId, OpenMode.ForWrite);
        // Same discipline as the stock path: never assume a side silently.
        if (!Civil3DCompatibility.TrySetProperty(subassembly, "Side", plan.Side))
        {
          PluginLog.Warn("Subasm", "custom subassembly '" + plan.Name + "' has no writable Side; XAML Side=" + plan.Side + " is all we have.");
        }

        created.Add(new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(subassembly) ?? plan.Name,
          ["handle"] = CivilObjectUtils.GetHandle(subassembly),
          ["side"] = plan.Side,
          ["pktFilePath"] = plan.Pkt,
          ["autoCodedLinkCodes"] = plan.AutoCodes,
        });
      }

      var primary = created[created.Count - 1];
      return new Dictionary<string, object?>
      {
        ["name"] = primary["name"],
        ["handle"] = primary["handle"],
        ["side"] = side,
        ["points"] = pointsNode.Count,
        ["links"] = linksNode.Count,
        ["shapes"] = shapesNode.Count,
        ["pktFilePath"] = primary["pktFilePath"],
        ["attachedToAssembly"] = !assemblyId.IsNull ? assemblyName : null,
        ["autoLinkCodes"] = autoLinkCodes,
        ["autoCodedLinkCodes"] = primary["autoCodedLinkCodes"],
        ["subassemblies"] = created,
        ["created"] = true,
        ["note"] = "Geometry is generated by compiling the SAC XAML at runtime (verify with probeGeometry); side is baked into the XAML and re-applied on the object; autoLinkCodes assigns codes to uncoded links (shape code -> Link{n})",
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var createdList = dict.TryGetValue("subassemblies", out var sv) ? sv as List<Dictionary<string, object?>> : null;
      if (createdList == null || createdList.Count == 0) return MutationEvidence.Mark(dict, false, "result carries no subassemblies to verify");
      HashSet<string>? attached = null;
      if (!string.IsNullOrWhiteSpace(assemblyName))
      {
        try
        {
          var asm = FindAssemblyByName(civilDoc, vtx, assemblyName!, OpenMode.ForRead);
          attached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
          foreach (var id in GetSubassemblyIds(asm))
            attached.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead)));
        }
        catch { attached = null; }
        if (attached == null) return MutationEvidence.Mark(dict, false, "assembly '" + assemblyName + "' not found after commit");
      }
      var problems = new List<string>();
      foreach (var c in createdList)
      {
        var h = c.TryGetValue("handle", out var hv) ? hv as string : null;
        var resolves = MutationEvidence.TryGetObjectId(database, h, out var oid) && !oid.IsNull;
        var isAttached = attached == null || (h != null && attached.Contains(h));
        if (!resolves || !isAttached) problems.Add((h ?? "(null)") + (resolves ? "" : ":unresolved") + (isAttached ? "" : ":notAttached"));
      }
      var ok = problems.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "subassembly read-back problems: " + string.Join(",", problems),
        new Dictionary<string, object?> { ["actualChecked"] = createdList.Count, ["actualProblems"] = problems.Count });
    });
  }

  // -------------------------------------------------------------------------
  // createTypicalSection（2026-12-01）：典型横断面 → 一个 SAC 部件
  // -------------------------------------------------------------------------
  // 为什么做成方法：标准子部件挂不成链 —— SubassemblyHookTo 在 AeccDbMgd 里只有 getter，
  //   Assembly.AddSubassembly(ObjectId, Point) 要的 Point 只能来自 Subassembly.Points，而它对
  //   .NET 生成器部件运行时恒空。正路是把整套断面做成一个 SAC 部件，装配里左右各一个。
  // 换算本身是纯算术，交给 AI 每次现推必然出错 → 参数进、点线面出，面积当场自证。
  // 拓扑来源：knowledge/sac-templates/UDitch-param.xaml（22 点 / 30 链接 / 5 造型，2026-11-16 真机验过）。
  public static async Task<object?> CreateTypicalSectionAsync(JsonObject? parameters)
  {
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName") ?? "TYPICAL-SECTION";
    var assemblyName = PluginRuntime.GetOptionalString(parameters, "assemblyName");
    var side = PluginRuntime.GetOptionalString(parameters, "side") ?? "Both";
    var insertX = PluginRuntime.GetOptionalDouble(parameters, "insertX") ?? 0;
    var insertY = PluginRuntime.GetOptionalDouble(parameters, "insertY") ?? 0;

    var halfCarriage = PluginRuntime.GetRequiredDouble(parameters, "halfCarriage");
    if (!(halfCarriage > 0))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "halfCarriage must be > 0 (metres, centreline to ETW).");
    var shoulderWidth = PluginRuntime.GetOptionalDouble(parameters, "shoulderWidth") ?? 1.0;
    if (shoulderWidth < 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "shoulderWidth must be >= 0.");
    var driveFall = PluginRuntime.GetOptionalDouble(parameters, "driveFall") ?? -0.03;
    var shoulderFall = PluginRuntime.GetOptionalDouble(parameters, "shoulderFall") ?? -0.04;

    var layersNode = PluginRuntime.GetParameter(parameters, "layers") as JsonArray;
    if (layersNode == null || layersNode.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "layers is required: [{name?, thickness}] top-to-bottom, 1..4 entries. Example: [{\"name\":\"HRS-WC\",\"thickness\":0.03}]");
    if (layersNode.Count > 4)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"layers has {layersNode.Count} entries; this topology supports at most 4 (it is derived from the verified SAC template).");

    var layerNames = new List<string>();
    var layerThickness = new List<double>();
    for (var i = 0; i < layersNode.Count; i++)
    {
      if (layersNode[i] is not JsonObject layerObj)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"layers[{i}] must be an object {{name?, thickness}}.");
      var thickness = PluginRuntime.GetRequiredDoubleFromNode(layerObj["thickness"], $"layers[{i}].thickness");
      if (!(thickness > 0))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"layers[{i}].thickness must be > 0.");
      layerThickness.Add(thickness);
      layerNames.Add(PluginRuntime.GetOptionalString(layerObj, "name") ?? ("PAVE-L" + (i + 1)));
    }

    // 边沟：省略 / null = 无沟断面（断面止于路肩外缘）
    var ditchObj = PluginRuntime.GetParameter(parameters, "ditch") as JsonObject;
    double ditchW = 0, ditchInnerW = 0, ditchBottomT = 0, ditchNetH = 0;
    if (ditchObj != null)
    {
      ditchW = PluginRuntime.GetRequiredDouble(ditchObj, "outerWidth");
      ditchInnerW = PluginRuntime.GetRequiredDouble(ditchObj, "innerWidth");
      ditchNetH = PluginRuntime.GetRequiredDouble(ditchObj, "netDepth");
      ditchBottomT = PluginRuntime.GetOptionalDouble(ditchObj, "bottomThickness") ?? 0.3;
      if (!(ditchW > 0) || !(ditchInnerW > 0) || !(ditchNetH > 0))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "ditch.outerWidth / ditch.innerWidth / ditch.netDepth must be > 0.");
      if (!(ditchW > ditchInnerW))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"ditch.outerWidth ({ditchW}) must exceed ditch.innerWidth ({ditchInnerW}).");
      if (ditchBottomT < 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "ditch.bottomThickness must be >= 0.");
    }

    // 挖/填边坡（daylight，2026-12-01）：从断面最外侧顶缘再放一段固定坡率坡面
    //   注意：这是**固定几何**，不跟随曲面（动态放坡要 SAC 的 LinkSlopeToSurface，只能走 buildSACSubassembly 手写 XAML）
    var daylightObj = PluginRuntime.GetParameter(parameters, "daylight") as JsonObject;
    double daylightRatio = 0, daylightHeight = 0;
    var daylightSide = "cut";
    if (daylightObj != null)
    {
      daylightRatio = PluginRuntime.GetRequiredDouble(daylightObj, "ratio");
      daylightHeight = PluginRuntime.GetRequiredDouble(daylightObj, "height");
      daylightSide = (PluginRuntime.GetOptionalString(daylightObj, "side") ?? "cut").ToLowerInvariant();
      if (!(daylightRatio > 0))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "daylight.ratio must be > 0 (horizontal per 1 vertical).");
      if (!(daylightHeight > 0))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "daylight.height must be > 0 (vertical depth of the slope).");
      if (daylightSide != "cut" && daylightSide != "fill")
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "daylight.side must be 'cut' or 'fill'.");
    }

    var yTop = halfCarriage * driveFall + shoulderWidth * shoulderFall;   // 路肩外缘（= 沟顶）相对中心线高差
    var ptOff = new List<double>();
    var ptEl = new List<double>();
    var ptCode = new List<string>();
    var linkA = new List<int>();
    var linkB = new List<int>();
    var linkCode = new List<string>();
    var shapeRings = new List<List<int>>();
    var shapeCodes = new List<string>();
    var expectedAreas = new List<double>();

    int AddPoint(double offset, double elevation, string code)
    {
      ptOff.Add(Math.Round(offset, 6));
      ptEl.Add(Math.Round(elevation, 6));
      ptCode.Add(code);
      return ptOff.Count - 1;
    }
    int AddLink(int a, int b, string code)
    {
      linkA.Add(a); linkB.Add(b); linkCode.Add(code);
      return linkA.Count - 1;
    }

    // ---- 顶面：中心线 → ETW → 路肩外缘 ----
    var iCL = AddPoint(0, 0, "CL");
    var iETW = AddPoint(halfCarriage, halfCarriage * driveFall, "ETW");
    var iOuterTop = AddPoint(halfCarriage + shoulderWidth, yTop, "DitchTop");
    AddLink(iCL, iETW, "Surface");
    var surfaceOutLink = AddLink(iETW, iOuterTop, "Surface");

    // ---- 逐层路面结构（平行层，横坡沿用顶面）----
    var prevInner = iCL;
    var prevETW = iETW;
    var prevOuter = iOuterTop;
    var prevBotIn = 0;
    var prevBotOut = surfaceOutLink;
    double layerDepth = 0;
    for (var li = 0; li < layerThickness.Count; li++)
    {
      layerDepth += layerThickness[li];
      var tag = "L" + (li + 1) + "Bot";
      var iInner = AddPoint(0, -layerDepth, tag);
      var iETWb = AddPoint(halfCarriage, halfCarriage * driveFall - layerDepth, tag);
      var iOuterb = AddPoint(halfCarriage + shoulderWidth, yTop - layerDepth, tag);
      var lCL = AddLink(prevInner, iInner, "CL");
      AddLink(prevETW, iETWb, "Edge");
      var lOut = AddLink(prevOuter, iOuterb, "Edge");
      var lBotIn = AddLink(iInner, iETWb, tag);
      var lBotOut = AddLink(iETWb, iOuterb, tag);

      // 造型闭环：上一层底 2 条 → 外侧竖边 → 本层层底(倒序) → 内侧竖边(倒序)
      shapeRings.Add(new List<int> { prevBotIn, prevBotOut, lOut, lBotOut, lBotIn, lCL });
      shapeCodes.Add(layerNames[li]);
      expectedAreas.Add((halfCarriage + shoulderWidth) * layerThickness[li]);

      prevInner = iInner; prevETW = iETWb; prevOuter = iOuterb;
      prevBotIn = lBotIn; prevBotOut = lBotOut;
    }

    // ---- U 形边沟 ----
    var iFarTop = iOuterTop;
    if (ditchObj != null)
    {
      var yBot = yTop - ditchNetH - ditchBottomT;
      var tw = (ditchW - ditchInnerW) / 2;
      var xOutIn = halfCarriage + shoulderWidth;
      var xOutOut = xOutIn + ditchW;
      var xInOut = xOutOut - tw;
      var xInIn = xInOut - ditchInnerW;

      var pOutBotIn = AddPoint(xOutIn, yBot, "DitchOutBot");
      var pOutBotOut = AddPoint(xOutOut, yBot, "DitchOutBot");
      var pOutTopOut = AddPoint(xOutOut, yTop, "DitchTop");
      var pInTopOut = AddPoint(xInOut, yTop, "DitchTop");
      var pInBotOut = AddPoint(xInOut, yTop - ditchNetH, "DitchInBot");
      var pInBotIn = AddPoint(xInIn, yTop - ditchNetH, "DitchInBot");
      var pInTopIn = AddPoint(xInIn, yTop, "DitchTop");

      var ring = new List<int>
      {
        AddLink(iOuterTop, pOutBotIn, "DitchOut"),
        AddLink(pOutBotIn, pOutBotOut, "DitchOut"),
        AddLink(pOutBotOut, pOutTopOut, "DitchOut"),
        AddLink(pOutTopOut, pInTopOut, "DitchTop"),
        AddLink(pInTopOut, pInBotOut, "DitchIn"),
        AddLink(pInBotOut, pInBotIn, "DitchIn"),
        AddLink(pInBotIn, pInTopIn, "DitchIn"),
        AddLink(pInTopIn, iOuterTop, "DitchTop"),
      };
      shapeRings.Add(ring);
      shapeCodes.Add("UDITCH");
      expectedAreas.Add(ditchW * (ditchNetH + ditchBottomT) - ditchInnerW * ditchNetH);
      iFarTop = pOutTopOut;
    }

    // ---- 挖/填边坡（固定坡率）----
    double daylightHorizontal = 0, daylightSlopeLength = 0;
    if (daylightObj != null)
    {
      var dy = daylightSide == "cut" ? daylightHeight : -daylightHeight;   // 挖方抬升、填方下降
      daylightHorizontal = daylightRatio * daylightHeight;
      daylightSlopeLength = Math.Sqrt(daylightHorizontal * daylightHorizontal + daylightHeight * daylightHeight);
      var iSlopeEnd = AddPoint(ptOff[iFarTop] + daylightHorizontal, ptEl[iFarTop] + dy, "Daylight");
      AddLink(iFarTop, iSlopeEnd, "Daylight");
      // 不建造型：边坡是面不是材料层，硬造一个造型会让材料表多出一项假量
    }

    // ---- 自证 ①：造型环必须闭环（点序错 → 造型会被静默丢弃）----
    double Shoelace(List<int> ring)
    {
      var pts = new List<(double X, double Y)>();
      var cursor = linkA[ring[0]];
      pts.Add((ptOff[cursor], ptEl[cursor]));
      cursor = linkB[ring[0]];
      pts.Add((ptOff[cursor], ptEl[cursor]));
      for (var k = 1; k < ring.Count; k++)
      {
        var a = linkA[ring[k]];
        var b = linkB[ring[k]];
        cursor = a == cursor ? b : a;
        pts.Add((ptOff[cursor], ptEl[cursor]));
      }
      double sum = 0;
      for (var i = 0; i < pts.Count - 1; i++)
        sum += pts[i].X * pts[i + 1].Y - pts[i + 1].X * pts[i].Y;
      return Math.Abs(sum) / 2.0;
    }

    var shapeAreas = new List<Dictionary<string, object?>>();
    var failed = new List<string>();
    for (var si = 0; si < shapeRings.Count; si++)
    {
      var ring = shapeRings[si];
      var startPoint = linkA[ring[0]];
      var cursor = linkB[ring[0]];
      var closed = true;
      for (var k = 1; k < ring.Count; k++)
      {
        var a = linkA[ring[k]];
        var b = linkB[ring[k]];
        if (a == cursor) cursor = b;
        else if (b == cursor) cursor = a;
        else { closed = false; failed.Add($"{shapeCodes[si]}: link #{ring[k]} does not connect at point {cursor}"); break; }
      }
      if (closed && cursor != startPoint) { closed = false; failed.Add($"{shapeCodes[si]}: ring not closed"); }

      var area = Math.Round(Shoelace(ring), 6);
      var expected = Math.Round(expectedAreas[si], 6);
      if (Math.Abs(area - expected) > 1e-6)
        failed.Add($"{shapeCodes[si]}: area {area} != expected {expected}");
      shapeAreas.Add(new Dictionary<string, object?>
      {
        ["code"] = shapeCodes[si],
        ["area"] = area,
        ["expected"] = expected,
        ["deviation"] = Math.Round(area - expected, 9),
        ["closed"] = closed,
      });
    }
    if (failed.Count > 0)
      throw new JsonRpcDispatchException("CIVIL3D.INTERNAL_ERROR",
        "typical-section self-check failed (nothing was created): " + string.Join("; ", failed));

    // ---- 交给 createCustomSubassembly 同一条编译/导入链路 ----
    var pointsArray = new JsonArray();
    for (var i = 0; i < ptOff.Count; i++)
      pointsArray.Add(new JsonObject { ["offset"] = ptOff[i], ["elevation"] = ptEl[i], ["code"] = ptCode[i] });
    var linksArray = new JsonArray();
    for (var i = 0; i < linkA.Count; i++)
      linksArray.Add(new JsonObject { ["pointIndices"] = new JsonArray { linkA[i], linkB[i] }, ["code"] = linkCode[i] });
    var shapesArray = new JsonArray();
    for (var i = 0; i < shapeRings.Count; i++)
    {
      var idxArr = new JsonArray();
      foreach (var li2 in shapeRings[i]) idxArr.Add(li2);
      shapesArray.Add(new JsonObject { ["linkIndices"] = idxArr, ["code"] = shapeCodes[i] });
    }

    var payload = new JsonObject
    {
      ["subassemblyName"] = subassemblyName,
      ["side"] = side,
      ["insertX"] = insertX,
      ["insertY"] = insertY,
      ["points"] = pointsArray,
      ["links"] = linksArray,
      ["shapes"] = shapesArray,
    };
    if (!string.IsNullOrWhiteSpace(assemblyName)) payload["assemblyName"] = assemblyName;

    var created = await CreateCustomSubassemblyAsync(payload);
    if (created is Dictionary<string, object?> result)
    {
      var layerList = new List<Dictionary<string, object?>>();
      for (var i = 0; i < layerThickness.Count; i++)
        layerList.Add(new Dictionary<string, object?> { ["name"] = layerNames[i], ["thickness"] = layerThickness[i] });

      result["section"] = new Dictionary<string, object?>
      {
        ["halfCarriage"] = halfCarriage,
        ["shoulderWidth"] = shoulderWidth,
        ["driveFall"] = driveFall,
        ["shoulderFall"] = shoulderFall,
        ["layers"] = layerList,
        ["layerDepth"] = Math.Round(layerDepth, 6),
        ["halfWidth"] = Math.Round(halfCarriage + shoulderWidth + ditchW, 6),
        ["totalHalfWidth"] = Math.Round(halfCarriage + shoulderWidth + ditchW + daylightHorizontal, 6),
        ["daylight"] = daylightObj == null ? null : new Dictionary<string, object?>
        {
          ["side"] = daylightSide,
          ["ratio"] = daylightRatio,
          ["height"] = daylightHeight,
          ["horizontal"] = Math.Round(daylightHorizontal, 6),
          ["slopeLength"] = Math.Round(daylightSlopeLength, 6),
          ["dynamic"] = false,
          ["note"] = "fixed geometry: it does NOT follow a surface. For a surface-targeted daylight use buildSACSubassembly with LinkSlopeToSurface.",
        },
        ["ditch"] = ditchObj == null ? null : new Dictionary<string, object?>
        {
          ["outerWidth"] = ditchW,
          ["innerWidth"] = ditchInnerW,
          ["netDepth"] = ditchNetH,
          ["bottomThickness"] = ditchBottomT,
        },
        ["shapeAreas"] = shapeAreas,
      };
      result["selfCheck"] = "shape areas == width x thickness (ditch: outer*(net+bottom) - inner*net), tolerance 1e-6; all rings verified closed before compiling";
      // 2026-12-16: 回读结论来自 createCustomSubassembly（已做提交后自证）；外层显式透传，
      // 免得衍生方法看起来像「只有创建布尔、没有自证」。
      var innerVerified = result.TryGetValue("verified", out var vf) && vf is true;
      result["verified"] = innerVerified;
      if (!innerVerified) result["verificationDetail"] = "inner createCustomSubassembly read-back did not verify";
    }
    return created;
  }

  // -------------------------------------------------------------------------
  // PointsToSacXaml: 把 points/links/shapes 数组翻译成 SAC 工作流 XAML。
  // 语法要点（2026-09-09 实测校正）:
  //  - CreatePoint: Positioning="DeltaXAndDeltaY", 每点相对前一点增量（首点相对原点）
  //    FromPoint 引用前一点名; PointCodes 子元素 List
  //  - CreateLink: StartPoint/EndPoint/LinkNumber 属性（不是 Point1/Point2/LinkType）
  //    + LinkCodes 子元素; 真实模板 PermeablePavement 验证
  //  - CreateShape: Links="L1,L2,..." 属性 + ShapeNumber + ComponentNames/ShapeCodes
  //  - Flowchart 尾部需 x:Reference 注册所有 FlowStep
  //  - 无参数部件（固定几何）: x:Members 只需 Geometry/SubassemblyErrorCenter/
  //    SubassemblyRunMode/Side
  // -------------------------------------------------------------------------
  private static string PointsToSacXaml(string subassemblyName, JsonArray pointsNode, JsonArray linksNode, JsonArray shapesNode, bool autoLinkCodes, string side, out List<string> autoCodedLinkCodes)
  {
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    string Fmt(double v) => v.ToString("0.######", inv);
    string XmlEsc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    // 1) 解析点（保留序号供 link 引用）
    var ptOffset = new List<double>();
    var ptElev = new List<double>();
    var ptCodes = new List<string?>();
    foreach (var pn in pointsNode)
    {
      if (pn is not JsonObject po) continue;
      ptOffset.Add(PluginRuntime.GetRequiredDoubleFromNode(po["offset"], "points[].offset"));
      ptElev.Add(PluginRuntime.GetRequiredDoubleFromNode(po["elevation"], "points[].elevation"));
      ptCodes.Add(PluginRuntime.GetOptionalString(po, "code"));
    }
    if (ptOffset.Count < 2)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "At least 2 valid points are required.");

    // 2) 解析 links（引用点索引 0-based）
    var links = new List<(int A, int B, string? Code)>();
    foreach (var ln in linksNode)
    {
      if (ln is not JsonObject lo) continue;
      var idxArr = lo["pointIndices"] as JsonArray
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "links[].pointIndices is required.");
      if (idxArr.Count < 2) continue;
      var a = PluginRuntime.GetRequiredIntFromNode(idxArr[0], "links[].pointIndices[0]");
      var b = PluginRuntime.GetRequiredIntFromNode(idxArr[1], "links[].pointIndices[1]");
      if (a < 0 || a >= ptOffset.Count || b < 0 || b >= ptOffset.Count)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"links[].pointIndices {a}/{b} out of range (0..{ptOffset.Count - 1}).");
      links.Add((a, b, PluginRuntime.GetOptionalString(lo, "code")));
    }

    // 3) 解析 shapes（引用 link 索引 0-based）
    var shapes = new List<(List<int> Idx, string? Code)>();
    foreach (var sn in shapesNode)
    {
      if (sn is not JsonObject so) continue;
      var idxArr = so["linkIndices"] as JsonArray
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "shapes[].linkIndices is required.");
      var ids = new List<int>();
      foreach (var n in idxArr)
      {
        var idx = PluginRuntime.GetRequiredIntFromNode(n, "shapes[].linkIndices[]");
        if (idx < 0 || idx >= links.Count)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"shapes[].linkIndices index {idx} out of range (0..{links.Count - 1}).");
        ids.Add(idx);
      }
      if (ids.Count > 0)
      {
        // 2026-11-16 P1: closed-ring check —— C3D 的 CreateShape.Links 必须首尾相接，
        //   linkIndices 顺序错时造型被**静默丢弃**（实测第一版 5 个造型只出 3 个，零报错）。
        //   这里在编译前静态校验环闭合，不合法直接拒绝。
        var shapeCodeLabel = PluginRuntime.GetOptionalString(so, "code") ?? ("shapes[" + shapes.Count + "]");
        if (ids.Count < 3)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Shape '{shapeCodeLabel}' has only {ids.Count} link(s); a closed shape needs at least 3.");
        }
        var ringStart = links[ids[0]].Item1;
        var cursor = links[ids[0]].Item2;
        for (var k = 1; k < ids.Count; k++)
        {
          var la = links[ids[k]].Item1;
          var lb = links[ids[k]].Item2;
          if (la == cursor) { cursor = lb; }
          else if (lb == cursor) { cursor = la; }
          else
          {
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"Shape '{shapeCodeLabel}' is not a closed ring: link #{ids[k]} ({la}->{lb}) does not connect to the chain end (point {cursor}). " +
              "Order linkIndices so each link starts where the previous one ends.");
          }
        }
        if (cursor != ringStart)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Shape '{shapeCodeLabel}' is not closed: the chain ends at point {cursor} but started at {ringStart}.");
        }
        shapes.Add((ids, PluginRuntime.GetOptionalString(so, "code")));
      }
    }

    // 3.5) 链接码补齐（2026-09-11）：廊道曲面由链接码生成，链接无码 → 曲面收集为空。
    //      规则：用所属形状的码；仍无 → Link{n}。autoLinkCodes:false 可关闭。
    autoCodedLinkCodes = new List<string>();
    if (autoLinkCodes)
    {
      for (int i = 0; i < links.Count; i++)
      {
        if (!string.IsNullOrWhiteSpace(links[i].Code)) continue;
        string? shapeCode = null;
        foreach (var s in shapes)
        {
          if (!string.IsNullOrWhiteSpace(s.Code) && s.Idx.Contains(i)) { shapeCode = s.Code; break; }
        }
        var newCode = string.IsNullOrWhiteSpace(shapeCode) ? ("Link" + (i + 1)) : shapeCode!;
        var l = links[i];
        l.Code = newCode;
        links[i] = l;
        autoCodedLinkCodes.Add(newCode);
      }
    }

    var sb = new System.Text.StringBuilder();
    int activityId = 1;

    string CodesList(string? code, string owner, string elementName)
    {
      var codes = string.IsNullOrWhiteSpace(code) ? new List<string>() : code.Split(',').Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
      if (codes.Count == 0) return $"<asa1:{owner}.{elementName} />";
      var items = string.Join("\n", codes.Select(c => $"      <InArgument x:TypeArguments=\"x:String\">{XmlEsc(c)}</InArgument>"));
      return $"<asa1:{owner}.{elementName}>\n      <scg:List x:TypeArguments=\"InArgument(x:String)\" Capacity=\"{codes.Count}\">\n{items}\n      </scg:List>\n    </asa1:{owner}.{elementName}>";
    }

    // 每个活动生成 FlowStep 内 XML（嵌套链由最后统一组装）
    var stepXmls = new List<string>();

    // 4) CreatePoint 活动
    double prevX = 0, prevY = 0;
    for (int i = 0; i < ptOffset.Count; i++)
    {
      double dx = i == 0 ? ptOffset[i] : ptOffset[i] - prevX;
      double dy = i == 0 ? ptElev[i] : ptElev[i] - prevY;
      prevX = ptOffset[i]; prevY = ptElev[i];
      var fromPoint = i == 0 ? "{x:Null}" : $"P{i}";
      var inner = $"<asa1:CreatePoint AutoLinkCodes=\"{{x:Null}}\" AutoLinkGeometryName=\"{{x:Null}}\" FromPoint=\"{fromPoint}\" ActivityId=\"{activityId++}\" ApplyAOR=\"False\" AutoLink=\"False\" DisplayName=\"P{i + 1}\" Geometry=\"[Geometry]\" PointNumber=\"P{i + 1}\" Positioning=\"DeltaXAndDeltaY\" ShowErrors=\"True\" Side=\"[Side]\" SubassemblyErrorCenter=\"[SubassemblyErrorCenter]\" SubassemblyRunMode=\"[SubassemblyRunMode]\">\n" +
        $"  <asa1:CreatePoint.Arguments>\n    <InArgument x:TypeArguments=\"x:Double\" x:Key=\"DeltaX1\">{Fmt(dx)}</InArgument>\n    <InArgument x:TypeArguments=\"x:Double\" x:Key=\"DeltaY1\">{Fmt(dy)}</InArgument>\n  </asa1:CreatePoint.Arguments>\n" +
        (string.IsNullOrWhiteSpace(ptCodes[i]) ? "" : CodesList(ptCodes[i], "CreatePoint", "PointCodes") + "\n") +
        $"</asa1:CreatePoint>";
      stepXmls.Add(inner);
    }

    // 5) CreateLink 活动
    for (int i = 0; i < links.Count; i++)
    {
      var l = links[i];
      var linkName = $"L{i + 1}";
      var codes = string.IsNullOrWhiteSpace(l.Code) ? "" : CodesList(l.Code, "CreateLink", "LinkCodes") + "\n";
      var inner = $"<asa1:CreateLink ActivityId=\"{activityId++}\" ApplyAOR=\"False\" DisplayName=\"{linkName}\" EndPoint=\"P{l.B + 1}\" Geometry=\"[Geometry]\" IsEnabled=\"True\" LinkNumber=\"{linkName}\" ShowErrors=\"True\" StartPoint=\"P{l.A + 1}\" SubassemblyErrorCenter=\"[SubassemblyErrorCenter]\" SubassemblyRunMode=\"[SubassemblyRunMode]\">\n" +
        codes +
        $"</asa1:CreateLink>";
      stepXmls.Add(inner);
    }

    // 6) CreateShape 活动
    for (int i = 0; i < shapes.Count; i++)
    {
      var s = shapes[i];
      var linkNames = s.Idx.Select(idx => $"L{idx + 1}").ToList();
      var components = string.Join("\n", linkNames.Select(n => $"      <x:String>{n}</x:String>"));
      var codes = string.IsNullOrWhiteSpace(s.Code) ? "Body" : s.Code;
      var inner = $"<asa1:CreateShape ActivityId=\"{activityId++}\" DisplayName=\"S{i + 1}\" Geometry=\"[Geometry]\" Links=\"{string.Join(",", linkNames)}\" ShapeNumber=\"S{i + 1}\" ShowErrors=\"True\" SubassemblyErrorCenter=\"[SubassemblyErrorCenter]\" SubassemblyRunMode=\"[SubassemblyRunMode]\">\n" +
        $"  <asa1:CreateShape.ComponentNames>\n{components}\n  </asa1:CreateShape.ComponentNames>\n" +
        $"  <asa1:CreateShape.ShapeCodes>\n    <scg:List x:TypeArguments=\"InArgument(x:String)\" Capacity=\"1\">\n      <InArgument x:TypeArguments=\"x:String\">{XmlEsc(codes)}</InArgument>\n    </scg:List>\n  </asa1:CreateShape.ShapeCodes>\n" +
        $"</asa1:CreateShape>";
      stepXmls.Add(inner);
    }

    // 7) 组装 FlowStep 嵌套链（从后往前包 Next）
    string flowXml = "";
    for (int i = stepXmls.Count - 1; i >= 0; i--)
    {
      var refName = $"__ReferenceID{i}";
      flowXml = i == stepXmls.Count - 1
        ? $"<FlowStep x:Name=\"{refName}\">\n{stepXmls[i]}\n</FlowStep>"
        : $"<FlowStep x:Name=\"{refName}\">\n{stepXmls[i]}\n<FlowStep.Next>\n{flowXml}\n</FlowStep.Next>\n</FlowStep>";
    }
    var refsXml = string.Join("\n", stepXmls.Select((_, i) => $"    <x:Reference>__ReferenceID{i}</x:Reference>"));

    sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
    var sideIndex = string.Equals(side, "Left", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    var sideName = sideIndex == 1 ? "Left" : "Right";
    sb.Append("<Activity mc:Ignorable=\"sads sap\" x:Class=\"Subassembly\" this:Subassembly.Side=\"[new EnumType(" + sideIndex + ", &quot;" + sideName + "&quot;, &quot;Side&quot;)]\"\n");
    sb.Append(" xmlns=\"http://schemas.microsoft.com/netfx/2009/xaml/activities\"\n");
    sb.Append(" xmlns:asa=\"clr-namespace:Autodesk.SubassemblyComposer.API;assembly=Subassembly.API\"\n");
    sb.Append(" xmlns:asa1=\"clr-namespace:Autodesk.SubassemblyComposer.ActivityLibrary;assembly=Subassembly.ActivityLibrary\"\n");
    sb.Append(" xmlns:asw=\"clr-namespace:Autodesk.SubassemblyComposer.WorkflowEngine;assembly=Subassembly.WorkflowEngine\"\n");
    sb.Append(" xmlns:av=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"\n");
    sb.Append(" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"\n");
    sb.Append(" xmlns:mva=\"clr-namespace:Microsoft.VisualBasic.Activities;assembly=System.Activities\"\n");
    sb.Append(" xmlns:s=\"clr-namespace:System;assembly=mscorlib\"\n");
    sb.Append(" xmlns:sa=\"clr-namespace:System.Activities;assembly=System.Activities\"\n");
    sb.Append(" xmlns:sads=\"http://schemas.microsoft.com/netfx/2010/xaml/activities/debugger\"\n");
    sb.Append(" xmlns:sap=\"http://schemas.microsoft.com/netfx/2009/xaml/activities/presentation\"\n");
    sb.Append(" xmlns:scg=\"clr-namespace:System.Collections.Generic;assembly=mscorlib\"\n");
    sb.Append(" xmlns:this=\"clr-namespace:\"\n");
    sb.Append(" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n");
    sb.Append("  <x:Members>\n");
    sb.Append("    <x:Property Name=\"Geometry\" Type=\"InOutArgument(asw:Geometry)\" />\n");
    sb.Append("    <x:Property Name=\"SubassemblyErrorCenter\" Type=\"InOutArgument(asw:SubassemblyErrorCenter)\" />\n");
    sb.Append("    <x:Property Name=\"SubassemblyRunMode\" Type=\"InOutArgument(asw:SubassemblyRunMode)\" />\n");
    sb.Append("    <x:Property Name=\"Side\" Type=\"InArgument(asw:EnumType)\">\n");
    sb.Append("      <x:Property.Attributes>\n        <asw:EnabledFlag2Attribute EnabledFlag=\"True\" />\n      </x:Property.Attributes>\n    </x:Property>\n");
    sb.Append("  </x:Members>\n");
    sb.Append("  <sap:VirtualizedContainerService.HintSize>600,420</sap:VirtualizedContainerService.HintSize>\n");
    sb.Append("  <mva:VisualBasic.Settings>Assembly references and imported namespaces serialized as XML namespaces</mva:VisualBasic.Settings>\n");
    sb.Append("  <Flowchart mva:VisualBasic.Settings=\"Assembly references and imported namespaces serialized as XML namespaces\">\n");
    sb.Append("    <Flowchart.Variables>\n");
    sb.Append("      <Variable x:TypeArguments=\"asw:EnumType\" Default=\"[new EnumType(1, &quot;Left&quot;)]\" Modifiers=\"ReadOnly\" Name=\"Left\" />\n");
    sb.Append("      <Variable x:TypeArguments=\"asw:EnumType\" Default=\"[new EnumType(0, &quot;Right&quot;)]\" Modifiers=\"ReadOnly\" Name=\"Right\" />\n");
    sb.Append("    </Flowchart.Variables>\n");
    sb.Append("    <Flowchart.StartNode>\n");
    sb.Append(flowXml);
    sb.Append("\n    </Flowchart.StartNode>\n");
    sb.Append(refsXml);
    sb.Append("\n  </Flowchart>\n</Activity>\n");
    return sb.ToString();
  }

  // -------------------------------------------------------------------------
  // PackSacPkt: 打包 SAC .pkt（从 buildSACSubassembly 提取的公共逻辑）
  // 最小可导入组合 = xaml + atc + cfg + emd + pvd（png 可选，无 dll——C3D 导入时实时编译）
  // -------------------------------------------------------------------------
  private static string PackSacPkt(string subassemblyName, string xamlContent, string categoryName, string description)
  {
    var guid = Guid.NewGuid().ToString("N");
    var workDir = Path.Combine(Path.GetTempPath(), "hank_sac", guid);
    Directory.CreateDirectory(workDir);
    try
    {
      var xamlFile = Path.Combine(workDir, guid + ".xaml");
      File.WriteAllText(xamlFile, xamlContent, new System.Text.UTF8Encoding(false));

      var cfgFile = Path.Combine(workDir, guid + ".cfg");
      File.WriteAllText(cfgFile,
        "<?xml version=\"1.0\"?>\n" +
        "<Configuration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <CreatedWith>\n    <ProductName>Autodesk Subassembly Composer</ProductName>\n    <Version>ForMatterhorn</Version>\n    <VersionNumber>12.0.842.0</VersionNumber>\n  </CreatedWith>\n" +
        "</Configuration>\n", new System.Text.UTF8Encoding(false));

      var atcFile = Path.Combine(workDir, guid + ".atc");
      var atcContent =
        "<?xml version=\"1.0\"?>\n" +
        "<Category xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <ItemID idValue=\"{63282f13-63e3-4f65-a83e-514e21ecb030}\" />\n" +
        "  <Properties><ItemName>" + categoryName + "</ItemName><Images><Image cx=\"93\" cy=\"123\" /></Images></Properties>\n" +
        "  <CustomData /><Source /><Palettes /><Packages />\n" +
        "  <Tools>\n" +
        "    <Tool Name=\"" + subassemblyName + "\">\n" +
        "      <ItemID idValue=\"{" + Guid.NewGuid().ToString("D") + "}\" />\n" +
        "      <Properties><ItemName>" + subassemblyName + "</ItemName><Images><Image cx=\"64\" cy=\"64\" /></Images>" +
        "<Description>" + description + "</Description><Help><HelpFile /><HelpCommand /><HelpData /></Help></Properties>\n" +
        "      <Source /><StockToolRef idValue=\"{7F55AAC0-0256-48D7-BFA5-914702663FDE}\" />\n" +
        "      <Data>\n" +
        "        <AeccDbSubassembly>\n" +
        "          <GeometryGenerateMode>UseDotNet</GeometryGenerateMode>\n" +
        "          <DotNetClass Assembly=\"" + guid + ".dll\">Subassembly." + subassemblyName + "</DotNetClass>\n" +
        "          <Params><Side DataType=\"long\" TypeInfo=\"16\" DisplayName=\"Side\" Description=\"Side\">0<Enum><Left DisplayName=\"Left\">1</Left><Right DisplayName=\"Right\">0</Right></Enum></Side></Params>\n" +
        "        </AeccDbSubassembly>\n" +
        "        <Units>m</Units>\n" +
        "      </Data>\n" +
        "    </Tool>\n" +
        "  </Tools>\n" +
        "  <StockTools />\n" +
        "</Category>\n";
      File.WriteAllText(atcFile, atcContent, new System.Text.UTF8Encoding(false));

      var emdFile = Path.Combine(workDir, guid + ".emd");
      File.WriteAllText(emdFile,
        "<?xml version=\"1.0\"?>\n" +
        "<EnumData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <EnumDatas><Groups /></EnumDatas>\n  <DefinedVariables />\n" +
        "</EnumData>\n", new System.Text.UTF8Encoding(false));

      var pvdFile = Path.Combine(workDir, guid + ".pvd");
      File.WriteAllText(pvdFile,
        "<?xml version=\"1.0\"?>\n" +
        "<PreviewData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <Superelevation><CrossSlopes /></Superelevation>\n  <Cant><CantParams /></Cant>\n" +
        "</PreviewData>\n", new System.Text.UTF8Encoding(false));

      var pktPath = Path.Combine(workDir, subassemblyName + ".pkt");
      PktFileAccess.CreatePktFile(new PktStructure
      {
        Guid = guid,
        XamlFile = xamlFile,
        AtcFile = atcFile,
        CfgFile = cfgFile,
        EnumDataFile = emdFile,
        PreviewDataFile = pvdFile,
        WorkingFolder = workDir,
      }, pktPath);
      return pktPath;
    }
    catch
    {
      try { Directory.Delete(workDir, true); } catch {
        /* best-effort: temp work dir cleanup on the failure path */
      }
      throw;
    }
  }

  public static Task<object?> GetAssemblyAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, name, OpenMode.ForRead);
      var usedByCorridors = new List<string>();

      foreach (ObjectId corridorId in civilDoc.CorridorCollection)
      {
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
        foreach (Baseline baseline in corridor.Baselines)
        {
          foreach (BaselineRegion region in baseline.BaselineRegions)
          {
            if (region.AssemblyId == assembly.ObjectId && !usedByCorridors.Contains(corridor.Name))
              usedByCorridors.Add(corridor.Name);
          }
        }
      }

      return new Dictionary<string, object?>
      {
        ["name"] = assembly.Name,
        ["handle"] = CivilObjectUtils.GetHandle(assembly),
        ["subassemblyCount"] = GetSubassemblyIds(assembly).Count,
        ["style"] = GetStyleName(assembly, transaction),
        ["type"] = assembly.Type.ToString(),
        ["subassemblies"] = GetSubassemblies(assembly, transaction),
        ["usedByCorridors"] = usedByCorridors,
      };
    });
  }

  public static Task<object?> CreateAssemblyAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var insertX = PluginRuntime.GetRequiredDouble(parameters, "insertX");
    var insertY = PluginRuntime.GetRequiredDouble(parameters, "insertY");
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? string.Empty;
    var assemblyTypeText = PluginRuntime.GetRequiredString(parameters, "assemblyType");
    if (!Enum.TryParse<AssemblyType>(assemblyTypeText, ignoreCase: true, out var assemblyType))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"Invalid assemblyType '{assemblyTypeText}'. Use {string.Join(", ", Enum.GetNames<AssemblyType>())}.");
    }

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // 2026-11-16 P6: 重名必须报 CONFLICT。以前直接把重名抛给 C3D，得到的是
      //   "INTERNAL_ERROR: ArgumentException: An Assembly with assemblyName is existing" ——
      //   调用方分不清是自己参数错还是插件坏了，也不知道该不该改名重试。
      foreach (ObjectId existingId in civilDoc.AssemblyCollection)
      {
        var existing = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, existingId, OpenMode.ForRead);
        if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
            $"Assembly '{name}' already exists. Use another name, or delete the existing assembly first.");
        }
      }

      var assemblyId = civilDoc.AssemblyCollection.Add(name, assemblyType, new Point3d(insertX, insertY, 0));
      var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, assemblyId, OpenMode.ForWrite);
      assembly.Description = description;

      return new Dictionary<string, object?>
      {
        ["name"] = assembly.Name,
        ["handle"] = CivilObjectUtils.GetHandle(assembly),
        ["insertX"] = insertX,
        ["insertY"] = insertY,
        ["assemblyType"] = assembly.Type.ToString(),
        ["created"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      Assembly? actual = null;
      try { actual = FindAssemblyByName(civilDoc, vtx, name, OpenMode.ForRead); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (actual == null) return MutationEvidence.Mark(dict, false, "assembly '" + name + "' not found after commit");
      var descOk = string.IsNullOrEmpty(description) || string.Equals(actual.Description ?? string.Empty, description, StringComparison.Ordinal);
      var ok = string.Equals(actual.Name, name, StringComparison.OrdinalIgnoreCase) && descOk;
      return MutationEvidence.Mark(dict, ok, ok ? null : "read-back name='" + actual.Name + "' description='" + actual.Description + "'",
        new Dictionary<string, object?> { ["actualName"] = actual.Name, ["actualDescription"] = actual.Description });
    });
  }

  public static Task<object?> CreateSubassemblyAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyType = PluginRuntime.GetRequiredString(parameters, "subassemblyType");
    // 2026-08-16: ImportStockSubassembly 需要带 "Subassembly." 前缀的类名（ATC DotNetClass 格式）；
    // 兼容不带前缀的输入（AI 可能从目录或记忆拿名字）
    if (!subassemblyType.StartsWith("Subassembly.", StringComparison.OrdinalIgnoreCase))
    {
      subassemblyType = "Subassembly." + subassemblyType;
    }
    var side = PluginRuntime.GetRequiredString(parameters, "side");
    if (!new[] { "Left", "Right", "Both" }.Contains(side, StringComparer.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "side must be Left, Right, or Both.");

    // 2026-09-03: 链条式挂载——跟随道路边线（点代码 hook）
    //   hookToSubassembly: 父部件名称（本部件将挂在父部件上）
    //   hookToPointCode: 父部件上的点代码（如 ETW），按代码自动定位挂点；
    //                    缺省时 hook 父部件第一个点（通常=附着点）
    var hookToSubassembly = PluginRuntime.GetOptionalString(parameters, "hookToSubassembly");
    var hookToPointCode = PluginRuntime.GetOptionalString(parameters, "hookToPointCode");

    var subParams = ReadParameters(parameters?["parameters"] as JsonObject);
    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
      // 预解析 hook 父部件（同一装配内，按名称找）
      ObjectId hookParentId = ObjectId.Null;
      int hookPointIndex = -1;
      if (!string.IsNullOrWhiteSpace(hookToSubassembly))
      {
        foreach (var id in GetSubassemblyIds(assembly))
        {
          var cand = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead);
          var candName = CivilObjectUtils.GetName(cand);
          if (string.Equals(candName, hookToSubassembly, StringComparison.OrdinalIgnoreCase) ||
              candName != null && candName.EndsWith(hookToSubassembly, StringComparison.OrdinalIgnoreCase))
          {
            hookParentId = id;
            break;
          }
        }
        if (hookParentId.IsNull)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"hookToSubassembly '{hookToSubassembly}' was not found in assembly '{assemblyName}'.");
        }
        // 找父部件上带指定点代码的点索引（需要 ForWrite 打开——只读模式 Points 集合为空）
        // CodeCollection.Item 是 String，直接用 InvokeMethod 取值即可
        var parent = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, hookParentId, OpenMode.ForWrite);
        var points = CivilObjectUtils.GetPropertyValue<object>(parent, "Points");
        var availableCodes = new List<string>();
        if (points != null)
        {
          var count = Civil3DCompatibility.GetPropertyValue<int?>(points, "Count") ?? 0;
          for (var i = 0; i < count; i++)
          {
            var pt = CivilObjectUtils.InvokeMethod(points, "Item", i);
            if (pt == null) continue;
            var codes = CivilObjectUtils.GetPropertyValue<object>(pt, "Codes");
            if (codes == null) continue;
            var codeCount = Civil3DCompatibility.GetPropertyValue<int?>(codes, "Count") ?? 0;
            var codeMatch = false;
            for (var j = 0; j < codeCount; j++)
            {
              var codeStr = CivilObjectUtils.InvokeMethod(codes, "Item", j)?.ToString() ?? string.Empty;
              if (!string.IsNullOrWhiteSpace(codeStr) && !availableCodes.Contains(codeStr))
                availableCodes.Add(codeStr);
              if (string.Equals(codeStr, hookToPointCode, StringComparison.OrdinalIgnoreCase)) { codeMatch = true; break; }
            }
            if (codeMatch) { hookPointIndex = Civil3DCompatibility.GetPropertyValue<int?>(pt, "Index") ?? i; break; }
          }
        }
        if (hookPointIndex < 0 && !string.IsNullOrWhiteSpace(hookToPointCode))
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"Point code '{hookToPointCode}' was not found on subassembly '{hookToSubassembly}'. Available point codes: {(availableCodes.Count > 0 ? string.Join(", ", availableCodes) : "(none)")}");
        }
        if (hookPointIndex < 0) hookPointIndex = 0; // 缺省挂第一个点（附着点）
      }

      var requestedSides = side.Equals("Both", StringComparison.OrdinalIgnoreCase)
        ? new[] { "Left", "Right" }
        : new[] { side };
      var created = new List<Dictionary<string, object?>>();

      foreach (var requestedSide in requestedSides)
      {
        var subassemblyName = $"{subassemblyType}-{requestedSide}-{Guid.NewGuid():N}";
        var subassemblyId = civilDoc.SubassemblyCollection.ImportStockSubassembly(
          subassemblyName,
          subassemblyType,
          assembly.Location);
        assembly.AddSubassembly(subassemblyId);

        var subassembly = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, subassemblyId, OpenMode.ForWrite);
        // 2026-09-03: 链条式 hook——挂到父部件指定点（跟随道路边线，不写死 offset）
        if (!hookParentId.IsNull)
        {
          try
          {
            Civil3DCompatibility.TrySetProperty(subassembly, "SubassemblyHookTo", hookParentId);
            Civil3DCompatibility.TrySetProperty(subassembly, "PointIndexHookTo", hookPointIndex);
          }
          catch (Exception ex)
          {
            PluginLog.Error("Subasm", $"Hook setup failed: {ex.Message}");
          }
        }
        if (!Civil3DCompatibility.TrySetProperty(subassembly, "Side", requestedSide))
        {
          throw new JsonRpcDispatchException(
            "CIVIL3D.API_ERROR",
            $"Stock subassembly '{subassemblyType}' does not expose a writable Side parameter. No implicit side was assumed.");
        }
        try
        {
          ApplySubassemblyParameters(subassembly, subParams);
        }
        catch (Exception ex)
        {
          // 2026-08-16 临时诊断：参数设置失败不应阻断创建，记日志
          PluginLog.Error("Subasm", $"ApplySubassemblyParameters failed: {ex}");
        }

        created.Add(new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(subassembly) ?? subassemblyName,
          ["handle"] = CivilObjectUtils.GetHandle(subassembly),
          ["side"] = requestedSide,
          ["hookTo"] = hookParentId.IsNull ? null : hookToSubassembly,
          ["hookPointIndex"] = hookParentId.IsNull ? (int?)null : hookPointIndex,
        });
      }

      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assemblyName,
        ["subassemblyType"] = subassemblyType,
        ["subassemblies"] = created,
        ["added"] = true,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      Assembly? asm = null;
      try { asm = FindAssemblyByName(civilDoc, vtx, assemblyName, OpenMode.ForRead); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (asm == null) return MutationEvidence.Mark(dict, false, "assembly '" + assemblyName + "' not found after commit");
      var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var id in GetSubassemblyIds(asm))
        live.Add(CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead)));
      var createdList = dict.TryGetValue("subassemblies", out var sv) ? sv as List<Dictionary<string, object?>> : null;
      if (createdList == null || createdList.Count == 0) return MutationEvidence.Mark(dict, false, "result carries no subassemblies to verify");
      var missing = new List<string>();
      foreach (var c in createdList)
      {
        var h = c.TryGetValue("handle", out var hv) ? hv as string : null;
        if (string.IsNullOrEmpty(h) || !live.Contains(h!)) missing.Add(h ?? "(null)");
      }
      var ok = missing.Count == 0;
      return MutationEvidence.Mark(dict, ok, ok ? null : "subassembly handles not attached after commit: " + string.Join(",", missing),
        new Dictionary<string, object?> { ["actualAttached"] = createdList.Count - missing.Count, ["actualRequested"] = createdList.Count });
    });
  }

  // -------------------------------------------------------------------------
  // removeSubassembly（2026-08-18 新增：显式删除子装配）
  // -------------------------------------------------------------------------
  // 25.0.58 反射确认: Assembly / AssemblyGroup 均无 Remove 方法；
  // 官方删除入口 = SubassemblyCollection.Remove(ObjectId) -> bool；
  // 兜底 = Subassembly.Erase()（DBObject 基类）。
  // 背景: editAssembly 的 delete:true 走 Erase()，但方法名不带 remove，
  // AI 按关键词搜清单搜不到 —— 新增显式方法补齐“删除子装配”语义。
  public static Task<object?> RemoveSubassemblyAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName");
    var handle = PluginRuntime.GetOptionalString(parameters, "handle");

    if (string.IsNullOrWhiteSpace(subassemblyName) && string.IsNullOrWhiteSpace(handle))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "removeSubassembly requires 'subassemblyName' or 'handle'.");

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
      var subassemblyIds = GetSubassemblyIds(assembly);

      // 定位目标：handle 精确优先，其次按名称（大小写不敏感）
      ObjectId targetId = ObjectId.Null;
      Dictionary<string, object?>? summary = null;
      foreach (var id in subassemblyIds)
      {
        var candidate = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead);
        var candidateHandle = CivilObjectUtils.GetHandle(candidate);
        var candidateName = CivilObjectUtils.GetName(candidate);
        var match = !string.IsNullOrWhiteSpace(handle)
          ? string.Equals(candidateHandle, handle, StringComparison.OrdinalIgnoreCase)
          : string.Equals(candidateName, subassemblyName, StringComparison.OrdinalIgnoreCase);
        if (!match) continue;
        targetId = id;
        summary = ToSubassemblySummary(candidate);
        break;
      }

      if (targetId.IsNull)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"Subassembly '{subassemblyName ?? handle}' was not found in assembly '{assemblyName}'.");

      // 官方入口：SubassemblyCollection.Remove；失败则兜底 Erase()
      var removedFromCollection = false;
      try
      {
        removedFromCollection = civilDoc.SubassemblyCollection.Remove(targetId);
      }
      catch (Exception ex)
      {
        PluginLog.Debug("Subasm", $"SubassemblyCollection.Remove failed: {ex.Message}");
      }
      if (!removedFromCollection)
      {
        var target = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, targetId, OpenMode.ForWrite);
        target.Erase();
      }

      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assemblyName,
        ["subassemblyName"] = summary?["name"],
        ["handle"] = summary?["handle"],
        ["deleted"] = true,
        ["removedFromCollection"] = removedFromCollection,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      var removedHandle = dict.TryGetValue("handle", out var hv) ? hv as string : null;
      var gone = MutationEvidence.IsGone(database, vtx, removedHandle);
      var stillInAssembly = false;
      try
      {
        var asm = FindAssemblyByName(civilDoc, vtx, assemblyName, OpenMode.ForRead);
        foreach (var id in GetSubassemblyIds(asm))
        {
          var cand = CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead);
          if (string.Equals(CivilObjectUtils.GetHandle(cand), removedHandle, StringComparison.OrdinalIgnoreCase)) { stillInAssembly = true; break; }
        }
      }
      catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      var ok = gone && !stillInAssembly;
      return MutationEvidence.Mark(dict, ok, ok ? null : "handle '" + removedHandle + "' resolves=" + !gone + " stillInAssembly=" + stillInAssembly,
        new Dictionary<string, object?> { ["actualGone"] = gone, ["actualStillInAssembly"] = stillInAssembly });
    });
  }

  public static Task<object?> EditAssemblyAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName");
    var deleteSubassembly = PluginRuntime.GetOptionalBool(parameters, "delete") ?? false;
    var editParameters = ReadParameters(parameters?["parameters"] as JsonObject);

    return CivilExecution.WriteVerifiedAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var openMode = deleteSubassembly || editParameters.Count > 0 ? OpenMode.ForWrite : OpenMode.ForRead;
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, openMode);
      var subassemblyIds = GetSubassemblyIds(assembly);

      if (string.IsNullOrWhiteSpace(subassemblyName))
      {
        var subassemblies = subassemblyIds
          .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead))
          .Select(ToSubassemblySummary)
          .ToList();
        return new Dictionary<string, object?>
        {
          ["assemblyName"] = assemblyName,
          ["subassemblyCount"] = subassemblies.Count,
          ["subassemblies"] = subassemblies,
        };
      }

      var targetId = subassemblyIds.FirstOrDefault(id =>
      {
        var candidate = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead);
        return string.Equals(CivilObjectUtils.GetName(candidate), subassemblyName, StringComparison.OrdinalIgnoreCase);
      });
      if (targetId.IsNull)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Subassembly '{subassemblyName}' not found in assembly '{assemblyName}'.");

      var target = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, targetId, OpenMode.ForWrite);
      if (deleteSubassembly)
      {
        target.Erase();
        return new Dictionary<string, object?>
        {
          ["assemblyName"] = assemblyName,
          ["subassemblyName"] = subassemblyName,
          ["deleted"] = true,
        };
      }

      var updated = ApplySubassemblyParameters(target, editParameters);
      if (editParameters.Count > 0 && updated.Count != editParameters.Count)
      {
        var missing = editParameters.Keys.Except(updated, StringComparer.OrdinalIgnoreCase);
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_INPUT",
          $"Subassembly parameters were not writable: {string.Join(", ", missing)}. The transaction was not committed.");
      }

      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assemblyName,
        ["subassemblyName"] = subassemblyName,
        ["updatedParameters"] = updated,
        ["updated"] = updated.Count > 0,
      };
    }, (database, vtx, raw) =>
    {
      if (raw is not Dictionary<string, object?> dict) return raw;
      var civilDoc = CivilSupport.RequireDocument();
      Assembly? asm = null;
      try { asm = FindAssemblyByName(civilDoc, vtx, assemblyName, OpenMode.ForRead); } catch { /* read-back probe: object may be absent after commit; reported via verified:false */ }
      if (asm == null) return MutationEvidence.Mark(dict, false, "assembly '" + assemblyName + "' not found after commit");

      if (dict.ContainsKey("deleted"))
      {
        var stillFound = false;
        foreach (var id in GetSubassemblyIds(asm))
        {
          var cand = CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead);
          if (string.Equals(CivilObjectUtils.GetName(cand), subassemblyName, StringComparison.OrdinalIgnoreCase)) { stillFound = true; break; }
        }
        var okDel = !stillFound;
        return MutationEvidence.Mark(dict, okDel, okDel ? null : "subassembly '" + subassemblyName + "' still present after delete",
          new Dictionary<string, object?> { ["actualSubassemblyFound"] = stillFound });
      }

      if (dict.ContainsKey("subassemblyCount"))
      {
        var declared = dict["subassemblyCount"] is int ci ? ci : -1;
        var actualCount = GetSubassemblyIds(asm).Count;
        var okCnt = declared == actualCount;
        return MutationEvidence.Mark(dict, okCnt, okCnt ? null : "subassemblyCount declared " + declared + ", actual " + actualCount,
          new Dictionary<string, object?> { ["actualSubassemblyCount"] = actualCount });
      }

      AcDbObject? target = null;
      foreach (var id in GetSubassemblyIds(asm))
      {
        var cand = CivilObjectUtils.GetRequiredObject<AcDbObject>(vtx, id, OpenMode.ForRead);
        if (string.Equals(CivilObjectUtils.GetName(cand), subassemblyName, StringComparison.OrdinalIgnoreCase)) { target = cand; break; }
      }
      if (target == null) return MutationEvidence.Mark(dict, false, "subassembly '" + subassemblyName + "' not found after commit");
      var summary = ToSubassemblySummary(target);
      var actualParams = summary.TryGetValue("parameters", out var pv) ? pv as Dictionary<string, object?> : null;
      bool TryNum(object? o, out double d)
      {
        d = 0;
        if (o is bool || o == null) return false;
        try { d = Convert.ToDouble(o, System.Globalization.CultureInfo.InvariantCulture); return true; } catch { return false; }
      }
      var mismatched = new List<string>();
      foreach (var kv in editParameters)
      {
        object? actualVal = null;
        actualParams?.TryGetValue(kv.Key, out actualVal);
        var same = false;
        if (actualVal != null)
        {
          if (TryNum(kv.Value, out var w) && TryNum(actualVal, out var a)) same = Math.Abs(w - a) <= 1e-6;
          else same = string.Equals(kv.Value?.ToString(), actualVal.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        if (!same) mismatched.Add(kv.Key);
      }
      var okUpd = mismatched.Count == 0;
      return MutationEvidence.Mark(dict, okUpd, okUpd ? null : "parameters did not round-trip: " + string.Join(",", mismatched),
        new Dictionary<string, object?> { ["actualParameters"] = actualParams });
    });
  }

  private static Dictionary<string, object?> ReadParameters(JsonObject? values)
  {
    var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    if (values == null) return result;
    foreach (var pair in values)
    {
      // 2026-08-16: JsonValue.GetValue<object>() 会抛 InvalidOperationException——
      // 用 JsonNodeToString 安全取字符串再按类型还原
      var raw = pair.Value;
      if (raw is System.Text.Json.Nodes.JsonValue jv)
      {
        if (jv.TryGetValue<double>(out var d)) result[pair.Key] = d;
        else if (jv.TryGetValue<bool>(out var b)) result[pair.Key] = b;
        else if (jv.TryGetValue<long>(out var l)) result[pair.Key] = l;
        else if (jv.TryGetValue<int>(out var i)) result[pair.Key] = i;
        else result[pair.Key] = PluginRuntime.JsonNodeToString(raw);
      }
      else
      {
        result[pair.Key] = PluginRuntime.JsonNodeToString(raw);
      }
    }
    return result;
  }

  private static Assembly FindAssemblyByName(
    CivilDocument civilDocument,
    Transaction transaction,
    string name,
    OpenMode openMode)
  {
    var names = new List<string?>();
    foreach (ObjectId id in civilDocument.AssemblyCollection)
    {
      var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, id, openMode);
      names.Add(assembly.Name);
      if (string.Equals(assembly.Name, name, StringComparison.OrdinalIgnoreCase))
        return assembly;
    }
    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", CivilObjectUtils.NotFoundHint("Assembly", name, names));
  }

  private static List<ObjectId> GetSubassemblyIds(Assembly assembly)
  {
    return assembly.Groups
      .SelectMany(group => group.GetSubassemblyIds().Cast<ObjectId>())
      .Where(id => !id.IsNull)
      .Distinct()
      .ToList();
  }

  private static List<string> ApplySubassemblyParameters(AcDbObject subassembly, IReadOnlyDictionary<string, object?> parameters)
  {
    var updated = new List<string>();

    // 2026-08-16: 真实参数入口 = Subassembly.ParamsDouble/ParamsLong/ParamsBool/ParamsString 集合
    // （反射 TrySetProperty 设的是 CLR 元数据属性，Width/Slope/Thickness 等几何参数是哑的——静默失败）
    var paramCollections = new[]
    {
      (Collection: CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsDouble"), Kind: "double"),
      (Collection: CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsLong"), Kind: "long"),
      (Collection: CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsBool"), Kind: "bool"),
      (Collection: CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsString"), Kind: "string"),
    };

    foreach (var pair in parameters)
    {
      var set = false;
      foreach (var pc in paramCollections)
      {
        if (pc.Collection == null) continue;
        // 用索引器取参数对象（Item[string]，GetIndexedPropertyValue 已支持重载精确匹配）
        object? param = null;
        try
        {
          param = Civil3DCompatibility.GetIndexedPropertyValue(pc.Collection, "Item", pair.Key);
        }
        catch
        {
          param = null;
        }
        if (param == null) continue;

        try
        {
          var converted = ConvertParamValue(pair.Value, pc.Kind);
          if (Civil3DCompatibility.TrySetProperty(param, "Value", converted))
          {
            updated.Add(pair.Key);
            set = true;
            break;
          }
          PluginLog.Debug("Subasm", $"Param '{pair.Key}' value set returned false (kind={pc.Kind}, param={param.GetType().Name})");
        }
        catch (Exception ex)
        {
          PluginLog.Debug("Subasm", $"Param '{pair.Key}' set failed (kind={pc.Kind}): {ex.Message}");
        }
      }

      // 兜底：CLR 属性（旧逻辑）
      if (!set)
      {
        if (Civil3DCompatibility.TrySetProperty(subassembly, pair.Key, pair.Value))
          updated.Add(pair.Key);
      }
    }
    return updated;
  }

  private static object? ConvertParamValue(object? value, string kind)
  {
    if (value == null) return null;
    return kind switch
    {
      // 2026-10-15: 用 InvariantCulture，避免逗号小数点区域设置下 "3.5" 抛 FormatException
      "double" => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
      "long" => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
      "bool" => Convert.ToBoolean(value),
      "string" => value.ToString(),
      _ => value,
    };
  }

  private static string? GetStyleName(Assembly assembly, Transaction transaction)
  {
    if (assembly.StyleId.IsNull) return null;
    return CivilObjectUtils.GetName(transaction.GetObject(assembly.StyleId, OpenMode.ForRead));
  }

  private static List<Dictionary<string, object?>> GetSubassemblies(Assembly assembly, Transaction transaction)
  {
    return GetSubassemblyIds(assembly)
      .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead))
      .Select(ToSubassemblySummary)
      .ToList();
  }

  // -------------------------------------------------------------------------
  // setSubassemblyParameter（2026-11-16 P3）：改已导入子部件的参数值
  //   背景：参数化 SAC 部件导入后没有 API 改参数 —— "一套模板覆盖多种沟型"走不通。
  //   真实 API（读路径已在 ToSubassemblySummary 验证）：子部件把参数放在
  //   ParamsDouble / ParamsLong / ParamsBool / ParamsString 四个集合，每项有 Key 与 Value。
  //   写入后一律回读校验：C3D 对不存在的参数名不报错，不校验就等于静默失败。
  // -------------------------------------------------------------------------
  public static Task<object?> SetSubassemblyParameterAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName");
    var valuesNode = PluginRuntime.GetParameter(parameters, "parameters") as JsonObject
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "setSubassemblyParameter requires 'parameters' object, e.g. {\"DitchW\": 1.6, \"DitchNetH\": 1.2}.");
    var requested = new List<KeyValuePair<string, string>>();
    foreach (var kv in valuesNode)
    {
      requested.Add(new KeyValuePair<string, string>(kv.Key, PluginRuntime.JsonNodeToString(kv.Value) ?? string.Empty));
    }
    if (requested.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "setSubassemblyParameter: 'parameters' is empty.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
      var targets = new List<AcDbObject>();
      foreach (var id in GetSubassemblyIds(assembly))
      {
        var sub = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForWrite);
        var nm = CivilObjectUtils.GetName(sub) ?? sub.Handle.ToString();
        if (string.IsNullOrWhiteSpace(subassemblyName) ||
            string.Equals(nm, subassemblyName, StringComparison.OrdinalIgnoreCase))
        {
          targets.Add(sub);
        }
      }
      if (targets.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"Subassembly '{subassemblyName}' was not found in assembly '{assemblyName}'. " +
          "Call getAssembly to list the subassemblies of an assembly.");
      }

      var results = new List<Dictionary<string, object?>>();
      var anyMissing = new List<string>();
      var anyRejected = new List<string>();
      foreach (var sub in targets)
      {
        var applied = new List<Dictionary<string, object?>>();
        foreach (var kv in requested)
        {
          var ok = TryAssignSubassemblyParameter(sub, kv.Key, kv.Value, out var previous, out var appliedValue, out var collection, out var reason);
          // 2026-11-16: 值非法(如 DitchW='abc')也必须报错 —— 只 changed=false 属于静默失败，
          //   调用方会以为改成功了（P1 的清剿对象就是这一类）。
          if (!ok)
          {
            if (collection == null) anyMissing.Add(kv.Key);
            else anyRejected.Add(kv.Key + ": " + (reason ?? "write rejected"));
          }
          applied.Add(new Dictionary<string, object?>
          {
            ["name"] = kv.Key,
            ["requested"] = kv.Value,
            ["previous"] = previous,
            ["applied"] = appliedValue,
            ["collection"] = collection,
            ["changed"] = ok,
            ["reason"] = reason,
          });
        }
        var summary = ToSubassemblySummary(sub);
        results.Add(new Dictionary<string, object?>
        {
          ["name"] = summary["name"],
          ["handle"] = summary["handle"],
          ["applied"] = applied,
          ["parameters"] = summary["parameters"],
        });
      }
      if (anyMissing.Count > 0 || anyRejected.Count > 0)
      {
        var parts = new List<string>();
        if (anyMissing.Count > 0)
          parts.Add("not found: " + string.Join(", ", anyMissing.Distinct()) +
            " (call getAssembly and read subassemblies[].parameters for the exact names)");
        if (anyRejected.Count > 0)
          parts.Add("rejected: " + string.Join("; ", anyRejected.Distinct()));
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "setSubassemblyParameter could not apply every value - " + string.Join(" | ", parts));
      }

      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assembly.Name,
        ["subassemblyCount"] = results.Count,
        ["result"] = results,
        ["note"] = "parameters are the values reported back AFTER the write; compare against the 'applied' list.",
      };
    });
  }

  // 在四个参数集合里找 Key，按集合类型转换后写 Value；失败给出原因（不静默）
  private static bool TryAssignSubassemblyParameter(
    AcDbObject sub, string key, string raw,
    out object? previous, out object? applied, out string? collection, out string? reason)
  {
    previous = null; applied = null; collection = null; reason = null;
    foreach (var collName in new[] { "ParamsDouble", "ParamsLong", "ParamsBool", "ParamsString" })
    {
      var coll = CivilObjectUtils.GetPropertyValue<object>(sub, collName);
      if (coll == null) continue;
      var count = Civil3DCompatibility.GetPropertyValue<int?>(coll, "Count") ?? 0;
      for (var i = 0; i < count; i++)
      {
        object? param;
        try { param = Civil3DCompatibility.GetIndexedPropertyValue(coll, "Item", i); }
        catch { param = null; }
        if (param == null) continue;
        var paramKey = Civil3DCompatibility.GetPropertyValue(param, "Key")?.ToString();
        if (!string.Equals(paramKey, key, StringComparison.OrdinalIgnoreCase)) continue;

        previous = Civil3DCompatibility.GetPropertyValue(param, "Value");
        collection = collName;
        object? converted;
        switch (collName)
        {
          case "ParamsDouble":
            converted = double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : (object?)null;
            break;
          case "ParamsLong":
            converted = int.TryParse(raw, out var n) ? n : (object?)null;
            break;
          case "ParamsBool":
            converted = bool.TryParse(raw, out var b) ? b : (object?)null;
            break;
          default:
            converted = raw;
            break;
        }
        if (converted == null)
        {
          reason = $"'{raw}' is not a valid {collName} value";
          applied = previous;
          return false;
        }
        var ok = Civil3DCompatibility.TrySetProperty(param, "Value", converted);
        applied = ok ? converted : previous;
        if (!ok) reason = "Value is not writable on this parameter type";
        return ok;
      }
    }
    return false;
  }

  private static Dictionary<string, object?> ToSubassemblySummary(AcDbObject subassembly)
  {
    var parameters = new Dictionary<string, object?>();
    // 2026-08-16: 读真实参数（ParamsDouble/ParamsLong/ParamsBool/ParamsString），不是 CLR 元数据
    var collections = new[]
    {
      CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsDouble"),
      CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsLong"),
      CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsBool"),
      CivilObjectUtils.GetPropertyValue<object>(subassembly, "ParamsString"),
    };
    foreach (var coll in collections)
    {
      if (coll == null) continue;
      var count = Civil3DCompatibility.GetPropertyValue<int?>(coll, "Count") ?? 0;
      for (var i = 0; i < count; i++)
      {
        // 用 Item[int] 索引器取参数（GetIndexedPropertyValue 已支持重载精确匹配）
        object? param = null;
        try
        {
          param = Civil3DCompatibility.GetIndexedPropertyValue(coll, "Item", i);
        }
        catch
        {
          param = null;
        }
        if (param == null) continue;
        var key = Civil3DCompatibility.GetPropertyValue(param, "Key")?.ToString()
          ?? Civil3DCompatibility.GetPropertyValue(param, "DisplayName")?.ToString();
        if (string.IsNullOrWhiteSpace(key)) continue;
        parameters[key] = Civil3DCompatibility.GetPropertyValue(param, "Value");
      }
    }

    return new Dictionary<string, object?>
    {
      ["name"] = CivilObjectUtils.GetName(subassembly) ?? subassembly.Handle.ToString(),
      ["handle"] = CivilObjectUtils.GetHandle(subassembly),
      ["type"] = subassembly.GetType().Name,
      ["className"] = subassembly.GetType().Name,
      ["side"] = Civil3DCompatibility.GetPropertyValue(subassembly, "Side")?.ToString()?.ToLowerInvariant() ?? "none",
      ["parameters"] = parameters,
    };
  }

  private static Dictionary<string, object?> ToAssemblySummary(Assembly assembly)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = assembly.Name,
      ["handle"] = CivilObjectUtils.GetHandle(assembly),
      ["subassemblyCount"] = GetSubassemblyIds(assembly).Count,
      ["type"] = assembly.Type.ToString(),
    };
  }

  // -------------------------------------------------------------------------
  // getSubassemblyGeometry (2026-09-03): read subassembly geometry (points/point codes)
  // usage: diagnose freshly created subassemblies. Geometry points only appear once the
  // assembly layout has been generated.
  // 2026-09-08: hook chain resolved to readable parent names; points read with ForWrite
  // open (ForRead returns an empty collection); added side + point Offset/Elevation.
  // -------------------------------------------------------------------------
  public static Task<object?> GetSubassemblyGeometryAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForRead);
      var result = new List<Dictionary<string, object?>>();

      // NOTE: Subassembly.Points is only populated when the subassembly object is
      // opened ForWrite (a ForRead open returns an empty collection). The transaction
      // is not committed here (ReadAsync), so no drawing changes are persisted.
      var subs = GetSubassemblyIds(assembly)
        .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForWrite))
        .ToList();
      var byId = new Dictionary<ObjectId, AcDbObject>();
      foreach (var s in subs) byId[s.ObjectId] = s;

      foreach (var sub in subs)
      {
        var entry = new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(sub) ?? sub.Handle.ToString(),
          ["handle"] = CivilObjectUtils.GetHandle(sub),
          ["side"] = Civil3DCompatibility.GetPropertyValue(sub, "Side")?.ToString()?.ToLowerInvariant() ?? "none",
          ["pointIndexHookTo"] = NormalizeHookIndex(Civil3DCompatibility.GetPropertyValue(sub, "PointIndexHookTo")),
          ["status"] = Civil3DCompatibility.GetPropertyValue(sub, "Status")?.ToString(),
          ["isDynamic"] = Civil3DCompatibility.GetPropertyValue(sub, "IsDynamic")?.ToString(),
          ["generatorMode"] = ReadGeneratorMode(sub),
        };

        // resolve hook target into readable parent name + handle
        var hookRaw = Civil3DCompatibility.GetPropertyValue(sub, "SubassemblyHookTo");
        entry["hookToRaw"] = hookRaw?.ToString();
        AcDbObject? hookTarget = null;
        if (hookRaw is ObjectId hookOid && !hookOid.IsNull)
        {
          byId.TryGetValue(hookOid, out hookTarget);
        }
        entry["hookTo"] = hookTarget == null ? null : CivilObjectUtils.GetName(hookTarget) ?? hookTarget.Handle.ToString();
        entry["hookToHandle"] = hookTarget == null ? null : CivilObjectUtils.GetHandle(hookTarget);

        // read Points + per-point codes (+ Offset/Elevation when available)
        var points = new List<Dictionary<string, object?>>();
        var pointColl = CivilObjectUtils.GetPropertyValue<object>(sub, "Points");
        if (pointColl != null)
        {
          var count = Civil3DCompatibility.GetPropertyValue<int?>(pointColl, "Count") ?? 0;
          for (var i = 0; i < count; i++)
          {
            var pt = CivilObjectUtils.InvokeMethod(pointColl, "Item", i);
            if (pt == null) continue;
            var codes = new List<string?>();
            var codeColl = CivilObjectUtils.GetPropertyValue<object>(pt, "Codes");
            if (codeColl != null)
            {
              var cc = Civil3DCompatibility.GetPropertyValue<int?>(codeColl, "Count") ?? 0;
              for (var j = 0; j < cc; j++)
              {
                var codeVal = CivilObjectUtils.InvokeMethod(codeColl, "Item", j);
                if (codeVal != null) codes.Add(codeVal.ToString());
              }
            }
            var pEntry = new Dictionary<string, object?>
            {
              ["index"] = Civil3DCompatibility.GetPropertyValue<int?>(pt, "Index") ?? i,
              ["codes"] = codes,
            };
            TryAddPointCoord(pt, pEntry, "Offset");
            TryAddPointCoord(pt, pEntry, "Elevation");
            points.Add(pEntry);
          }
        }
        entry["points"] = points;
        entry["pointCount"] = points.Count;

        // read Links (each link has its own Points collection - never probed before)
        var links = new List<Dictionary<string, object?>>();
        var linkColl = CivilObjectUtils.GetPropertyValue<object>(sub, "Links");
        if (linkColl != null)
        {
          var linkCount = Civil3DCompatibility.GetPropertyValue<int?>(linkColl, "Count") ?? 0;
          for (var i = 0; i < linkCount; i++)
          {
            var link = CivilObjectUtils.InvokeMethod(linkColl, "Item", i);
            if (link == null) continue;
            var linkEntry = new Dictionary<string, object?>
            {
              ["index"] = Civil3DCompatibility.GetPropertyValue<int?>(link, "Index") ?? i,
              ["codes"] = ReadCodes(link, "Codes"),
              ["isHidden"] = Civil3DCompatibility.GetPropertyValue(link, "IsHidden")?.ToString(),
            };
            var lpColl = CivilObjectUtils.GetPropertyValue<object>(link, "Points");
            var lps = new List<Dictionary<string, object?>>();
            if (lpColl != null)
            {
              var lpCount = Civil3DCompatibility.GetPropertyValue<int?>(lpColl, "Count") ?? 0;
              for (var j = 0; j < lpCount; j++)
              {
                var lp = CivilObjectUtils.InvokeMethod(lpColl, "Item", j);
                if (lp == null) continue;
                var pe = new Dictionary<string, object?>
                {
                  ["index"] = Civil3DCompatibility.GetPropertyValue<int?>(lp, "Index") ?? j,
                  ["codes"] = ReadCodes(lp, "Codes"),
                };
                TryAddPointCoord(lp, pe, "Offset");
                TryAddPointCoord(lp, pe, "Elevation");
                lps.Add(pe);
              }
            }
            linkEntry["points"] = lps;
            links.Add(linkEntry);
          }
        }
        entry["links"] = links;
        entry["linkCount"] = links.Count;

        // read Shapes (each shape references links)
        var shapes = new List<Dictionary<string, object?>>();
        var shapeColl = CivilObjectUtils.GetPropertyValue<object>(sub, "Shapes");
        if (shapeColl != null)
        {
          var shapeCount = Civil3DCompatibility.GetPropertyValue<int?>(shapeColl, "Count") ?? 0;
          for (var i = 0; i < shapeCount; i++)
          {
            var shape = CivilObjectUtils.InvokeMethod(shapeColl, "Item", i);
            if (shape == null) continue;
            shapes.Add(new Dictionary<string, object?>
            {
              ["index"] = Civil3DCompatibility.GetPropertyValue<int?>(shape, "Index") ?? i,
              ["codes"] = ReadCodes(shape, "Codes"),
              ["linkCount"] = GetLinkCount(shape),
            });
          }
        }
        entry["shapes"] = shapes;
        entry["shapeCount"] = shapes.Count;
        result.Add(entry);
      }
      var payload = new Dictionary<string, object?> { ["subassemblies"] = result, ["count"] = result.Count };
      if (result.Count == 0) payload["emptyReason"] = "assembly '" + assemblyName + "' has no subassembly";
      return payload;
    });
  }

  private static List<string?> ReadCodes(object? owner, string collProp)
  {
    var result = new List<string?>();
    var coll = CivilObjectUtils.GetPropertyValue<object>(owner, collProp);
    if (coll == null) return result;
    var cc = Civil3DCompatibility.GetPropertyValue<int?>(coll, "Count") ?? 0;
    for (var j = 0; j < cc; j++)
    {
      var v = CivilObjectUtils.InvokeMethod(coll, "Item", j);
      if (v != null) result.Add(v.ToString());
    }
    return result;
  }

  private static int GetLinkCount(object? shape)
  {
    var lc = CivilObjectUtils.GetPropertyValue<object>(shape, "Links");
    return lc == null ? 0 : (Civil3DCompatibility.GetPropertyValue<int?>(lc, "Count") ?? 0);
  }

  private static string? ReadGeneratorMode(AcDbObject sub)
  {
    try
    {
      var gen = CivilObjectUtils.GetPropertyValue<object>(sub, "GeometryGenerator");
      if (gen == null) return null;
      return Civil3DCompatibility.GetPropertyValue(gen, "GeometryGenerateMode")?.ToString()
        ?? Civil3DCompatibility.GetPropertyValue(gen, "MacroOrClassName")?.ToString();
    }
    catch
    {
      return null;
    }
  }

  // 2026-09-10: AutoCAD 用 int.MinValue 表示"该子部件没有挂到任何 hook 点"。
  // 之前直接透传，输出 -2147483648 让 AI 看不懂；统一归一化为 null。
  private static object? NormalizeHookIndex(object? raw)
  {
    if (raw == null) return null;
    try
    {
      var i = Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture);
      if (i == int.MinValue || i < -1) return null;
      return i;
    }
    catch { return raw; }
  }

  private static void TryAddPointCoord(object pt, Dictionary<string, object?> pEntry, string prop)
  {
    try
    {
      var v = Civil3DCompatibility.GetPropertyValue(pt, prop);
      if (v != null) pEntry[prop] = v;
    }
    catch
    {
      // property not present on this point type - ignore
    }
  }

  // -------------------------------------------------------------------------
  // verifyAssemblyGeometry (2026-09-09): 装配几何校验——probe 每子部件的实体几何，
  // 提取可验证特征（点相对坐标/宽度/层高、hatch 面积=层面积），供 AI 自查建出的
  // 装配是否符合预期参数。非破坏（内存 Explode）。
  // -------------------------------------------------------------------------
  public static Task<object?> VerifyAssemblyGeometryAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForRead);
      var subs = GetSubassemblyIds(assembly)
        .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead))
        .ToList();

      var results = new List<Dictionary<string, object?>>();
      foreach (var sub in subs)
      {
        var collector = new List<Dictionary<string, object?>>();
        if (sub is Autodesk.AutoCAD.DatabaseServices.Entity ent)
        {
          AcadCommands.ExplodeCollect(ent, collector, 0, 15, new HashSet<string>());
        }

        // 展平 nested
        var flat = new List<Dictionary<string, object?>>();
        void Flatten(List<Dictionary<string, object?>> items)
        {
          foreach (var it in items)
          {
            flat.Add(it);
            if (it.TryGetValue("nested", out var nv) && nv is List<Dictionary<string, object?>> nested)
              Flatten(nested);
          }
        }
        Flatten(collector);

        var circles = flat.Where(i => i.GetValueOrDefault("type")?.ToString() == "AcDbCircle").ToList();
        var hatches = flat.Where(i => i.GetValueOrDefault("type")?.ToString() == "AcDbHatch").ToList();
        var allLines = flat.Where(i => i.GetValueOrDefault("type")?.ToString() == "AcDbLine").ToList();
        var points = flat.Where(i => i.GetValueOrDefault("type")?.ToString() == "AcDbPoint").ToList();

        // 2026-09-10 修正: 炸开子部件后 C3D 会同时产出两类线——
        //   C-ROAD-LINK = 真正的连接线(link)
        //   C-ROAD-SHAP = 造型/结构面的边界线(shape 外框, 与 link 重叠)
        // 混在一起数会让 linkCount 约为真实值的 2 倍(实测 4 条 link 报 8)，故按图层拆分。
        static string LayerOf(Dictionary<string, object?> it) => it.GetValueOrDefault("layer")?.ToString() ?? "";
        var linkLines = allLines.Where(i => LayerOf(i).Contains("LINK", StringComparison.OrdinalIgnoreCase)).ToList();
        var shapeLines = allLines.Where(i => LayerOf(i).Contains("SHAP", StringComparison.OrdinalIgnoreCase)).ToList();
        var otherLines = allLines.Where(i =>
          !LayerOf(i).Contains("LINK", StringComparison.OrdinalIgnoreCase) &&
          !LayerOf(i).Contains("SHAP", StringComparison.OrdinalIgnoreCase)).ToList();
        // 图层不可识别时(其他生成器/自定义)回退到全部线，避免误报 0
        var linkCount = linkLines.Count > 0 ? linkLines.Count : allLines.Count;

        // 从 circle 提取相对坐标（相对最小 x/y）——注意 collector 是插件内存对象，值为 double 而非 JsonValue
        double? minX = null, minY = null;
        var coords = new List<(double X, double Y)>();
        foreach (var c in circles)
        {
          if (!c.TryGetValue("center", out var cv) || cv is not Dictionary<string, object?> ct) continue;
          if (!TryGetDouble(ct, "x", out var x) || !TryGetDouble(ct, "y", out var y)) continue;
          coords.Add((x, y));
          if (minX == null || x < minX) minX = x;
          if (minY == null || y < minY) minY = y;
        }
        var relPts = coords.Select(c => new Dictionary<string, object?>
        {
          ["x"] = Math.Round(c.X - (minX ?? 0), 4),
          ["y"] = Math.Round(c.Y - (minY ?? 0), 4),
        }).ToList();

        var width = coords.Count > 0 ? Math.Round((coords.Max(c => c.X) - (minX ?? 0)), 4) : (double?)null;
        var height = coords.Count > 0 ? Math.Round((coords.Max(c => c.Y) - (minY ?? 0)), 4) : (double?)null;

        results.Add(new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(sub) ?? sub.Handle.ToString(),
          ["handle"] = CivilObjectUtils.GetHandle(sub),
          ["side"] = Civil3DCompatibility.GetPropertyValue(sub, "Side")?.ToString()?.ToLowerInvariant() ?? "none",
          ["pointCount"] = circles.Count,
          ["linkCount"] = linkCount,
          // 2026-12-01: linkCount 对 SAC 部件是**探出来的线数**（图层不可识别时回退算全部线），
          //   不是 XAML 里的逻辑链接数（实测 30 条逻辑链接 → 报 62）。把来源写出来，别让人误判“链接少了”。
          ["linkCountSource"] = linkLines.Count > 0
            ? "C-ROAD-LINK layers"
            : "probe lines (layers not recognised - this is NOT the logical link count)",
          ["probeLineCount"] = allLines.Count,
          ["shapeLineCount"] = shapeLines.Count,
          ["otherLineCount"] = otherLines.Count,
          ["shapeCount"] = hatches.Count,
          ["extraPointCount"] = points.Count,
          ["width"] = width,
          ["height"] = height,
          ["hatchAreas"] = hatches
            .Select(h => h.TryGetValue("area", out var av) && TryGetDouble(h, "area", out var a)
              ? Math.Round(a, 4) : (double?)null)
            .Where(a => a != null).Select(a => a!.Value).ToList(),
          ["points"] = relPts,
        });
      }

      return new Dictionary<string, object?>
      {
        ["assembly"] = assemblyName,
        ["subassemblyCount"] = results.Count,
        ["subassemblies"] = results,
        ["note"] = "pointCount = geometry points (circle markers); linkCount = links from C-ROAD-LINK layers, and when the layers are not recognised it falls back to ALL probed lines (see linkCountSource / probeLineCount - for SAC parts that number is higher than the logical link count); shapeLineCount = shape boundary lines (C-ROAD-SHAP, overlapping links so not counted in linkCount); shapeCount = layers (hatch); width/height = relative point span; hatchAreas = area per layer (width x layer depth can be used to verify)",
      };
    });
  }

  // 容错取 double（内存对象是 double；经过 JSON 往返可能是 JsonValue/数字串）
  private static bool TryGetDouble(Dictionary<string, object?> dict, string key, out double value)
  {
    value = 0;
    if (!dict.TryGetValue(key, out var v) || v == null) return false;
    if (v is double d) { value = d; return true; }
    if (v is JsonValue jv)
    {
      try { value = jv.GetValue<double>(); return true; } catch {
        /* tolerance: the JsonValue is not a plain double -> fall through to the other coercions */
      }
    }
    if (v is IConvertible conv)
    {
      try { value = conv.ToDouble(System.Globalization.CultureInfo.InvariantCulture); return true; } catch {
        /* tolerance: the value is not convertible -> fall through to the next attempt */
      }
    }
    return false;
  }

}
