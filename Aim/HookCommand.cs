using System.CommandLine;

namespace Aim;

public sealed class HookCommand : Command
{
    public HookCommand() : base(
        "hook",
        "Install or remove a prepare-commit-msg hook that fills an empty commit message with aim. The hook skips when a message was already provided, does not loop, and does not push.")
    {
        Subcommands.Add(new HookInstallCommand());
        Subcommands.Add(new HookUninstallCommand());
        Subcommands.Add(new HookPrepareCommand());
    }
}

public sealed class HookInstallCommand : Command
{
    public HookInstallCommand() : base("install", "Install prepare-commit-msg in this repository. Refuses to replace a hook aim did not write unless --force is set.")
    {
        Option<bool> force = new("--force")
        {
            Description = "Replace an existing prepare-commit-msg hook, including one aim did not write."
        };
        Options.Add(force);
        SetAction(parseResult =>
        {
            var (ok, message) = CommitHook.Install(Environment.CurrentDirectory, parseResult.GetValue(force));
            if (!ok)
            {
                Console.Error.WriteLine(message);
                return 1;
            }

            Console.WriteLine(message);
            Console.WriteLine("The hook runs aim when git commit has no message yet. git commit -m, --amend, merge, and squash are left alone.");
            Console.WriteLine("Disable it with: aim hook uninstall");
            Console.WriteLine("Or: chmod -x the prepare-commit-msg file.");
            Console.WriteLine("A missing API key aborts the commit. The hook does not push.");
            return 0;
        });
    }
}

public sealed class HookUninstallCommand : Command
{
    public HookUninstallCommand() : base("uninstall", "Remove the prepare-commit-msg hook installed by aim. A hook aim did not write is left in place.")
    {
        SetAction(_ =>
        {
            var (ok, message) = CommitHook.Uninstall(Environment.CurrentDirectory);
            if (!ok)
            {
                Console.Error.WriteLine(message);
                return 1;
            }

            Console.WriteLine(message);
            return 0;
        });
    }
}

public sealed class HookPrepareCommand : Command
{
    public HookPrepareCommand() : base(
        "prepare",
        "Write a commit message for prepare-commit-msg. Skips when a message was already provided. Does not run git commit and does not push.")
    {
        Option<string?> messageFile = new("--message-file")
        {
            Description = "Commit message file passed by git as the first hook argument.",
            HelpName = "file",
            Required = true
        };
        Option<string?> source = new("--source")
        {
            Description = "Commit source passed by git (message, template, merge, squash, commit) or empty.",
            HelpName = "source"
        };
        Options.Add(messageFile);
        Options.Add(source);
        SetAction(async (parseResult, cancellationToken) =>
        {
            var file = parseResult.GetValue(messageFile);
            if (string.IsNullOrWhiteSpace(file))
            {
                Console.Error.WriteLine("Error: --message-file is required.");
                return 1;
            }

            return await CommitHook.PrepareAsync(new CommitHookRequest
            {
                MessageFile = file,
                Source = parseResult.GetValue(source),
                Config = ConfigManager.LoadConfig(),
                WorkingDirectory = Environment.CurrentDirectory,
                Verbose = VerboseOption.IsSet(parseResult)
            }, cancellationToken);
        });
    }
}
