using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>
/// One text-bearing object found by <see cref="TextTargets.Collect"/>.
/// Covers model/paper space text, block attributes and (optionally) text stored
/// inside block definitions. Keep this as the single enumerator for listTexts,
/// uniqueTexts and replaceTexts so the three methods cannot drift apart.
/// </summary>
internal sealed class TextTarget
{
  public ObjectId Id;
  public string Handle = "";
  public string Kind = "";          // DBText | MText | AttributeReference | AttributeDefinition
  public string RxClass = "";       // AcDbText / AcDbMText / AcDbAttribute ...
  public string Layer = "";
  public string TextStyle = "";
  public string Text = "";          // plain text (MText.Text, not Contents)
  public string RawText = "";       // MText.Contents (formatting codes included)
  public bool HasFormatting;        // MText contents differ from plain text
  public Point3d Position;
  public double Rotation;
  public double Height;
  public string Context = "modelspace";   // modelspace | layout:<name> | blockAttribute | blockDefinition
  public string? BlockName;
  public string? ParentHandle;
  public string? Tag;

  public bool IsMText => Kind == "MText" || Kind == "MLeader";
  public bool IsAttribute => Kind == "AttributeReference" || Kind == "AttributeDefinition";

  public Dictionary<string, object?> ToDictionary()
  {
    var d = new Dictionary<string, object?>
    {
      ["handle"] = Handle,
      ["type"] = RxClass,
      ["kind"] = Kind,
      ["layer"] = Layer,
      ["style"] = TextStyle,
      ["text"] = Text,
      ["height"] = Height,
      ["position"] = new Dictionary<string, object?>
      {
        ["x"] = Position.X,
        ["y"] = Position.Y,
        ["z"] = Position.Z,
      },
      ["rotation"] = Rotation,
      ["context"] = Context,
    };
    if (BlockName != null) d["blockName"] = BlockName;
    if (ParentHandle != null) d["parentHandle"] = ParentHandle;
    if (Tag != null) d["tag"] = Tag;
    if (HasFormatting) d["hasFormatting"] = true;
    return d;
  }
}

internal static class TextTargets
{
  internal sealed class Options
  {
    public string? LayerFilter;
    public Regex? Pattern;
    public (double X1, double Y1, double X2, double Y2)? Bbox;
    public bool IncludeBlockAttributes = true;
    public bool IncludeBlockDefinitions;
    public HashSet<string>? KindFilter;   // text | mtext | attribute
  }

