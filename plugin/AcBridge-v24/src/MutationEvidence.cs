using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Civil3DMcpPlugin;

/// <summary>
/// 2026-12-12 P1：写操作回读自证（与用户无关的共性要求）。
///
/// 背景：`outcome=ok` 只代表 handler 没抛异常。全量 trace 里业务调用只有 17.2% 带可判定字段，
/// 其余 82.8% 的「成功」无法区分「真做对了」和「回了一个漂亮的结构但图纸没变」
/// （resizePipeInNetwork 回 resized:true 而直径没变、getEntitiesByLayer count 1808 实际 452 都是这个形状）。
///
/// 这里只提供**判据积木**，不做猜测：
///   · TryResolve   —— 按 handle 在新事务里重新拿到对象（提交后回读）
///   · IsGone       —— 删除后该 handle 是否真的解析不到（拿不到就判 false，不把异常当成功）
///   · Near/NearPoint —— 浮点比对（1e-6 / 1e-5 容差，AEC 几何量级）
///   · Mark         —— 把结论写进返回体：verified / verification / verificationDetail / actual*
///
/// 纪律：验证失败**不得**抛异常（写已经提交了，抛异常会把「做成了但没验上」谎报成失败），
///       只把 verified=false + 细节写进返回体，让调用方自己判断。
/// </summary>
internal static class MutationEvidence
{
  public const double Tol = 1e-6;
  public const double PointTol = 1e-5;

