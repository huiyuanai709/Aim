using System.Text;

namespace Ngrep.Search;

/// <summary>
/// Rewrites a .NET pattern so that nothing in it matches a line feed. Without <c>-U</c> a search is
/// line by line, and the rewritten pattern gives the same spans on the whole file as the original
/// gives on each line alone.
/// </summary>
internal static class LineLocalPattern
{
    private const string Never = @"[\n-[\n]]";

    /// <summary>
    /// Null when the pattern uses a construct this does not rewrite. The caller then keeps the original
    /// pattern and drops matches that contain a line feed.
    /// </summary>
    public static string? Rewrite(string pattern)
    {
        if (!TryInlineOptions(pattern, out var dotAll))
        {
            return null;
        }

        var output = new StringBuilder(pattern.Length + 16);
        var i = 0;
        while (i < pattern.Length)
        {
            var ch = pattern[i];
            switch (ch)
            {
                case '\\':
                    if (!TryEscape(pattern, ref i, output))
                    {
                        return null;
                    }

                    break;
                case '[':
                    if (!TryClass(pattern, ref i, output))
                    {
                        return null;
                    }

                    break;
                case '(' when pattern.AsSpan(i).StartsWith("(?#"):
                    var end = pattern.IndexOf(')', i);
                    if (end < 0)
                    {
                        return null;
                    }

                    output.Append(pattern, i, end + 1 - i);
                    i = end + 1;
                    break;
                case '.' when dotAll:
                    output.Append(@"[^\n]");
                    i++;
                    break;
                case '\n':
                    output.Append(Never);
                    i++;
                    break;
                default:
                    output.Append(ch);
                    i++;
                    break;
            }
        }

        return output.ToString();
    }

    /// <summary>False for <c>(?x)</c>, where <c>#</c> starts a comment that this does not parse.</summary>
    private static bool TryInlineOptions(string pattern, out bool dotAll)
    {
        dotAll = false;
        for (var i = pattern.IndexOf("(?", StringComparison.Ordinal); i >= 0; i = pattern.IndexOf("(?", i + 2, StringComparison.Ordinal))
        {
            for (var at = i + 2; at < pattern.Length && (char.IsAsciiLetter(pattern[at]) || pattern[at] is '-' or '+'); at++)
            {
                switch (pattern[at])
                {
                    case 'x' or 'X':
                        return false;
                    case 's' or 'S':
                        dotAll = true;
                        break;
                }
            }
        }

        return true;
    }

    private static bool TryEscape(string pattern, ref int i, StringBuilder output)
    {
        if (i + 1 >= pattern.Length)
        {
            return false;
        }

        var ch = pattern[i + 1];
        switch (ch)
        {
            case 's':
                output.Append(@"[^\S\n]");
                i += 2;
                return true;
            case 'W':
                output.Append(@"[^\w\n]");
                i += 2;
                return true;
            case 'D':
                output.Append(@"[^\d\n]");
                i += 2;
                return true;
            case 'n' or '\n':
                output.Append(Never);
                i += 2;
                return true;
            case 'p' or 'P':
                var end = pattern.IndexOf('}', i);
                if (end < 0)
                {
                    return false;
                }

                output.Append('[').Append(pattern, i, end + 1 - i).Append(@"-[\n]]");
                i = end + 1;
                return true;
            case 'x' or 'u':
                var digits = ch == 'x' ? 2 : 4;
                if (i + 2 + digits > pattern.Length)
                {
                    return false;
                }

                var code = pattern.AsSpan(i + 2, digits);
                if (code.TrimStart('0').Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    output.Append(Never);
                }
                else
                {
                    output.Append(pattern, i, 2 + digits);
                }

                i += 2 + digits;
                return true;
            case 'c' or (>= '0' and <= '9'):
                // \cJ and \012 are line feeds, and \12 is one unless the pattern has twelve groups.
                if (ch is 'c' or '0' || (i + 2 < pattern.Length && char.IsAsciiDigit(pattern[i + 2])))
                {
                    return false;
                }

                break;
        }

        output.Append(pattern, i, 2);
        i += 2;
        return true;
    }

    private static bool TryClass(string pattern, ref int i, StringBuilder output)
    {
        var at = i + 1;
        var negated = at < pattern.Length && pattern[at] == '^';
        output.Append('[');
        if (negated)
        {
            output.Append(@"^\n");
            at++;
        }

        var first = true;
        var reachesLineFeed = false;
        while (at < pattern.Length)
        {
            var ch = pattern[at];
            if (ch == ']' && !first)
            {
                if (!negated && reachesLineFeed)
                {
                    output.Append(@"-[\n]");
                }

                output.Append(']');
                i = at + 1;
                return true;
            }

            var next = at + 1 < pattern.Length ? pattern[at + 1] : '\0';
            switch (ch)
            {
                case '\\':
                    if (at + 1 >= pattern.Length)
                    {
                        return false;
                    }

                    var length = next == 'c' ? 3 : 2;
                    if (at + length > pattern.Length)
                    {
                        return false;
                    }

                    reachesLineFeed |= char.IsAsciiLetterOrDigit(next) && next is not ('w' or 'd' or 'S');
                    output.Append(pattern, at, length);
                    at += length;
                    break;
                case '-' when next == '[':
                    if (first || !TrySubtraction(pattern, ref at, output, negated))
                    {
                        return false;
                    }

                    i = at;
                    return true;
                case '[' when next == ':':
                    var name = pattern.IndexOf(":]", at + 2, StringComparison.Ordinal);
                    if (name >= 0)
                    {
                        return false;
                    }

                    output.Append(ch);
                    at++;
                    break;
                case '-' when first || next == ']':
                case ']':
                    output.Append('\\').Append(ch);
                    at++;
                    break;
                default:
                    reachesLineFeed |= ch <= '\n';
                    output.Append(ch);
                    at++;
                    break;
            }

            first = false;
        }

        return false;
    }

    /// <summary>The <c>-[sub]]</c> end of a class. Adds the line feed to <c>sub</c> when the base may have it.</summary>
    private static bool TrySubtraction(string pattern, ref int at, StringBuilder output, bool negatedBase)
    {
        var start = at;
        at += 2;
        if (at < pattern.Length && pattern[at] is '^' or ']' or '-')
        {
            return false;
        }

        while (at < pattern.Length && pattern[at] != ']')
        {
            if (pattern[at] == '[')
            {
                return false;
            }

            at += pattern[at] == '\\' ? 2 : 1;
        }

        if (at + 1 >= pattern.Length || pattern[at + 1] != ']')
        {
            return false;
        }

        output.Append("-[").Append(negatedBase ? "" : @"\n").Append(pattern, start + 2, at - start);
        at += 2;
        return true;
    }
}
