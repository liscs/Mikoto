using Mikoto.Translators.Interfaces;
using Serilog;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// ChatGPT translator integration
// Original Author: bychv, Modified by Mikoto
// API version: v1


namespace Mikoto.Translators.Implementations;

public class ChatGPTTranslator : ITranslator
{
    public static readonly string SIGN_UP_URL = "https://platform.openai.com";
    public static readonly string BILL_URL = "https://platform.openai.com/account/usage";
    public static readonly string DOCUMENT_URL = "https://platform.openai.com/docs/introduction/overview";

    // 上下文上限：最多保留的句数，以及原文+译文的总字符数
    private const int MaxContextEntries = 10;
    private const int MaxContextChars = 2000;

    private readonly string openai_model = "gpt-4o-mini";

    private readonly HttpClient _httpClient;
    private readonly string apiKey;
    private readonly string apiUrl;
    private string lastErrorMessage = string.Empty;

    private readonly object _historyLock = new();
    private readonly List<(string Source, string Translation)> _history = new();
    private string _historyDirection = string.Empty;

    private Glossary _glossary = CreateTemporaryGlossary();

    public string DisplayName { get; private set; }

    public string GetLastError() => lastErrorMessage;

    public ChatGPTTranslator(string displayName, string apiKey, string url, string model, HttpClient instance)
    {
        DisplayName = displayName;
        this.apiKey = apiKey;
        apiUrl = url;
        openai_model = model;
        _httpClient = instance;
    }

    /// <summary>清空上下文，例如切换游戏、读档或跳转场景时调用</summary>
    public void ClearContext()
    {
        lock (_historyLock)
        {
            _history.Clear();
        }
    }

    /// <summary>切换游戏时调用：load 读取该游戏的术语表，save 写回并保存</summary>
    public void SetGlossary(Func<Dictionary<string, string>> load, Action<Dictionary<string, string>> save)
    {
        _glossary = new Glossary(load, save);
        ClearContext();
    }

    // 没有指定游戏时，术语只保存在内存里
    private static Glossary CreateTemporaryGlossary()
    {
        var terms = new Dictionary<string, string>();
        return new Glossary(() => terms, updated => terms = updated);
    }

    // 供术语提取使用的普通请求，出错时不影响翻译的错误信息
    private async Task<string?> CompleteAsync(string system, string user)
    {
        var messages = new JsonArray();
        messages.Add((JsonNode)CreateMessage("system", system));
        messages.Add((JsonNode)CreateMessage("user", user));
        var payload = CreatePayload(messages, false);

        using var req = new HttpRequestMessage(HttpMethod.Post, apiUrl);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(payload.ToJsonString(TranslatorJsonContext.AotSafeContext.Options), Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(req);
        if (!response.IsSuccessStatusCode)
        {
            Log.Warning("术语提取请求失败: {Status}", response.StatusCode);
            return null;
        }

        string body = await response.Content.ReadAsStringAsync();
        var info = JsonSerializer.Deserialize<ChatResponse>(body, TranslatorJsonContext.AotSafeContext.ChatResponse);
        return info.choices?.FirstOrDefault().message.content;
    }

    public async Task<string?> TranslateAsync(string sourceText, string desLang, string srcLang)
    {
        // 参数校验
        if (string.IsNullOrWhiteSpace(desLang) ||
            string.IsNullOrWhiteSpace(srcLang))
        {
            SetError("Missing required parameters.");
            return null;
        }

        // 空文本：直接返回空文本，不做请求
        if (sourceText is null)
            return null;
        if (sourceText.Length == 0)
            return string.Empty;

        var requestPayload = GetRequestPayload(sourceText, desLang, srcLang);

        string jsonParam = requestPayload.ToJsonString(TranslatorJsonContext.AotSafeContext.Options);

        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, apiUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(jsonParam, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await _httpClient.SendAsync(req);

            string respString = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                HandleApiError(respString);
                return null;
            }

            // 解析正常返回
            if (JsonSerializer.Deserialize<ChatResponse>(respString, TranslatorJsonContext.AotSafeContext.ChatResponse) is { } info)
            {
                var msg = info.choices?.FirstOrDefault().message.content;
                if (!string.IsNullOrEmpty(msg))
                {
                    AddToHistory(sourceText, msg, desLang, srcLang);
                    return msg;
                }

                return HandleUnknownError(respString);
            }

            return HandleUnknownError(respString);
        }
        catch (HttpRequestException ex)
        {
            SetError($"Network error: {ex.Message}");
            return null;
        }
        catch (TaskCanceledException ex)
        {
            SetError($"Request timeout: {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            SetError($"Unexpected error: {ex.Message}");
            return null;
        }
    }

    private JsonObject GetRequestPayload(string sourceText, string desLang, string srcLang, bool streamMode = false)
    {
        var messages = new JsonArray();
        messages.Add((JsonNode)CreateMessage("system",
            $"You are a professional translation engine. Translate from {srcLang} to {desLang}. " +
            "Earlier turns are previous lines from the same work. Use them only as context to keep names, terms, pronouns and tone consistent. " +
            "Translate only the latest user message. Output only the translation."));

        // 历史以多轮对话的形式放在当前句之前
        lock (_historyLock)
        {
            if (_historyDirection == GetDirection(desLang, srcLang))
            {
                foreach (var (source, translation) in _history)
                {
                    // 重新翻译同一句时，不把它的旧译文带进去
                    if (source == sourceText) continue;

                    messages.Add((JsonNode)CreateMessage("user", source));
                    messages.Add((JsonNode)CreateMessage("assistant", translation));
                }
            }
        }

        messages.Add((JsonNode)CreateMessage("user", sourceText));

        Log.Debug("携带上下文 {Count} 句", (messages.Count - 2) / 2);

        // 只附上当前句和上下文里出现过的术语
        string allText = string.Join("\n", messages.Skip(1)
            .Where(m => (string?)m!["role"] == "user")
            .Select(m => (string?)m!["content"]));
        messages[0]!["content"] = (string?)messages[0]!["content"] + _glossary.BuildPrompt(allText);

        return CreatePayload(messages, streamMode);
    }

    private JsonObject CreatePayload(JsonArray messages, bool streamMode)
    {
        var payload = new JsonObject
        {
            ["model"] = openai_model,
            ["messages"] = messages,
            ["stream"] = streamMode
        };

        // 本地 Ollama：关闭思考
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) && uri.IsLoopback)
            payload["reasoning_effort"] = "none";

