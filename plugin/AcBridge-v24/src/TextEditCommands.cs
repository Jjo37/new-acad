using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Bulk text inventory / translation support (2026-12-05).
///
/// Why: the panel AI had to translate a set of 17,529 text objects. The only
/// editing path was editText(handle) one object at a time, and editText crashed
/// on MText (InvalidCastException). Block attributes were not even listed.
///
/// These methods let the AI work with distinct strings instead of instances:
///   uniqueTexts   -> distinct strings + counts + a sample handle
///   replaceTexts  -> apply an old->new mapping to every DBText/MText/attribute
///                    in one transaction, with read-back verification
/// </summary>
internal static class TextEditCommands
{
  // -------------------------------------------------------------------------
  // uniqueTexts
  // -------------------------------------------------------------------------

  public static Task<object?> UniqueTextsAsync(JsonObject? parameters)
  {
    var options = BuildOptions(parameters);
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    var maxCount = PluginRuntime.GetOptionalInt(parameters, "maxCount");
    if (offset < 0) offset = 0;

    return CivilExecution.ReadAsync<object?>((doc, database, transaction) =>
    {
      var targets = TextTargets.Collect(database, transaction, options, out var matchedLayers, out var scanned, out var blockDefinitionTextsOmitted);
      var groups = new Dictionary<string, UniqueGroup>(StringComparer.Ordinal);

      foreach (var target in targets)
      {
        var key = target.Text.Trim();
        if (key.Length == 0) key = target.Text;
        if (!groups.TryGetValue(key, out var group))
        {
          group = new UniqueGroup { Text = key, SampleHandle = target.Handle, Kind = target.Kind, Style = target.TextStyle, Layer = target.Layer };
          groups[key] = group;
        }
        group.Count++;
        group.HasFormatting |= target.HasFormatting;
        if (group.SampleHandle.Length == 0) group.SampleHandle = target.Handle;
      }

      var ordered = groups.Values
        .OrderByDescending(g => g.Count)
        .ThenBy(g => g.Text, StringComparer.Ordinal)
        .ToList();

      var totalDistinct = ordered.Count;
      IEnumerable<UniqueGroup> page = ordered;
      if (offset > 0) page = page.Skip(offset);
      if (maxCount.HasValue) page = page.Take(maxCount.Value);
      var pageList = page.ToList();

      var items = pageList.Select(g => new Dictionary<string, object?>
      {
        ["text"] = g.Text,
        ["count"] = g.Count,
        ["kind"] = g.Kind,
        ["style"] = g.Style,
        ["layer"] = g.Layer,
        ["sampleHandle"] = g.SampleHandle,
        ["hasFormatting"] = g.HasFormatting,
      }).ToList();

      var budget = BulkResponse.ResolveBudget(parameters);
      var (kept, byteLimited) = BulkResponse.Trim(items, budget);
      var nextOffset = offset + pageList.Count;
      return new
      {
        totalTexts = targets.Count,
        distinctCount = totalDistinct,
        returned = items.Count,
        returnedCount = kept,
        nextOffset,
        hasMore = nextOffset < totalDistinct,
        byteLimited,
        responseByteBudget = budget,
        scannedEntities = scanned,
        matchedLayers = matchedLayers.OrderByDescending(kv => kv.Value).Take(20)
          .Select(kv => new Dictionary<string, object?> { ["layer"] = kv.Key, ["count"] = kv.Value }).ToList(),
        emptyReason = totalDistinct == 0 ? "no text entity matched (nothing in model space/layouts/selected block attributes, or the pattern/layer/bbox filters excluded everything)" : null,
        textScope = TextTargets.DescribeScope(targets, options, blockDefinitionTextsOmitted),
        hint = TextTargets.JoinHints(
          totalDistinct == 0
            ? "No text matched. Leave layer/pattern/bbox empty to list everything, and note that block attributes are included by default."
            : null,
          TextTargets.OmittedHint(blockDefinitionTextsOmitted, options.IncludeBlockDefinitions)),
        items,
      };
    });
  }

