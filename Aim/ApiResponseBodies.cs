using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Aim;

/// <summary>
/// What to do with a chat HTTP body before the OpenAI SDK parses it.
/// </summary>
internal readonly struct ApiBodyDecision
{
    private ApiBodyDecision(bool leave, string? replacement, string? reason)
    {
        Leave = leave;
        Replacement = replacement;
        Reason = reason;
    }

    public bool Leave { get; }

    public string? Replacement { get; }

    public string? Reason { get; }

    public static ApiBodyDecision Keep() => new(true, null, null);

    public static ApiBodyDecision ReplaceWith(string json) => new(false, json, null);

    public static ApiBodyDecision RejectWith(string reason) => new(false, null, reason);
}

/// <summary>
/// Turns OpenAI-compatible chat bodies the SDK can parse into that JSON, and
/// explains bodies that do not contain an assistant message.
/// </summary>
internal static class ApiResponseBodies
{
    public const int VerboseBodyLimit = 100_000;
    public const int ErrorBodyLimit = 2_000;

    private static readonly JsonDocumentOptions Strict = new()
    {
        MaxDepth = 256
    };

    private static readonly JsonDocumentOptions Relaxed = new()
    {
        MaxDepth = 256,
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static ApiBodyDecision Inspect(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return ApiBodyDecision.Keep();

        var text = body.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text))
            return ApiBodyDecision.Keep();

        if (TryParse(text, Strict, out var strict))
        {
            using (strict)
                return Decide(strict.RootElement, entireBodyIsStrict: true);
        }

        if (TryParse(text, Relaxed, out var relaxed))
        {
            using (relaxed)
                return Decide(relaxed.RootElement, entireBodyIsStrict: false);
        }

        if (LooksLikeSse(text))
            return DecideSse(text);

        if (TryAssembleJsonValues(text, out var ndjson, out var ndError))
            return ApiBodyDecision.ReplaceWith(ndjson);

        if (TryRecoverTruncatedContent(text, out var recovered))
            return ApiBodyDecision.ReplaceWith(WriteTextCompletion(recovered));

        if (!string.IsNullOrWhiteSpace(ndError))
            return ApiBodyDecision.RejectWith("The API returned an error: " + Cap(ndError.Trim(), 300) + ".");

