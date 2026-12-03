using System.CommandLine;
using System.Globalization;

namespace Aim;

public sealed class ExplainCommand : Command
{
    public ExplainCommand() : base(
        "explain",
        "Explain a git diff: what changed and why. Defaults to staged changes. Not a review. The agent is on by default; pass --no-agent to turn it off.")
    {
        var target = DiffTargetOptions.Add(this, "explain");
        var agent = AgentFlagOptions.Add(this, "It can read surrounding code before it explains the diff.");
        Option<string> formatOption = new("--format")
        {
            Description = "Output format: text (prose, the default) or json (a summary object for scripts).",
            HelpName = "text|json",
            DefaultValueFactory = _ => "text"
        };
        Options.Add(formatOption);

        SetAction(async (parseResult, cancellationToken) =>
        {
            var format = (parseResult.GetValue(formatOption) ?? "text").Trim().ToLowerInvariant();
            if (format is not ("text" or "json"))
            {
                Console.Error.WriteLine("Error: --format must be 'text' or 'json'.");
                return 1;
            }

            if (!DiffCli.TryParseTarget(parseResult, "text", out var parsedTarget, out var targetError))
            {
                Console.Error.WriteLine(targetError);
                return 1;
            }

            if (!ReviewCommand.TryResolveAgent(parseResult, out var agentEnabled, out var agentError))
            {
                Console.Error.WriteLine(agentError);
                return 1;
            }

            if (!DescribeCommand.TryResolveLimits(
                    parseResult,
                    target,
                    out var concurrency,
                    out var timeoutMinutes,
                    out var tokenBudget,
                    out var limitError))
            {
                Console.Error.WriteLine(limitError);
                return 1;
            }

            if (!ReviewCommand.TryParseMaxRounds(parseResult.GetValue(agent.MaxRounds), out var maxRounds, out var roundsError))
            {
                Console.Error.WriteLine(roundsError);
                return 1;
            }

            return await ExplainRunner.RunAsync(new ExplainRun
            {
                Target = parsedTarget,
                Json = format == "json",
                Agent = agentEnabled,
                MaxRounds = maxRounds,
                Config = ConfigManager.LoadConfig(),
                Preview = parseResult.GetValue(target.Preview),
                Background = parseResult.GetValue(target.Background),
                WorkingDirectory = Environment.CurrentDirectory,
                TimeoutMinutes = timeoutMinutes,
                Concurrency = concurrency,
                TokenBudget = tokenBudget,
                Verbose = VerboseOption.IsSet(parseResult)
            }, cancellationToken);
        });
    }
}

