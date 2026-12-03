using System.CommandLine;

namespace Aim;

internal static class VerboseOption
{
    public const string Name = "--verbose";

    public static Option<bool> Create() => new("--verbose", "-v")
    {
        Description = "Print the raw AI API response. API keys and authorization headers are redacted.",
        Recursive = true
    };

    public static bool IsSet(ParseResult parseResult) =>
        parseResult.GetValue<bool>(Name);

    public static ApiExchangeLog Log(bool verbose, string? apiKey, TextWriter writer) =>
        verbose ? ApiExchangeLog.ToWriter(writer, apiKey) : ApiExchangeLog.Silent(apiKey);
}
