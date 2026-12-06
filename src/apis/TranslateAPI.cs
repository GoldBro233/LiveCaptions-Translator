using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis;

public static class TranslateAPI
{
    public static readonly Dictionary<string, Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>>>
        TRANSLATE_FUNCTIONS = new()
        {
            ["Google"] = Single(SendGoogleAsync),
            ["Google2"] = Single(SendGoogle2Async),
            ["Ollama"] = Single(SendOllamaAsync),
            ["OpenAI"] = OpenAI,
            ["LMStudio"] = Single(SendLMStudioAsync),
            ["DeepL"] = Single(SendDeepLAsync),
            ["OpenRouter"] = Single(SendOpenRouterAsync),
            ["Youdao"] = Single(SendYoudaoAsync),
            ["MTranServer"] = Single(SendMTranServerAsync),
            ["Baidu"] = Single(SendBaiduAsync),
            ["LibreTranslate"] = Single(SendLibreTranslateAsync),
        };

    public static readonly List<string> NO_CONFIG_APIS = ["Google", "Google2"];

    private const int HeaderTimeoutSec = 15;
    private const int ReadTimeoutSec = 30;
    private static readonly HttpClient client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        EnableMultipleHttp2Connections = true,
        MaxConnectionsPerServer = 8
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static async IAsyncEnumerable<TranslationUpdate> TranslateAsync(
        TranslationRequest request, [EnumeratorCancellation] CancellationToken token = default)
    {
        if (!TRANSLATE_FUNCTIONS.TryGetValue(request.Settings.ApiName, out var fn))
        {
            yield return Failed($"Unsupported translation API: {request.Settings.ApiName}");
            yield break;
        }
        await foreach (var update in fn(request, token).WithCancellation(token))
            yield return update;
    }

