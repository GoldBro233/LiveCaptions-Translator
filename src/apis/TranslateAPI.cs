using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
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

        private const int HeaderTimeoutSeconds = 15;
        private const int ReadTimeoutSeconds = 30;
        private static readonly HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };

        public static async IAsyncEnumerable<TranslationUpdate> TranslateAsync(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            if (!TRANSLATE_FUNCTIONS.TryGetValue(request.Settings.ApiName, out var function))
            {
                yield return Failed($"Unsupported translation API: {request.Settings.ApiName}");
                yield break;
            }
            await foreach (var update in function(request, token).WithCancellation(token))
                yield return update;
        }

        public static string NormalizeOpenAIBaseUrl(string url)
        {
            string baseUrl = TextUtil.NormalizeUrl(url);
            foreach (string suffix in new[] { "/chat/completions", "/responses" })
            {
                if (baseUrl.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return baseUrl[..^suffix.Length];
            }
            return baseUrl;
        }

        public static string ResolveOpenAIEndpoint(TranslationSettingsSnapshot settings)
        {
            string baseUrl = NormalizeOpenAIBaseUrl(settings.ApiUrl);
            return baseUrl.Length == 0
                ? baseUrl
                : baseUrl + (settings.Protocol == OpenAIProtocol.Responses ? "/responses" : "/chat/completions");
        }

        private static Func<TranslationRequest, CancellationToken, IAsyncEnumerable<TranslationUpdate>> Single(
            Func<TranslationRequest, CancellationToken, Task<TranslationUpdate>> operation) =>
            (request, token) => SingleResultAsync(ct => operation(request, ct), token);

        private static async IAsyncEnumerable<TranslationUpdate> SingleResultAsync(
            Func<CancellationToken, Task<TranslationUpdate>> operation,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            TranslationUpdate result;
            try { result = await operation(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { result = Failed(ex.Message); }

            if (result.Kind != TranslationUpdateKind.Completed)
            {
                yield return result;
                yield break;
            }
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                yield return Incomplete("Translation response contained no text.");
                yield break;
            }
            yield return new TranslationUpdate(TranslationUpdateKind.Text, result.Text);
            yield return new TranslationUpdate(TranslationUpdateKind.Completed);
        }

        private static async IAsyncEnumerable<TranslationUpdate> OpenAI(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            bool isResponses = request.Settings.Protocol == OpenAIProtocol.Responses;
            object body = isResponses
                ? new { model = request.Settings.ModelName, instructions = FormatPrompt(request), input = BuildResponsesInput(request), temperature = request.Settings.Temperature, stream = request.Settings.Stream, store = false }
                : new { model = request.Settings.ModelName, messages = BuildMessages(request), temperature = request.Settings.Temperature, stream = request.Settings.Stream };

            string endpoint = ResolveOpenAIEndpoint(request.Settings);
            if (!request.Settings.Stream)
            {
                await foreach (var update in SingleResultAsync(
                    ct => SendJsonAndParseAsync(endpoint, body, request.Settings.ApiKey,
                        isResponses ? ParseOpenAIResponsesBody : ParseOpenAIChatCompletionsBody, ct), token)
                    .WithCancellation(token))
                    yield return update;
                yield break;
            }

            using var response = await SendJsonAsync(endpoint, body, request.Settings.ApiKey, token);
            if (!response.IsSuccessStatusCode)
            {
                yield return await CreateHttpErrorAsync(response, token);
                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var parser = isResponses ? ParseOpenAIResponsesStreamAsync(stream, token) : ParseOpenAIChatCompletionsStreamAsync(stream, token);
            await foreach (var update in parser.WithCancellation(token))
                yield return update;
        }

        internal static TranslationUpdate ParseOpenAIChatCompletionsBody(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (TryGetNonNull(root, "error", out var error))
                return Failed($"OpenAI error: {FormatError(error)}");
            if (!TryGetFirstArrayItem(root, "choices", out var choice))
                return Failed("OpenAI response is missing choices.");
            if (TryGetString(choice, "finish_reason", out var finish) && IsTruncated(finish))
                return Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finish}).");
            if (!TryGetNonNull(choice, "message", out var msg) || !TryGetString(msg, "content", out var content))
                return Failed("OpenAI response is missing text content.");
            return Completed(RemoveThinking(content));
        }

        internal static async IAsyncEnumerable<TranslationUpdate> ParseOpenAIChatCompletionsStreamAsync(
            Stream stream, [EnumeratorCancellation] CancellationToken token = default)
        {
            bool completed = false;
            var filter = new ReasoningTextFilter();

            await foreach (var item in ReadSseAsync(stream, token).WithCancellation(token))
            {
                if (item.Data == "[DONE]")
                {
                    completed = true;
                    continue;
                }
                if (!TryParseChatDelta(item.Data, out var delta, out var finishReason, out var error))
                {
                    yield return Failed(error ?? "Invalid OpenAI Chat Completions stream event.");
                    yield break;
                }

                string visible = filter.Append(delta);
                if (visible.Length > 0)
                    yield return new TranslationUpdate(TranslationUpdateKind.Text, visible);

                if (finishReason != null)
                {
                    if (IsTruncated(finishReason))
                    {
                        string tail = filter.Flush();
                        if (tail.Length > 0)
                            yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                        yield return Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finishReason}).");
                        yield break;
                    }
                    completed = true;
                }
            }

            string rest = filter.Flush();
            if (rest.Length > 0)
                yield return new TranslationUpdate(TranslationUpdateKind.Text, rest);
            yield return completed
                ? new TranslationUpdate(TranslationUpdateKind.Completed)
                : Incomplete("The OpenAI Chat Completions stream ended before completion.");
        }

        internal static TranslationUpdate ParseOpenAIResponsesBody(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (TryGetNonNull(root, "error", out var error))
                return Failed($"OpenAI Responses error: {FormatError(error)}");

            if (TryGetString(root, "status", out var status))
            {
                if (status.Equals("failed", StringComparison.OrdinalIgnoreCase))
                    return Failed(GetErrorMessage(root) ?? "OpenAI Responses reported a failure.");
                if (status.Equals("incomplete", StringComparison.OrdinalIgnoreCase))
                    return FormatIncomplete(GetIncompleteReason(root));
            }

            if (TryGetString(root, "output_text", out var outputText) && outputText.Length > 0)
                return Completed(RemoveThinking(outputText));
            if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
                return Failed("OpenAI Responses response is missing output text.");

            var sb = new StringBuilder();
            foreach (var item in output.EnumerateArray())
            {
                if (!TryGetString(item, "type", out var t) || t != "message" ||
                    !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var c in content.EnumerateArray())
                {
                    if (TryGetString(c, "type", out var ct) && ct == "output_text" && TryGetString(c, "text", out var text))
                        sb.Append(text);
                }
            }
            return sb.Length == 0 ? Failed("OpenAI Responses response contains no output text.") : Completed(RemoveThinking(sb.ToString()));
        }

        internal static async IAsyncEnumerable<TranslationUpdate> ParseOpenAIResponsesStreamAsync(
            Stream stream, [EnumeratorCancellation] CancellationToken token = default)
        {
            bool completed = false;
            var filter = new ReasoningTextFilter();

            await foreach (var item in ReadSseAsync(stream, token).WithCancellation(token))
            {
                using var doc = TryParseJson(item.Data);
                var root = doc?.RootElement ?? default;
                string eventType = !string.IsNullOrEmpty(item.Event)
                    ? item.Event
                    : (doc != null && TryGetString(root, "type", out var dt) ? dt : "");

                if (eventType == "response.output_text.delta")
                {
                    if (doc == null || !TryGetString(root, "delta", out var delta))
                    {
                        yield return Failed("OpenAI Responses delta is missing text.");
                        yield break;
                    }
                    string visible = filter.Append(delta);
                    if (visible.Length > 0)
                        yield return new TranslationUpdate(TranslationUpdateKind.Text, visible);
                }
                else if (eventType is "response.completed" or "response.incomplete")
                {
                    string? status = eventType == "response.incomplete" ? "incomplete" : GetResponseStatus(root);
                    if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
                    {
                        string tail = filter.Flush();
                        if (tail.Length > 0)
                            yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                        yield return FormatIncomplete(doc != null ? GetIncompleteReason(root) : null);
                        yield break;
                    }
                    if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return Failed((doc != null ? GetErrorMessage(root) : null) ?? "OpenAI Responses reported a failure.");
                        yield break;
                    }
                    completed = true;
                }
                else if (eventType is "response.failed" or "error")
                {
                    yield return Failed((doc != null ? GetErrorMessage(root) : null)
                        ?? $"OpenAI Responses reported {(eventType == "error" ? "an error" : "a failure")}.");
                    yield break;
                }
            }

            string rest = filter.Flush();
            if (rest.Length > 0)
                yield return new TranslationUpdate(TranslationUpdateKind.Text, rest);
            yield return completed
                ? new TranslationUpdate(TranslationUpdateKind.Completed)
                : Incomplete("The OpenAI Responses stream ended before completion.");
        }

        private static Task<TranslationUpdate> SendOllamaAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                TextUtil.NormalizeUrl(req.Settings.ApiUrl + "/api/chat"),
                new { model = req.Settings.ModelName, messages = BuildMessages(req), temperature = req.Settings.Temperature, stream = false, keep_alive = req.Settings.KeepAlive, think = false },
                "",
                body =>
                {
                    using var doc = JsonDocument.Parse(body);
                    return TryGetNonNull(doc.RootElement, "message", out var msg) && TryGetString(msg, "content", out var content)
                        ? Completed(RemoveThinking(content))
                        : Failed("Ollama response is missing text content.");
                },
                token);

        private static Task<TranslationUpdate> SendLMStudioAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                TextUtil.NormalizeUrl(req.Settings.ApiUrl) + "/chat",
                new { model = req.Settings.ModelName, system_prompt = FormatPrompt(req), input = BuildInput(req), temperature = req.Settings.Temperature, stream = false, store = false },
                "",
                body =>
                {
                    using var doc = JsonDocument.Parse(body);
                    if (!doc.RootElement.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
                        return Failed("LM Studio response is missing output.");
                    foreach (var item in output.EnumerateArray())
                    {
                        if (TryGetString(item, "type", out var t) && t == "message" && TryGetString(item, "content", out var content))
                            return Completed(RemoveThinking(content));
                    }
                    return Failed("LM Studio response contains no message text.");
                },
                token);

        private static Task<TranslationUpdate> SendOpenRouterAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                "https://openrouter.ai/api/v1/chat/completions",
                new { model = req.Settings.ModelName, messages = BuildMessages(req), temperature = req.Settings.Temperature, stream = false },
                req.Settings.ApiKey,
                body =>
                {
                    using var doc = JsonDocument.Parse(body);
                    if (TryGetNonNull(doc.RootElement, "error", out var error))
                        return Failed($"OpenRouter error: {FormatError(error)}");
                    if (!TryGetFirstArrayItem(doc.RootElement, "choices", out var choice) ||
                        !TryGetNonNull(choice, "message", out var msg) || !TryGetString(msg, "content", out var content))
                        return Failed("OpenRouter response is missing choices.");
                    return Completed(RemoveThinking(content));
                },
                token);

        private static Task<TranslationUpdate> SendGoogleAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={Uri.EscapeDataString(req.Settings.TargetLanguage)}&q={Uri.EscapeDataString(PrepareTraditionalText(req))}",
                null, "",
                body =>
                {
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    return r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 0 &&
                        r[0].ValueKind == JsonValueKind.Array && r[0].GetArrayLength() > 0 &&
                        r[0][0].GetString() is string text
                        ? Completed(text)
                        : Failed("Google response contains no translation.");
                },
                token, HttpMethod.Get);

        private static async Task<TranslationUpdate> SendGoogle2Async(TranslationRequest req, CancellationToken token)
        {
            string url = $"https://dictionaryextension-pa.googleapis.com/v1/dictionaryExtensionData?language={Uri.EscapeDataString(req.Settings.TargetLanguage)}&key=AIzaSyA6EEtrDCfBkHV8uU2lgGY-N383ZgAOo7Y&term={Uri.EscapeDataString(PrepareTraditionalText(req))}&strategy=2";
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            msg.Headers.Add("x-referer", "chrome-extension://mgijmajocgfcbeboacabfgobmjgjcoja");
            using var response = await SendAsync(msg, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            using var doc = JsonDocument.Parse(await ReadBodyAsync(response.Content, token));
            return TryGetNonNull(doc.RootElement, "translateResponse", out var tr) && TryGetString(tr, "translateText", out var text)
                ? Completed(text)
                : Failed("Google2 response contains no translation.");
        }

        private static Task<TranslationUpdate> SendDeepLAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                TextUtil.NormalizeUrl(req.Settings.ApiUrl),
                new { text = new[] { PrepareTraditionalText(req) }, target_lang = MapLang(DeepLConfig.SupportedLanguages, req.Settings.TargetLanguage) },
                req.Settings.ApiKey,
                body =>
                {
                    using var doc = JsonDocument.Parse(body);
                    return TryGetFirstArrayItem(doc.RootElement, "translations", out var item) && TryGetString(item, "text", out var text)
                        ? Completed(text)
                        : Failed("DeepL response contains no translation.");
                },
                token, authScheme: "DeepL-Auth-Key");

        private static Task<TranslationUpdate> SendYoudaoAsync(TranslationRequest req, CancellationToken token) =>
            SendSignedFormAsync(req, YoudaoConfig.SupportedLanguages, "AppKey", "appKey", body =>
            {
                using var doc = JsonDocument.Parse(body);
                string? code = TryGetString(doc.RootElement, "errorCode", out var c) ? c : null;
                if (code != "0")
                    return Failed($"Youdao error: {code}");
                return TryGetFirstArrayItem(doc.RootElement, "translation", out var item) && item.GetString() is string text
                    ? Completed(text)
                    : Failed("Youdao response contains no translation.");
            }, token);

        private static Task<TranslationUpdate> SendBaiduAsync(TranslationRequest req, CancellationToken token) =>
            SendSignedFormAsync(req, BaiduConfig.SupportedLanguages, "AppId", "appid", body =>
            {
                using var doc = JsonDocument.Parse(body);
                if (TryGetString(doc.RootElement, "error_code", out var code) && code != "0")
                    return Failed($"Baidu error: {code}");
                return TryGetFirstArrayItem(doc.RootElement, "trans_result", out var item) && TryGetString(item, "dst", out var text)
                    ? Completed(text)
                    : Failed("Baidu response contains no translation.");
            }, token);

        private static async Task<TranslationUpdate> SendSignedFormAsync(
            TranslationRequest req, Dictionary<string, string> langs, string paramKey, string formKey,
            Func<string, TranslationUpdate> parse, CancellationToken token)
        {
            ValidateUrl(req.Settings.ApiUrl);
            string text = PrepareTraditionalText(req);
            string appId = req.Settings.Parameter(paramKey);
            string salt = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            string sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{appId}{text}{salt}{req.Settings.ApiSecret}"))).ToLowerInvariant();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["q"] = text, ["from"] = "auto", ["to"] = MapLang(langs, req.Settings.TargetLanguage),
                [formKey] = appId, ["salt"] = salt, ["sign"] = sign
            });
            using var msg = new HttpRequestMessage(HttpMethod.Post, req.Settings.ApiUrl) { Content = content };
            using var response = await SendAsync(msg, token);
            return response.IsSuccessStatusCode ? parse(await ReadBodyAsync(response.Content, token)) : await CreateHttpErrorAsync(response, token);
        }

        private static Task<TranslationUpdate> SendMTranServerAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                TextUtil.NormalizeUrl(req.Settings.ApiUrl),
                new { text = PrepareTraditionalText(req), to = MapLang(MTranServerConfig.SupportedLanguages, req.Settings.TargetLanguage), from = req.Settings.Parameter("SourceLanguage") },
                req.Settings.ApiKey,
                body => ExtractStringField(body, "result", "MTranServer"),
                token);

        private static Task<TranslationUpdate> SendLibreTranslateAsync(TranslationRequest req, CancellationToken token) =>
            SendJsonAndParseAsync(
                TextUtil.NormalizeUrl(req.Settings.ApiUrl),
                new { q = PrepareTraditionalText(req), target = MapLang(LibreTranslateConfig.SupportedLanguages, req.Settings.TargetLanguage), source = "auto", format = "text", api_key = req.Settings.ApiKey },
                "",
                body => ExtractStringField(body, "translatedText", "LibreTranslate"),
                token);

        private static TranslationUpdate ExtractStringField(string body, string field, string apiName)
        {
            using var doc = JsonDocument.Parse(body);
            return TryGetString(doc.RootElement, field, out var text)
                ? Completed(text)
                : Failed($"{apiName} response contains no translation.");
        }

        private static string MapLang(Dictionary<string, string> map, string lang) => map.GetValueOrDefault(lang, lang);
        private static TranslationUpdate Completed(string text) => new(TranslationUpdateKind.Completed, text);
        private static TranslationUpdate Failed(string error) => new(TranslationUpdateKind.Failed, Error: error);
        private static TranslationUpdate Incomplete(string error) => new(TranslationUpdateKind.Incomplete, Error: error);
        private static TranslationUpdate FormatIncomplete(string? reason) =>
            Incomplete(reason != null ? $"OpenAI Responses output was incomplete ({reason})." : "OpenAI Responses output was incomplete.");

        private static bool IsTruncated(string? finishReason) =>
            string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase);

        internal static List<BaseLLMConfig.Message> BuildMessages(TranslationRequest request)
        {
            var messages = new List<BaseLLMConfig.Message> { new() { role = "system", content = FormatPrompt(request) } };
            messages.AddRange(BuildResponsesInput(request));
            return messages;
        }

        internal static List<BaseLLMConfig.Message> BuildResponsesInput(TranslationRequest request)
        {
            var items = new List<BaseLLMConfig.Message>(request.Contexts.Count * 2 + 1);
            foreach (var c in request.Contexts)
            {
                items.Add(new() { role = "user", content = c.SourceText });
                items.Add(new() { role = "assistant", content = c.TranslatedText });
            }
            items.Add(new() { role = "user", content = $"🔤 {request.Text} 🔤" });
            return items;
        }

        internal static string BuildInput(TranslationRequest request)
        {
            if (request.Contexts.Count == 0)
                return $"🔤 {request.Text} 🔤";
            var sb = new StringBuilder().AppendLine("Previous context (for reference only, do not translate or repeat):");
            foreach (var c in request.Contexts)
                sb.Append(c.SourceText).Append(" → ").AppendLine(c.TranslatedText);
            return sb.Append("🔤 ").Append(request.Text).Append(" 🔤").ToString();
        }

        private static string FormatPrompt(TranslationRequest r) => string.Format(r.Settings.Prompt, r.Settings.TargetLanguage);
        private static string PrepareTraditionalText(TranslationRequest r) =>
            !r.Settings.ContextAware || r.Contexts.Count == 0
                ? r.Text
                : $"{string.Join(" ", r.Contexts.Select(c => c.SourceText))} 🔤 {r.Text} 🔤";
        private static string RemoveThinking(string value) => RegexPatterns.ModelThinking().Replace(value, "");

        private static void ValidateUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("API URL is empty or invalid. Please configure a valid HTTP(S) URL.");
        }

        private static async Task<TranslationUpdate> SendJsonAndParseAsync(
            string url, object? body, string apiKey, Func<string, TranslationUpdate> parse,
            CancellationToken token, HttpMethod? method = null, string? authScheme = null)
        {
            using var response = await SendJsonAsync(url, body, apiKey, token, method, authScheme);
            return response.IsSuccessStatusCode
                ? parse(await ReadBodyAsync(response.Content, token))
                : await CreateHttpErrorAsync(response, token);
        }

        private static async Task<HttpResponseMessage> SendJsonAsync(
            string url, object? body, string apiKey, CancellationToken token,
            HttpMethod? method = null, string? authScheme = null)
        {
            ValidateUrl(url);
            using var request = new HttpRequestMessage(method ?? HttpMethod.Post, url);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType()), Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (authScheme == null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                else
                    request.Headers.TryAddWithoutValidation("Authorization", $"{authScheme} {apiKey}");
            }
            return await SendAsync(request, token);
        }

        private static async Task<T> WithTimeoutAsync<T>(
            Func<CancellationToken, Task<T>> operation, int seconds, string timeoutMessage, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try { return await operation(timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(timeoutMessage);
            }
        }

        private static Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            WithTimeoutAsync(ct => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct),
                HeaderTimeoutSeconds, "Timed out waiting for translation server response headers.", token);

        private static Task<string> ReadBodyAsync(HttpContent content, CancellationToken token) =>
            WithTimeoutAsync(ct => content.ReadAsStringAsync(ct),
                ReadTimeoutSeconds, "Timed out reading translation response body.", token);

        private static async Task<TranslationUpdate> CreateHttpErrorAsync(HttpResponseMessage response, CancellationToken token) =>
            Failed($"HTTP {(int)response.StatusCode} ({response.StatusCode}): {await ReadBodyAsync(response.Content, token)}");

        internal static async IAsyncEnumerable<SseEvent> ReadSseAsync(
            Stream stream, [EnumeratorCancellation] CancellationToken token = default)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, false, leaveOpen: true);
            string? eventName = null;
            var data = new StringBuilder();
            while (true)
            {
                string? line = await WithTimeoutAsync(ct => reader.ReadLineAsync(ct).AsTask(),
                    ReadTimeoutSeconds, "Timed out waiting for next translation stream chunk.", token);
                if (line is null or "")
                {
                    if (data.Length > 0)
                    {
                        if (data[^1] == '\n')
                            data.Length--;
                        yield return new SseEvent(eventName ?? "", data.ToString());
                        data.Clear();
                        eventName = null;
                    }
                    if (line == null)
                        yield break;
                    continue;
                }
                if (line.StartsWith(':'))
                    continue;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                    eventName = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                    data.Append(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]).Append('\n');
            }
        }

        private static bool TryParseChatDelta(string json, out string delta, out string? finishReason, out string? error)
        {
            delta = "";
            finishReason = null;
            error = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (TryGetNonNull(root, "error", out var err))
                {
                    error = $"OpenAI Chat Completions error: {FormatError(err)}";
                    return false;
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                {
                    error = "OpenAI Chat Completions event is missing choices.";
                    return false;
                }
                if (choices.GetArrayLength() == 0)
                    return true;

                var choice = choices[0];
                if (TryGetString(choice, "finish_reason", out var finish))
                    finishReason = finish;
                if (TryGetNonNull(choice, "delta", out var deltaEl) && TryGetString(deltaEl, "content", out var content))
                    delta = content;
                return true;
            }
            catch (JsonException ex)
            {
                error = $"Invalid OpenAI Chat Completions event: {ex.Message}";
                return false;
            }
        }

        private static JsonDocument? TryParseJson(string json)
        {
            try { return JsonDocument.Parse(json); }
            catch (JsonException) { return null; }
        }

        private static bool TryGetNonNull(JsonElement el, string name, out JsonElement value)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out value) &&
                value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return true;
            value = default;
            return false;
        }

        private static bool TryGetString(JsonElement el, string name, out string value)
        {
            value = "";
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                value = prop.GetString() ?? "";
                return true;
            }
            return false;
        }

        private static bool TryGetFirstArrayItem(JsonElement el, string name, out JsonElement item)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var arr) &&
                arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                item = arr[0];
                return true;
            }
            item = default;
            return false;
        }

        private static string? GetResponseStatus(JsonElement root) =>
            TryGetNonNull(root, "response", out var resp) && TryGetString(resp, "status", out var s) ? s
            : TryGetString(root, "status", out var rootStatus) ? rootStatus : null;

        private static string? GetIncompleteReason(JsonElement root) =>
            TryGetNonNull(root, "response", out var resp) && GetIncompleteReason(resp) is string nested ? nested
            : TryGetNonNull(root, "incomplete_details", out var details) && TryGetString(details, "reason", out var reason) && !string.IsNullOrWhiteSpace(reason) ? reason : null;

        private static string? GetErrorMessage(JsonElement root) =>
            TryGetNonNull(root, "error", out var err) ? FormatError(err)
            : TryGetNonNull(root, "response", out var resp) && TryGetNonNull(resp, "error", out var rErr) ? FormatError(rErr)
            : TryGetString(root, "message", out var msg) && !string.IsNullOrWhiteSpace(msg) ? msg : null;

        private static string FormatError(JsonElement err) =>
            err.ValueKind == JsonValueKind.String ? err.GetString() ?? ""
            : TryGetString(err, "message", out var msg) && !string.IsNullOrWhiteSpace(msg) ? msg : err.ToString();

        private sealed class ReasoningTextFilter
        {
            private const string OpenTag = "<think>";
            private const string CloseTag = "</think>";
            private string pending = "";
            private bool inReasoning;

            public string Append(string value)
            {
                if (value.Length == 0)
                    return "";
                pending += value;
                var visible = new StringBuilder();
                while (pending.Length > 0)
                {
                    if (inReasoning)
                    {
                        int close = pending.IndexOf(CloseTag, StringComparison.Ordinal);
                        if (close < 0)
                        {
                            int keep = PrefixLen(pending, CloseTag);
                            pending = keep == 0 ? "" : pending[^keep..];
                            break;
                        }
                        pending = pending[(close + CloseTag.Length)..];
                        inReasoning = false;
                        continue;
                    }
                    int open = pending.IndexOf(OpenTag, StringComparison.Ordinal);
                    if (open >= 0)
                    {
                        visible.Append(pending[..open]);
                        pending = pending[(open + OpenTag.Length)..];
                        inReasoning = true;
                        continue;
                    }
                    int prefix = PrefixLen(pending, OpenTag);
                    if (prefix == pending.Length)
                        break;
                    int cut = pending.Length - prefix;
                    visible.Append(pending[..cut]);
                    pending = prefix == 0 ? "" : pending[cut..];
                    break;
                }
                return visible.ToString();
            }

            public string Flush()
            {
                string value = inReasoning ? "" : pending;
                pending = "";
                return value;
            }

            private static int PrefixLen(string value, string tag)
            {
                for (int len = Math.Min(value.Length, tag.Length - 1); len > 0; len--)
                {
                    if (value.EndsWith(tag[..len], StringComparison.Ordinal))
                        return len;
                }
                return 0;
            }
        }

        internal sealed record SseEvent(string Event, string Data);
    }
}
