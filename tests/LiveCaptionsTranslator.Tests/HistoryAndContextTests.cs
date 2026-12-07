using Microsoft.Data.Sqlite;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.Tests;

public sealed class HistoryAndContextTests
{
    [Fact]
    public async Task MigratesLegacyDatabaseUpsertsByIdentityAndHandlesConcurrentReads()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"lct_test_{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={tempDb};";

        try
        {
            // Seed a legacy database without SessionId, SentenceId, or Revision columns.
            using (var conn = new SqliteConnection(connectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE TranslationHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT,
                        SourceText TEXT,
                        TranslatedText TEXT,
                        TargetLanguage TEXT,
                        ApiUsed TEXT
                    );
                    INSERT INTO TranslationHistory (Timestamp, SourceText, TranslatedText, TargetLanguage, ApiUsed)
                    VALUES ('1700000000', 'Legacy source', '旧译文', 'zh-CN', 'Google');";
                cmd.ExecuteNonQuery();
            }

            SQLiteHistoryLogger.ConfigureConnectionForTesting(connectionString);

            var sessionId = Guid.NewGuid();
            var settings = CreateSettings();
            var rev1 = new TranslationRequest(sessionId, 1, 1, "Hello.", true, Array.Empty<TranslationContext>(), settings);
            var rev2 = new TranslationRequest(sessionId, 1, 2, "Hello!", true, Array.Empty<TranslationContext>(), settings);
            var repeatedSentence = new TranslationRequest(sessionId, 2, 1, "Hello!", true, Array.Empty<TranslationContext>(), settings);

            var firstEntry = await SQLiteHistoryLogger.UpsertTranslation(rev1, "你好。");
            var updatedEntry = await SQLiteHistoryLogger.UpsertTranslation(rev2, "你好！");
            var secondSentenceEntry = await SQLiteHistoryLogger.UpsertTranslation(repeatedSentence, "你好！");

            Assert.Equal(firstEntry.Id, updatedEntry.Id);
            Assert.NotEqual(updatedEntry.Id, secondSentenceEntry.Id);

            // Concurrent reads & writes should serialize cleanly without SQLite concurrency errors.
            var concurrentTasks = Enumerable.Range(0, 10).Select(i => i % 2 == 0
                ? (Task)SQLiteHistoryLogger.LoadHistoryAsync(1, 20, "")
                : SQLiteHistoryLogger.UpsertTranslation(
                    new TranslationRequest(sessionId, 1, i + 3, $"Rev {i}", true, Array.Empty<TranslationContext>(), settings),
                    $"译文 {i}"));
            await Task.WhenAll(concurrentTasks);

            var (rows, _) = await SQLiteHistoryLogger.LoadHistoryAsync(1, 20, "");
            Assert.Equal(3, rows.Count);
            Assert.Contains(rows, r => r.SourceText == "Legacy source" && r.TranslatedText == "旧译文");
        }
        finally
        {
            SQLiteHistoryLogger.ConfigureConnectionForTesting("Data Source=:memory:;");
            if (File.Exists(tempDb))
                File.Delete(tempDb);
        }
    }

    [Fact]
    public void CaptionContextsStayOrderedBySentenceIdAndExcludeSelfOrFutureSentences()
    {
        var caption = Caption.GetInstance();
        caption.ClearContexts();

        var sessionId = Guid.NewGuid();
        caption.UpsertContext(MakeEntry(10, sessionId, sentenceId: 2, "Second.", "第二句。"));
        caption.UpsertContext(MakeEntry(9, sessionId, sentenceId: 1, "First.", "第一句。"));

        var ordered = caption.Contexts.ToArray();
        Assert.Equal(2, ordered.Length);
        Assert.Equal(1, ordered[0].SentenceId);
        Assert.Equal(2, ordered[1].SentenceId);

        var contextForSentence1 = caption.GetAwareContextSnapshot(5, sessionId, beforeSentenceId: 1);
        Assert.Empty(contextForSentence1);

        var contextForSentence2 = caption.GetAwareContextSnapshot(5, sessionId, beforeSentenceId: 2);
        Assert.Single(contextForSentence2);
        Assert.Equal("First.", contextForSentence2[0].SourceText);

        // Currently displayed sentence must not appear in previous-translation display lists.
        caption.SetCurrentDisplaySentence(sessionId, 2);
        var previousWhileOn2 = caption.GetPreviousContexts(5, excludeCurrentDisplayed: true).ToArray();
        Assert.Single(previousWhileOn2);
        Assert.Equal(1, previousWhileOn2[0].SentenceId);

        // Moving to sentence 3 shifts sentence 2 into previous-translation display lists.
        caption.SetCurrentDisplaySentence(sessionId, 3);
        var previousWhileOn3 = caption.GetPreviousContexts(5, excludeCurrentDisplayed: true).ToArray();
        Assert.Equal(2, previousWhileOn3.Length);
        Assert.Equal(2, previousWhileOn3[1].SentenceId);

        caption.ClearContexts();
    }

    [Fact]
    public void OverlayTranslationSplitsMultiSentenceLiveTextAndPromotesLatestWhenWaitingForNext()
    {
        var caption = Caption.GetInstance();
        caption.ClearContexts();
        try
        {
            var sessionId = Guid.NewGuid();
            caption.UpsertContext(MakeEntry(1, sessionId, sentenceId: 1, "First.", "第一句。"));
            caption.UpsertContext(MakeEntry(2, sessionId, sentenceId: 2, "Second.", "第二句。"));

            // Sentence 3 just started and has no translation yet: sentence 2 stays highlighted as Current while sentence 1 is dimmed.
            caption.SetCurrentDisplaySentence(sessionId, 3);
            caption.OverlayCurrentTranslation = "";
            var (prevWaiting, currWaiting) = caption.ComputeOverlayTranslationParts(displaySentences: 2);
            Assert.Equal("第一句。", prevWaiting);
            Assert.Equal("第二句。", currWaiting);

            // Live translation for sentence 3 arrives with multiple Chinese sentences (including decimal 3.14):
            // earlier sentence joins dimmed Previous; only the latest sentence stays highlighted in Current.
            caption.OverlayCurrentTranslation = "圆周率是 3.14。正在说最新的这一句";
            var (prevLive, currLive) = caption.ComputeOverlayTranslationParts(displaySentences: 2);
            Assert.Equal("第一句。第二句。圆周率是 3.14。", prevLive);
            Assert.Equal("正在说最新的这一句", currLive);
        }
        finally
        {
            caption.OverlayCurrentTranslation = "";
            caption.ClearContexts();
        }
    }

    [Fact]
    public void PreviousTranslationDoesNotInsertStrayAsciiPeriodsBetweenSentences()
    {
        var caption = Caption.GetInstance();
        caption.ClearContexts();
        try
        {
            var sid = Guid.NewGuid();
            caption.UpsertContext(MakeEntry(1, sid, 1, "Clause,", "这是第一段，"));
            caption.UpsertContext(MakeEntry(2, sid, 2, "Quote.", "他说“你好。” "));
            caption.UpsertContext(MakeEntry(3, sid, 3, "Ellipsis...", "我觉得……"));
            caption.UpsertContext(MakeEntry(4, sid, 4, "Upgrade to .NET 11", "升级到 .NET 11"));
            caption.SetCurrentDisplaySentence(sid, 5);
            caption.OverlayCurrentTranslation = "接下来测试";

            var (prev, curr) = caption.ComputeOverlayTranslationParts(displaySentences: 4);
            Assert.Equal("这是第一段，他说“你好。”我觉得……升级到 .NET 11。", prev);
            Assert.Equal("接下来测试", curr);
            Assert.DoesNotContain(". ", prev, StringComparison.Ordinal);
            Assert.DoesNotContain("，.", prev, StringComparison.Ordinal);
            Assert.DoesNotContain("”.", prev, StringComparison.Ordinal);
        }
        finally
        {
            caption.OverlayCurrentTranslation = "";
            caption.ClearContexts();
        }
    }

    [Fact]
    public void LoadsLegacySettingJsonWithDefaultsAndNormalizedOpenAIBaseUrl()
    {
        string tempJson = Path.Combine(Path.GetTempPath(), $"lct_setting_{Guid.NewGuid():N}.json");
        try
        {
            string legacyJson = """
            {
              "ApiName": "OpenAI",
              "TargetLanguage": "zh-CN",
              "Configs": {
                "OpenAI": [
                  {
                    "ModelName": "gpt-4o-mini",
                    "Temperature": 0.3,
                    "ApiKey": "sk-legacy",
                    "ApiUrl": "https://api.openai.com/v1/chat/completions"
                  }
                ]
              },
              "ConfigIndices": {
                "OpenAI": 0
              }
            }
            """;
            File.WriteAllText(tempJson, legacyJson);

            var loaded = Setting.Load(tempJson);
            var openAI = Assert.IsType<OpenAIConfig>(loaded["OpenAI"]);

            Assert.Equal("ChatCompletions", openAI.Protocol);
            Assert.False(openAI.Stream);
            Assert.Equal("https://api.openai.com/v1", openAI.ApiUrl);
            Assert.Equal("sk-legacy", openAI.ApiKey);
        }
        finally
        {
            if (File.Exists(tempJson))
                File.Delete(tempJson);
        }
    }

    private static TranslationHistoryEntry MakeEntry(long id, Guid sessionId, long sentenceId, string src, string dst)
    {
        return new TranslationHistoryEntry
        {
            Id = id,
            SessionId = sessionId,
            SentenceId = sentenceId,
            Revision = 1,
            Timestamp = "2026-01-01 00:00",
            TimestampFull = "2026-01-01 00:00:00",
            SourceText = src,
            TranslatedText = dst,
            TargetLanguage = "zh-CN",
            ApiUsed = "OpenAI"
        };
    }

    private static TranslationSettingsSnapshot CreateSettings()
    {
        return new TranslationSettingsSnapshot(
            "OpenAI",
            0,
            "zh-CN",
            "Translate to {0}",
            false,
            "gpt-4o-mini",
            0.2,
            "",
            "https://api.openai.com/v1",
            0,
            OpenAIProtocol.ChatCompletions,
            true,
            1,
            new Dictionary<string, string>());
    }
}