  private sealed class UniqueGroup
  {
    public string Text = "";
    public int Count;
    public string SampleHandle = "";
    public string Kind = "";
    public string Style = "";
    public string Layer = "";
    public bool HasFormatting;
  }

  // -------------------------------------------------------------------------
  // replaceTexts
  // -------------------------------------------------------------------------

  public static Task<object?> ReplaceTextsAsync(JsonObject? parameters)
  {
    var options = BuildOptions(parameters);
    var matchMode = (PluginRuntime.GetOptionalString(parameters, "matchMode") ?? "exact").Trim().ToLowerInvariant();
    if (matchMode != "exact" && matchMode != "contains" && matchMode != "regex")
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "matchMode must be exact, contains or regex.");

    var matchCase = PluginRuntime.GetOptionalBool(parameters, "matchCase") ?? false;
    var preserveFormatting = PluginRuntime.GetOptionalBool(parameters, "preserveFormatting") ?? false;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var applyAllRules = PluginRuntime.GetOptionalBool(parameters, "applyAllRules") ?? true;
    var maxReplacements = PluginRuntime.GetOptionalInt(parameters, "maxReplacements") ?? 0;
    var maxTextsRaw = PluginRuntime.GetOptionalInt(parameters, "maxTexts") ?? 50000;
    var maxScanRaw = PluginRuntime.GetOptionalInt(parameters, "maxScan") ?? 500000;
    var maxTexts = maxTextsRaw <= 0 ? int.MaxValue : maxTextsRaw;
    var maxScan = maxScanRaw <= 0 ? int.MaxValue : maxScanRaw;

    var mapping = new List<KeyValuePair<string, string>>();
    AddMappingFromNode(PluginRuntime.GetParameter(parameters, "mapping") as JsonNode, mapping);
    var mappingPath = PluginRuntime.GetOptionalString(parameters, "mappingPath");
    if (!string.IsNullOrWhiteSpace(mappingPath))
    {
      var fullPath = FileBoundary.ResolveImportPath(mappingPath!, ".json");
      AddMappingFromNode(JsonNode.Parse(File.ReadAllText(fullPath)), mapping);
    }

    var handleItems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (PluginRuntime.GetParameter(parameters, "items") is JsonArray itemArray)
    {
      foreach (var node in itemArray)
      {
        if (node is not JsonObject obj) continue;
        var handle = PluginRuntime.GetOptionalString(obj, "handle");
        var newText = PluginRuntime.GetOptionalString(obj, "newText");
        if (string.IsNullOrWhiteSpace(handle) || newText == null) continue;
        handleItems[handle!.Trim()] = newText!;
      }
    }

