using System.Net.Http;
using System.Text.Json;

namespace LiveCaptionsTranslator.utils
{
    public static class UpdateUtil
    {
        public const string GitHubReleasesUrl = "https://github.com/SakiRinn/LiveCaptions-Translator/releases";
        public const string GitHubLatestReleaseApi = "https://api.github.com/repos/SakiRinn/LiveCaptions-Translator/releases/latest";

        public static async Task<string> GetLatestVersion()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("LiveCaptions-Translator");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(GitHubLatestReleaseApi));
            string? raw = doc.RootElement.GetProperty("tag_name").GetString();
            return string.IsNullOrEmpty(raw) ? "" : RegexPatterns.VersionNumber().Replace(raw, "");
        }
    }
}
