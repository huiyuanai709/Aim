using System.Text.RegularExpressions;

namespace Aim;

/// <summary>
/// Removes API keys and authorization material from text that may be printed.
/// </summary>
internal static partial class ApiSecretRedactor
{
    public const string Redacted = "[redacted]";

    public static string Redact(string text, string? apiKey)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= 8)
            text = text.Replace(apiKey, Redacted, StringComparison.Ordinal);

        text = Authorization().Replace(text, "$1" + Redacted);
        text = Bearer().Replace(text, "Bearer " + Redacted);
        text = ApiKeyField().Replace(text, "$1" + Redacted);
        text = SkToken().Replace(text, "sk-" + Redacted);
        return text;
    }

    [GeneratedRegex(@"(?i)(authorization\s*:\s*)(?:bearer\s+)?\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Authorization();

    [GeneratedRegex(@"(?i)\bBearer\s+\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)(\b(?:(?:x-)?api[-_]?key|openai-api-key)\s*[:=]\s*)\S+", RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyField();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex SkToken();
}
