using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Ngrep.Search;
using Ngrep.Text;

namespace Ngrep.Output;

internal static partial class MachineOutput
{
        /// <summary>
        /// Writes search hits as files finish, in the order batches arrive.
        /// Parallel search formats each file on the worker that confirmed it and locks
        /// only while that file's buffer is written, so lines from one file stay together.
        /// Call <see cref="Complete"/> after the search so JSON arrays and the rgjson summary close.
        /// </summary>
        internal sealed class MatchStream
        {
        private readonly OutputFormat _format;
        private readonly SearchPresentation _presentation;
        private readonly bool _holdAutoHeading;
        // Text records for one file are buffered here and written in bulk. A pipe flushes
        // that buffer at a bounded size so a file with many hits does not stay in memory.
        // A terminal flushes each line so the hit is visible before the file ends.
        private readonly StringBuilder _sink = new(1 << 16);
        private readonly bool _flushEachLine;
        private readonly System.Buffers.ArrayBufferWriter<byte> _raw = new(1 << 16);
        private const int SinkFlush = 1 << 16;
        private const int RawFlush = 1 << 16;
        private bool _useHeading;
        private List<SearchMatch>? _held;
        private string? _headingPath;
        private bool _headingStarted;
        private bool _jsonStarted;
        private bool _jsonAny;
        private int _examined;
        private int _rgFiles;
        private int _rgMatches;
        private int _rgLines;
        private readonly object _write = new();
        private int _concurrent;

        [ThreadStatic]
        private static StringBuilder? _localSink;

        [ThreadStatic]
        private static System.Buffers.ArrayBufferWriter<byte>? _localRaw;

        public MatchStream(OutputFormat format, SearchPresentation presentation, bool holdAutoHeading)
        {
            _format = format;
            _presentation = presentation;
            _holdAutoHeading = holdAutoHeading && format == OutputFormat.Text && presentation.Report == ReportMode.Matches;
            _useHeading = presentation.Heading;
            _flushEachLine = Stdout.Active.AutoFlush;
        }

        public void File(SearchBatch batch)
        {
            if (Volatile.Read(ref _concurrent) == 0)
            {
                FileSingle(batch);
                return;
            }

            FileConcurrent(batch);
        }

        /// <summary>Held by a worker that writes the rows of one file in several calls.</summary>
        internal object OutputLock => _write;

        /// <summary>
        /// Switches this writer so <see cref="File"/> may run on several workers.
        /// Each worker formats into a thread-local buffer. The stdout lock is taken
        /// only when that buffer is non-empty.
        /// </summary>
        internal void EnableConcurrentEmit() => Volatile.Write(ref _concurrent, 1);

        private void FileSingle(SearchBatch batch)
        {
            if (!batch.Examined)
            {
                return;
            }

            if (batch.RawBody != null)
            {
                // Rows were prepared from the file bytes; print them here, on this thread, so
                // the order matches the decoded path.
                WriteRawFile(batch.Path, batch.RawBody, CollectionsMarshal.AsSpan(batch.RawRows));
                return;
            }

            switch (_presentation.Report)
            {
                case ReportMode.Quiet:
                    return;
                case ReportMode.FilesWithoutMatch:
                    if (!batch.Matched)
                    {
                        Without(batch.Path);
                    }

                    return;
                case ReportMode.FilesWithMatches:
                    if (batch.Matched || batch.Matches.Count > 0)
                    {
                        Paths(batch);
                    }

                    return;
                case ReportMode.Count:
                    if (batch.Matches.Count > 0)
                    {
                        Counts(batch.Matches);
                    }
                    else if (batch.Lines > 0)
                    {
                        // The scan counted the lines without building a record per line.
                        CountOnly(batch.Path, batch.Lines);
                    }

                    return;
            }

            if (!_holdAutoHeading)
            {
                if (batch.Matches.Count > 0)
                {
                    WriteMatchFile(batch.Matches);
                }

                return;
            }

            _examined++;
            if (_held != null && _examined >= 2)
            {
                _useHeading = true;
                WriteMatchFile(_held);
                _held = null;
            }

            if (batch.Matches.Count == 0)
            {
                return;
            }

            if (_examined == 1)
            {
                _held = batch.Matches;
                return;
            }

            _useHeading = true;
            WriteMatchFile(batch.Matches);
        }

        /// <summary>
        /// Pushes buffered text. A directory search batches raw rows across files; the next root
        /// has to start after that buffer so path order stays the order the roots were searched.
        /// </summary>
        public void FlushBuffered()
        {
            FlushRaw();
            FlushSink();
        }

