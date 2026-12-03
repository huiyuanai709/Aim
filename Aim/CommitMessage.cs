namespace Aim;

internal static class CommitMessage
{
    public static string Build(int maxSubjectLength, string diffLabel, string diff, bool nameOnlyFallback) =>
        $@"You are a helpful assistant that generates concise, semantic commit messages based on Git diff.
Rules:
- Keep it under {maxSubjectLength} characters for the subject line.
- Use imperative mood (e.g., 'Fix bug' not 'Fixed bug').
- Reference issues if mentioned in diff.
- Structure: Subject line Body if needed.
{(nameOnlyFallback ? "- Only file names are available; infer the commit scope from paths." : "")}

{diffLabel}:
{diff}

Generate only the commit message, nothing else.";

    public static (bool success, string diff, string error, bool nameOnlyFallback) LoadForCommit(
        ConfigManager.Config config,
        bool isAmend,
        string? workingDirectory,
        Action<string>? warn)
    {
        var (success, diff, error) = LoadDiff(isAmend, config.DiffNameOnly, workingDirectory);
        if (!success || string.IsNullOrWhiteSpace(diff))
            return (success, diff, error, false);

        if (!config.DiffNameOnly && config.MaxDiffChars > 0 && diff.Length > config.MaxDiffChars)
        {
            warn?.Invoke(
                $"Warning: Diff ({diff.Length} chars) exceeds maxdiffchars ({config.MaxDiffChars}). " +
                "Falling back to file names only.");
            var fallback = LoadDiff(isAmend, nameOnly: true, workingDirectory);
            return (fallback.success, fallback.output, fallback.error, true);
        }

        return (success, diff, error, false);
    }

    public static Task<string> GenerateAsync(
        string apiKey,
        string endpoint,
        string model,
        string prompt,
        CancellationToken cancellationToken,
        ApiExchangeLog? log = null)
    {
        var openAI = AimChat.CreateClient(apiKey, endpoint, networkTimeout: null, log ?? ApiExchangeLog.Silent(apiKey));
        return AimChat.CompleteAsync(openAI, model, prompt, cancellationToken);
    }

    public static (bool success, string output, string error) LoadDiff(bool isAmend, bool nameOnly, string? workingDirectory = null)
    {
        if (workingDirectory is null)
            return LoadDiffHere(isAmend, nameOnly);

        var args = new List<string> { "diff", "--cached" };
        if (nameOnly)
            args.Add("--name-only");
        var (success, diff, error) = GitExecutor.RunGit(args, workingDirectory);
        if (!isAmend)
            return (success, diff, error);

        var show = new List<string> { "show", "--pretty=format:" };
        if (nameOnly)
            show.Add("--name-only");
        var (amendSuccess, amendOutput, amendError) = GitExecutor.RunGit(show, workingDirectory);
        if (!amendSuccess)
            return (false, diff + amendOutput, amendError);

        return (success, diff + amendOutput, error);
    }

    private static (bool success, string output, string error) LoadDiffHere(bool isAmend, bool nameOnly)
    {
        var gitArgs = "diff --cached";
        if (nameOnly)
            gitArgs += " --name-only";

        var (success, diff, error) = GitExecutor.RunGitCommand(gitArgs);
        if (!isAmend)
            return (success, diff, error);

        gitArgs = "show --pretty=format:";
        if (nameOnly)
            gitArgs += " --name-only";

        var (amendSuccess, amendOutput, amendError) = GitExecutor.RunGitCommand(gitArgs);
        diff += amendOutput;
        if (!amendSuccess)
            return (false, diff, amendError);

        return (success, diff, error);
    }
}
