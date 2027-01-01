using System.Collections.Concurrent;
using System.Diagnostics;
using Ngrep.Ignore;
using Ngrep.Text;

namespace Ngrep.Search;

internal readonly record struct ContextLine(int Line, string Text, int Offset = 0);

internal readonly record struct SearchMatch(
    string Path,
    int Line,
    int Column,
    string Text,
    string LineText,
    IReadOnlyList<ContextLine>? Before = null,
    IReadOnlyList<ContextLine>? After = null,
    long Offset = 0);

internal enum ReportMode
{
    Matches,
    FilesWithMatches,
    FilesWithoutMatch,
    Count,
    Quiet,
}

internal sealed class SearchQuery
{
    public required string Pattern { get; init; }

    public IReadOnlyList<string> AdditionalPatterns { get; init; } = [];

    public required string Path { get; init; }

    /// <summary>
    /// Path the user named, when several roots are searched. Result paths are printed under it
    /// so two roots that both contain <c>App.cs</c> stay distinct. Null keeps the single-root
    /// path (the directory that was scanned, or the file name). <c>.</c> stays null.
    /// </summary>
    public string? DisplayRoot { get; init; }

    /// <summary>
    /// Read file contents from <see cref="StandardInput"/> (or process stdin) instead of <see cref="Path"/>.
    /// Ignore rules, globs, and types do not apply: the stream is the whole search.
    /// </summary>
    public bool SearchStdin { get; init; }

    /// <summary>Content bytes when <see cref="SearchStdin"/> is set. Null opens process stdin.</summary>
    public Stream? StandardInput { get; init; }

    public bool IgnoreCase { get; init; }

    /// <summary>
    /// Per-pattern case folding when smart-case patterns disagree.
    /// Null when every pattern uses <see cref="IgnoreCase"/>.
    /// </summary>
    public bool[]? PatternIgnoreCase { get; init; }

    public bool Regex { get; init; }

    public bool WordRegexp { get; init; }

    public bool InvertMatch { get; init; }

    /// <summary>Whole-line match (<c>-x</c>). The line text, with a trailing CR removed, must match.</summary>
    public bool LineRegexp { get; init; }

    /// <summary>Suppress missing-path and named-unreadable diagnostics (<c>-s</c>). Exit code stays 2.</summary>
    public bool NoMessages { get; init; }

    public bool NoIgnore { get; init; }

    public bool NoIgnoreVcs { get; init; }

    public bool IncludeHidden { get; init; }

    /// <summary><c>-L</c> / <c>--follow</c>. Follow symbolic links while walking.</summary>
    public bool FollowSymlinks { get; init; }

    /// <summary>
    /// Ripgrep <c>-d</c> / <c>--max-depth</c>. Null does not cap depth.
    /// 0 is the start path (a directory is not listed). 1 is its immediate children.
    /// </summary>
    public int? MaxDepth { get; init; }

    /// <summary><c>--binary</c> / the third <c>-u</c>. Search files with a NUL in the first 8 KiB and print matching lines.</summary>
    public bool SearchBinary { get; init; }

    /// <summary>
    /// <c>-a</c> / <c>--text</c>. Same read as <see cref="SearchBinary"/>: a NUL in the first 8 KiB
    /// does not skip the file, and matching lines are printed. Ripgrep's <c>--binary</c> prints
    /// <c>binary file matches</c> instead of the line; this is the ripgrep flag that prints the line.
    /// </summary>
    public bool SearchText { get; init; }

    public bool Multiline { get; init; }

    public bool MultilineDotAll { get; init; }

    /// <summary><c>-P</c> / <c>--pcre</c>. Backtracking interpreter instead of the non-backtracking engine.</summary>
    public bool Backtracking { get; init; }

    public ReportMode Report { get; init; }

    /// <summary>When set, <c>-l</c> does not stop at the first hit, so line stats are complete.</summary>
    public bool Stats { get; init; }

    /// <summary>
    /// Plain text prints one row per matching line. The search then keeps only the first hit
    /// on each line instead of materializing every hit for the writer to discard.
    /// </summary>
    public bool OneRowPerLine { get; init; }

    /// <summary>The writer can take line byte ranges instead of decoded line strings.</summary>
    public bool RawTextLines { get; init; }

    /// <summary>With <see cref="RawTextLines"/> and not <see cref="OneRowPerLine"/>: a row is the match, as for <c>-o</c>, and not its line.</summary>
    public bool RawMatchText { get; init; }

    public int BeforeContext { get; init; }

    public int AfterContext { get; init; }

