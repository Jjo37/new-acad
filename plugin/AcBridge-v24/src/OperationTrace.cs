using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>
/// B1.1（2026-09-28）：**结构化操作日志** —— 决策链可验证性的地基。
///
/// 每个 JSON-RPC 请求写一行 JSONL：
///   {seq, ts, ms, method, outcome, errorCode?, errorMessage?, docName?, params?}
/// 落盘：&lt;ProjectRoot&gt;\exchange\trace\trace-yyyyMMdd.jsonl（超 20 MB 滚到 -2.jsonl）
/// 用途：① 复盘（AI 到底调了什么/慢在哪/哪一步失败）② 回放复现（tools/replay.js 逐条重放到出错那一步）
///
/// 设计约束：日志失败**绝不影响**主流程（全程 try/catch 吞掉）；参数只存"摘要"（长串截断、数组存计数+样本）。
///
/// 2026-12-05（Bro 拍板）**心跳降噪**：面板每 3 秒问一次 getCivil3DHealth，旧实现一问一行。
/// 实测 2026-12-04 一天 79,881 行里 79,599 行是心跳（99.6%），真错误被埋、磁盘天天涨。
/// 现在：心跳默认不写，只写 ①状态变化 ②每 5 分钟一条活性 ③失败；需要全量时设
/// CIVIL3D_TRACE_HEALTH=all。轮转/压缩/清理在 TraceFiles（不依赖 CAD，可单测）。
/// </summary>
public static class OperationTrace
{
  private static readonly object Sync = new();
  private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
  private static long _seq;
  private static DateTime _lastHealthWriteUtc = DateTime.MinValue;
  private static string _lastHealthSignature = "";
  private static readonly TimeSpan HealthActivityInterval = TimeSpan.FromMinutes(5);
  private static DateTime _lastRetentionUtc = DateTime.MinValue;
  // 序列化口径：与 JS JSON.stringify 对齐（不转义非 ASCII / HTML 字符），否则中文会导致 digest 假不一致
  private static readonly System.Text.Json.JsonSerializerOptions ResultJsonOptions = new System.Text.Json.JsonSerializerOptions
  {
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static string TraceDirectory() => Path.Combine(PluginRuntime.ProjectRoot(), "exchange", "trace");

  // 2026-10-23: InvariantCulture -- a Thai (Buddhist) or Arabic (Hijri) system would otherwise
  // name the file after a different calendar year.
  // 2026-10-28 (S7): 文件名按 UTC 日期派生 —— 本地日期会让"同一天"在不同时区切到两个文件里。
  // 2026-12-05: 超过单文件上限自动滚到 -2/-3…（TraceFiles.NextWritableFile）。
  public static string CurrentTraceFile() => TraceFiles.NextWritableFile(
    TraceDirectory(), PluginTime.DateStamp(DateTime.UtcNow), MaxTraceFileBytes());

  /// <summary>单文件上限（MB）。默认 20；CIVIL3D_TRACE_MAX_MB 可覆盖（测试用小数）。</summary>
  private static long MaxTraceFileBytes()
  {
    var raw = Environment.GetEnvironmentVariable("CIVIL3D_TRACE_MAX_MB");
    if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) && mb > 0)
      return (long)(mb * 1024 * 1024);
    return TraceFiles.DefaultMaxBytes;
  }

  private static int DaysSetting(string name, int fallback)
  {
    var raw = Environment.GetEnvironmentVariable(name);
    if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d)) return d;
    return fallback;
  }

  public static void Record(string method, JsonObject? parameters, string outcome, string? errorCode, string? errorMessage, long durationMs, string? resultJson = null)
  {
    try
    {
      var entry = new JsonObject
      {
        ["seq"] = System.Threading.Interlocked.Increment(ref _seq),
        ["ts"] = DateTime.UtcNow.ToString("o"),
        ["ms"] = durationMs,
        ["method"] = method,
        ["outcome"] = outcome,
      };
      if (ShouldSkipHeartbeat(method, outcome, resultJson, entry)) return;
      // 2026-12-12 P3: verdict —— 把“没抛异常”和“做对了”分开。
      //   outcome=fail/cancelled → fail；结果体自带 verified:true/false → pass/fail；
      //   其余 ok 且无自证字段 → unknown（不再冒充成功）。不写 = 没结果体（如异步投递）。
      var verdict = VerdictOf(outcome, resultJson);
      if (verdict != null) entry["verdict"] = verdict;
      if (!string.IsNullOrEmpty(errorCode)) entry["errorCode"] = errorCode;
      if (!string.IsNullOrEmpty(errorMessage)) entry["errorMessage"] = Truncate(errorMessage!, 300);
      if (!string.IsNullOrEmpty(resultJson))
      {
        entry["digest"] = DigestOf(resultJson!);
        entry["sample"] = Truncate(resultJson!, 2000);   // 回放时逐字对比
      }
      try
      {
        var doc = PluginRuntime.GetActiveDrawingIdentity();
        if (!string.IsNullOrEmpty(doc)) entry["docName"] = Path.GetFileName(doc!);
      }
      catch {
        /* best-effort: docName is an optional field in the trace entry */
      }
      if (parameters != null && parameters.Count > 0)
      {
        entry["params"] = Summarize(parameters, 0);          // 人读摘要
        var raw = parameters.ToJsonString();
        if (raw.Length <= 8000) entry["paramsRaw"] = parameters.DeepClone();   // 回放用原始参数
        else entry["paramsTruncated"] = true;
      }

      Directory.CreateDirectory(TraceDirectory());
      lock (Sync)
      {
        File.AppendAllText(CurrentTraceFile(), entry.ToJsonString() + "\n", Utf8NoBom);
      }
      MaybeRunRetention();
    }
    catch {
      /* best-effort: trace recording must never affect the main operation */
    }
  }

  /// <summary>
  /// 心跳闸门：默认只放行"状态变化 / 每 5 分钟活性 / 失败"三条，其余直接丢弃（连文件都不碰）。
  /// CIVIL3D_TRACE_HEALTH=all 时全部放行（排查面板卡顿需要逐 3 秒证据时用）。
  /// </summary>
  /// <summary>
  /// 心跳"状态签名"：只取**稳定**字段。2026-12-05 实测踩坑——最初拿整包 resultJson 做 digest，
  /// 而 health 里带 palette/operations 这类每次都在变的字段，签名等于每次都不一样 →
  /// 心跳照样一条不漏地写（第一版实测 20 次心跳写了 20 行，规则形同虚设）。
  /// 现在的口径：连接状态 / 插件版本 / 构建号 / 宿主 / Civil 可用性 / 当前图纸。
  /// </summary>
  private static string HealthSignature(string? resultJson, string? docName)
  {
    try
    {
      var o = JsonNode.Parse(string.IsNullOrEmpty(resultJson) ? "{}" : resultJson) as JsonObject;
      var sb = new StringBuilder(160);
      foreach (var k in new[] { "connected", "pluginVersion", "buildStamp", "hostProduct", "civilAvailable", "civil3dVersion" })
        sb.Append(k).Append('=').Append(o?[k]?.ToString() ?? "").Append(';');
      sb.Append("doc=").Append(docName ?? "");
      return sb.ToString();
    }
    catch { return resultJson ?? ""; }
  }

  private static bool ShouldSkipHeartbeat(string method, string outcome, string? resultJson, JsonObject entry)
  {
    if (!string.Equals(method, "getCivil3DHealth", StringComparison.OrdinalIgnoreCase)) return false;
    if (string.Equals(Environment.GetEnvironmentVariable("CIVIL3D_TRACE_HEALTH"), "all", StringComparison.OrdinalIgnoreCase)) return false;

    var ok = string.Equals(outcome, "ok", StringComparison.OrdinalIgnoreCase);
    var docName = entry["docName"]?.ToString();
    var sig = HealthSignature(resultJson, docName);
    var now = DateTime.UtcNow;
    lock (Sync)
    {
      if (!ok)
      {
        _lastHealthWriteUtc = now;
        entry["heartbeat"] = "failure";    // 失败一定留证据
        return false;
      }
      if (!string.Equals(sig, _lastHealthSignature, StringComparison.Ordinal))
      {
        _lastHealthSignature = sig;
        _lastHealthWriteUtc = now;
        entry["heartbeat"] = "state-change";
        return false;
      }
      if (now - _lastHealthWriteUtc >= HealthActivityInterval)
      {
        _lastHealthWriteUtc = now;
        entry["heartbeat"] = "activity";   // 留着证明这段时间面板确实活着（引号会被 i18n 棘轮当成中文字面量）
        return false;
      }
      return true;
    }
  }

  private static void MaybeRunRetention()
  {
    var now = DateTime.UtcNow;
    lock (Sync)
    {
      if (now - _lastRetentionUtc < TimeSpan.FromHours(1)) return;
      _lastRetentionUtc = now;
    }
    // 不阻塞调用方：压缩/删除可能在慢盘上耗几百毫秒
    System.Threading.Tasks.Task.Run(() =>
    {
      try
      {
        TraceFiles.RunRetention(TraceDirectory(), DateTime.UtcNow,
          DaysSetting("CIVIL3D_TRACE_KEEP_DAYS", TraceFiles.DefaultKeepDays),
          DaysSetting("CIVIL3D_TRACE_GZIP_DAYS", TraceFiles.DefaultGzipDays));
      }
      catch { /* best-effort */ }
    });
  }

  /// <summary>把结果对象序列化成 JSON（回放对比用）；失败返回 null。</summary>
  public static string? SerializeResult(object? result)
  {
    try { return System.Text.Json.JsonSerializer.Serialize(result, ResultJsonOptions); } catch { return null; }
  }

  /// <summary>结果指纹：SHA1 前 12 位 + JSON 长度（判定"结果是否可复现"）。</summary>
  public static string DigestOf(string json)
  {
    try
    {
      using var sha = System.Security.Cryptography.SHA1.Create();
      var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(json));
      var hex = new StringBuilder();
      for (var i = 0; i < 6; i++) hex.Append(hash[i].ToString("x2"));
      return hex + ":" + json.Length;
    }
    catch { return "unknown"; }
  }

  private static string[] TodayLines()
  {
    var files = TraceFiles.ListDaily(TraceDirectory(), PluginTime.DateStamp(DateTime.UtcNow));
    var lines = new System.Collections.Generic.List<string>(1024);
    foreach (var f in files)
    {
      try { lines.AddRange(File.ReadAllLines(f)); }
      catch { /* 单个文件读失败不影响其它文件 */ }
    }
    return lines.ToArray();
  }

  public static List<JsonObject> Read(int limit, string? method, bool onlyFailed)
  {
    var list = new List<JsonObject>();
    var lines = TodayLines();
    for (var i = lines.Length - 1; i >= 0 && list.Count < limit; i--)
    {
      if (string.IsNullOrWhiteSpace(lines[i])) continue;
      JsonObject? obj = null;
      try { obj = JsonNode.Parse(lines[i]) as JsonObject; } catch {
        /* tolerance: a malformed trace line is skipped when replaying */
      }
      if (obj == null) continue;
      if (!string.IsNullOrEmpty(method))
      {
        var m = obj["method"]?.GetValue<string>();
        if (!string.Equals(m, method, StringComparison.OrdinalIgnoreCase)) continue;
      }
      if (onlyFailed)
      {
        var o = obj["outcome"]?.GetValue<string>();
        if (string.Equals(o, "ok", StringComparison.OrdinalIgnoreCase)) continue;
      }
      list.Add(obj);
    }
    list.Reverse();
    return list;
  }

  public static (int total, int failed, Dictionary<string, int> byMethod, Dictionary<string, int> byVerdict) Stats()
  {
    var byMethod = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var byVerdict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var total = 0; var failed = 0;
    foreach (var line in TodayLines())
    {
      if (string.IsNullOrWhiteSpace(line)) continue;
      JsonObject? obj = null;
      try { obj = JsonNode.Parse(line) as JsonObject; } catch {
        /* tolerance: a malformed trace line is skipped when replaying */
      }
      if (obj == null) continue;
      total++;
      var m = obj["method"]?.GetValue<string>() ?? "?";
      byMethod[m] = byMethod.TryGetValue(m, out var c) ? c + 1 : 1;
      if (!string.Equals(obj["outcome"]?.GetValue<string>(), "ok", StringComparison.OrdinalIgnoreCase)) failed++;
      // 2026-12-12 P3: 按 verdict 统计（老条目没这个字段 → “none”，与 unknown 分开：未知口径 vs 未验）
      var v = obj["verdict"]?.GetValue<string>() ?? "none";
      byVerdict[v] = byVerdict.TryGetValue(v, out var vc) ? vc + 1 : 1;
    }
    return (total, failed, byMethod, byVerdict);
  }

  /// <summary>2026-12-12 P3: 从结果体推 verdict。普通 ok 但没自证字段 → unknown，不再算“成功”。</summary>
  private static string? VerdictOf(string? outcome, string? resultJson)
  {
    if (!string.IsNullOrEmpty(outcome) && !string.Equals(outcome, "ok", StringComparison.OrdinalIgnoreCase)) return "fail";
    if (string.IsNullOrEmpty(resultJson)) return null;
    // 便宜闸门：结果体里根本没有 verified 键就不解析（大结果体解析有成本）
    if (resultJson.IndexOf("\"verified\"", StringComparison.Ordinal) < 0) return "unknown";
    try
    {
      var o = JsonNode.Parse(resultJson) as JsonObject;
      var v = o?["verified"];
      if (v != null && bool.TryParse(v.ToString(), out var b)) return b ? "pass" : "fail";
    }
    catch {
      /* 解析失败就是 unknown，不把异常当 verdict */
    }
    return "unknown";
  }

  private static JsonNode Summarize(JsonObject obj, int depth)
  {
    var outObj = new JsonObject();
    foreach (var kv in obj) outObj[kv.Key] = SummarizeValue(kv.Value, depth + 1);
    return outObj;
  }

  private static JsonNode? SummarizeValue(JsonNode? node, int depth)
  {
    switch (node)
    {
      case null:
        return null;
      case JsonArray arr:
        {
          var sample = new JsonArray();
          var i = 0;
          foreach (var item in arr)
          {
            if (i++ >= 3) break;
            sample.Add(SummarizeValue(item, depth + 1));
          }
          return new JsonObject { ["__count"] = arr.Count, ["sample"] = sample };
        }
      case JsonObject obj:
        return depth > 3
          ? (JsonNode)new JsonObject { ["__keys"] = string.Join(",", Keys(obj)) }
          : Summarize(obj, depth);
      case JsonValue value:
        {
          var text = value.ToJsonString();
          return text.Length > 120 ? JsonValue.Create(Truncate(text, 120)) : value.DeepClone();
        }
      default:
        return null;
    }
  }

  private static IEnumerable<string> Keys(JsonObject obj)
  {
    foreach (var kv in obj) yield return kv.Key;
  }

  private static string Truncate(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "…";
}
