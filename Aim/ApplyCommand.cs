using System.CommandLine;

namespace Aim;

public sealed class ApplyCommand : Command
{
    public ApplyCommand() : base(
        "apply",
        "Preview and apply suggestion_code from an aim review --format json file. Does not call the model or the network. Asks before writing unless --yes is set. Does not push.")
    {
        Argument<string?> file = new("file")
        {
            Description = "Review JSON file. Omit or pass - to read stdin.",
            Arity = ArgumentArity.ZeroOrOne
        };
        Arguments.Add(file);

        Option<bool> yes = new("--yes")
        {
            Description = "Apply without asking. Skips the confirmation prompt. Does not push."
        };
        Option<bool> preview = new("--preview")
        {
            Description = "Print the patch that would be written, then exit. Does not modify the worktree and does not ask."
        };
        Option<bool> commit = new("--commit")
        {
            Description = "After a successful apply, create a local commit with message \"fixup: apply review suggestions\". Off by default. Does not amend. Does not push. Refuses when the index already has staged changes."
        };
        Options.Add(yes);
        Options.Add(preview);
        Options.Add(commit);

        SetAction(async (parseResult, _) =>
        {
            var previewOnly = parseResult.GetValue(preview);
            var doCommit = parseResult.GetValue(commit);
            if (previewOnly && doCommit)
            {
                Console.Error.WriteLine("Error: --commit cannot be combined with --preview.");
                return 1;
            }

            var path = parseResult.GetValue(file);
            string json;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || path == "-")
                    json = await Console.In.ReadToEndAsync();
                else if (!File.Exists(path))
                {
                    Console.Error.WriteLine($"Error: Review file not found: {path}");
                    return 1;
                }
                else
                    json = await File.ReadAllTextAsync(path);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: Could not read the review file: {ex.Message}");
                return 1;
            }

            if (!SuggestionApplier.TryRead(json, out var comments, out var readError))
            {
                Console.Error.WriteLine(readError);
                return 1;
            }

            return ApplyFlow.Run(new ApplyRequest
            {
                Comments = comments,
                WorkingDirectory = Environment.CurrentDirectory,
                PreviewOnly = previewOnly,
                Yes = parseResult.GetValue(yes),
                Commit = doCommit,
                InputRedirected = Console.IsInputRedirected,
                NoSuggestionsAreError = true
            });
        });
    }
}
