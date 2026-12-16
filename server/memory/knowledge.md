# new-acad 内置知识库（前提核查 + 注意事项）

> 用途：复杂任务先读本库核对前提，再根据用户实际话语现场组织步骤。
> ⚠️ 设计原则（2026-08-07 Bro 定）：**不提供固定步骤模板**——用户自然语言经常不准确（说"选中"可能没选中、"范围线"可能是别的图层），固定流程会诱导 AI 照搬而翻车。流程由 AI 按实际对话内容现组织，知识库只给：前提核查点 + 注意事项。
> 方法查找：`listMethods` 带 filter（如 filter="surface"），高频方法自带用途描述，禁止猜方法名。

## 一、关键前提核查（精简，2026-08-08）

> 先核实再动手，对不上如实指出。**不逐场景教判断——复杂任务按注入的规划执行。**

0. **"图纸里有什么/模糊指令/全图概览"** → 先调 `getDrawingOverview`（输出单位/图层+数量/块+数量/类型分布/选择集数）
1. **"选中/这些"类** → 先 `getSelection` 确认真的有选中；没选中 → 告诉用户请框选
2. **"导出/生成文件"** → 先确认路径、格式（用户要坐标文件→csv/txt，AI 自用→json）
3. **数字参数拿不准**（半径 vs 直径等）→ 按常识判断，拿不准就问

## 二、注意事项（精简）

- 方法名不确定 → `listMethods` 带 filter 查（禁止猜方法名穷举）
- **支持/不支持由运行时判断**：filter 查→换词再查→仍无→报 [MISSING] 给替代方案
- 大结果截断（≤2KB）→ 需要完整数据换文件通道（导出/读文件）
- `executeCommand`/`runLisp` 及 fillet/chamfer/trim/extend/stretch 等命令类方法返回 `{status:"queued"}`（异步投递、无同步结果），**不代表失败**
- **loftSolid 是真 API**：截面 ≥2 闭合曲线（可选 guides/path/ruled/closed/thickness/bothSides），同步返回 `solidHandle`；生成薄壳实体，实心用 LOFT 命令。
- **NURBS 三件套**：`createNurbsSurface{uCount,vCount,points}` → `editNurbsControlPoints{handle,points|moves}` → `thickenSurface{handle,thickness}`。
- **装配/部件**：`listStockSubassemblies{category?}` 查可用类名（`Subassembly.` 前缀，缺了会自动补）；`createAssembly{assemblyName, assemblyType}`（必填 `assemblyType`：UndividedCrownedRoad / UndividedPlanarRoad / DividedCrownedRoad / DividedPlanarRoad / Other / Railway，拿不准用 UndividedCrownedRoad）；`createSubassembly{assemblyName, subassemblyType, side:Left|Right|Both, parameters?}`；路面层用 `Subassembly.BasicLane` / `GenericPavementStructure`，放坡用 `DaylightStandard`。`listStyles` 支持：surface/alignment/profile/corridor/pipe/structure/point/section/assembly/profileview/profileviewbandset/alignmentlabelset/profilelabelset。
- **自定义部件**：`createCustomSubassembly{points[{offset,elevation,code?}],links[{pointIndices,code?}],shapes[{linkIndices,code?}],assemblyName?}`（静态几何，无放坡/超高行为）；`autoLinkCodes` 默认 true（链接没写 code 会自动补，廊道曲面/算量靠链接码）。
- **SAC 部件**：`buildSACSubassembly{subassemblyName, xamlContent}` → pkt → `importSACSubassembly{subassemblyName, pktFilePath}`；XAML 语法读 `knowledge/sac-xaml-guide.md` + `knowledge/sac-templates/*.xaml`（readFile 读模板再改，ViewState 可删）；C3D 导入时实时编译，不需预编译 dll。
- **样式修改**：`setAlignmentStyle{alignmentName, style?, labelSet?}` / `setProfileStyle{alignmentName, profileName, style}`（纵断面标签集只能创建时指定）/ `setProfileViewStyle{profileViewName, style?, bandSet?}`（中文纵断面 = 换带集 + 图框样式）。
- **廊道**：`createCorridor{corridorName, alignmentName, assemblyName, profileName?, surfaceName?, style?}`；**出曲面/算量必须再调 `addCorridorSurface{name, codes?, waitForBuild?}`** —— 走 job 通道（返回 `{jobId}` 属正常，`getJobStatus` 轮询），默认 waitForBuild=true 等曲面生成完；不传 codes 自动收集廊道链接码（形状码只进材料表、不进曲面）。
- 2026-08/09 批次的细节（addCorridorSurface 实现要点、子装配选型、SAC XAML 写法、createCustomSubassembly 细节）已归档：`knowledge/archive/knowledge-2026-08.md`

