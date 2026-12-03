using System.ClientModel.Primitives;
using System.Text;

namespace Aim;

/// <summary>
/// Buffers the chat HTTP body, prints it when verbose, and replaces event streams
/// or other recoverable bodies with one JSON completion. Sits outside the retry
/// policy so a body the SDK cannot parse is not sent again.
/// </summary>
internal sealed class ApiResponsePolicy : PipelinePolicy
{
    private readonly ApiExchangeLog _log;

    public ApiResponsePolicy(ApiExchangeLog log)
    {
        _log = log;
    }

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ProcessNext(message, pipeline, currentIndex);
        Rewrite(message, ReadBytes(message.Response));
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        var bytes = await ReadBytesAsync(message).ConfigureAwait(false);
        Rewrite(message, bytes);
    }

    private void Rewrite(PipelineMessage message, byte[] original)
    {
        var response = message.Response;
        if (response is null)
            return;

        var text = Encoding.UTF8.GetString(original);
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];

        var observation = new ApiObservation(response.Status, ContentType(response), text, _log.ApiKey);
        _log.Write(observation);

        if (string.IsNullOrWhiteSpace(text))
        {
            response.ContentStream = new MemoryStream(original, writable: false);
            throw new ApiResponseException(ApiResponseBodies.DescribeEmpty(observation), empty: true);
        }

        var decision = ApiResponseBodies.Inspect(text);
        var output = decision.Replacement is null ? original : Encoding.UTF8.GetBytes(decision.Replacement);
        response.ContentStream = new MemoryStream(output, writable: false);
        if (decision.Reason is not null)
            throw new ApiResponseException(ApiResponseBodies.DescribeUnusable(observation, decision.Reason));
    }

    private static byte[] ReadBytes(PipelineResponse? response)
    {
        var stream = Open(response);
        if (stream is null)
            return [];

        try
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        finally
        {
            stream.Dispose();
        }
    }

    private static async ValueTask<byte[]> ReadBytesAsync(PipelineMessage message)
    {
        var stream = Open(message.Response);
        if (stream is null)
            return [];

        try
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, message.CancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static Stream? Open(PipelineResponse? response)
    {
        var stream = response?.ContentStream;
        if (stream is null)
            return null;

        if (stream.CanSeek && stream.Position != 0)
            stream.Position = 0;

        return stream;
    }

    private static string? ContentType(PipelineResponse response)
    {
        return response.Headers.TryGetValue("Content-Type", out string? contentType) ? contentType : null;
    }
}
