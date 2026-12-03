using System.CommandLine;

namespace Aim;

internal static class CliRoot
{
    public static RootCommand Create()
    {
        var root = new RootCommand("AIM: AI commit messages, diff review, explanations, and repository questions for Git")
        {
            new ConfigCommand(),
            new CommitCommand(),
            new ReviewCommand(),
            new DescribeCommand(),
            new ExplainCommand(),
            new ApplyCommand(),
            new AskCommand(),
            new HookCommand(),
            new SearchCommand()
        };
        root.Options.Add(VerboseOption.Create());
        return root;
    }
}
