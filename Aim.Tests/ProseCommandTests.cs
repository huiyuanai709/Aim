using System.CommandLine;
using Microsoft.Extensions.AI;
using Aim;

namespace Aim.Tests;

public class ProseCommandTests
{
    [Fact]
    public void DescribeExplainAndAskShareReviewTargeting()
    {
        var root = new RootCommand
        {
            new DescribeCommand(),
            new ExplainCommand(),
            new AskCommand(),
            new ApplyCommand(),
            new HookCommand()
        };

        var describe = root.Parse(["describe", "--commit", "--kind", "changelog"]);
        Assert.Empty(describe.Errors);
        Assert.True(DiffCli.TryParseTarget(describe, "text", out var target, out var error), error);
        Assert.Equal(ReviewInputKind.Commit, target.Kind);
        Assert.Equal("HEAD", target.Commit);
        Assert.True(DescribeKindParser.TryParse("changelog", out var kind, out error), error);
        Assert.Equal(DescribeKind.Changelog, kind);

        var explain = root.Parse(["explain", "--from", "main", "--to", "HEAD", "--format", "json", "--no-agent"]);
        Assert.Empty(explain.Errors);
        Assert.True(DiffCli.TryParseTarget(explain, "text", out target, out error), error);
        Assert.Equal(ReviewInputKind.Range, target.Kind);
        Assert.True(ReviewCommand.TryResolveAgent(explain, out var enabled, out error), error);
        Assert.False(enabled);

        var ask = root.Parse(["ask", "why is the diff annotated?", "--path", "Aim", "--path", "Aim.Tests"]);
        Assert.Empty(ask.Errors);
        Assert.Equal("why is the diff annotated?", ask.CommandResult.Tokens.Single(token => token.Value.Contains("annotated")).Value);

        Assert.False(DescribeKindParser.TryParse("notes", out _, out error));
        Assert.Contains("pr, changelog, or release", error, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpDescribesTheNewCommands()
    {
        var describe = new DescribeCommand();
        Assert.Contains("pull request", describe.Description, StringComparison.OrdinalIgnoreCase);
        var kind = Assert.Single(describe.Options, option => option.Name == "--kind");
        Assert.Equal("pr", kind.GetDefaultValue());
        Assert.Contains("changelog", kind.Description, StringComparison.Ordinal);
        Assert.Contains("release", kind.Description, StringComparison.Ordinal);
        var commit = Assert.Single(describe.Options, option => option.Name == "--commit");
        Assert.Equal(ArgumentArity.ZeroOrOne, commit.Arity);
        Assert.Contains("HEAD", commit.Description, StringComparison.Ordinal);
        Assert.Contains(describe.Options, option => option.Name == "--preview");
        Assert.Contains(describe.Options, option => option.Name == "--branch");
        Assert.Contains(describe.Options, option => option.Name == "--first-commit");

        var explain = new ExplainCommand();
        var agent = Assert.Single(explain.Options, option => option.Name == "--agent");
        Assert.Equal(true, agent.GetDefaultValue());
        Assert.Contains("On by default", agent.Description, StringComparison.Ordinal);
        var noAgent = Assert.Single(explain.Options, option => option.Name == "--no-agent");
        Assert.Contains("Not with --agent", noAgent.Description, StringComparison.Ordinal);
        var format = Assert.Single(explain.Options, option => option.Name == "--format");
        Assert.Equal("text", format.GetDefaultValue());
        Assert.Contains("json", format.Description, StringComparison.Ordinal);
        Assert.Contains("Not a review", explain.Description, StringComparison.Ordinal);

        var ask = new AskCommand();
        Assert.Equal(true, Assert.Single(ask.Options, option => option.Name == "--agent").GetDefaultValue());
        Assert.Contains(ask.Options, option => option.Name == "--path");
        Assert.DoesNotContain(ask.Options, option => option.Name == "--max-rounds");
        Assert.DoesNotContain(explain.Options, option => option.Name == "--max-rounds");
        Assert.Contains("prose", ask.Description, StringComparison.Ordinal);

        var apply = new ApplyCommand();
        Assert.Contains("Does not call the model", apply.Description, StringComparison.Ordinal);
        Assert.Contains("Does not push", Assert.Single(apply.Options, option => option.Name == "--commit").Description, StringComparison.Ordinal);
        var yes = Assert.Single(apply.Options, option => option.Name == "--yes");
        Assert.Contains("confirmation", yes.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Does not push", yes.Description, StringComparison.Ordinal);

        var hook = new HookCommand();
        Assert.Contains(hook.Subcommands, command => command.Name == "install");
        Assert.Contains(hook.Subcommands, command => command.Name == "uninstall");
        Assert.Contains(hook.Subcommands, command => command.Name == "prepare");
        Assert.Contains(CliRoot.Create().Subcommands, command => command is DescribeCommand);
        Assert.Contains(CliRoot.Create().Subcommands, command => command is AskCommand);
    }

    [Fact]
    public async Task DescribePreviewDoesNotCallTheModel()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var called = false;
        var output = new StringWriter();
        var code = await DescribeRunner.RunAsync(new DescribeRun
        {
            Target = Staged(),
            Kind = DescribeKind.PullRequest,
            Config = new ConfigManager.Config(),
            Preview = true,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = new StringWriter(),
            Complete = (_, _) =>
            {
                called = true;
                return Task.FromResult("nope");
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.False(called);
        Assert.Contains("Describe target:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("src/A.txt", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribePrintsOneDocumentAndSynthesizesSplitGroups()
    {
        using var repo = new TempGitRepo();
        repo.Write("a/One.txt", new string('a', 700) + "\n");
        repo.Write("b/Two.txt", new string('b', 700) + "\n");
        repo.Git("add", "a/One.txt", "b/Two.txt");
        var calls = new List<string>();
        var output = new StringWriter();
        var code = await DescribeRunner.RunAsync(new DescribeRun
        {
            Target = Staged(),
            Kind = DescribeKind.Release,
            Config = new ConfigManager.Config { MaxDiffChars = 1200, Model = "test-model", ApiKey = "test" },
            WorkingDirectory = repo.Path,
            Output = output,
            Error = new StringWriter(),
            Complete = (prompt, _) =>
            {
                calls.Add(prompt);
                var text = prompt.StartsWith(DescribePrompt.NotesLead, StringComparison.Ordinal)
                    ? "note " + calls.Count
                    : "FINAL RELEASE NOTES";
                return Task.FromResult(text);
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.True(calls.Count >= 2, $"expected group notes plus one document, got {calls.Count}");
        Assert.Contains(DescribePrompt.SynthesisLead, calls[^1], StringComparison.Ordinal);
        Assert.Equal("FINAL RELEASE NOTES\n", output.ToString());
        Assert.DoesNotContain("note ", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DescribePromptDoesNotForceALanguageOrAReview()
    {
        var prompt = DescribePrompt.Build(
            DescribeKind.Changelog,
            "staged changes (git diff --cached)",
            "diff --git a/a.cs b/a.cs\n+var x = 1;\n",
            "Billing service.",
            nameOnly: false,
            truncated: false);

        Assert.Contains("changelog", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Do not assume Chinese or English", prompt, StringComparison.Ordinal);
        Assert.Contains("not filing a code review", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("style nits", prompt, StringComparison.Ordinal);
        Assert.Contains("<background>", prompt, StringComparison.Ordinal);
        Assert.Contains("Billing service.", prompt, StringComparison.Ordinal);
        Assert.Contains("<diff", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("suggestion_code", prompt, StringComparison.Ordinal);

        var release = DescribePrompt.KindInstructions(DescribeKind.Release);
        Assert.Contains("breaking change", release, StringComparison.OrdinalIgnoreCase);
        var pr = DescribePrompt.KindInstructions(DescribeKind.PullRequest);
        Assert.Contains("how to test", pr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExplainPreviewAndProseStayOutOfTheReviewSchema()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var preview = new StringWriter();
        var code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config(),
            Agent = true,
            Preview = true,
            WorkingDirectory = repo.Path,
            Output = preview,
            Error = new StringWriter()
        }, CancellationToken.None);
        Assert.Equal(0, code);
        Assert.Contains("Explain target:", preview.ToString(), StringComparison.Ordinal);
        Assert.Contains("with the agent", preview.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("with the review agent", preview.ToString(), StringComparison.Ordinal);

        var output = new StringWriter();
        code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            Agent = false,
            Json = false,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = new StringWriter(),
            Complete = (prompt, _) =>
            {
                Assert.Contains("what changed", prompt, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("style", prompt, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("suggestion_code", prompt, StringComparison.Ordinal);
                return Task.FromResult("The file now contains alpha.");
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal("The file now contains alpha.\n", output.ToString());
    }

    [Fact]
    public async Task ExplainPrintsAOneLineRenameAndNotAPlan()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var output = new StringWriter();
        var code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            Agent = true,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = new StringWriter(),
            Complete = (_, _) => Task.FromResult("Renames Foo to Bar.")
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal("Renames Foo to Bar.\n", output.ToString());
    }

    [Fact]
    public async Task ExplainDoesNotPrintAPlanningSentenceAsTheExplanation()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            Agent = true,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = error,
            Complete = (_, _) => Task.FromResult(ProseAgentRecoveryTests.ReportedPlan)
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Equal("", output.ToString());
        var err = error.ToString();
        Assert.Contains("plan instead of an explanation", err, StringComparison.Ordinal);
        Assert.Contains(ProseAgentRecoveryTests.ReportedPlan, err, StringComparison.Ordinal);
        Assert.DoesNotContain("▶ " + ProseAgentRecoveryTests.ReportedPlan, err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainJsonDoesNotTreatAPlanAsTheDocument()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            Agent = true,
            Json = true,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = error,
            Complete = (_, _) => Task.FromResult(ProseAgentRecoveryTests.ReportedPlan)
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Equal("", output.ToString());
        Assert.Contains("JSON object", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(ProseAgentRecoveryTests.ReportedPlan, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainGroupNotesThatAreOnlyAPlanAreNotTheExplanation()
    {
        using var repo = new TempGitRepo();
        repo.Write("a/One.txt", new string('a', 700) + "\n");
        repo.Write("b/Two.txt", new string('b', 700) + "\n");
        repo.Git("add", "a/One.txt", "b/Two.txt");
        var output = new StringWriter();
        var error = new StringWriter();
        var calls = 0;
        var code = await ExplainRunner.RunAsync(new ExplainRun
        {
            Target = Staged(),
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m", MaxDiffChars = 1200 },
            Agent = true,
            WorkingDirectory = repo.Path,
            Output = output,
            Error = error,
            Complete = (prompt, _) =>
            {
                calls++;
                Assert.StartsWith(ExplainPrompt.NotesLead, prompt, StringComparison.Ordinal);
                return Task.FromResult(ProseAgentRecoveryTests.ReportedPlan);
            }
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.True(calls >= 2, $"expected a plan from each group, got {calls}");
        Assert.Equal("", output.ToString());
        Assert.Contains("plan instead of an explanation", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ProseAgentRecoveryTests.ReportedPlan, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainJsonRejectsAReviewArray()
    {
        Assert.False(ExplainJson.TryNormalize(
            """[{"path":"a.cs","start_line":1,"end_line":1,"severity":"low","category":"style","content":"nit"}]""",
            out _,
            out var error));
        Assert.Contains("JSON object", error, StringComparison.Ordinal);

        Assert.True(ExplainJson.TryNormalize(
            """{"summary":"Adds a counter.","changes":[{"path":"a.cs","what":"Adds Count.","why":"Callers need the total."}]}""",
            out var json,
            out error), error);
        Assert.Contains("\"summary\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskIncludesTheQuestionAndStaysProse()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/Pay.cs", "class Pay { }\n");
        repo.Git("add", "src/Pay.cs");
        repo.Git("commit", "-m", "init");
        var output = new StringWriter();
        var code = await AskRunner.RunAsync(new AskRun
        {
            Question = "Why is Pay an empty class?",
            Paths = ["src/Pay.cs"],
            Agent = true,
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            WorkingDirectory = repo.Path,
            Output = output,
            Error = new StringWriter(),
            Complete = (prompt, _) =>
            {
                Assert.Contains("Why is Pay an empty class?", prompt, StringComparison.Ordinal);
                Assert.Contains("src/Pay.cs", prompt, StringComparison.Ordinal);
                Assert.Contains("file_read", prompt, StringComparison.Ordinal);
                Assert.Contains("code_search", prompt, StringComparison.Ordinal);
                Assert.Contains("report_progress", prompt, StringComparison.Ordinal);
                Assert.Contains("Do not assume Chinese or English", prompt, StringComparison.Ordinal);
                Assert.DoesNotContain("suggestion_code", prompt, StringComparison.Ordinal);
                return Task.FromResult("Pay is a placeholder.");
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal("Pay is a placeholder.\n", output.ToString());
    }

    [Fact]
    public async Task AskDoesNotPrintAPlanningSentenceAsTheAnswer()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/Pay.cs", "class Pay { }\n");
        repo.Git("add", "src/Pay.cs");
        repo.Git("commit", "-m", "init");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await AskRunner.RunAsync(new AskRun
        {
            Question = "Why is Pay an empty class?",
            Agent = true,
            Config = new ConfigManager.Config { ApiKey = "test", Model = "m" },
            WorkingDirectory = repo.Path,
            Output = output,
            Error = error,
            Complete = (_, _) => Task.FromResult(ProseAgentRecoveryTests.ReportedPlan)
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Equal("", output.ToString());
        var err = error.ToString();
        Assert.Contains("plan instead of an answer", err, StringComparison.Ordinal);
        Assert.Contains(ProseAgentRecoveryTests.ReportedPlan, err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskRejectsPathsOutsideTheRepository()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "a\n");
        repo.Git("add", "src/A.txt");
        repo.Git("commit", "-m", "init");
        var error = new StringWriter();
        var code = await AskRunner.RunAsync(new AskRun
        {
            Question = "What is this?",
            Paths = ["../outside"],
            Config = new ConfigManager.Config(),
            WorkingDirectory = repo.Path,
            Error = error,
            Complete = (_, _) => Task.FromResult("nope")
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("repository", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplainInstructionsDoNotAskForReviewFindings()
    {
        var instructions = ExplainPrompt.Instructions(nameOnly: false, skills: true, json: false);
        Assert.Contains("file_read", instructions, StringComparison.Ordinal);
        Assert.Contains("code_search", instructions, StringComparison.Ordinal);
        Assert.Contains("report_progress", instructions, StringComparison.Ordinal);
        Assert.Contains("load_skill", instructions, StringComparison.Ordinal);
        Assert.Contains("not a code review", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("style", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("severity", instructions, StringComparison.OrdinalIgnoreCase);

        var ask = AskPrompt.Instructions(skills: true);
        Assert.Contains("file_read", ask, StringComparison.Ordinal);
        Assert.Contains("run_skill_script", ask, StringComparison.Ordinal);
        Assert.Contains("prose", ask, StringComparison.Ordinal);
        Assert.DoesNotContain("suggestion_code", ask, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProseAnswerDoesNotAskForReviewJson()
    {
        var script = new ScriptedChatClient(new ChatMessage(ChatRole.Assistant, "The handler checks the order id."));
        var raw = await ReviewAgent.CompleteAsync(
            new ReviewAgentRequest
            {
                ApiKey = "sk-test",
                Endpoint = "https://example.invalid/v1",
                Model = "gpt-4o",
                WorkingDirectory = System.IO.Path.GetTempPath(),
                MaxToolChars = 1000,
                NameOnly = false,
                Progress = TextWriter.Null,
                Instructions = "Explain the change in prose.",
                AgentName = "aim-explain",
                IsComplete = ExplainRunner.Completion(json: false).IsComplete,
                IncompleteContinuation = ExplainRunner.Completion(json: false).Incomplete,
                EmptyContinuation = ExplainRunner.Completion(json: false).Empty,
                ContinuingStatus = " Continuing."
            },
            "Explain the diff.",
            CancellationToken.None,
            script);

        Assert.Equal("The handler checks the order id.", raw);
        Assert.Single(script.Requests);
        Assert.DoesNotContain(
            script.Requests.SelectMany(messages => messages),
            message => (message.Text ?? "").Contains(ExplainPrompt.Continuation, StringComparison.Ordinal));
        Assert.DoesNotContain(
            script.Requests.SelectMany(messages => messages),
            message => (message.Text ?? "").Contains(ReviewPrompt.JsonContinuation, StringComparison.Ordinal));
    }

    private static ReviewTarget Staged()
    {
        Assert.True(ReviewTarget.TryParse(null, null, null, false, false, "text", out var target, out var error), error);
        return target;
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<ChatMessage> _responses;

        public ScriptedChatClient(params ChatMessage[] responses) =>
            _responses = new Queue<ChatMessage>(responses);

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(_responses.Dequeue()));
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
