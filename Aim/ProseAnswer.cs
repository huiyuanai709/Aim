namespace Aim;

/// <summary>
/// Decides when an explain or ask reply is the answer, and when it is only a plan.
/// Review can require JSON. Prose cannot, so a tool-free status line used to be printed as the answer.
/// </summary>
internal static class ProseAnswer
{
    public static bool IsComplete(string? text)
    {
        var body = ModelText.StripFence(text);
        return body.Length > 0 && !IsPlanningStatus(body);
    }

    // A finished answer says what the code does or what changed. A plan only says the
    // model will look, read, or search. One real sentence keeps the reply: "Renames Foo
    // to Bar." is an answer, and so is a plan followed by that answer. The reply is
    // incomplete only when every sentence is a plan, including
    // "I'll look at the surrounding code to ground the explanation."
    public static bool IsPlanningStatus(string? text)
    {
        var body = ModelText.StripFence(text);
        if (body.Length == 0)
            return false;

        var any = false;
        foreach (var sentence in Sentences(body))
        {
            // "1. I'll look…" is split on the list dot. The number is not a sentence.
            if (IsListMarker(sentence))
                continue;

            any = true;
            if (!IsPlanningSentence(sentence))
                return false;
        }

        return any;
    }

    private static bool IsListMarker(string sentence)
    {
        var s = sentence.Trim().TrimEnd('.', ')', ':', '-');
        if (s.Length is 0 or > 2)
            return false;

        foreach (var ch in s)
        {
            if (!char.IsDigit(ch))
                return false;
        }

        return true;
    }

    private static bool IsPlanningSentence(string raw)
    {
        var sentence = Normalize(raw);
        if (sentence.Length == 0)
            return false;

        if (StartsWithInvestigation(sentence) || StartsWithChineseInvestigation(sentence))
            return !HasChange(sentence);

        return IsShortStatus(sentence) && !HasChange(sentence);
    }

    private static bool StartsWithInvestigation(string sentence)
    {
        var lower = sentence.ToLowerInvariant();
        string[] modals =
        [
            "i'll ",
            "i will ",
            "i'm going to ",
            "i am going to ",
            "i'm gonna ",
            "let me ",
            "i need to ",
            "i have to ",
            "i should ",
            "i want to ",
            "i'm about to "
        ];
        foreach (var modal in modals)
        {
            if (!lower.StartsWith(modal, StringComparison.Ordinal))
                continue;

            var rest = SkipFillers(lower[modal.Length..]);
            if (IsInvestigationVerb(FirstWord(rest)))
                return true;
        }

        return false;
    }

    private static string SkipFillers(string text)
    {
        var rest = text.TrimStart();
        string[] fillers = ["first ", "just ", "now ", "quickly ", "also ", "please "];
        while (rest.Length > 0)
        {
            var skipped = false;
            foreach (var filler in fillers)
            {
                if (!rest.StartsWith(filler, StringComparison.Ordinal))
                    continue;

                rest = rest[filler.Length..].TrimStart();
                skipped = true;
                break;
            }

            if (!skipped)
                break;
        }

        return rest;
    }

    private static bool IsInvestigationVerb(string word) => word switch
    {
        "look" or "looking" or "read" or "reading" or "inspect" or "inspecting" or
        "examine" or "examining" or "search" or "searching" or "scan" or "scanning" or
        "find" or "finding" or "review" or "reviewing" or "ground" or "grounding" => true,
        _ => false
    };

