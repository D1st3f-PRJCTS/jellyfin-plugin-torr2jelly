using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>
/// The releases a search found but did not return because <c>FreeleechOnly</c> is on. An automatic pick opens a scope
/// around its searches to tell the user "there is a release, but it is not freeleech" instead of "there is none".
/// Outside a scope nothing is kept. The scope flows into the searches' tasks (<see cref="AsyncLocal{T}"/>).
/// </summary>
internal sealed class SearchDropScope : IDisposable
{
    private const int MaxKept = 200;
    private static readonly AsyncLocal<SearchDropScope?> CurrentScope = new();

    private readonly SearchDropScope? _outer;
    private readonly List<TorrentSearchResult> _notFreeleech = new();

    private SearchDropScope(SearchDropScope? outer)
    {
        _outer = outer;
    }

    public static SearchDropScope Begin()
    {
        var scope = new SearchDropScope(CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>The releases dropped as not freeleech while the scope was open.</summary>
    public IReadOnlyList<TorrentSearchResult> NotFreeleech
    {
        get
        {
            lock (_notFreeleech)
            {
                return _notFreeleech.ToList();
            }
        }
    }

    public static void NoteNotFreeleech(IEnumerable<TorrentSearchResult> dropped)
    {
        var scope = CurrentScope.Value;
        if (scope == null)
        {
            return;
        }

        lock (scope._notFreeleech)
        {
            foreach (var release in dropped)
            {
                if (scope._notFreeleech.Count >= MaxKept)
                {
                    break;
                }

                if (release != null)
                {
                    release.Labels ??= ReleaseLabels.Parse(release);
                    scope._notFreeleech.Add(release);
                }
            }
        }
    }

    public void Dispose()
    {
        if (ReferenceEquals(CurrentScope.Value, this))
        {
            CurrentScope.Value = _outer;
        }
    }
}