    /// <summary>
    /// Matching lines per file before that file is stopped. Null means no limit.
    /// 0 reports nothing and does not read file bytes.
    /// </summary>
    public int? MaxCount { get; init; }

    public IReadOnlyList<GlobSpec> Globs { get; init; } = [];

    /// <summary><c>--ignore-file</c> paths, in command-line order. Earlier files lose to later ones.</summary>
    public IReadOnlyList<string> IgnoreFiles { get; init; } = [];

    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> TypeNots { get; init; } = [];

    public IReadOnlyList<string> TypeAdds { get; init; } = [];

    /// <summary>0 uses <c>NGREP_THREADS</c>, then <c>NETGREP_THREADS</c>, or <see cref="Environment.ProcessorCount"/>.</summary>
    public int MaxDegreeOfParallelism { get; init; }

    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// When false, a file with nothing to print is not handed to <see cref="SearchEvents"/>.
    /// Terminal auto-heading and <c>--files-without-match</c> still need every examined file.
    /// </summary>
    public bool EmitEmptyFiles { get; init; } = true;

    /// <summary>
    /// False when the selected report never prints a line, so a match can skip the line
    /// text. Set by the CLI from the report and the output format.
    /// </summary>
    public bool NeedLineText { get; init; } = true;

    /// <summary>False when nothing reads the matched slice's text (plain text output, counts, lists).</summary>
    public bool NeedMatchText { get; init; } = true;

    /// <summary>
    /// When set, matches are handed off as each file is confirmed and are not retained.
    /// A content scan emits as soon as the file is confirmed and does not wait for the rest of the walk.
    /// </summary>
    public SearchEvents? Events { get; init; }
}

internal sealed class SearchEvents
{
    public Action<SearchBatch>? Batch { get; init; }

    /// <summary>Opt into synchronous UTF-8 rows on the scanning worker. Batch still receives counts.</summary>
    public RawLineWriter? WriteRaw { get; init; }

    /// <summary>The lock <see cref="WriteRaw"/> takes. A caller that holds it writes several times without rows of another file in between.</summary>
    public object? OutputLock { get; init; }

    /// <summary>
    /// When true, the parallel scheduler holds one lock for the whole batch callback.
    /// Quiet and match streaming set this false. Quiet then takes no lock: the counters
    /// are atomic and the callback writes nothing. Match streaming formats on the worker
    /// and locks only to write that file's buffer.
    /// </summary>
    public bool SerializeBatch { get; init; } = true;

    /// <summary>
    /// Called once before parallel workers start when <see cref="SerializeBatch"/> is false.
    /// Match streaming uses this to switch the writer to per-worker buffers.
    /// </summary>
    public Action? BeginConcurrent { get; init; }
}

internal readonly struct SearchBatch
{
    public required string Path { get; init; }

    public required List<SearchMatch> Matches { get; init; }

    public bool Examined { get; init; }

    public bool Matched { get; init; }

    /// <summary>Row bodies already encoded as UTF-8. The writer prints these instead of decoded text.</summary>
    public byte[]? RawBody { get; init; }

    /// <summary>One entry per printed row, indexing <see cref="RawBody"/>.</summary>
    public List<RawLine>? RawRows { get; init; }

    /// <summary>Distinct matching lines, when the scan counted them without building records.</summary>
    public int Lines { get; init; }
}

/// <summary>
/// One printed row's body inside the per-file byte buffer. The search builds it on a worker;
/// the writer prints it on the consumer thread so output order is the same as before.
/// </summary>
internal readonly record struct RawLine(int Line, int Column, int Start, int Length, RawKind Kind = RawKind.Match);

internal enum RawKind : byte
{
    Match,
    Context,

    /// <summary>The <c>--</c> between two groups of lines that are not next to each other.</summary>
    Break,
}

internal sealed class SearchOutcome
{
    public required IReadOnlyList<SearchMatch> Matches { get; init; }

    /// <summary><c>parallel</c> when confirmation used more than one worker; otherwise <c>sequential</c>.</summary>
    public string Confirmation { get; init; } = "sequential";

    public int Workers { get; init; } = 1;

    public IReadOnlyList<string> FilesWithoutMatch { get; init; } = [];

    public int FilesSearched { get; init; }

    public int FilesMatched { get; init; }

    public int LinesMatched { get; init; }

    public int MatchCount { get; init; }

    public int WithoutCount { get; init; }

    /// <summary>True when matches were handed to <see cref="SearchEvents"/> and <see cref="SearchOutcome.Matches"/> is empty.</summary>
    public bool Streamed { get; init; }

    public long ElapsedMilliseconds { get; init; }
}

internal sealed class SearchTally
{
    private int _searched;
    private int _matched;

