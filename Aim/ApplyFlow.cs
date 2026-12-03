namespace Aim;

internal sealed class ApplyRequest
{
    public required IReadOnlyList<ReviewComment> Comments { get; init; }
    public string? WorkingDirectory { get; init; }
    public bool PreviewOnly { get; init; }
    public bool Yes { get; init; }
    public bool Commit { get; init; }
    public bool InputRedirected { get; init; }
    public bool NoSuggestionsAreError { get; init; }
    public TextReader Input { get; init; } = Console.In;
    public TextWriter Output { get; init; } = Console.Out;
    public TextWriter Error { get; init; } = Console.Error;
    public TextWriter? Preview { get; init; }
    public Func<string, IReadOnlyList<string>, (bool ok, string error)>? Committer { get; init; }
}

internal static class ApplyFlow
{
    public static int Run(ApplyRequest request)
    {
        var (rootOk, root, rootError) = FindRoot(request.WorkingDirectory);
        if (!rootOk)
        {
            request.Error.WriteLine(rootError);
            return 1;
        }

        var withSuggestions = 0;
        foreach (var comment in request.Comments)
        {
            if (!string.IsNullOrWhiteSpace(comment.SuggestionCode))
                withSuggestions++;
        }

        if (withSuggestions == 0)
        {
            request.Error.WriteLine("No suggestion_code to apply.");
            return request.NoSuggestionsAreError ? 1 : 0;
        }

        var plan = SuggestionApplier.Plan(root, request.Comments);
        var preview = SuggestionApplier.FormatPreview(plan);
        (request.Preview ?? request.Output).WriteLine(preview);

        if (request.PreviewOnly)
        {
            if (!plan.HasWork && plan.Files.Count == 0)
            {
                request.Error.WriteLine("Error: No suggestion could be applied.");
                return 1;
            }

            return 0;
        }

        if (!plan.HasWork)
        {
            request.Error.WriteLine(plan.Files.Count == 0
                ? "Error: No suggestion could be applied."
                : "Suggestions already match the worktree.");
            return plan.Files.Count == 0 ? 1 : 0;
        }

        if (!Confirm(request))
            return 1;

        var written = SuggestionApplier.Write(plan);
        foreach (var error in written.Errors)
            request.Error.WriteLine("Error: " + error);

        if (written.Written.Count == 0)
        {
            request.Error.WriteLine(written.Errors.Count == 0
                ? "Error: No suggestion could be applied."
                : "Error: Suggestions were not written.");
            return 1;
        }

        request.Error.WriteLine(
            $"Applied {written.Written.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} file(s).");
        if (plan.Skipped.Count > 0)
        {
            request.Error.WriteLine(
                $"Skipped {plan.Skipped.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} suggestion(s).");
        }

        if (!request.Commit)
            return written.Errors.Count == 0 ? 0 : 1;

        var commit = request.Committer ?? SuggestionCommit.Create;
        var (commitOk, commitError) = commit(root, written.Written);
        if (!commitOk)
        {
            request.Error.WriteLine(commitError);
            request.Error.WriteLine("The applied edits are in the worktree. Nothing was pushed.");
            return 1;
        }

        request.Error.WriteLine($"Created a local commit: {SuggestionCommit.Message}");
        request.Error.WriteLine("Nothing was pushed.");
        return written.Errors.Count == 0 ? 0 : 1;
    }

    private static bool Confirm(ApplyRequest request)
    {
        if (request.Yes)
        {
            request.Error.WriteLine("Applying suggestions (--yes). Nothing will be pushed.");
            return true;
        }

        if (request.InputRedirected)
        {
            request.Error.WriteLine(
                "Error: Refusing to modify the worktree without --yes when standard input is not a terminal.");
            return false;
        }

        request.Error.Write("Apply these suggestions to the worktree? [y/N] ");
        var answer = request.Input.ReadLine();
        if (answer is not null && (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
                                    answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
            return true;

        request.Error.WriteLine("Not applied.");
        return false;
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
