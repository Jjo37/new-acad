using System;
using System.Collections;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

public static class CivilObjectUtils
{
  public static string GetHandle(AcDbObject dbObject)
  {
    return dbObject.Handle.ToString();
  }

  public static string? GetName(object? value)
  {
    if (value == null)
    {
      return null;
    }

    return Civil3DCompatibility.GetPropertyValue(value, "Name")?.ToString();
  }

  public static string? GetStringProperty(object? value, string propertyName)
  {
    if (value == null)
    {
      return null;
    }

    return Civil3DCompatibility.GetPropertyValue(value, propertyName)?.ToString();
  }

  public static T? GetPropertyValue<T>(object? value, string propertyName)
  {
    if (value == null)
    {
      return default;
    }

    return Civil3DCompatibility.GetPropertyValue<T>(value, propertyName);
  }

  public static object? InvokeMethod(object? value, string methodName, params object?[] arguments)
  {
    if (value == null)
    {
      return null;
    }

    return Civil3DCompatibility.InvokeMethod(value, methodName, arguments);
  }

  public static IEnumerable<ObjectId> ToObjectIds(object? collection)
  {
    if (collection is ObjectIdCollection objectIds)
    {
      foreach (ObjectId objectId in objectIds)
      {
        yield return objectId;
      }
      yield break;
    }

    if (collection is IEnumerable enumerable)
    {
      foreach (var item in enumerable)
      {
        if (item is ObjectId objectId)
        {
          yield return objectId;
        }
      }
    }
  }

  /// <summary>
  /// 2026-11-04: AutoCAD reports a read of an erased object as the message text "eWasErased".
  /// The managed ErrorStatus enum has no such member, so the message is the only reliable
  /// signal -- and it is proven on the real machine (journal revert already used it).
  /// </summary>
  public static bool IsErasedException(Exception ex)
    => ex != null && ex.Message != null && ex.Message.IndexOf("eWasErased", StringComparison.OrdinalIgnoreCase) >= 0;

  public static T GetRequiredObject<T>(Transaction transaction, ObjectId objectId, OpenMode openMode) where T : AcDbObject
  {
    // 2026-11-04: 已擦除的对象会让 transaction.GetObject 抛 eWasErased。以前它一路冒到顶层，
    // 客户端只看到 INTERNAL_ERROR，分不清「对象不在了」和「插件崩了」。
    try
    {
      return (T)(transaction.GetObject(objectId, openMode) ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Object {objectId} not found."));
    }
    catch (Autodesk.AutoCAD.Runtime.Exception ex) when (IsErasedException(ex))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Object {objectId} was erased.");
    }
  }

  public static string LinearUnits(Database database) => UnitSystem.LinearUnits(database.Insunits.ToString());

  // ── 2026-10-15: 单位感知（默认值按 SI 定义，按图纸单位换算；公式常数按单位取）──

  /// <summary>图纸是否公制（米）。</summary>
  public static bool IsMetric(Database database) => UnitSystem.LinearUnits(database.Insunits.ToString()) == "meters";

  /// <summary>
  /// 长度换算系数：默认值统一按 SI（米）定义，乘以该系数得到图纸单位下的值。
  /// 公制=1.0；英尺（含 Survey）=3.28084；未知/未设 → 1.0（按公制处理）。
  /// </summary>
  public static double LengthFactor(Database database)
    => UnitSystem.LinearUnits(database.Insunits.ToString()) == "feet" ? UnitSystem.MetersToFeet : 1.0;

  /// <summary>重力加速度（与图纸长度单位一致）：公制 9.81 m/s²，英制 32.2 ft/s²。</summary>
  public static double Gravity(Database database) => UnitSystem.Gravity(IsMetric(database));

  /// <summary>Manning 公式常数：SI=1.0，US customary（英尺）=1.486。</summary>
  public static double ManningConstant(Database database) => UnitSystem.ManningConstant(IsMetric(database));

  /// <summary>流速单位标签。</summary>
  public static string VelocityUnits(Database database) => UnitSystem.VelocityUnits(IsMetric(database));

