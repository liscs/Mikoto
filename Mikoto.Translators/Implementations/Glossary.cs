using Serilog;
using System.Text.Json;

namespace Mikoto.Translators.Implementations;

/// <summary>
/// 由模型自动维护的参考术语表（原文 → 译名）。支持增量提取与清理不合适条目；已有条目不会被覆盖。
/// </summary>
public class Glossary
{
    private const int ExtractEvery = 8;
    private const int MaxPromptTerms = 20;
    private const int MaxTermLength = 40; // 仅用于拦截整句之类的异常输出

    private readonly Func<Dictionary<string, string>> _load;
    private readonly Action<Dictionary<string, string>> _save;
    private readonly object _lock = new();
    private List<(string Source, string Translation)> _pending = new();
    private bool _extracting;

    public Glossary(Func<Dictionary<string, string>> load, Action<Dictionary<string, string>> save)
    {
        _load = load;
        _save = save;
    }

    public string BuildPrompt(string text)
    {
        string terms = FindTerms(text);
        Log.Debug("术语表提示: {Terms}", terms);
        return terms.Length == 0
            ? string.Empty
            : $" Reference glossary (for context only; adapt freely if tone, honorifics, or context require): {terms}.";
    }

    public void Observe(string source, string translation, string desLang,
                        Func<string, string, Task<string?>> complete)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation))
            return;

        List<(string Source, string Translation)> batch;
        lock (_lock)
        {
            _pending.Add((source, translation));
            if (_extracting || _pending.Count < ExtractEvery) return;

            batch = _pending;
            _pending = new();
            _extracting = true;
        }

        _ = Task.Run(() => ExtractAsync(batch, desLang, complete));
    }

    private async Task ExtractAsync(
        List<(string Source, string Translation)> batch,
        string desLang,
        Func<string, string, Task<string?>> complete)
    {
        try
        {
            string sources = string.Join('\n', batch.Select(b => b.Source));
            string known = FindTerms(sources);

            string system =
                "You maintain a reference glossary for a story-driven work. " +
                "From the source => translation pairs, return ONE JSON object: " +
                "{\"add\":{\"source\":\"target\"},\"remove\":[\"bad_source\"]}. " +
                "For \"add\": pick ONLY proper nouns (character names, places, organizations, " +
                "unique named items/skills) that help keep naming consistent; skip ordinary words, " +
                "pronouns, honorifics, sentences, and onomatopoeia. " +
                "For \"remove\": list existing glossary keys appearing in the batch that are clearly " +
                "inappropriate (sentences, clauses, interjections, generic words, or untranslated noise). " +
                $"Use {desLang} for reference translations. " +
                (known.Length > 0 ? $"Already in glossary (reference only, do not re-add): {known}." : string.Empty);

            string user = string.Join('\n', batch.Select(b => $"{b.Source} => {b.Translation}"));

            string? reply = await complete(system, user);
            if (!string.IsNullOrWhiteSpace(reply)) Merge(reply, sources);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "提取术语失败");
        }
        finally
        {
            lock (_lock) _extracting = false;
        }
    }

    private string FindTerms(string text)
    {
        lock (_lock)
        {
            var matched = _load()
                .Where(t => t.Key.Length > 0 && text.Contains(t.Key, StringComparison.Ordinal))
                .OrderByDescending(t => t.Key.Length)
                .ToList();

            var selected = new List<KeyValuePair<string, string>>(MaxPromptTerms);
            foreach (var entry in matched)
            {
                if (selected.Any(s => s.Key.Contains(entry.Key, StringComparison.Ordinal)))
                    continue;

                selected.Add(entry);
                if (selected.Count >= MaxPromptTerms) break;
            }

            return string.Join("; ", selected.Select(t => $"{t.Key}={t.Value}"));
        }
    }

    private void Merge(string reply, string sources)
    {
        int start = reply.IndexOf('{');
        int end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return;

        using var doc = JsonDocument.Parse(reply[start..(end + 1)]);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

        lock (_lock)
        {
            var terms = new Dictionary<string, string>(_load());
            var added = new Dictionary<string, string>();
            var removed = new List<string>();

            bool hasStructuredPayload =
                doc.RootElement.TryGetProperty("add", out var addEl) ||
                doc.RootElement.TryGetProperty("remove", out _);

            if (doc.RootElement.TryGetProperty("remove", out var removeEl) &&
                removeEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in removeEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string key = item.GetString()!.Trim();
                    if (key.Length == 0) continue;
                    if (!sources.Contains(key, StringComparison.Ordinal)) continue;

                    if (terms.Remove(key))
                        removed.Add(key);
                }
            }

            if (hasStructuredPayload)
            {
                if (addEl.ValueKind == JsonValueKind.Object)
                    CollectAdditions(addEl, sources, terms, added);
            }
            else
            {
                // 兼容部分模型未包裹 add/remove、直接返回扁平 {"src":"dst"} 的情况
                CollectAdditions(doc.RootElement, sources, terms, added);
            }

            if (added.Count == 0 && removed.Count == 0) return;

            _save(terms);

            if (removed.Count > 0)
                Log.Information("移除术语: {@Removed}", removed);
            if (added.Count > 0)
                Log.Information("新增术语: {@Added}", added);

            Log.Information("术语表已更新，当前共 {Count} 条", terms.Count);
        }
    }

    private static void CollectAdditions(
        JsonElement obj,
        string sources,
        Dictionary<string, string> terms,
        Dictionary<string, string> added)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) continue;

            string src = prop.Name.Trim();
            string dst = prop.Value.GetString()!.Trim();

            if (src.Length is 0 or > MaxTermLength || dst.Length is 0 or > MaxTermLength) continue;
            if (src.Contains('\n') || src.Contains('\r') || dst.Contains('\n') || dst.Contains('\r')) continue;
            if (!sources.Contains(src, StringComparison.Ordinal)) continue;

            if (terms.TryAdd(src, dst))
                added[src] = dst;
        }
    }
}