    public int FilesSearched => Volatile.Read(ref _searched);

    public int FilesMatched => Volatile.Read(ref _matched);

    public void File(bool matched)
    {
        Interlocked.Increment(ref _searched);
        if (matched)
        {
            Interlocked.Increment(ref _matched);
        }
    }
}

internal static class Searcher
{
    /// <summary>Test hook. Invoked with the relative path before a file is read.</summary>
    internal static Action<string>? BeforeConfirm { get; set; }

    public static async Task<SearchOutcome> Search(SearchQuery query)
    {
        query.CancellationToken.ThrowIfCancellationRequested();
        if (query.MaxDepth is < 0)
        {
            throw new ArgumentException("--max-depth must be >= 0.");
        }

        if (query.SearchStdin)
        {
            return await SearchStandardInput(query);
        }

        var clock = Stopwatch.StartNew();
        var tally = new SearchTally();
        var workers = ResolveWorkers(query);
        var plan = MatchPlan.Create(query) with { Workers = workers };
        var start = Path.GetFullPath(query.Path);
        if (!File.Exists(start) && !Directory.Exists(start))
        {
            throw new SearchPathException($"Path not found: {start}", query.NoMessages);
        }

        if (HiddenPaths.ContainsHardSkip(start))
        {
            return Finish([], workers: 1, without: null, tally, clock);
        }

        // ripgrep treats 0 as legal and searches nothing. The path is still checked above.
        if (query.MaxCount == 0)
        {
            return Finish([], workers: 1, without: null, tally, clock);
        }

        return await ScanAndFinish(start, plan, workers, query, tally, clock);
    }

    /// <summary>
    /// One stream. Binary and oversize follow the file rules and are not errors.
    /// </summary>
    private static async Task<SearchOutcome> SearchStandardInput(SearchQuery query)
    {
        query.CancellationToken.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        var tally = new SearchTally();
        var plan = MatchPlan.Create(query);
        var stream = query.Events?.Batch != null ? new StreamCount(query.Events) : null;
        var without = stream == null && plan.Report == ReportMode.FilesWithoutMatch ? new ConcurrentBag<string>() : null;
        var matches = new List<SearchMatch>();
        var file = new ConfirmFile(StandardInput.DisplayPath, StandardInput.DisplayPath);
        var result = await TryCollectStreamAsync(file, plan, matches, without, tally, query);
        if (stream != null)
        {
            stream.AcceptFile(StandardInput.DisplayPath, matches, result);
            return FinishStream(workers: 1, stream, tally, clock);
        }

        return Finish(matches, workers: 1, without, tally, clock);
    }

    private static int ResolveWorkers(SearchQuery query) => WorkerCount.Resolve(query.MaxDegreeOfParallelism);

    private static async Task<SearchOutcome> ScanAndFinish(
        string start,
        MatchPlan plan,
        int workers,
        SearchQuery query,
        SearchTally tally,
        Stopwatch clock)
    {
        var scanned = await ContentScan(start, plan, workers, query.CancellationToken, tally, query);
        if (scanned.Stream != null)
        {
            return FinishStream(scanned.Workers, scanned.Stream, tally, clock);
        }

        return Finish(scanned.Matches, scanned.Workers, scanned.Without, tally, clock);
    }

