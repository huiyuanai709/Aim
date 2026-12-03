using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Aim;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Aim.Tests;

public class ApiResponseCompatibilityTests
{
    private const string Key = "sk-unit-test-key-redact-me";

    [Fact]
    public void ValidCompletionJsonIsLeftForTheSdk()
    {
        var decision = ApiResponseBodies.Inspect(Completion("Fix bug"));

        Assert.True(decision.Leave);
        Assert.Null(decision.Replacement);
        Assert.Null(decision.Reason);
    }

    [Fact]
    public void EmptyAndWhitespaceBodiesAreLeftAlone()
    {
        Assert.True(ApiResponseBodies.Inspect("").Leave);
        Assert.True(ApiResponseBodies.Inspect("   \n").Leave);
        Assert.Null(ApiResponseBodies.Inspect("").Replacement);
    }

    [Fact]
    public void SseFullMessageBecomesThatMessage()
    {
        var body = "data: " + Completion("Fix bug") + "\n\ndata: [DONE]\n";

        var content = ContentOf(ApiResponseBodies.Inspect(body));

        Assert.Equal("Fix bug", content);
    }

    [Fact]
    public void SseDeltasAreJoined()
    {
        var body = """
            data: {"choices":[{"index":0,"delta":{"role":"assistant","content":""}}]}

            data: {"choices":[{"index":0,"delta":{"content":"Fix"}}]}

            data: {"choices":[{"index":0,"delta":{"content":" bug"},"finish_reason":"stop"}]}

            data: [DONE]

            """;

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void SseWithoutBlankLinesIsJoined()
    {
        var body = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Fix\"}}]}\n" +
                   "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\" bug\"}}]}\n" +
                   "data: [DONE]\n";

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void SseTextPartsAreJoined()
    {
        var body = """
            data: {"choices":[{"message":{"content":[{"type":"text","text":"Fix bug"}]},"finish_reason":"stop"}]}

            """;

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void SseDoneOnlyIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("data: [DONE]\n");

        Assert.Null(decision.Replacement);
        Assert.Contains("no assistant message", decision.Reason);
    }

    [Fact]
    public void ReasoningTextIsNotUsedAsTheMessage()
    {
        var body = """
            data: {"choices":[{"index":0,"delta":{"reasoning_content":"Say Fix bug"}}]}

            data: [DONE]

            """;
        var decision = ApiResponseBodies.Inspect(body);

        Assert.Null(decision.Replacement);
        Assert.DoesNotContain("Say Fix bug", decision.Reason);
    }

    [Fact]
    public void PlainTextIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("definitely not a commit message");

        Assert.Null(decision.Replacement);
        Assert.Contains("not valid JSON", decision.Reason);
    }

    [Fact]
    public void HtmlIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("<html><body>bad gateway</body></html>");

        Assert.Null(decision.Replacement);
        Assert.Contains("not valid JSON", decision.Reason);
    }

    [Fact]
    public void ALineThatMerelyStartsWithDIsNotSse()
    {
        var decision = ApiResponseBodies.Inspect("data is not json");

        Assert.Null(decision.Replacement);
        Assert.Contains("not valid JSON", decision.Reason);
    }

