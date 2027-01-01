using System.Collections.Concurrent;
using System.Threading.Channels;
using Ngrep.Ignore;

namespace Ngrep.Search;

internal readonly record struct ConfirmFile(string FullPath, string RelativePath);

internal readonly record struct ConfirmResult(bool Examined, bool Matched, bool Raw = false)
{
    public static ConfirmResult Skip => new(false, false);

    /// <summary>Concatenated row bodies for a raw text file, printed on the consumer thread.</summary>
    public byte[]? RawBody { get; init; }

    /// <summary>Rows into <see cref="RawBody"/>, one per printed line.</summary>
    public List<RawLine>? RawRows { get; init; }

    /// <summary>Distinct matching lines, or -1 when the path did not count them.</summary>
    public int Lines { get; init; } = -1;
}

internal readonly record struct EmitJob(ConfirmFile File);

/// <summary>
/// The streaming CLI shares directory and file work between workers.
/// The collecting API uses a producer and a bounded channel.
/// </summary>
internal static class AsyncScheduler
{
    public static async Task<List<SearchMatch>> Run(
        IReadOnlyList<ConfirmFile> files,
        int workers,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        bool stopOnMatch)
    {
        cancellation.ThrowIfCancellationRequested();
        if (workers <= 1 || files.Count <= 1)
        {
            var matches = new List<SearchMatch>();
            foreach (var file in files)
            {
                cancellation.ThrowIfCancellationRequested();
                var before = matches.Count;
                await collect(file, matches, cancellation);
                if (stopOnMatch && matches.Count > before)
                {
                    break;
                }
            }

            return matches;
        }

        return await FanOut(files, workers, cancellation, collect, stopOnMatch);
    }

    public static async Task<List<SearchMatch>> Scan(
        string walkRoot,
        WalkStats stats,
        IgnorePolicy policy,
        bool includeHidden,
        int? maxDepth,
        bool followSymlinks,
        PathFilter filter,
        int workers,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        bool stopOnMatch)
    {
        cancellation.ThrowIfCancellationRequested();
        var root = TreeWalker.CreateRoot(walkRoot, policy);
        var options = TreeWalker.CreateOptions(root.Full, policy, includeHidden, maxDepth, followSymlinks);
        root = TreeWalker.Start(root, options);
        if (workers <= 1)
        {
            return await ScanSequential(root, options, stats, filter, cancellation, collect, stopOnMatch);
        }

        var halt = new int[1];
        return await FanOut(
            Enumerate(root, options, stats, filter, cancellation, halt),
            workers,
            cancellation,
            collect,
            stopOnMatch,
            halt);
    }

    /// <summary>
    /// Walks and confirms together. Each accepted file is passed to <paramref name="onFile"/>
    /// as soon as that file is confirmed. The walk is not collected or sorted first.
    /// One worker is a depth-first walk. More workers list sibling directories and read
    /// files at the same time, and they print in completion order.
    /// Cancellation stops new directories and reads, including within a file batch.
    /// </summary>
    public static async Task EmitScan(
        string walkRoot,
        WalkStats stats,
        IgnorePolicy policy,
        bool includeHidden,
        int? maxDepth,
        bool followSymlinks,
        PathFilter filter,
        int workers,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        Action<ConfirmFile, List<SearchMatch>, ConfirmResult> onFile,
        bool emitEmpty = true,
        bool stopOnMatch = false,
        bool serializeEmit = true)
    {
        cancellation.ThrowIfCancellationRequested();
        var root = TreeWalker.CreateRoot(walkRoot, policy);
        var options = TreeWalker.CreateOptions(root.Full, policy, includeHidden, maxDepth, followSymlinks);
        root = TreeWalker.Start(root, options);
        if (workers <= 1)
        {
            await EmitSequential(root, options, stats, filter, cancellation, collect, onFile, emitEmpty, stopOnMatch);
            return;
        }

        EmitParallel(root, options, stats, filter, workers, cancellation, collect, onFile, emitEmpty, stopOnMatch, serializeEmit);
    }

