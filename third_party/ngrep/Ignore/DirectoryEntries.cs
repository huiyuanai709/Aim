using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;

namespace Ngrep.Ignore;

internal enum DirentKind : byte
{
    File,
    Directory,
    Symlink,
    Other,
}

internal interface IDirentSink
{
    void OnEntry(string name, DirentKind kind, bool hiddenAttribute);
}

/// <summary>
/// Lists one directory. On Linux, <c>d_type</c> distinguishes files, directories, and
/// symlinks without an <c>lstat</c>. Other systems take the
/// attributes that the listing returns, without a <see cref="FileSystemInfo"/> for each name.
/// The hidden flag on each entry is the Windows or macOS hidden bit.
/// Dot names are not reported here; the walker treats those separately.
/// </summary>
internal static class DirectoryEntries
{
    public static bool TryList<TSink>(string directory, ref TSink sink, CancellationToken cancellation = default)
        where TSink : IDirentSink
    {
        if (OperatingSystem.IsLinux())
        {
            return LinuxDirectory.TryList(directory, ref sink, cancellation);
        }

        return ListManaged(directory, ref sink, cancellation);
    }

    /// <summary>Windows returns the attributes with each name, so an entry costs its name and nothing else.</summary>
    internal static bool ListManaged<TSink>(string directory, ref TSink sink, CancellationToken cancellation)
        where TSink : IDirentSink
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var entries = new FileSystemEnumerable<(string Name, FileAttributes Attributes)>(
                directory,
                static (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.Attributes),
                Options);
            foreach (var (name, attributes) in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                sink.OnEntry(name, KindOf(attributes), (attributes & FileAttributes.Hidden) != 0);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // AttributesToSkip = 0 keeps hidden entries visible. The walker decides
    // whether --hidden is set. Skipping them here would make that flag a no-op.
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private static DirentKind KindOf(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return DirentKind.Symlink;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            return DirentKind.Directory;
        }

        return DirentKind.File;
    }
}