    public static string NormalizeOpenAIBaseUrl(string url)
    {
        string b = TextUtil.NormalizeUrl(url);
        foreach (string s in new[] { "/chat/completions", "/responses" })
            if (b.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return b[..^s.Length];
        return b;
    }

    public static string ResolveOpenAIEndpoint(TranslationSettingsSnapshot settings) =>
        NormalizeOpenAIBaseUrl(settings.ApiUrl) is { Length: > 0 } b
            ? b + (settings.Protocol == OpenAIProtocol.Responses ? "/responses" : "/chat/completions")
            : "";

    private static Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>> Single(
        Func<TranslationRequest, CancellationToken, Task<TranslationUpdate>> op) =>
        (req, ct) => SingleResultAsync(t => op(req, t), ct);

    private static async IAsyncEnumerable<TranslationUpdate> SingleResultAsync(
        Func<CancellationToken, Task<TranslationUpdate>> op, [EnumeratorCancellation] CancellationToken token = default)
    {
        TranslationUpdate result;
        try { result = await op(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { result = Failed(ex.Message); }

        if (result.Kind != TranslationUpdateKind.Completed) { yield return result; yield break; }
        if (string.IsNullOrWhiteSpace(result.Text)) { yield return Incomplete("Translation response contained no text."); yield break; }
        yield return new TranslationUpdate(TranslationUpdateKind.Text, result.Text);
        yield return new TranslationUpdate(TranslationUpdateKind.Completed);
    }

    private static async IAsyncEnumerable<TranslationUpdate> OpenAI(
        TranslationRequest req, [EnumeratorCancellation] CancellationToken token = default)
    {
        bool isResp = req.Settings.Protocol == OpenAIProtocol.Responses;
        object body = isResp
            ? new { model = req.Settings.ModelName, instructions = FormatPrompt(req), input = BuildResponsesInput(req), temperature = req.Settings.Temperature, stream = req.Settings.Stream, store = false }
            : new { model = req.Settings.ModelName, messages = BuildMessages(req), temperature = req.Settings.Temperature, stream = req.Settings.Stream };
        string url = ResolveOpenAIEndpoint(req.Settings);

        if (!req.Settings.Stream)
        {
            await foreach (var u in SingleResultAsync(
                ct => SendJsonAndParseAsync(url, body, req.Settings.ApiKey,
                    isResp ? ParseOpenAIResponsesRoot : r => ParseChatCompletionsRoot(r, "OpenAI"), ct), token).WithCancellation(token))
                yield return u;
            yield break;
        }

        using var response = await SendJsonAsync(url, body, req.Settings.ApiKey, token);
        if (!response.IsSuccessStatusCode) { yield return await HttpErrorAsync(response, token); yield break; }
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var updates = isResp ? ParseOpenAIResponsesStreamAsync(stream, token) : ParseOpenAIChatCompletionsStreamAsync(stream, token);
        await foreach (var u in updates.WithCancellation(token))
            yield return u;
    }

    internal static TranslationUpdate ParseOpenAIChatCompletionsBody(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseChatCompletionsRoot(doc.RootElement, "OpenAI");
    }

    private static TranslationUpdate ParseChatCompletionsRoot(JsonElement root, string api)
    {
        if (Prop(root, "error") is { } err) return Failed($"{api} error: {FormatError(err)}");
        if (FirstItem(root, "choices") is not { } choice) return Failed($"{api} response is missing choices.");
        if (Str(choice, "finish_reason") is { } f && IsTruncated(f))
            return Incomplete($"{api} Chat Completions output was truncated (finish_reason: {f}).");
        return Prop(choice, "message") is { } m && Str(m, "content") is { } text
            ? Completed(RemoveThinking(text))
            : Failed($"{api} response is missing text content.");
    }

    internal static TranslationUpdate ParseOpenAIResponsesBody(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseOpenAIResponsesRoot(doc.RootElement);
    }

    private static TranslationUpdate ParseOpenAIResponsesRoot(JsonElement root)
    {
        if (Prop(root, "error") is { } err) return Failed($"OpenAI Responses error: {FormatError(err)}");
        string? status = Str(root, "status");
        if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            return Failed(GetErrorMessage(root) ?? "OpenAI Responses reported a failure.");
        if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
            return FormatIncomplete(GetIncompleteReason(root));
        if (Str(root, "output_text") is { Length: > 0 } outputText)
            return Completed(RemoveThinking(outputText));
        if (Prop(root, "output") is not { ValueKind: JsonValueKind.Array } output)
            return Failed("OpenAI Responses response is missing output text.");

        var sb = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (Str(item, "type") != "message" || Prop(item, "content") is not { ValueKind: JsonValueKind.Array } content)
                continue;
            foreach (var c in content.EnumerateArray())
                if (Str(c, "type") == "output_text" && Str(c, "text") is { } t) sb.Append(t);
        }
        return sb.Length == 0 ? Failed("OpenAI Responses response contains no output text.") : Completed(RemoveThinking(sb.ToString()));
    }

    internal static IAsyncEnumerable<TranslationUpdate> ParseOpenAIChatCompletionsStreamAsync(Stream stream, CancellationToken token = default) =>
        StreamSseUtf8Async(stream, "OpenAI Chat Completions", HandleChatDeltaUtf8, token);

    internal static IAsyncEnumerable<TranslationUpdate> ParseOpenAIResponsesStreamAsync(Stream stream, CancellationToken token = default) =>
        StreamSseUtf8Async(stream, "OpenAI Responses", HandleResponsesEventUtf8, token);

    private static StreamStep HandleChatDeltaUtf8(ReadOnlySpan<byte> _, ReadOnlySpan<byte> data)
    {
        if (data.SequenceEqual("[DONE]"u8)) return new(Completed: true);
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return new(Terminal: Failed("Invalid OpenAI Chat Completions event."));

            bool sawChoices = false;
            string delta = "";
            string? finish = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.ValueTextEquals("error"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        using var doc = JsonDocument.Parse(data.ToArray());
                        return new(Terminal: Failed($"OpenAI Chat Completions error: {FormatError(doc.RootElement.GetProperty("error"))}"));
                    }
                }
                else if (reader.ValueTextEquals("choices"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartArray)
                        return new(Terminal: Failed("OpenAI Chat Completions event is missing choices."));
                    sawChoices = true;
                    if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName) continue;
                            if (reader.ValueTextEquals("finish_reason"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.String) finish = reader.GetString();
                            }
                            else if (reader.ValueTextEquals("delta"u8))
                            {
                                reader.Read();
                                if (reader.TokenType == JsonTokenType.StartObject)
                                {
                                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                                    {
                                        if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                        if (reader.ValueTextEquals("content"u8))
                                        {
                                            reader.Read();
                                            if (reader.TokenType == JsonTokenType.String) delta = reader.GetString() ?? "";
                                        }
                                        else { reader.Read(); reader.Skip(); }
                                    }
                                }
                                else reader.Skip();
                            }
                            else { reader.Read(); reader.Skip(); }
                        }
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) reader.Skip();
                    }
                }
                else { reader.Read(); reader.Skip(); }
            }

            if (!sawChoices) return new(Terminal: Failed("OpenAI Chat Completions event is missing choices."));
            return finish != null && IsTruncated(finish)
                ? new(delta, Terminal: Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finish})."), FlushBeforeTerminal: true)
                : new(delta, Completed: finish != null);
        }
        catch (JsonException ex)
        {
            return new(Terminal: Failed($"Invalid OpenAI Chat Completions event: {ex.Message}"));
        }
    }

    private static StreamStep HandleResponsesEventUtf8(ReadOnlySpan<byte> ev, ReadOnlySpan<byte> data)
    {
        bool isDeltaEvent = ev.SequenceEqual("response.output_text.delta"u8);
        if (isDeltaEvent || ev.IsEmpty)
        {
            try
            {
                var reader = new Utf8JsonReader(data);
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    string? delta = null;
                    string? jsonType = null;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) continue;
                        if (reader.ValueTextEquals("delta"u8))
                        {
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String) delta = reader.GetString() ?? "";
                        }
                        else if (ev.IsEmpty && reader.ValueTextEquals("type"u8))
                        {
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String) jsonType = reader.GetString();
                        }
                        else { reader.Read(); reader.Skip(); }
                    }
                    if (isDeltaEvent || jsonType == "response.output_text.delta")
                        return delta != null ? new(delta) : new(Terminal: Failed("OpenAI Responses delta is missing text."));
                    if (jsonType != null) ev = Encoding.UTF8.GetBytes(jsonType);
                }
            }
            catch (JsonException)
            {
                if (isDeltaEvent) return new(Terminal: Failed("OpenAI Responses delta is missing text."));
            }
        }

        if (ev.SequenceEqual("response.completed"u8) || ev.SequenceEqual("response.incomplete"u8))
        {
            using var doc = TryParseJson(data);
            var root = doc?.RootElement ?? default;
            string? status = ev.SequenceEqual("response.incomplete"u8) ? "incomplete" : (doc != null ? GetResponseStatus(root) : null);
            if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
                return new(Terminal: FormatIncomplete(doc != null ? GetIncompleteReason(root) : null), FlushBeforeTerminal: true);
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                return new(Terminal: Failed((doc != null ? GetErrorMessage(root) : null) ?? "OpenAI Responses reported a failure."));
            return new(Completed: true);
        }
        if (ev.SequenceEqual("response.failed"u8) || ev.SequenceEqual("error"u8))
        {
            using var doc = TryParseJson(data);
            return new(Terminal: Failed((doc != null ? GetErrorMessage(doc.RootElement) : null)
                ?? $"OpenAI Responses reported {(ev.SequenceEqual("error"u8) ? "an error" : "a failure")}."));
        }
        return new();
    }

    private delegate StreamStep SseEventHandler(ReadOnlySpan<byte> ev, ReadOnlySpan<byte> data);

    private static async IAsyncEnumerable<TranslationUpdate> StreamSseUtf8Async(
        Stream stream, string name, SseEventHandler handle, [EnumeratorCancellation] CancellationToken token)
    {
        bool completed = false;
        var filter = new ReasoningTextFilter();
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(4096);
        byte[] lineBuf = ArrayPool<byte>.Shared.Rent(1024);
        byte[] dataBuf = ArrayPool<byte>.Shared.Rent(1024);
        byte[] evBuf = ArrayPool<byte>.Shared.Rent(128);
        int lineLen = 0, dataLen = 0, evLen = 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    var readTask = stream.ReadAsync(readBuf.AsMemory(), timeout.Token);
                    if (!readTask.IsCompleted)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSec));
                        bytesRead = await readTask.ConfigureAwait(false);
                        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                    else bytesRead = readTask.Result;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Timed out waiting for next translation stream chunk.");
                }

                int offset = 0;
                while (offset < bytesRead)
                {
                    int nl = Array.IndexOf(readBuf, (byte)'\n', offset, bytesRead - offset);
                    int segLen = nl >= 0 ? nl - offset : bytesRead - offset;
                    EnsureCapacity(ref lineBuf, lineLen + segLen);
                    Buffer.BlockCopy(readBuf, offset, lineBuf, lineLen, segLen);
                    lineLen += segLen;
                    if (nl < 0) break;

                    offset = nl + 1;
                    int trimmedLen = lineLen > 0 && lineBuf[lineLen - 1] == (byte)'\r' ? lineLen - 1 : lineLen;
                    lineLen = 0;

                    if (trimmedLen == 0)
                    {
                        if (dataLen > 0)
                        {
                            if (dataBuf[dataLen - 1] == (byte)'\n') dataLen--;
                            var step = handle(evBuf.AsSpan(0, evLen), dataBuf.AsSpan(0, dataLen));
                            dataLen = evLen = 0;
                            if (!string.IsNullOrEmpty(step.Delta) && filter.Append(step.Delta) is { Length: > 0 } vis)
                                yield return new TranslationUpdate(TranslationUpdateKind.Text, vis);
                            if (step.Terminal != null)
                            {
                                if (step.FlushBeforeTerminal && filter.Flush() is { Length: > 0 } tail)
                                    yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                                yield return step.Terminal;
                                yield break;
                            }
                            if (step.Completed) completed = true;
                        }
                        continue;
                    }
                    ProcessSseLine(lineBuf.AsSpan(0, trimmedLen), ref evBuf, ref evLen, ref dataBuf, ref dataLen);
                }

                if (bytesRead == 0)
                {
                    if (lineLen > 0)
                    {
                        int t = lineBuf[lineLen - 1] == (byte)'\r' ? lineLen - 1 : lineLen;
                        if (t > 0) ProcessSseLine(lineBuf.AsSpan(0, t), ref evBuf, ref evLen, ref dataBuf, ref dataLen);
                    }
                    if (dataLen > 0)
                    {
                        if (dataBuf[dataLen - 1] == (byte)'\n') dataLen--;
                        var step = handle(evBuf.AsSpan(0, evLen), dataBuf.AsSpan(0, dataLen));
                        if (!string.IsNullOrEmpty(step.Delta) && filter.Append(step.Delta) is { Length: > 0 } vis)
                            yield return new TranslationUpdate(TranslationUpdateKind.Text, vis);
                        if (step.Terminal != null)
                        {
                            if (step.FlushBeforeTerminal && filter.Flush() is { Length: > 0 } tail)
                                yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                            yield return step.Terminal;
                            yield break;
                        }
                        if (step.Completed) completed = true;
                    }
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            ArrayPool<byte>.Shared.Return(lineBuf);
            ArrayPool<byte>.Shared.Return(dataBuf);
            ArrayPool<byte>.Shared.Return(evBuf);
        }

        if (filter.Flush() is { Length: > 0 } rest)
            yield return new TranslationUpdate(TranslationUpdateKind.Text, rest);
        yield return completed
            ? new TranslationUpdate(TranslationUpdateKind.Completed)
            : Incomplete($"The {name} stream ended before completion.");
    }

    private static void ProcessSseLine(ReadOnlySpan<byte> line, ref byte[] evBuf, ref int evLen, ref byte[] dataBuf, ref int dataLen)
    {
        if (line[0] == (byte)':') return;
        if (line.StartsWith("data:"u8))
        {
            var payload = line.Length > 5 && line[5] == (byte)' ' ? line[6..] : line[5..];
            EnsureCapacity(ref dataBuf, dataLen + payload.Length + 1);
            payload.CopyTo(dataBuf.AsSpan(dataLen));
            dataLen += payload.Length;
            dataBuf[dataLen++] = (byte)'\n';
        }
        else if (line.StartsWith("event:"u8))
        {
            var payload = TrimAsciiWhitespace(line[6..]);
            EnsureCapacity(ref evBuf, payload.Length);
            payload.CopyTo(evBuf);
            evLen = payload.Length;
        }
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int s = 0, e = span.Length;
        while (s < e && span[s] <= (byte)' ') s++;
        while (e > s && span[e - 1] <= (byte)' ') e--;
        return span[s..e];
    }

    private static void EnsureCapacity(ref byte[] buf, int needed)
    {
        if (needed <= buf.Length) return;
        byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, buf.Length * 2));
        Buffer.BlockCopy(buf, 0, bigger, 0, buf.Length);
        ArrayPool<byte>.Shared.Return(buf);
        buf = bigger;
    }

    private static Task<TranslationUpdate> SendOllamaAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(TextUtil.NormalizeUrl(r.Settings.ApiUrl + "/api/chat"),
            new { model = r.Settings.ModelName, messages = BuildMessages(r), temperature = r.Settings.Temperature, stream = false, keep_alive = r.Settings.KeepAlive, think = false },
            "", root => Prop(root, "message") is { } m && Str(m, "content") is { } c
                ? Completed(RemoveThinking(c)) : Failed("Ollama response is missing text content."), ct);

    private static Task<TranslationUpdate> SendLMStudioAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(TextUtil.NormalizeUrl(r.Settings.ApiUrl) + "/chat",
            new { model = r.Settings.ModelName, system_prompt = FormatPrompt(r), input = BuildInput(r), temperature = r.Settings.Temperature, stream = false, store = false },
            "", root =>
            {
                if (Prop(root, "output") is not { ValueKind: JsonValueKind.Array } arr)
                    return Failed("LM Studio response is missing output.");
                foreach (var item in arr.EnumerateArray())
                    if (Str(item, "type") == "message" && Str(item, "content") is { } c) return Completed(RemoveThinking(c));
                return Failed("LM Studio response contains no message text.");
            }, ct);

    private static Task<TranslationUpdate> SendOpenRouterAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync("https://openrouter.ai/api/v1/chat/completions",
            new { model = r.Settings.ModelName, messages = BuildMessages(r), temperature = r.Settings.Temperature, stream = false },
            r.Settings.ApiKey, root => ParseChatCompletionsRoot(root, "OpenRouter"), ct);

    private static Task<TranslationUpdate> SendGoogleAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(
            $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={Uri.EscapeDataString(r.Settings.TargetLanguage)}&q={Uri.EscapeDataString(PrepareTraditionalText(r))}",
            null, "", root => root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 &&
                root[0].ValueKind == JsonValueKind.Array && root[0].GetArrayLength() > 0 && root[0][0].GetString() is { } t
                ? Completed(t) : Failed("Google response contains no translation."), ct, HttpMethod.Get);

    private static Task<TranslationUpdate> SendGoogle2Async(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(
            $"https://dictionaryextension-pa.googleapis.com/v1/dictionaryExtensionData?language={Uri.EscapeDataString(r.Settings.TargetLanguage)}&key=AIzaSyA6EEtrDCfBkHV8uU2lgGY-N383ZgAOo7Y&term={Uri.EscapeDataString(PrepareTraditionalText(r))}&strategy=2",
            null, "", root => Prop(root, "translateResponse") is { } tr && Str(tr, "translateText") is { } t
                ? Completed(t) : Failed("Google2 response contains no translation."),
            ct, HttpMethod.Get, configure: m => m.Headers.Add("x-referer", "chrome-extension://mgijmajocgfcbeboacabfgobmjgjcoja"));

    private static Task<TranslationUpdate> SendDeepLAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(TextUtil.NormalizeUrl(r.Settings.ApiUrl),
            new { text = new[] { PrepareTraditionalText(r) }, target_lang = DeepLConfig.SupportedLanguages.GetValueOrDefault(r.Settings.TargetLanguage, r.Settings.TargetLanguage) },
            r.Settings.ApiKey, root => FirstItem(root, "translations") is { } item && Str(item, "text") is { } t
                ? Completed(t) : Failed("DeepL response contains no translation."), ct, authScheme: "DeepL-Auth-Key");

    private static Task<TranslationUpdate> SendYoudaoAsync(TranslationRequest r, CancellationToken ct) =>
        SendSignedFormAsync(r, YoudaoConfig.SupportedLanguages, "AppKey", "appKey", root =>
            Str(root, "errorCode") is var code && code != "0" ? Failed($"Youdao error: {code}")
            : FirstItem(root, "translation") is { } item && item.GetString() is { } t ? Completed(t)
            : Failed("Youdao response contains no translation."), ct);

    private static Task<TranslationUpdate> SendBaiduAsync(TranslationRequest r, CancellationToken ct) =>
        SendSignedFormAsync(r, BaiduConfig.SupportedLanguages, "AppId", "appid", root =>
            Str(root, "error_code") is { } code && code != "0" ? Failed($"Baidu error: {code}")
            : FirstItem(root, "trans_result") is { } item && Str(item, "dst") is { } t ? Completed(t)
            : Failed("Baidu response contains no translation."), ct);

    private static async Task<TranslationUpdate> SendSignedFormAsync(
        TranslationRequest r, Dictionary<string, string> langs, string paramKey, string formKey,
        Func<JsonElement, TranslationUpdate> parse, CancellationToken ct)
    {
        ValidateUrl(r.Settings.ApiUrl);
        string text = PrepareTraditionalText(r), appId = r.Settings.Parameter(paramKey);
        string salt = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
        string sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{appId}{text}{salt}{r.Settings.ApiSecret}"))).ToLowerInvariant();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["q"] = text,
            ["from"] = "auto",
            ["to"] = langs.GetValueOrDefault(r.Settings.TargetLanguage, r.Settings.TargetLanguage),
            [formKey] = appId,
            ["salt"] = salt,
            ["sign"] = sign
        });
        using var msg = new HttpRequestMessage(HttpMethod.Post, r.Settings.ApiUrl) { Content = content };
        using var response = await SendAsync(msg, ct);
        if (!response.IsSuccessStatusCode) return await HttpErrorAsync(response, ct);
        using var doc = JsonDocument.Parse(await ReadBodyAsync(response.Content, ct));
        return parse(doc.RootElement);
    }

    private static Task<TranslationUpdate> SendMTranServerAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(TextUtil.NormalizeUrl(r.Settings.ApiUrl),
            new { text = PrepareTraditionalText(r), to = MTranServerConfig.SupportedLanguages.GetValueOrDefault(r.Settings.TargetLanguage, r.Settings.TargetLanguage), from = r.Settings.Parameter("SourceLanguage") },
            r.Settings.ApiKey, root => Str(root, "result") is { } t ? Completed(t) : Failed("MTranServer response contains no translation."), ct);

    private static Task<TranslationUpdate> SendLibreTranslateAsync(TranslationRequest r, CancellationToken ct) =>
        SendJsonAndParseAsync(TextUtil.NormalizeUrl(r.Settings.ApiUrl),
            new { q = PrepareTraditionalText(r), target = LibreTranslateConfig.SupportedLanguages.GetValueOrDefault(r.Settings.TargetLanguage, r.Settings.TargetLanguage), source = "auto", format = "text", api_key = r.Settings.ApiKey },
            "", root => Str(root, "translatedText") is { } t ? Completed(t) : Failed("LibreTranslate response contains no translation."), ct);

    private static TranslationUpdate Completed(string text) => new(TranslationUpdateKind.Completed, text);
    private static TranslationUpdate Failed(string error) => new(TranslationUpdateKind.Failed, Error: error);
    private static TranslationUpdate Incomplete(string error) => new(TranslationUpdateKind.Incomplete, Error: error);
    private static TranslationUpdate FormatIncomplete(string? reason) =>
        Incomplete(reason != null ? $"OpenAI Responses output was incomplete ({reason})." : "OpenAI Responses output was incomplete.");
    private static bool IsTruncated(string? f) =>
        string.Equals(f, "length", StringComparison.OrdinalIgnoreCase) || string.Equals(f, "content_filter", StringComparison.OrdinalIgnoreCase);

    internal static List<BaseLLMConfig.Message> BuildMessages(TranslationRequest r) =>
        [new() { role = "system", content = FormatPrompt(r) }, .. BuildResponsesInput(r)];

    internal static List<BaseLLMConfig.Message> BuildResponsesInput(TranslationRequest r) =>
        [.. r.Contexts.SelectMany(c => new BaseLLMConfig.Message[] { new() { role = "user", content = c.SourceText }, new() { role = "assistant", content = c.TranslatedText } }),
         new() { role = "user", content = $"🔤 {r.Text} 🔤" }];

    internal static string BuildInput(TranslationRequest r) =>
        r.Contexts.Count == 0
            ? $"🔤 {r.Text} 🔤"
            : $"Previous context (for reference only, do not translate or repeat):\n{string.Join("\n", r.Contexts.Select(c => $"{c.SourceText} → {c.TranslatedText}"))}\n🔤 {r.Text} 🔤";

    private static string FormatPrompt(TranslationRequest r) => string.Format(r.Settings.Prompt, r.Settings.TargetLanguage);
    private static string PrepareTraditionalText(TranslationRequest r) =>
        !r.Settings.ContextAware || r.Contexts.Count == 0 ? r.Text : $"{string.Join(" ", r.Contexts.Select(c => c.SourceText))} 🔤 {r.Text} 🔤";
    private static string RemoveThinking(string value) =>
        value.Contains("<think>", StringComparison.Ordinal) ? RegexPatterns.ModelThinking().Replace(value, "") : value;

    private static void ValidateUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("API URL is empty or invalid. Please configure a valid HTTP(S) URL.");
    }

    private static async Task<TranslationUpdate> SendJsonAndParseAsync(
        string url, object? body, string apiKey, Func<JsonElement, TranslationUpdate> parse,
        CancellationToken ct, HttpMethod? method = null, string? authScheme = null, Action<HttpRequestMessage>? configure = null)
    {
        using var response = await SendJsonAsync(url, body, apiKey, ct, method, authScheme, configure);
        if (!response.IsSuccessStatusCode) return await HttpErrorAsync(response, ct);
        using var doc = JsonDocument.Parse(await ReadBodyAsync(response.Content, ct));
        return parse(doc.RootElement);
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(
        string url, object? body, string apiKey, CancellationToken ct,
        HttpMethod? method = null, string? authScheme = null, Action<HttpRequestMessage>? configure = null)
    {
        ValidateUrl(url);
        using var req = new HttpRequestMessage(method ?? HttpMethod.Post, url);
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType()), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (authScheme == null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            else req.Headers.TryAddWithoutValidation("Authorization", $"{authScheme} {apiKey}");
        }
        configure?.Invoke(req);
        return await SendAsync(req, ct);
    }

    private static async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> op, int sec, string msg, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(sec));
        try { return await op(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(msg); }
    }

    private static Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
        WithTimeoutAsync(t => client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t), HeaderTimeoutSec, "Timed out waiting for translation server response headers.", ct);
    private static Task<string> ReadBodyAsync(HttpContent content, CancellationToken ct) =>
        WithTimeoutAsync(content.ReadAsStringAsync, ReadTimeoutSec, "Timed out reading translation response body.", ct);
    private static async Task<TranslationUpdate> HttpErrorAsync(HttpResponseMessage resp, CancellationToken ct) =>
        Failed($"HTTP {(int)resp.StatusCode} ({resp.StatusCode}): {await ReadBodyAsync(resp.Content, ct)}");

    private static JsonDocument? TryParseJson(ReadOnlySpan<byte> utf8)
    {
        try { return JsonDocument.Parse(utf8.ToArray()); }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Prop(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v : null;
    private static string? Str(JsonElement el, string name) =>
        Prop(el, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : null;
    private static JsonElement? FirstItem(JsonElement el, string name) =>
        Prop(el, name) is { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() > 0 ? a[0] : null;

    private static string? GetResponseStatus(JsonElement root) =>
        (Prop(root, "response") is { } resp ? Str(resp, "status") : null) ?? Str(root, "status");
    private static string? GetIncompleteReason(JsonElement root) =>
        (Prop(root, "response") is { } resp ? GetIncompleteReason(resp) : null)
        ?? (Prop(root, "incomplete_details") is { } d && Str(d, "reason") is { Length: > 0 } r ? r : null);
    private static string? GetErrorMessage(JsonElement root) =>
        Prop(root, "error") is { } e ? FormatError(e)
        : Prop(root, "response") is { } resp && Prop(resp, "error") is { } re ? FormatError(re)
        : Str(root, "message") is { Length: > 0 } m ? m : null;
    private static string FormatError(JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : Str(e, "message") is { Length: > 0 } m ? m : e.ToString();

    private sealed class ReasoningTextFilter
    {
        private const string Open = "<think>", Close = "</think>";
        private string pending = "";
        private bool inReasoning;

        public string Append(string value)
        {
            if (value.Length == 0) return "";
            if (!inReasoning && pending.Length == 0 && !value.Contains('<')) return value;
            pending += value;
            var visible = new StringBuilder(pending.Length);
            while (pending.Length > 0)
            {
                string tag = inReasoning ? Close : Open;
                int idx = pending.IndexOf(tag, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    if (!inReasoning) visible.Append(pending[..idx]);
                    pending = pending[(idx + tag.Length)..];
                    inReasoning = !inReasoning;
                    continue;
                }
                int keep = PrefixLen(pending, tag);
                if (!inReasoning && keep < pending.Length) visible.Append(pending[..(pending.Length - keep)]);
                pending = keep == 0 ? "" : pending[^keep..];
                break;
            }
            return visible.ToString();
        }

        public string Flush()
        {
            string v = inReasoning ? "" : pending;
            pending = "";
            return v;
        }

        private static int PrefixLen(string value, string tag)
        {
            for (int len = Math.Min(value.Length, tag.Length - 1); len > 0; len--)
                if (value.EndsWith(tag[..len], StringComparison.Ordinal)) return len;
            return 0;
        }
    }

    private readonly record struct StreamStep(string Delta = "", bool Completed = false, TranslationUpdate? Terminal = null, bool FlushBeforeTerminal = false);
}