    private static async Task EmitSequential(
        WalkDir root,
        WalkOptions options,
        WalkStats stats,
        PathFilter filter,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        Action<ConfirmFile, List<SearchMatch>, ConfirmResult> onFile,
        bool emitEmpty,
        bool stopOnMatch)
    {
        var stack = new Stack<WalkDir>();
        stack.Push(root);
        var files = new List<WalkedFile>(32);
        var children = new List<WalkDir>(8);
        while (stack.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            TreeWalker.Collect(dir, options, stats, files, children, cancellation, filter: filter);
            foreach (var file in files)
            {
                cancellation.ThrowIfCancellationRequested();
                var local = new List<SearchMatch>();
                var confirm = new ConfirmFile(file.FullPath, file.RelativePath);
                var result = await collect(confirm, local, cancellation);
                var printable = result.Matched || result.Lines > 0 || result.RawBody != null || local.Count > 0;
                if (emitEmpty || printable)
                {
                    onFile(confirm, local, result);
                }

                if (stopOnMatch && printable)
                {
                    return;
                }
            }

            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    private static void EmitParallel(
        WalkDir root,
        WalkOptions options,
        WalkStats stats,
        PathFilter filter,
        int workers,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        Action<ConfirmFile, List<SearchMatch>, ConfirmResult> onFile,
        bool emitEmpty,
        bool stopOnMatch,
        bool serializeEmit)
    {
        // Match output formats on the worker and locks only while writing that file.
        // Quiet counts with atomics and does not take a lock. Other callbacks still
        // share one lock across the whole callback, which is what keeps a hand-written
        // batch delegate single-threaded.
        var emitGate = serializeEmit ? new object() : null;
        WorkQueue<Work> queue = null!;
        queue = new WorkQueue<Work>(workers, Worker);
        using var registration = cancellation.UnsafeRegister(static state => ((WorkQueue<Work>)state!).Stop(), queue);
        queue.Push(0, new Work(root, default));
        queue.Run();
        cancellation.ThrowIfCancellationRequested();

        void Worker(int index)
        {
            var files = new List<WalkedFile>(32);
            var children = new List<WalkDir>(8);
            var local = new List<SearchMatch>(4);
            while (queue.Take(index, out var work))
            {
                try
                {
                    if (work.Files.Array != null)
                    {
                        foreach (var file in work.Files)
                        {
                            if (queue.Halted || !Scan(new ConfirmFile(file.FullPath, file.RelativePath), local))
                            {
                                break;
                            }
                        }

                        continue;
                    }

                    // Parallel output already follows completion order.
                    TreeWalker.Collect(work.Dir, options, stats, files, children, cancellation, ordered: false, filter);
                    foreach (var child in children)
                    {
                        queue.Push(index, new Work(child, default));
                    }

                    if (files.Count == 0)
                    {
                        continue;
                    }

                    // The lister reuses its List. Share a single snapshot among
                    // small ranges so that a flat directory still feeds every
                    // worker, without an item and a wakeup per tiny file.
                    var snapshot = files.ToArray();
                    var size = Math.Clamp(snapshot.Length / workers, 1, 16);
                    for (var first = 0; first < snapshot.Length; first += size)
                    {
                        queue.Push(index, new Work(default, new ArraySegment<WalkedFile>(snapshot, first, Math.Min(size, snapshot.Length - first))));
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    queue.Stop();
                }
                catch (Exception ex)
                {
                    queue.Fail(ex);
                }
                finally
                {
                    queue.Finish();
                }
            }
        }

        bool Scan(ConfirmFile file, List<SearchMatch> local)
        {
            local.Clear();
            var pending = collect(file, local, cancellation);
            var result = pending.IsCompletedSuccessfully
                ? pending.Result
                : pending.AsTask().GetAwaiter().GetResult();
            var printable = result.Matched || result.Lines > 0 || result.RawBody != null || local.Count > 0;
            if (emitEmpty || printable)
            {
                if (emitGate != null)
                {
                    lock (emitGate)
                    {
                        onFile(file, local, result);
                    }
                }
                else
                {
                    onFile(file, local, result);
                }
            }

            if (stopOnMatch && printable)
            {
                queue.Stop();
                return false;
            }

            return true;
        }
    }

    /// <summary>A directory to list, or some of the files of one. The worker that lists a directory pushes both.</summary>
    private readonly record struct Work(WalkDir Dir, ArraySegment<WalkedFile> Files);

    private static async Task<List<SearchMatch>> ScanSequential(
        WalkDir root,
        WalkOptions options,
        WalkStats stats,
        PathFilter filter,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        bool stopOnMatch)
    {
        var matches = new List<SearchMatch>();
        var stack = new Stack<WalkDir>();
        stack.Push(root);
        var files = new List<WalkedFile>(32);
        var children = new List<WalkDir>(8);
        while (stack.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            TreeWalker.Collect(dir, options, stats, files, children, cancellation, filter: filter);
            foreach (var file in files)
            {
                cancellation.ThrowIfCancellationRequested();
                var before = matches.Count;
                await collect(new ConfirmFile(file.FullPath, file.RelativePath), matches, cancellation);
                if (stopOnMatch && matches.Count > before)
                {
                    return matches;
                }
            }

            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        return matches;
    }

    private static IEnumerable<ConfirmFile> Enumerate(
        WalkDir root,
        WalkOptions options,
        WalkStats stats,
        PathFilter filter,
        CancellationToken cancellation,
        int[] halt)
    {
        var stack = new Stack<WalkDir>();
        stack.Push(root);
        var files = new List<WalkedFile>(32);
        var children = new List<WalkDir>(8);
        while (stack.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Volatile.Read(ref halt[0]) != 0)
            {
                yield break;
            }

            var dir = stack.Pop();
            TreeWalker.Collect(dir, options, stats, files, children, cancellation, filter: filter);
            foreach (var file in files)
            {
                yield return new ConfirmFile(file.FullPath, file.RelativePath);
            }

            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    private static async Task<List<SearchMatch>> FanOut(
        IEnumerable<ConfirmFile> files,
        int workers,
        CancellationToken cancellation,
        Func<ConfirmFile, List<SearchMatch>, CancellationToken, ValueTask<ConfirmResult>> collect,
        bool stopOnMatch,
        int[]? halt = null)
    {
        halt ??= new int[1];
        var channel = Channel.CreateUnbounded<ConfirmFile>(new UnboundedChannelOptions { SingleWriter = true });
        Exception? failure = null;
        var producer = Task.Run(() =>
        {
            try
            {
                foreach (var file in files)
                {
                    if (Volatile.Read(ref halt[0]) != 0 || cancellation.IsCancellationRequested)
                    {
                        break;
                    }

                    channel.Writer.TryWrite(file);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                Volatile.Write(ref halt[0], 1);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        var locals = new List<SearchMatch>[workers];
        var consumers = new Task[workers];
        for (var i = 0; i < workers; i++)
        {
            var slot = i;
            consumers[i] = Task.Run(async () =>
            {
                var local = new List<SearchMatch>();
                try
                {
                    await foreach (var file in channel.Reader.ReadAllAsync(cancellation))
                    {
                        if (Volatile.Read(ref halt[0]) != 0 || cancellation.IsCancellationRequested)
                        {
                            break;
                        }

                        var before = local.Count;
                        await collect(file, local, cancellation);
                        if (stopOnMatch && local.Count > before)
                        {
                            Volatile.Write(ref halt[0], 1);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                    Volatile.Write(ref halt[0], 1);
                }

                locals[slot] = local;
            }, CancellationToken.None);
        }

        await Task.WhenAll(consumers);
        await producer;
        if (failure != null)
        {
            throw failure;
        }

        if (cancellation.IsCancellationRequested && Volatile.Read(ref halt[0]) == 0)
        {
            throw new OperationCanceledException(cancellation);
        }

        var merged = new List<SearchMatch>();
        foreach (var local in locals)
        {
            if (local != null)
            {
                merged.AddRange(local);
            }
        }

        return merged;
    }

}
