using System.Diagnostics;
using Aim;

namespace Aim.Tests;

public class CommitHookTests
{
    [Fact]
    public void InstallAndUninstallAMarkedHook()
    {
        using var repo = new TempGitRepo();
        var (ok, message) = CommitHook.Install(repo.Path, force: false);
        Assert.True(ok, message);
        Assert.True(CommitHook.TryHookPath(repo.Path, out var path, out var error), error);
        var script = File.ReadAllText(path);
        Assert.Contains(CommitHook.Marker, script, StringComparison.Ordinal);
        Assert.Contains("AIM_COMMIT_HOOK", script, StringComparison.Ordinal);
        Assert.Contains("message|commit|merge|squash|template", script, StringComparison.Ordinal);
        Assert.DoesNotContain("git push", script, StringComparison.Ordinal);
        Assert.Contains("exec aim hook prepare", script, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
        }

        var (againOk, againMessage) = CommitHook.Install(repo.Path, force: false);
        Assert.True(againOk, againMessage);

        var (removedOk, removed) = CommitHook.Uninstall(repo.Path);
        Assert.True(removedOk, removed);
        Assert.False(File.Exists(path));

        var (missingOk, missing) = CommitHook.Uninstall(repo.Path);
        Assert.False(missingOk);
        Assert.Contains("No aim", missing, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallDoesNotReplaceAForeignHookUnlessForced()
    {
        using var repo = new TempGitRepo();
        Assert.True(CommitHook.TryHookPath(repo.Path, out var path, out var error), error);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\necho foreign\n");

        var (ok, message) = CommitHook.Install(repo.Path, force: false);
        Assert.False(ok);
        Assert.Contains("--force", message, StringComparison.Ordinal);
        Assert.Equal("#!/bin/sh\necho foreign\n", File.ReadAllText(path));

        var (uninstallOk, uninstall) = CommitHook.Uninstall(repo.Path);
        Assert.False(uninstallOk);
        Assert.Contains("was not installed by aim", uninstall, StringComparison.Ordinal);
        Assert.Equal("#!/bin/sh\necho foreign\n", File.ReadAllText(path));

        var (forcedOk, forced) = CommitHook.Install(repo.Path, force: true);
        Assert.True(forcedOk, forced);
        Assert.Contains(CommitHook.Marker, File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void HookScriptSkipsProvidedMessagesAndFailsClearlyWithoutAim()
    {
        using var repo = new TempGitRepo();
        Assert.True(CommitHook.Install(repo.Path, false).ok);
        Assert.True(CommitHook.TryHookPath(repo.Path, out var path, out var error), error);
        var message = System.IO.Path.Combine(repo.Path, "COMMIT_EDITMSG");
        File.WriteAllText(message, "Keep this message\n");

        var skipped = RunHook(path, message, "message");
        Assert.Equal(0, skipped.Code);
        Assert.Equal("Keep this message\n", File.ReadAllText(message));

        File.WriteAllText(message, "# comment only\n");
        var missing = RunHook(path, message, "");
        Assert.Equal(1, missing.Code);
        Assert.Contains("not on PATH", missing.Error, StringComparison.Ordinal);
        Assert.Equal("# comment only\n", File.ReadAllText(message));
    }

    [Theory]
    [InlineData("message", "")]
    [InlineData("commit", "")]
    [InlineData("merge", "")]
    [InlineData("squash", "")]
    [InlineData("template", "")]
    [InlineData("", "Fix the parser\n")]
    [InlineData("", "# only a comment\n\n")]
    public void MessageAlreadyProvidedMatchesTheHook(string source, string existing)
    {
        var provided = source is not "" || !existing.StartsWith('#');
        if (source is "" && existing.StartsWith('#'))
            provided = false;
        Assert.Equal(provided, CommitHook.MessageAlreadyProvided(source, existing));
    }

    [Fact]
    public async Task PrepareDoesNotCallTheModelWhenAMessageExistsOrTheKeyIsMissing()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var message = System.IO.Path.Combine(repo.Path, "COMMIT_EDITMSG");
        File.WriteAllText(message, "Already written\n");
        var called = false;
        var code = await CommitHook.PrepareAsync(new CommitHookRequest
        {
            MessageFile = message,
            Source = "",
            Config = new ConfigManager.Config { ApiKey = null },
            WorkingDirectory = repo.Path,
            Error = new StringWriter(),
            Generate = (_, _) =>
            {
                called = true;
                return Task.FromResult("Should not run");
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.False(called);
        Assert.Equal("Already written\n", File.ReadAllText(message));

        File.WriteAllText(message, "# comments\n");
        var error = new StringWriter();
        code = await CommitHook.PrepareAsync(new CommitHookRequest
        {
            MessageFile = message,
            Source = "",
            Config = new ConfigManager.Config { ApiKey = "  ", Model = "gpt-4o" },
            WorkingDirectory = repo.Path,
            Error = error,
            Generate = (_, _) =>
            {
                called = true;
                return Task.FromResult("Should not run");
            }
        }, CancellationToken.None);

        Assert.Equal(1, code);
        Assert.False(called);
        Assert.Contains("API key is required", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("# comments\n", File.ReadAllText(message));
        var (logOk, _, _) = repo.GitRaw("rev-parse", "HEAD");
        Assert.False(logOk);
    }

    [Fact]
    public async Task PrepareWritesTheGeneratedMessageAndDoesNotCommit()
    {
        using var repo = new TempGitRepo();
        repo.Write("src/A.txt", "alpha\n");
        repo.Git("add", "src/A.txt");
        var message = System.IO.Path.Combine(repo.Path, "COMMIT_EDITMSG");
        var error = new StringWriter();
        var code = await CommitHook.PrepareAsync(new CommitHookRequest
        {
            MessageFile = message,
            Source = "",
            Config = new ConfigManager.Config { ApiKey = "test", Model = "gpt-4o", MaxSubjectLength = 72 },
            WorkingDirectory = repo.Path,
            Error = error,
            Generate = (prompt, _) =>
            {
                Assert.Contains("imperative mood", prompt, StringComparison.Ordinal);
                return Task.FromResult("Fix the parser\n");
            }
        }, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal("Fix the parser\n", File.ReadAllText(message));
        Assert.Contains("wrote a commit message", error.ToString(), StringComparison.Ordinal);
        var (logOk, _, _) = repo.GitRaw("rev-parse", "HEAD");
        Assert.False(logOk);
    }

    [Fact]
    public async Task HookFlagsDoNotCommitAndAreExclusive()
    {
        Assert.False(CommitHook.AllowsGitCommit(hook: true, env: null));
        Assert.False(CommitHook.AllowsGitCommit(hook: false, env: "1"));
        Assert.True(CommitHook.AllowsGitCommit(hook: false, env: null));

        var commit = new CommitCommand();
        var hook = Assert.Single(commit.Options, option => option.Name == "--hook");
        Assert.Contains("do not run git commit", hook.Description, StringComparison.Ordinal);
        Assert.Contains("Does not push", hook.Description, StringComparison.Ordinal);

        using var capture = CliCapture.Hold();
        var root = new System.CommandLine.RootCommand { new CommitCommand() };
        var code = await root.Parse(["commit", "--hook", "--all"]).InvokeAsync();
        Assert.Equal(1, code);
        Assert.Contains("--all", capture.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CommitPromptKeepsTheImperativeRules()
    {
        var prompt = CommitMessage.Build(72, "Git diff", "diff --git a/a b/a\n", nameOnlyFallback: false);
        Assert.Contains("imperative mood", prompt, StringComparison.Ordinal);
        Assert.Contains("Fix bug", prompt, StringComparison.Ordinal);
        Assert.Contains("under 72 characters", prompt, StringComparison.Ordinal);
        Assert.Contains("Git diff:", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Only file names are available", prompt, StringComparison.Ordinal);

        var names = CommitMessage.Build(40, "Changed files (name only)", "a.cs\n", nameOnlyFallback: true);
        Assert.Contains("Only file names are available", names, StringComparison.Ordinal);
    }

    private static (int Code, string Error) RunHook(string hookPath, string messageFile, string source)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(hookPath);
        psi.ArgumentList.Add(messageFile);
        psi.ArgumentList.Add(source);
        psi.Environment["PATH"] = "/usr/bin:/bin";
        psi.Environment["AIM_COMMIT_HOOK"] = "";
        using var process = Process.Start(psi);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderr);
    }
}