        return ApiBodyDecision.RejectWith(NotJsonReason(text));
    }

    public static string DescribeUnusable(ApiObservation observation, string reason)
    {
        var sb = new StringBuilder("The API response could not be read as a chat completion");
        AppendStatus(sb, observation);
        sb.Append(". ");
        sb.Append(ApiSecretRedactor.Redact(reason, observation.ApiKey));
        AppendBody(sb, observation);
        return sb.ToString();
    }

    public static string DescribeEmpty(ApiObservation observation)
    {
        var empty = new StringBuilder("The API returned an empty response");
        AppendStatus(empty, observation);
        empty.Append('.');
        return empty.ToString();
    }

    public static string Cap(string text, int max)
    {
        if (text.Length <= max)
            return text;

        return text[..max] + "\n...[truncated]";
    }

    private static ApiBodyDecision Decide(JsonElement root, bool entireBodyIsStrict)
    {
        if (root.ValueKind == JsonValueKind.String)
        {
            var inner = root.GetString();
            if (!string.IsNullOrWhiteSpace(inner))
            {
                if (TryParse(inner, Strict, out var strict))
                {
                    using (strict)
                        return Decide(strict.RootElement, entireBodyIsStrict: false);
                }

                if (TryParse(inner, Relaxed, out var relaxed))
                {
                    using (relaxed)
                        return Decide(relaxed.RootElement, entireBodyIsStrict: false);
                }
            }

            return ApiBodyDecision.RejectWith("The response JSON did not contain a chat completion.");
        }

        if (IsCompletion(root))
        {
            return entireBodyIsStrict
                ? ApiBodyDecision.Keep()
                : ApiBodyDecision.ReplaceWith(Canonical(root));
        }

        if (TryFindNested(root, out var nested))
            return ApiBodyDecision.ReplaceWith(Canonical(nested));

        if (root.ValueKind == JsonValueKind.Array)
        {
            var assembler = new Assembler();
            if (assembler.Add(root) && assembler.TryBuild(out var json))
                return ApiBodyDecision.ReplaceWith(json);

            if (!string.IsNullOrWhiteSpace(assembler.ErrorMessage))
                return ErrorDecision(assembler.ErrorMessage);
        }

        if (root.ValueKind == JsonValueKind.Object && ReadError(root) is { } error)
            return ErrorDecision(error);

        return ApiBodyDecision.RejectWith("The response JSON did not contain a chat completion.");
    }

    private static ApiBodyDecision DecideSse(string text)
    {
        var payloads = SplitSsePayloads(text);
        if (TryAssemblePayloads(payloads, out var json, out var error))
            return ApiBodyDecision.ReplaceWith(json);

        foreach (var payload in payloads)
        {
            if (TryRecoverTruncatedContent(payload, out var content))
                return ApiBodyDecision.ReplaceWith(WriteTextCompletion(content));
        }

        if (!string.IsNullOrWhiteSpace(error))
            return ErrorDecision(error);

        return ApiBodyDecision.RejectWith("The response is an event stream with no assistant message.");
    }

    private static ApiBodyDecision ErrorDecision(string error) =>
        ApiBodyDecision.RejectWith("The API returned an error: " + Cap(error.Trim(), 300) + ".");

    private static string NotJsonReason(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return "The response was truncated or is not valid JSON.";

        return "The response is not valid JSON.";
    }

    private static void AppendStatus(StringBuilder sb, ApiObservation observation)
    {
        sb.Append(" (HTTP ");
        sb.Append(observation.Status.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(observation.ContentType))
        {
            sb.Append(", content-type: ");
            sb.Append(observation.ContentType.Trim());
        }

        sb.Append(')');
    }

    private static void AppendBody(StringBuilder sb, ApiObservation observation)
    {
        var redacted = ApiSecretRedactor.Redact(observation.Body, observation.ApiKey).Trim();
        if (redacted.Length == 0)
            return;

        sb.AppendLine();
        sb.Append("Response body:");
        sb.AppendLine();
        sb.Append(Cap(redacted, ErrorBodyLimit));
    }

    private static bool TryParse(string text, JsonDocumentOptions options, out JsonDocument document)
    {
        try
        {
            document = JsonDocument.Parse(text, options);
            return true;
        }
        catch (JsonException)
        {
            document = null!;
            return false;
        }
    }

    private static bool IsCompletion(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array)
            return false;

        // An empty choices array is a real completion. A list of non-objects is not.
        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object)
                return false;
        }

        return true;
    }

    private static bool TryFindNested(JsonElement root, out JsonElement completion)
    {
        completion = default;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var property in root.EnumerateObject())
        {
            if (IsCompletion(property.Value))
            {
                completion = property.Value;
                return true;
            }

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var inner in property.Value.EnumerateObject())
                {
                    if (IsCompletion(inner.Value))
                    {
                        completion = inner.Value;
                        return true;
                    }
                }
            }

            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (IsCompletion(item))
                    {
                        completion = item;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string Canonical(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            element.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool LooksLikeSse(string text)
    {
        foreach (var line in Lines(text))
        {
            if (TryReadData(line, out _))
                return true;
        }

        return false;
    }

    private static List<string> SplitSsePayloads(string text)
    {
        var lines = Lines(text);
        var blank = false;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                blank = true;
                break;
            }
        }

        var payloads = new List<string>();
        if (!blank)
        {
            foreach (var line in lines)
            {
                if (TryReadData(line, out var data))
                    payloads.Add(data);
            }

            return payloads;
        }

        var dataLines = new List<string>();
        void Flush()
        {
            if (dataLines.Count == 0)
                return;

            payloads.Add(string.Join("\n", dataLines));
            dataLines.Clear();
        }

        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (TryReadData(line, out var data))
                dataLines.Add(data);
        }

        Flush();
        return payloads;
    }

    private static string[] Lines(string text)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        if (lines.Length > 0 && lines[^1].Length == 0)
            return lines[..^1];

        return lines;
    }

    private static bool TryReadData(string line, out string data)
    {
        data = "";
        var trimmed = line.TrimStart();
        if (trimmed.Length < 5 || !trimmed.StartsWith("data", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = trimmed[4..];
        if (rest.Length == 0 || rest[0] != ':')
            return false;

        rest = rest[1..];
        if (rest.StartsWith(' '))
            rest = rest[1..];

        data = rest;
        return true;
    }

    private static bool TryAssemblePayloads(List<string> payloads, out string json, out string? error)
    {
        var assembler = new Assembler();
        var any = false;
        foreach (var payload in payloads)
        {
            var trimmed = payload.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
                break;

            if (!TryParse(trimmed, Relaxed, out var document))
                break;

            using (document)
            {
                if (assembler.Add(document.RootElement))
                    any = true;
            }
        }

        error = assembler.ErrorMessage;
        if (!any || !assembler.TryBuild(out json))
        {
            json = "";
            return false;
        }

        return true;
    }

    private static bool TryAssembleJsonValues(string text, out string json, out string? error)
    {
        json = "";
        error = null;
        var assembler = new Assembler();
        var any = false;
        var bytes = (ReadOnlySpan<byte>)Encoding.UTF8.GetBytes(text);
        while (!bytes.IsEmpty)
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 256
            });
            try
            {
                if (!reader.Read())
                    break;

                if (reader.TokenType is not (
                    JsonTokenType.StartObject or
                    JsonTokenType.StartArray or
                    JsonTokenType.String))
                    break;

                using var document = JsonDocument.ParseValue(ref reader);
                if (assembler.Add(document.RootElement))
                    any = true;

                if (reader.BytesConsumed == 0 || reader.BytesConsumed > bytes.Length)
                    break;

                bytes = bytes[(int)reader.BytesConsumed..];
            }
            catch (JsonException)
            {
                break;
            }
        }

        error = assembler.ErrorMessage;
        return any && assembler.TryBuild(out json);
    }

    private static bool TryRecoverTruncatedContent(string text, out string content)
    {
        content = "";
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 256
        });
        var stack = new Stack<string>();
        string? property = null;
        var inChoices = false;
        string? found = null;
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        property = reader.GetString();
                        break;
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        if (property == "choices")
                            inChoices = true;

                        stack.Push(property ?? "");
                        property = null;
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        if (stack.Count > 0)
                            stack.Pop();

                        property = null;
                        break;
                    case JsonTokenType.String:
                        if (inChoices &&
                            property == "content" &&
                            (stack.Contains("message") || stack.Contains("delta")))
                            found = reader.GetString();

                        property = null;
                        break;
                    default:
                        property = null;
                        break;
                }
            }
        }
        catch (JsonException)
        {
        }

        if (string.IsNullOrWhiteSpace(found))
            return false;

        content = found;
        return true;
    }

    private static string? ReadError(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error))
            return null;

        if (error.ValueKind == JsonValueKind.String)
            return error.GetString();

        if (error.ValueKind == JsonValueKind.Object &&
            error.TryGetProperty("message", out var message) &&
            message.ValueKind == JsonValueKind.String)
            return message.GetString();

        return null;
    }

    private static string? ReadContentValue(JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                return content.GetString();
            case JsonValueKind.Array:
                var sb = new StringBuilder();
                var any = false;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(part.GetString());
                        any = true;
                        continue;
                    }

                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(text.GetString());
                        any = true;
                    }
                }

                return any ? sb.ToString() : null;
            default:
                return null;
        }
    }

    private static string WriteTextCompletion(string content) =>
        WriteCompletion(content, [], "stop", id: null, model: null, created: 0);

    private static string WriteCompletion(
        string content,
        IReadOnlyList<ToolState> tools,
        string? finishReason,
        string? id,
        string? model,
        long created)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", string.IsNullOrEmpty(id) ? "chatcmpl-aim" : id);
            writer.WriteString("object", "chat.completion");
            writer.WriteNumber("created", created > 0 ? created : 0);
            writer.WriteString("model", string.IsNullOrEmpty(model) ? "unknown" : model);
            writer.WriteStartArray("choices");
            writer.WriteStartObject();
            writer.WriteNumber("index", 0);
            writer.WriteString("finish_reason", NormalizeFinish(finishReason, tools.Count > 0 && string.IsNullOrWhiteSpace(content)));
            writer.WriteStartObject("message");
            writer.WriteString("role", "assistant");
            writer.WriteString("content", content);
            if (tools.Count > 0)
            {
                writer.WriteStartArray("tool_calls");
                for (var i = 0; i < tools.Count; i++)
                {
                    var tool = tools[i];
                    writer.WriteStartObject();
                    writer.WriteString("id", string.IsNullOrEmpty(tool.Id) ? "call_aim_" + i.ToString(CultureInfo.InvariantCulture) : tool.Id);
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", tool.Name);
                    writer.WriteString("arguments", tool.Arguments.Length == 0 ? "{}" : tool.Arguments.ToString());
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string NormalizeFinish(string? value, bool toolCalls)
    {
        if (toolCalls)
            return "tool_calls";

        return value?.ToLowerInvariant() switch
        {
            "stop" or "length" or "tool_calls" or "content_filter" or "function_call" => value.ToLowerInvariant(),
            _ => "stop"
        };
    }

    private sealed class Assembler
    {
        private readonly Dictionary<int, ChoiceState> _choices = [];
        private string? _id;
        private string? _model;
        private long _created;

        public string? ErrorMessage { get; private set; }

        public bool Add(JsonElement element, int depth = 0)
        {
            if (depth > 4)
                return false;

            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    var inner = element.GetString();
                    if (string.IsNullOrWhiteSpace(inner) || !TryParse(inner, Relaxed, out var document))
                        return false;

                    using (document)
                        return Add(document.RootElement, depth + 1);
                case JsonValueKind.Array:
                    var any = false;
                    foreach (var item in element.EnumerateArray())
                    {
                        if (Add(item, depth + 1))
                            any = true;
                    }

                    return any;
                case JsonValueKind.Object:
                    if (IsCompletion(element))
                        return AddCompletion(element);

                    if (TryFindNested(element, out var nested))
                        return Add(nested, depth + 1);

                    if (ReadError(element) is { } error && !string.IsNullOrWhiteSpace(error))
                        ErrorMessage ??= error.Trim();

                    return false;
                default:
                    return false;
            }
        }

        public bool TryBuild(out string json)
        {
            json = "";
            if (_choices.Count == 0)
                return false;

            string? content = null;
            string? finish = null;
            var tools = new List<ToolState>();
            foreach (var pair in _choices.OrderBy(item => item.Key))
            {
                var text = pair.Value.ResolvedContent();
                if (content is null && !string.IsNullOrWhiteSpace(text))
                {
                    content = text;
                    finish = pair.Value.FinishReason;
                }
                else if (finish is null && !string.IsNullOrWhiteSpace(pair.Value.FinishReason))
                {
                    finish = pair.Value.FinishReason;
                }

                tools.AddRange(pair.Value.Tools.Values);
            }

            var named = tools
                .Where(tool => !string.IsNullOrWhiteSpace(tool.Name))
                .OrderBy(tool => tool.Index)
                .ToList();
            if (string.IsNullOrWhiteSpace(content) && named.Count == 0)
                return false;

            json = WriteCompletion(content ?? "", named, finish, _id, _model, _created);
            return true;
        }

        private bool AddCompletion(JsonElement element)
        {
            if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                _id ??= id.GetString();

            if (element.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String)
                _model ??= model.GetString();

            if (element.TryGetProperty("created", out var created) && created.TryGetInt64(out var seconds) && seconds > 0)
                _created = seconds;

            if (!element.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                return false;

            var any = false;
            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object)
                    continue;

                var index = 0;
                if (choice.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var parsed))
                    index = parsed;

                var state = Choice(index);
                if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
                    state.FinishReason = finish.GetString();

                if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                    state.AddMessage(message);

                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    state.AddDelta(delta);

                any = true;
            }

            return any;
        }

        private ChoiceState Choice(int index)
        {
            if (!_choices.TryGetValue(index, out var state))
            {
                state = new ChoiceState();
                _choices[index] = state;
            }

            return state;
        }
    }

    private sealed class ChoiceState
    {
        private readonly StringBuilder _delta = new();
        private bool _sawDelta;
        private string? _full;

        public string? FinishReason { get; set; }

        public Dictionary<int, ToolState> Tools { get; } = [];

        public void AddMessage(JsonElement message)
        {
            if (ReadContent(message) is { } text)
                _full = text;

            AddTools(message, replace: true);
        }

        public void AddDelta(JsonElement delta)
        {
            if (ReadContent(delta) is { } text)
            {
                _delta.Append(text);
                _sawDelta = true;
            }

            AddTools(delta, replace: false);
        }

        public string? ResolvedContent()
        {
            var delta = _sawDelta ? _delta.ToString() : null;
            if (string.IsNullOrEmpty(delta))
                return _full;

            if (string.IsNullOrEmpty(_full))
                return delta;

            if (delta.StartsWith(_full, StringComparison.Ordinal) || _full.StartsWith(delta, StringComparison.Ordinal))
                return delta.Length >= _full.Length ? delta : _full;

            return _full;
        }

        private void AddTools(JsonElement parent, bool replace)
        {
            if (!parent.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
                return;

            var position = 0;
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind == JsonValueKind.Object)
                {
                    var index = call.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var parsed)
                        ? parsed
                        : position;
                    var tool = Tool(index);
                    if (call.TryGetProperty("id", out var id) &&
                        id.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrEmpty(id.GetString()))
                        tool.Id ??= id.GetString();

                    if (call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        if (function.TryGetProperty("name", out var name) &&
                            name.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrEmpty(name.GetString()))
                            tool.Name ??= name.GetString();

                        if (function.TryGetProperty("arguments", out var arguments))
                            tool.AddArguments(arguments, replace);
                    }
                }

                position++;
            }
        }

        private ToolState Tool(int index)
        {
            if (!Tools.TryGetValue(index, out var tool))
            {
                tool = new ToolState { Index = index };
                Tools[index] = tool;
            }

            return tool;
        }

        private static string? ReadContent(JsonElement message)
        {
            if (!message.TryGetProperty("content", out var content))
                return null;

            return ReadContentValue(content);
        }
    }

    private sealed class ToolState
    {
        private readonly StringBuilder _arguments = new();

        public int Index { get; init; }

        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments => _arguments;

        public void AddArguments(JsonElement arguments, bool replace)
        {
            var text = arguments.ValueKind switch
            {
                JsonValueKind.String => arguments.GetString(),
                JsonValueKind.Object or JsonValueKind.Array => arguments.GetRawText(),
                _ => null
            };
            if (text is null)
                return;

            if (replace)
                _arguments.Clear();

            _arguments.Append(text);
        }
    }
}
