using Microsoft.Extensions.AI;
using Aim;

namespace Aim.Tests;

public class ProseAgentRecoveryTests
{
    public const string ReportedPlan =
        "I'll look at the surrounding code to ground the explanation.";

    private const string ReviewPlan =
        "I'll inspect the changed files and the surrounding ICBC notification code before judging.";

    private const string Explanation = "Renames Foo to Bar.";

    private const string Answer = "The default branch is the commit at origin/HEAD.";

    [Theory]
    [InlineData(ReportedPlan)]
    [InlineData(ReviewPlan)]
    [InlineData("Let me read the mapper before explaining.")]
    [InlineData("I need to search for callers of updateOrder.")]
    [InlineData("I'm going to look at the surrounding code.")]
    [InlineData("Sure, I'll look at the surrounding code to ground the explanation.")]
    [InlineData("I’ll look at the surrounding code to ground the explanation.")]
    [InlineData("Looking at the surrounding code to ground the explanation.")]
    [InlineData("Reading the mapper.")]
    [InlineData("I'll look at the code. I'll read the mapper.")]
    [InlineData("1. I'll look at the surrounding code to ground the explanation.")]
    [InlineData("我先看一下周围的代码，再解释这次改动。")]
    [InlineData("让我先读一下映射文件。")]
    public void PlanningAndStatusLinesAreNotFinished(string text)
    {
        Assert.False(ProseAnswer.IsComplete(text));
        Assert.True(ProseAnswer.IsPlanningStatus(text));
        Assert.False(ExplainRunner.Completion(json: false).IsComplete(text));
        Assert.False(AskRunner.Completion().IsComplete(text));
    }

    [Theory]
    [InlineData(Explanation)]
    [InlineData("The handler checks the order id.")]
    [InlineData("Pay is a placeholder.")]
    [InlineData("The file now contains alpha.")]
    [InlineData("I'll rename Foo to Bar.")]
    [InlineData("I'll rename Foo to Bar so the mapper id matches.")]
    [InlineData("Checking the order id.")]
    [InlineData("Finding the default branch uses origin/HEAD.")]
    [InlineData("The mapper now binds orderId so a mismatched id is rejected.")]
    [InlineData("这次把 Foo 重命名为 Bar。")]
    [InlineData("I'll look at the surrounding code to ground the explanation. The mapper now binds the order id.")]
    [InlineData("```\nRenames Foo to Bar.\n```")]
    public void AShortExplanationIsFinished(string text)
    {
        Assert.True(ProseAnswer.IsComplete(text));
        Assert.False(ProseAnswer.IsPlanningStatus(text));
    }

    [Fact]
    public void ExplainAndAskUseAPlanContinuationThatIsNotTheEmptyPrompt()
    {
        var explain = ExplainRunner.Completion(json: false);
        Assert.Equal(ExplainPrompt.Continuation, explain.Incomplete);
        Assert.Equal(ExplainPrompt.EmptyContinuation, explain.Empty);
        Assert.NotEqual(explain.Incomplete, explain.Empty);
        Assert.Contains("not the explanation", explain.Incomplete, StringComparison.Ordinal);
        Assert.Contains("You may call tools", explain.Incomplete, StringComparison.Ordinal);
        Assert.Contains("Do not describe your plan", explain.Incomplete, StringComparison.Ordinal);
        Assert.Contains("was empty", explain.Empty, StringComparison.Ordinal);

        var ask = AskRunner.Completion();
        Assert.Equal(AskPrompt.Continuation, ask.Incomplete);
        Assert.Equal(AskPrompt.EmptyContinuation, ask.Empty);
        Assert.NotEqual(ask.Incomplete, ask.Empty);
        Assert.Contains("not the answer", ask.Incomplete, StringComparison.Ordinal);
        Assert.Contains("You may call tools", ask.Incomplete, StringComparison.Ordinal);
        Assert.Contains("Do not describe your plan", ask.Incomplete, StringComparison.Ordinal);

        var json = ExplainRunner.Completion(json: true);
        Assert.Equal(ExplainPrompt.JsonContinuation, json.Incomplete);
        Assert.Equal(ExplainPrompt.JsonEmptyContinuation, json.Empty);
        Assert.Contains("You may call tools", json.Incomplete, StringComparison.Ordinal);
        Assert.Contains("Do not describe your plan", json.Incomplete, StringComparison.Ordinal);
        Assert.False(json.IsComplete(ReportedPlan));
        Assert.True(json.IsComplete(
            """{"summary":"Renames Foo to Bar.","changes":[{"path":"a.cs","what":"Renames Foo.","why":"The id matches."}]}"""));
    }

