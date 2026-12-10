namespace Aim;

internal static class ReviewAgentLimits
{
    public const int DefaultToolChars = 12_000;
    public const int MaxToolChars = 200_000;

    // FunctionInvokingChatClient.MaximumIterationsPerRequest (Microsoft.Extensions.AI 10.10.0)
    // must be at least 1. A smaller value throws. The client has no unlimited setting; its
    // own default is 40. When the iteration counter reaches the configured value, that client
    // removes tools and makes one last call. int.MaxValue is the largest value the setter
    // accepts, so a tool round does not end the request. Cancellation and a timeout the
    // caller set still stop the run.
    public const int UnlimitedToolIterations = int.MaxValue;

    public static int ResolveToolChars(int configured)
    {
        if (configured is >= 1 and <= MaxToolChars)
            return configured;

        return DefaultToolChars;
    }

    public static string? ToolRevision(ReviewTarget target) => target.Kind switch
    {
        ReviewInputKind.Commit => target.Commit,
        ReviewInputKind.Range => target.To,
        _ => null
    };
}
