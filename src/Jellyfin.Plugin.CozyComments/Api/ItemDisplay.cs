using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.CozyComments.Api;

/// <summary>How an item is shown on the comments page.</summary>
internal static class ItemDisplay
{
    /// <summary>The item whose poster is shown: the series for episodes, otherwise the item itself.</summary>
    /// <param name="it">The item.</param>
    /// <returns>The poster's item.</returns>
    internal static BaseItem PosterItem(BaseItem it) => it is Episode ep && ep.Series is not null ? ep.Series : it;

    /// <summary>"Film (2024)", "Series" or "Series S01E02 - Episode".</summary>
    /// <param name="it">The item.</param>
    /// <returns>The display name.</returns>
    internal static string Name(BaseItem it)
    {
        if (it is Episode ep)
        {
            var s = ep.ParentIndexNumber is int sn ? $"S{sn:00}" : string.Empty;
            var e = ep.IndexNumber is int en ? $"E{en:00}" : string.Empty;
            var code = (s + e).Length > 0 ? " " + s + e : string.Empty;
            return $"{ep.SeriesName}{code} - {ep.Name}";
        }

        return it.ProductionYear is int y && it is not Series ? $"{it.Name} ({y})" : it.Name ?? "Unknown";
    }
}
