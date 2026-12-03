using System.Text;

namespace Aim;

internal sealed class SuggestionSkip
{
    public required string Path { get; init; }
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public required string Reason { get; init; }
}

internal sealed class SuggestionHunk
{
    public required int StartLine { get; init; }
    public required int EndLine { get; init; }
    public required string Suggestion { get; init; }
}

internal sealed class FileUpdate
{
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    public required string Original { get; init; }
    public required string Updated { get; init; }
    public required IReadOnlyList<SuggestionHunk> Hunks { get; init; }
    public bool Unchanged => string.Equals(Original, Updated, StringComparison.Ordinal);
}

internal sealed class SuggestionPlan
{
    public List<FileUpdate> Files { get; } = [];
    public List<SuggestionSkip> Skipped { get; } = [];

    public bool HasWork => Files.Exists(file => !file.Unchanged);

    public int ApplicableCount => Files.Sum(file => file.Unchanged ? 0 : file.Hunks.Count);
}

internal static class SuggestionApplier
{
    public const int MaxSuggestionChars = 200_000;

    public static bool TryRead(string? json, out List<ReviewComment> comments, out string error)
    {
        var parsed = ReviewCommentParser.Parse(json, int.MaxValue);
        if (!parsed.Success)
        {
            comments = [];
            error = "Error: " + parsed.Error;
            return false;
        }

        comments = parsed.Comments;
        error = "";
        return true;
    }

    public static SuggestionPlan Plan(string repoRoot, IReadOnlyList<ReviewComment> comments)
    {
        var plan = new SuggestionPlan();
        var pending = new Dictionary<string, List<PendingEdit>>(StringComparer.Ordinal);
        var order = new List<string>();
        for (var index = 0; index < comments.Count; index++)
        {
            var comment = comments[index];
            if (string.IsNullOrWhiteSpace(comment.SuggestionCode))
                continue;

            var suggestion = comment.SuggestionCode!;
            if (suggestion.Length > MaxSuggestionChars)
            {
                plan.Skipped.Add(Skip(comment, "suggestion_code is too long."));
                continue;
            }

            if (suggestion.Contains('\0'))
            {
                plan.Skipped.Add(Skip(comment, "suggestion_code contains a NUL byte."));
                continue;
            }

            if (!RepoPathGuard.TryResolve(repoRoot, comment.Path, out var relative, out var fullPath, out var pathError))
            {
                plan.Skipped.Add(Skip(comment, pathError));
                continue;
            }

            if (Directory.Exists(fullPath) && !File.Exists(fullPath))
            {
                plan.Skipped.Add(Skip(comment, "path is a directory."));
                continue;
            }

            if (!File.Exists(fullPath))
            {
                plan.Skipped.Add(Skip(comment, "file does not exist."));
                continue;
            }

            if (!TryReadText(fullPath, out _, out var readError))
            {
                plan.Skipped.Add(Skip(comment, readError));
                continue;
            }

            if (!pending.TryGetValue(relative, out var list))
            {
                list = [];
                pending[relative] = list;
                order.Add(relative);
            }

            list.Add(new PendingEdit(index, comment.StartLine, comment.EndLine, suggestion, fullPath, comment.Path));
        }

        foreach (var relative in order)
            PlanFile(plan, relative, pending[relative]);

        return plan;
    }

    public static ApplyWriteResult Write(SuggestionPlan plan)
    {
        var written = new List<string>();
        var errors = new List<string>();
        foreach (var file in plan.Files)
        {
            if (file.Unchanged)
                continue;

            var temp = file.FullPath + ".aim-apply-" + Guid.NewGuid().ToString("n");
            try
            {
                var encoding = file.Original.Length > 0 && file.Original[0] == '\uFEFF'
                    ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                    : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var payload = file.Updated;
                if (payload.Length > 0 && payload[0] == '\uFEFF')
                    payload = payload[1..];
                File.WriteAllText(temp, payload, encoding);
                File.Move(temp, file.FullPath, overwrite: true);
                written.Add(file.RelativePath);
            }
            catch (Exception ex)
            {
                errors.Add($"{file.RelativePath}: {ex.Message}");
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception)
                {
                    // The original file is unchanged when the move did not run.
                }
            }
        }

