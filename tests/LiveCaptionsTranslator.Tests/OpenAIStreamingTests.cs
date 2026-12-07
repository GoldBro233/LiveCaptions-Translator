using System.Text;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.Tests;

public sealed class OpenAIStreamingTests
{
    [Fact]
    public async Task ChatCompletionsStreamHandlesCrossChunkUtf8EmptyChoicesAndReasoningTags()
    {
        string sse = string.Join("\n", new[]
        {
            "data: {\"choices\":[]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"<thi\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"nk>internal thought</th\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"ink>你好，\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"世界！\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        });

        using var stream = new ChunkedReadStream(Encoding.UTF8.GetBytes(sse), maxBytesPerRead: 3);
        var updates = new List<TranslationUpdate>();
        await foreach (var update in TranslateAPI.ParseOpenAIChatCompletionsStreamAsync(stream))
            updates.Add(update);

        string text = string.Concat(updates
            .Where(u => u.Kind == TranslationUpdateKind.Text)
            .Select(u => u.Text));

        Assert.Equal("你好，世界！", text);
        Assert.Equal(TranslationUpdateKind.Completed, updates[^1].Kind);
    }

    [Fact]
    public async Task ChatCompletionsStreamTreatsLengthFinishReasonAsIncomplete()
    {
        string sse = string.Join("\n", new[]
        {
            "data: {\"choices\":[{\"delta\":{\"content\":\"半截\"},\"finish_reason\":\"length\"}]}",
            "",
            "data: [DONE]",
            ""
        });

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var updates = new List<TranslationUpdate>();
        await foreach (var update in TranslateAPI.ParseOpenAIChatCompletionsStreamAsync(stream))
            updates.Add(update);

        Assert.Equal(TranslationUpdateKind.Incomplete, updates[^1].Kind);
        Assert.DoesNotContain(updates, u => u.Kind == TranslationUpdateKind.Completed);
    }

    [Fact]
    public async Task ResponsesStreamParsesDeltasAndCompletionAcrossTinyChunks()
    {
        string sse = string.Join("\n", new[]
        {
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"<think>plan\"}",
            "",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"</think>实时\"}",
            "",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"字幕\"}",
            "",
            "event: response.completed",
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}",
            ""
        });

        using var stream = new ChunkedReadStream(Encoding.UTF8.GetBytes(sse), maxBytesPerRead: 2);
        var updates = new List<TranslationUpdate>();
        await foreach (var update in TranslateAPI.ParseOpenAIResponsesStreamAsync(stream))
            updates.Add(update);

        string text = string.Concat(updates
            .Where(u => u.Kind == TranslationUpdateKind.Text)
            .Select(u => u.Text));

        Assert.Equal("实时字幕", text);
        Assert.Equal(TranslationUpdateKind.Completed, updates[^1].Kind);
    }

    [Fact]
    public async Task ResponsesStreamReportsIncompleteAndNestedFailedErrors()
    {
        string incompleteSse = string.Join("\n", new[]
        {
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"部分\"}",
            "",
            "event: response.incomplete",
            "data: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}",
            ""
        });

        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(incompleteSse)))
        {
            var updates = new List<TranslationUpdate>();
            await foreach (var update in TranslateAPI.ParseOpenAIResponsesStreamAsync(stream))
                updates.Add(update);

            Assert.Equal(TranslationUpdateKind.Incomplete, updates[^1].Kind);
            Assert.Contains("max_output_tokens", updates[^1].Error, StringComparison.Ordinal);
        }