        public void Complete(SearchOutcome outcome)
        {
            if (_held != null)
            {
                WriteMatchFile(_held);
                _held = null;
            }

            FlushBuffered();

            switch (_presentation.Report)
            {
                case ReportMode.Quiet:
                    return;
                case ReportMode.Count when _format == OutputFormat.Json:
                    CloseJson("counts");
                    return;
                case ReportMode.FilesWithMatches when _format == OutputFormat.Json:
                case ReportMode.FilesWithoutMatch when _format == OutputFormat.Json:
                    CloseJson("paths");
                    return;
                case ReportMode.Matches when _format == OutputFormat.Json:
                    CloseJson("matches");
                    return;
                case ReportMode.Matches when _format == OutputFormat.RgJson:
                case ReportMode.FilesWithMatches when _format == OutputFormat.RgJson:
                case ReportMode.Count when _format == OutputFormat.RgJson:
                    WriteRgSummary(_rgFiles, _rgMatches, _rgLines, outcome.ElapsedMilliseconds);
                    return;
                case ReportMode.FilesWithoutMatch when _format == OutputFormat.RgJson:
                    WriteRgSummary(_rgFiles, matches: 0, matchedLines: 0, outcome.ElapsedMilliseconds);
                    return;
            }
        }

        private void Without(string path)
        {
            switch (_format)
            {
                case OutputFormat.Text:
                    if (!_presentation.Color)
                    {
                        AppendPath(path);
                        return;
                    }

                    TextLayout.WriteFilePath(path, _presentation);
                    break;
                case OutputFormat.Ndjson:
                    Console.WriteLine(PathJson(path));
                    break;
                case OutputFormat.Json:
                    JsonString(path);
                    break;
                case OutputFormat.RgJson:
                    WriteRgBegin(path);
                    WriteRgEnd(path, matches: 0, matchedLines: 0);
                    _rgFiles++;
                    break;
            }

            Console.Out.Flush();
        }

        private void Paths(SearchBatch batch)
        {
            var path = batch.Path;
            switch (_format)
            {
                case OutputFormat.Text:
                    if (!_presentation.Color)
                    {
                        // A path per file, flushed once per file, was most of -l after the
                        // scan had already stopped. The block buffer flushes itself.
                        AppendPath(path);
                        return;
                    }

                    TextLayout.WriteFilePath(path, _presentation);
                    break;
                case OutputFormat.Ndjson:
                    Console.WriteLine(PathJson(path));
                    break;
                case OutputFormat.Json:
                    JsonString(path);
                    break;
                case OutputFormat.RgJson:
                    WriteRgFile(batch.Matches);
                    break;
            }

            Console.Out.Flush();
        }

        private void AppendPath(string path)
        {
            _sink.Append(path);
            if (_presentation.NullPaths)
            {
                _sink.Append('\0');
            }
            else
            {
                _sink.Append('\n');
            }

            if (_flushEachLine || _sink.Length >= SinkFlush)
            {
                FlushSink();
            }
        }

        private void CountOnly(string path, int count)
        {
            switch (_format)
            {
                case OutputFormat.Text:
                    if (!_presentation.Color && !_flushEachLine)
                    {
                        if (_presentation.WithFilename)
                        {
                            _sink.Append(path).Append(_presentation.NullPaths ? '\0' : ':');
                        }

                        _sink.Append(count).Append(Console.Out.NewLine);
                        MaybeFlushSink();
                        return;
                    }

                    TextLayout.WriteCount(path, count, _presentation);
                    break;
                case OutputFormat.Ndjson:
                    Console.WriteLine(CountJson(path, count));
                    break;
                case OutputFormat.Json:
                    JsonValue(CountJson(path, count));
                    break;
                case OutputFormat.RgJson:
                    WriteRgBegin(path);
                    WriteRgEnd(path, count, count);
                    _rgFiles++;
                    _rgMatches += count;
                    _rgLines += count;
                    break;
            }

            Console.Out.Flush();
        }

        private void Counts(IReadOnlyList<SearchMatch> matches)
        {
            var path = matches[0].Path;
            var lines = new HashSet<int>();
            foreach (var match in matches)
            {
                lines.Add(match.Line);
            }

            if (_format != OutputFormat.RgJson)
            {
                CountOnly(path, lines.Count);
                return;
            }

            WriteRgBegin(path);
            WriteRgEnd(path, matches.Count, lines.Count);
            _rgFiles++;
            _rgMatches += matches.Count;
            _rgLines += lines.Count;
            Console.Out.Flush();
        }