    private static bool StartsWithChineseInvestigation(string sentence)
    {
        string[] starts =
        [
            "我先看",
            "我先读",
            "我先查",
            "我先搜",
            "我先检",
            "我先阅",
            "让我先看",
            "让我先读",
            "让我先查",
            "让我看",
            "让我读",
            "让我查",
            "我来看一下",
            "我需要先看",
            "我需要先读",
            "我需要先查",
            "我要先看",
            "我要先读",
            "我要先查",
            "先看一下",
            "先读一下",
            "先查一下",
            "先搜索"
        ];
        foreach (var start in starts)
        {
            if (sentence.StartsWith(start, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    // "Looking at the surrounding code…" is the same status without "I'll".
    // "Checking the order id." is a possible one-line explanation, so "checking" is not in this list.
    private static bool IsShortStatus(string sentence)
    {
        var lower = sentence.ToLowerInvariant();
        var word = FirstWord(lower);
        var status = word is "looking" or "reading" or "inspecting" or "examining" or "searching" or "scanning";
        if (!status)
            return false;

        if (HasProcessCue(sentence))
            return true;

        return WordCount(sentence) <= 4;
    }

    private static bool HasProcessCue(string sentence)
    {
        var lower = sentence.ToLowerInvariant();
        string[] cues =
        [
            "surrounding",
            "ground the",
            "ground this",
            "before explaining",
            "before answering",
            "before judging",
            "before i ",
            "file_read",
            "code_search",
            "周围",
            "再解释"
        ];
        foreach (var cue in cues)
        {
            if (lower.Contains(cue, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool HasChange(string sentence)
    {
        var lower = sentence.ToLowerInvariant();
        string[] words =
        [
            "rename", "renames", "renamed",
            "add", "adds", "added",
            "remove", "removes", "removed",
            "return", "returns", "returned",
            "bind", "binds", "bound",
            "throw", "throws", "threw",
            "reject", "rejects", "rejected",
            "because"
        ];
        foreach (var word in words)
        {
            if (ContainsWord(lower, word))
                return true;
        }

        if (lower.Contains("so that", StringComparison.Ordinal) ||
            lower.Contains("instead of", StringComparison.Ordinal))
            return true;

        string[] chinese = ["重命名", "改为", "改成", "新增", "删除", "因为"];
        foreach (var marker in chinese)
        {
            if (sentence.Contains(marker, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool ContainsWord(string lower, string word)
    {
        var index = 0;
        while ((index = lower.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 || !char.IsLetter(lower[index - 1]);
            var after = index + word.Length >= lower.Length || !char.IsLetter(lower[index + word.Length]);
            if (before && after)
                return true;

            index += word.Length;
        }

        return false;
    }

    private static string Normalize(string sentence)
    {
        var s = sentence.Trim().Replace('\u2019', '\'').Replace('\u2018', '\'');
        while (s.Length > 0 && s[0] is '-' or '*' or '>' or '•')
            s = s[1..].TrimStart();

        var digits = 0;
        while (digits < s.Length && char.IsDigit(s[digits]))
            digits++;
        if (digits is > 0 and <= 2 && digits < s.Length && s[digits] == '.')
            s = s[(digits + 1)..].TrimStart();

        var lower = s.ToLowerInvariant();
        string[] acks = ["sure", "okay", "ok", "alright", "right", "yes"];
        foreach (var ack in acks)
        {
            if (!lower.StartsWith(ack, StringComparison.Ordinal) || s.Length == ack.Length)
                continue;

            if (s[ack.Length] is ',' or ':' or ';' or '-' or '!' or '.')
            {
                s = s[(ack.Length + 1)..].TrimStart();
                break;
            }
        }

        return s.Trim();
    }

    private static string FirstWord(string text)
    {
        var end = 0;
        while (end < text.Length && char.IsLetter(text[end]))
            end++;

        return text[..end];
    }

    private static int WordCount(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
                continue;
            }

            if (!inWord)
            {
                count++;
                inWord = true;
            }
        }

        return count;
    }

    private static IEnumerable<string> Sentences(string text)
    {
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (!IsBoundary(text, i))
                continue;

            var sentence = text[start..i];
            if (!string.IsNullOrWhiteSpace(sentence))
                yield return sentence;

            start = i + 1;
        }

        if (start >= text.Length)
            yield break;

        var tail = text[start..];
        if (!string.IsNullOrWhiteSpace(tail))
            yield return tail;
    }

    private static bool IsBoundary(string text, int index)
    {
        var ch = text[index];
        if (ch is '\n' or '!' or '?' or '。' or '！' or '？')
            return true;

        if (ch != '.')
            return false;

        // Keep "Foo.java", "e.g", and "1.14" in the same sentence.
        if (index + 1 < text.Length && (char.IsLetterOrDigit(text[index + 1]) || text[index + 1] == '.'))
            return false;

        return true;
    }
}

/// <summary>
/// Explain or ask kept receiving a plan after the recovery cap.
/// The message is the user-facing error. <see cref="Response"/> is the last model text.
/// </summary>
internal sealed class ProseIncompleteException : Exception
{
    public string Response { get; }

    public ProseIncompleteException(string message, string response)
        : base(message)
    {
        Response = response ?? "";
    }
}
