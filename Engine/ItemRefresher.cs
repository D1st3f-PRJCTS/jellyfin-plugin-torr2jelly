using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Puts a placeholder's state line into the Jellyfin item itself, next to its .nfo. The .nfo alone does not reach
/// every release: from Jellyfin 12 a local .nfo no longer replaces a description the item already has (from TMDb), and
/// reporting the folder as changed makes Jellyfin look for files rather than read metadata. The description and the tag
/// are set on the item (a metadata edit, as the web client's editor makes one); Jellyfin's NFO saver then writes the
/// same into the .nfo, and later refreshes keep it, since the description is no longer empty. Only placeholders are
/// ever passed here.
/// </summary>
public sealed class ItemRefresher
{
    private readonly ILibraryManager _library;
    private readonly ILogger<ItemRefresher> _logger;

    public ItemRefresher(ILibraryManager library, ILogger<ItemRefresher> logger)
    {
        _library = library;
        _logger = logger;
    }

    /// <summary>Finds the item at <paramref name="path"/> (tests replace it).</summary>
    internal Func<string, bool, BaseItem?>? FindItem { get; set; }

    /// <summary>Stores a changed item (tests replace it).</summary>
    internal Func<BaseItem, CancellationToken, Task>? Save { get; set; }

    /// <summary>
    /// Sets the state line (<paramref name="status"/>, or none to take it out) and the tag on the item at
    /// <paramref name="path"/>; <paramref name="overview"/> goes below the line when the item has no description.
    /// Returns true when the item was changed; false when there is no such item or nothing to change.
    /// </summary>
    public async Task<bool> ApplyStatusAsync(string path, bool isFolder, string? status, string? overview, CancellationToken ct)
    {
        try
        {
            var item = FindItem != null ? FindItem(path, isFolder) : _library.FindByPath(path, isFolder);
            if (item == null)
            {
                return false;
            }

            var current = item.Overview;
            if (status == null && !PlaceholderStatusNfo.HasStatusLine(current) && !(item.Tags ?? Array.Empty<string>()).Contains(PlaceholderStatusNfo.Tag, StringComparer.Ordinal))
            {
                return false; // nothing of the plugin's on it: a real item is never rewritten
            }

            var wanted = status == null ? PlaceholderStatusNfo.StripStatus(current) : PlaceholderStatusNfo.ComposePlot(current, status, overview);
            if (string.IsNullOrEmpty(wanted) && string.IsNullOrEmpty(current))
            {
                wanted = current;
            }

            var tags = (item.Tags ?? Array.Empty<string>()).ToList();
            var tagged = tags.Contains(PlaceholderStatusNfo.Tag, StringComparer.Ordinal);
            var changed = !string.Equals(wanted, current, StringComparison.Ordinal) || tagged != (status != null);
            if (!changed)
            {
                return false;
            }

            item.Overview = string.IsNullOrEmpty(wanted) ? null : wanted;
            if (status != null && !tagged)
            {
                tags.Add(PlaceholderStatusNfo.Tag);
            }
            else if (status == null)
            {
                tags.RemoveAll(t => t == PlaceholderStatusNfo.Tag);
            }

            item.Tags = tags.ToArray();
            if (Save != null)
            {
                await Save(item, ct);
            }
            else
            {
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The .nfo carries the line either way; Jellyfin reads it at its next refresh of the item.
            _logger.LogDebug(ex, "Could not set the state on the item of {Path}", path);
            return false;
        }
    }
}
