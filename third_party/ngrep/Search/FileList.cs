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
            TreeWalker.Collect(dir, options, stats, files, children, cancellation, filter: filter);
            foreach (var file in files)
            {
                results.Add(file.RelativePath);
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
        TreeWalker.Collect(root, options, stats, files, children, cancellation, filter: filter);
        Accept(rootNode, files);
        if (children.Count == 0)
        {
            return rootNode.Files;
        }

        WorkQueue<DirWork> queue = null!;
        queue = new WorkQueue<DirWork>(workers, Worker);
        using var registration = cancellation.UnsafeRegister(static state => ((WorkQueue<DirWork>)state!).Stop(), queue);
        PushChildren(0, rootNode, children);
        queue.Run();
        cancellation.ThrowIfCancellationRequested();
        var results = new List<string>(rootNode.Files.Count);
        Append(rootNode, results);
        return results;

        void PushChildren(int worker, ListedDir node, List<WalkDir> dirs)
        {
            var nodes = new ListedDir[dirs.Count];
            for (var i = 0; i < nodes.Length; i++)
            {
                nodes[i] = new ListedDir();
            }

            node.Children = nodes;
            for (var i = 0; i < nodes.Length; i++)
            {
                queue.Push(worker, new DirWork(dirs[i], nodes[i]));
            }
        }

        void Worker(int worker)
        {
            var localFiles = new List<WalkedFile>(32);
            var localChildren = new List<WalkDir>(8);
            while (queue.Take(worker, out var work))
            {
                try
                {
                    TreeWalker.Collect(work.Dir, options, stats, localFiles, localChildren, cancellation, filter: filter);
                    Accept(work.Node, localFiles);
                    if (localChildren.Count > 0)
                    {
                        PushChildren(worker, work.Node, localChildren);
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
    }

    private static void Accept(ListedDir node, List<WalkedFile> files)
    {
        foreach (var file in files)
        {
            node.Files.Add(file.RelativePath);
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
}