    private static async Task<ScanResult> ContentScan(
        string start,
        MatchPlan plan,
        int workers,
        CancellationToken cancellation,
        SearchTally tally,
        SearchQuery query)
    {
        var stream = query.Events?.Batch != null ? new StreamCount(query.Events) : null;
        var without = stream == null && plan.Report == ReportMode.FilesWithoutMatch ? new ConcurrentBag<string>() : null;
        if (File.Exists(start))
        {
            var parent = Path.GetDirectoryName(start) ?? start;
            var relative = Path.GetFileName(start);
            var matches = new List<SearchMatch>();
            // includeHidden so a path the user named is not treated as skipped merely for being a dotfile.
            if ((plan.Ignore == IgnorePolicy.None || !IsIgnoredFile(parent, start, plan.Ignore)) && plan.Filter.Accepts(relative))
            {
                var shown = DisplayPath(query.DisplayRoot, relative, rootIsFile: query.DisplayRoot != null);
                var result = await TryCollectAsync(new ConfirmFile(start, shown), plan, matches, stats: null, without, tally, cancellation, errorIfUnreadable: true, checkExists: false);
                stream?.AcceptFile(shown, matches, result);
            }

            return new ScanResult(matches, 1, without, stream);
        }

        var stats = new WalkStats();
        var degree = workers > 1 ? workers : 1;
        var stopOnMatch = plan.Report == ReportMode.Quiet && plan.StopAtFirst;
        ConfirmFile Show(ConfirmFile file) =>
            new(file.FullPath, DisplayPath(query.DisplayRoot, file.RelativePath, rootIsFile: false));
        if (stream != null)
        {
            // The work queue lists and reads on the same workers. Quiet used to take the
            // single-producer channel instead, which made a full-tree miss much slower than
            // the same miss printed as a dump. stopOnMatch still ends the walk at the first hit.
            var events = query.Events!;
            if (degree > 1 && !events.SerializeBatch)
            {
                events.BeginConcurrent?.Invoke();
            }

            await AsyncScheduler.EmitScan(
                start,
                stats,
                plan.Ignore,
                plan.IncludeHidden,
                query.MaxDepth,
                query.FollowSymlinks,
                plan.Filter,
                degree,
                cancellation,
                (file, local, token) => TryCollectAsync(Show(file), plan, local, stats, filesWithoutMatch: null, tally, token),
                (file, matches, result) => stream.Accept(new EmitJob(Show(file)), matches, result),
                query.EmitEmptyFiles,
                stopOnMatch,
                events.SerializeBatch);
            return new ScanResult([], degree, null, stream);
        }

        var found = await AsyncScheduler.Scan(
            start,
            stats,
            plan.Ignore,
            plan.IncludeHidden,
            query.MaxDepth,
            query.FollowSymlinks,
            plan.Filter,
            degree,
            cancellation,
            (file, local, token) => TryCollectAsync(Show(file), plan, local, stats, without, tally, token),
            stopOnMatch);

        return new ScanResult(found, degree, without, stream);
    }

    private readonly struct ScanResult(List<SearchMatch> matches, int workers, ConcurrentBag<string>? without, StreamCount? stream)
    {
        public List<SearchMatch> Matches { get; } = matches;

        public int Workers { get; } = workers;

        public ConcurrentBag<string>? Without { get; } = without;

        public StreamCount? Stream { get; } = stream;
    }

    private static bool IsIgnoredFile(string walkRoot, string fullPath, IgnorePolicy policy) =>
        TreeWalker.IsIgnoredFile(walkRoot, fullPath, policy);

    private static async ValueTask<ConfirmResult> TryCollectStreamAsync(
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        SearchQuery query)
    {
        BeforeConfirm?.Invoke(file.RelativePath);
        var stop = ByteConfirm.ArmFresh(plan);
        try
        {
            var input = query.StandardInput ?? StandardInput.Open();
            using var read = await TextFiles.ReadStreamAsync(input, stop, query.CancellationToken, plan.SearchBinary);
            ByteConfirm.Adopt(stop);
            if (MatchLoaded(read, file, plan, matches, stats: null, filesWithoutMatch, tally, errorIfUnreadable: true, raw: null, out var text, out var examined, out var matched, out var countedLines))
            {
                var done = new ConfirmResult(examined, matched);
                if (countedLines >= 0)
                {
                    done = done with { Lines = countedLines };
                }

                return done;
            }

            matched = CollectDecoded(text, file, plan, matches, filesWithoutMatch, tally, out var decodedLines);
            return new ConfirmResult(true, matched) { Lines = decodedLines };
        }
        finally
        {
            ByteConfirm.Disarm();
        }
    }

    private static ValueTask<ConfirmResult> TryCollectAsync(
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        WalkStats? stats,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        CancellationToken cancellation,
        bool errorIfUnreadable = false,
        bool checkExists = false)
    {
        if (checkExists && !File.Exists(file.FullPath))
        {
            return new ValueTask<ConfirmResult>(ConfirmResult.Skip);
        }

        BeforeConfirm?.Invoke(file.RelativePath);
        var stop = ByteConfirm.ArmFresh(plan) ?? GapEarlyStop.TryArm(plan);
        try
        {
            using var read = TextFiles.Read(file.FullPath, stop, plan.SearchBinary, cancellation, plan.SplitsAtLines ? TextFiles.SplitBytes : TextFiles.MaxTextBytes);
            if (read.Kind == ReadKind.TooLarge && plan.SplitsAtLines)
            {
                GapEarlyStop.Disarm();
                var joined = LargeFile.Collect(file, plan, LargeFile.WindowBytes, matches, cancellation);
                if (joined.Examined)
                {
                    tally.File(joined.Matched);
                    if (!joined.Matched)
                    {
                        filesWithoutMatch?.Add(file.RelativePath);
                    }

                    return new ValueTask<ConfirmResult>(joined);
                }

                using var unreadable = PooledBytes.Unreadable();
                return new ValueTask<ConfirmResult>(Confirm(unreadable, file, plan, matches, stats, filesWithoutMatch, tally, errorIfUnreadable));
            }

            ByteConfirm.Adopt(stop);
            if (plan.Contextless is { } contextless && read.Kind == ReadKind.Ok)
            {
                if (TryCollectRawContext(read, file, plan, contextless, filesWithoutMatch, tally, out var withContext))
                {
                    return new ValueTask<ConfirmResult>(withContext);
                }

                ByteConfirm.Adopt(stop);
            }

            return new ValueTask<ConfirmResult>(Confirm(read, file, plan, matches, stats, filesWithoutMatch, tally, errorIfUnreadable));
        }
        finally
        {
            ByteConfirm.Disarm();
            GapEarlyStop.Disarm();
        }
    }

