using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>
/// B1.3：操作日志查询口（日志由 OperationTrace 落盘；注意与图像描摹的 TraceCommands 无关系）。
///   readTrace {limit?, method?, onlyFailed?} → 最近 N 条（倒序取、正序返回）
///   traceStats {}                            → 今日汇总（总数/失败数/按方法）
/// </summary>
public static class TraceQueryCommands
{
  public static Task<object?> ReadTraceAsync(JsonObject? parameters)
  {
    var limit = PluginRuntime.GetOptionalInt(parameters, "limit") ?? 50;
    if (limit <= 0 || limit > 5000) limit = 50;
    var method = PluginRuntime.GetOptionalString(parameters, "method");
    var onlyFailed = PluginRuntime.GetOptionalBool(parameters, "onlyFailed") ?? false;

    var entries = OperationTrace.Read(limit, method, onlyFailed);
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["count"] = entries.Count,
      ["file"] = OperationTrace.CurrentTraceFile(),
      ["entries"] = entries,
    });
  }

  public static Task<object?> TraceStatsAsync(JsonObject? parameters)
  {
    var (total, failed, byMethod, byVerdict) = OperationTrace.Stats();
    var byMethodOut = new Dictionary<string, object?>();
    foreach (var kv in byMethod) byMethodOut[kv.Key] = kv.Value;

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["file"] = OperationTrace.CurrentTraceFile(),
      ["total"] = total,
      ["failed"] = failed,
      ["byVerdict"] = byVerdict,
      ["note"] = "verdict: pass=回读核对过 / fail=outcome 失败或 verified=false / unknown=ok 但没有自证字段 / none=旧条目无 verdict 字段。total 不等于 pass+fail+unknown，不要用 ok 冒充成功",
      ["byMethod"] = byMethodOut,
    });
  }
}
