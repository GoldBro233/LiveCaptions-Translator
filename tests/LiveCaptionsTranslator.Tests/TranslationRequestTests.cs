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
    public void YoudaoAndBaiduAppSecretAreExcludedFromCacheKey()
    {
        var setting = new Setting { ApiName = "Youdao" };
        var youdao = Assert.IsType<YoudaoConfig>(setting["Youdao"]);
        youdao.AppKey = "app-key-123";
        youdao.AppSecret = "super-secret-youdao";

        var request = new TranslationRequest(
            Guid.NewGuid(),
            1,
            1,
            "Hello",
            true,
            Array.Empty<TranslationContext>(),
            setting.CreateTranslationSnapshot());

        Assert.Equal("super-secret-youdao", request.Settings.ApiSecret);
        Assert.DoesNotContain("super-secret-youdao", request.CacheKey, StringComparison.Ordinal);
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