    /// <summary>Matches bytes that are already in memory.</summary>
    internal static ConfirmResult Confirm(
        PooledBytes read,
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        WalkStats? stats,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        bool errorIfUnreadable)
    {
        var raw = plan.RawTextLines && plan.Contextless == null ? RawSink.Rent(plan.WriteRaw != null) : null;
        if (MatchLoaded(read, file, plan, matches, stats, filesWithoutMatch, tally, errorIfUnreadable, raw, out var text, out var examined, out var matched, out var countedLines))
        {
            var done = Done(plan, matches, examined, matched);
            if (raw?.Rows is { Count: > 0 })
            {
                if (plan.WriteRaw is { } write)
                {
                    // Keep the map or pooled buffer alive until formatting finishes.
                    // No rows are published before the whole file has been validated.
                    var bytes = read.Span;
                    var rows = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(raw.Rows);
                    write(file.RelativePath, bytes[TextFiles.Utf8BomLength(bytes)..], rows);
                    done = done with { Lines = raw.LineCount() };
                }
                else
                {
                    raw.Complete();
                    done = done with { RawBody = raw.Body, RawRows = raw.CopyRows(), Lines = raw.LineCount() };
                }

                raw.Clear();
            }
            else if (countedLines >= 0)
            {
                done = done with { Lines = countedLines };
            }

            return done;
        }

        if (TryCollectRaw(text, read.Span, file, plan, matches, filesWithoutMatch, tally, out var rawBody, out var rawRows, out var rawMatched))
        {
            var result = Done(plan, matches, examined: true, rawMatched, raw: true);
            return result with { RawBody = rawBody, RawRows = rawRows, Lines = rawRows?.Count ?? 0 };
        }

        matched = CollectDecoded(text, file, plan, matches, filesWithoutMatch, tally, out var decodedLines);
        return Done(plan, matches, examined: true, matched) with { Lines = decodedLines };
    }

    /// <summary>
    /// Finds the matching lines as if no context was asked for, then adds the lines around them from the
    /// file bytes. False when a row needs the decoded text, which then starts over.
    /// </summary>
    private static bool TryCollectRawContext(
        PooledBytes read,
        ConfirmFile file,
        MatchPlan plan,
        MatchPlan contextless,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        out ConfirmResult result)
    {
        result = default;
        var raw = RawSink.Rent(borrow: true);
        if (!MatchLoaded(read, file, contextless, [], stats: null, filesWithoutMatch: null, new SearchTally(), errorIfUnreadable: false, raw, out _, out var examined, out var matched, out _))
        {
            return false;
        }

        var lines = raw.Rows.Count;
        var bytes = read.Span;
        bytes = bytes[TextFiles.Utf8BomLength(bytes)..];
        if (!raw.TryAddContext(bytes, plan.Before, plan.After))
        {
            return false;
        }

        tally.File(matched);
        result = new ConfirmResult(examined, matched) { Lines = lines };
        if (lines == 0)
        {
            filesWithoutMatch?.Add(file.RelativePath);
        }
        else if (plan.WriteRaw is { } write)
        {
            write(file.RelativePath, bytes, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(raw.Rows));
        }
        else
        {
            raw.CopyBodies(bytes);
            raw.Complete();
            result = result with { RawBody = raw.Body, RawRows = raw.CopyRows() };
        }

        raw.Clear();
        return true;
    }

