using Serilog;
using System.Text;
using System.Text.Json;

namespace Mikoto.Translators.Implementations;

/// <summary>
/// 由模型自动维护的术语表（原文 → 译名）。数据的存取由调用方提供。
/// 已有条目永远不会被模型覆盖，以保证译名稳定。
/// </summary>
public class Glossary
{
    private const int ExtractEvery = 8;   // 每攒够多少句提取一次
    private const int MaxTermLength = 20;

    private readonly Func<Dictionary<string, string>> _load;
    private readonly Action<Dictionary<string, string>> _save;
    private readonly object _lock = new();
    private readonly List<(string Source, string Translation)> _pending = new();
    private bool _extracting;

    public Glossary(Func<Dictionary<string, string>> load, Action<Dictionary<string, string>> save)
    {
        _load = load;
        _save = save;
    }

    /// <summary>返回在给定文本中出现过的术语，没有则返回空字符串</summary>
    public string BuildPrompt(string text)
    {
        lock (_lock)
        {
            var hits = _load().Where(t => text.Contains(t.Key, StringComparison.Ordinal))
                             .Select(t => $"{t.Key}={t.Value}")
                             .ToList();
            return hits.Count == 0
                ? string.Empty
                : " Always use these translations for names and terms: " + string.Join("; ", hits) + ".";
        }
    }

    /// <summary>记录一句译文；攒够后在后台提取术语，不阻塞翻译</summary>
    public void Observe(string source, string translation, string desLang,
                        Func<string, string, Task<string?>> complete)
    {
        List<(string Source, string Translation)> batch;
        lock (_lock)
        {
            _pending.Add((source, translation));
            if (_extracting || _pending.Count < ExtractEvery) return;

            batch = _pending.ToList();
            _pending.Clear();
            _extracting = true;
        }

        _ = Task.Run(() => ExtractAsync(batch, desLang, complete));
    }

    private async Task ExtractAsync(List<(string Source, string Translation)> batch, string desLang,
                                    Func<string, string, Task<string?>> complete)
    {
        try
        {
            string known;
            lock (_lock) known = string.Join("; ", _load().Keys);

            string system =
                "You build a glossary for translating a story. From the lines below, extract only proper nouns " +
                "and work-specific terms: character names and nicknames, places, organizations, code names, special concepts. " +
                "Skip ordinary words, pronouns and exclamations. " +
                $"Give each a translation in {desLang}. The reference translations may be wrong: " +
                "a name must be transliterated or written with its characters, never translated as a common word. " +
                "Reply with one JSON object mapping the source term to its translation, or {} if there are none. " +
                (known.Length > 0 ? $"Skip these known terms: {known}." : string.Empty);

            var user = new StringBuilder();
            foreach (var (source, translation) in batch)
                user.AppendLine($"{source} => {translation}");

            string? reply = await complete(system, user.ToString());
            if (reply != null) Merge(reply, batch);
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

    private void Merge(string reply, List<(string Source, string Translation)> batch)
    {
        // 模型可能带代码块标记或多余文字，只取最外层的 {}
        int start = reply.IndexOf('{');
        int end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return;

        using var doc = JsonDocument.Parse(reply[start..(end + 1)]);

        lock (_lock)
        {
            // 复制后整体替换，避免别处正在序列化时集合被修改
            var terms = new Dictionary<string, string>(_load());
            int added = 0;

            foreach (var item in doc.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String) continue;

                string source = item.Name.Trim();
                string target = item.Value.GetString()!.Trim();

                if (source.Length == 0 || source.Length > MaxTermLength) continue;
                if (target.Length == 0 || target.Length > MaxTermLength) continue;
                // 必须是原文里真实出现过的词，防止模型编造
                if (!batch.Any(b => b.Source.Contains(source, StringComparison.Ordinal))) continue;

                if (terms.TryAdd(source, target)) added++;
            }

            if (added > 0)
            {
                _save(terms);
                Log.Information("术语表新增 {Count} 条", added);
            }
        }
    }
}