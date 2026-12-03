namespace Aim;

internal sealed class LoadedDiff
{
    public required ReviewTarget Target { get; init; }
    public required string Diff { get; init; }
    public required bool NameOnly { get; init; }
    public required bool Truncated { get; init; }
    public required ReviewPlan? Plan { get; init; }
    public required string Description { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }

    public bool IsMultiGroup =>
        Plan is { Unsplit: false } && !NameOnly && Plan.Groups.Count > 1;
}

internal static class DiffSession
{
    public static bool TryLoad(
        ReviewTarget target,
        ConfigManager.Config config,
        string? workingDirectory,
        out LoadedDiff loaded,
        out string error)
    {
        loaded = null!;
        var notes = new List<string>();
        if (!DefaultBranchResolver.TryPrepare(target, workingDirectory, out var prepared, out var branchNote, out var prepareError))
        {
            error = prepareError;
            return false;
        }

        target = prepared;
        if (!string.IsNullOrEmpty(branchNote))
            notes.Add(branchNote);

        var nameOnly = config.DiffNameOnly;
        var (success, diff, diffError) = ReviewDiffLoader.Load(target, nameOnly, workingDirectory);
        if (!success)
        {
            error = FormatGitError(diffError);
            return false;
        }

        if (string.IsNullOrWhiteSpace(diff))
        {
            error = ReviewDiffLoader.EmptyMessage(target);
            return false;
        }

        var truncated = false;
        ReviewPlan? plan = null;
        if (nameOnly)
        {
            notes.Add("Note: diffnameonly is enabled. The model sees file names only.");
            if (config.MaxDiffChars > 0 && diff.Length > config.MaxDiffChars)
            {
                notes.Add(
                    $"Warning: Diff ({diff.Length} chars) exceeds maxdiffchars ({config.MaxDiffChars}). Truncating the file list.");
                diff = DiffLimiter.Limit(diff, config.MaxDiffChars).Text;
                truncated = true;
            }
        }
        else
        {
            plan = ReviewDiffPlanner.Plan(diff, new ReviewPlanOptions { MaxDiffChars = config.MaxDiffChars });
            if (!plan.Unsplit && plan.Groups.Count == 0)
            {
                foreach (var skipped in plan.Skipped)
                    notes.Add(ReviewDiffPlanner.SkipWarning(skipped));
                error = "Error: Every file exceeds the single-file size limit, so there is nothing to send.";
                if (notes.Count > 0)
                    error = string.Join('\n', notes) + "\n" + error;
                return false;
            }

            if (plan is { Unsplit: true } && config.MaxDiffChars > 0 && diff.Length > config.MaxDiffChars)
            {
                var rawLength = diff.Length;
                var fit = DiffLimiter.Fit(diff, config.MaxDiffChars);
                if (fit.NeedsNameOnlyFallback)
                {
                    notes.Add(
                        $"Warning: Diff ({rawLength} chars) exceeds maxdiffchars ({config.MaxDiffChars}). Falling back to file names only.");
                    (success, diff, diffError) = ReviewDiffLoader.Load(target, nameOnly: true, workingDirectory);
                    if (!success)
                    {
                        error = FormatGitError(diffError);
                        return false;
                    }

                    nameOnly = true;
                    plan = null;
                    if (config.MaxDiffChars > 0 && diff.Length > config.MaxDiffChars)
                    {
                        diff = DiffLimiter.Limit(diff, config.MaxDiffChars).Text;
                        truncated = true;
                    }
                }
                else
                {
                    var detail = fit.OmittedFiles > 0
                        ? $"Sending the leading patch content and omitting {fit.OmittedFiles} file patch(es)."
                        : "Sending a truncated prefix of the patch.";
                    notes.Add(
                        $"Warning: Diff ({rawLength} chars) exceeds maxdiffchars ({config.MaxDiffChars}). {detail}");
                    diff = fit.Text;
                    truncated = true;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(diff))
        {
            error = ReviewDiffLoader.EmptyMessage(target);
            return false;
        }

        loaded = new LoadedDiff
        {
            Target = target,
            Diff = diff,
            NameOnly = nameOnly,
            Truncated = truncated,
            Plan = plan,
            Description = ReviewDiffLoader.Describe(target),
            Notes = notes
        };
        error = "";
        return true;
    }

    public static string FormatPreview(
        LoadedDiff loaded,
        string subject,
        bool agent,
        int concurrency,
        int timeoutMinutes,
        int tokenBudget)
    {
        if (loaded.NameOnly || loaded.Plan is null)
        {
            return ReviewDiffPlanner.FormatNameOnlyPreview(
                loaded.Description,
                loaded.Diff,
                loaded.Truncated,
                subject);
        }

        return ReviewDiffPlanner.FormatPreview(
            loaded.Plan,
            loaded.Description,
            agent,
            concurrency,
            timeoutMinutes,
            tokenBudget,
            subject);
    }

    public static string SingleBody(LoadedDiff loaded)
    {
        var source = loaded.Diff;
        if (loaded.Plan is { Unsplit: false, SingleShot: false } && loaded.Plan.Groups.Count > 0)
            source = loaded.Plan.Groups[0].Diff;

        return MarkTruncation(Annotate(source, loaded.NameOnly), loaded.Truncated);
    }

    public static string Annotate(string diff, bool nameOnly) =>
        nameOnly ? diff : DiffAnnotator.Annotate(diff);

    public static string MarkTruncation(string body, bool truncated)
    {
        if (!truncated)
            return body;

        return body.TrimEnd('\r', '\n') + "\n\n[truncated: additional diff content was omitted]\n";
    }

    public static string? LimitBackground(string? background, ICollection<string> notes)
    {
        if (string.IsNullOrWhiteSpace(background))
            return null;

        if (background.Length > ReviewPrompt.MaxBackgroundChars)
        {
            notes.Add(
                $"Warning: --background exceeds {ReviewPrompt.MaxBackgroundChars} characters. Using the first {ReviewPrompt.MaxBackgroundChars}.");
            background = background[..ReviewPrompt.MaxBackgroundChars];
        }

        return background.Trim();
    }

    private static string FormatGitError(string diffError)
    {
        var detail = diffError.Trim();
        if (detail.Length == 0)
            detail = "git exited with a non-zero status.";

        if (detail.StartsWith("Error:", StringComparison.Ordinal))
            return detail;

        return $"Error running git diff: {detail}";
    }
}
