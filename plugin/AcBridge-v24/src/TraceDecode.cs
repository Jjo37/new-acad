using SixLabors.ImageSharp.Processing;

namespace Civil3DMcpPlugin;

/// <summary>
/// 2026-12-20 (v1.21.0): 图片描摹的 ImageSharp 兜底解码，从 TraceCommands 抽出来 —— 零 Autodesk 依赖，
/// 好在无 CAD 的机器上跑常驻回归（tests/TraceDecodeTests）。
/// 为什么要有这层：ImageSharp 2.1.9 → 3.2.0 升完只做过一次性 harness 对比，没有留在仓库里；
/// 下次再升 ImageSharp（或改解码参数）就没人兜底了。
/// 行为约定（与 GDI+/WIC 两档一致）：返回灰度 + RGB + 尺寸，按 maxSide 等比缩放（只缩不放，四舍五入到 1px 下限）。
/// </summary>
public static class TraceDecode
{
  public static (byte[] Gray, byte[] Rgb, int W, int H, int OW, int OH) LoadGrayViaImageSharp(string full, int maxSide)
  {
    using var img = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Bgra32>(full);
    var ow = img.Width; var oh = img.Height;
    var scale = Math.Min(1.0, (double)maxSide / Math.Max(ow, oh));
    var w = Math.Max(1, (int)Math.Round(ow * scale));
    var h = Math.Max(1, (int)Math.Round(oh * scale));
    SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Bgra32> work = img;
    if (w != ow || h != oh) work = img.Clone(x => x.Resize(w, h));
    try
    {
      var px = new byte[w * h * 4];
      work.CopyPixelDataTo(px);
      var gray = new byte[w * h];
      var rgb = new byte[w * h * 3];
      for (var i = 0; i < w * h; i++)
      {
        var o = i * 4;   // Bgra32: B,G,R,A
        rgb[i * 3] = px[o + 2]; rgb[i * 3 + 1] = px[o + 1]; rgb[i * 3 + 2] = px[o];
        gray[i] = (byte)((px[o + 2] * 299 + px[o + 1] * 587 + px[o] * 114) / 1000);
      }
      return (gray, rgb, w, h, ow, oh);
    }
    finally { if (!ReferenceEquals(work, img)) work.Dispose(); }
  }
}
