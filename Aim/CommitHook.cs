using System.Text;

namespace Aim;

internal static class CommitHook
{
    public const string Marker = "aim-hook: prepare-commit-msg";
    public const string EnvVar = "AIM_COMMIT_HOOK";
    public const string HookFileName = "prepare-commit-msg";

    public static bool AllowsGitCommit(bool hook, string? env) =>
        !hook && env != "1";

    public static bool MessageAlreadyProvided(string? source, string? existing)
    {
        switch (source?.Trim())
        {
            case "message":
            case "commit":
            case "merge":
            case "squash":
            case "template":
                return true;
        }

        if (string.IsNullOrEmpty(existing))
            return false;

        foreach (var raw in existing.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            return true;
        }

        return false;
    }

    public static string Script =>
        """
        #!/bin/sh
        # aim-hook: prepare-commit-msg
        # Installed by `aim hook install`. Remove with `aim hook uninstall`.
        # Disable without uninstalling: chmod -x this file.
        # Skip when a message was already provided (git commit -m, amend, merge, squash, or a template).
        # A missing API key aborts the commit. This hook does not push and does not loop.

        if [ -n "${AIM_COMMIT_HOOK:-}" ]; then
          exit 0
        fi

        case "${2:-}" in
          message|commit|merge|squash|template)
            exit 0
            ;;
        esac

        if [ -f "$1" ]; then
          if grep -v -E '^[[:space:]]*(#|$)' "$1" | grep -q .; then
            exit 0
          fi
        fi

        if ! command -v aim >/dev/null 2>&1; then
          echo "aim: hook failed: 'aim' is not on PATH. Install aim, or run 'aim hook uninstall' to disable this hook." >&2
          exit 1
        fi

        export AIM_COMMIT_HOOK=1
        exec aim hook prepare --message-file "$1" --source "${2:-}"
        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    public static (bool ok, string message) Install(string? workingDirectory, bool force)
    {
        if (!TryHookPath(workingDirectory, out var path, out var error))
            return (false, error);

        if (File.Exists(path))
        {
            string current;
            try
            {
                current = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                return (false, $"Error: Could not read {path}: {ex.Message}");
            }

            if (!current.Contains(Marker, StringComparison.Ordinal) && !force)
            {
                return (false,
                    "Error: prepare-commit-msg already exists and was not installed by aim. Pass --force to replace it.");
            }
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                File.SetUnixFileMode(
                    path,
                    mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
        catch (Exception ex)
        {
            return (false, $"Error: Could not install the hook: {ex.Message}");
        }

        return (true, $"Installed prepare-commit-msg at {path}");
    }

    public static (bool ok, string message) Uninstall(string? workingDirectory)
    {
        if (!TryHookPath(workingDirectory, out var path, out var error))
            return (false, error);

        if (!File.Exists(path))
            return (false, "Error: No aim prepare-commit-msg hook is installed.");

        string current;
        try
        {
            current = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return (false, $"Error: Could not read {path}: {ex.Message}");
        }

        if (!current.Contains(Marker, StringComparison.Ordinal))
        {
            return (false,
                "Error: prepare-commit-msg was not installed by aim. Leaving it in place.");
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            return (false, $"Error: Could not remove the hook: {ex.Message}");
        }

        return (true, $"Removed {path}");
    }

    public static async Task<int> PrepareAsync(CommitHookRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.MessageFile))
        {
            request.Error.WriteLine("Error: --message-file is required.");
            return 1;
        }

        string existing = "";
        if (File.Exists(request.MessageFile))
        {
            try
            {
                existing = File.ReadAllText(request.MessageFile);
            }
            catch (Exception ex)
            {
                request.Error.WriteLine($"Error: Could not read the commit message file: {ex.Message}");
                return 1;
            }
        }

        if (MessageAlreadyProvided(request.Source, existing))
            return 0;

        if (string.IsNullOrWhiteSpace(request.Config.ApiKey))
        {
            request.Error.WriteLine("Error: OpenAI API key is required.");
            request.Error.WriteLine("Run 'aim config --set apikey=YOUR_KEY' to save it.");
            return 1;
        }

        var model = request.Config.Model?.Trim() ?? "";
        if (model.Length == 0)
        {
            request.Error.WriteLine("Error: No model configured. Set model.");
            return 1;
        }

        var (success, diff, error, nameOnly) = CommitMessage.LoadForCommit(
            request.Config,
            isAmend: false,
            request.WorkingDirectory,
            request.Error.WriteLine);
        if (!success)
        {
            request.Error.WriteLine($"Error running git diff: {error}");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(diff))
        {
            request.Error.WriteLine("aim: no staged changes; leaving the commit message unchanged.");
            return 0;
        }

        var diffLabel = nameOnly || request.Config.DiffNameOnly
            ? "Changed files (name only)"
            : "Git diff";
        var prompt = CommitMessage.Build(request.Config.MaxSubjectLength, diffLabel, diff, nameOnly);
        try
        {
            request.Error.WriteLine("Generating commit message...");
            var message = request.Generate is not null
                ? await request.Generate(prompt, cancellationToken)
                : await CommitMessage.GenerateAsync(
                    request.Config.ApiKey!,
                    string.IsNullOrWhiteSpace(request.Config.ApiEndpoint)
                        ? "https://api.openai.com/v1"
                        : request.Config.ApiEndpoint.Trim(),
                    model,
                    prompt,
                    cancellationToken,
                    VerboseOption.Log(request.Verbose, request.Config.ApiKey, request.Error));
            if (string.IsNullOrWhiteSpace(message))
            {
                request.Error.WriteLine("Failed to generate commit message");
                return 1;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(request.MessageFile));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(request.MessageFile, message.Trim() + "\n", new UTF8Encoding(false));
            request.Error.WriteLine("aim: wrote a commit message.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            request.Error.WriteLine("\nOperation was cancelled");
            return 1;
        }
        catch (Exception ex)
        {
            request.Error.WriteLine($"Error calling AI API: {ApiCallErrors.Format(ex)}");
            return 1;
        }
    }

    public static bool TryHookPath(string? workingDirectory, out string path, out string error)
    {
        path = "";
        var (rootOk, rootOutput, rootErr) = GitExecutor.RunGit(["rev-parse", "--show-toplevel"], workingDirectory);
        if (!rootOk || string.IsNullOrWhiteSpace(rootOutput))
        {
            error = string.IsNullOrWhiteSpace(rootErr) ? "Error: Not a git repository." : "Error: " + rootErr.Trim();
            return false;
        }

        var root = rootOutput.Trim();
        var baseDir = string.IsNullOrEmpty(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory;
        var (ok, output, err) = GitExecutor.RunGit(["rev-parse", "--git-path", "hooks"], baseDir);
        if (!ok || string.IsNullOrWhiteSpace(output))
        {
            error = string.IsNullOrWhiteSpace(err) ? "Error: Could not locate the git hooks directory." : "Error: " + err.Trim();
            return false;
        }

        var printed = output.Trim();
        var directory = Path.IsPathRooted(printed) ? printed : Path.GetFullPath(Path.Combine(baseDir, printed));
        path = Path.Combine(directory, HookFileName);
        error = "";
        return true;
    }
}

internal sealed class CommitHookRequest
{
    public required string MessageFile { get; init; }
    public string? Source { get; init; }
    public required ConfigManager.Config Config { get; init; }
    public string? WorkingDirectory { get; init; }
    public TextWriter Error { get; init; } = Console.Error;
    public bool Verbose { get; init; }
    public Func<string, CancellationToken, Task<string>>? Generate { get; init; }
}