    if (mapping.Count == 0 && handleItems.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "replaceTexts requires at least one of: mapping {\"old\":\"new\"} (or an array of from/to pairs), mappingPath, or items [{handle,newText}]. Nothing was changed.");
    }

    var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    var exactMap = new Dictionary<string, MappingHit>(matchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    var containsRules = new List<MappingEntry>();
    var regexRules = new List<RegexEntry>();
    var allKeys = new List<string>();

    for (var ruleIndex = 0; ruleIndex < mapping.Count; ruleIndex++)
    {
      var pair = mapping[ruleIndex];
      if (!allKeys.Contains(pair.Key, StringComparer.Ordinal)) allKeys.Add(pair.Key);
      if (matchMode == "exact")
      {
        exactMap[NormalizeForMatch(pair.Key)] = new MappingHit(pair.Key, pair.Value, ruleIndex);
      }
      else if (matchMode == "contains")
      {
        if (pair.Key.Length > 0) containsRules.Add(new MappingEntry(ruleIndex, pair.Key, pair.Value));
      }
      else
      {
        try
        {
          var rx = new Regex(pair.Key,
            (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));
          regexRules.Add(new RegexEntry(ruleIndex, pair.Key, pair.Value, rx));
        }
        catch (ArgumentException ex)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"mapping key '{pair.Key}' is not a valid regular expression: {ex.Message} (nothing was changed).");
        }
      }
    }

    var containsMatcher = containsRules.Count > 0 ? new ContainsMatcher(containsRules, !matchCase) : null;
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);

    return CivilExecution.WriteAsync<object?>((doc, database, transaction) =>
    {
      var watch = System.Diagnostics.Stopwatch.StartNew();
      var targets = TextTargets.Collect(database, transaction, options, out _, out var scanned, out var blockDefinitionTextsOmitted);
      if (scanned > maxScan)
      {
        throw new JsonRpcDispatchException("CIVIL3D.SCOPE_TOO_LARGE",
          $"replaceTexts scanned {scanned} entities, over maxScan={maxScan}. Nothing was changed. Narrow the scope with layer/types/bbox or raise maxScan explicitly.");
      }

      var plans = new List<PlannedReplacement>();
      var samples = new List<Dictionary<string, object?>>();
      var failedSamples = new List<Dictionary<string, object?>>();
      var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
      var ruleHits = new Dictionary<string, int>(StringComparer.Ordinal);
      var matched = 0;
      var multiRuleHits = 0;
      var unchanged = 0;
      var skippedFormatting = 0;
      var stoppedAtLimit = false;

      foreach (var target in targets)
      {
        if (maxReplacements > 0 && plans.Count >= maxReplacements)
        {
          stoppedAtLimit = true;
          break;
        }

        var hits = new List<int>();
        string? newText = null;

        if (handleItems.TryGetValue(target.Handle, out var itemText))
        {
          newText = itemText;
        }
        else if (matchMode == "exact")
        {
          if (exactMap.TryGetValue(NormalizeForMatch(target.Text), out var hit))
          {
            newText = hit.To;
            hits.Add(hit.Index);
          }
        }
        else if (matchMode == "contains")
        {
          if (applyAllRules && containsMatcher != null)
          {
            var result = containsMatcher.Apply(target.Text);
            if (result.RuleIndexes.Count > 0)
            {
              newText = result.Text;
              hits.AddRange(result.RuleIndexes);
            }
          }
          else
          {
            foreach (var entry in containsRules)
            {
              if (target.Text.IndexOf(entry.From, comparison) >= 0)
              {
                newText = target.Text.Replace(entry.From, entry.To, comparison);
                hits.Add(entry.Index);
                break;
              }
            }
          }
        }
        else
        {
          var current = target.Text;
          foreach (var entry in regexRules)
          {
            if (!entry.Regex.IsMatch(current)) continue;
            current = entry.Regex.Replace(current, entry.To);
            hits.Add(entry.Index);
            if (!applyAllRules) break;
          }
          if (hits.Count > 0) newText = current;
        }

        if (newText == null) continue;
        matched++;
        if (hits.Distinct().Count() > 1) multiRuleHits++;
        foreach (var idx in hits.Distinct())
        {
          var key = mapping[idx].Key;
          usedKeys.Add(key);
          ruleHits[key] = ruleHits.TryGetValue(key, out var hitCount) ? hitCount + 1 : 1;
        }

        if (SameText(newText, target.Text))
        {
          unchanged++;
          continue;
        }

        if (target.IsMText && target.HasFormatting && preserveFormatting)
        {
          skippedFormatting++;
          continue;
        }

        plans.Add(new PlannedReplacement(target, newText));
        byType[target.Kind] = byType.TryGetValue(target.Kind, out var plannedCount) ? plannedCount + 1 : 1;
        if (samples.Count < 20)
        {
          samples.Add(new Dictionary<string, object?>
          {
            ["handle"] = target.Handle,
            ["kind"] = target.Kind,
            ["old"] = target.Text,
            ["new"] = newText,
            ["rules"] = hits.Distinct().Select(i => mapping[i].Key).ToList(),
          });
        }
      }

      if (!dryRun && matched > maxTexts)
      {
        var topLayers = targets
          .GroupBy(t => t.Layer)
          .OrderByDescending(g => g.Count())
          .Take(5)
          .Select(g => g.Key + "=" + g.Count());
        throw new JsonRpcDispatchException("CIVIL3D.SCOPE_TOO_LARGE",
          $"replaceTexts matched {matched} text objects, over maxTexts={maxTexts}. Nothing was written. Narrow by layer/context/block or use dryRun:true to inspect. Top layers: {string.Join(", ", topLayers)}.");
      }

      var replaced = 0;
      var failed = 0;
      var formattingDropped = 0;
      if (!dryRun)
      {
        foreach (var plan in plans)
        {
          var target = plan.Target;
          try
          {
            var ent = (Entity)transaction.GetObject(target.Id, OpenMode.ForWrite);
            string actual;
            if (ent is MText mt)
            {
              mt.Contents = TextTargets.ToMTextContents(plan.NewText);
              actual = mt.Text ?? "";
            }
            else if (ent is MLeader ml && ml.MText != null)
            {
              var mlText = ml.MText;
              mlText.Contents = TextTargets.ToMTextContents(plan.NewText);
              ml.MText = mlText;
              actual = ml.MText.Text ?? "";
            }
            else if (ent is DBText txt)
            {
              txt.TextString = plan.NewText;
              actual = txt.TextString ?? "";
            }
            else
            {
              failed++;
              if (failedSamples.Count < 20)
                failedSamples.Add(new Dictionary<string, object?> { ["handle"] = target.Handle, ["reason"] = "unsupported object type " + target.Kind });
              continue;
            }

            if (SameText(actual, plan.NewText))
            {
              replaced++;
              if (target.HasFormatting) formattingDropped++;
              if (samples.Count < 20)
                samples.Add(new Dictionary<string, object?> { ["handle"] = target.Handle, ["kind"] = target.Kind, ["old"] = target.Text, ["new"] = actual });
            }
            else
            {
              failed++;
              if (failedSamples.Count < 20)
                failedSamples.Add(new Dictionary<string, object?>
                {
                  ["handle"] = target.Handle,
                  ["reason"] = "read-back mismatch",
                  ["expected"] = plan.NewText,
                  ["actual"] = actual,
                });
            }
          }
          catch (Exception ex)
          {
            failed++;
            if (failedSamples.Count < 20)
              failedSamples.Add(new Dictionary<string, object?> { ["handle"] = target.Handle, ["reason"] = ex.Message });
          }
        }
      }

      watch.Stop();
      var unmatched = allKeys.Where(k => !usedKeys.Contains(k)).ToList();
      return (object?)new Dictionary<string, object?>
      {
        ["matched"] = matched,
        ["replaced"] = replaced,
        ["planned"] = plans.Count,
        ["unchanged"] = unchanged,
        ["skippedFormatting"] = skippedFormatting,
        ["multiRuleHits"] = multiRuleHits,
        ["failedCount"] = failed,
        ["formattingDropped"] = formattingDropped,
        ["dryRun"] = dryRun,
        ["applyAllRules"] = applyAllRules,
        ["stoppedAtLimit"] = stoppedAtLimit,
        ["matchMode"] = matchMode,
        ["byType"] = byType,
        ["rulesApplied"] = ruleHits,
        ["ruleCount"] = mapping.Count,
        ["scope"] = new Dictionary<string, object?>
        {
          ["scanned"] = scanned,
          ["maxScan"] = maxScan,
          ["maxTexts"] = maxTexts,
          ["matched"] = matched,
        },
        ["unusedMappingKeys"] = unmatched.Take(50).ToList(),
        ["unusedMappingKeyCount"] = unmatched.Count,
        ["verification"] = new Dictionary<string, object?>
        {
          ["checked"] = replaced,
          ["mismatched"] = failed,
          ["note"] = "Every write is read back from the same transaction; replaced counts only values that match after read-back.",
        },
        ["samples"] = samples,
        ["failedSamples"] = failedSamples,
        ["durationMs"] = watch.ElapsedMilliseconds,
        ["textScope"] = TextTargets.DescribeScope(targets, options, blockDefinitionTextsOmitted),
        ["hint"] = TextTargets.JoinHints(
          replaced == 0 && plans.Count == 0
            ? (matched == 0
              ? "No text matched. Check the mapping keys against uniqueTexts output; contains/regex rules now apply all rules by default."
              : "Matched but nothing changed (same text) or all matches were skipped by preserveFormatting.")
            : null,
          TextTargets.OmittedHint(blockDefinitionTextsOmitted, options.IncludeBlockDefinitions)),
      };
    });
  }
  private sealed class PlannedReplacement
  {
    public readonly TextTarget Target;
    public readonly string NewText;
    public PlannedReplacement(TextTarget target, string newText) { Target = target; NewText = newText; }
  }

  private sealed class ContainsResult
  {
    public readonly string Text;
    public readonly List<int> RuleIndexes;
    public ContainsResult(string text, List<int> ruleIndexes) { Text = text; RuleIndexes = ruleIndexes; }
  }

  private sealed class ContainsMatcher
  {
    private sealed class Node
    {
      public readonly Dictionary<char, int> Next = new Dictionary<char, int>();
      public int Fail;
      public readonly List<int> Output = new List<int>();
    }

    private readonly List<MappingEntry> _rules;
    private readonly bool _ignoreCase;
    private readonly List<Node> _nodes = new List<Node>();

    public ContainsMatcher(List<MappingEntry> rules, bool ignoreCase)
    {
      _rules = rules;
      _ignoreCase = ignoreCase;
      _nodes.Add(new Node());
      Build();
    }

    private char Norm(char c) => _ignoreCase ? char.ToLowerInvariant(c) : c;

    private void Build()
    {
      for (var ri = 0; ri < _rules.Count; ri++)
      {
        var state = 0;
        foreach (var c in _rules[ri].From)
        {
          var n = Norm(c);
          if (!_nodes[state].Next.TryGetValue(n, out var next))
          {
            next = _nodes.Count;
            _nodes.Add(new Node());
            _nodes[state].Next[n] = next;
          }
          state = next;
        }
        _nodes[state].Output.Add(ri);
      }

      var q = new Queue<int>();
      foreach (var kv in _nodes[0].Next)
      {
        _nodes[kv.Value].Fail = 0;
        q.Enqueue(kv.Value);
      }
      while (q.Count > 0)
      {
        var v = q.Dequeue();
        foreach (var kv in _nodes[v].Next)
        {
          var fail = _nodes[v].Fail;
          while (fail != 0 && !_nodes[fail].Next.ContainsKey(kv.Key)) fail = _nodes[fail].Fail;
          if (_nodes[fail].Next.TryGetValue(kv.Key, out var nextFail) && nextFail != kv.Value)
            _nodes[kv.Value].Fail = nextFail;
          else
            _nodes[kv.Value].Fail = 0;
          _nodes[kv.Value].Output.AddRange(_nodes[_nodes[kv.Value].Fail].Output);
          q.Enqueue(kv.Value);
        }
      }
    }

    public ContainsResult Apply(string text)
    {
      if (string.IsNullOrEmpty(text)) return new ContainsResult(text, new List<int>());
      var best = new int[text.Length];
      Array.Fill(best, -1);
      var state = 0;

      for (var i = 0; i < text.Length; i++)
      {
        var c = Norm(text[i]);
        while (state != 0 && !_nodes[state].Next.ContainsKey(c)) state = _nodes[state].Fail;
        if (_nodes[state].Next.TryGetValue(c, out var next)) state = next;

        foreach (var ri in _nodes[state].Output)
        {
          var len = _rules[ri].From.Length;
          var start = i - len + 1;
          if (start < 0) continue;
          var existing = best[start];
          if (existing < 0 || len > _rules[existing].From.Length ||
              (len == _rules[existing].From.Length && ri < existing))
            best[start] = ri;
        }
      }

      var sb = new System.Text.StringBuilder(text.Length);
      var hits = new List<int>();
      var pos = 0;
      while (pos < text.Length)
      {
        var ri = best[pos];
        if (ri >= 0)
        {
          sb.Append(_rules[ri].To);
          hits.Add(_rules[ri].Index);
          pos += _rules[ri].From.Length;
        }
        else
        {
          sb.Append(text[pos]);
          pos++;
        }
      }
      return new ContainsResult(sb.ToString(), hits);
    }
  }

  private sealed class MappingHit
  {
    public readonly string From;
    public readonly string To;
    public readonly int Index;
    public MappingHit(string from, string to, int index) { From = from; To = to; Index = index; }
  }

  private sealed class MappingEntry
  {
    public readonly int Index;
    public readonly string From;
    public readonly string To;
    public MappingEntry(int index, string from, string to) { Index = index; From = from; To = to; }
  }

  private sealed class RegexEntry
  {
    public readonly int Index;
    public readonly string From;
    public readonly string To;
    public readonly Regex Regex;
    public RegexEntry(int index, string from, string to, Regex regex) { Index = index; From = from; To = to; Regex = regex; }
  }

  private static string NormalizeForMatch(string value) => (value ?? "").Trim();

  private static bool SameText(string a, string b)
  {
    if (string.Equals(a, b, StringComparison.Ordinal)) return true;
    return string.Equals(a.Replace("\r\n", "\n"), b.Replace("\r\n", "\n"), StringComparison.Ordinal);
  }

  private static void AddMappingFromNode(JsonNode? node, List<KeyValuePair<string, string>> mapping)
  {
    if (node == null) return;
    if (node is JsonObject obj)
    {
      foreach (var kv in obj)
      {
        var value = kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString();
        if (value != null) mapping.Add(new KeyValuePair<string, string>(kv.Key, value));
      }
      return;
    }
    if (node is JsonArray array)
    {
      foreach (var item in array)
      {
        if (item is JsonObject pair)
        {
          var from = PluginRuntime.GetOptionalString(pair, "from") ?? PluginRuntime.GetOptionalString(pair, "old");
          var to = PluginRuntime.GetOptionalString(pair, "to") ?? PluginRuntime.GetOptionalString(pair, "new");
          if (from != null && to != null) mapping.Add(new KeyValuePair<string, string>(from, to));
        }
        else if (item is JsonArray two && two.Count >= 2)
        {
          var from = two[0]?.GetValue<string>();
          var to = two[1]?.GetValue<string>();
          if (from != null && to != null) mapping.Add(new KeyValuePair<string, string>(from, to));
        }
      }
    }
  }

  // -------------------------------------------------------------------------
  // Shared parameter parsing
  // -------------------------------------------------------------------------

  internal static TextTargets.Options BuildOptions(JsonObject? parameters)
  {
    var options = new TextTargets.Options
    {
      LayerFilter = PluginRuntime.GetOptionalString(parameters, "layer"),
      IncludeBlockAttributes = PluginRuntime.GetOptionalBool(parameters, "includeBlockAttributes") ?? true,
      IncludeBlockDefinitions = PluginRuntime.GetOptionalBool(parameters, "includeBlockDefinitions") ?? false,
    };

    var pattern = PluginRuntime.GetOptionalString(parameters, "pattern");
    if (!string.IsNullOrWhiteSpace(pattern))
    {
      try
      {
        options.Pattern = new Regex(pattern!,
          RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
          TimeSpan.FromSeconds(2));
      }
      catch (ArgumentException ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"pattern is not a valid regular expression: {ex.Message} (nothing was changed).");
      }
    }

    options.Bbox = DrawingCommands.ParseBboxFilter(parameters == null ? null : parameters["bbox"]);

    var types = PluginRuntime.GetOptionalStringArray(parameters, "types");
    if (types != null && types.Length > 0)
    {
      options.KindFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var raw in types)
      {
        var t = raw.Trim().ToLowerInvariant();
        if (t is "text" or "dbtext" or "acdbtext") options.KindFilter.Add("text");
        else if (t is "mtext" or "acdbmtext") options.KindFilter.Add("mtext");
        else if (t is "mleader" or "multileader" or "acdbmleader") options.KindFilter.Add("mleader");
        else if (t is "attribute" or "attrib" or "attdef" or "attributereference" or "attributedefinition") options.KindFilter.Add("attribute");
      }
      if (options.KindFilter.Count == 0) options.KindFilter = null;
    }

    return options;
  }
}