        private void WriteMatchFile(IReadOnlyList<SearchMatch> matches)
        {
            switch (_format)
            {
                case OutputFormat.Text:
                    WriteTextFile(matches);
                    break;
                case OutputFormat.Ndjson:
                    foreach (var match in matches)
                    {
                        Console.WriteLine(MatchJson(match));
                    }

                    break;
                case OutputFormat.Json:
                    foreach (var match in matches)
                    {
                        JsonValue(MatchJson(match));
                    }

                    break;
                case OutputFormat.RgJson:
                    WriteRgFile(matches);
                    break;
            }

            Console.Out.Flush();
        }

        private void WriteTextFile(IReadOnlyList<SearchMatch> matches)
        {
            FlushRaw();
            WriteTextInto(matches, _sink, flush: true);
        }

        /// <summary>
        /// Formats one file into <paramref name="target"/>. The single-threaded writer
        /// passes the shared sink and flushes as it goes. Parallel emit passes a
        /// per-worker builder and publishes that builder under the stdout lock.
        /// </summary>
        private void WriteTextInto(IReadOnlyList<SearchMatch> matches, StringBuilder target, bool flush)
        {
            void After()
            {
                if (flush)
                {
                    AfterLine();
                }
            }

            var lines = LineIndex(matches, _presentation, _presentation.OnlyMatching);
            if (_presentation.OnlyMatching || matches.All(static match => match.Before == null && match.After == null))
            {
                string? lastPath = null;
                var lastWrittenLine = 0;
                foreach (var match in matches)
                {
                    if (_presentation.OneRowPerLine
                        && match.Line == lastWrittenLine
                        && string.Equals(lastPath, match.Path, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    lastPath = match.Path;
                    lastWrittenLine = match.Line;
                    EnsureHeading(match.Path);
                    WriteMatchLine(match, MatchBody(match, lines, _presentation, _presentation.OnlyMatching), _presentation, includePath: _presentation.WithFilename && !_useHeading, colorizeBody: _presentation.Replacer == null, target);
                    After();
                }

                if (flush)
                {
                    FlushSink();
                }

                return;
            }

            var fileMatches = new HashSet<int>();
            foreach (var match in matches)
            {
                fileMatches.Add(match.Line);
            }

            var path = matches[0].Path;
            var lastLine = 0;
            var printed = false;
            string? lastMatchPath = null;
            var lastMatchLine = 0;
            EnsureHeading(path);
            foreach (var match in matches)
            {
                if (_presentation.OneRowPerLine
                    && match.Line == lastMatchLine
                    && string.Equals(lastMatchPath, match.Path, StringComparison.Ordinal))
                {
                    continue;
                }

                lastMatchPath = match.Path;
                lastMatchLine = match.Line;
                if (match.Before == null && match.After == null)
                {
                    WriteMatchLine(match, MatchBody(match, lines, _presentation, onlyMatching: false), _presentation, includePath: _presentation.WithFilename && !_useHeading, colorizeBody: _presentation.Replacer == null, target);
                    After();
                    continue;
                }

                var before = match.Before ?? [];
                var upcoming = NextVisible(before, fileMatches, match.Line);
                if (printed && upcoming > lastLine + 1)
                {
                    target.Append("--").Append(Console.Out.NewLine);
                    After();
                }

                foreach (var line in before)
                {
                    if (line.Line <= lastLine || fileMatches.Contains(line.Line))
                    {
                        continue;
                    }

                    WriteContextLine(match.Path, line.Line, line.Text, _presentation, includePath: _presentation.WithFilename && !_useHeading, target);
                    lastLine = line.Line;
                    printed = true;
                    After();
                }

                WriteMatchLine(match, MatchBody(match, lines, _presentation, onlyMatching: false), _presentation, includePath: _presentation.WithFilename && !_useHeading, colorizeBody: _presentation.Replacer == null, target);
                if (match.Line > lastLine)
                {
                    lastLine = match.Line;
                }

                printed = true;
                After();
                foreach (var line in match.After ?? [])
                {
                    if (line.Line <= lastLine || fileMatches.Contains(line.Line))
                    {
                        continue;
                    }

                    WriteContextLine(match.Path, line.Line, line.Text, _presentation, includePath: _presentation.WithFilename && !_useHeading, target);
                    lastLine = line.Line;
                    After();
                }
            }

            if (flush)
            {
                FlushSink();
            }
        }

        /// <summary>
        /// A terminal hands the line to the writer now. A pipe keeps appending until the block fills.
        /// </summary>
        private void AfterLine()
        {
            if (_flushEachLine)
            {
                FlushSink();
                return;
            }

            MaybeFlushSink();
        }

        /// <summary>Writes buffered records once they reach a bounded size, keeping order.</summary>
        private void MaybeFlushSink()
        {
            if (_sink.Length >= SinkFlush)
            {
                FlushSink();
            }
        }

        private void FlushSink()
        {
            if (_sink.Length == 0)
            {
                return;
            }

            foreach (var chunk in _sink.GetChunks())
            {
                Console.Out.Write(chunk.Span);
            }

            _sink.Clear();
        }

        /// <summary>All ranges are consumed synchronously while the input bytes are still valid.</summary>
        public void WriteRawFile(string path, ReadOnlySpan<byte> body, ReadOnlySpan<RawLine> rows)
        {
            if (_format != OutputFormat.Text || rows.IsEmpty)
            {
                return;
            }

            // Format off the lock, then publish the finished file in one write so
            // lines from two files cannot mix. Inverted dumps are almost every line
            // of the file; holding the lock while formatting those rows serialized
            // the workers. A pathological file (more than a million rows) still
            // streams under the lock so one thread cannot keep a giant private copy.
            if (Volatile.Read(ref _concurrent) != 0 && !_holdAutoHeading && !_useHeading && !_flushEachLine
                && rows.Length <= 1_048_576 && body.Length <= 32 * 1024 * 1024)
            {
                var local = RentRaw();
                local.ResetWrittenCount();
                WriteRawRows(path, body, rows, local, flush: false);
                PublishRaw(local);
                return;
            }

            lock (_write)
            {
                EnsureHeading(path);
                WriteRawRows(path, body, rows, _raw, flush: true);
            }
        }

        private void WriteRawRows(string path, ReadOnlySpan<byte> body, ReadOnlySpan<RawLine> rows,
            ArrayBufferWriter<byte> target, bool flush)
        {
            var pathBytes = _presentation.WithFilename && !_useHeading ? Encoding.UTF8.GetBytes(path) : null;
            foreach (var row in rows)
            {
                if (row.Kind == RawKind.Break)
                {
                    TextLayout.WriteRawRecord(target, "--"u8, path: null, line: null, column: null, nullPath: false);
                }
                else
                {
                    var context = row.Kind == RawKind.Context;
                    TextLayout.WriteRawRecord(
                        target,
                        body.Slice(row.Start, row.Length),
                        pathBytes,
                        _presentation.LineNumbers ? row.Line : null,
                        _presentation.Column && !context ? row.Column : null,
                        _presentation.NullPaths,
                        context);
                }

                if (flush && (_flushEachLine || target.WrittenCount >= RawFlush))
                {
                    FlushRaw();
                }
            }
        }

        private void FlushRaw()
        {
            if (_raw.WrittenCount == 0)
            {
                return;
            }

            Stdout.WriteBytes(_raw.WrittenSpan);
            _raw.ResetWrittenCount();
        }

        private void EnsureHeading(string path)
        {
            if (!_presentation.WithFilename || !_useHeading || string.Equals(_headingPath, path, StringComparison.Ordinal))
            {
                return;
            }

            // The heading is written directly, so buffered records must land first.
            FlushRaw();
            FlushSink();
            if (_headingStarted)
            {
                Console.WriteLine();
            }

            TextLayout.WriteHeading(path, _presentation);
            _headingPath = path;
            _headingStarted = true;
        }

        private void WriteRgFile(IReadOnlyList<SearchMatch> matches)
        {
            if (matches.Count == 0)
            {
                return;
            }

            var path = matches[0].Path;
            var fileLines = new HashSet<int>();
            HashSet<int>? contextLines = null;
            foreach (var match in matches)
            {
                if (match.Before == null && match.After == null)
                {
                    continue;
                }

                contextLines ??= [];
                contextLines.Add(match.Line);
            }

            WriteRgBegin(path);
            var lastLine = 0;
            foreach (var match in matches)
            {
                if (match.Before != null)
                {
                    foreach (var line in match.Before)
                    {
                        if (line.Line <= lastLine || (contextLines != null && contextLines.Contains(line.Line)))
                        {
                            continue;
                        }

                        WriteRgContext(path, line);
                        lastLine = line.Line;
                    }
                }

                fileLines.Add(match.Line);
                WriteRgMatch(match);
                if (match.Line > lastLine)
                {
                    lastLine = match.Line;
                }

                if (match.After == null)
                {
                    continue;
                }

                foreach (var line in match.After)
                {
                    if (line.Line <= lastLine || (contextLines != null && contextLines.Contains(line.Line)))
                    {
                        continue;
                    }

                    WriteRgContext(path, line);
                    lastLine = line.Line;
                }
            }

            WriteRgEnd(path, matches.Count, fileLines.Count);
            _rgFiles++;
            _rgMatches += matches.Count;
            _rgLines += fileLines.Count;
        }

        private void JsonString(string value) => JsonRaw(Quote(value));

        private void JsonValue(string json) => JsonRaw(json);

        private static string Quote(string value)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, JsonOptions))
            {
                writer.WriteStringValue(value);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private void JsonRaw(string json)
        {
            if (!_jsonStarted)
            {
                var name = _presentation.Report switch
                {
                    ReportMode.Count => "counts",
                    ReportMode.FilesWithMatches or ReportMode.FilesWithoutMatch => "paths",
                    _ => "matches",
                };
                Console.Write("{\"");
                Console.Write(name);
                Console.Write("\":[");
                _jsonStarted = true;
            }

            if (_jsonAny)
            {
                Console.Write(',');
            }

            _jsonAny = true;
            Console.Write(json);
        }

        private void CloseJson(string name)
        {
            if (!_jsonStarted)
            {
                Console.Write("{\"");
                Console.Write(name);
                Console.Write("\":[]}");
            }
            else
            {
                Console.Write("]}");
            }

            Console.WriteLine();
            Console.Out.Flush();
        }

        private void FileConcurrent(SearchBatch batch)
        {
            if (!batch.Examined)
            {
                return;
            }

            // Headings, JSON, and the path/count reports share writer state across files.
            // A terminal also flushes each line. Those stay entirely under the write lock.
            // A piped text dump formats into a per-worker buffer first.
            if (!CanFormatApart(batch))
            {
                lock (_write)
                {
                    FileSingle(batch);
                }

                return;
            }

            if (batch.RawBody != null)
            {
                WriteRawFile(batch.Path, batch.RawBody, CollectionsMarshal.AsSpan(batch.RawRows));
                return;
            }

            var sink = RentSink();
            sink.Clear();
            WriteTextInto(batch.Matches, sink, flush: false);
            PublishText(sink);
        }

        /// <summary>
        /// True when this file's bytes do not depend on another file's heading, JSON
        /// comma, or per-line terminal flush. The worker can format before it waits.
        /// </summary>
        private bool CanFormatApart(SearchBatch batch)
        {
            if (_holdAutoHeading || _useHeading || _flushEachLine)
            {
                return false;
            }

            if (_format != OutputFormat.Text || _presentation.Report != ReportMode.Matches)
            {
                return false;
            }

            return batch.RawBody != null || batch.Matches.Count > 0;
        }

        private void PublishText(StringBuilder sink)
        {
            if (sink.Length == 0)
            {
                return;
            }

            lock (_write)
            {
                // A raw file may still be sitting in the shared block. It was accepted
                // earlier, so its bytes have to leave before this file.
                FlushRaw();
                foreach (var chunk in sink.GetChunks())
                {
                    Console.Out.Write(chunk.Span);
                }

                Console.Out.Flush();
            }

            sink.Clear();
        }

        private void PublishRaw(System.Buffers.ArrayBufferWriter<byte> local)
        {
            var span = local.WrittenSpan;
            if (span.IsEmpty)
            {
                return;
            }

            lock (_write)
            {
                if (span.Length >= RawFlush)
                {
                    FlushRaw();
                    Stdout.WriteBytes(span);
                }
                else
                {
                    span.CopyTo(_raw.GetSpan(span.Length));
                    _raw.Advance(span.Length);
                    if (_raw.WrittenCount >= RawFlush)
                    {
                        FlushRaw();
                    }
                }
            }

            local.ResetWrittenCount();
        }

        private static StringBuilder RentSink() => _localSink ??= new StringBuilder(SinkFlush);

        private static System.Buffers.ArrayBufferWriter<byte> RentRaw() =>
            _localRaw ??= new System.Buffers.ArrayBufferWriter<byte>(RawFlush);
    }
}