## 三、族级口径与实测结论（2026-12-12）

> 这批结论来自真机验收（85+ 项断言），**不是文档推测**。遇到对应族先读这里，能省掉一整轮试错。

- **放坡族不可用**：本版托管 API **不暴露 GradingGroups**（`Site`/`CivilDocument` 都没有该成员）；`createGradingGroup` 会回 `CIVIL3D.NOT_SUPPORTED`。放坡要在 Civil 3D 界面用 Grading Creation Tools 建，再用 `listGradings` 读。
- **要素线可能没有名字**：`listFeatureLines` 里 `name` 可能是 null，此时用 `displayName`（形如 `#3534`）寻址；`getFeatureLine` / `createGrading` / `exportFeatureLineAsPolyline` 都接受 `#handle` 或纯 hex handle。
- **`createAlignment` 的点格式**：`{x,y}` 和 `[x,y]` 都认；解析不足 2 点会 `INVALID_INPUT`（不会再建出 length=0 的空路线）。返回带 `verified` + `actualEntityCount` + `actualLength`，没几何就别当成功。
- **实体以插入点为中心**：box/cylinder/cone/wedge/torus/sphere 的包围盒都是 `中心±尺寸/2`，不是以角点为基准。算包围盒/碰撞时别按角点推。
- **写操作看 `verified`，别只看 ok/created**：自证覆盖的方法返回 `verified` + `actual*`；`verified:false` 时读 `verificationDetail`。批量类还会给 `actualChecked` / `actualMismatched`。
- **空结果看 `count` / `emptyReason`**：`list*` 族已补 `count`；空列表会带 `emptyReason`（“图层不存在” vs “图层存在但没对象” 会分开说）。
- **标注是“标组”**：站距标注等以 label group 形式存在，`listLabels` 的 `count` 可能为 0 但 `labelGroupCount` > 0；后者才是“有没有标注”的真相。
- **量算参数名兼容**：`qtyPipeNetworkLengths` / `qtyPressureNetworkLengths` 的 `name` 也接受 `networkName`（与其它管网方法一致）。
- **异步投递 ≠ 完成**：`undoDrawing` / `redoDrawing` / `setVisualStyle` / `runLisp` / `executeCommand` 返回 `status:"queued"`，需要后续读状态或回读图纸确认。
- **`profileAddPvi` 越界会明确报错**：超出纵断面范围回 `INVALID_INPUT` 并带 `start/end` 实际范围；layout profile 刚建时零长度，先 `createProfileFromSurface` 或补几何。
- **廊道曲面不当量算依据**（重复强调）：曲面在弯道会跨接，量算一律用断面法（`qtySectionByRange` = 断面面积 × region 实测长度）。
- **样式写三兄弟会回读**：`setAlignmentStyle` / `setProfileStyle` / `setProfileViewStyle` 返回 `verified` + `actualStyle`（真机把样式设成它当前的值也是 `verified:true`）。**标签集/带集没有可读入口**，回 `labelSetVerified:null` / `bandSetVerified:null` —— 看到 null 就是“没验”，别当成功。
- **图纸集/出图族本版不可用**：`createSheetSet`、`createPlanProfileSheet`、`publishSheetPdf`、`exportSheetSet` 一律 `CIVIL3D.NOT_SUPPORTED`（消息会说明“没有创建任何东西”，去用 Sheet Set Manager / 打印）。**读侧照常可用**：`listSheetSets` 回 `count` + 空时 `emptyReason`。
- **数据快捷方式要弹框**：`createDataShortcut` / `referenceDataShortcut` 走 AutoCAD 命令调起对话框，返回 `verified:false` + `dialogRequired:true` —— 用户确认后才会真的发布/引用，复查用 `listDataShortcuts`（回 `incoming`/`exportable` 两张表 + count）。
- **写方法出口统一带 `handleCheck`**：方法回给你的 handle（`handle`/`createdHandles`/`copy`/`entities` 等）会在提交后重新解析一遍，回 `{ok, checked, resolved, unresolved[]}`。**ok:true 只证明对象真实存在，不证明改对了** —— 要看正确性仍得看 `verified` + `actual*`。删除类方法（delete/erase/purge/explode）不做这个审计（对象本就该消失）。
- **实体操作的参数名各不相同（实测）**：`copyEntity{handle,dx,dy}`、`moveEntity{handle,dx,dy}`、`arrayEntity{handle,type,rows,cols,...}`、`setEntityColor{handle,color}`（不是 colorIndex）、`rotateEntity{handle,angle,cx?,cy?}`（角度是度、旋转中心是 cx/cy，不是 angleDegrees/basePoint）、`deleteEntities{handles:[...]}`。拿不准先 `listMethods{filter:"<方法名>"}` 看签名，别猜。
- **返回体里的数组统一带长度**：任何返回数组的方法，响应里都有 `arrayCounts: {<字段名>: 条数}`（在出口按真实数组算的）。**判断“有没有数据”先看这个**；分页语义的 total 仍由方法自己的 `count`/`total` 说。
- **`getDrawingInfo` 的 `arrayCounts.objectCounts`** 就是各类对象的真实个数（不是估算）。
- **变换类会证明“几何真的动了”**：`rotateEntity`/`scaleEntity`/`copyEntity`/`mirrorEntity`/`move3d`/`rotate3d`/`mirror3d`/`alignEntity` 回 `verified` + `actualProbes` / `expectedProbes` / `probeCount`（探针点=曲线首/尾/中、文字/块插入点、实体外框极值）。`verified:true` = 提交后回读的点与“变换前的点 × 同一个矩阵”逐个吻合；`false` 时 `verificationDetail` 会说哪个点对不上。恒等变换（角度 0）也是 `true`，不会把“什么都没变”当失败。
- **创建文字回的是回读值**：`createText` / `createMText` 的 `verified` + `actualText` / `actualHeight` / `actualPosition` / `actualRotation`（mtext 还有 `actualWidth`）来自提交后重读实体，不是把你传的参数原样回给你 —— 所以这几个字段可以直接当“写进去了”的依据。
- **handle 不存在 ≠ 插件崩了**：解析不到对象（含已擦除）一律回 `error:"not found"`（`getEntityInfo`、变换类、`getBlockInfo`、`setEntityColor` 都是），只有**格式非法**才回 `INVALID_INPUT`。看到 `INTERNAL_ERROR` 才是真异常。
- **`joinEntities` 的合并能力有限**：实测两条端点严格相接的共线直线，底层 API 直接抛 `eInvalidInput`，接口回 `INVALID_INPUT`（不会假装成功）。要连成一条多段线，优先直接建多段线；用了 join 就要先确认返回 `verified:true`，否则按失败处理。
- **阵列/打断会自证**：`arrayEntity` 回 `actualChecked`/`actualCreated`（每个克隆都被回读并落在请求槽位里）；`breakEntity` 回 `actualPieceCount`/`actualTotalLength`/`actualOriginalGone`（片段长度之和 == 原长、原对象已删）。
- **曲面断线/边界/等高线提取会回读数量**：`addSurfaceBreakline` → `actualBreaklineCount`、`addSurfaceBoundary` → `actualBoundaryCount`（都带 `*Before`），`extractSurfaceContours` → `actualContourCount` 与 `declaredContourCount` 必须一致。`bakeCorridorSurface` 回读点数/三角面数，为 0 就是没烘出来。
- **实体体积自证（挤出/布尔/剖切/抽壳）**：`extrudeSolid` / `convertToSolid` 的 `verified` 表示回读体积 == 截面面积 × 高度；`booleanUnion` = volA+volB−交集、`booleanSubtract` = volA−交集（交集是合并前实测的）；`sliceSolid` 两半体积之和 == 原体积；`shellSolid` 必须比原体轻。**看到 `verificationDetail` 写「bounds only」就是说交集测不出来、只验了范围**，不是精确证明。
- **标注/创建回读**：`dimLinear` 回 `actualMeasurement` + 定义点；`dimAngular` 的弧半径与文字必须与 `angleDeg` 一致（`actualArcRadius` / `actualText`）；`createEllipse` 回圆心/长半轴/ratio；`createHelix` 回 turns/baseRadius/height；`createBlock` 回块内实体数与基点，且源实体已被消耗。
- **廊道目标映射本版不可信**：`setCorridorTargetMappings` 能写但**不落库**（实测写入后 `getCorridorTargetMappings` 读回还是旧值）。它的 `verified` 是「读回比对」的结果，看到 `false` + `does not read back` 就是没生效 —— 要改廊道目标请用 C3D 界面，或改完必须回读确认。
- **廊道 region 数量会自证**：`addCorridorRegions`（job 结果）回 `actualRegionCount`/`expectedRegionCount`（= before − replaced + created），`deleteCorridorRegion` 回 `actualRegionCount`（应比 `regionsBefore` 少 1）。
- **`getCorridorTargetMappings` 能报参数名了**：每条目标带 `parameterName`（LogicalName）、`displayName`、`subassemblyName`、`targetNames`；以前全是 null。
- **压力管网族有三个能力缺口**：`resizePressurePipe`（改管径/换部件）、`setPressureNetworkCover`（网络级覆土）、`connectPressureNetworks`（合并管网）本版一律回 `CIVIL3D.NOT_SUPPORTED`，消息里明说"没有改动任何对象"。**NOT_SUPPORTED = 这版做不到，不是操作失败**；别反复重试，改走界面或按管段逐段处理。
- **`assignPressurePartsList` 会回读**：`verified` + `actualPartsList` 来自提交后重读网络上的部件列表；对不上就是没生效。
- **调查 / 交叉口 / 超高这几族本版没有托管 API**：`adjustSurveyNetwork`、`createSurveyDatabase`、`createSurveyFigure`、`importSurveyLandXml`、`createIntersection`、`setSuperelevation` 一律回 `CIVIL3D.NOT_SUPPORTED`（消息说明没有创建/修改任何对象）。别重试，走 C3D 界面或导入已核定的数据。**能读的照常**：先 `listSurveyDatabases` / `listSurveyFigures` / `listParcels` 这类读方法确认现状。
- **数据快捷方式有三个是「人工步骤」**：`createDataShortcutReference` / `promoteDataShortcut` / `referenceDataShortcut` 回 `status:"manual_step_required"` + `dialogRequired:true` —— 它们没有失败，是在等你到对话框里确认；完成后用 `listDataShortcuts` 回读。
- **`trimEntityGeo` / `extendEntityGeo` 会回长度**：trim 回 `actualKeptLength` + `removedLength`（两者相加 == 原长，原 handle 已删）；extend 回 `actualLength` + `actualReachedBoundaryPoint`（必须真的长到边界交点）。长度没变就是没做成，别看 ok。
- **`convertToSurface` / `thickenSurface` 会回读**：前者回 `actualType`（如 `PlaneSurface`）+ `actualSourceAlive`；后者回 `actualVolume` / `expectedVolume`（= 曲面面积 × 厚度）。
- **`layerIsolate` 会关掉很多图层**：它把「选中对象所在图层」以外的**所有未关/未冻/未锁图层**全部关闭。返回 `turnedOff`（图层名列表）+ `actualOffLayerCount`。用之前先想清楚——恢复要用 `layerOn` 逐个开回来。
- **圆角/倒角会回读几何**：`filletEntities` 回 `actualArcRadius` / `actualOnTangentPoints` / `actualLinesTrimmed`（圆弧半径、两端是否落在切点、两条线是否剪到切点）；`chamferEntities` 回 `actualLength` / `actualEndsAtChamferPoints` / `actualLinesTrimmed`。看 `verified`，不看有没有报错。
- **`array3d` 与 `arrayEntity` 同口径**：回 `actualChecked` / `actualCreated`（每个克隆都被回读到并落在某个 (dx,dy,dz) 槽位里）。
- **导出族是「读数据」，不是写文件**：`exportCogoPoints` / `exportImageGray` / `exportImageView` / `exportPressureNetwork` 只把结果回给你（点表文本 / base64 图片 / JSON），**磁盘上没有生成文件**，别去找文件。`exportCogoPoints` 回 `count` / `returned` / `selectedCount` / `truncated`；`exportPressureNetwork` 回 `pipeCount` / `fittingCount` / `appurtenanceCount` + `count` / `returned`。
- **NURBS 曲面会回读控制网**：`createNurbsSurface` 回 `actualControlPoints` / `requestedControlPoints` / `actualUnmatched`（控制网必须与输入一致）；`editNurbsControlPoints` 回 `actualVerifiedPoints`（绝对坐标点已读回；**相对位移 moves 不做自证**，别只看 ok）。