    [Fact]
    public async Task ExplainPlanningProseThenARealExplanationSucceedsOnTheSameThread()
    {
        var script = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant, ReportedPlan),
            new ChatMessage(ChatRole.Assistant, Explanation));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(ExplainRequest(progress), "Explain the diff.", CancellationToken.None, script);

        Assert.Equal(Explanation, raw);
        Assert.Equal(2, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[1], ReportedPlan));
        Assert.Equal(1, CountText(script.Requests[1], ExplainPrompt.Continuation));
        Assert.Equal(0, CountText(script.Requests[1], ExplainPrompt.EmptyContinuation));
        Assert.Equal("▶ " + ReportedPlan + Environment.NewLine, progress.ToString());
    }

    [Fact]
    public async Task AskPlanningProseThenARealAnswerSucceedsOnTheSameThread()
    {
        var script = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant, ReportedPlan),
            new ChatMessage(ChatRole.Assistant, Answer));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(AskRequest(progress), "Where is the default branch chosen?", CancellationToken.None, script);

        Assert.Equal(Answer, raw);
        Assert.Equal(2, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[1], AskPrompt.Continuation));
        Assert.Equal(0, CountText(script.Requests[1], AskPrompt.EmptyContinuation));
        Assert.Contains("▶ " + ReportedPlan, progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainPlanningProseThenAToolCallThenAnExplanationContinuesTheSameThread()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/Pay.java", "class Pay { void notifyIcbc() {} }\n");
        var read = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
            "call_read",
            "file_read",
            new Dictionary<string, object?> { ["path"] = "src/Pay.java" })]);
        var script = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant, ReportedPlan),
            read,
            new ChatMessage(ChatRole.Assistant, Explanation));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(
            ExplainRequest(progress, repo.Path),
            "Explain the diff.",
            CancellationToken.None,
            script);

        Assert.Equal(Explanation, raw);
        Assert.Equal(3, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[2], ReportedPlan));
        Assert.Equal(1, CountText(script.Requests[2], ExplainPrompt.Continuation));
        Assert.Equal(0, CountText(script.Requests[2], ExplainPrompt.EmptyContinuation));
        var results = script.Requests[2]
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(result => result.Result?.ToString() ?? "");
        Assert.Contains(results, result => result.Contains("notifyIcbc", StringComparison.Ordinal));
        var log = progress.ToString();
        Assert.Contains("▶ " + ReportedPlan, log, StringComparison.Ordinal);
        Assert.Contains("▶ file_read src/Pay.java", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskPlanningProseThenAToolCallThenAnAnswerContinuesTheSameThread()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/Pay.cs", "class Pay { int orderId; }\n");
        var read = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
            "call_read",
            "file_read",
            new Dictionary<string, object?> { ["path"] = "src/Pay.cs" })]);
        var script = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant, "I'll read the surrounding type before answering."),
            read,
            new ChatMessage(ChatRole.Assistant, Answer));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(
            AskRequest(progress, repo.Path),
            "Where is the order id stored?",
            CancellationToken.None,
            script);

        Assert.Equal(Answer, raw);
        Assert.Equal(3, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[2], AskPrompt.Continuation));
        Assert.Contains(
            script.Requests[2].SelectMany(message => message.Contents).OfType<FunctionResultContent>(),
            result => (result.Result?.ToString() ?? "").Contains("orderId", StringComparison.Ordinal));
        Assert.Contains("▶ file_read src/Pay.cs", progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AOneLineRenameIsNotContinued()
    {
        var script = new ScriptedChatClient(new ChatMessage(ChatRole.Assistant, Explanation));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(ExplainRequest(progress), "Explain the diff.", CancellationToken.None, script);

        Assert.Equal(Explanation, raw);
        Assert.Single(script.Requests);
        Assert.Equal("", progress.ToString());
        Assert.Equal(0, CountText(script.Requests[0], ExplainPrompt.Continuation));
    }

    [Fact]
    public async Task ARenameSentenceThatStartsWithIllIsNotContinued()
    {
        const string rename = "I'll rename Foo to Bar so the mapper id matches.";
        var script = new ScriptedChatClient(new ChatMessage(ChatRole.Assistant, rename));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(ExplainRequest(progress), "Explain the diff.", CancellationToken.None, script);

        Assert.Equal(rename, raw);
        Assert.Single(script.Requests);
        Assert.Equal("", progress.ToString());
    }

    [Fact]
    public async Task PlanningProseUntilTheRecoveryBudgetReturnsTheLastText()
    {
        var longPlan = "I'll inspect the changed files before explaining " + new string('x', 400);
        var last = "I'll search for the callers before explaining " + new string('y', 2_500);
        var replies = new List<ChatMessage> { new(ChatRole.Assistant, longPlan) };
        for (var i = 1; i < ReviewAgentLimits.MaxJsonRecoveries; i++)
            replies.Add(new ChatMessage(ChatRole.Assistant, "I'll read the mapper before explaining."));
        replies.Add(new ChatMessage(ChatRole.Assistant, last));

        var script = new ScriptedChatClient([.. replies]);
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(ExplainRequest(progress), "Explain the diff.", CancellationToken.None, script);

        Assert.Equal(last, raw);
        Assert.Equal(1 + ReviewAgentLimits.MaxJsonRecoveries, script.Requests.Count);
        Assert.Equal(
            ReviewAgentLimits.MaxJsonRecoveries,
            script.Requests.Count(messages => CountText(messages, ExplainPrompt.Continuation) > 0));
        Assert.Equal(0, script.Requests.Sum(messages => CountText(messages, ExplainPrompt.EmptyContinuation)));

        var lines = progress.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ReviewAgentLimits.MaxJsonRecoveries, lines.Length);
        var excerpt = lines[0]["▶ ".Length..];
        Assert.Equal(ReviewTools.MaxProgressChars, excerpt.Length);
        Assert.EndsWith("...", excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 200), progress.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("search for the callers", progress.ToString(), StringComparison.Ordinal);
        Assert.Contains("I'll read the mapper before explaining.", progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyTurnThenPlanningProseUsesTheEmptyPromptThenThePlanPrompt()
    {
        var script = new ScriptedChatClient(
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "")),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, ReportedPlan)),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, Explanation)));
        var progress = new StringWriter();

        var raw = await ReviewAgent.CompleteAsync(ExplainRequest(progress), "Explain the diff.", CancellationToken.None, script);

        Assert.Equal(Explanation, raw);
        Assert.Equal(3, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[1], ExplainPrompt.EmptyContinuation));
        Assert.Equal(0, CountText(script.Requests[1], ExplainPrompt.Continuation));
        Assert.Equal(1, CountText(script.Requests[2], ReportedPlan));
        Assert.Equal(1, CountText(script.Requests[2], ExplainPrompt.Continuation));
        Assert.Contains("▶ " + ReportedPlan, progress.ToString(), StringComparison.Ordinal);
        Assert.Contains("Continuing.", progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlanAfterTheRoundCapStillContinuesTheSameThread()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/Pay.java", "class Pay { void notifyIcbc() {} }\n");
        var read = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
            "call_read",
            "file_read",
            new Dictionary<string, object?> { ["path"] = "src/Pay.java" })]);
        var script = new ScriptedChatClient(
            read,
            new ChatMessage(ChatRole.Assistant, ReportedPlan),
            new ChatMessage(ChatRole.Assistant, Explanation));
        var progress = new StringWriter();

        // One tool round, then the function loop's last call has no tools. A plan on
        // that call is continued with a new RunAsync, so explain does not need a higher default.
        var raw = await ReviewAgent.CompleteAsync(
            ExplainRequest(progress, repo.Path, rounds: 1),
            "Explain the diff.",
            CancellationToken.None,
            script);

        Assert.Equal(Explanation, raw);
        Assert.Equal(3, script.Requests.Count);
        Assert.Equal(1, CountText(script.Requests[2], ExplainPrompt.Continuation));
        Assert.Contains("▶ " + ReportedPlan, progress.ToString(), StringComparison.Ordinal);
        Assert.Contains("▶ file_read src/Pay.java", progress.ToString(), StringComparison.Ordinal);
        Assert.Equal(ReviewAgentLimits.DefaultRounds, 10);
    }

    private static int CountText(IReadOnlyList<ChatMessage> messages, string text) =>
        messages.Count(message => (message.Text ?? "").Contains(text, StringComparison.Ordinal));

    private static ReviewAgentRequest ExplainRequest(TextWriter progress, string? directory = null, int rounds = 6)
    {
        var completion = ExplainRunner.Completion(json: false);
        return new ReviewAgentRequest
        {
            ApiKey = "sk-test",
            Endpoint = "https://example.invalid/v1",
            Model = "deepseek-flash",
            WorkingDirectory = directory ?? Path.GetTempPath(),
            MaxRounds = rounds,
            MaxToolChars = 12_000,
            NameOnly = false,
            Progress = progress,
            Instructions = ExplainPrompt.Instructions(nameOnly: false, skills: false, json: false),
            AgentName = "aim-explain",
            Description = "Explains a git diff.",
            IsComplete = completion.IsComplete,
            IncompleteContinuation = completion.Incomplete,
            EmptyContinuation = completion.Empty,
            ContinuingStatus = " Continuing."
        };
    }

    private static ReviewAgentRequest AskRequest(TextWriter progress, string? directory = null)
    {
        var completion = AskRunner.Completion();
        return new ReviewAgentRequest
        {
            ApiKey = "sk-test",
            Endpoint = "https://example.invalid/v1",
            Model = "deepseek-flash",
            WorkingDirectory = directory ?? Path.GetTempPath(),
            MaxRounds = 6,
            MaxToolChars = 12_000,
            NameOnly = false,
            Progress = progress,
            Instructions = AskPrompt.Instructions(skills: false),
            AgentName = "aim-ask",
            Description = "Answers questions about a repository.",
            IsComplete = completion.IsComplete,
            IncompleteContinuation = completion.Incomplete,
            EmptyContinuation = completion.Empty,
            ContinuingStatus = " Continuing."
        };
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<Func<ChatResponse>> _responses;

        public ScriptedChatClient(params ChatMessage[] responses)
            : this(responses.Select(static message => (Func<ChatResponse>)(() => new ChatResponse(message))).ToArray())
        {
        }

        public ScriptedChatClient(params Func<ChatResponse>[] responses)
        {
            _responses = new Queue<Func<ChatResponse>>(responses);
        }

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            if (_responses.Count == 0)
                throw new InvalidOperationException("The scripted chat client ran out of responses.");

            return Task.FromResult(_responses.Dequeue()());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