  /// <summary>流量单位标签。</summary>
  public static string FlowUnits(Database database) => UnitSystem.FlowUnits(IsMetric(database));

  // ── 活动图纸版（命令上下文拿不到 database 参数时用；取不到按公制）──
  /// <summary>2026-10-15: 解析请求级单位覆盖（"metric"/"imperial"…）。命中返回 true 并给出 isMetric。</summary>
  private static bool TryParseUnitOverride(string? units, out bool isMetric) => UnitSystem.TryParseOverride(units, out isMetric);

  /// <summary>长度换算系数：优先请求级覆盖，否则按活动图纸（取不到 → 1.0）。</summary>
  public static double ActiveLengthFactor()
  {
    if (TryParseUnitOverride(PluginRuntime.GetCurrentUnitOverride(), out var m)) return UnitSystem.LengthFactor(m);
    try { return LengthFactor(HostApplicationServices.WorkingDatabase); } catch { return 1.0; }
  }

  /// <summary>重力加速度：优先请求级覆盖，否则按活动图纸。</summary>
  public static double ActiveGravity()
  {
    if (TryParseUnitOverride(PluginRuntime.GetCurrentUnitOverride(), out var m)) return UnitSystem.Gravity(m);
    try { return Gravity(HostApplicationServices.WorkingDatabase); } catch { return 9.81; }
  }

  /// <summary>是否公制：优先请求级覆盖，否则按活动图纸（取不到 → true）。</summary>
  public static bool ActiveIsMetric()
  {
    if (TryParseUnitOverride(PluginRuntime.GetCurrentUnitOverride(), out var m)) return m;
    try { return IsMetric(HostApplicationServices.WorkingDatabase); } catch { return true; }
  }

  public static string AngularUnits(short aunits)
  {
    return aunits switch
    {
      0 => "degrees",
      1 => "degrees",
      2 => "grads",
      3 => "radians",
      _ => "degrees",
    };
  }