### 自证回读（2026-12-15）

- **拉伸 / 放样 / 点变换 / 外参 / 材质都会回读**：`stretchEntity` 回 `actualVerifiedEntities` / `actualMismatched`（窗口内顶点按 (dx,dy) 位移，窗口外不动）；`loftSolid` 回 `actualVolume`（必须 > 0）+ `actualProfilesChecked` / `actualProfilesMismatched`（`keepProfiles` 决定截面被消耗还是保留）；`transformCogoPoints` 逐点比对缩放→旋转→平移后的期望坐标；`attachXref` 回 `actualIsXref` / `actualXrefName` / `actualPosition` / `actualScale` / `actualRotation`；`assignMaterial` 回 `actualMaterial`。**看 `verified`，别只看有没有抛错。**
- **材质不存在会报 `CIVIL3D.INVALID_INPUT`**（不再是 INTERNAL_ERROR）：`assignMaterial` 只接受本图里存在的材质名（如 `Global`、`ByLayer`）。
- **汇水区（catchment）能建能改**：托管 API 有 `Catchment.Create(name, styleId, groupId, surfaceId, boundary)` 和 `CatchmentGroupCollection.Add(name)`；boundary 必须**闭合**（首点重复一遍），否则报 "Boundary is not a closed polygon"。
- **`listCatchmentGroups` / `listCatchments` 之前永远为空是 bug**（已修）：CatchmentGroup 的真正成员是 `GetAllCatchmentIds()`，没有 `GetCatchmentIds`/`CatchmentIds`。现在组里能看到 `catchmentNames` 和 `catchmentCount`。
- **`setCatchmentProperties` / `copyCatchmentToGroup` 会回读**：前者逐个核对改过的属性（`actualRunoffCoefficient` / `actualCurveNumber` / `actualDescription` / `actualName`）；后者核对副本落在目标组（`actualGroup`）、源对象还在（`actualSourceAlive`）、面积一致（`actualArea2d`）。
- **`profileSetGrade` 不支持**：`ProfileTangent.Grade` 在 API 里只读 → 回 `CIVIL3D.NOT_SUPPORTED`，改坡要么增删变坡点（`profileAddPvi` / `profileAddPvis`）。
- **`createSurfaceFromGradingGroup` 不支持**：本版托管 API 没有 `GradingGroups` 集合，按名字找不到放坡组 → `CIVIL3D.NOT_SUPPORTED`（要放坡曲面请用 Grading Creation Tools）。
- **`alignmentAddCurve` / `alignmentAddSpiral` 不支持**：现有参数集给不出 C3D 需要的方向/前一图元约束 → `CIVIL3D.NOT_SUPPORTED`。
- **`buildSACSubassembly` 会核对 .pkt**：回 `actualPktExists` / `actualPktSize` / `actualPktIsZip`（必须落盘、非空、ZIP 容器）。

