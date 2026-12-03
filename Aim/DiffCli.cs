using System.CommandLine;

namespace Aim;

internal static class DiffCli
{
    public static bool TryParseTarget(ParseResult parseResult, string? format, out ReviewTarget target, out string error)
    {
        var commitOption = parseResult.CommandResult.Command.Options.Single(option => option.Name == "--commit");
        var commitSpecified = parseResult.GetResult(commitOption) is { Implicit: false };
        return ReviewTarget.TryParse(
            parseResult.GetValue<string?>("--from"),
            parseResult.GetValue<string?>("--to"),
            parseResult.GetValue<string?>("--commit"),
            parseResult.GetValue<bool>("--branch"),
            parseResult.GetValue<bool>("--first-commit"),
            string.IsNullOrWhiteSpace(format) ? "text" : format,
            out target,
            out error,
            commitSpecified);
    }
}

internal sealed class DiffTargetOptions
{
    public required Option<string?> From { get; init; }
    public required Option<string?> To { get; init; }
    public required Option<string?> Commit { get; init; }
    public required Option<bool> Branch { get; init; }
    public required Option<bool> FirstCommit { get; init; }
    public required Option<bool> Preview { get; init; }
    public required Option<string?> Background { get; init; }
    public required Option<int?> Timeout { get; init; }
    public required Option<int?> Concurrency { get; init; }
    public required Option<int?> Budget { get; init; }

    public static DiffTargetOptions Add(Command command, string verb)
    {
        Option<string?> from = new("--from")
        {
            Description = $"Base ref for a triple-dot range to {verb} (changes on --to since it diverged from this ref). Requires --to.",
            HelpName = "ref"
        };
        Option<string?> to = new("--to")
        {
            Description = "Head ref for a triple-dot range. Requires --from.",
            HelpName = "ref"
        };
        Option<string?> commit = new("--commit")
        {
            Description = "Use the patch of one commit (SHA or ref). With no revision, uses the latest commit on HEAD (same as --commit HEAD). Cannot be combined with --from/--to.",
            HelpName = "rev",
            Arity = ArgumentArity.ZeroOrOne
        };
        Option<bool> branch = new("--branch")
        {
            Description = "Use HEAD against the default branch (triple-dot). Default branch is origin/HEAD, or else main, master, origin/main, origin/master. Not with --from, --to, or --commit."
        };
        Option<bool> firstCommit = new("--first-commit")
        {
            Description = "Use the oldest commit on HEAD that is not on the default branch. Not with --from, --to, --commit, or --branch."
        };
        Option<bool> preview = new("--preview")
        {
            Description = "Print the files and groups that would be sent, then exit. Does not call the model and does not need an API key."
        };
        Option<string?> background = new("--background")
        {
            Description = "Extra product context included in the prompt.",
            HelpName = "text"
        };
        Option<int?> timeout = new("--timeout")
        {
            Description = "Limit each model call to this many minutes (1-60), or pass 0 for no limit. Default: no limit. Does not read reviewtimeoutminutes.",
            HelpName = "minutes"
        };
        Option<int?> concurrency = new("--concurrency")
        {
            Description = "How many diff groups to send at the same time when a diff is split (1-32). Default: reviewconcurrency.",
            HelpName = "n"
        };
        Option<int?> budget = new("--max-tokens-budget")
        {
            Description = "Approximate token budget for all groups (diff characters / 4). The first group is always sent. Later groups are not started when the estimate would exceed this. Omit for no limit.",
            HelpName = "n"
        };

        command.Options.Add(from);
        command.Options.Add(to);
        command.Options.Add(commit);
        command.Options.Add(branch);
        command.Options.Add(firstCommit);
        command.Options.Add(preview);
        command.Options.Add(background);
        command.Options.Add(timeout);
        command.Options.Add(concurrency);
        command.Options.Add(budget);

        return new DiffTargetOptions
        {
            From = from,
            To = to,
            Commit = commit,
            Branch = branch,
            FirstCommit = firstCommit,
            Preview = preview,
            Background = background,
            Timeout = timeout,
            Concurrency = concurrency,
            Budget = budget
        };
    }
}

internal sealed class AgentFlagOptions
{
    public required Option<bool> Agent { get; init; }
    public required Option<bool> NoAgent { get; init; }
    public required Option<string?> MaxRounds { get; init; }

    public static AgentFlagOptions Add(Command command, string what)
    {
        Option<bool> agent = new("--agent")
        {
            Description = $"Use an agent that can read files, search the repository, and print a short status before answering. On by default. {what}",
            DefaultValueFactory = _ => true
        };
        Option<bool> noAgent = new("--no-agent")
        {
            Description = "Turn the agent off. The model does not read files, search, or load skills. Not with --agent."
        };
        Option<string?> maxRounds = new("--max-rounds")
        {
            Description = "Maximum agent tool rounds (1-40). Overrides maxreviewrounds. With --no-agent, a valid value is ignored after a note on stderr.",
            HelpName = "n"
        };

        command.Options.Add(agent);
        command.Options.Add(noAgent);
        command.Options.Add(maxRounds);
        return new AgentFlagOptions { Agent = agent, NoAgent = noAgent, MaxRounds = maxRounds };
    }
}