  /// <summary>
  /// 2026-12-16: 名字查不到时把候选名字一起报出来（包含匹配优先，其次拼写最近的前 max 个）。
  /// 以前「真的没有」和「名字拼错」回同一个 OBJECT_NOT_FOUND，客户 AI 只能靠猜继续试。
  /// available 由调用方扫表时顺手收集（它本来就要遍历整张表才能确认找不到）。
  /// </summary>
  public static string NotFoundHint(string kind, string wanted, IEnumerable<string?> available, int max = 8)
  {
    var names = available
      .Where(n => !string.IsNullOrWhiteSpace(n))
      .Select(n => n!)
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .ToList();
    if (names.Count == 0)
      return $"{kind} '{wanted}' was not found: this drawing contains no {kind.ToLowerInvariant()} yet.";
    var contains = names
      .Where(n => n.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0 || wanted.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
      .ToList();
    var pool = contains.Count > 0 ? contains : names;
    var picked = pool
      .OrderBy(n => LevenshteinDistance(n, wanted))
      .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
      .Take(max)
      .ToList();
    return $"{kind} '{wanted}' was not found. {(contains.Count > 0 ? "Closest matching names: " : "Closest names by spelling: ")}{string.Join(", ", picked)} ({names.Count} {kind.ToLowerInvariant()}(s) in this drawing) — check the spelling before assuming there is none.";
  }

  private static int LevenshteinDistance(string a, string b)
  {
    a = a.ToLowerInvariant();
    b = b.ToLowerInvariant();
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
    for (var j = 0; j <= b.Length; j++) d[0, j] = j;
    for (var i = 1; i <= a.Length; i++)
      for (var j = 1; j <= b.Length; j++)
        d[i, j] = Math.Min(
          Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
          d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
    return d[a.Length, b.Length];
  }

  public static Alignment FindAlignmentByName(CivilDocument civilDoc, Transaction transaction, string name)
  {
    var names = new List<string?>();
    foreach (ObjectId objectId in civilDoc.GetAlignmentIds())
    {
      var alignment = GetRequiredObject<Alignment>(transaction, objectId, OpenMode.ForRead);
      names.Add(alignment.Name);
      if (string.Equals(alignment.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return alignment;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", NotFoundHint("Alignment", name, names));
  }

  public static Profile FindProfileByName(Alignment alignment, Transaction transaction, string name, OpenMode openMode)
  {
    var names = new List<string?>();
    foreach (ObjectId objectId in alignment.GetProfileIds())
    {
      var profile = GetRequiredObject<Profile>(transaction, objectId, openMode);
      names.Add(profile.Name);
      if (string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return profile;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Alignment '{alignment.Name}': " + NotFoundHint("Profile", name, names));
  }

  public static CivilSurface FindSurfaceByName(CivilDocument civilDoc, Transaction transaction, string name, OpenMode openMode)
  {
    var names = new List<string?>();
    foreach (ObjectId objectId in civilDoc.GetSurfaceIds())
    {
      var surface = GetRequiredObject<CivilSurface>(transaction, objectId, openMode);
      names.Add(surface.Name);
      if (string.Equals(surface.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return surface;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", NotFoundHint("Surface", name, names));
  }

  public static Corridor FindCorridorByName(CivilDocument civilDoc, Transaction transaction, string name, OpenMode openMode)
  {
    var names = new List<string?>();
    foreach (ObjectId objectId in civilDoc.CorridorCollection)
    {
      var corridor = GetRequiredObject<Corridor>(transaction, objectId, openMode);
      names.Add(corridor.Name);
      if (string.Equals(corridor.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return corridor;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", NotFoundHint("Corridor", name, names));
  }

  public static Database GetDatabase(object? civilDoc)
  {
    if (civilDoc != null)
    {
      var db = GetPropertyValue<Database>(civilDoc, "Database");
      if (db != null)
      {
        return db;
      }
    }

    return HostApplicationServices.WorkingDatabase
      ?? throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "No active AutoCAD database is available.");
  }

  public static ObjectId GetModelSpaceBlockId(Database database, Transaction transaction)
  {
    var blockTable = GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
    return blockTable[BlockTableRecord.ModelSpace];
  }

  public static double? GetDoubleProperty(object? value, string propertyName)
  {
    if (value == null) return null;
    var raw = Civil3DCompatibility.GetPropertyValue(value, propertyName);
    if (raw == null) return null;
    try { return Convert.ToDouble(raw); } catch { return null; }
  }

  public static bool? GetBoolProperty(object? value, string propertyName)
  {
    if (value == null) return null;
    var raw = Civil3DCompatibility.GetPropertyValue(value, propertyName);
    if (raw == null) return null;
    try { return Convert.ToBoolean(raw); } catch { return null; }
  }

  public static string VolumeUnits(Database database) => UnitSystem.VolumeUnits(database.Insunits.ToString());

  public static void TrySetName(AcDbObject obj, string name)
  {
    Civil3DCompatibility.TrySetProperty(obj, "Name", name);
  }

  public static object? InvokeStaticMethod(Type type, string methodName, params object?[] arguments)
  {
    return Civil3DCompatibility.InvokeStaticMethod(type, methodName, arguments);
  }

  public static bool TrySetLayer(AcDbObject obj, string layer, Database database, Transaction transaction)
  {
    try
    {
      var layerTable = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
      if (layerTable == null) return false;
      if (!layerTable.Has(layer))
      {
        // 2026-08-12 M10: 同事务已 ForRead, 用 UpgradeOpen 避免双开
        layerTable.UpgradeOpen();
        var ltr = new LayerTableRecord { Name = layer };
        layerTable.Add(ltr);
        transaction.AddNewlyCreatedDBObject(ltr, true);
        layerTable.DowngradeOpen();
      }
      return Civil3DCompatibility.TrySetProperty(obj, "Layer", layer);
    }
    catch { return false; /* 失败返回 false, 调用方可感知 */ }
  }

  public static Dictionary<string, object?> ToPointData(CogoPoint point)
  {
    return new Dictionary<string, object?>
    {
      ["number"] = point.PointNumber,
      ["name"] = point.PointName,
      ["x"] = point.Location.X,
      ["y"] = point.Location.Y,
      ["z"] = point.Location.Z,
      ["rawDescription"] = point.RawDescription,
      ["fullDescription"] = point.FullDescription,
    };
  }
}
