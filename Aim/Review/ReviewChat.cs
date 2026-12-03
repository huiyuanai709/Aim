using OpenAI;

namespace Aim;

internal static class ReviewChat
{
    public static TimeSpan NetworkTimeoutFor(TimeSpan groupTimeout) =>
        groupTimeout > TimeSpan.Zero
            ? groupTimeout + TimeSpan.FromSeconds(ReviewParallelLimits.NetworkTimeoutBufferSeconds)
            : Timeout.InfiniteTimeSpan;

    public static OpenAIClient CreateClient(string apiKey, string endpoint, TimeSpan networkTimeout, ApiExchangeLog log) =>
        AimChat.CreateClient(apiKey, endpoint, networkTimeout, log);

    public static Task<string> CompleteAsync(
        OpenAIClient client,
        string model,
        string prompt,
        CancellationToken cancellationToken) =>
        AimChat.CompleteAsync(client, model, prompt, cancellationToken);
}