    [Fact]
    public void TruncatedBodyWithACompleteContentStringIsRecovered()
    {
        var body = """{"choices":[{"message":{"role":"assistant","content":"Fix null check"},"finish_reason":"stop"}]""";

        Assert.Equal("Fix null check", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void TruncatedBodyCutInsideTheContentIsRejected()
    {
        var decision = ApiResponseBodies.Inspect("""{"choices":[{"message":{"content":"Fix nul""");

        Assert.Null(decision.Replacement);
        Assert.Contains("truncated", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NestedCompletionIsExtracted()
    {
        var body = """
            {"code":0,"data":{"id":"abc","choices":[{"message":{"role":"assistant","content":"Fix bug"},"finish_reason":"stop"}]}}
            """;

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void StringEncodedCompletionIsExtracted()
    {
        var inner = Completion("Fix bug");
        var body = JsonSerializer.Serialize(inner);

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void NdjsonDeltasAreJoined()
    {
        var body = """
            {"choices":[{"index":0,"delta":{"content":"Fix"}}]}
            {"choices":[{"index":0,"delta":{"content":" bug"}}]}
            """;

        Assert.Equal("Fix bug", ContentOf(ApiResponseBodies.Inspect(body)));
    }

    [Fact]
    public void ErrorJsonIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("""
            {"error":{"message":"Incorrect API key provided","type":"invalid_request_error"}}
            """);

        Assert.Null(decision.Replacement);
        Assert.Contains("Incorrect API key provided", decision.Reason);
    }

    [Fact]
    public void AChoicesListOfStringsIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("""{"data":{"choices":["nope"]}}""");

        Assert.Null(decision.Replacement);
        Assert.Contains("did not contain a chat completion", decision.Reason);
    }

    [Fact]
    public void BareJsonStringIsNotACommitMessage()
    {
        var decision = ApiResponseBodies.Inspect("\"Ship the feature\"");

        Assert.Null(decision.Replacement);
        Assert.Contains("did not contain a chat completion", decision.Reason);
    }

    [Fact]
    public void SseToolCallArgumentsStayAString()
    {
        var body = """
            data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"file_read","arguments":""}}]}}]}

            data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"path\":"}}]}}]}

            data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"a.cs\"}"}}]}}]}

            data: [DONE]

            """;
        var decision = ApiResponseBodies.Inspect(body);
        var json = decision.Replacement;
        Assert.False(string.IsNullOrEmpty(json));
        using var document = JsonDocument.Parse(json);
        var arguments = document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("tool_calls")[0]
            .GetProperty("function")
            .GetProperty("arguments");

        Assert.Equal(JsonValueKind.String, arguments.ValueKind);
        Assert.Equal("{\"path\":\"a.cs\"}", arguments.GetString());
    }

    [Fact]
    public async Task SdkReadsANormalCompletion()
    {
        var text = await Complete(Completion("Fix bug"), "application/json", ApiExchangeLog.Silent(Key));

        Assert.Equal("Fix bug", text);
    }

    [Fact]
    public async Task SdkReadsAnSseBodyInsteadOfThrowingInvalidStart()
    {
        var body = "data: " + Completion("Fix bug") + "\n\ndata: [DONE]\n";

        var text = await Complete(body, "text/event-stream", ApiExchangeLog.Silent(Key));

        Assert.Equal("Fix bug", text);
    }

    [Fact]
    public async Task SdkJoinsSseDeltas()
    {
        var body = """
            data: {"choices":[{"index":0,"delta":{"content":"Fix"}}]}

            data: {"choices":[{"index":0,"delta":{"content":" bug"}}]}

            data: [DONE]

            """;

        var text = await Complete(body, "text/event-stream", ApiExchangeLog.Silent(Key));

        Assert.Equal("Fix bug", text);
    }

    [Fact]
    public async Task PlainTextFailsWithTheStatusAndBody()
    {
        var ex = await Assert.ThrowsAsync<ApiResponseException>(() =>
            Complete("definitely not json", "text/plain", ApiExchangeLog.Silent(Key)));

        Assert.Contains("HTTP 200", ex.Message);
        Assert.Contains("text/plain", ex.Message);
        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains("definitely not json", ex.Message);
        Assert.DoesNotContain("is an invalid start of a value", ex.Message);
    }

    [Fact]
    public async Task EmptyBodyIsReportedAsEmptyAndStillMarksTheReviewPayload()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            Complete("", "application/json", ApiExchangeLog.Silent(Key)));
        var formatted = ApiCallErrors.Format(ex);

        Assert.Contains("empty response", formatted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HTTP 200", formatted);
        Assert.DoesNotContain("is an invalid start of a value", formatted);

        var handler = Script("", "application/json");
        var client = AimChat.CreateClient(
            Key,
            "https://example.test/v1",
            TimeSpan.FromSeconds(30),
            ApiExchangeLog.Silent(Key),
            handler,
            maxRetries: 0);
        var wrapped = new EmptyPayloadChatClient(client.GetChatClient("gpt-test").AsIChatClient());
        var response = await wrapped.GetResponseAsync([new ChatMessage(ChatRole.User, "review")]);

        Assert.True(EmptyPayloadChatClient.IsMarked(response.AdditionalProperties));
    }

    [Fact]
    public async Task ErrorJsonNamesTheProviderMessage()
    {
        var ex = await Assert.ThrowsAsync<ApiResponseException>(() =>
            Complete(
                """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error"}}""",
                "application/json",
                ApiExchangeLog.Silent(Key),
                HttpStatusCode.Unauthorized));

        Assert.Contains("HTTP 401", ex.Message);
        Assert.Contains("Incorrect API key provided", ex.Message);
        Assert.DoesNotContain("is an invalid start of a value", ex.Message);
    }

    [Fact]
    public async Task VerbosePrintsTheRawResponseWithoutTheKey()
    {
        var body = """
            : Authorization: Bearer sk-unit-test-key-redact-me
            data: {"choices":[{"message":{"role":"assistant","content":"Fix bug"},"finish_reason":"stop"}],"system_fingerprint":"sk-unit-test-key-redact-me"}

            """;
        var writer = new StringWriter();
        using var capture = CliCapture.Hold();

        var text = await Complete(body, "text/event-stream", ApiExchangeLog.ToWriter(writer, Key));

        Assert.Equal("Fix bug", text);
        var logged = writer.ToString();
        Assert.Contains("AI API response: HTTP 200", logged);
        Assert.Contains("text/event-stream", logged);
        Assert.Contains("data:", logged);
        Assert.Contains("Fix bug", logged);
        Assert.Contains("[redacted]", logged);
        Assert.DoesNotContain(Key, logged);
        Assert.DoesNotContain(Key, capture.Stdout.ToString());
        Assert.DoesNotContain(Key, capture.Stderr.ToString());
    }

    [Fact]
    public async Task VerboseOffDoesNotPrintTheResponse()
    {
        var body = "data: " + Completion("Fix bug") + "\n\n";
        var writer = new StringWriter();
        using var capture = CliCapture.Hold();

        var text = await Complete(body, "text/event-stream", ApiExchangeLog.Silent(Key));

        Assert.Equal("Fix bug", text);
        Assert.Equal("", writer.ToString());
        Assert.DoesNotContain("AI API response", capture.Stderr.ToString());
        Assert.DoesNotContain("data:", capture.Stdout.ToString());
        Assert.DoesNotContain(Key, capture.Stdout.ToString() + capture.Stderr.ToString());
    }

    [Fact]
    public async Task FailureTextDoesNotKeepTheApiKey()
    {
        var ex = await Assert.ThrowsAsync<ApiResponseException>(() =>
            Complete("upstream failed for " + Key, "text/plain", ApiExchangeLog.Silent(Key)));

        Assert.DoesNotContain(Key, ex.Message);
        Assert.Contains("[redacted]", ex.Message);
        Assert.Contains("upstream failed", ex.Message);
    }

    private static string Completion(string content) =>
        $$"""
        {"id":"chatcmpl-1","object":"chat.completion","created":1710000000,"model":"gpt-test","choices":[{"index":0,"message":{"role":"assistant","content":{{JsonSerializer.Serialize(content)}}},"finish_reason":"stop"}]}
        """;

    private static string ContentOf(ApiBodyDecision decision)
    {
        Assert.False(string.IsNullOrEmpty(decision.Replacement));
        using var document = JsonDocument.Parse(decision.Replacement!);
        return document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;
    }

    private static Task<string> Complete(string body, string mediaType, ApiExchangeLog log, HttpStatusCode status = HttpStatusCode.OK)
    {
        var client = AimChat.CreateClient(
            Key,
            "https://example.test/v1",
            TimeSpan.FromSeconds(30),
            log,
            Script(body, mediaType, status),
            maxRetries: 0);
        return AimChat.CompleteAsync(client, "gpt-test", "prompt", CancellationToken.None);
    }

    private static HttpMessageHandler Script(string body, string mediaType, HttpStatusCode status = HttpStatusCode.OK)
    {
        return new StubHandler(_ =>
        {
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType) { CharSet = "utf-8" };
            return new HttpResponseMessage(status) { Content = content };
        });
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_respond(request));
    }
}
