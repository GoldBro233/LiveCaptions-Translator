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
            { "Google", Google },
            { "Google2", Google2 },
            { "Ollama", Ollama },
            { "OpenAI", OpenAI },
            { "LMStudio", LMStudio },
            { "DeepL", DeepL },
            { "OpenRouter", OpenRouter },
            { "Youdao", Youdao },
            { "MTranServer", MTranServer },
            { "Baidu", Baidu },
            { "LibreTranslate", LibreTranslate },
        };

        public static readonly List<string> LLM_BASED_APIS = new()
        {
            "Ollama", "OpenAI", "OpenRouter", "LMStudio"
        };

        public static readonly List<string> NO_CONFIG_APIS = new()
        {
            "Google", "Google2"
        };

        private const int ResponseHeaderTimeoutSeconds = 15;
        private const int StreamReadTimeoutSeconds = 30;
        private static readonly HttpClient client = new()
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        public static async IAsyncEnumerable<TranslationUpdate> TranslateAsync(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            if (!TRANSLATE_FUNCTIONS.TryGetValue(request.Settings.ApiName, out var function))
            {
                yield return new TranslationUpdate(
                    TranslationUpdateKind.Failed,
                    Error: $"Unsupported translation API: {request.Settings.ApiName}");
                yield break;
            }

            await foreach (var update in function(request, token).WithCancellation(token))
                yield return update;
        }

        public static string NormalizeOpenAIBaseUrl(string url)
        {
            string baseUrl = TextUtil.NormalizeUrl(url);
            if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return baseUrl[..^"/chat/completions".Length];
            if (baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                return baseUrl[..^"/responses".Length];
            return baseUrl;
        }

        public static string ResolveOpenAIEndpoint(TranslationSettingsSnapshot settings)
        {
            string baseUrl = NormalizeOpenAIBaseUrl(settings.ApiUrl);
            if (baseUrl.Length == 0)
                return baseUrl;

            string protocolSuffix = settings.Protocol == OpenAIProtocol.Responses
                ? "/responses"
                : "/chat/completions";
            return baseUrl + protocolSuffix;
        }

        private static async IAsyncEnumerable<TranslationUpdate> SingleResultAsync(
            Func<CancellationToken, Task<TranslationUpdate>> operation,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            TranslationUpdate result;
            try
            {
                result = await operation(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new TranslationUpdate(TranslationUpdateKind.Failed, Error: ex.Message);
            }

            if (result.Kind == TranslationUpdateKind.Completed)
            {
                if (string.IsNullOrWhiteSpace(result.Text))
                {
                    yield return new TranslationUpdate(
                        TranslationUpdateKind.Incomplete,
                        Error: "Translation response contained no text.");
                    yield break;
                }

                yield return new TranslationUpdate(TranslationUpdateKind.Text, result.Text);
                yield return new TranslationUpdate(TranslationUpdateKind.Completed);
                yield break;
            }

            yield return result;
        }

        private static async IAsyncEnumerable<TranslationUpdate> OpenAI(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            if (request.Settings.Protocol == OpenAIProtocol.Responses)
            {
                await foreach (var update in OpenAIResponses(request, token).WithCancellation(token))
                    yield return update;
                yield break;
            }

            await foreach (var update in OpenAIChatCompletions(request, token).WithCancellation(token))
                yield return update;
        }

        private static async IAsyncEnumerable<TranslationUpdate> OpenAIChatCompletions(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            var body = new ChatCompletionsRequestData(
                request.Settings.ModelName,
                BuildMessages(request),
                request.Settings.Temperature)
            {
                stream = request.Settings.Stream
            };

            if (!request.Settings.Stream)
            {
                await foreach (var update in SingleResultAsync(
                    cancellationToken => SendOpenAIChatCompletionsAsync(request, body, cancellationToken), token)
                    .WithCancellation(token))
                    yield return update;
                yield break;
            }

            using var response = await SendJsonAsync(
                ResolveOpenAIEndpoint(request.Settings),
                body,
                request.Settings.ApiKey,
                token);
            if (!response.IsSuccessStatusCode)
            {
                yield return await CreateHttpErrorAsync(response, token);
                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await foreach (var update in ParseOpenAIChatCompletionsStreamAsync(stream, token).WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendOpenAIChatCompletionsAsync(
            TranslationRequest request,
            ChatCompletionsRequestData body,
            CancellationToken token)
        {
            using var response = await SendJsonAsync(
                ResolveOpenAIEndpoint(request.Settings), body, request.Settings.ApiKey, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);

            string responseBody = await ReadAsStringWithTimeoutAsync(response.Content, token);
            return ParseOpenAIChatCompletionsBody(responseBody);
        }

        internal static TranslationUpdate ParseOpenAIChatCompletionsBody(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (TryGetNonNullProperty(root, "error", out var error))
                return Failed($"OpenAI error: {FormatErrorElement(error)}");

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return Failed("OpenAI response is missing choices.");

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finish) &&
                finish.ValueKind == JsonValueKind.String)
            {
                string? finishReason = finish.GetString();
                if (IsTruncatedFinishReason(finishReason))
                    return Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finishReason}).");
            }

            if (!choice.TryGetProperty("message", out var message) ||
                !message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String)
                return Failed("OpenAI response is missing text content.");

            return Completed(RemoveModelThinking(content.GetString() ?? string.Empty));
        }

        internal static async IAsyncEnumerable<TranslationUpdate> ParseOpenAIChatCompletionsStreamAsync(
            Stream stream,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            bool completed = false;
            var reasoningFilter = new ReasoningTextFilter();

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

                string visibleDelta = reasoningFilter.Append(delta);
                if (visibleDelta.Length > 0)
                    yield return new TranslationUpdate(TranslationUpdateKind.Text, visibleDelta);

                if (finishReason != null)
                {
                    if (IsTruncatedFinishReason(finishReason))
                    {
                        string tail = reasoningFilter.Flush();
                        if (tail.Length > 0)
                            yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                        yield return Incomplete($"OpenAI Chat Completions output was truncated (finish_reason: {finishReason}).");
                        yield break;
                    }
                    completed = true;
                }
            }

            string remainingText = reasoningFilter.Flush();
            if (remainingText.Length > 0)
                yield return new TranslationUpdate(TranslationUpdateKind.Text, remainingText);
            yield return completed
                ? new TranslationUpdate(TranslationUpdateKind.Completed)
                : Incomplete("The OpenAI Chat Completions stream ended before completion.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> OpenAIResponses(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            var body = new
            {
                model = request.Settings.ModelName,
                instructions = FormatPrompt(request),
                input = BuildResponsesInput(request),
                temperature = request.Settings.Temperature,
                stream = request.Settings.Stream,
                store = false
            };

            if (!request.Settings.Stream)
            {
                await foreach (var update in SingleResultAsync(
                    cancellationToken => SendOpenAIResponsesAsync(request, body, cancellationToken), token)
                    .WithCancellation(token))
                    yield return update;
                yield break;
            }

            using var response = await SendJsonAsync(
                ResolveOpenAIEndpoint(request.Settings),
                body,
                request.Settings.ApiKey,
                token);
            if (!response.IsSuccessStatusCode)
            {
                yield return await CreateHttpErrorAsync(response, token);
                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await foreach (var update in ParseOpenAIResponsesStreamAsync(stream, token).WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendOpenAIResponsesAsync(
            TranslationRequest request,
            object body,
            CancellationToken token)
        {
            using var response = await SendJsonAsync(
                ResolveOpenAIEndpoint(request.Settings), body, request.Settings.ApiKey, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);

            string responseBody = await ReadAsStringWithTimeoutAsync(response.Content, token);
            return ParseOpenAIResponsesBody(responseBody);
        }

        internal static TranslationUpdate ParseOpenAIResponsesBody(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (TryGetNonNullProperty(root, "error", out var error))
                return Failed($"OpenAI Responses error: {FormatErrorElement(error)}");

            if (TryGetStringProperty(root, "status", out var status))
            {
                if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    return Failed(TryGetErrorMessage(root) ?? "OpenAI Responses reported a failure.");
                if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
                {
                    string? reason = TryGetIncompleteReason(root);
                    return Incomplete(reason != null
                        ? $"OpenAI Responses output was incomplete ({reason})."
                        : "OpenAI Responses output was incomplete.");
                }
            }

            if (TryGetStringProperty(root, "output_text", out var outputText) && outputText.Length > 0)
                return Completed(RemoveModelThinking(outputText));

            if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
                return Failed("OpenAI Responses response is missing output text.");

            var builder = new StringBuilder();
            foreach (var item in output.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "message" ||
                    !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var contentItem in content.EnumerateArray())
                {
                    if (contentItem.TryGetProperty("type", out var contentType) &&
                        contentType.GetString() == "output_text" &&
                        TryGetStringProperty(contentItem, "text", out var text))
                        builder.Append(text);
                }
            }

            return builder.Length == 0
                ? Failed("OpenAI Responses response contains no output text.")
                : Completed(RemoveModelThinking(builder.ToString()));
        }

        internal static async IAsyncEnumerable<TranslationUpdate> ParseOpenAIResponsesStreamAsync(
            Stream stream,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            bool completed = false;
            var reasoningFilter = new ReasoningTextFilter();

            await foreach (var item in ReadSseAsync(stream, token).WithCancellation(token))
            {
                string eventType = item.Event;
                if (string.IsNullOrEmpty(eventType) && TryGetEventType(item.Data, out var dataType))
                    eventType = dataType;

                if (eventType == "response.output_text.delta")
                {
                    if (!TryGetStringProperty(item.Data, "delta", out var delta))
                    {
                        yield return Failed("OpenAI Responses delta is missing text.");
                        yield break;
                    }
                    string visibleDelta = reasoningFilter.Append(delta);
                    if (visibleDelta.Length > 0)
                        yield return new TranslationUpdate(TranslationUpdateKind.Text, visibleDelta);
                }
                else if (eventType == "response.completed")
                {
                    string? status = TryGetResponseStatus(item.Data);
                    if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
                    {
                        string tail = reasoningFilter.Flush();
                        if (tail.Length > 0)
                            yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                        string? reason = TryGetIncompleteReason(item.Data);
                        yield return Incomplete(reason != null
                            ? $"OpenAI Responses output was incomplete ({reason})."
                            : "OpenAI Responses output was incomplete.");
                        yield break;
                    }
                    if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return Failed(TryGetErrorMessage(item.Data) ?? "OpenAI Responses reported a failure.");
                        yield break;
                    }
                    completed = true;
                }
                else if (eventType == "response.incomplete")
                {
                    string tail = reasoningFilter.Flush();
                    if (tail.Length > 0)
                        yield return new TranslationUpdate(TranslationUpdateKind.Text, tail);
                    string? reason = TryGetIncompleteReason(item.Data);
                    yield return Incomplete(reason != null
                        ? $"OpenAI Responses output was incomplete ({reason})."
                        : "OpenAI Responses output was incomplete.");
                    yield break;
                }
                else if (eventType == "response.failed")
                {
                    yield return Failed(TryGetErrorMessage(item.Data) ?? "OpenAI Responses reported a failure.");
                    yield break;
                }
                else if (eventType == "error")
                {
                    yield return Failed(TryGetErrorMessage(item.Data) ?? "OpenAI Responses reported an error.");
                    yield break;
                }
            }

            string remainingText = reasoningFilter.Flush();
            if (remainingText.Length > 0)
                yield return new TranslationUpdate(TranslationUpdateKind.Text, remainingText);
            yield return completed
                ? new TranslationUpdate(TranslationUpdateKind.Completed)
                : Incomplete("The OpenAI Responses stream ended before completion.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> Ollama(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendOllamaAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendOllamaAsync(TranslationRequest request, CancellationToken token)
        {
            var body = new OllamaRequestData(
                request.Settings.ModelName,
                BuildMessages(request),
                request.Settings.Temperature)
            {
                stream = false,
                keep_alive = request.Settings.KeepAlive
            };
            using var response = await SendJsonAsync(
                TextUtil.NormalizeUrl(request.Settings.ApiUrl + "/api/chat"), body, string.Empty, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);

            var result = JsonSerializer.Deserialize<OllamaConfig.Response>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            return result?.message?.content is string content
                ? Completed(RemoveModelThinking(content))
                : Failed("Ollama response is missing text content.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> LMStudio(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendLMStudioAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendLMStudioAsync(TranslationRequest request, CancellationToken token)
        {
            var body = new
            {
                model = request.Settings.ModelName,
                system_prompt = FormatPrompt(request),
                input = BuildInput(request),
                temperature = request.Settings.Temperature,
                stream = false,
                store = false
            };
            using var response = await SendJsonAsync(
                TextUtil.NormalizeUrl(request.Settings.ApiUrl) + "/chat", body, string.Empty, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);

            using var document = JsonDocument.Parse(await ReadAsStringWithTimeoutAsync(response.Content, token));
            if (!document.RootElement.TryGetProperty("output", out var output) ||
                output.ValueKind != JsonValueKind.Array)
                return Failed("LM Studio response is missing output.");

            foreach (var item in output.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var type) && type.GetString() == "message" &&
                    TryGetStringProperty(item, "content", out var content))
                    return Completed(RemoveModelThinking(content));
            }
            return Failed("LM Studio response contains no message text.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> OpenRouter(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendOpenRouterAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendOpenRouterAsync(TranslationRequest request, CancellationToken token)
        {
            var body = new ChatCompletionsRequestData(
                request.Settings.ModelName,
                BuildMessages(request),
                request.Settings.Temperature)
            {
                stream = false
            };
            using var response = await SendJsonAsync(
                "https://openrouter.ai/api/v1/chat/completions", body, request.Settings.ApiKey, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);

            using var document = JsonDocument.Parse(await ReadAsStringWithTimeoutAsync(response.Content, token));
            if (TryGetNonNullProperty(document.RootElement, "error", out var error))
                return Failed($"OpenRouter error: {FormatErrorElement(error)}");
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return Failed("OpenRouter response is missing choices.");
            var message = choices[0].GetProperty("message");
            return Completed(RemoveModelThinking(message.GetProperty("content").GetString() ?? string.Empty));
        }

        private static async IAsyncEnumerable<TranslationUpdate> Google(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendGoogleAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendGoogleAsync(TranslationRequest request, CancellationToken token)
        {
            string text = PrepareTraditionalText(request);
            string encodedText = Uri.EscapeDataString(text);
            string url = $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&" +
                         $"tl={Uri.EscapeDataString(request.Settings.TargetLanguage)}&q={encodedText}";
            using var response = await SendJsonAsync(url, null, string.Empty, token, HttpMethod.Get);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            var result = JsonSerializer.Deserialize<List<List<string>>>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            return result?[0]?[0] is string translated
                ? Completed(translated)
                : Failed("Google response contains no translation.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> Google2(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendGoogle2Async(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendGoogle2Async(TranslationRequest request, CancellationToken token)
        {
            string encodedText = Uri.EscapeDataString(PrepareTraditionalText(request));
            string url = $"https://dictionaryextension-pa.googleapis.com/v1/dictionaryExtensionData?" +
                         $"language={Uri.EscapeDataString(request.Settings.TargetLanguage)}&" +
                         $"key=AIzaSyA6EEtrDCfBkHV8uU2lgGY-N383ZgAOo7Y&term={encodedText}&strategy=2";
            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
            requestMessage.Headers.Add("x-referer", "chrome-extension://mgijmajocgfcbeboacabfgobmjgjcoja");
            using var response = await SendAsync(requestMessage, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            using var document = JsonDocument.Parse(await ReadAsStringWithTimeoutAsync(response.Content, token));
            if (!document.RootElement.TryGetProperty("translateResponse", out var translated) ||
                !TryGetStringProperty(translated, "translateText", out var text))
                return Failed("Google2 response contains no translation.");
            return Completed(text);
        }

        private static async IAsyncEnumerable<TranslationUpdate> DeepL(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendDeepLAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendDeepLAsync(TranslationRequest request, CancellationToken token)
        {
            string language = DeepLConfig.SupportedLanguages.TryGetValue(
                request.Settings.TargetLanguage, out var value) ? value : request.Settings.TargetLanguage;
            var body = new { text = new[] { PrepareTraditionalText(request) }, target_lang = language };
            using var response = await SendJsonAsync(
                TextUtil.NormalizeUrl(request.Settings.ApiUrl), body, request.Settings.ApiKey, token,
                authorizationScheme: "DeepL-Auth-Key");
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            using var document = JsonDocument.Parse(await ReadAsStringWithTimeoutAsync(response.Content, token));
            var translations = document.RootElement.GetProperty("translations");
            return translations.GetArrayLength() == 0
                ? Failed("DeepL response contains no translation.")
                : Completed(translations[0].GetProperty("text").GetString() ?? string.Empty);
        }

        private static async IAsyncEnumerable<TranslationUpdate> Youdao(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendYoudaoAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendYoudaoAsync(TranslationRequest request, CancellationToken token)
        {
            ValidateEndpointUrl(request.Settings.ApiUrl);
            string language = YoudaoConfig.SupportedLanguages.TryGetValue(
                request.Settings.TargetLanguage, out var value) ? value : request.Settings.TargetLanguage;
            string text = PrepareTraditionalText(request);
            string salt = DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(
                $"{request.Settings.Parameter("AppKey")}{text}{salt}{request.Settings.ApiSecret}")))
                .ToLowerInvariant();
            var parameters = new Dictionary<string, string>
            {
                ["q"] = text,
                ["from"] = "auto",
                ["to"] = language,
                ["appKey"] = request.Settings.Parameter("AppKey"),
                ["salt"] = salt,
                ["sign"] = sign
            };
            using var content = new FormUrlEncodedContent(parameters);
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Settings.ApiUrl) { Content = content };
            using var response = await SendAsync(message, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            var result = JsonSerializer.Deserialize<YoudaoConfig.TranslationResult>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            if (result?.errorCode != "0")
                return Failed($"Youdao error: {result?.errorCode}");
            return result.translation?.FirstOrDefault() is string translated
                ? Completed(translated)
                : Failed("Youdao response contains no translation.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> MTranServer(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendMTranServerAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendMTranServerAsync(TranslationRequest request, CancellationToken token)
        {
            string targetLanguage = MTranServerConfig.SupportedLanguages.TryGetValue(
                request.Settings.TargetLanguage, out var value) ? value : request.Settings.TargetLanguage;
            var body = new
            {
                text = PrepareTraditionalText(request),
                to = targetLanguage,
                from = request.Settings.Parameter("SourceLanguage")
            };
            using var response = await SendJsonAsync(
                TextUtil.NormalizeUrl(request.Settings.ApiUrl), body, request.Settings.ApiKey, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            var result = JsonSerializer.Deserialize<MTranServerConfig.Response>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            return result?.result is string translated
                ? Completed(translated)
                : Failed("MTranServer response contains no translation.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> Baidu(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendBaiduAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendBaiduAsync(TranslationRequest request, CancellationToken token)
        {
            ValidateEndpointUrl(request.Settings.ApiUrl);
            string language = BaiduConfig.SupportedLanguages.TryGetValue(
                request.Settings.TargetLanguage, out var value) ? value : request.Settings.TargetLanguage;
            string text = PrepareTraditionalText(request);
            string salt = DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(
                $"{request.Settings.Parameter("AppId")}{text}{salt}{request.Settings.ApiSecret}")))
                .ToLowerInvariant();
            var parameters = new Dictionary<string, string>
            {
                ["q"] = text,
                ["from"] = "auto",
                ["to"] = language,
                ["appid"] = request.Settings.Parameter("AppId"),
                ["salt"] = salt,
                ["sign"] = sign
            };
            using var content = new FormUrlEncodedContent(parameters);
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Settings.ApiUrl) { Content = content };
            using var response = await SendAsync(message, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            var result = JsonSerializer.Deserialize<BaiduConfig.TranslationResult>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            if (result?.error_code is not null && result.error_code != "0")
                return Failed($"Baidu error: {result.error_code}");
            return result?.trans_result?.FirstOrDefault()?.dst is string translated
                ? Completed(translated)
                : Failed("Baidu response contains no translation.");
        }

        private static async IAsyncEnumerable<TranslationUpdate> LibreTranslate(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var update in SingleResultAsync(
                cancellationToken => SendLibreTranslateAsync(request, cancellationToken), token)
                .WithCancellation(token))
                yield return update;
        }

        private static async Task<TranslationUpdate> SendLibreTranslateAsync(TranslationRequest request, CancellationToken token)
        {
            string targetLanguage = LibreTranslateConfig.SupportedLanguages.TryGetValue(
                request.Settings.TargetLanguage, out var value) ? value : request.Settings.TargetLanguage;
            var body = new
            {
                q = PrepareTraditionalText(request),
                target = targetLanguage,
                source = "auto",
                format = "text",
                api_key = request.Settings.ApiKey
            };
            using var response = await SendJsonAsync(
                TextUtil.NormalizeUrl(request.Settings.ApiUrl), body, string.Empty, token);
            if (!response.IsSuccessStatusCode)
                return await CreateHttpErrorAsync(response, token);
            var result = JsonSerializer.Deserialize<LibreTranslateConfig.Response>(
                await ReadAsStringWithTimeoutAsync(response.Content, token));
            return result?.translatedText is string translated
                ? Completed(translated)
                : Failed("LibreTranslate response contains no translation.");
        }

        private static TranslationUpdate Completed(string text) =>
            new(TranslationUpdateKind.Completed, text);

        private static TranslationUpdate Failed(string error) =>
            new(TranslationUpdateKind.Failed, Error: error);

        private static TranslationUpdate Incomplete(string error) =>
            new(TranslationUpdateKind.Incomplete, Error: error);

        private static bool IsTruncatedFinishReason(string? finishReason) =>
            string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase);

        internal static List<BaseLLMConfig.Message> BuildMessages(TranslationRequest request)
        {
            var messages = new List<BaseLLMConfig.Message>
            {
                new() { role = "system", content = FormatPrompt(request) }
            };
            foreach (var context in request.Contexts)
            {
                messages.Add(new BaseLLMConfig.Message { role = "user", content = context.SourceText });
                messages.Add(new BaseLLMConfig.Message { role = "assistant", content = context.TranslatedText });
            }
            messages.Add(new BaseLLMConfig.Message { role = "user", content = $"🔤 {request.Text} 🔤" });
            return messages;
        }

        internal static List<BaseLLMConfig.Message> BuildResponsesInput(TranslationRequest request)
        {
            var items = new List<BaseLLMConfig.Message>();
            foreach (var context in request.Contexts)
            {
                items.Add(new BaseLLMConfig.Message { role = "user", content = context.SourceText });
                items.Add(new BaseLLMConfig.Message { role = "assistant", content = context.TranslatedText });
            }
            items.Add(new BaseLLMConfig.Message { role = "user", content = $"🔤 {request.Text} 🔤" });
            return items;
        }

        internal static string BuildInput(TranslationRequest request)
        {
            if (request.Contexts.Count == 0)
                return $"🔤 {request.Text} 🔤";

            var builder = new StringBuilder();
            builder.AppendLine("Previous context (for reference only, do not translate or repeat):");
            foreach (var context in request.Contexts)
                builder.Append(context.SourceText).Append(" → ")
                    .Append(context.TranslatedText).AppendLine();
            builder.Append("🔤 ").Append(request.Text).Append(" 🔤");
            return builder.ToString();
        }

        private static string FormatPrompt(TranslationRequest request) =>
            string.Format(request.Settings.Prompt, request.Settings.TargetLanguage);

        private static string PrepareTraditionalText(TranslationRequest request)
        {
            if (!request.Settings.ContextAware || request.Contexts.Count == 0)
                return request.Text;
            var context = string.Join(" ", request.Contexts.Select(item => item.SourceText));
            return $"{context} 🔤 {request.Text} 🔤";
        }

        private static string RemoveModelThinking(string value) => RegexPatterns.ModelThinking().Replace(value, "");

        private static void ValidateEndpointUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("API URL is empty or invalid. Please configure a valid HTTP(S) URL.");
            }
        }

        private static async Task<HttpResponseMessage> SendJsonAsync(
            string url,
            object? body,
            string apiKey,
            CancellationToken token,
            HttpMethod? method = null,
            string? authorizationScheme = null)
        {
            ValidateEndpointUrl(url);
            using var request = new HttpRequestMessage(method ?? HttpMethod.Post, url);
            if (body != null)
            {
                string json = JsonSerializer.Serialize(body, body.GetType());
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (authorizationScheme == null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                else
                    request.Headers.TryAddWithoutValidation("Authorization", $"{authorizationScheme} {apiKey}");
            }
            return await SendAsync(request, token);
        }

        private static async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(ResponseHeaderTimeoutSeconds));
            try
            {
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for translation server response headers.");
            }
        }

        private static async Task<string> ReadAsStringWithTimeoutAsync(
            HttpContent content,
            CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(StreamReadTimeoutSeconds));
            try
            {
                return await content.ReadAsStringAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out reading translation response body.");
            }
        }

        private static async Task<TranslationUpdate> CreateHttpErrorAsync(
            HttpResponseMessage response,
            CancellationToken token)
        {
            string body = await ReadAsStringWithTimeoutAsync(response.Content, token);
            return Failed($"HTTP {(int)response.StatusCode} ({response.StatusCode}): {body}");
        }

        internal static async IAsyncEnumerable<SseEvent> ReadSseAsync(
            Stream stream,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            string? eventName = null;
            var data = new StringBuilder();
            while (true)
            {
                string? line = await ReadLineWithTimeoutAsync(reader, token);
                if (line == null)
                {
                    if (data.Length > 0)
                    {
                        if (data[^1] == '\n')
                            data.Length--;
                        yield return new SseEvent(eventName ?? string.Empty, data.ToString());
                    }
                    yield break;
                }

                if (line.Length == 0)
                {
                    if (data.Length > 0)
                    {
                        if (data[^1] == '\n')
                            data.Length--;
                        yield return new SseEvent(eventName ?? string.Empty, data.ToString());
                        data.Clear();
                        eventName = null;
                    }
                    continue;
                }
                if (line.StartsWith(':'))
                    continue;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                    eventName = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    string value = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                    data.Append(value).Append('\n');
                }
            }
        }

        private static async Task<string?> ReadLineWithTimeoutAsync(StreamReader reader, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(StreamReadTimeoutSeconds));
            try
            {
                return await reader.ReadLineAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for next translation stream chunk.");
            }
        }

        private static bool TryParseChatDelta(
            string json,
            out string delta,
            out string? finishReason,
            out string? error)
        {
            delta = string.Empty;
            finishReason = null;
            error = null;
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (TryGetNonNullProperty(root, "error", out var errorElement))
                {
                    error = $"OpenAI Chat Completions error: {FormatErrorElement(errorElement)}";
                    return false;
                }
                if (!root.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array)
                {
                    error = "OpenAI Chat Completions event is missing choices.";
                    return false;
                }
                if (choices.GetArrayLength() == 0)
                    return true;

                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
                    finishReason = finish.GetString();
                if (choice.TryGetProperty("delta", out var deltaElement) &&
                    deltaElement.ValueKind == JsonValueKind.Object &&
                    deltaElement.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                    delta = content.GetString() ?? string.Empty;
                return true;
            }
            catch (JsonException ex)
            {
                error = $"Invalid OpenAI Chat Completions event: {ex.Message}";
                return false;
            }
        }

        private static bool TryGetEventType(string json, out string eventType)
        {
            eventType = string.Empty;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    (eventType = type.GetString() ?? string.Empty).Length > 0;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool TryGetNonNullProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out value) &&
                value.ValueKind != JsonValueKind.Null &&
                value.ValueKind != JsonValueKind.Undefined)
            {
                return true;
            }
            value = default;
            return false;
        }

        private static bool TryGetStringProperty(JsonElement element, string name, out string value)
        {
            value = string.Empty;
            return element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out var property) &&
                property.ValueKind == JsonValueKind.String &&
                (value = property.GetString() ?? string.Empty) is not null;
        }

        private static bool TryGetStringProperty(string json, string name, out string value)
        {
            value = string.Empty;
            try
            {
                using var document = JsonDocument.Parse(json);
                return TryGetStringProperty(document.RootElement, name, out value);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string? TryGetResponseStatus(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (TryGetNonNullProperty(root, "response", out var response) &&
                    TryGetStringProperty(response, "status", out var nestedStatus))
                    return nestedStatus;
                return TryGetStringProperty(root, "status", out var status) ? status : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? TryGetIncompleteReason(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                return TryGetIncompleteReason(document.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? TryGetIncompleteReason(JsonElement root)
        {
            if (TryGetNonNullProperty(root, "response", out var response))
            {
                string? nested = TryGetIncompleteReason(response);
                if (nested != null)
                    return nested;
            }

            if (TryGetNonNullProperty(root, "incomplete_details", out var details) &&
                TryGetStringProperty(details, "reason", out var reason) &&
                !string.IsNullOrWhiteSpace(reason))
                return reason;

            return null;
        }

        private static string? TryGetErrorMessage(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                return TryGetErrorMessage(document.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? TryGetErrorMessage(JsonElement root)
        {
            if (TryGetNonNullProperty(root, "error", out var error))
                return FormatErrorElement(error);

            if (TryGetNonNullProperty(root, "response", out var response) &&
                TryGetNonNullProperty(response, "error", out var responseError))
                return FormatErrorElement(responseError);

            return TryGetStringProperty(root, "message", out var rootMessage) && !string.IsNullOrWhiteSpace(rootMessage)
                ? rootMessage
                : null;
        }

        private static string FormatErrorElement(JsonElement error)
        {
            if (error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? string.Empty;
            if (error.ValueKind == JsonValueKind.Object &&
                TryGetStringProperty(error, "message", out var message) &&
                !string.IsNullOrWhiteSpace(message))
                return message;
            return error.ToString();
        }

        private sealed class ReasoningTextFilter
        {
            private const string OpenTag = "<think>";
            private const string CloseTag = "</think>";
            private string pending = string.Empty;
            private bool inReasoning;

            public string Append(string value)
            {
                if (value.Length == 0)
                    return string.Empty;
                pending += value;
                var visible = new StringBuilder();

                while (pending.Length > 0)
                {
                    if (inReasoning)
                    {
                        int closeIndex = pending.IndexOf(CloseTag, StringComparison.Ordinal);
                        if (closeIndex < 0)
                        {
                            pending = KeepTagPrefix(pending, CloseTag);
                            break;
                        }
                        pending = pending[(closeIndex + CloseTag.Length)..];
                        inReasoning = false;
                        continue;
                    }

                    int openIndex = pending.IndexOf(OpenTag, StringComparison.Ordinal);
                    if (openIndex >= 0)
                    {
                        visible.Append(pending[..openIndex]);
                        pending = pending[(openIndex + OpenTag.Length)..];
                        inReasoning = true;
                        continue;
                    }

                    int possibleTagLength = TagPrefixLength(pending, OpenTag);
                    if (possibleTagLength == pending.Length)
                        break;
                    int visibleLength = pending.Length - possibleTagLength;
                    visible.Append(pending[..visibleLength]);
                    pending = possibleTagLength == 0 ? string.Empty : pending[visibleLength..];
                    break;
                }

                return visible.ToString();
            }

            public string Flush()
            {
                if (inReasoning)
                {
                    pending = string.Empty;
                    return string.Empty;
                }
                string value = pending;
                pending = string.Empty;
                return value;
            }

            private static string KeepTagPrefix(string value, string tag)
            {
                int length = TagPrefixLength(value, tag);
                return length == 0 ? string.Empty : value[^length..];
            }

            private static int TagPrefixLength(string value, string tag)
            {
                int maximum = Math.Min(value.Length, tag.Length - 1);
                for (int length = maximum; length > 0; length--)
                {
                    if (value.EndsWith(tag[..length], StringComparison.Ordinal))
                        return length;
                }
                return 0;
            }
        }

        internal sealed record SseEvent(string Event, string Data);
    }
}
