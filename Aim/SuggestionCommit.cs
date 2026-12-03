namespace Aim;

internal static class SuggestionCommit
{
    public const string Message = "fixup: apply review suggestions";

    public static (bool ok, string error) Create(string repoRoot, IReadOnlyList<string> relativePaths) =>
        Create(repoRoot, relativePaths, static (args, directory) => GitExecutor.RunGit(args, directory));

    public static (bool ok, string error) Create(
        string repoRoot,
        IReadOnlyList<string> relativePaths,
        Func<IReadOnlyList<string>, string?, (bool ok, string output, string error)> git)
    {
        if (relativePaths.Count == 0)
            return (false, "Error: No files to commit.");

        foreach (var args in relativePaths)
        {
            if (args.Contains('\0') || args.StartsWith('-'))
                return (false, "Error: Refusing to commit a path that is not a repo-relative file.");
        }

        var (stagedOk, staged, stagedErr) = git(["diff", "--cached", "--name-only"], repoRoot);
        if (!stagedOk)
        {
            return (false, string.IsNullOrWhiteSpace(stagedErr)
                ? "Error: git diff --cached failed."
                : stagedErr.Trim());
        }

        if (!string.IsNullOrWhiteSpace(staged))
        {
            return (false,
                "Error: The index already has staged changes. Refusing to commit. The applied edits are still in the worktree.");
        }

        var add = new List<string> { "add", "--" };
        add.AddRange(relativePaths);
        var (addOk, _, addErr) = git(add, repoRoot);
        if (!addOk)
        {
            return (false, string.IsNullOrWhiteSpace(addErr)
                ? "Error: git add failed."
                : addErr.Trim());
        }

        var (commitOk, _, commitErr) = git(["commit", "-m", Message], repoRoot);
        if (!commitOk)
        {
            return (false, string.IsNullOrWhiteSpace(commitErr)
                ? "Error: git commit failed."
                : commitErr.Trim());
        }

        return (true, "");
    }
}
