using Aim;

namespace Aim.Tests;

public class SuggestionApplyTests
{
    [Fact]
    public void PreviewShowsTheReplacementAndDoesNotWrite()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\nbeta\ngamma\n");
        var plan = SuggestionApplier.Plan(repo.Path, [Hunk("src/A.txt", 2, 2, "beta2")]);
        var preview = SuggestionApplier.FormatPreview(plan);

        Assert.Contains("src/A.txt", preview);
        Assert.Contains("- beta", preview);
        Assert.Contains("+ beta2", preview);
        Assert.Equal("alpha\nbeta\ngamma\n", repo.Read("src/A.txt"));

        var code = ApplyFlow.Run(Request(repo, planComments("src/A.txt", 2, 2, "beta2"), previewOnly: true));
        Assert.Equal(0, code);
        Assert.Equal("alpha\nbeta\ngamma\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void YesWritesTheCitedLines()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\nbeta\ngamma\n");
        var commits = new List<IReadOnlyList<string>>();
        var code = ApplyFlow.Run(Request(
            repo,
            [Hunk("src/A.txt", 2, 2, "beta2")],
            yes: true,
            committer: (root, paths) =>
            {
                commits.Add(paths);
                return (true, "");
            }));

        Assert.Equal(0, code);
        Assert.Equal("alpha\nbeta2\ngamma\n", repo.Read("src/A.txt"));
        Assert.Empty(commits);
    }

    [Fact]
    public void AppliesTwoNonOverlappingHunksFromTheBottom()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "a\nb\nc\nd\ne\n");
        var code = ApplyFlow.Run(Request(
            repo,
            [
                Hunk("src/A.txt", 5, 5, "E"),
                Hunk("src/A.txt", 1, 1, "A")
            ],
            yes: true));

        Assert.Equal(0, code);
        Assert.Equal("A\nb\nc\nd\nE\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void ReplacesOneLineWithSeveral()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "a\nb\nc\n");
        var code = ApplyFlow.Run(Request(repo, [Hunk("src/A.txt", 2, 2, "b1\nb2")], yes: true));

        Assert.Equal(0, code);
        Assert.Equal("a\nb1\nb2\nc\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void DecliningDoesNotWriteOrCommit()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\nbeta\n");
        var committed = false;
        var code = ApplyFlow.Run(Request(
            repo,
            [Hunk("src/A.txt", 1, 1, "ALPHA")],
            yes: false,
            input: new StringReader("n\n"),
            redirected: false,
            commit: true,
            committer: (_, _) =>
            {
                committed = true;
                return (true, "");
            }));

        Assert.Equal(1, code);
        Assert.False(committed);
        Assert.Equal("alpha\nbeta\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void NonInteractiveApplyWithoutYesDoesNotWrite()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        var error = new StringWriter();
        var code = ApplyFlow.Run(Request(
            repo,
            [Hunk("src/A.txt", 1, 1, "ALPHA")],
            yes: false,
            redirected: true,
            error: error));

        Assert.Equal(1, code);
        Assert.Contains("--yes", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("alpha\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void RejectsPathsOutsideTheRepository()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        var outside = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aim-outside-" + Guid.NewGuid().ToString("n"));
        var error = new StringWriter();
        var code = ApplyFlow.Run(new ApplyRequest
        {
            Comments =
            [
                Hunk("../" + System.IO.Path.GetFileName(outside), 1, 1, "pwned"),
                Hunk("/etc/passwd", 1, 1, "nope"),
                Hunk(".git/config", 1, 1, "nope"),
                Hunk("src/Missing.txt", 1, 1, "nope")
            ],
            WorkingDirectory = repo.Path,
            Yes = true,
            Output = error,
            Error = error,
            Preview = error
        });

        Assert.Equal(1, code);
        Assert.False(File.Exists(outside));
        Assert.Contains("Skipped", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("alpha\n", repo.Read("src/A.txt"));
        var gitConfig = File.ReadAllText(System.IO.Path.Combine(repo.Path, ".git", "config"));
        Assert.DoesNotContain("nope", gitConfig, StringComparison.Ordinal);
    }

    [Fact]
    public void SkipsOverlappingAndOutOfRangeSuggestions()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "a\nb\nc\n");
        var code = ApplyFlow.Run(Request(
            repo,
            [
                Hunk("src/A.txt", 1, 2, "A"),
                Hunk("src/A.txt", 2, 2, "B"),
                Hunk("src/A.txt", 9, 9, "Z")
            ],
            yes: true));

        Assert.Equal(0, code);
        Assert.Equal("A\nc\n", repo.Read("src/A.txt"));
    }

    [Fact]
    public void SkipsASymlinkThatLeavesTheRepository()
    {
        using var repo = new TempGitRepo();
        var outside = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aim-link-" + Guid.NewGuid().ToString("n"));
        File.WriteAllText(outside, "secret\n");
        try
        {
            File.CreateSymbolicLink(System.IO.Path.Combine(repo.Path, "link.txt"), outside);
            var code = ApplyFlow.Run(Request(repo, [Hunk("link.txt", 1, 1, "pwned")], yes: true));
            Assert.Equal(1, code);
            Assert.Equal("secret\n", File.ReadAllText(outside));
        }
        finally
        {
            if (File.Exists(outside))
                File.Delete(outside);
        }
    }

    [Fact]
    public void SkipsBinaryFiles()
    {
        using var repo = new TempGitRepo();
        var full = System.IO.Path.Combine(repo.Path, "blob.bin");
        File.WriteAllBytes(full, [0x00, 0x01, 0x02]);
        var code = ApplyFlow.Run(Request(repo, [Hunk("blob.bin", 1, 1, "text")], yes: true));

        Assert.Equal(1, code);
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02 }, File.ReadAllBytes(full));
    }

    [Fact]
    public void CommitFlagCreatesALocalFixupAndDoesNotPush()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        repo.Git("commit", "-m", "init");
        repo.Write("src/A.txt", "alpha\nbeta\n");

        var seen = new List<IReadOnlyList<string>>();
        var code = ApplyFlow.Run(Request(
            repo,
            [Hunk("src/A.txt", 2, 2, "BETA")],
            yes: true,
            commit: true,
            committer: (root, paths) =>
            {
                var result = SuggestionCommit.Create(root, paths, (args, directory) =>
                {
                    seen.Add(args.ToArray());
                    return GitExecutor.RunGit(args, directory);
                });
                return result;
            }));

        Assert.Equal(0, code);
        Assert.Equal("alpha\nBETA\n", repo.Read("src/A.txt"));
        foreach (var args in seen)
        {
            Assert.DoesNotContain(args, arg => arg is "push" or "--force" or "-f" or "--force-with-lease");
            Assert.DoesNotContain(args, arg => arg is "--amend" or "-a");
        }

        var commit = seen.Single(args => args.Count >= 1 && args[0] == "commit");
        Assert.Equal(["commit", "-m", SuggestionCommit.Message], commit);
        var (ok, subject, err) = repo.GitRaw("log", "-1", "--format=%s");
        Assert.True(ok, err);
        Assert.Equal(SuggestionCommit.Message, subject.Trim());
        var (statusOk, status, statusErr) = repo.GitRaw("status", "--porcelain");
        Assert.True(statusOk, statusErr);
        Assert.Equal("", status);
        var (remoteOk, remote, _) = repo.GitRaw("remote");
        Assert.True(remoteOk);
        Assert.Equal("", remote.Trim());
    }

    [Fact]
    public void CommitRefusesWhenTheIndexAlreadyHasStagedChanges()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        repo.Git("commit", "-m", "init");
        repo.Write("src/B.txt", "other\n");
        repo.Git("add", "src/B.txt");
        repo.Write("src/A.txt", "alpha\nbeta\n");

        var error = new StringWriter();
        var code = ApplyFlow.Run(Request(
            repo,
            [Hunk("src/A.txt", 2, 2, "BETA")],
            yes: true,
            commit: true,
            error: error));

        Assert.Equal(1, code);
        Assert.Contains("staged changes", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Nothing was pushed", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("alpha\nBETA\n", repo.Read("src/A.txt"));
        var (ok, subject, err) = repo.GitRaw("log", "-1", "--format=%s");
        Assert.True(ok, err);
        Assert.Equal("init", subject.Trim());
    }

    [Fact]
    public void ReadsReviewJsonWithoutCallingTheModel()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\nbeta\n");
        var json = ReviewFormatter.ToJson(
        [
            Hunk("src/A.txt", 2, 2, "beta2")
        ]);

        Assert.True(SuggestionApplier.TryRead(json, out var comments, out var error), error);
        var output = new StringWriter();
        var code = ApplyFlow.Run(new ApplyRequest
        {
            Comments = comments,
            WorkingDirectory = repo.Path,
            Yes = true,
            Output = output,
            Error = new StringWriter(),
            Preview = output
        });

        Assert.Equal(0, code);
        Assert.Equal("alpha\nbeta2\n", repo.Read("src/A.txt"));
        Assert.Contains("beta2", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewApplyFlagsAreDocumentedAndExclusive()
    {
        var review = new ReviewCommand();
        var apply = Assert.Single(review.Options, option => option.Name == "--apply");
        Assert.Contains("suggestion_code", apply.Description, StringComparison.Ordinal);
        Assert.Contains("Does not push", apply.Description, StringComparison.Ordinal);
        var yes = Assert.Single(review.Options, option => option.Name == "--yes");
        Assert.Contains("--apply", yes.Description, StringComparison.Ordinal);
        var commit = Assert.Single(review.Options, option => option.Name == "--commit-suggestions");
        Assert.Contains("fixup: apply review suggestions", commit.Description, StringComparison.Ordinal);
        Assert.Contains("Does not amend", commit.Description, StringComparison.Ordinal);

        Assert.False(ReviewCommand.TryValidateApply(preview: true, apply: true, yes: false, commitSuggestions: false, out var error));
        Assert.Contains("--preview", error, StringComparison.Ordinal);
        Assert.False(ReviewCommand.TryValidateApply(false, false, true, false, out error));
        Assert.Contains("--apply", error, StringComparison.Ordinal);
        Assert.True(ReviewCommand.TryValidateApply(false, true, true, true, out error), error);
    }

    private static ApplyRequest Request(
        TempGitRepo repo,
        IReadOnlyList<ReviewComment> comments,
        bool previewOnly = false,
        bool yes = false,
        bool redirected = false,
        bool commit = false,
        TextReader? input = null,
        TextWriter? error = null,
        Func<string, IReadOnlyList<string>, (bool ok, string commitError)>? committer = null) =>
        new()
        {
            Comments = comments,
            WorkingDirectory = repo.Path,
            PreviewOnly = previewOnly,
            Yes = yes,
            Commit = commit,
            InputRedirected = redirected,
            Input = input ?? new StringReader(""),
            Output = new StringWriter(),
            Error = error ?? new StringWriter(),
            Preview = new StringWriter(),
            Committer = committer
        };

    private static IReadOnlyList<ReviewComment> planComments(string path, int start, int end, string suggestion) =>
        [Hunk(path, start, end, suggestion)];

    private static ReviewComment Hunk(string path, int start, int end, string suggestion) => new()
    {
        Path = path,
        StartLine = start,
        EndLine = end,
        Severity = "high",
        Category = "bug",
        Content = "Replace the cited lines.",
        SuggestionCode = suggestion
    };
}
