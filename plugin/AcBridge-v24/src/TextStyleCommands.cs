using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.GraphicsInterface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Text style inspection / font switching (2026-12-05).
///
/// The panel AI needed to make Chinese render in a drawing whose styles use
/// Arial / Arial Narrow / Calibri, but there was no text-style API at all:
/// getStyle('textStyle') answered "unsupported style object type".
/// </summary>
internal static class TextStyleCommands
{
  public static Task<object?> ListTextStylesAsync(JsonObject? parameters)
  {
    var withUsage = PluginRuntime.GetOptionalBool(parameters, "withUsage") ?? true;
    var maxEntities = PluginRuntime.GetOptionalInt(parameters, "maxEntities") ?? 200000;

    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var rows = FontAudit.ListTextStyles(database, transaction);
      Dictionary<string, FontAudit.StyleUsage>? usage = null;
      var scanned = 0;
      var truncated = false;
      if (withUsage)
        usage = FontAudit.CollectUsage(database, transaction, maxEntities, out scanned, out truncated);

      var styles = rows.Select(row =>
      {
        FontAudit.StyleUsage? u = null;
        if (usage != null) usage.TryGetValue(row.Name, out u);
        var kind = row.IsTtf ? "ttf" : (row.Primary != null ? "shx" : (row.TypeFace != null ? "ttf" : "unknown"));
        var missing = new List<string>();
        if (!row.PrimaryResolved) missing.Add(row.Primary ?? "");
        if (!row.BigFontResolved) missing.Add(row.BigFont ?? "");
        if (!row.TypeFaceResolved) missing.Add(row.TypeFace ?? "");
        return new Dictionary<string, object?>
        {
          ["name"] = row.Name,
          ["kind"] = kind,
          ["font"] = row.Primary,
          ["bigFont"] = row.BigFont,
          ["typeFace"] = row.TypeFace,
          ["height"] = row.Height,
          ["widthFactor"] = row.WidthFactor,
          ["resolved"] = row.PrimaryResolved && row.BigFontResolved && row.TypeFaceResolved,
          ["missing"] = missing.Where(m => !string.IsNullOrEmpty(m)).ToList(),
          ["usedByTexts"] = u?.Count ?? 0,
          ["hasNonAscii"] = u?.HasNonAscii ?? false,
        };
      }).ToList();

      return new Dictionary<string, object?>
      {
        ["count"] = styles.Count,
        ["missingCount"] = styles.Count(s => !(bool)(s["resolved"] ?? false)),
        ["withUsage"] = withUsage,
        ["scannedEntities"] = scanned,
        ["scanTruncated"] = truncated,
        ["styles"] = styles,
        ["hint"] = styles.Count == 0
          ? "The drawing has no text styles (unexpected)."
          : "For Chinese text use font='gbcbig.shx' as bigFont with an SHX primary, or typeFace='SimSun' for a TrueType style. Check resolved/missing before saving.",
      };
    });
  }

  public static Task<object?> SetTextStyleFontAsync(JsonObject? parameters)
  {
    var styleName = PluginRuntime.GetRequiredString(parameters, "styleName");
    var font = PluginRuntime.GetOptionalString(parameters, "font");
    var typeFace = PluginRuntime.GetOptionalString(parameters, "typeFace");
    var bigFont = PluginRuntime.GetOptionalString(parameters, "bigFont");
    var widthFactor = PluginRuntime.GetOptionalDouble(parameters, "widthFactor");
    var height = PluginRuntime.GetOptionalDouble(parameters, "height");
    var requireResolved = PluginRuntime.GetOptionalBool(parameters, "requireResolved") ?? true;

    if (font == null && typeFace == null && bigFont == null && widthFactor == null && height == null)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "At least one of font, typeFace, bigFont, widthFactor, height is required.");

    return CivilExecution.WriteAsync<object?>((doc, database, transaction) =>
    {
      var textStyleTable = (TextStyleTable)transaction.GetObject(database.TextStyleTableId, OpenMode.ForRead);
      ObjectId styleId = ObjectId.Null;
      var names = new List<string>();
      foreach (ObjectId id in textStyleTable)
      {
        var rec = (TextStyleTableRecord)transaction.GetObject(id, OpenMode.ForRead);
        names.Add(rec.Name ?? "");
        if (string.Equals(rec.Name, styleName, StringComparison.OrdinalIgnoreCase))
        {
          styleId = id;
          break;
        }
      }
      if (styleId.IsNull)
      {
        var similar = names.Where(n => n.IndexOf(styleName, StringComparison.OrdinalIgnoreCase) >= 0).Take(10).ToList();
        if (similar.Count == 0) similar = names.Take(10).ToList();
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"Text style '{styleName}' not found. Available styles: {string.Join(", ", similar)}");
      }

      var style = (TextStyleTableRecord)transaction.GetObject(styleId, OpenMode.ForWrite);
      var before = Snapshot(style, database);

      if (font != null)
      {
        if (font.EndsWith(".shx", StringComparison.OrdinalIgnoreCase))
        {
          style.FileName = font;
        }
        else
        {
          var face = font;
          if (face.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || face.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
            face = Path.GetFileNameWithoutExtension(face);
          style.FileName = "";
          style.BigFontFileName = "";
          style.Font = new FontDescriptor(face, false, false, 0, 2);
        }
      }
      if (typeFace != null)
      {
        style.FileName = "";
        style.BigFontFileName = "";
        style.Font = new FontDescriptor(typeFace, false, false, 0, 2);
      }
      if (bigFont != null) style.BigFontFileName = bigFont;
      if (widthFactor.HasValue)
      {
        if (widthFactor.Value <= 0)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "widthFactor must be greater than zero.");
        style.XScale = widthFactor.Value;
      }
      if (height.HasValue)
      {
        if (height.Value < 0)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "height must be greater than or equal to zero (0 = variable height).");
        style.TextSize = height.Value;
      }

      var after = Snapshot(style, database);
      var checks = new Dictionary<string, object?>();
      var allVerified = true;
      if (font != null)
      {
        var afterFace = (string?)after["typeFace"] ?? "";
        bool ok;
        if (font.EndsWith(".shx", StringComparison.OrdinalIgnoreCase))
        {
          ok = string.Equals((string?)after["font"], font, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
          var want = Path.GetFileNameWithoutExtension(font);
          // TrueType family names are localized by AutoCAD (SimSun -> 宋体), so
          // compare "both faces resolve to an installed font" as well as literal equality.
          ok = string.Equals(afterFace, want, StringComparison.OrdinalIgnoreCase)
            || (FontAudit.TtfInstalled(afterFace) && FontAudit.TtfInstalled(want));
        }
        checks["font"] = ok;
        allVerified &= ok;
      }
      if (typeFace != null)
      {
        var afterFace = (string?)after["typeFace"] ?? "";
        var ok = string.Equals(afterFace, typeFace, StringComparison.OrdinalIgnoreCase)
              || (FontAudit.TtfInstalled(afterFace) && FontAudit.TtfInstalled(typeFace));
        checks["typeFace"] = ok;
        allVerified &= ok;
      }
      if (bigFont != null)
      {
        var ok = string.Equals((string?)after["bigFont"], bigFont, StringComparison.OrdinalIgnoreCase);
        checks["bigFont"] = ok;
        allVerified &= ok;
      }
      if (widthFactor.HasValue)
      {
        var ok = Math.Abs((double)(after["widthFactor"] ?? 0.0) - widthFactor.Value) <= 1e-9;
        checks["widthFactor"] = ok;
        allVerified &= ok;
      }
      if (height.HasValue)
      {
        var ok = Math.Abs((double)(after["height"] ?? 0.0) - height.Value) <= 1e-9;
        checks["height"] = ok;
        allVerified &= ok;
      }

      var resolved = (bool)(after["resolved"] ?? false);
      if (requireResolved && !resolved)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Text style '{styleName}' now references a font that is not installed ({string.Join(", ", after["missing"] as List<string> ?? new List<string>())}). The change was rolled back. Install the font, or pass requireResolved:false to force it.");
      }

      var usage = FontAudit.CollectUsage(database, transaction, 200000, out var scanned, out var truncated);
      usage.TryGetValue(styleName, out var styleUsage);

      return new Dictionary<string, object?>
      {
        ["styleName"] = styleName,
        ["before"] = before,
        ["after"] = after,
        ["verified"] = allVerified,
        ["checks"] = checks,
        ["resolved"] = resolved,
        ["affectedTexts"] = styleUsage?.Count ?? 0,
        ["affectedHasNonAscii"] = styleUsage?.HasNonAscii ?? false,
        ["scannedEntities"] = scanned,
        ["scanTruncated"] = truncated,
      };
    });
  }

  private static Dictionary<string, object?> Snapshot(TextStyleTableRecord style, Database database)
  {
    string typeFace = "";
    try { typeFace = style.Font.TypeFace ?? ""; } catch { /* optional typeface property */ }
    var fileName = style.FileName ?? "";
    var bigFont = style.BigFontFileName ?? "";
    var isTtf = fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
             || fileName.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)
             || fileName.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);
    var missing = new List<string>();
    bool resolved;
    if (isTtf || fileName.Length == 0)
    {
      resolved = typeFace.Length > 0 && FontAudit.TtfInstalled(typeFace);
      if (!resolved) missing.Add(typeFace.Length > 0 ? typeFace : fileName);
    }
    else
    {
      resolved = FontAudit.ResolveFont(fileName, database) != null;
      if (!resolved) missing.Add(fileName);
    }
    if (bigFont.Length > 0 && FontAudit.ResolveFont(bigFont, database) == null)
    {
      resolved = false;
      missing.Add(bigFont);
    }
    return new Dictionary<string, object?>
    {
      ["font"] = fileName.Length == 0 ? null : fileName,
      ["bigFont"] = bigFont.Length == 0 ? null : bigFont,
      ["typeFace"] = typeFace.Length == 0 ? null : typeFace,
      ["height"] = style.TextSize,
      ["widthFactor"] = style.XScale,
      ["resolved"] = resolved,
      ["missing"] = missing,
    };
  }
}