### 读计数（2026-12-16）

- **列表类读方法统一带 `count`**（= 主数组长度）；分页/可截断的还带 `returned`（本次返回条数，如 `listMethods` / `listCogoPoints` / `journalList` / `getCorridorFeatureLines` / `alignmentSampleStations`）。老字段（`totalGroups`、`parcelCount`、`faceCount` 等）保留，`count` 是新增的通用约定。
- **按名查找失败会给候选**（2026-12-16）：alignment/profile/surface/corridor/assembly/catchment/放坡组/放坡准则/site/管网·管·检查井/压力管网/点组/采样线组/图纸集·图纸/layout/style 找不到时，报错消息里带「最接近的 8 个名字 + 该图总数」—— 先看候选再决定要不要换方法。样式/标签集/带集名拼错直接报错（2026-12-16 起；旧版会静默套用第一个样式）。
- **空列表带 `emptyReason`**（2026-12-16）：列表类读方法空结果时说明原因（图层不存在 + `similarLayers`、offset 越过总数、survey 未初始化、filter 无命中、目录为空、账本为空…）；`getBlocksByLayer` 图层写错会同时给 `similarLayers`。
- **单对象详情（`getAlignment` / `getSurface` / `getCorridor` 等）不带 `count`** —— 对象不存在会报 `OBJECT_NOT_FOUND`；它们内部的嵌套数组由 dispatcher 出口的 `arrayCounts` 统一给出真实长度。文本读取器（`readTextFile` / `readXlsx` 等）与人工步骤（数据快捷方式类）同理。
