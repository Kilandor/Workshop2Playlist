using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Ugc;

namespace Workshop2Playlist;

/// <summary>
/// Downloads a requested workshop item before its levels are added to the playlist,
/// the same way the game downloads items itself. If the game only downloads the item
/// on demand when its level comes up, it can fail to send the level to the server.
/// </summary>
public static class WorkshopPreDownload
{
    // Covers the download plus the game's install processing; past this the request fails
    // so a stuck download can't block the request queue.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);
    // How long to wait after the download for the game to register the levels.
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Makes sure the workshop item is installed and the game has registered the given levels.
    /// Returns true when they are ready. Call on the main thread; returns on the main thread.
    /// </summary>
    public static async Task<bool> EnsureReady(ulong workshopId, IReadOnlyCollection<string> levelUids)
    {
        if (workshopId == 0 || AllRegistered(levelUids))
            return true;

        var stopwatch = Stopwatch.StartNew();
        Item? found = await Item.GetAsync(workshopId);
        await MainThread.Switch();
        if (!found.HasValue)
        {
            Utilities.Log($"Pre-download: Steam returned no item for workshop id {workshopId}.", Utilities.LogLevel.Error);
            return false;
        }
        Item item = found.Value;

        if (!item.IsInstalled || item.NeedsUpdate)
        {
            Utilities.sendMessenger($"Downloading {item.Title}...", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);

            // Follow the game's own setting, as its native download does.
            if (!item.IsSubscribed && PlayerManager.Instance.instellingen.Settings.online_auto_subscribe)
            {
                await item.Subscribe();
                await MainThread.Switch();
            }

            // Track it so the game shows its download progress, as its own download path does.
            // The game may already be tracking it (e.g. after subscribing), which throws.
            bool tracked = false;
            try
            {
                WorkshopManager.Instance.TrackItemManually(item);
                tracked = true;
            }
            catch (ArgumentException)
            {
                // Already tracked by the game; leave its tracking alone.
            }

            bool downloaded;
            using (var cts = new CancellationTokenSource(Timeout))
            {
                try
                {
                    downloaded = await item.DownloadAsync(ct: cts.Token);
                }
                catch (OperationCanceledException)
                {
                    downloaded = false;
                }
            }
            await MainThread.Switch();

            // Always untrack, success or failure, so nothing is left behind (the game's install
            // handler may already have removed it).
            if (tracked)
            {
                try { WorkshopManager.Instance.UntrackItemManually(item); }
                catch (Exception) { }
            }

            if (!downloaded)
            {
                Utilities.Log($"Pre-download: download of {item.Title} ({workshopId}) failed or timed out.", Utilities.LogLevel.Error);
                return false;
            }
        }

        // The game registers the levels in its install handler, a moment after the download
        // finishes. Wait for that so the level is found locally when it comes up. The item is
        // installed either way, so if this doesn't happen in time just carry on.
        var registerWait = Stopwatch.StartNew();
        while (!AllRegistered(levelUids))
        {
            if (registerWait.Elapsed > RegisterTimeout || stopwatch.Elapsed > Timeout)
            {
                Utilities.Log($"Pre-download: {item.Title} ({workshopId}) is installed but the game hasn't registered all its levels yet; adding anyway.", Utilities.LogLevel.Warning);
                return true;
            }
            await Task.Delay(100);
            await MainThread.Switch();
        }

        Utilities.Log($"Pre-download: {item.Title} ({workshopId}) ready.", Utilities.LogLevel.Info);
        return true;
    }

    private static bool AllRegistered(IEnumerable<string> levelUids)
    {
        var levelManager = LevelManager.Instance;
        if (levelManager == null)
            return false;
        return levelUids.All(uid => levelManager.TryGetLevel(uid, out var level) && level != null);
    }
}
