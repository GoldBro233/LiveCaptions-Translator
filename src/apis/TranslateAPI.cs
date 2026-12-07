using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis;

public static class TranslateAPI
{
    public const string OpenAIApiName = "OpenAI";

    public static readonly Dictionary<string, Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>>>
        TRANSLATE_FUNCTIONS = new() { [OpenAIApiName] = OpenAI };

    private const int HeaderTimeoutSec = 15;
    private const int ReadTimeoutSec = 30;
    private static readonly MediaTypeHeaderValue JsonMediaType = new("application/json") { CharSet = "utf-8" };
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
        if (!string.Equals(request.Settings.ApiName, OpenAIApiName, StringComparison.Ordinal))
        {
            yield return Failed($"Unsupported translation API: {request.Settings.ApiName}");
            yield break;
        }
        await foreach (var update in OpenAI(request, token).WithCancellation(token))
            yield return update;
    }

    public static string NormalizeOpenAIBaseUrl(string url)
    {
        string b = TextUtil.NormalizeUrl(url);
        foreach (string s in new[] { "/chat/completions", "/responses", "/models" })
            if (b.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return b[..^s.Length];
        return b;
    }

    public static string ResolveOpenAIEndpoint(TranslationSettingsSnapshot settings) =>
        NormalizeOpenAIBaseUrl(settings.ApiUrl) is { Length: > 0 } b
            ? b + (settings.Protocol == OpenAIProtocol.Responses ? "/responses" : "/chat/completions")
            : "";

    public static async Task<List<string>> FetchModelsAsync(string apiUrl, string apiKey, CancellationToken ct = default)
    {
        string baseUrl = NormalizeOpenAIBaseUrl(apiUrl);
        if (string.IsNullOrEmpty(baseUrl)) return [];
        try
        {
            string url = baseUrl + "/models";
            ValidateUrl(url);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyBearerAuth(req, apiKey);
            using var resp = await WithTimeoutAsync(t => client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t), 10, "Timed out fetching models.", ct);
            if (!resp.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await ReadBodyAsync(resp.Content, ct));
            var list = new List<string>();
            if (Prop(doc.RootElement, "data") is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var item in arr.EnumerateArray())
                    if (Str(item, "id") is { Length: > 0 } id) list.Add(id);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }
        catch { return []; }
    }

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(OpenAIConfig config, CancellationToken ct = default)
    {
        var protocol = Enum.TryParse<OpenAIProtocol>(config.Protocol, true, out var p) ? p : OpenAIProtocol.ChatCompletions;
        var snapshot = new TranslationSettingsSnapshot(
            OpenAIApiName, 0, "en-US", "Reply with OK.", false,
            config.ModelName, config.Temperature, config.ApiKey, config.ApiUrl,
            0, protocol, Stream: false, 0, new Dictionary<string, string>(0));
        var req = new TranslationRequest(Guid.Empty, 0, 1, "ping", true, [], snapshot);

        var sw = Stopwatch.StartNew();
        try
        {
            await foreach (var u in OpenAI(req, ct).WithCancellation(ct))
            {
                if (u.Kind == TranslationUpdateKind.Completed)
                    return (true, $"Connected ({sw.ElapsedMilliseconds} ms)");
                if (u.Kind is TranslationUpdateKind.Failed or TranslationUpdateKind.Incomplete)
                    return (false, u.Error ?? "Connection test failed.");
            }
            return (false, "No response received.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static async IAsyncEnumerable<TranslationUpdate> OpenAI(
        TranslationRequest req, [EnumeratorCancellation] CancellationToken token = default)
    {
        bool isResp = req.Settings.Protocol == OpenAIProtocol.Responses;
        string url = ResolveOpenAIEndpoint(req.Settings);
        byte[] payload = SerializeOpenAIRequestUtf8(req, isResp);

        if (!req.Settings.Stream)
        {
            TranslationUpdate result;
            try
            {
                using var resp = await SendUtf8JsonAsync(url, payload, req.Settings.ApiKey, token);
                if (!resp.IsSuccessStatusCode) result = await HttpErrorAsync(resp, token);
                else
                {
                    using var doc = JsonDocument.Parse(await ReadBodyAsync(resp.Content, token));
                    result = isResp ? ParseOpenAIResponsesRoot(doc.RootElement) : ParseChatCompletionsRoot(doc.RootElement);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { result = Failed(ex.Message); }

            if (result.Kind != TranslationUpdateKind.Completed) { yield return result; yield break; }
            if (string.IsNullOrWhiteSpace(result.Text)) { yield return Incomplete("Translation response contained no text."); yield break; }
            yield return new TranslationUpdate(TranslationUpdateKind.Text, result.Text);
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
            yield break;
        }

        HttpResponseMessage? streamResp;
        TranslationUpdate? setupError = null;
        try { streamResp = await SendUtf8JsonAsync(url, payload, req.Settings.ApiKey, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { streamResp = null; setupError = Failed(ex.Message); }

        if (setupError != null || streamResp == null) { yield return setupError ?? Failed("Failed to open response stream."); yield break; }
        using (streamResp)
        {
            if (!streamResp.IsSuccessStatusCode) { yield return await HttpErrorAsync(streamResp, token); yield break; }
            await using var stream = await streamResp.Content.ReadAsStreamAsync(token);
            var updates = isResp ? ParseOpenAIResponsesStreamAsync(stream, token) : ParseOpenAIChatCompletionsStreamAsync(stream, token);
            await foreach (var u in updates.WithCancellation(token))
                yield return u;
        }
    }

    [ThreadStatic] private static ArrayBufferWriter<byte>? tlsJsonBuf;
    [ThreadStatic] private static Utf8JsonWriter? tlsJsonWriter;

    internal static byte[] SerializeOpenAIRequestUtf8(TranslationRequest r, bool isResponses)
    {
        var buf = tlsJsonBuf;
        if (buf == null || buf.Capacity > 65536)
            tlsJsonBuf = buf = new ArrayBufferWriter<byte>(1024);
        else
            buf.ResetWrittenCount();

        var w = tlsJsonWriter;
        if (w == null)
            tlsJsonWriter = w = new Utf8JsonWriter(buf);
        else
            w.Reset(buf);

        w.WriteStartObject();
        w.WriteString("model"u8, r.Settings.ModelName);
        if (isResponses)
        {
            w.WriteString("instructions"u8, r.Settings.FormattedPrompt);
            w.WritePropertyName("input"u8);
            WriteMessageArray(w, r, includeSystem: false);
            w.WriteBoolean("store"u8, false);
        }
        else
        {
            w.WritePropertyName("messages"u8);
            WriteMessageArray(w, r, includeSystem: true);
        }
        w.WriteNumber("temperature"u8, r.Settings.Temperature);
        w.WriteBoolean("stream"u8, r.Settings.Stream);
        w.WriteEndObject();
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static void WriteMessageArray(Utf8JsonWriter w, TranslationRequest r, bool includeSystem)
    {
        w.WriteStartArray();
        if (includeSystem)
            WriteMsg(w, "system"u8, r.Settings.FormattedPrompt);
        for (int i = 0; i < r.Contexts.Count; i++)
        {
            var c = r.Contexts[i];
            WriteMsg(w, "user"u8, c.SourceText);
            WriteMsg(w, "assistant"u8, c.TranslatedText);
        }
        WriteMsg(w, "user"u8, $"🔤 {r.Text} 🔤");
        w.WriteEndArray();
    }

    private static void WriteMsg(Utf8JsonWriter w, ReadOnlySpan<byte> role, string content)
    {
        w.WriteStartObject();
        w.WriteString("role"u8, role);
        w.WriteString("content"u8, content);
        w.WriteEndObject();
    }

    internal static TranslationUpdate ParseOpenAIChatCompletionsBody(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseChatCompletionsRoot(doc.RootElement);
    }

    private static TranslationUpdate ParseChatCompletionsRoot(JsonElement root)
    {
        if (Prop(root, "error") is { } err) return Failed($"OpenAI error: {FormatError(err)}");
        if (FirstItem(root, "choices") is not { } choice) return Failed("OpenAI response is missing choices.");
        if (Str(choice, "finish_reason") is { } f && IsTruncated(f))
            return Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {f}).");
        return Prop(choice, "message") is { } m && Str(m, "content") is { } text
            ? Completed(CleanOutput(text))
            : Failed("OpenAI response is missing text content.");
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
            return Completed(CleanOutput(outputText));
        if (Prop(root, "output") is not { ValueKind: JsonValueKind.Array } output)
            return Failed("OpenAI Responses response is missing output text.");

        var sb = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (Str(item, "type") != "message" || Prop(item, "content") is not { ValueKind: JsonValueKind.Array } content) continue;
            foreach (var c in content.EnumerateArray())
                if (Str(c, "type") == "output_text" && Str(c, "text") is { } t) sb.Append(t);
        }
        return sb.Length == 0 ? Failed("OpenAI Responses response contains no output text.") : Completed(CleanOutput(sb.ToString()));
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
            var r = new Utf8JsonReader(data);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject)
                return new(Terminal: Failed("Invalid OpenAI Chat Completions event."));

            bool sawChoices = false;
            string delta = "";
            string? finish = null;

            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                if (r.TokenType != JsonTokenType.PropertyName) continue;
                if (r.ValueTextEquals("error"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.Null)
                    {
                        using var doc = JsonDocument.Parse(data.ToArray());
                        return new(Terminal: Failed($"OpenAI Chat Completions error: {FormatError(doc.RootElement.GetProperty("error"))}"));
                    }
                }
                else if (r.ValueTextEquals("choices"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.StartArray) return new(Terminal: Failed("OpenAI Chat Completions event is missing choices."));
                    sawChoices = true;
                    if (r.Read() && r.TokenType == JsonTokenType.StartObject)
                    {
                        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                        {
                            if (r.TokenType != JsonTokenType.PropertyName) continue;
                            if (r.ValueTextEquals("finish_reason"u8)) { r.Read(); if (r.TokenType == JsonTokenType.String) finish = r.GetString(); }
                            else if (r.ValueTextEquals("delta"u8))
                            {
                                r.Read();
                                if (r.TokenType == JsonTokenType.StartObject)
                                {
                                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                                    {
                                        if (r.TokenType != JsonTokenType.PropertyName) continue;
                                        if (r.ValueTextEquals("content"u8)) { r.Read(); if (r.TokenType == JsonTokenType.String) delta = r.GetString() ?? ""; }
                                        else { r.Read(); r.Skip(); }
                                    }
                                }
                                else r.Skip();
                            }
                            else { r.Read(); r.Skip(); }
                        }
                        while (r.Read() && r.TokenType != JsonTokenType.EndArray) r.Skip();
                    }
                }
                else { r.Read(); r.Skip(); }
            }

            if (!sawChoices) return new(Terminal: Failed("OpenAI Chat Completions event is missing choices."));
            return finish != null && IsTruncated(finish)
                ? new(delta, Terminal: Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finish})."), FlushBeforeTerminal: true)
                : new(delta, Completed: finish != null);
        }
        catch (JsonException ex) { return new(Terminal: Failed($"Invalid OpenAI Chat Completions event: {ex.Message}")); }
    }

    private static StreamStep HandleResponsesEventUtf8(ReadOnlySpan<byte> ev, ReadOnlySpan<byte> data)
    {
        bool isDelta = ev.SequenceEqual("response.output_text.delta"u8);
        if (isDelta || ev.IsEmpty)
        {
            try
            {
                var r = new Utf8JsonReader(data);
                if (r.Read() && r.TokenType == JsonTokenType.StartObject)
                {
                    string? delta = null, jsonType = null;
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        if (r.TokenType != JsonTokenType.PropertyName) continue;
                        if (r.ValueTextEquals("delta"u8)) { r.Read(); if (r.TokenType == JsonTokenType.String) delta = r.GetString() ?? ""; }
                        else if (ev.IsEmpty && r.ValueTextEquals("type"u8)) { r.Read(); if (r.TokenType == JsonTokenType.String) jsonType = r.GetString(); }
                        else { r.Read(); r.Skip(); }
                    }
                    if (isDelta || jsonType == "response.output_text.delta")
                        return delta != null ? new(delta) : new(Terminal: Failed("OpenAI Responses delta is missing text."));
                    if (jsonType != null) ev = Encoding.UTF8.GetBytes(jsonType);
                }
            }
            catch (JsonException) { if (isDelta) return new(Terminal: Failed("OpenAI Responses delta is missing text.")); }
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
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(4096), lineBuf = ArrayPool<byte>.Shared.Rent(1024);
        byte[] dataBuf = ArrayPool<byte>.Shared.Rent(1024), evBuf = ArrayPool<byte>.Shared.Rent(128);
        int lineLen = 0, dataLen = 0, evLen = 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    var rt = stream.ReadAsync(readBuf.AsMemory(), timeout.Token);
                    if (!rt.IsCompleted)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSec));
                        bytesRead = await rt.ConfigureAwait(false);
                        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                    else bytesRead = rt.Result;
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
                    if (nl < 0)
                    {
                        EnsureCapacity(ref lineBuf, lineLen + segLen);
                        Buffer.BlockCopy(readBuf, offset, lineBuf, lineLen, segLen);
                        lineLen += segLen;
                        break;
                    }

                    byte[] src = lineLen == 0 ? readBuf : lineBuf;
                    int srcOff = lineLen == 0 ? offset : 0;
                    int srcLen = lineLen + segLen;
                    if (lineLen > 0)
                    {
                        EnsureCapacity(ref lineBuf, srcLen);
                        Buffer.BlockCopy(readBuf, offset, lineBuf, lineLen, segLen);
                        src = lineBuf;
                        lineLen = 0;
                    }
                    offset = nl + 1;
                    if (srcLen > 0 && src[srcOff + srcLen - 1] == (byte)'\r') srcLen--;

                    if (srcLen == 0)
                    {
                        if (dataLen == 0) continue;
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
                        continue;
                    }
                    ProcessSseLine(src.AsSpan(srcOff, srcLen), ref evBuf, ref evLen, ref dataBuf, ref dataLen);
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
            var payload = line[6..];
            int s = 0, e = payload.Length;
            while (s < e && payload[s] <= (byte)' ') s++;
            while (e > s && payload[e - 1] <= (byte)' ') e--;
            payload = payload[s..e];
            EnsureCapacity(ref evBuf, payload.Length);
            payload.CopyTo(evBuf);
            evLen = payload.Length;
        }
    }

    private static void EnsureCapacity(ref byte[] buf, int needed)
    {
        if (needed <= buf.Length) return;
        byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, buf.Length * 2));
        Buffer.BlockCopy(buf, 0, bigger, 0, buf.Length);
        ArrayPool<byte>.Shared.Return(buf);
        buf = bigger;
    }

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

    private static string CleanOutput(string value)
    {
        if (value.Contains("<think>", StringComparison.Ordinal))
            value = RegexPatterns.ModelThinking().Replace(value, "");
        if (value.Contains("🔤", StringComparison.Ordinal))
            value = value.Replace("🔤", "", StringComparison.Ordinal);
        return value.Trim();
    }

    private static void ValidateUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("API URL is empty or invalid. Please configure a valid HTTP(S) URL.");
    }

    private static void ApplyBearerAuth(HttpRequestMessage req, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    private static async Task<HttpResponseMessage> SendUtf8JsonAsync(string url, byte[] utf8Json, string apiKey, CancellationToken ct)
    {
        ValidateUrl(url);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(utf8Json) { Headers = { ContentType = JsonMediaType } }
        };
        ApplyBearerAuth(req, apiKey);
        return await WithTimeoutAsync(t => client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t),
            HeaderTimeoutSec, "Timed out waiting for translation server response headers.", ct);
    }

    private static async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> op, int sec, string msg, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(sec));
        try { return await op(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(msg); }
    }

    private static Task<string> ReadBodyAsync(HttpContent content, CancellationToken ct) =>
        WithTimeoutAsync(content.ReadAsStringAsync, ReadTimeoutSec, "Timed out reading translation response body.", ct);
    private static async Task<TranslationUpdate> HttpErrorAsync(HttpResponseMessage resp, CancellationToken ct) =>
        Failed($"HTTP {(int)resp.StatusCode} ({resp.StatusCode}): {await ReadBodyAsync(resp.Content, ct)}");

    private static JsonDocument? TryParseJson(ReadOnlySpan<byte> utf8) { try { return JsonDocument.Parse(utf8.ToArray()); } catch (JsonException) { return null; } }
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
        private const string Open = "<think>", Close = "</think>", Marker = "🔤";
        private string pending = "";
        private bool inReasoning;

        public string Append(string value)
        {
            if (value.Length == 0) return "";
            if (!inReasoning && pending.Length == 0 && !value.Contains('<') && !value.Contains(Marker, StringComparison.Ordinal))
                return value;
            pending += value;
            var visible = new StringBuilder(pending.Length);
            while (pending.Length > 0)
            {
                string tag = inReasoning ? Close : Open;
                int idx = pending.IndexOf(tag, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    if (!inReasoning) AppendClean(visible, pending[..idx]);
                    pending = pending[(idx + tag.Length)..];
                    inReasoning = !inReasoning;
                    continue;
                }
                int keep = 0;
                for (int len = Math.Min(pending.Length, tag.Length - 1); len > 0; len--)
                    if (pending.EndsWith(tag[..len], StringComparison.Ordinal)) { keep = len; break; }
                if (!inReasoning && keep < pending.Length) AppendClean(visible, pending[..(pending.Length - keep)]);
                pending = keep == 0 ? "" : pending[^keep..];
                break;
            }
            return visible.ToString();
        }

        public string Flush()
        {
            string v = inReasoning ? "" : pending.Replace(Marker, "", StringComparison.Ordinal);
            pending = "";
            return v;
        }

        private static void AppendClean(StringBuilder sb, string chunk) =>
            sb.Append(chunk.Contains(Marker, StringComparison.Ordinal) ? chunk.Replace(Marker, "", StringComparison.Ordinal) : chunk);
    }

    private readonly record struct StreamStep(string Delta = "", bool Completed = false, TranslationUpdate? Terminal = null, bool FlushBeforeTerminal = false);
}
