using System.Text.RegularExpressions;

namespace Ngrep.Search;

/// <summary>
/// The .NET engines of a plan. A <see cref="Regex"/> keeps one runner, and a second thread that matches at
/// the same time allocates another for every call, so each thread gets its own set. They are built on first
/// use, because most searches never decode a file.
/// </summary>
internal sealed class ThreadRegexes(Func<Regex[]> build, int count)
{
    /// <summary>More patterns than this take longer to build again than the runners cost.</summary>
    private const int MaxPerThread = 8;

    private readonly Lazy<Regex[]> _shared = new(build);
    private int _sharedTaken;

    [ThreadStatic]
    private static ThreadRegexes? _owner;

    [ThreadStatic]
    private static Regex[]? _regexes;

    public Regex[] Value
    {
        get
        {
            if (!ReferenceEquals(_owner, this))
            {
                _regexes = count > MaxPerThread || Interlocked.Exchange(ref _sharedTaken, 1) == 0 ? _shared.Value : build();
                _owner = this;
            }

            return _regexes!;
        }
    }

    /// <summary>Builds the first set now, so that a syntax error is reported before the search starts.</summary>
    public void Check() => _ = _shared.Value;
}