        return payload;
    }

    private static JsonObject CreateMessage(string role, string content) =>
        new() { ["role"] = role, ["content"] = content };

    private static string GetDirection(string desLang, string srcLang) => $"{srcLang}>{desLang}";

    private void AddToHistory(string source, string translation, string desLang, string srcLang)
    {
        _glossary.Observe(source, translation, desLang, CompleteAsync);

        lock (_historyLock)
        {
            // 语言方向变了，旧上下文作废
            string direction = GetDirection(desLang, srcLang);
            if (_historyDirection != direction)
            {
                _history.Clear();
                _historyDirection = direction;
            }

            // 同一句只保留最新的译文
            _history.RemoveAll(h => h.Source == source);
            _history.Add((source, translation));

            // 超出上限时从最旧的开始丢弃
            while (_history.Count > 0 &&
                   (_history.Count > MaxContextEntries ||
                    _history.Sum(h => h.Source.Length + h.Translation.Length) > MaxContextChars))
            {
                _history.RemoveAt(0);
            }
        }
    }

    private void SetError(string message) => lastErrorMessage = message;

    private string? HandleUnknownError(string resp)
    {
        SetError($"Unknown API response: {resp}");
        return null;
    }

    private void HandleApiError(string errorContent)
    {
        try
        {
            ChatResErr errObj = JsonSerializer.Deserialize<ChatResErr>(errorContent, TranslatorJsonContext.AotSafeContext.ChatResErr);
            if (!string.IsNullOrWhiteSpace(errObj.error.message))
            {
                SetError(errObj.error.message);
                return;
            }

            HandleUnknownError(errorContent);
        }
        catch
        {
            HandleUnknownError(errorContent);
        }
    }

    public static string GetUrl_Bill() => BILL_URL;
    public static string GetUrl_Doc() => DOCUMENT_URL;
    public static string GetUrl_API() => SIGN_UP_URL;

    public bool IsStreamSupported => true;
    public async IAsyncEnumerable<string> StreamTranslateAsync(
    string sourceText,
    string desLang,
    string srcLang,
    [EnumeratorCancellation] CancellationToken token = default)
    {
        var payload = GetRequestPayload(sourceText, desLang, srcLang, true);

        using var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new("Bearer", apiKey);
        // 使用 ResponseHeadersRead 避免预加载整个响应体到内存
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

        // 抛出非成功状态码异常（如 401, 500 等）
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(token);
        // 显式指定枚举器的读取行为
        using var reader = new StreamReader(stream);

        // 拼出完整译文，用于写入上下文
        var fullTranslation = new StringBuilder();

        while (!token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(token);

            // 如果 line 为 null，说明流已经关闭（到达末尾）
            if (line == null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith("data: "))
            {
                var data = line[6..].Trim();

                if (data == "[DONE]")
                {
                    break;
                }

                var content = GetContentFromStreamResponse(data);
                fullTranslation.Append(content);
                yield return content;
            }
        }

        // 被取消的半截译文不写入上下文
        if (!token.IsCancellationRequested && fullTranslation.Length > 0)
        {
            AddToHistory(sourceText, fullTranslation.ToString(), desLang, srcLang);
        }
    }

    private static string GetContentFromStreamResponse(string data)
    {
        try
        {
            // 使用 JsonDocument 解析每一行 data 字符串
            using var jsonDoc = JsonDocument.Parse(data);

            // 按照路径 choices[0] -> delta -> content 提取文本
            if (jsonDoc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content))
            {
                return content.GetString()??string.Empty;
            }
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "解析流响应json失败");
            return string.Empty;
        }

        return string.Empty;
    }
}

public struct ChatResponse
{
    public string id { get; set; }
    public string @object { get; set; }
    public int created { get; set; }
    public string model { get; set; }
    public ChatUsage usage { get; set; }
    public ChatChoice[] choices { get; set; }
}

public struct ChatUsage
{
    public int prompt_tokens { get; set; }
    public int completion_tokens { get; set; }
    public int total_tokens { get; set; }
}

public struct ChatChoice
{
    public int index { get; set; }
    public ChatMessage message { get; set; }
    public string finish_reason { get; set; }
}

public struct ChatMessage
{
    public string role { get; set; }
    public string content { get; set; }
}

public struct ChatResErr
{
    public ChatError error { get; set; }
}

public struct ChatError
{
    public string message { get; set; }
    public string type { get; set; }
    public object param { get; set; }
    public object code { get; set; }
}