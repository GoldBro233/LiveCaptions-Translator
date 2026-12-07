using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.Tests;

public sealed class TranslationRequestTests
{
    [Fact]
    public void CacheKeySeparatesEffectiveContextWithoutEmbeddingCredentials()
    {
        var first = CreateRequest(new TranslationContext("A", "甲"), apiKey: "secret-token", apiSecret: "top-secret");
        var second = CreateRequest(new TranslationContext("B", "乙"), apiKey: "secret-token", apiSecret: "top-secret");

        Assert.NotEqual(first.CacheKey, second.CacheKey);
        Assert.DoesNotContain("secret-token", first.CacheKey, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret", first.CacheKey, StringComparison.Ordinal);
    }

    [Fact]
    public void CredentialEditsOnApiConfigIncrementConfigurationVersionAndInvalidateCacheKey()
    {
        var setting = new Setting { ApiName = "OpenAI" };
        var openAI = Assert.IsType<OpenAIConfig>(setting["OpenAI"]);
        openAI.ApiUrl = "https://api.openai.com/v1";
        openAI.ModelName = "gpt-4o-mini";
        openAI.ApiKey = "sk-first-secret";

        var before = new TranslationRequest(
            Guid.NewGuid(),
            1,
            1,
            "Hello",
            true,
            Array.Empty<TranslationContext>(),
            setting.CreateTranslationSnapshot());

        openAI.ApiKey = "sk-second-secret";

        var after = new TranslationRequest(
            Guid.NewGuid(),
            1,
            1,
            "Hello",
            true,
            Array.Empty<TranslationContext>(),
            setting.CreateTranslationSnapshot());

        Assert.True(after.Settings.ConfigurationVersion > before.Settings.ConfigurationVersion);
        Assert.NotEqual(before.CacheKey, after.CacheKey);
        Assert.DoesNotContain("sk-second-secret", after.CacheKey, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacySettingJsonMigratesCleanlyToOpenAI()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lct_legacy_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """
            {
              "ApiName": "Google",
              "TargetLanguage": "ja-JP",
              "ConfigIndices": { "Google": 0, "DeepL": 0, "OpenAI": 1 },
              "Configs": {
                "Google": [{}],
                "DeepL": [{ "ApiUrl": "https://api-free.deepl.com/v2/translate", "ApiKey": "legacy" }],
                "OpenAI": [
                  { "ApiUrl": "https://api.openai.com/v1/chat/completions", "ApiKey": "sk-1", "ModelName": "gpt-4o-mini" },
                  { "ApiUrl": "https://api.deepseek.com/v1/responses", "ApiKey": "sk-2", "ModelName": "deepseek-chat", "Stream": true }
                ]
              }
            }
            """);

            var loaded = Setting.Load(tempFile);
            Assert.Equal("OpenAI", loaded.ApiName);
            Assert.Equal("ja-JP", loaded.TargetLanguage);
            Assert.Single(loaded.Configs);
            Assert.Equal(2, loaded.Configs["OpenAI"].Count);
            Assert.Equal(1, loaded.ConfigIndices["OpenAI"]);
            Assert.Equal("https://api.deepseek.com/v1", loaded.ActiveOpenAIConfig.ApiUrl);
            Assert.Equal("deepseek-chat", loaded.ActiveOpenAIConfig.ModelName);
            Assert.True(loaded.ActiveOpenAIConfig.Stream);
            Assert.Equal("https://api.openai.com/v1", ((OpenAIConfig)loaded.Configs["OpenAI"][0]).ApiUrl);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void OpenAIUtf8SerializerProducesValidChatAndResponsesPayloads()
    {
        var req = CreateRequest(new TranslationContext("Hello", "你好"), apiKey: "sk-secret");

        byte[] chatBytes = LiveCaptionsTranslator.apis.TranslateAPI.SerializeOpenAIRequestUtf8(req, isResponses: false);
        using (var doc = System.Text.Json.JsonDocument.Parse(chatBytes))
        {
            var root = doc.RootElement;
            Assert.Equal("model", root.GetProperty("model").GetString());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.Equal(4, root.GetProperty("messages").GetArrayLength());
            Assert.Equal("🔤 Current 🔤", root.GetProperty("messages")[3].GetProperty("content").GetString());
        }

        byte[] respBytes = LiveCaptionsTranslator.apis.TranslateAPI.SerializeOpenAIRequestUtf8(req, isResponses: true);
        using (var doc = System.Text.Json.JsonDocument.Parse(respBytes))
        {
            var root = doc.RootElement;
            Assert.Equal("model", root.GetProperty("model").GetString());
            Assert.Equal("Translate to zh-CN", root.GetProperty("instructions").GetString());
            Assert.Equal(3, root.GetProperty("input").GetArrayLength());
            Assert.Equal("🔤 Current 🔤", root.GetProperty("input")[2].GetProperty("content").GetString());
        }
    }

    [Fact]
    public void UiOnlySettingChangesDoNotBumpConfigurationVersion()
    {
        var setting = new Setting();
        long initialVersion = setting.ConfigurationVersion;

        setting.DisplaySentences = 3;
        setting.MaxSyncInterval = 5;

        Assert.Equal(initialVersion, setting.ConfigurationVersion);
    }

    private static TranslationRequest CreateRequest(
        TranslationContext context,
        string apiKey = "",
        string apiSecret = "",
        long configurationVersion = 1)
    {
        var settings = new TranslationSettingsSnapshot(
            "OpenAI",
            0,
            "zh-CN",
            "Translate to {0}",
            true,
            "model",
            0.2,
            apiKey,
            "https://example.test/v1/chat/completions",
            0,
            OpenAIProtocol.ChatCompletions,
            true,
            configurationVersion,
            new Dictionary<string, string>(),
            apiSecret);
        return new TranslationRequest(
            Guid.NewGuid(),
            1,
            1,
            "Current",
            true,
            new[] { context },
            settings);
    }
}
