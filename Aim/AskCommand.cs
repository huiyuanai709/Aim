using System.CommandLine;

namespace Aim;

public sealed class AskCommand : Command
{
    public AskCommand() : base(
        "ask",
        "Answer a question about this repository. The agent can read files, search code, and load skills. On by default; pass --no-agent to turn it off. The answer is prose.")
    {
        Argument<string> question = new("question")
        {
            Description = "Question about this repository.",
            Arity = ArgumentArity.ExactlyOne
        };
        Arguments.Add(question);

        var agent = AgentFlagOptions.Add(this, "Use it to look through the repo before answering.");
        Option<string[]> pathOption = new("--path")
        {
            Description = "Repo-relative file or directory to focus on. Repeat to add another. The answer may still read other files when it needs them.",
            HelpName = "path"
        };
        Option<string?> backgroundOption = new("--background")
        {
            Description = "Extra product context included in the prompt.",
            HelpName = "text"
        };
        Option<int?> timeoutOption = new("--timeout")
        {
            Description = "Limit the answer to this many minutes (1-60), or pass 0 for no limit. Default: no limit. Does not read reviewtimeoutminutes.",
            HelpName = "minutes"
        };
        Options.Add(pathOption);
        Options.Add(backgroundOption);
        Options.Add(timeoutOption);

        SetAction(async (parseResult, cancellationToken) =>
        {
            if (!ReviewCommand.TryResolveAgent(parseResult, out var agentEnabled, out var agentError))
            {
                Console.Error.WriteLine(agentError);
                return 1;
            }

            if (!ReviewCommand.TryParseMaxRounds(parseResult.GetValue(agent.MaxRounds), out var maxRounds, out var roundsError))
            {
                Console.Error.WriteLine(roundsError);
                return 1;
            }

            if (!ReviewParallelLimits.TryResolveTimeout(
                    parseResult.GetValue(timeoutOption),
                    0,
                    out var timeoutMinutes,
                    out _,
                    out var timeoutError))
            {
                Console.Error.WriteLine(timeoutError);
                return 1;
            }

            var asked = parseResult.GetValue(question) ?? "";
            return await AskRunner.RunAsync(new AskRun
            {
                Question = asked,
                Paths = parseResult.GetValue(pathOption) ?? [],
                Background = parseResult.GetValue(backgroundOption),
                Agent = agentEnabled,
                MaxRounds = maxRounds,
                TimeoutMinutes = timeoutMinutes,
                Config = ConfigManager.LoadConfig(),
                WorkingDirectory = Environment.CurrentDirectory,
                Verbose = VerboseOption.IsSet(parseResult)
            }, cancellationToken);
        });
    }
}

internal sealed class AskRun
{
    public required string Question { get; init; }
    public IReadOnlyList<string> Paths { get; init; } = [];
    public string? Background { get; init; }
    public bool Agent { get; init; } = true;
    public int? MaxRounds { get; init; }
    public int TimeoutMinutes { get; init; }
    public required ConfigManager.Config Config { get; init; }
    public string? WorkingDirectory { get; init; }
    public TextWriter Output { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;
    public bool Verbose { get; init; }
    public Func<string, CancellationToken, Task<string>>? Complete { get; init; }
}

internal static class AskRunner
{
    public static async Task<int> RunAsync(AskRun run, CancellationToken cancellationToken)
    {
        var question = run.Question?.Trim() ?? "";
        if (question.Length == 0)
        {
            run.Error.WriteLine("Error: A question is required.");
            return 1;
        }

        if (question.Length > AskPrompt.MaxQuestionChars)
        {
            run.Error.WriteLine(
                $"Warning: The question exceeds {AskPrompt.MaxQuestionChars} characters. Using the first {AskPrompt.MaxQuestionChars}.");
            question = question[..AskPrompt.MaxQuestionChars];
        }

        var (rootOk, root, rootError) = FindRoot(run.WorkingDirectory);
        if (!rootOk)
        {
            run.Error.WriteLine(rootError);
            return 1;
        }

        var paths = new List<string>();
        foreach (var path in run.Paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            if (!RepoPathGuard.TryResolve(root, path, out var relative, out var full, out var pathError))
            {
                run.Error.WriteLine("Error: " + pathError);
                return 1;
            }

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                run.Error.WriteLine($"Error: Path not found: {relative}");
                return 1;
            }

            paths.Add(relative);
        }