  /// <summary>Convert a plain text value to MText.Contents (newlines become \P).</summary>
  internal static string ToMTextContents(string value)
  {
    var s = (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
    return s.IndexOf('\n') >= 0 ? s.Replace("\n", "\\P") : s;
  }

  public static List<TextTarget> Collect(
    Database database,
    Transaction transaction,
    Options options,
    out Dictionary<string, int> matchedLayers,
    out int scanned,
    out int blockDefinitionTextsOmitted)
  {
    var found = new List<TextTarget>();
    matchedLayers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    scanned = 0;
    blockDefinitionTextsOmitted = 0;

    var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
    foreach (ObjectId btrId in blockTable)
    {
      BlockTableRecord btr;
      try { btr = (BlockTableRecord)transaction.GetObject(btrId, OpenMode.ForRead); }
      catch { continue; }

      if (btr.IsLayout)
      {
        var context = string.Equals(btr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase)
          ? "modelspace"
          : "layout:" + btr.Name;
        foreach (ObjectId entId in btr)
        {
          scanned++;
          var dxfName = SafeDxfName(entId);
          if (dxfName == "INSERT")
          {
            if (!options.IncludeBlockAttributes) continue;
            try
            {
              var br = transaction.GetObject(entId, OpenMode.ForRead) as BlockReference;
              if (br != null) AddBlockAttributes(br, transaction, options, found, matchedLayers, context);
            }
            catch { /* skip unreadable/missing block reference in the scan */ }
            continue;
          }
          if (!IsTextCandidate(dxfName)) continue;

          Entity? ent;
          try { ent = transaction.GetObject(entId, OpenMode.ForRead) as Entity; }
          catch { continue; }
          if (ent == null) continue;
          AddEntity(entId, ent, transaction, options, found, matchedLayers, context, null, null, null);
        }
      }
      else if (options.IncludeBlockDefinitions)
      {
        foreach (ObjectId entId in btr)
        {
          scanned++;
          if (!IsTextCandidate(SafeDxfName(entId))) continue;
          Entity? ent;
          try { ent = transaction.GetObject(entId, OpenMode.ForRead) as Entity; }
          catch { continue; }
          if (ent == null) continue;
          AddEntity(entId, ent, transaction, options, found, matchedLayers, "blockDefinition", btr.Name, null, null);
        }
      }
      else
      {
        // 2026-12-09: block-definition text stays opt-in (editing it changes every
        // insertion of that block), but the omission must be visible. Count what we
        // are NOT returning, so the response can say so instead of looking complete.
        // scanned is deliberately left untouched: this pass must not move the
        // replaceTexts maxScan budget for a write that used to fit.
        foreach (ObjectId entId in btr)
        {
          if (IsTextCandidate(SafeDxfName(entId))) blockDefinitionTextsOmitted++;
        }
      }
    }

    return found;
  }

  /// <summary>
  /// Machine-readable answer to "what did this call actually look at?".
  /// matched* counts the text objects this call returned (after filters);
  /// blockDefinitionTextsOmitted counts text inside block definitions that was
  /// deliberately NOT scanned.
  /// </summary>
  internal static Dictionary<string, object?> DescribeScope(
    List<TextTarget> targets,
    Options options,
    int blockDefinitionTextsOmitted)
  {
    var model = 0;
    var paper = 0;
    var attributes = 0;
    var definitions = 0;
    foreach (var t in targets)
    {
      switch (t.Context)
      {
        case "modelspace": model++; break;
        case "blockAttribute": attributes++; break;
        case "blockDefinition": definitions++; break;
        default: paper++; break;
      }
    }

    return new Dictionary<string, object?>
    {
      ["matchedModelSpace"] = model,
      ["matchedPaperSpace"] = paper,
      ["matchedBlockAttributes"] = attributes,
      ["matchedBlockDefinitions"] = definitions,
      ["blockDefinitionTextsOmitted"] = blockDefinitionTextsOmitted,
      ["includeBlockDefinitions"] = options.IncludeBlockDefinitions,
      ["note"] = "matched* counts what this call returned after filters. blockDefinitionTextsOmitted counts text inside block definitions that was NOT scanned because includeBlockDefinitions is false; editing those changes every insertion of the block, so it stays opt-in.",
    };
  }

  /// <summary>
  /// Hint that must fire whenever a class of text was skipped - even when the call
  /// otherwise succeeded. Silence here was the 2026-12-05 bug: the panel AI reported
  /// "all translated" while 581 title-block / curve-table strings inside block
  /// definitions were never looked at.
  /// </summary>
  internal static string? OmittedHint(int omitted, bool includeBlockDefinitions)
  {
    if (includeBlockDefinitions || omitted <= 0) return null;
    return "blockDefinitionTextsOmitted=" + omitted + " text object(s) are inside block definitions and were not scanned; pass includeBlockDefinitions:true to include them (that edits every insertion of that block).";
  }

  internal static string? JoinHints(params string?[] hints)
  {
    var parts = new List<string>();
    foreach (var h in hints)
    {
      if (!string.IsNullOrWhiteSpace(h)) parts.Add(h!);
    }
    return parts.Count == 0 ? null : string.Join(" ", parts);
  }

  private static string? SafeDxfName(ObjectId id)
  {
    try { return id.ObjectClass.DxfName; }
    catch { return null; }
  }

  private static bool IsTextCandidate(string? dxfName)
  {
    return string.Equals(dxfName, "TEXT", StringComparison.OrdinalIgnoreCase)
      || string.Equals(dxfName, "MTEXT", StringComparison.OrdinalIgnoreCase)
      || string.Equals(dxfName, "ATTRIB", StringComparison.OrdinalIgnoreCase)
      || string.Equals(dxfName, "ATTDEF", StringComparison.OrdinalIgnoreCase)
      || string.Equals(dxfName, "MULTILEADER", StringComparison.OrdinalIgnoreCase)
      || string.Equals(dxfName, "MLEADER", StringComparison.OrdinalIgnoreCase);
  }

  private static void AddBlockAttributes(
    BlockReference br,
    Transaction transaction,
    Options options,
    List<TextTarget> found,
    Dictionary<string, int> matchedLayers,
    string context)
  {
    if (!options.IncludeBlockAttributes) return;
    AttributeCollection attributes;
    try { attributes = br.AttributeCollection; }
    catch { return; }

    foreach (ObjectId attId in attributes)
    {
      AttributeReference? att;
      try { att = transaction.GetObject(attId, OpenMode.ForRead) as AttributeReference; }
      catch { continue; }
      if (att == null) continue;

      AddEntity(attId, att, transaction, options, found, matchedLayers,
        "blockAttribute", br.Name, br.Handle.ToString(), att.Tag);
    }
  }

  private static void AddEntity(
    ObjectId id,
    Entity ent,
    Transaction transaction,
    Options options,
    List<TextTarget> found,
    Dictionary<string, int> matchedLayers,
    string context,
    string? blockName,
    string? parentHandle,
    string? tag)
  {
    var target = Build(id, ent, context);
    if (target == null) return;
    target.BlockName = blockName;
    target.ParentHandle = parentHandle;
    target.Tag = tag;

    if (!string.IsNullOrEmpty(options.LayerFilter) &&
        target.Layer.IndexOf(options.LayerFilter!, StringComparison.OrdinalIgnoreCase) < 0) return;

    if (options.KindFilter != null)
    {
      var kindKey = target.Kind == "MLeader" ? "mleader" : (target.IsMText ? "mtext" : (target.IsAttribute ? "attribute" : "text"));
      if (!options.KindFilter.Contains(kindKey)) return;
    }

    if (options.Pattern != null && !options.Pattern.IsMatch(target.Text)) return;
    if (options.Bbox.HasValue)
    {
      var b = options.Bbox.Value;
      if (target.Position.X < b.X1 || target.Position.X > b.X2 ||
          target.Position.Y < b.Y1 || target.Position.Y > b.Y2) return;
    }

    matchedLayers[target.Layer] = matchedLayers.TryGetValue(target.Layer, out var count) ? count + 1 : 1;
    found.Add(target);
  }

  private static TextTarget? Build(ObjectId id, Entity ent, string context)
  {
    try
    {
      var target = new TextTarget
      {
        Id = id,
        Handle = id.Handle.ToString(),
        Layer = ent.Layer ?? "",
        Context = context,
        RxClass = ent.GetRXClass().Name,
      };

      switch (ent)
      {
        case AttributeReference ar:
          target.Kind = "AttributeReference";
          target.Text = ar.TextString ?? "";
          target.RawText = target.Text;
          target.TextStyle = ar.TextStyleName ?? "";
          target.Position = ar.Position;
          target.Rotation = ar.Rotation;
          target.Height = ar.Height;
          return target;
        case AttributeDefinition ad:
          target.Kind = "AttributeDefinition";
          target.Text = ad.TextString ?? "";
          target.RawText = target.Text;
          target.TextStyle = ad.TextStyleName ?? "";
          target.Position = ad.Position;
          target.Rotation = ad.Rotation;
          target.Height = ad.Height;
          return target;
        case MText mt:
          target.Kind = "MText";
          target.Text = mt.Text ?? "";
          target.RawText = mt.Contents ?? target.Text;
          target.HasFormatting = !string.Equals(target.RawText, target.Text, StringComparison.Ordinal);
          target.TextStyle = mt.TextStyleName ?? "";
          target.Position = mt.Location;
          target.Rotation = mt.Rotation;
          target.Height = mt.TextHeight;
          return target;
        case MLeader ml:
        {
          var mlText = ml.MText;
          if (mlText == null) return null;
          target.Kind = "MLeader";
          target.Text = mlText.Text ?? "";
          target.RawText = mlText.Contents ?? target.Text;
          target.HasFormatting = !string.Equals(target.RawText, target.Text, StringComparison.Ordinal);
          target.TextStyle = mlText.TextStyleName ?? "";
          target.Position = mlText.Location;
          target.Rotation = mlText.Rotation;
          target.Height = mlText.TextHeight;
          return target;
        }
        case DBText txt:
          target.Kind = "DBText";
          target.Text = txt.TextString ?? "";
          target.RawText = target.Text;
          target.TextStyle = txt.TextStyleName ?? "";
          target.Position = txt.Position;
          target.Rotation = txt.Rotation;
          target.Height = txt.Height;
          return target;
        default:
          return null;
      }
    }
    catch
    {
      return null;
    }
  }
}
