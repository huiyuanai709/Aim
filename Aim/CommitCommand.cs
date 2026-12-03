using System.CommandLine;

namespace Aim;

public class CommitCommand : Command
{
    public CommitCommand() : base("commit", "Git commit with AI generated messages")
    {
        Option<bool?> addAllOption = new("--all", "-a")
        {
            Description = "Run git add . then commit all with AI generated messages"
        };

        Option<bool?> amendOption = new("--amend")
        {
            Description = "Generate message for amending the last commit"
        };

        Option<bool> hookOption = new("--hook")
        {
            Description = "Write a commit message for the prepare-commit-msg hook and do not run git commit. Requires --message-file. Ignores autocommit. Does not push."
        };

        Option<string?> messageFileOption = new("--message-file")
        {
            Description = "File to write when --hook is set. The prepare-commit-msg hook can pass this path.",
            HelpName = "file"
        };

        Options.Add(addAllOption);
        Options.Add(amendOption);
        Options.Add(hookOption);
        Options.Add(messageFileOption);

        SetAction(async (parseResult, cancellationToken) =>
        {
            var addAll = parseResult.GetValue(addAllOption) == true;
            var isAmend = parseResult.GetValue(amendOption) == true;
            var hook = parseResult.GetValue(hookOption);
            var messageFile = parseResult.GetValue(messageFileOption);
            if (hook || !string.IsNullOrWhiteSpace(messageFile))
            {
                if (hook && (addAll || isAmend))
                {
                    Console.Error.WriteLine("Error: --hook cannot be combined with --all or --amend.");
                    return 1;
                }

                if (!hook || string.IsNullOrWhiteSpace(messageFile))
                {
                    Console.Error.WriteLine("Error: --hook and --message-file must be used together.");
                    return 1;
                }

                return await CommitHook.PrepareAsync(new CommitHookRequest
                {
                    MessageFile = messageFile,
                    Config = ConfigManager.LoadConfig(),
                    WorkingDirectory = Environment.CurrentDirectory,
                    Verbose = parseResult.GetValue<bool>(VerboseOption.Name)
                }, cancellationToken);
            }

            if (!CommitHook.AllowsGitCommit(false, Environment.GetEnvironmentVariable(CommitHook.EnvVar)))
            {
                Console.Error.WriteLine("Error: Refusing to run git commit while AIM_COMMIT_HOOK=1.");
                return 1;
            }

            if (addAll)
            {
                GitExecutor.RunGitCommand("add .");
            }

            var config = ConfigManager.LoadConfig();

            var apiKey = config.ApiKey;

            if (string.IsNullOrEmpty(apiKey))
            {
                Console.Error.WriteLine("Error: OpenAI API key is required.");
                Console.Error.WriteLine("Provide via: --api-key, config file.");
                Console.Error.WriteLine("Run 'aim config --set apikey=YOUR_KEY' to save it.");
                return 1;
            }

            var model = config.Model;
            var autoCommit = config.AutoCommit;

            var (success, diff, error, usedNameOnlyFallback) = CommitMessage.LoadForCommit(
                config,
                isAmend,
                workingDirectory: null,
                Console.Error.WriteLine);

            if (!success)
            {
                Console.Error.WriteLine($"Error running git diff: {error}");
                return 1;
            }

            if (string.IsNullOrWhiteSpace(diff))
            {
                Console.Error.WriteLine("No changes to commit. Run 'git add' first.");
                return 1;
            }

            var diffLabel = usedNameOnlyFallback || config.DiffNameOnly
                ? "Changed files (name only)"
                : "Git diff";

            var prompt = CommitMessage.Build(config.MaxSubjectLength, diffLabel, diff, usedNameOnlyFallback);

            var endpoint = config.ApiEndpoint ?? "https://api.openai.com/v1";
            var verbose = parseResult.GetValue<bool>(VerboseOption.Name);
            var log = verbose
                ? ApiExchangeLog.ToWriter(Console.Error, apiKey)
                : ApiExchangeLog.Silent(apiKey);
            var openAI = AimChat.CreateClient(apiKey, endpoint, networkTimeout: null, log);

            try
            {
                Console.WriteLine("Generating commit message...");
                var commitMessage = await AimChat.CompleteAsync(openAI, model, prompt, cancellationToken);

                if (string.IsNullOrEmpty(commitMessage))
                {
                    Console.Error.WriteLine("Failed to generate commit message");
                    return 1;
                }

                Console.WriteLine("\nGenerated commit message:");
                Console.WriteLine(new string('-', 60));
                Console.WriteLine(commitMessage.Trim());
                Console.WriteLine(new string('-', 60));

                if (autoCommit)
                {
                    if (!GitExecutor.GitCommit(commitMessage, isAmend))
                        return 1;
                }
                else
                {
                    if (isAmend)
                        Console.WriteLine(
                            $"\nTo use: git commit --amend -m \"{commitMessage}\"");
                    else
                        Console.WriteLine($"\nTo use: git commit -m \"{commitMessage}\"");

                    Console.WriteLine("Or run: aim --auto-commit");
                }
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("\nOperation was cancelled");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error calling AI API: {ApiCallErrors.Format(ex)}");
                return 1;
            }

            return 0;
        });
    }
}