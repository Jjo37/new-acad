using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Civil3DMcpPlugin;

// 2026-12-05: trace 轮转 / 压缩 / 清理 的单测（假时钟 + 假文件，不碰 CAD）
var pass = 0;
var fail = 0;
void T(string name, Action body)
{
  try { body(); Console.WriteLine("PASS | " + name); pass++; }
  catch (Exception ex) { Console.WriteLine("FAIL | " + name + "  (" + ex.Message + ")"); fail++; }
}
void Eq<Tv>(Tv expected, Tv actual, string what)
{
  if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
}

var root = Path.Combine(Path.GetTempPath(), "trace-rot-" + Guid.NewGuid().ToString("N").Substring(0, 8));
Directory.CreateDirectory(root);
const string Day = "20261205";

try
{
  T("empty dir -> base file", () =>
  {
    Eq(Path.Combine(root, "trace-20261205.jsonl"), TraceFiles.NextWritableFile(root, Day, 100), "first file");
  });

  T("base under cap is reused", () =>
  {
    File.WriteAllText(Path.Combine(root, "trace-20261205.jsonl"), new string('a', 10));
    Eq(Path.Combine(root, "trace-20261205.jsonl"), TraceFiles.NextWritableFile(root, Day, 100), "reuse");
  });

  T("base at/over cap rolls to -2", () =>
  {
    File.WriteAllText(Path.Combine(root, "trace-20261205.jsonl"), new string('a', 120));
    Eq(Path.Combine(root, "trace-20261205-2.jsonl"), TraceFiles.NextWritableFile(root, Day, 100), "roll-2");
  });

  T("-2 takes writes until it is full, then -3", () =>
  {
    File.WriteAllText(Path.Combine(root, "trace-20261205-2.jsonl"), new string('b', 20));
    Eq(Path.Combine(root, "trace-20261205-2.jsonl"), TraceFiles.NextWritableFile(root, Day, 100), "still -2");
    File.WriteAllText(Path.Combine(root, "trace-20261205-2.jsonl"), new string('b', 120));
    Eq(Path.Combine(root, "trace-20261205-3.jsonl"), TraceFiles.NextWritableFile(root, Day, 100), "roll-3");
  });

  T("never back-fills an older file (order stays chronological)", () =>
  {
    // base 满了、-2 没满、-3 已满 —— 旧实现会回头写 -2（时间顺序错乱），新实现只往后写 -4
    var dir2 = Path.Combine(root, "order");
    Directory.CreateDirectory(dir2);
    File.WriteAllText(Path.Combine(dir2, "trace-20261205.jsonl"), new string('a', 200));
    File.WriteAllText(Path.Combine(dir2, "trace-20261205-2.jsonl"), new string('b', 10));
    File.WriteAllText(Path.Combine(dir2, "trace-20261205-3.jsonl"), new string('c', 200));
    Eq(Path.Combine(dir2, "trace-20261205-4.jsonl"), TraceFiles.NextWritableFile(dir2, Day, 100), "append forward only");
  });

  T("ListDaily: base first, then numeric order", () =>
  {
    File.WriteAllText(Path.Combine(root, "trace-20261205-3.jsonl"), "c");
    var list = TraceFiles.ListDaily(root, Day).Select(Path.GetFileName).ToArray();
    Eq("trace-20261205.jsonl,trace-20261205-2.jsonl,trace-20261205-3.jsonl", string.Join(",", list), "order");
  });

  T("ListDaily ignores other days and non-trace files", () =>
  {
    File.WriteAllText(Path.Combine(root, "trace-20261204.jsonl"), "x");
    File.WriteAllText(Path.Combine(root, "notes.txt"), "x");
    File.WriteAllText(Path.Combine(root, "trace-20261205.jsonl.gz"), "x");
    var list = TraceFiles.ListDaily(root, Day).Select(Path.GetFileName).ToArray();
    Eq(3, list.Length, "only today's jsonl: " + string.Join(",", list));
    File.Delete(Path.Combine(root, "trace-20261204.jsonl"));
    File.Delete(Path.Combine(root, "notes.txt"));
    File.Delete(Path.Combine(root, "trace-20261205.jsonl.gz"));
  });

  T("retention: >gzipDays compresses, >keepDays deletes, fresh stays", () =>
  {
    var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    var dir = Path.Combine(root, "ret");
    Directory.CreateDirectory(dir);

    string Make(string name, int ageDays, string body)
    {
      var p = Path.Combine(dir, name);
      File.WriteAllText(p, body);
      File.SetLastWriteTimeUtc(p, now.AddDays(-ageDays));
      return p;
    }

    var fresh = Make("trace-20261205.jsonl", 0, "fresh-body");
    var old = Make("trace-20261202.jsonl", 4, "old-body-should-gzip");
    var ancient = Make("trace-20261101.jsonl", 40, "ancient-body-should-vanish");

    TraceFiles.RunRetention(dir, now, keepDays: 14, gzipDays: 3);

    if (!File.Exists(fresh)) throw new Exception("fresh file must stay");
    if (File.Exists(old)) throw new Exception("old file should be gzipped away");
    if (!File.Exists(old + ".gz")) throw new Exception("old file should exist as .gz");
    if (File.Exists(ancient)) throw new Exception("ancient file should be deleted");

    using var fs = File.OpenRead(old + ".gz");
    using var gz = new GZipStream(fs, CompressionMode.Decompress);
    using var sr = new StreamReader(gz, Encoding.UTF8);
    Eq("old-body-should-gzip", sr.ReadToEnd(), "gzip content");
  });

  T("retention with negative days disables that stage", () =>
  {
    var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    var dir = Path.Combine(root, "ret2");
    Directory.CreateDirectory(dir);
    var p = Path.Combine(dir, "trace-20261101.jsonl");
    File.WriteAllText(p, "keep-me");
    File.SetLastWriteTimeUtc(p, now.AddDays(-40));
    TraceFiles.RunRetention(dir, now, keepDays: -1, gzipDays: -1);
    if (!File.Exists(p)) throw new Exception("disabled retention must not touch files");
  });
}
finally
{
  try { Directory.Delete(root, true); } catch { /* test temp dir cleanup */ }
}

Console.WriteLine("\n合计: " + pass + " passed, " + fail + " failed");
return fail == 0 ? 0 : 1;