    /// <summary>
    /// Builds the printed rows for a plain text report from the file bytes, with no line
    /// strings. Runs on a worker, so it only fills a buffer; the consumer thread prints.
    /// </summary>
    private static bool TryCollectRaw(
        string text,
        ReadOnlySpan<byte> bytes,
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        out byte[]? body,
        out List<RawLine>? rows,
        out bool matched)
    {
        body = null;
        rows = null;
        matched = false;
        // Inverted rows are collected from the file bytes before this decode. This
        // collector only prints positive matches, so an invert the byte path could
        // not prove falls through to the decoded matcher.
        if (!plan.RawTextLines || !plan.OneRowPerLine || plan.Invert || plan.WantsContext || plan.CollectAll)
        {
            return false;
        }

        if (!System.Text.Ascii.IsValid(bytes))
        {
            return false;
        }

        var lines = new List<RawLine>();
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(1 << 16);
        MatchPlan.CollectRawLines(text, bytes, plan, lines, buffer);
        tally.File(lines.Count > 0);
        if (lines.Count == 0)
        {
            filesWithoutMatch?.Add(file.RelativePath);
            return true;
        }

        body = buffer.WrittenSpan.ToArray();
        rows = lines;
        matched = true;
        return true;
    }

    /// <summary>
    /// Drops matching lines past <c>-m</c>. Callers stop their own scan; this keeps every
    /// path, including ones that already buffered the file, inside the same limit.
    /// </summary>
    private static ConfirmResult Done(MatchPlan plan, List<SearchMatch> matches, bool examined, bool matched, bool raw = false)
    {
        if (plan.MaxCount is int max && matches.Count > 0)
        {
            MatchLimits.Trim(matches, max);
            // Files-without-match can record a hit without storing lines. Only a list
            // that actually held matches is rewritten from what remains after the limit.
            matched = matches.Count > 0;
        }

        return new ConfirmResult(examined, matched, raw);
    }

    /// <summary>True when the file is finished. False when <paramref name="text"/> must be matched as a string.</summary>
    private static bool MatchLoaded(
        PooledBytes read,
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        WalkStats? stats,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        bool errorIfUnreadable,
        RawSink? raw,
        out string text,
        out bool examined,
        out bool matched,
        out int countedLines)
    {
        text = "";
        examined = false;
        matched = false;
        countedLines = -1;
        switch (read.Kind)
        {
            case ReadKind.TooLarge:
                stats?.IncrementSkippedTooLarge();
                return true;
            case ReadKind.Binary:
                stats?.IncrementSkippedBinary();
                return true;
            case ReadKind.Unreadable:
                stats?.IncrementSkippedUnreadable();
                if (errorIfUnreadable)
                {
                    throw new SearchPathException($"Unreadable: {file.FullPath}", plan.NoMessages);
                }

                return true;
        }

        // Plain text output can print the file bytes as they are, so try that before the
        // confirm that would decode every matching line into a SearchMatch.
        if (raw != null && ByteConfirm.TryHandleRaw(read.Span, plan, raw, out var rawMatched))
        {
            tally.File(rawMatched);
            if (!rawMatched)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = rawMatched;
            return true;
        }

        raw?.Clear();

        if (plan.ExistenceOnly && ByteConfirm.TryExists(read.Span, plan, out var exists))
        {
            tally.File(exists);
            examined = true;
            matched = exists;
            countedLines = exists ? 1 : 0;
            return true;
        }

        if (plan.CountLinesOnly && ByteConfirm.TryCountLines(read.Span, plan, out var literalLines))
        {
            tally.File(literalLines > 0);
            if (literalLines == 0)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = literalLines > 0;
            countedLines = literalLines;
            return true;
        }

        if (!plan.RawOnly && ByteConfirm.TryHandle(read.Span, file.RelativePath, plan, matches, out var byteMatched))
        {
            tally.File(byteMatched);
            if (!byteMatched)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = byteMatched;
            return true;
        }

        // ASCII regex spans come from the byte meta-engine. Non-ASCII, -x, context, and
        // invert stay on the string engine so Unicode \w / -w / case folding do not change.
        if (plan.Metas != null && MatchPlan.TryCollectMeta(read.Span, file.RelativePath, plan, matches, raw, out var metaMatched, out var metaLines))
        {
            tally.File(metaMatched);
            if (!metaMatched)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = metaMatched;
            countedLines = metaLines;
            return true;
        }

        raw?.Clear();

        // The byte engine above scans for the literals itself and takes most ASCII files.
        // What is left reads the file line by line, so a file without the literals stops here.
        if (!plan.Invert && plan.Literals != null && plan.Literals.Misses(read.Span, plan.PrefilterIgnoreCase)
            && !plan.HasFoldedKelvin(read.Span))
        {
            tally.File(matched: false);
            filesWithoutMatch?.Add(file.RelativePath);
            examined = true;
            return true;
        }

        if (MatchPlan.TryCollectMixed(read.Span, file.RelativePath, plan, matches, raw, out var mixedMatched, out var mixedLines))
        {
            tally.File(mixedMatched);
            if (!mixedMatched)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = mixedMatched;
            countedLines = mixedLines;
            return true;
        }

        raw?.Clear();

        // A Pike VM walks every byte, so narrow to candidate lines first. This is the
        // same literal filter the no-automaton path uses, and it leaves non-ASCII files
        // to the automaton below.
        if (plan.BytePrefilterFirst && MatchPlan.TryCollectBytes(read.Span, file.RelativePath, plan, matches, raw, out var narrowed))
        {
            tally.File(narrowed);
            if (!narrowed)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = narrowed;
            return true;
        }

        raw?.Clear();

        if (MatchPlan.TryCollectAutomaton(read.Span, file.RelativePath, plan, matches, raw, out var automatonMatched))
        {
            tally.File(automatonMatched);
            if (!automatonMatched)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = automatonMatched;
            return true;
        }

        raw?.Clear();

        if (MatchPlan.TryCollectBytes(read.Span, file.RelativePath, plan, matches, raw, out var prefiltered))
        {
            tally.File(prefiltered);
            if (!prefiltered)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            examined = true;
            matched = prefiltered;
            return true;
        }

        text = TextFiles.Decode(read.Span);
        return false;
    }

