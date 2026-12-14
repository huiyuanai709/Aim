using System.Collections.Concurrent;
using Ngrep.Ignore;

namespace Ngrep.Search;

/// <summary>
/// Paths a content scan would open, before the NUL and size checks. <c>--files</c> prints these.
/// One worker walks depth-first. More workers list directories at the same time and still
/// emit that same order: accepted files in each directory, then its subdirectories.
/// </summary>
internal static class FileList
{
    public static List<string> Collect(
        string path,
        IgnorePolicy policy,
        bool includeHidden,
        PathFilter filter,
        bool noMessages,
        CancellationToken cancellation,
        int workers = 0)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = Path.GetFullPath(path);
        if (!File.Exists(start) && !Directory.Exists(start))
        {
            throw new SearchPathException($"Path not found: {start}", noMessages);
        }

        if (HiddenPaths.ContainsHardSkip(start))
        {
            return [];
        }

        if (File.Exists(start))
        {
            var parent = Path.GetDirectoryName(start) ?? start;
            var relative = Path.GetFileName(start);
            // A path the user named is not skipped for being hidden. Ignore files still apply.
            if (filter.Accepts(relative) && (policy == IgnorePolicy.None || !TreeWalker.IsIgnoredFile(parent, start, policy)))
            {
                return [relative];
            }

            return [];
        }

        var degree = WorkerCount.Resolve(workers);
        var root = TreeWalker.CreateRoot(start, policy);
        var options = TreeWalker.CreateOptions(root.Full, policy, includeHidden);
        if (degree <= 1)
        {
            return CollectSequential(root, options, filter, cancellation);
        }

        return CollectParallel(root, options, filter, degree, cancellation);
    }

    private static List<string> CollectSequential(
        WalkDir root,
        WalkOptions options,
        PathFilter filter,
        CancellationToken cancellation)
    {
        var results = new List<string>();
        var stats = new WalkStats();
        var stack = new Stack<WalkDir>();
        stack.Push(root);
        var files = new List<WalkedFile>(32);
        var children = new List<WalkDir>(8);
        while (stack.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            TreeWalker.Collect(dir, options, stats, files, children, cancellation);
            foreach (var file in files)
            {
                if (filter.Accepts(file.RelativePath))
                {
                    results.Add(file.RelativePath);
                }
            }

            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        return results;
    }

    /// <summary>
    /// Lists sibling directories on a fixed set of workers. Each directory records its
    /// accepted files and its child directories in name order. The emit walk is the
    /// sequential stack, so <c>--files</c> order does not depend on which worker finished first.
    /// </summary>
    private static List<string> CollectParallel(
        WalkDir root,
        WalkOptions options,
        PathFilter filter,
        int workers,
        CancellationToken cancellation)
    {
        var stats = new WalkStats();
        var rootNode = new ListedDir();
        var files = new List<WalkedFile>(32);
        var children = new List<WalkDir>(8);
        TreeWalker.Collect(root, options, stats, files, children, cancellation);
        Accept(rootNode, files, filter);
        if (children.Count == 0)
        {
            return rootNode.Files;
        }

        var childNodes = new ListedDir[children.Count];
        using var queue = new DirQueue();
        using var registration = cancellation.UnsafeRegister(static state => ((DirQueue)state!).Stop(), queue);
        for (var i = 0; i < children.Count; i++)
        {
            var node = new ListedDir();
            childNodes[i] = node;
            if (!queue.Push(new DirWork(children[i], node)))
            {
                queue.Stop();
                cancellation.ThrowIfCancellationRequested();
                throw queue.Failure ?? new InvalidOperationException("Directory walk stopped before it started.");
            }
        }

        rootNode.Children = childNodes;
        var extra = workers - 1;
        var tasks = new Task[extra];
        for (var i = 0; i < extra; i++)
        {
            tasks[i] = Task.Run(Drain);
        }

        try
        {
            Drain();
        }
        finally
        {
            try
            {
                Task.WaitAll(tasks);
            }
            catch (AggregateException ex)
            {
                queue.Fail(ex.InnerException ?? ex);
            }
        }

        if (queue.Failure != null)
        {
            throw queue.Failure;
        }

        cancellation.ThrowIfCancellationRequested();
        var results = new List<string>(rootNode.Files.Count);
        Append(rootNode, results);
        return results;

        void Drain()
        {
            var localFiles = new List<WalkedFile>(32);
            var localChildren = new List<WalkDir>(8);
            try
            {
                while (queue.Take(out var work))
                {
                    try
                    {
                        if (queue.Halted || cancellation.IsCancellationRequested)
                        {
                            queue.Stop();
                            continue;
                        }

                        TreeWalker.Collect(work.Dir, options, stats, localFiles, localChildren, cancellation);
                        Accept(work.Node, localFiles, filter);
                        if (localChildren.Count == 0)
                        {
                            continue;
                        }

                        var kids = new ListedDir[localChildren.Count];
                        for (var i = 0; i < localChildren.Count; i++)
                        {
                            var child = new ListedDir();
                            kids[i] = child;
                            if (!queue.Push(new DirWork(localChildren[i], child)))
                            {
                                queue.Stop();
                                break;
                            }
                        }

                        work.Node.Children = kids;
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
                        queue.FinishedOne();
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                queue.Fail(ex);
            }
        }
    }

    private static void Accept(ListedDir node, List<WalkedFile> files, PathFilter filter)
    {
        foreach (var file in files)
        {
            if (filter.Accepts(file.RelativePath))
            {
                node.Files.Add(file.RelativePath);
            }
        }
    }

    private static void Append(ListedDir root, List<string> results)
    {
        var stack = new Stack<ListedDir>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            results.AddRange(node.Files);
            var kids = node.Children;
            for (var i = kids.Length - 1; i >= 0; i--)
            {
                stack.Push(kids[i]);
            }
        }
    }

    private sealed class ListedDir
    {
        public List<string> Files { get; } = new(4);

        public ListedDir[] Children { get; set; } = [];
    }

    private readonly record struct DirWork(WalkDir Dir, ListedDir Node);

    /// <summary>
    /// Directories share one queue. <see cref="FinishedOne"/> completes it when the last
    /// pushed directory has been listed, which unblocks every worker.
    /// </summary>
    private sealed class DirQueue : IDisposable
    {
        private readonly BlockingCollection<DirWork> _items = new(new ConcurrentQueue<DirWork>());
        private int _pending;
        private int _halt;
        private int _completed;
        private Exception? _failure;

        public bool Halted => Volatile.Read(ref _halt) != 0;

        public Exception? Failure => Volatile.Read(ref _failure);

        public bool Push(DirWork work)
        {
            if (Volatile.Read(ref _halt) != 0 || Volatile.Read(ref _completed) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _pending);
            try
            {
                _items.Add(work);
                return true;
            }
            catch (InvalidOperationException)
            {
                if (Interlocked.Decrement(ref _pending) == 0)
                {
                    Complete();
                }

                return false;
            }
        }

        public bool Take(out DirWork work)
        {
            try
            {
                work = _items.Take();
                return true;
            }
            catch (InvalidOperationException)
            {
                work = default;
                return false;
            }
        }

        public void FinishedOne()
        {
            if (Interlocked.Decrement(ref _pending) == 0)
            {
                Complete();
            }
        }

        public void Stop()
        {
            Volatile.Write(ref _halt, 1);
            Complete();
        }

        public void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref _failure, ex, null);
            Stop();
        }

        public void Dispose() => _items.Dispose();

        private void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                _items.CompleteAdding();
            }
        }
    }
}
