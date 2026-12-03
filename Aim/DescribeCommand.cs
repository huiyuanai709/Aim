using System.CommandLine;
using System.Globalization;
using OpenAI;

namespace Aim;

public sealed class DescribeCommand : Command
{
    public DescribeCommand() : base(
        "describe",
        "Write a pull request description, changelog entry, or release notes from a git diff. Defaults to staged changes. One document is printed. The review agent is not used.")
    {
        var target = DiffTargetOptions.Add(this, "describe");
        Option<string> kindOption = new("--kind")
        {
            Description = "Document to write: pr (pull request description), changelog (one changelog entry), or release (release notes).",
            HelpName = "pr|changelog|release",
            DefaultValueFactory = _ => "pr"
        };
        Options.Add(kindOption);

        SetAction(async (parseResult, cancellationToken) =>
        {
            if (!DescribeKindParser.TryParse(parseResult.GetValue(kindOption), out var kind, out var kindError))
            {
                Console.Error.WriteLine(kindError);
                return 1;
            }

            if (!DiffCli.TryParseTarget(parseResult, "text", out var parsedTarget, out var targetError))
            {
                Console.Error.WriteLine(targetError);
                return 1;
            }

            if (!TryResolveLimits(parseResult, target, out var concurrency, out var timeoutMinutes, out var tokenBudget, out var limitError))
            {
                Console.Error.WriteLine(limitError);
                return 1;
            }

            return await DescribeRunner.RunAsync(new DescribeRun
            {
                Target = parsedTarget,
                Kind = kind,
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

    internal static bool TryResolveLimits(
        ParseResult parseResult,
        DiffTargetOptions target,
        out int concurrency,
        out int timeoutMinutes,
        out int tokenBudget,
        out string error)
    {
        var config = ConfigManager.LoadConfig();
        if (!ReviewParallelLimits.TryResolveConcurrency(
                parseResult.GetValue(target.Concurrency),
                config.ReviewConcurrency,
                out concurrency,
                out var concurrencyNote,
                out error))
        {
            timeoutMinutes = 0;
            tokenBudget = 0;
            return false;
        }

        if (!ReviewParallelLimits.TryResolveTimeout(
                parseResult.GetValue(target.Timeout),
                0,
                out timeoutMinutes,
                out _,
                out error))
        {
            tokenBudget = 0;
            return false;
        }

        if (!ReviewParallelLimits.TryResolveBudget(parseResult.GetValue(target.Budget), out tokenBudget, out error))
            return false;

        if (!string.IsNullOrEmpty(concurrencyNote))
            Console.Error.WriteLine(concurrencyNote);

        error = "";
        return true;
    }
}

internal sealed class DescribeRun
{
    public required ReviewTarget Target { get; init; }
    public required DescribeKind Kind { get; init; }
    public required ConfigManager.Config Config { get; init; }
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

internal static class DescribeRunner
{
    public static async Task<int> RunAsync(DescribeRun run, CancellationToken cancellationToken)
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
                "Describe",
                agent: false,
                run.Concurrency,
                run.TimeoutMinutes,
                run.TokenBudget));
            return loaded.Plan is { Unsplit: false, Groups.Count: 0 } ? 1 : 0;
        }

        if (run.Complete is null && string.IsNullOrWhiteSpace(run.Config.ApiKey))
        {
            run.Error.WriteLine("Error: OpenAI API key is required.");
            run.Error.WriteLine("Run 'aim config --set apikey=YOUR_KEY' to save it.");
            return 1;
        }

        var model = run.Config.Model?.Trim() ?? "";
        if (run.Complete is null && model.Length == 0)
        {
            run.Error.WriteLine("Error: No model configured. Set model.");
            return 1;
        }

        var notes = new List<string>();
        var background = DiffSession.LimitBackground(run.Background, notes);
        foreach (var note in notes)
            run.Error.WriteLine(note);

        if (loaded.Plan is { Skipped.Count: > 0 })
        {
            foreach (var skipped in loaded.Plan.Skipped)
                run.Error.WriteLine(ReviewDiffPlanner.SkipWarning(skipped));
        }

        var label = ReviewDiffLoader.DiffLabel(loaded.Target, loaded.NameOnly);
        var kindName = DescribeKindParser.Name(run.Kind);
        run.Error.WriteLine(
            $"Writing a {DocumentName(run.Kind)} for {loaded.Description} with {(model.Length == 0 ? "the model" : model)}...");

        var endpoint = string.IsNullOrWhiteSpace(run.Config.ApiEndpoint)
            ? "https://api.openai.com/v1"
            : run.Config.ApiEndpoint.Trim();
        OpenAIClient? client = null;
        if (run.Complete is null)
        {
            client = ReviewChat.CreateClient(
                run.Config.ApiKey!,
                endpoint,
                ReviewChat.NetworkTimeoutFor(ReviewParallelLimits.CancellationTimeout(run.TimeoutMinutes)),
                VerboseOption.Log(run.Verbose, run.Config.ApiKey, run.Error));
        }

        try
        {
            var composed = await ProseDiff.ComposeAsync(
                loaded,
                DescribePrompt.Build(run.Kind, label, DiffSession.SingleBody(loaded), background, loaded.NameOnly, loaded.Truncated),
                group => DescribePrompt.GroupNotes(
                    run.Kind,
                    label,
                    DiffSession.Annotate(group.Diff, loaded.NameOnly),
                    GroupLabel(group),
                    background),
                groupNotes => DescribePrompt.Synthesize(run.Kind, label, groupNotes, background),
                async (prompt, ct) =>
                {
                    if (run.Complete is not null)
                        return await run.Complete(prompt, ct);

                    return await ModelCall.InvokeAsync(
                        agent: false,
                        agentRequest: null,
                        client,
                        model,
                        prompt,
                        run.TimeoutMinutes,
                        ct);
                },
                run.Concurrency,
                run.TokenBudget,
                run.Error,
                cancellationToken);

            if (!composed.ok)
            {
                run.Error.WriteLine("Error: " + composed.error);
                return 1;
            }

            var document = ModelText.FinishProse(composed.text);
            if (document.Length == 0)
            {
                run.Error.WriteLine("Error: The model returned an empty document.");
                return 1;
            }

            run.Output.Write(document);
            return 0;
        }
        catch (OperationCanceledException)
        {
            run.Error.WriteLine("\nOperation was cancelled");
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

        static string DocumentName(DescribeKind kind) => kind switch
        {
            DescribeKind.Changelog => "changelog entry",
            DescribeKind.Release => "release notes",
            _ => "pull request description"
        };
    }

    private static string GroupLabel(ReviewGroup group) =>
        $"{group.Label} ({group.Files.Count.ToString(CultureInfo.InvariantCulture)} {(group.Files.Count == 1 ? "file" : "files")})";
}
