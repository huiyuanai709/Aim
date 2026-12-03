using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using OpenAI;
using OpenAI.Chat;

namespace Aim;

internal static class AimChat
{
    public static OpenAIClient CreateClient(
        string apiKey,
        string endpoint,
        TimeSpan? networkTimeout,
        ApiExchangeLog log,
        HttpMessageHandler? handler = null,
        int? maxRetries = null)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint)
        };
        if (networkTimeout is { } timeout)
            options.NetworkTimeout = timeout;

        if (maxRetries is { } retries)
            options.RetryPolicy = new ClientRetryPolicy(retries);

        if (handler is not null)
            options.Transport = new HttpClientPipelineTransport(new HttpClient(handler));

        options.AddPolicy(new ApiResponsePolicy(log), PipelinePosition.PerCall);
        return new OpenAIClient(new ApiKeyCredential(apiKey), options);
    }

    public static async Task<string> CompleteAsync(
        OpenAIClient client,
        string model,
        string prompt,
        CancellationToken cancellationToken)
    {
        var chatClient = client.GetChatClient(model);
        var response = await chatClient.CompleteChatAsync(
            [new UserChatMessage(prompt)],
            null,
            cancellationToken);
        return ReadText(response.Value);
    }

    internal static string ReadText(ChatCompletion completion)
    {
        var content = completion.Content;
        if (content is null || content.Count == 0)
            return "";

        var sb = new StringBuilder();
        foreach (var part in content)
        {
            if (!string.IsNullOrEmpty(part.Text))
                sb.Append(part.Text);
        }

        return sb.ToString();
    }
}