        return new ApplyWriteResult { Written = written, Errors = errors };
    }

    public static string FormatPreview(SuggestionPlan plan)
    {
        var sb = new StringBuilder();
        var changes = plan.Files.Where(file => !file.Unchanged).ToList();
        sb.Append("Would change ")
            .Append(changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(changes.Count == 1 ? " file" : " files")
            .Append(" (")
            .Append(plan.ApplicableCount.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(plan.ApplicableCount == 1 ? " suggestion" : " suggestions")
            .Append("). Skipped ")
            .Append(plan.Skipped.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .AppendLine(".");

        foreach (var file in changes)
        {
            sb.AppendLine();
            sb.AppendLine(file.RelativePath);
            foreach (var hunk in file.Hunks)
            {
                sb.Append("@@ lines ")
                    .Append(hunk.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('-')
                    .Append(hunk.EndLine.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .AppendLine(" @@");
            }

            AppendDiff(sb, file.Original, file.Updated);
        }

        var unchanged = plan.Files.Where(file => file.Unchanged).ToList();
        if (unchanged.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Already matches:");
            foreach (var file in unchanged)
                sb.Append("  ").AppendLine(file.RelativePath);
        }

        if (plan.Skipped.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Skipped:");
            foreach (var skip in plan.Skipped)
            {
                sb.Append("  ")
                    .Append(skip.Path)
                    .Append(':')
                    .Append(skip.StartLine.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('-')
                    .Append(skip.EndLine.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(": ")
                    .AppendLine(skip.Reason);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void PlanFile(SuggestionPlan plan, string relative, List<PendingEdit> edits)
    {
        var fullPath = edits[0].FullPath;
        if (!TryReadText(fullPath, out var original, out var readError))
        {
            foreach (var edit in edits)
                plan.Skipped.Add(new SuggestionSkip
                {
                    Path = edit.DisplayPath,
                    StartLine = edit.StartLine,
                    EndLine = edit.EndLine,
                    Reason = readError
                });
            return;
        }

        var (newline, trailing, lines) = SplitLines(original);
        var accepted = new List<PendingEdit>();
        foreach (var edit in edits.OrderBy(item => item.StartLine).ThenBy(item => item.Index))
        {
            if (edit.StartLine < 1 || edit.EndLine < edit.StartLine || edit.EndLine > lines.Count)
            {
                plan.Skipped.Add(new SuggestionSkip
                {
                    Path = edit.DisplayPath,
                    StartLine = edit.StartLine,
                    EndLine = edit.EndLine,
                    Reason = lines.Count == 0
                        ? "file is empty, so the cited lines cannot be replaced."
                        : $"line range is outside the file ({lines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} lines)."
                });
                continue;
            }

            if (accepted.Any(kept => edit.StartLine <= kept.EndLine && kept.StartLine <= edit.EndLine))
            {
                plan.Skipped.Add(new SuggestionSkip
                {
                    Path = edit.DisplayPath,
                    StartLine = edit.StartLine,
                    EndLine = edit.EndLine,
                    Reason = "overlaps another suggestion on this file."
                });
                continue;
            }

            accepted.Add(edit);
        }

        if (accepted.Count == 0)
            return;

        var updatedLines = new List<string>();
        var cursor = 0;
        foreach (var edit in accepted)
        {
            var start = edit.StartLine - 1;
            if (start > cursor)
                updatedLines.AddRange(lines.GetRange(cursor, start - cursor));
            updatedLines.AddRange(SplitSuggestion(edit.Suggestion));
            cursor = edit.EndLine;
        }

        if (cursor < lines.Count)
            updatedLines.AddRange(lines.GetRange(cursor, lines.Count - cursor));

        var updated = JoinLines(updatedLines, newline, trailing, original);
        plan.Files.Add(new FileUpdate
        {
            RelativePath = relative,
            FullPath = fullPath,
            Original = original,
            Updated = updated,
            Hunks = accepted.Select(edit => new SuggestionHunk
            {
                StartLine = edit.StartLine,
                EndLine = edit.EndLine,
                Suggestion = edit.Suggestion
            }).ToList()
        });
    }

    private static void AppendDiff(StringBuilder sb, string original, string updated)
    {
        var oldLines = SplitLines(original).Lines;
        var newLines = SplitLines(updated).Lines;
        var limit = Math.Min(oldLines.Count, 40);
        for (var i = 0; i < limit; i++)
        {
            if (i >= newLines.Count || !string.Equals(oldLines[i], newLines[i], StringComparison.Ordinal))
            {
                // Fall through to a compact line diff below.
                break;
            }
        }

        var shown = 0;
        const int max = 80;
        var oldSet = oldLines;
        var newSet = newLines;
        var prefix = CommonPrefix(oldSet, newSet);
        var suffix = CommonSuffix(oldSet, newSet, prefix);
        for (var i = prefix; i < oldSet.Count - suffix && shown < max; i++)
        {
            sb.Append("- ").AppendLine(oldSet[i]);
            shown++;
        }

        for (var i = prefix; i < newSet.Count - suffix && shown < max; i++)
        {
            sb.Append("+ ").AppendLine(newSet[i]);
            shown++;
        }

        var hidden = (oldSet.Count - suffix - prefix) + (newSet.Count - suffix - prefix) - shown;
        if (hidden > 0)
            sb.Append('[').Append(hidden.ToString(System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" more changed lines omitted]");
    }

    private static int CommonPrefix(List<string> left, List<string> right)
    {
        var count = Math.Min(left.Count, right.Count);
        var index = 0;
        while (index < count && string.Equals(left[index], right[index], StringComparison.Ordinal))
            index++;
        return index;
    }

    private static int CommonSuffix(List<string> left, List<string> right, int prefix)
    {
        var index = 0;
        while (index < left.Count - prefix &&
               index < right.Count - prefix &&
               string.Equals(left[left.Count - 1 - index], right[right.Count - 1 - index], StringComparison.Ordinal))
        {
            index++;
        }

        return index;
    }

    private static bool TryReadText(string fullPath, out string text, out string error)
    {
        text = "";
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0)
            {
                error = "file looks binary.";
                return false;
            }

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = encoding.GetString(bytes);
            error = "";
            return true;
        }
        catch (DecoderFallbackException)
        {
            error = "file is not UTF-8 text.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static (string Newline, bool Trailing, List<string> Lines) SplitLines(string text)
    {
        var body = text;
        if (body.Length > 0 && body[0] == '\uFEFF')
            body = body[1..];

        var newline = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = body.Replace("\r\n", "\n", StringComparison.Ordinal);
        var trailing = normalized.EndsWith('\n');
        var parts = normalized.Split('\n');
        if (parts.Length > 0 && parts[^1].Length == 0)
            parts = parts[..^1];

        return (newline, trailing || normalized.Length == 0, parts.ToList());
    }

    private static List<string> SplitSuggestion(string suggestion)
    {
        var normalized = suggestion.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        if (normalized.Length == 0)
            return [""];

        return normalized.Split('\n').ToList();
    }

    private static string JoinLines(List<string> lines, string newline, bool trailing, string original)
    {
        var bom = original.Length > 0 && original[0] == '\uFEFF' ? "\uFEFF" : "";
        if (lines.Count == 0)
            return bom;

        var body = string.Join(newline, lines);
        if (trailing)
            body += newline;
        return bom + body;
    }

    private static SuggestionSkip Skip(ReviewComment comment, string reason) => new()
    {
        Path = string.IsNullOrWhiteSpace(comment.Path) ? "(no path)" : comment.Path,
        StartLine = comment.StartLine,
        EndLine = comment.EndLine,
        Reason = reason
    };

    private sealed record PendingEdit(
        int Index,
        int StartLine,
        int EndLine,
        string Suggestion,
        string FullPath,
        string DisplayPath);
}

internal sealed class ApplyWriteResult
{
    public required IReadOnlyList<string> Written { get; init; }
    public required IReadOnlyList<string> Errors { get; init; }
}
