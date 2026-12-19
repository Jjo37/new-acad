using System.Security.Cryptography;
using Civil3DMcpPlugin;

// 2026-12-20 (v1.21.0): ImageSharp 兜底解码回归。
// 黄金值 = ImageSharp 2.1.9 与 3.2.0 两个版本在同批 fixtures 上实测一致的像素输出（灰度 + RGB 的 sha256 前 16 位）。
// 以后升 ImageSharp / 改缩放逻辑 → 这里必须紧跟更新并重新确认为何变了（不能盲改数字）。
var fixturesDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "fixtures");
if (!Directory.Exists(fixturesDir)) fixturesDir = Path.Combine(Directory.GetCurrentDirectory(), "fixtures");

var golden = new Dictionary<string, string>
{
    ["f.png@1400"] = "97x61 ow=97 oh=61 gray=5C91A687EEBFF240 rgb=682DEDCC44413613",
    ["f.png@40"] = "40x25 ow=97 oh=61 gray=417E39A541D157CD rgb=CBFD15084E39D7A9",
    ["f.gif@1400"] = "97x61 ow=97 oh=61 gray=32F5F7D60CB77A4E rgb=2BFAB650E93583D5",
    ["f.gif@40"] = "40x25 ow=97 oh=61 gray=9CC2C9B13B6D6A4F rgb=96E809FA34AC8987",
    ["f.webp@1400"] = "97x61 ow=97 oh=61 gray=18D7CABF9D7AB042 rgb=01D45C6392C6EF6D",
    ["f.webp@40"] = "40x25 ow=97 oh=61 gray=5838384FE255CEAB rgb=2750781B493FCBE6",
    ["f.bmp@1400"] = "97x61 ow=97 oh=61 gray=5C91A687EEBFF240 rgb=682DEDCC44413613",
    ["f.bmp@40"] = "40x25 ow=97 oh=61 gray=0DF4F6325D91B8F9 rgb=39495D0BE1F59F70",
    ["f.tiff@1400"] = "97x61 ow=97 oh=61 gray=5C91A687EEBFF240 rgb=682DEDCC44413613",
    ["f.tiff@40"] = "40x25 ow=97 oh=61 gray=0DF4F6325D91B8F9 rgb=39495D0BE1F59F70",
    ["f.jpg@1400"] = "97x61 ow=97 oh=61 gray=635A1675512C2F83 rgb=71C47DE1F6F7E9C3",
    ["f.jpg@40"] = "40x25 ow=97 oh=61 gray=8F8486E38C03DC08 rgb=E454ED76F99CE561",
    ["f_renamed.tiff@1400"] = "97x61 ow=97 oh=61 gray=18D7CABF9D7AB042 rgb=01D45C6392C6EF6D",
    ["f_renamed.tiff@40"] = "40x25 ow=97 oh=61 gray=5838384FE255CEAB rgb=2750781B493FCBE6",
};

int pass = 0, fail = 0;
foreach (var kv in golden)
{
    var parts = kv.Key.Split('@');
    var file = Path.Combine(fixturesDir, parts[0]);
    var maxSide = int.Parse(parts[1]);
    try
    {
        if (!File.Exists(file)) throw new Exception("fixture missing: " + file);
        var r = TraceDecode.LoadGrayViaImageSharp(file, maxSide);
        using var sha = SHA256.Create();
        var g = Convert.ToHexString(sha.ComputeHash(r.Gray))[..16];
        var c = Convert.ToHexString(sha.ComputeHash(r.Rgb))[..16];
        var got = $"{r.W}x{r.H} ow={r.OW} oh={r.OH} gray={g} rgb={c}";
        if (got == kv.Value) { Console.WriteLine("PASS | " + kv.Key); pass++; }
        else { Console.WriteLine("FAIL | " + kv.Key + "  got: " + got + "  want: " + kv.Value); fail++; }
    }
    catch (Exception ex)
    {
        Console.WriteLine("FAIL | " + kv.Key + "  (" + ex.Message + ")");
        fail++;
    }
}
Console.WriteLine("\n合计: " + pass + " passed, " + fail + " failed");
return fail == 0 ? 0 : 1;
