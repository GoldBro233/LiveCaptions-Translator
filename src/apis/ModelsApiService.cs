using System.Net.Http;
using System.Text.Json;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    public static class ModelsApiService
    {
        private static readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };

        public sealed record ModelInfo(string Id, string DisplayName);

        public static string? GetModelsEndpoint(string apiName, string baseUrl) => apiName switch
        {
            "LMStudio" => TextUtil.NormalizeUrl(baseUrl) + "/models",
            "Ollama" => TextUtil.NormalizeUrl(baseUrl) + "/api/tags",
            _ => null
        };

        public static async Task<List<ModelInfo>> FetchModelsAsync(
            string apiName, string baseUrl, CancellationToken token = default)
        {
            string? endpoint = GetModelsEndpoint(apiName, baseUrl);
            if (string.IsNullOrEmpty(endpoint))
                return [];
            try
            {
                using var response = await client.GetAsync(endpoint, token);
                if (!response.IsSuccessStatusCode)
                    return [];
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (!doc.RootElement.TryGetProperty("models", out var models))
                    return [];

                var result = new List<ModelInfo>();
                foreach (var m in models.EnumerateArray())
                {
                    if (apiName == "LMStudio")
                    {
                        if (!m.TryGetProperty("type", out var t) || t.GetString() != "llm")
                            continue;
                        if (m.TryGetProperty("key", out var k) && k.GetString() is { Length: > 0 } key)
                        {
                            string dn = m.TryGetProperty("display_name", out var d) ? d.GetString() ?? key : key;
                            result.Add(new ModelInfo(key, dn));
                        }
                    }
                    else if (apiName == "Ollama" && m.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } name)
                    {
                        result.Add(new ModelInfo(name, name));
                    }
                }
                return result;
            }
            catch
            {
                return [];
            }
        }
    }
}
