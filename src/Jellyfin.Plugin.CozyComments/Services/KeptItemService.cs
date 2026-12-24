using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.CozyComments.Api;
using Jellyfin.Plugin.CozyComments.Data;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CozyComments.Services;

/// <summary>
/// "Keep comments after deletion": saves the name, poster and access rules of every commented item while it still exists,
/// so its comments can stay on the comments page after it is removed from the library.
/// The copy has to be made up front: when Jellyfin reports a removal, the poster file is usually gone already.
/// Copies are made when a comment is posted, at server start, when the setting is turned on, and when an item changes.
/// </summary>
public sealed class KeptItemService : IHostedService, IDisposable
{
    private const int PosterMaxHeight = 360; // the page shows posters about 100 px high; this leaves room for high-DPI screens
    private const int MaxPosterBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan s_startDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_changeDelay = TimeSpan.FromSeconds(5);

    private readonly CommentStore _store;
    private readonly ILibraryManager _library;
    private readonly IImageProcessor _images;
    private readonly ILogger<KeptItemService> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _changed = new();
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer _timer;
    private volatile bool _sweepAll;
    private bool _wasEnabled;

    /// <summary>Initializes a new instance of the <see cref="KeptItemService"/> class.</summary>
    /// <param name="store">Comment store.</param>
    /// <param name="library">Library manager.</param>
    /// <param name="images">Image processor.</param>
    /// <param name="logger">Logger.</param>
    public KeptItemService(CommentStore store, ILibraryManager library, IImageProcessor images, ILogger<KeptItemService> logger)
    {
        _store = store;
        _library = library;
        _images = images;
        _logger = logger;
        _timer = new Timer(_ => _ = RunAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static bool Enabled => Plugin.Settings.KeepCommentsAfterDeletion;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _wasEnabled = Enabled;
        _library.ItemUpdated += OnItemUpdated;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        if (_wasEnabled)
        {
            _sweepAll = true;
            Schedule(s_startDelay);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemUpdated -= OnItemUpdated;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await _timer.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _timer.Dispose();

    private void Schedule(TimeSpan delay)
    {
        try
        {
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Server is shutting down.
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        var enabled = Enabled;
        if (enabled && !_wasEnabled)
        {
            _sweepAll = true;
            Schedule(TimeSpan.Zero);
        }

        _wasEnabled = enabled;
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        // Runs for every item of a library scan, so only note the id; the database is asked once per batch.
        if (Enabled && e.Item is Video or Series)
        {
            _changed[e.Item.Id] = 0;
            Schedule(s_changeDelay);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await _runLock.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (!Enabled)
            {
                _changed.Clear();
                return;
            }

            var all = _sweepAll;
            _sweepAll = false;
            var changed = _changed.Keys.ToHashSet();
            foreach (var id in changed)
            {
                _changed.TryRemove(id, out _);
            }

            var saved = 0;
            foreach (var (itemId, posterItemId) in _store.GetCommentedItems())
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (!all && !changed.Contains(itemId) && !(posterItemId is Guid p && changed.Contains(p)))
                {
                    continue;
                }

                var item = _library.GetItemById(itemId);
                if (item is not null && await SaveAsync(item).ConfigureAwait(false))
                {
                    saved++;
                }
            }

            if (all)
            {
                _logger.LogInformation("[Cozy Comments] Keep comments after deletion: details of {N} commented items are saved", saved);
            }
        }
        catch (OperationCanceledException)
        {
            // Server is shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Cozy Comments] Could not save the details of commented items");
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <summary>Saves (or refreshes) the copy of an item's details. Does nothing when the setting is off. Never throws.</summary>
    /// <param name="item">The item, which must still exist.</param>
    /// <returns>True if the details are saved.</returns>
    public async Task<bool> SaveAsync(BaseItem item)
    {
        if (!Enabled)
        {
            return false;
        }

        try
        {
            var posterItem = ItemDisplay.PosterItem(item);
            var old = _store.GetKeptItem(item.Id);
            var kept = new KeptItem
            {
                ItemId = item.Id,
                Name = ItemDisplay.Name(item),
                Type = item.GetType().Name,
                PosterItemId = posterItem.Id,
                PosterSource = old?.PosterSource,
                PosterTag = old?.PosterTag,
                LibraryIds = _library.GetCollectionFolders(item).Select(f => f.Id).ToList(),
                OfficialRating = item.OfficialRatingForComparison,
                CustomRating = item.CustomRatingForComparison,
                CountryCode = item.GetPreferredMetadataCountryCode(),
                Tags = item.GetInheritedTags(),
            };

            // A poster we can't read now (e.g. its file was just removed) never replaces the one saved earlier.
            var poster = await ReadPosterAsync(posterItem, old).ConfigureAwait(false);
            if (poster is { } p)
            {
                kept.PosterSource = p.Source;
                kept.PosterTag = p.Tag;
            }

            await _store.SaveKeptItemAsync(kept, poster?.Bytes, poster?.Type).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Cozy Comments] Could not save the details of item {Id}; its comments may not be kept if it is deleted", item.Id);
            return false;
        }
    }

    /// <summary>Returns a small copy of the poster, or null if there is none or the saved one is still current.</summary>
    private async Task<(byte[] Bytes, string Type, string Tag, string Source)?> ReadPosterAsync(BaseItem item, KeptItem? old)
    {
        try
        {
            var info = item.GetImageInfo(ImageType.Primary, 0);
            if (info is null)
            {
                return null;
            }

            if (!info.IsLocalFile)
            {
                info = await _library.ConvertImageToLocal(item, info, 0).ConfigureAwait(false);
            }

            var source = item.Id.ToString("N") + ":" + _images.GetImageCacheTag(item, info);
            if (old?.PosterTag is not null && old.PosterSource == source)
            {
                return null;
            }

            var (path, mime, _) = await _images.ProcessImage(new ImageProcessingOptions
            {
                Item = item,
                ItemId = item.Id,
                Image = info,
                ImageIndex = 0,
                MaxHeight = PosterMaxHeight,
                Quality = 85,
                SupportedOutputFormats = new[] { ImageFormat.Jpg },
            }).ConfigureAwait(false);
            if (new FileInfo(path).Length > MaxPosterBytes)
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (CoverStore.Sniff(bytes) is null)
            {
                return null; // not a raster image we'd want to serve (e.g. SVG)
            }

            var tag = Convert.ToHexString(SHA256.HashData(bytes))[..32].ToLowerInvariant();
            return (bytes, mime ?? "image/jpeg", tag, source);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Cozy Comments] Could not save the poster of item {Id}", item.Id);
            return null;
        }
    }

    /// <summary>
    /// The saved details of an item that no longer exists, if the setting is on and the user was allowed to see the item.
    /// Always null for an item that still exists: then Jellyfin's own access check has the last word.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="user">The user.</param>
    /// <returns>The details or null.</returns>
    public KeptItem? GetVisible(Guid itemId, User user)
    {
        if (!Enabled || _library.GetItemById(itemId) is not null)
        {
            return null;
        }

        var kept = _store.GetKeptItem(itemId);
        return kept is not null && LibraryAllowed(kept, user) && ParentalAllowed(kept, user) ? kept : null;
    }

    /// <summary>Same rules as Jellyfin's library folders: blocked folders first, then "all folders" or the enabled list.</summary>
    private static bool LibraryAllowed(KeptItem kept, User user)
    {
        var blocked = user.GetPreferenceValues<Guid>(PreferenceKind.BlockedMediaFolders);
        if (blocked.Length > 0)
        {
            return kept.LibraryIds.Any(id => !blocked.Contains(id));
        }

        return user.HasPermission(PermissionKind.EnableAllFolders)
            || kept.LibraryIds.Intersect(user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders)).Any();
    }

    /// <summary>Runs Jellyfin's own parental check (age rating, unrated items, tags) on a stand-in with the saved values.</summary>
    private bool ParentalAllowed(KeptItem kept, User user)
    {
        try
        {
            BaseItem standIn = kept.Type switch
            {
                nameof(Movie) => new Movie(),
                nameof(Series) => new Series(),
                nameof(Episode) => new Episode(),
                _ => new Video(),
            };
            standIn.Id = kept.ItemId;
            standIn.Name = kept.Name;
            standIn.Path = string.Empty;
            standIn.OfficialRating = kept.OfficialRating;
            standIn.CustomRating = kept.CustomRating;
            standIn.PreferredMetadataCountryCode = kept.CountryCode;
            standIn.Tags = kept.Tags.ToArray();
            return standIn.IsParentalAllowed(user, false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Cozy Comments] Parental check failed for removed item {Id}; hiding its comments", kept.ItemId);
            return false;
        }
    }
}