        var notes = new List<string>();
        var background = DiffSession.LimitBackground(run.Background, notes);
        foreach (var note in notes)
            run.Error.WriteLine(note);

        AgentSetup? setup = null;
        if (run.Complete is null)
        {
            if (!AgentSetupResolver.TryResolve(
                    run.Config,
                    run.Agent,
                    run.MaxRounds,
                    run.TimeoutMinutes,
                    run.WorkingDirectory ?? root,
                    "agent",
                    out var resolved,
                    out var setupError))
            {
                run.Error.WriteLine(setupError);
                return 1;
            }

            setup = resolved;
            foreach (var note in setup.Notes)
                run.Error.WriteLine(note);
        }

        var prompt = AskPrompt.Build(question, paths, background, run.Agent);
        var model = setup?.Model ?? "model";
        run.Error.WriteLine(run.Agent
            ? $"Answering with {model} (agent, up to {(setup?.MaxRounds ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)} rounds)..."
            : $"Answering with {model} (no agent)...");

        try
        {
            var (isComplete, incomplete, empty) = Completion();
            string text;
            if (run.Complete is not null)
            {
                text = await run.Complete(prompt, cancellationToken);
            }
            else if (run.Agent)
            {
                var request = AgentSetupResolver.CreateRequest(
                    setup!,
                    run.WorkingDirectory ?? root,
                    AskPrompt.Instructions(setup!.Skills is { Directories.Count: > 0 }),
                    "aim-ask",
                    "Answers questions about a repository and can read files, search, and load skills.",
                    nameOnly: false,
                    revision: null,
                    run.Error,
                    isComplete,
                    incomplete,
                    empty,
                    VerboseOption.Log(run.Verbose, run.Config.ApiKey, run.Error));
                text = await ModelCall.InvokeAsync(
                    true,
                    request,
                    null,
                    setup.Model,
                    prompt,
                    run.TimeoutMinutes,
                    cancellationToken);
            }
            else
            {
                var client = AgentSetupResolver.CreateClient(
                    setup!,
                    VerboseOption.Log(run.Verbose, run.Config.ApiKey, run.Error));
                text = await ModelCall.InvokeAsync(
                    false,
                    null,
                    client,
                    setup!.Model,
                    prompt,
                    run.TimeoutMinutes,
                    cancellationToken);
            }

            if (ProseAnswer.IsPlanningStatus(text))
                throw new ProseIncompleteException("The model returned a plan instead of an answer.", text);

            var prose = ModelText.FinishProse(text);
            if (prose.Length == 0)
            {
                run.Error.WriteLine("Error: The model returned an empty answer.");
                return 1;
            }

            run.Output.Write(prose);
            return 0;
        }
        catch (OperationCanceledException)
        {
            run.Error.WriteLine("\nOperation was cancelled");
            return 1;
        }
        catch (ReviewModelEmptyException ex)
        {
            run.Error.WriteLine("Error: " + ex.Message);
            return 1;
        }
        catch (ProseIncompleteException ex)
        {
            run.Error.WriteLine("Error: " + ex.Message);
            run.Error.WriteLine("Raw response:");
            run.Error.WriteLine(Excerpt(ex.Response));
            return 1;
        }
        catch (TimeoutException ex)
        {
            run.Error.WriteLine("Error: " + ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            run.Error.WriteLine($"Error calling AI API: {ApiCallErrors.Format(ex)}");
            return 1;
        }
    }

    internal static (Func<string, bool> IsComplete, string Incomplete, string Empty) Completion() =>
        (ProseAnswer.IsComplete, AskPrompt.Continuation, AskPrompt.EmptyContinuation);

    private static string Excerpt(string raw)
    {
        var trimmed = raw.Trim();
        const int max = 2000;
        if (trimmed.Length <= max)
            return trimmed;

        return trimmed[..max] + "\n...";
    }

    private static (bool ok, string root, string error) FindRoot(string? workingDirectory)
    {
        var (ok, output, err) = GitExecutor.RunGit(["rev-parse", "--show-toplevel"], workingDirectory);
        if (ok && !string.IsNullOrWhiteSpace(output))
            return (true, output.Trim(), "");

        var detail = string.IsNullOrWhiteSpace(err) ? "Not a git repository." : err.Trim();
        return (false, "", detail.StartsWith("Error:", StringComparison.Ordinal) ? detail : "Error: " + detail);
    }
}