    private static bool CollectDecoded(
        string text,
        ConfirmFile file,
        MatchPlan plan,
        List<SearchMatch> matches,
        ConcurrentBag<string>? filesWithoutMatch,
        SearchTally tally,
        out int lines)
    {
        lines = 0;
        if (plan.Report == ReportMode.FilesWithoutMatch && !plan.CollectAll)
        {
            var hit = MatchPlan.HasMatch(text, plan);
            tally.File(hit);
            if (!hit)
            {
                filesWithoutMatch?.Add(file.RelativePath);
            }

            lines = hit ? 1 : 0;
            return hit;
        }

        var before = matches.Count;
        lines = MatchPlan.Collect(text, file.RelativePath, plan, matches);
        var matched = lines > 0 || matches.Count > before;
        tally.File(matched);
        if (plan.Report == ReportMode.FilesWithoutMatch && !matched)
        {
            filesWithoutMatch?.Add(file.RelativePath);
        }

        return matched;
    }

    private static SearchOutcome Finish(
        List<SearchMatch> matches,
        int workers,
        ConcurrentBag<string>? without,
        SearchTally tally,
        Stopwatch clock)
    {
        SortIfNeeded(matches);
        var filesWithout = NormalizeWithout(without);
        return new SearchOutcome
        {
            Matches = matches,
            Confirmation = workers > 1 ? "parallel" : "sequential",
            Workers = workers,
            FilesWithoutMatch = filesWithout,
            FilesSearched = tally.FilesSearched,
            FilesMatched = tally.FilesMatched,
            LinesMatched = CountMatchedLines(matches),
            MatchCount = matches.Count,
            WithoutCount = filesWithout.Length,
            ElapsedMilliseconds = clock.ElapsedMilliseconds,
        };
    }

    private static SearchOutcome FinishStream(
        int workers,
        StreamCount stream,
        SearchTally tally,
        Stopwatch clock)
    {
        return new SearchOutcome
        {
            Matches = [],
            Confirmation = workers > 1 ? "parallel" : "sequential",
            Workers = workers,
            FilesWithoutMatch = [],
            FilesSearched = tally.FilesSearched,
            FilesMatched = tally.FilesMatched,
            LinesMatched = stream.Lines,
            MatchCount = stream.MatchCount,
            WithoutCount = stream.Without,
            Streamed = true,
            ElapsedMilliseconds = clock.ElapsedMilliseconds,
        };
    }

    private sealed class StreamCount
    {
        private readonly SearchEvents _events;
        private int _matchCount;
        private int _lines;
        private int _without;

        public StreamCount(SearchEvents events) => _events = events;

        public int MatchCount => Volatile.Read(ref _matchCount);

        public int Lines => Volatile.Read(ref _lines);

        public int Without => Volatile.Read(ref _without);

        public void AcceptFile(string path, List<SearchMatch> matches, ConfirmResult result) =>
            Accept(new EmitJob(new ConfirmFile("", path)), matches, result);

        public void Accept(EmitJob job, List<SearchMatch> matches, ConfirmResult result)
        {
            if (matches.Count > 1)
            {
                SortIfNeeded(matches);
            }

            var examined = result.Examined;
            var matched = result.Matched;
            if (examined && !matched)
            {
                Interlocked.Increment(ref _without);
            }

            var counted = result.Lines >= 0 ? result.Lines : CountMatchedLines(matches);
            Interlocked.Add(ref _matchCount, matches.Count > 0 ? matches.Count : counted);
            Interlocked.Add(ref _lines, counted);
            _events.Batch?.Invoke(new SearchBatch
            {
                Path = job.File.RelativePath,
                Matches = matches,
                Examined = examined,
                Matched = matched,
                RawBody = result.RawBody,
                RawRows = result.RawRows,
                Lines = counted,
            });
        }
    }