        string failedSse = string.Join("\n", new[]
        {
            "event: response.failed",
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"message\":\"rate limit exceeded\"}}}",
            ""
        });

        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(failedSse)))
        {
            var updates = new List<TranslationUpdate>();
            await foreach (var update in TranslateAPI.ParseOpenAIResponsesStreamAsync(stream))
                updates.Add(update);

            Assert.Single(updates);
            Assert.Equal(TranslationUpdateKind.Failed, updates[0].Kind);
            Assert.Contains("rate limit exceeded", updates[0].Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ResponsesNonStreamingBodyAcceptsNullErrorAndRejectsIncompleteStatus()
    {
        string okJson = """
        {
          "id": "resp_1",
          "status": "completed",
          "error": null,
          "output": [
            {
              "type": "message",
              "content": [
                { "type": "output_text", "text": "翻译结果" }
              ]
            }
          ]
        }
        """;

        var ok = TranslateAPI.ParseOpenAIResponsesBody(okJson);
        Assert.Equal(TranslationUpdateKind.Completed, ok.Kind);
        Assert.Equal("翻译结果", ok.Text);

        string incompleteJson = """
        {
          "id": "resp_2",
          "status": "incomplete",
          "error": null,
          "incomplete_details": { "reason": "max_output_tokens" },
          "output": []
        }
        """;

        var incomplete = TranslateAPI.ParseOpenAIResponsesBody(incompleteJson);
        Assert.Equal(TranslationUpdateKind.Incomplete, incomplete.Kind);
        Assert.Contains("max_output_tokens", incomplete.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ResponsesAndChatContextFormattingOnlyWrapsTargetSentenceInMarkers()
    {
        var settings = new TranslationSettingsSnapshot(
            "OpenAI",
            0,
            "zh-CN",
            "Translate the sentence enclosed in 🔤 to {0}.",
            true,
            "gpt-4o-mini",
            0.2,
            "",
            "https://api.openai.com/v1",
            0,
            OpenAIProtocol.Responses,
            true,
            1,
            new Dictionary<string, string>());
        var request = new TranslationRequest(
            Guid.NewGuid(),
            4,
            1,
            "Current sentence.",
            true,
            new[]
            {
                new TranslationContext("Earlier sentence.", "更早的句子。"),
                new TranslationContext("Previous sentence.", "上一句。")
            },
            settings);

        var responsesInput = TranslateAPI.BuildResponsesInput(request);
        Assert.Equal(5, responsesInput.Count);
        Assert.All(responsesInput.Take(4), item => Assert.DoesNotContain("🔤", item.content, StringComparison.Ordinal));
        Assert.Equal("user", responsesInput[^1].role);
        Assert.Equal("🔤 Current sentence. 🔤", responsesInput[^1].content);

        var chatMessages = TranslateAPI.BuildMessages(request);
        Assert.All(chatMessages.Skip(1).Take(4), item => Assert.DoesNotContain("🔤", item.content, StringComparison.Ordinal));
        Assert.Equal("🔤 Current sentence. 🔤", chatMessages[^1].content);

        string stringInput = TranslateAPI.BuildInput(request);
        Assert.Equal(2, stringInput.Split("🔤").Length - 1);
        Assert.Contains("🔤 Current sentence. 🔤", stringInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StrayMarkerEmojiIsStrippedInStreamingAndNonStreamingOutputs()
    {
        string sse = string.Join("\n", new[]
        {
            "data: {\"choices\":[{\"delta\":{\"content\":\"🔤 你好，\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"世界！🔤\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        });

        using var stream = new ChunkedReadStream(Encoding.UTF8.GetBytes(sse), maxBytesPerRead: 4);
        var updates = new List<TranslationUpdate>();
        await foreach (var update in TranslateAPI.ParseOpenAIChatCompletionsStreamAsync(stream))
            updates.Add(update);

        string streamed = string.Concat(updates.Where(u => u.Kind == TranslationUpdateKind.Text).Select(u => u.Text));
        Assert.Equal(" 你好，世界！", streamed);

        string okJson = """
        {
          "status": "completed",
          "output": [{ "type": "message", "content": [{ "type": "output_text", "text": "🔤 翻译结果 🔤" }] }]
        }
        """;
        var parsed = TranslateAPI.ParseOpenAIResponsesBody(okJson);
        Assert.Equal(TranslationUpdateKind.Completed, parsed.Kind);
        Assert.Equal("翻译结果", parsed.Text);
    }

    private sealed class ChunkedReadStream : Stream
    {
        private readonly byte[] buffer;
        private readonly int maxBytesPerRead;
        private int position;

        public ChunkedReadStream(byte[] buffer, int maxBytesPerRead)
        {
            this.buffer = buffer;
            this.maxBytesPerRead = maxBytesPerRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => buffer.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] dest, int offset, int count)
        {
            int remaining = buffer.Length - position;
            if (remaining <= 0)
                return 0;
            int toCopy = Math.Min(Math.Min(count, maxBytesPerRead), remaining);
            Buffer.BlockCopy(buffer, position, dest, offset, toCopy);
            position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> dest, CancellationToken cancellationToken = default)
        {
            int remaining = buffer.Length - position;
            if (remaining <= 0)
                return ValueTask.FromResult(0);
            int toCopy = Math.Min(Math.Min(dest.Length, maxBytesPerRead), remaining);
            buffer.AsMemory(position, toCopy).CopyTo(dest);
            position += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }
}
