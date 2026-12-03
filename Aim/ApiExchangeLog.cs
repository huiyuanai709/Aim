namespace Aim;

/// <summary>
/// One HTTP response from the chat endpoint, plus the key used to redact it.
/// </summary>
internal readonly record struct ApiObservation(int Status, string? ContentType, string Body, string? ApiKey);

/// <summary>
/// Where a command sends raw API responses, and the key those responses must not print.
/// </summary>
internal sealed class ApiExchangeLog
{
    public ApiExchangeLog(TextWriter? verboseWriter, string? apiKey)
    {
        VerboseWriter = verboseWriter;
        ApiKey = apiKey;
    }

    private readonly object _writeGate = new();

    public TextWriter? VerboseWriter { get; }

    public string? ApiKey { get; }

    public static ApiExchangeLog Silent(string? apiKey) => new(null, apiKey);

    public static ApiExchangeLog ToWriter(TextWriter writer, string? apiKey) => new(writer, apiKey);

    public void Write(ApiObservation observation)
    {
        if (VerboseWriter is null)
            return;

        var redacted = ApiSecretRedactor.Redact(observation.Body, observation.ApiKey);
        var contentType = string.IsNullOrWhiteSpace(observation.ContentType)
            ? ""
            : " content-type: " + observation.ContentType.Trim();
        lock (_writeGate)
        {
            VerboseWriter.WriteLine(
                "AI API response: HTTP " + observation.Status.ToString(System.Globalization.CultureInfo.InvariantCulture) + contentType);
            VerboseWriter.WriteLine(ApiResponseBodies.Cap(redacted, ApiResponseBodies.VerboseBodyLimit));
            VerboseWriter.Flush();
        }
    }
}