  public static bool TryParseHandle(string? handle, out Handle h)
  {
    h = new Handle(0);
    if (string.IsNullOrWhiteSpace(handle)) return false;
    if (!long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var raw)) return false;
    h = new Handle(raw);
    return true;
  }

  /// <summary>按 handle 在给定事务里重新解析对象（提交后回读用）；拿不到返回 false，不抛异常。</summary>
  public static bool TryResolve(Database db, Transaction tx, string? handle, out Entity? entity)
  {
    entity = null;
    if (!TryParseHandle(handle, out var h)) return false;
    try
    {
      var id = db.GetObjectId(false, h, 0);
      if (id.IsNull) return false;
      entity = tx.GetObject(id, OpenMode.ForRead) as Entity;
      return entity != null;
    }
    catch
    {
      return false;
    }
  }

  /// <summary>
  /// 2026-12-14：把"handle 解析不到对象"和"插件崩了"分开。GetObjectId 对不存在的 handle 会抛
  /// eUnknownHandle，不接住就一路冒到顶层变成 INTERNAL_ERROR —— 客户 AI 会以为插件坏了。
  /// 返回 false 的调用方应当给 "not found"（与 getEntityInfo 的既有契约一致）。
  /// </summary>
  internal static bool TryGetObjectId(Database db, string? handle, out ObjectId id)
  {
    id = ObjectId.Null;
    if (!TryParseHandle(handle, out var h)) return false;
    try
    {
      id = db.GetObjectId(false, h, 0);
    }
    catch
    {
      return false;
    }
    return !id.IsNull;
  }

  /// <summary>
  /// 2026-12-14: 曲线长度。托管 API 的 Curve 没有 Length 属性，只有参数距离；
  /// 取不到时回 -1（调用方据此判"无法验证"，不要当成 0）。
  /// </summary>
  internal static double CurveLength(Curve curve)
  {
    try { return curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam); }
    catch { return -1; }
  }

  /// <summary>
  /// 2026-12-14：3D 实体的自证。体积是 BRep 的精确质量属性 —— 挤出的体积必须等于
  /// 截面面积 × 高度，布尔并必须等于两体体积之和减交集体积。体积对不上就是没做对，
  /// 与"返回 ok"无关。
  /// </summary>
  internal static bool TryGetSolidInfo(Database db, Transaction tx, string? handle, out double volume, out Extents3d box)
  {
    volume = -1;
    box = default;
    if (!TryResolve(db, tx, handle, out var ent) || ent is not Solid3d solid) return false;
    try
    {
      volume = solid.MassProperties.Volume;
      box = solid.GeometricExtents;
      return true;
    }
    catch
    {
      return false;
    }
  }

  /// <summary>点到轴线（过 origin、方向 axis）的距离。旋成体积的 Pappus 上下界要用它。</summary>
  internal static double DistanceToAxis(Point3d p, Point3d origin, Vector3d axis)
  {
    try
    {
      var v = p - origin;
      var n = axis.GetNormal();
      return v.CrossProduct(n).Length;
    }
    catch
    {
      return 0;
    }
  }

  internal static Dictionary<string, object?> MarkSolidVolume(
    Dictionary<string, object?> result, Database db, Transaction vtx, string? handle, double expected, string label, double relTol = 5e-3)
  {
    if (result.ContainsKey("error")) return result;
    if (!TryGetSolidInfo(db, vtx, handle, out var volume, out var box))
      return Mark(result, false, "solid " + (handle ?? "?") + " is unreadable after commit");
    var ok = expected > 0 && System.Math.Abs(volume - expected) <= System.Math.Max(relTol * System.Math.Abs(expected), 1e-6);
    return Mark(result, ok,
      ok ? null : label + ": volume " + volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
           + ", expected " + expected.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
      new Dictionary<string, object?>
      {
        ["actualVolume"] = volume,
        ["expectedVolume"] = expected,
        ["actualBoundingBox"] = new[] { box.MinPoint.X, box.MinPoint.Y, box.MinPoint.Z, box.MaxPoint.X, box.MaxPoint.Y, box.MaxPoint.Z },
      });
  }

  /// <summary>体积必须落在 [min, max]（用于交集体积不可知的场合，只断言数学上必须成立的范围）。</summary>
  internal static Dictionary<string, object?> MarkSolidVolumeBetween(
    Dictionary<string, object?> result, Database db, Transaction vtx, string? handle, double min, double max, string label)
  {
    if (result.ContainsKey("error")) return result;
    if (!TryGetSolidInfo(db, vtx, handle, out var volume, out var box))
      return Mark(result, false, "solid " + (handle ?? "?") + " is unreadable after commit");
    var ok = volume > 0 && volume >= min - System.Math.Max(1e-6, System.Math.Abs(min) * 1e-4) && volume <= max + System.Math.Max(1e-6, System.Math.Abs(max) * 1e-4);
    return Mark(result, ok,
      ok ? null : label + ": volume " + volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
           + " is outside the necessary range [" + min.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
           + ", " + max.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "]",
      new Dictionary<string, object?>
      {
        ["actualVolume"] = volume,
        ["expectedRange"] = new[] { min, max },
        ["actualBoundingBox"] = new[] { box.MinPoint.X, box.MinPoint.Y, box.MinPoint.Z, box.MaxPoint.X, box.MaxPoint.Y, box.MaxPoint.Z },
      });
  }

  /// <summary>删除后判定：handle 解析不到对象 = 已删除。**异常一律判 false**（不把「查不清」当成删成功）。</summary>
  public static bool IsGone(Database db, Transaction tx, string? handle)
  {
    if (!TryParseHandle(handle, out var h)) return false;
    try
    {
      var id = db.GetObjectId(false, h, 0);
      if (id.IsNull) return true;
      using var obj = tx.GetObject(id, OpenMode.ForRead, false);
      return obj == null;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.WasErased
                                                        || ex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.NullObjectId)
    {
      return true;   // 已擦除/空 id：确实是删掉了
    }
    catch
    {
      return false;  // 其它异常 ≠ 删除成功
    }
  }

  public static bool Near(double a, double b, double tol = Tol) => Math.Abs(a - b) <= tol;

  public static bool NearPoint(Point3d a, Point3d b, double tol = PointTol)
    => Near(a.X, b.X, tol) && Near(a.Y, b.Y, tol) && Near(a.Z, b.Z, tol);

  /// <summary>2026-12-12: AlignmentLine 等 Civil 对象用的是 Point2d。</summary>
  public static bool NearPoint2d(Point2d a, double x, double y, double tol = 1e-3)
    => Near(a.X, x, tol) && Near(a.Y, y, tol);

  // -----------------------------------------------------------------------
  // 2026-12-12 P1-c: 读侧统一计数（dispatch 出口）。
  //
  // 背景：40+ 个读方法是「返回体里塞了数组但没有 count」，调用方无法区分“没有数据”和“只回了前 N 条”。
  // 逐个方法补 count 会漂移（字段名各异、以后新方法还会漏），所以在出口按**实际数组长度**算一遍：
  //   arrayCounts: { <key>: <真实条数> } —— 数字来自刚装进返回体的对象本身，不可能与内容不一致。
  // 只加 arrayCounts，不改写各方法自己的语义字段（比如分页的 count 是 total 还是 page 由方法自己说）。
  // -----------------------------------------------------------------------
  internal static object? AttachArrayCounts(object? result)
  {
    if (result is not Dictionary<string, object?> dict) return result;
    if (dict.ContainsKey("arrayCounts")) return result;
    Dictionary<string, object?>? counts = null;
    foreach (var kv in dict)
    {
      if (kv.Value is string || kv.Value == null) continue;
      if (kv.Value is System.Collections.ICollection coll)
      {
        counts ??= new Dictionary<string, object?>();
        counts[kv.Key] = coll.Count;
      }
      else if (kv.Value is System.Collections.IEnumerable seq and not Dictionary<string, object?>)
      {
        var n = 0;
        foreach (var _ in seq) n++;
        counts ??= new Dictionary<string, object?>();
        counts[kv.Key] = n;
      }
    }
    if (counts == null || counts.Count == 0) return result;
    dict["arrayCounts"] = counts;
    return dict;
  }

  // -----------------------------------------------------------------------
  // 2026-12-12 P1-b: 通用「声称的 handle 必须能解析」审计（dispatch 出口统一挂）。
  //
  // 背景：AcadCommands 里 40+ 个实体操作只回一个 handle/createdHandles，没人检查这些 handle
  //   提交后是不是真的还在。这里不猜业务语义，只验一条与实现无关的不变量：
  //   **方法回给调用方的 handle，提交后必须能在新事务里解析到对象。**
  // 诚实边界：这只能证明“对象存在”，不证明“改对了”，所以写 handleCheck 而**不**写 verified。
  // -----------------------------------------------------------------------
  private static readonly string[] ClaimKeys =
  {
    "handle", "handles", "copy", "solidHandle", "newHandle", "createdHandle", "createdHandles",
    "newHandles", "entities", "blockHandle", "objectHandle", "resultHandle"
  };

  private static bool IsDeleteLike(string method)
  {
    var m = method.ToLowerInvariant();
    return m.StartsWith("delete") || m.StartsWith("erase") || m.StartsWith("purge") || m.StartsWith("remove")
        || m.Contains("explode");
  }

  private static void CollectHandles(object? value, List<string> sink)
  {
    switch (value)
    {
      case string s when !string.IsNullOrWhiteSpace(s):
        sink.Add(s);
        break;
      case IEnumerable<string> list:
        foreach (var item in list) if (!string.IsNullOrWhiteSpace(item)) sink.Add(item);
        break;
      case System.Collections.IEnumerable seq when value is not string:
        foreach (var item in seq) if (item is string str && !string.IsNullOrWhiteSpace(str)) sink.Add(str);
        break;
    }
  }

  /// <summary>
  /// 提交后审计：结果体里声称的 handle 全部能解析才算 ok。拿不到对象 ≠ 抛异常（写已经提交了）。
  /// 只写 handleCheck，不动 verified —— 存在性不等于正确性。
  /// </summary>
  internal static async Task<object?> AuditHandlesAsync(string method, object? result)
  {
    if (result is not Dictionary<string, object?> dict) return result;
    if (dict.ContainsKey("verified") || dict.ContainsKey("handleCheck")) return result;
    if (IsDeleteLike(method)) return result;

    var claimed = new List<string>();
    foreach (var key in ClaimKeys)
    {
      if (dict.TryGetValue(key, out var v)) CollectHandles(v, claimed);
    }
    if (claimed.Count == 0) return result;

    var distinct = claimed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    try
    {
      var audit = await CivilExecution.ReadAsync<Dictionary<string, object?>>((doc, database, transaction) =>
      {
        var unresolved = new List<string>();
        var resolved = 0;
        foreach (var h in distinct)
        {
          if (!TryParseHandle(h, out var handle)) { unresolved.Add(h); continue; }
          try
          {
            var id = database.GetObjectId(false, handle, 0);
            if (id.IsNull) { unresolved.Add(h); continue; }
            using var obj = transaction.GetObject(id, OpenMode.ForRead, false);
            if (obj == null || obj.IsErased) unresolved.Add(h); else resolved++;
          }
          catch
          {
            unresolved.Add(h);
          }
        }
        return new Dictionary<string, object?>
        {
          ["checked"] = distinct.Count,
          ["resolved"] = resolved,
          ["unresolved"] = unresolved,
        };
      });
      var checkedCount = audit["checked"] is int c ? c : 0;
      var unresolvedList = audit["unresolved"] as List<string> ?? new List<string>();
      dict["handleCheck"] = new Dictionary<string, object?>
      {
        ["ok"] = unresolvedList.Count == 0 && checkedCount > 0,
        ["checked"] = checkedCount,
        ["resolved"] = audit["resolved"],
        ["unresolved"] = unresolvedList,
      };
    }
    catch
    {
      // 审计本身失败不能影响已提交的写：如实标 unknown。
      dict["handleCheck"] = new Dictionary<string, object?> { ["ok"] = null, ["note"] = "handle audit could not run in this context" };
    }
    return dict;
  }

  /// <summary>
  /// 2026-12-14：刚体变换自证用的探针点。曲线取首/尾/中点，文字与块取插入点，其它实体取外框极值点。
  ///
  /// 为什么不用外框比对：非矩形图元（圆、三角形）旋转后，外框并不是"外框的旋转"，
  /// 拿外框算期望值会把正确结果判成错。探针点乘同一个矩阵则是精确的（曲线参数化在变换下保持）。
  /// </summary>
  internal static bool TryGetProbePoints(Entity? ent, out Point3d[] pts)
  {
    pts = Array.Empty<Point3d>();
    if (ent == null) return false;
    try
    {
      if (ent is Curve curve)
      {
        var list = new List<Point3d>(3);
        try { list.Add(curve.StartPoint); } catch { /* curve sampling probe; unusable curve returns fewer sample points */ }
        try { list.Add(curve.EndPoint); } catch { /* curve sampling probe; unusable curve returns fewer sample points */ }
        try
        {
          var len = curve.GetDistanceAtParameter(curve.EndParam);
          if (len > 1e-9) list.Add(curve.GetPointAtDist(len / 2.0));
        }
        catch { /* curve sampling probe; unusable curve returns fewer sample points */ }
        if (list.Count > 0) { pts = list.ToArray(); return true; }
      }
      if (ent is DBText text) { pts = new[] { text.Position }; return true; }
      if (ent is MText mtext) { pts = new[] { mtext.Location }; return true; }
      if (ent is BlockReference block) { pts = new[] { block.Position }; return true; }
      var ext = ent.GeometricExtents;
      var center = new Point3d((ext.MinPoint.X + ext.MaxPoint.X) / 2.0,
                               (ext.MinPoint.Y + ext.MaxPoint.Y) / 2.0,
                               (ext.MinPoint.Z + ext.MaxPoint.Z) / 2.0);
      pts = new[] { ext.MinPoint, ext.MaxPoint, center };
      return true;
    }
    catch
    {
      return false;
    }
  }

  private static double[][] ToDoubles(Point3d[] pts)
  {
    var rows = new double[pts.Length][];
    for (var i = 0; i < pts.Length; i++) rows[i] = new[] { pts[i].X, pts[i].Y, pts[i].Z };
    return rows;
  }

  private static string Fmt(Point3d p) =>
    "(" + p.X.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)
        + "," + p.Y.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)
        + "," + p.Z.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ")";

  /// <summary>
  /// 提交后判定"几何确实按这个矩阵动了"。按集合比对（镜像会把曲线参数化反向，顺序不能信），
  /// 每个点都必须找到对应点，且点数一致。判据不成立时如实写 verified=false + 差在哪，绝不抛异常。
  /// </summary>
  internal static Dictionary<string, object?> VerifyTransform(
    Dictionary<string, object?> result, Database db, Transaction vtx, string? handle, Matrix3d matrix, Point3d[] before)
  {
    if (result.ContainsKey("error")) return result;
    if (before == null || before.Length == 0) return Mark(result, false, "no probe points were captured before the transform");
    if (!TryResolve(db, vtx, handle, out var after) || after == null) return Mark(result, false, "entity missing after commit");
    if (!TryGetProbePoints(after, out var afterPts)) return Mark(result, false, "geometry is unreadable after commit");
    if (afterPts.Length != before.Length) return Mark(result, false, "probe count changed (" + before.Length + " -> " + afterPts.Length + ")");

    var expected = new Point3d[before.Length];
    for (var i = 0; i < before.Length; i++) expected[i] = before[i].TransformBy(matrix);

    var used = new bool[expected.Length];
    var mismatched = new List<string>();
    foreach (var actual in afterPts)
    {
      var hit = -1;
      for (var i = 0; i < expected.Length; i++)
      {
        if (used[i]) continue;
        if (NearPoint(expected[i], actual, 1e-4)) { hit = i; break; }
      }
      if (hit < 0) mismatched.Add("no expected point matches " + Fmt(actual));
      else used[hit] = true;
    }

    var ok = mismatched.Count == 0;
    return Mark(result, ok,
      ok ? null : "geometry does not match the requested transform - " + string.Join(" | ", mismatched),
      new Dictionary<string, object?>
      {
        ["actualProbes"] = ToDoubles(afterPts),
        ["expectedProbes"] = ToDoubles(expected),
        ["probeCount"] = afterPts.Length,
      });
  }

  /// <summary>
  /// 把验证结论写进返回体。verified 一定写（true/false），false 时带 detail 说明差在哪。
  /// extra 用来带实测值（actual*），让调用方能自己复核。
  /// </summary>
  public static Dictionary<string, object?> Mark(
    Dictionary<string, object?> result,
    bool verified,
    string? detail = null,
    IDictionary<string, object?>? actual = null)
  {
    result["verified"] = verified;
    if (!string.IsNullOrWhiteSpace(detail)) result["verificationDetail"] = detail;
    if (actual != null)
    {
      foreach (var kv in actual) result[kv.Key] = kv.Value;
    }
    return result;
  }
}
