using OpenAI;

namespace Aim;

internal static class ModelText
{
    public static string StripFence(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var first = trimmed.IndexOf('\n');
        if (first < 0 || !trimmed.EndsWith("```", StringComparison.Ordinal))
            return trimmed;

        return trimmed[(first + 1)..^3].Trim();
    }

    public static string FinishProse(string? text)
    {
        var body = StripFence(text);
        if (body.Length == 0)
            return "";

        return body.EndsWith('\n') ? body : body + "\n";
    }

    public static async Task<string> CompleteAsync(
        string apiKey,
        string endpoint,
        string model,
        string prompt,
        TimeSpan networkTimeout,
        CancellationToken cancellationToken)
    {
        var client = ReviewChat.CreateClient(
            apiKey,
            endpoint,
            networkTimeout,
            ApiExchangeLog.Silent(apiKey));
        return await ReviewChat.CompleteAsync(client, model, prompt, cancellationToken);
    }
}

internal static class ModelCall
{
    public static async Task<string> InvokeAsync(
        bool agent,
        ReviewAgentRequest? agentRequest,
        OpenAIClient? client,
        string model,
        string prompt,
        int timeoutMinutes,
        CancellationToken cancellationToken)
    {
        if (timeoutMinutes <= 0)
            return await Once(agent, agentRequest, client, model, prompt, cancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ReviewParallelLimits.CancellationTimeout(timeoutMinutes));
        try
        {
            return await Once(agent, agentRequest, client, model, prompt, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The call timed out after {ReviewParallelLimits.FormatMinutes(timeoutMinutes)}.");
        }
    }

    private static Task<string> Once(
        bool agent,
        ReviewAgentRequest? agentRequest,
        OpenAIClient? client,
        string model,
        string prompt,
        CancellationToken cancellationToken)
    {
        if (agent)
            return ReviewAgent.CompleteAsync(agentRequest!, prompt, cancellationToken);

        return ReviewChat.CompleteAsync(client!, model, prompt, cancellationToken);
    }
}
