using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Text;
using Ngrep.Text;

namespace Ngrep.Search;

/// <summary>
/// Searches a file in windows that start and end at line boundaries. Windows are matched in parallel and
/// joined in file order, so the result is the one the whole file gives and memory does not grow with its size.
/// Only for a plan with <see cref="MatchPlan.SplitsAtLines"/>.
/// </summary>
internal static class LargeFile
{
    public const int WindowBytes = 2 * 1024 * 1024;

    private const int ProbeBytes = 64 * 1024;

    private static ReadOnlySpan<byte> Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Not examined when the file cannot be read. Rows go to the plan's raw writer as each group of windows
    /// finishes, and other results are added to <paramref name="matches"/>.
    /// </summary>
    public static ConfirmResult Collect(ConfirmFile file, MatchPlan plan, int windowBytes, List<SearchMatch> matches, CancellationToken cancellation)
    {
        var join = new Join(file, plan, matches);
        try
        {
            using var source = new FileWindows(file.FullPath);
            var length = source.Length;
            var probe = new byte[ProbeBytes + Bom.Length];
            var windows = new List<Window>();
            var next = 0L;
            while (next < length && !join.Done)
            {
                windows.Clear();
                while (next < length && windows.Count < Math.Max(1, plan.Workers))
                {
                    var end = WindowEnd(source, next, length, windowBytes, probe);
                    windows.Add(new Window(next, end, end == length));
                    next = end;
                }

                try
                {
                    Match(source, windows, file, plan, cancellation);
                    foreach (var window in windows)
                    {
                        join.Add(window);
                    }
                }
                finally
                {
                    foreach (var window in windows)
                    {
                        window.Read?.Dispose();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Rows that are already printed still count as a match.
            if (!join.Matched)
            {
                return ConfirmResult.Skip;
            }
        }
        finally
        {
            join.Release();
        }

        return new ConfirmResult(Examined: true, join.Matched) { Lines = join.Lines };
    }

    private static void Match(FileWindows source, List<Window> windows, ConfirmFile file, MatchPlan plan, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (windows.Count == 1)
        {
            windows[0].Match(source, file, plan);
            return;
        }

        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = windows.Count, CancellationToken = cancellation };
            Parallel.For(0, windows.Count, options, i => windows[i].Match(source, file, plan));
        }
        catch (AggregateException ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }
    }

    /// <summary>
    /// The last line boundary at most <paramref name="windowBytes"/> after <paramref name="start"/>, or the end
    /// of the line there when it is longer than that. A boundary before a byte order mark does not count,
    /// because only the mark at the start of the file is not text.
    /// </summary>
    private static long WindowEnd(FileWindows source, long start, long length, int windowBytes, byte[] probe)
    {
        var target = start + windowBytes;
        if (target >= length)
        {
            return length;
        }

        for (var to = target; to > start;)
        {
            var from = Math.Max(start, to - ProbeBytes);
            var size = (int)(to - from);
            var bytes = probe.AsSpan(0, source.Copy(from, probe.AsSpan(0, size + Bom.Length)));
            for (var search = Math.Min(size, bytes.Length); (search = bytes[..search].LastIndexOf((byte)'\n')) >= 0;)
            {
                if (!bytes[(search + 1)..].StartsWith(Bom))
                {
                    return from + search + 1;
                }
            }

            to = from;
        }

        for (var from = target; from < length; from += ProbeBytes)
        {
            var bytes = probe.AsSpan(0, source.Copy(from, probe));
            var size = Math.Min(ProbeBytes, bytes.Length);
            for (var at = 0; at < size; at++)
            {
                var skip = bytes[at..size].IndexOf((byte)'\n');
                if (skip < 0)
                {
                    break;
                }

                at += skip;
                if (!bytes[(at + 1)..].StartsWith(Bom))
                {
                    return from + at + 1;
                }
            }
        }

        return length;
    }

    private sealed class Window(long start, long end, bool last)
    {
        private byte[]? _body;

        public PooledBytes? Read { get; private set; }

        public ConfirmResult Result { get; private set; }

        public List<SearchMatch> Matches { get; } = [];

        /// <summary>Rows into <see cref="Body"/>, with line numbers that start at 1 in this window.</summary>
        public RawLine[] Rows { get; private set; } = [];

        public ReadOnlySpan<byte> Body => _body is { } body ? body : Read!.Span[TextFiles.Utf8BomLength(Read.Span)..];

        public int LineFeeds { get; private set; }

        public long Characters { get; private set; }

        public void Match(FileWindows source, ConfirmFile file, MatchPlan plan)
        {
            if (end - start > TextFiles.MaxTextBytes)
            {
                // One line that no string can hold. It is skipped, and it still counts as a line.
                LineFeeds = 1;
                return;
            }

            // A pattern that matches an empty line also matches after the last line feed of the text. That is
            // not a line of the file here, so the window leaves its last line feed out. -v has no such match.
            LineFeeds = last || plan.Invert ? 0 : 1;
            var read = source.Read(start, (int)(end - start) - LineFeeds);
            Read = read;
            var bytes = read.Span;
            Result = Searcher.Confirm(
                read,
                file,
                plan.WriteRaw == null
                    ? plan with { RawTextLines = false }
                    : plan with { WriteRaw = (_, _, rows) => Rows = rows.ToArray() },
                Matches,
                stats: null,
                filesWithoutMatch: null,
                new SearchTally(),
                errorIfUnreadable: false);
            if (Result.RawRows is { } copied)
            {
                _body = Result.RawBody;
                Rows = copied.ToArray();
            }
            else if (plan.WriteRaw != null && Matches.Count > 0)
            {
                EncodeMatches(plan);
            }

            if (plan.CountLinesOnly || plan.StopAtFirst || plan.ExistenceOnly)
            {
                return;
            }

            if (!plan.RawTextLines)
            {
                Characters = Encoding.UTF8.GetCharCount(bytes[TextFiles.Utf8BomLength(bytes)..]) + LineFeeds;
            }

            LineFeeds += bytes.Count((byte)'\n');
        }

        /// <summary>
        /// Makes rows of matches that came from decoded text. Other windows of the file can have rows, and a
        /// file is printed in order only when all of its windows do.
        /// </summary>
        private void EncodeMatches(MatchPlan plan)
        {
            var body = new ArrayBufferWriter<byte>();
            var rows = new List<RawLine>(Matches.Count);
            foreach (var match in Matches)
            {
                if (plan.OneRowPerLine && rows.Count > 0 && rows[^1].Line == match.Line)
                {
                    continue;
                }

                var start = body.WrittenCount;
                Encoding.UTF8.GetBytes(plan.RawMatchText && !plan.OneRowPerLine ? match.Text : match.LineText, body);
                rows.Add(new RawLine(match.Line, match.Column, start, body.WrittenCount - start));
            }

            _body = body.WrittenSpan.ToArray();
            Rows = [.. rows];
            Matches.Clear();
        }
    }

    private sealed class Join(ConfirmFile file, MatchPlan plan, List<SearchMatch> matches)
    {
        private int _lineFeeds;
        private long _characters;
        private bool _locked;

        public bool Matched { get; private set; }

        public int Lines { get; private set; }

        public bool Done { get; private set; }

        public void Add(Window window)
        {
            if (Done)
            {
                return;
            }

            var left = (plan.MaxCount ?? int.MaxValue) - Lines;
            if (window.Result.Matched)
            {
                Matched = true;
                if (window.Rows.Length > 0)
                {
                    Lines += Write(window, left);
                }
                else if (window.Matches.Count > 0)
                {
                    MatchLimits.Trim(window.Matches, left);
                    Lines += Searcher.CountMatchedLines(window.Matches);
                    if (!plan.CountLinesOnly)
                    {
                        foreach (var match in window.Matches)
                        {
                            matches.Add(match with { Line = match.Line + _lineFeeds, Offset = match.Offset + _characters });
                        }
                    }
                }
                else
                {
                    Lines += Math.Min(left, Math.Max(0, window.Result.Lines));
                }
            }

            Done = Lines >= (plan.MaxCount ?? int.MaxValue) || (Matched && (plan.StopAtFirst || (plan.ExistenceOnly && !plan.CollectAll)));
            _lineFeeds += window.LineFeeds;
            _characters += window.Characters;
        }

        /// <summary>
        /// The lock is kept until the file is finished, so that rows of another file cannot come between two
        /// windows. Matching a window never takes it.
        /// </summary>
        private int Write(Window window, int maxLines)
        {
            var rows = window.Rows;
            var lines = 0;
            var line = 0;
            var count = 0;
            for (; count < rows.Length; count++)
            {
                if (rows[count].Line != line)
                {
                    if (lines == maxLines)
                    {
                        break;
                    }

                    lines++;
                    line = rows[count].Line;
                }

                rows[count] = rows[count] with { Line = line + _lineFeeds };
            }

            if (plan.OutputLock != null && !_locked)
            {
                Monitor.Enter(plan.OutputLock, ref _locked);
            }

            plan.WriteRaw!(file.RelativePath, window.Body, rows.AsSpan(0, count));
            return lines;
        }

        public void Release()
        {
            if (_locked)
            {
                Monitor.Exit(plan.OutputLock!);
                _locked = false;
            }
        }
    }
}
