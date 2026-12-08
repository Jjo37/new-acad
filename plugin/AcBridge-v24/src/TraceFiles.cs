using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>
/// 2026-12-05（Bro 拍板）: trace 文件的轮转/压缩/清理 —— **不依赖 AutoCAD**，所以能单测。
///
/// 背景（实测）：面板每 3 秒问一次 getCivil3DHealth，一问写一行 trace。2026-12-04 一天
/// 79,881 行 / 72 MB，其中 79,599 行是心跳（99.6%），真实操作只有 282 行；11-30 那天 232 MB。
/// 真错误被淹在心跳里，磁盘天天白涨，客户机器上也会堆。策略：
///   · 心跳降噪（在 OperationTrace 里做）：不写常规心跳，只写状态变化 + 每 5 分钟一条活性；
///   · 单文件上限：超过 maxBytes 滚到 trace-YYYYMMDD-2.jsonl（防批量任务把单文件撑到解析不动）；
///   · 压缩/清理：超过 gzipDays 压成 .jsonl.gz，超过 keepDays 删除。
/// </summary>
public static class TraceFiles
{
  public const long DefaultMaxBytes = 20L * 1024 * 1024;   // 20 MB
  public const int DefaultGzipDays = 3;
  public const int DefaultKeepDays = 14;

  // trace-20261205.jsonl / trace-20261205-2.jsonl / ....jsonl.gz
  private static readonly Regex TraceName = new(@"^trace-(\d{8})(?:-(\d+))?\.jsonl(\.gz)?$", RegexOptions.Compiled);

  public static string BaseName(string dateStamp) => "trace-" + dateStamp + ".jsonl";

  /// <summary>某一天的全部文件（base 在前，随后按 -2/-3… 数字升序）。</summary>
  public static List<string> ListDaily(string dir, string dateStamp)
  {
    var result = new List<string>();
    if (!Directory.Exists(dir)) return result;
    var basePath = Path.Combine(dir, BaseName(dateStamp));
    if (File.Exists(basePath)) result.Add(basePath);
    var numbered = new List<(int N, string Path)>();
    foreach (var f in Directory.GetFiles(dir, "trace-" + dateStamp + "-*.jsonl"))
    {
      var m = TraceName.Match(Path.GetFileName(f));
      if (!m.Success) continue;
      if (!int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) continue;
      numbered.Add((n, f));
    }
    numbered.Sort((a, b) => a.N.CompareTo(b.N));
    foreach (var it in numbered) result.Add(it.Path);
    return result;
  }

  /// <summary>
  /// 下一个可写文件：**只往后写，绝不回头补旧文件**。
  /// 顺序：base → -2 → -3 …；当前最后一个是没满的就写它，满了就新建 N+1。
  ///
  /// 2026-12-05 实测踩坑：第一版"找第一个没写满的文件"会回头往 -3 里补写，
  /// 而 -6 里已经有更晚的条目 —— 文件顺序与时间顺序错位，Read()「取最近 N 条」就会漏新记录。
  /// 日志是给人按时间翻的，顺序比空间省一点重要得多。
  /// </summary>
  public static string NextWritableFile(string dir, string dateStamp, long maxBytes)
  {
    var cap = maxBytes > 0 ? maxBytes : DefaultMaxBytes;
    var basePath = Path.Combine(dir, BaseName(dateStamp));
    if (!File.Exists(basePath)) return basePath;
    var highestN = 1;
    var highestPath = basePath;
    for (var n = 2; n < 1000; n++)
    {
      var p = Path.Combine(dir, "trace-" + dateStamp + "-" + n.ToString(CultureInfo.InvariantCulture) + ".jsonl");
      if (!File.Exists(p)) break;
      highestN = n;
      highestPath = p;
    }
    if (LengthOf(highestPath) < cap) return highestPath;
    return Path.Combine(dir, "trace-" + dateStamp + "-" + (highestN + 1).ToString(CultureInfo.InvariantCulture) + ".jsonl");
  }

  private static long LengthOf(string path)
  {
    try { return new FileInfo(path).Length; } catch { return 0; }
  }

  /// <summary>
  /// 压缩与清理。keepDays/gzipDays 传负数表示"关闭该档"。
  /// 只处理 trace-*.jsonl / trace-*.jsonl.gz，且**不碰当天正在写的文件**（按最后写入时间判断）。
  /// </summary>
  public static void RunRetention(string dir, DateTime nowUtc, int keepDays, int gzipDays)
  {
    if (!Directory.Exists(dir)) return;
    foreach (var f in Directory.GetFiles(dir, "trace-*"))
    {
      var name = Path.GetFileName(f);
      if (!TraceName.IsMatch(name)) continue;
      try
      {
        var ageDays = (nowUtc - File.GetLastWriteTimeUtc(f)).TotalDays;
        if (keepDays >= 0 && ageDays > keepDays)
        {
          File.Delete(f);
          continue;
        }
        if (gzipDays >= 0 && ageDays > gzipDays && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
          GzipInPlace(f);
        }
      }
      catch
      {
        /* best-effort：单个文件失败不影响其它文件，更不能影响主流程 */
      }
    }
  }

  private static void GzipInPlace(string path)
  {
    var gz = path + ".gz";
    using (var input = File.OpenRead(path))
    using (var output = File.Create(gz))
    using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
    {
      input.CopyTo(gzip);
    }
    File.Delete(path);
  }
}