internal sealed class ExplainRun
{
    public required ReviewTarget Target { get; init; }
    public required ConfigManager.Config Config { get; init; }
    public bool Json { get; init; }
    public bool Agent { get; init; }
    public int? MaxRounds { get; init; }
    public bool Preview { get; init; }
    public string? Background { get; init; }
    public string? WorkingDirectory { get; init; }
    public int TimeoutMinutes { get; init; }
    public int Concurrency { get; init; } = ReviewParallelLimits.DefaultConcurrency;
    public int TokenBudget { get; init; }
    public TextWriter Output { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;
    public bool Verbose { get; init; }
    public Func<string, CancellationToken, Task<string>>? Complete { get; init; }
}

internal static class ExplainRunner
{
    public static async Task<int> RunAsync(ExplainRun run, CancellationToken cancellationToken)
    {
        if (!DiffSession.TryLoad(run.Target, run.Config, run.WorkingDirectory, out var loaded, out var loadError))
        {
            run.Error.WriteLine(loadError);
            return 1;
        }

        foreach (var note in loaded.Notes)
            run.Error.WriteLine(note);

        if (run.Preview)
        {
            run.Output.WriteLine(DiffSession.FormatPreview(
                loaded,
                "Explain",
                run.Agent,
                run.Concurrency,
                run.TimeoutMinutes,
                run.TokenBudget));
            return loaded.Plan is { Unsplit: false, Groups.Count: 0 } ? 1 : 0;
        }

        AgentSetup? setup = null;
        if (run.Complete is null)
        {
            if (!AgentSetupResolver.TryResolve(
                    run.Config,
                    run.Agent,
                    run.MaxRounds,
                    run.TimeoutMinutes,
                    run.WorkingDirectory,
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

        var extraNotes = new List<string>();
        var background = DiffSession.LimitBackground(run.Background, extraNotes);
        foreach (var note in extraNotes)
            run.Error.WriteLine(note);

        if (loaded.Plan is { Skipped.Count: > 0 })
        {
            foreach (var skipped in loaded.Plan.Skipped)
                run.Error.WriteLine(ReviewDiffPlanner.SkipWarning(skipped));
        }

        var label = ReviewDiffLoader.DiffLabel(loaded.Target, loaded.NameOnly);
        var model = setup?.Model ?? run.Config.Model;
        var mode = run.Agent ? "agent" : "no agent";
        run.Error.WriteLine($"Explaining {loaded.Description} with {model} ({mode})...");

        var exchange = VerboseOption.Log(run.Verbose, run.Config.ApiKey, run.Error);
        var client = setup is null || run.Agent ? null : AgentSetupResolver.CreateClient(setup, exchange);
        var directory = run.WorkingDirectory ?? Environment.CurrentDirectory;

        try
        {
            var composed = await ProseDiff.ComposeAsync(
                loaded,
                ExplainPrompt.Build(
                    label,
                    DiffSession.SingleBody(loaded),
                    background,
                    loaded.NameOnly,
                    loaded.Truncated,
                    run.Agent,
                    run.Json),
                group => ExplainPrompt.GroupNotes(
                    label,
                    DiffSession.Annotate(group.Diff, loaded.NameOnly),
                    GroupLabel(group),
                    background,
                    run.Agent),
                groupNotes => ExplainPrompt.Synthesize(label, groupNotes, background, run.Json),
                (prompt, ct) => CompleteAsync(run, setup, client, directory, loaded, exchange, prompt, ct),
                run.Concurrency,
                run.TokenBudget,
                run.Error,
                cancellationToken);

            if (!composed.ok)
            {
                run.Error.WriteLine("Error: " + composed.error);
                return 1;
            }

            if (run.Json)
            {
                if (!ExplainJson.TryNormalize(composed.text, out var json, out var jsonError))
                {
                    run.Error.WriteLine("Error: " + jsonError);
                    run.Error.WriteLine("Raw response:");
                    run.Error.WriteLine(Excerpt(composed.text));
                    return 1;
                }

                run.Output.WriteLine(json);
                return 0;
            }

            var prose = ModelText.FinishProse(composed.text);
            if (prose.Length == 0)
            {
                run.Error.WriteLine("Error: The model returned an empty explanation.");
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

    // Group notes stay prose when --format json, so they use the text check.
    // A plan is not an explanation in either case. JSON still has to be the object.
    internal static (Func<string, bool> IsComplete, string Incomplete, string Empty) Completion(bool json) =>
        json
            ? (ExplainJson.IsComplete, ExplainPrompt.JsonContinuation, ExplainPrompt.JsonEmptyContinuation)
            : (ProseAnswer.IsComplete, ExplainPrompt.Continuation, ExplainPrompt.EmptyContinuation);

    private static async Task<string> CompleteAsync(
        ExplainRun run,
        AgentSetup? setup,
        OpenAI.OpenAIClient? client,
        string directory,
        LoadedDiff loaded,
        ApiExchangeLog exchange,
        string prompt,
        CancellationToken cancellationToken)
    {
        var notes = prompt.StartsWith(ExplainPrompt.NotesLead, StringComparison.Ordinal);
        var json = run.Json && !notes;
        string text;
        if (run.Complete is not null)
        {
            text = await run.Complete(prompt, cancellationToken);
        }
        else
        {
            var (isComplete, incomplete, empty) = Completion(json);
            var request = run.Agent
                ? AgentSetupResolver.CreateRequest(
                    setup!,
                    directory,
                    ExplainPrompt.Instructions(
                        loaded.NameOnly,
                        setup!.Skills is { Directories.Count: > 0 },
                        json),
                    "aim-explain",
                    "Explains a git diff and can read files, search the repository, and load skills before answering.",
                    loaded.NameOnly,
                    ReviewAgentLimits.ToolRevision(loaded.Target),
                    run.Error,
                    isComplete,
                    incomplete,
                    empty,
                    exchange)
                : null;

            text = await ModelCall.InvokeAsync(
                run.Agent,
                request,
                client,
                setup!.Model,
                prompt,
                run.TimeoutMinutes,
                cancellationToken);
        }

        if (!json && ProseAnswer.IsPlanningStatus(text))
            throw new ProseIncompleteException("The model returned a plan instead of an explanation.", text);

        return text;
    }

    private static string GroupLabel(ReviewGroup group) =>
        $"{group.Label} ({group.Files.Count.ToString(CultureInfo.InvariantCulture)} {(group.Files.Count == 1 ? "file" : "files")})";

    private static string Excerpt(string raw)
    {
        var trimmed = raw.Trim();
        const int max = 2000;
        if (trimmed.Length <= max)
            return trimmed;

        return trimmed[..max] + "\n...";
    }
}