    /// <summary>
    /// The byte and text confirm paths already emit hits in path, line, column order, which is
    /// the order <see cref="CompareMatches"/> defines. A sort of tens of thousands of matches
    /// then only re-checks an order that already holds, so scan first and sort only a disorder.
    /// </summary>
    private static void SortIfNeeded(List<SearchMatch> matches)
    {
        for (var i = 1; i < matches.Count; i++)
        {
            if (CompareMatches(matches[i - 1], matches[i]) > 0)
            {
                matches.Sort(CompareMatches);
                return;
            }
        }
    }

    internal static int CountMatchedLines(List<SearchMatch> matches)
    {
        var count = 0;
        string? path = null;
        var line = 0;
        foreach (var match in matches)
        {
            if (!string.Equals(path, match.Path, StringComparison.Ordinal) || line != match.Line)
            {
                count++;
                path = match.Path;
                line = match.Line;
            }
        }

        return count;
    }

    private static string[] NormalizeWithout(ConcurrentBag<string>? without)
    {
        if (without == null || without.IsEmpty)
        {
            return [];
        }

        return without.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// When <paramref name="multiple"/> is set, result paths are printed under the path the user
    /// named. <c>.</c> keeps the single-root relative path so a search of the working directory
    /// does not gain a prefix.
    /// </summary>
    internal static string? MultiRootDisplay(string path, bool multiple)
    {
        if (!multiple)
        {
            return null;
        }

        var root = path.Replace('\\', '/');
        if (root.Length > 1)
        {
            root = root.TrimEnd('/');
        }

        if (root.Length == 0 || root == ".")
        {
            return null;
        }

        return path;
    }

    /// <summary>
    /// Prefix <paramref name="relative"/> (a path under the search root) with the path the user named.
    /// A null root leaves <paramref name="relative"/> unchanged. A file root is that path itself.
    /// </summary>
    private static string DisplayPath(string? displayRoot, string relative, bool rootIsFile)
    {
        if (displayRoot == null)
        {
            return relative;
        }

        var root = displayRoot.Replace('\\', '/');
        if (root.Length > 1)
        {
            root = root.TrimEnd('/');
        }

        if (rootIsFile)
        {
            return root;
        }

        relative = relative.Replace('\\', '/');
        if (relative.Length == 0)
        {
            return root;
        }

        return root + "/" + relative;
    }

    private static int CompareMatches(SearchMatch left, SearchMatch right)
    {
        var path = string.CompareOrdinal(left.Path, right.Path);
        if (path != 0)
        {
            return path;
        }

        var line = left.Line.CompareTo(right.Line);
        if (line != 0)
        {
            return line;
        }

        var column = left.Column.CompareTo(right.Column);
        return column != 0 ? column : left.Text.Length.CompareTo(right.Text.Length);
    }
}

/// <summary>
/// <c>-j</c> when it is set. Zero uses <c>NGREP_THREADS</c>, then <c>NETGREP_THREADS</c>,
/// then <see cref="Environment.ProcessorCount"/>. Shared by content search and <c>--files</c>.
/// </summary>
internal static class WorkerCount
{
    public static int Resolve(int requested)
    {
        if (requested < 0)
        {
            throw new ArgumentException("--threads must be a positive integer.");
        }

        if (requested > 0)
        {
            return requested;
        }

        var env = Environment.GetEnvironmentVariable("NGREP_THREADS");
        var name = "NGREP_THREADS";
        if (string.IsNullOrWhiteSpace(env))
        {
            env = Environment.GetEnvironmentVariable("NETGREP_THREADS");
            name = "NETGREP_THREADS";
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            if (!int.TryParse(env, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
            {
                throw new ArgumentException($"{name} must be a positive integer.");
            }

            return parsed;
        }

        return Math.Max(1, Environment.ProcessorCount);
    }
}

/// <summary>
/// The search path is missing, or a file the user named cannot be read.
/// <see cref="Suppress"/> is <c>-s</c>: the message stays off stderr and the exit code is still 2.
/// </summary>
internal sealed class SearchPathException : Exception
{
    public SearchPathException(string message, bool suppress)
        : base(message)
    {
        Suppress = suppress;
    }

    public bool Suppress { get; }
}
