using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using ZeepkistClient;
using ZeepkistNetworking;
using ZeepSDK.Level;
using ZeepSDK.Multiplayer;

namespace Workshop2Playlist;

/// <summary>
/// One waiting request as saved to disk.
/// </summary>
public class SavedRequest
{
    public string name = "";
    public string uid = "";
    public string author = "";
    public ulong workshopId;
    public string user = "";
    // Tracks of one request (a pack) share this id; it's only used to group them in the file.
    public int requestId;
    public RequestInfo request;
}

internal class SavedQueueFile
{
    public int v = 1;
    public List<SavedRequest> requests = new List<SavedRequest>();
}

// Keeps the request queue across game restarts and lobbies. The queue is saved whenever it
// changes, and leaving a lobby moves the waiting requests into the saved ones. The saved
// requests come back on their own the first time a level loads in a lobby the host created (if
// "Auto-restore" is on); in a lobby the host was handed, or with auto-restore off, the host is
// told to use /w2p restore, so the saved tracks never land in someone else's playlist unasked.
// Tracks still in the playlist go straight back in the queue, missing ones are added to the
// playlist again, and ones that can't be added are dropped and reported to Streamer.bot as
// refused, like any other failed request.
public partial class W2PCore
{
    private const string QueueFileName = "request-queue.json";
    // A new lobby sends its own playlist (sometimes more than once) in its first seconds. An
    // auto-restore waits until no playlist change has been sent by anyone for QuietSeconds (and at
    // least MinWaitSeconds, so the lobby's first send has happened), but no longer than MaxWaitSeconds.
    private const float QuietSeconds = 3.5f;
    private const float MinWaitSeconds = 1f;
    private const float MaxWaitSeconds = 20f;
    // Times the playlist is sent again when restored tracks are missing from it afterwards.
    private const int RestoreSendAttempts = 3;
    // Saved requests waiting to be restored, oldest first; null when there is nothing to restore.
    private List<SavedRequest> pendingRestore;
    private bool restoreRunning;
    // Bumped by /w2p reset, so a restore that is still downloading drops its results.
    private int restoreGeneration;
    // Levels that started while a restore was running: those requests have been played.
    private readonly HashSet<string> playedDuringRestore = new HashSet<string>();
    // The lobby this host created (auto-restore only happens there) and the last lobby the host
    // was told about the saved requests in.
    private string createdLobbyId;
    private string restoreHintLobbyId;

    private static string queueFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Zeepkist", "Mods", MyPluginInfo.PLUGIN_GUID, QueueFileName);

    /// <summary>Reads the queue saved by the last session. Call once, after the config is bound.</summary>
    internal void loadSavedQueue()
    {
        try
        {
            string path = queueFilePath;
            if (!File.Exists(path))
                return;
            var file = JsonConvert.DeserializeObject<SavedQueueFile>(File.ReadAllText(path));
            var saved = file?.requests?.Where(r => r != null && !string.IsNullOrEmpty(r.uid)).ToList();
            if (saved == null || saved.Count == 0)
                return;
            pendingRestore = saved;
            // New requests get ids above the saved ones, so the two never look like one pack.
            lastRequestId = Math.Max(lastRequestId, saved.Max(r => r.requestId));
            Utilities.Log($"Found {saved.Count} saved request(s) from last session.", Utilities.LogLevel.Info);
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't read the saved request queue: " + e.Message, Utilities.LogLevel.Warning);
        }
    }

    private static SavedRequest toSaved(RequestQueue r) => new SavedRequest
    {
        name = r.name ?? "",
        uid = r.uid ?? "",
        author = r.author ?? "",
        workshopId = r.workshopId,
        user = r.user ?? "",
        requestId = r.requestId,
        request = r.request
    };

    // Writes the queue (and anything not restored yet, ahead of it) to disk. Main thread only.
    private void saveQueue()
    {
        try
        {
            var file = new SavedQueueFile();
            var queued = requestQueue.Select(r => r.uid).ToHashSet();
            if (pendingRestore != null)
                file.requests.AddRange(pendingRestore.Where(r => !queued.Contains(r.uid)));
            file.requests.AddRange(requestQueue.Select(toSaved));

            string path = queueFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // Write a temp file and swap it in, so a crash mid-write never leaves a broken queue.
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(file, Formatting.Indented));
            if (File.Exists(path))
                File.Replace(temp, path, null);
            else
                File.Move(temp, path);
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't save the request queue: " + e.Message, Utilities.LogLevel.Warning);
        }
    }

    /// <summary>The host created a lobby (MultiplayerApi.CreatedRoom): saved requests may come back on their own there.</summary>
    internal void onCreatedLobby()
    {
        createdLobbyId = ZeepkistNetwork.CurrentLobby?.ID;
    }

    // Called when a level loads. In a lobby the host created, with auto-restore on, the saved queue
    // comes back now; anywhere else the host is told once per lobby that /w2p restore brings it back.
    private void restoreSavedQueueIfPending()
    {
        if (restoreRunning && LevelApi.CurrentLevel != null)
            playedDuringRestore.Add(LevelApi.CurrentLevel.UID);
        // A saved track that plays (requested again and played, or picked by hand) is done.
        if (!restoreRunning && LevelApi.CurrentLevel != null && Utilities.CanControlPlaylist())
            retireSavedRequest(LevelApi.CurrentLevel.UID);
        if (pendingRestore == null || pendingRestore.Count == 0 || restoreRunning || !Utilities.CanControlPlaylist()
            || ZeepkistNetwork.CurrentLobby?.Playlist == null)
            return;
        string lobbyId = ZeepkistNetwork.CurrentLobby.ID;
        bool createdHere = createdLobbyId != null && lobbyId == createdLobbyId;
        if (createdHere && Plugin.Instance.restoreQueueEnabled.Value)
        {
            startRestore(waitForQuiet: true);
            return;
        }
        if (restoreHintLobbyId == lobbyId)
            return;
        restoreHintLobbyId = lobbyId;
        Utilities.SendLocalChatMessage($"{pendingRestore.Count} request(s) are saved from an earlier lobby or session. Type /w2p restore to add them back.");
    }

    /// <summary>/w2p restore: brings the saved requests back now, whatever the auto-restore setting.</summary>
    public void restoreSavedQueueNow()
    {
        if (restoreRunning)
        {
            Utilities.SendLocalChatMessage("The saved requests are already being restored.");
            return;
        }
        if (pendingRestore == null || pendingRestore.Count == 0)
        {
            Utilities.SendLocalChatMessage("There are no saved requests to restore.");
            return;
        }
        if (!Utilities.CanControlPlaylist() || ZeepkistNetwork.CurrentLobby?.Playlist == null)
        {
            Utilities.SendLocalChatMessage("You must be hosting an online lobby with the mod enabled.");
            return;
        }
        startRestore();
    }

    // Queued with the other requests, so it never overtakes requests that are still being added.
    private void startRestore(bool waitForQuiet = false)
    {
        restoreRunning = true;
        playedDuringRestore.Clear();
        string lobbyId = ZeepkistNetwork.CurrentLobby.ID;
        pendingWorkshopRequests.Enqueue(() => restoreSavedQueue(lobbyId, waitForQuiet));
        if (!processingWorkshopRequests)
            processWorkshopRequests().Forget("Process workshop requests");
    }

    private async Task restoreSavedQueue(string lobbyId, bool waitForQuiet)
    {
        bool handedOff = false;
        try
        {
            if (waitForQuiet)
            {
                float started = clockNow;
                while (true)
                {
                    float waited = clockNow - started;
                    if ((waited >= MinWaitSeconds && secondsSincePlaylistSent >= QuietSeconds) || waited >= MaxWaitSeconds)
                        break;
                    await Task.Delay(250);
                    await MainThread.Switch();
                }
            }
            var saved = pendingRestore;
            if (saved == null)
                return;
            int generation = restoreGeneration;
            // Still hosting the same lobby, and no reset or lobby change since the restore started.
            bool stillValid() => generation == restoreGeneration && pendingRestore == saved
                && Utilities.CanControlPlaylist() && ZeepkistNetwork.CurrentLobby?.ID == lobbyId;
            if (!stillValid())
                return;

            string playingUid = LevelApi.CurrentLevel?.UID;
            var inPlaylist = ZeepkistNetwork.CurrentLobby.Playlist.Select(l => l.UID).ToHashSet();
            var keep = new List<SavedRequest>();
            var dropped = new List<SavedRequest>();
            // Saved requests (by saved id) that still have a track queued, playing or coming back.
            var surviving = new HashSet<int>();
            int played = 0;
            foreach (var entry in saved)
            {
                // Requested again (or still queued): the newer entry stands.
                if (requestQueue.Any(r => r.uid == entry.uid) || keep.Any(r => r.uid == entry.uid))
                {
                    surviving.Add(entry.requestId);
                    continue;
                }
                // The level loading right now is that request, so it counts as played.
                if (entry.uid == playingUid)
                {
                    played++;
                    surviving.Add(entry.requestId);
                    continue;
                }
                if (inPlaylist.Contains(entry.uid) || entry.workshopId != 0)
                    keep.Add(entry);
                else
                    dropped.Add(entry);
            }

            // Make sure the workshop items of tracks that have to be added again still exist.
            var missing = keep.Where(r => !inPlaylist.Contains(r.uid)).ToList();
            if (missing.Count > 0 && Plugin.Instance.preDownloadEnabled.Value)
            {
                foreach (var item in missing.GroupBy(r => r.workshopId))
                {
                    bool ready = await WorkshopPreDownload.EnsureReady(item.Key, item.Select(r => r.uid).ToList());
                    await MainThread.Switch();
                    // Reset, or left the lobby: start no more downloads (the saved queue stays
                    // for the next lobby after leaving).
                    if (!stillValid())
                        return;
                    if (ready)
                        continue;
                    Utilities.Log($"Saved request(s) from workshop item {item.Key} couldn't be downloaded; dropping them.", Utilities.LogLevel.Warning);
                    foreach (var entry in item)
                    {
                        keep.Remove(entry);
                        dropped.Add(entry);
                    }
                }
            }

            if (!stillValid())
                return;

            // Requests whose level was played while the downloads ran are done.
            foreach (var entry in keep.Where(r => playedDuringRestore.Contains(r.uid)).ToList())
            {
                keep.Remove(entry);
                surviving.Add(entry.requestId);
                played++;
            }

            int added = 0;
            inPlaylist = ZeepkistNetwork.CurrentLobby.Playlist.Select(l => l.UID).ToHashSet();
            var restored = new List<RequestQueue>();
            var newGroupIds = new Dictionary<int, int>();
            foreach (var entry in keep)
            {
                if (requestQueue.Any(r => r.uid == entry.uid))
                    continue;
                if (!inPlaylist.Contains(entry.uid))
                {
                    MultiplayerApi.AddLevelToPlaylist(new PlaylistItem(entry.uid, entry.workshopId, entry.name, entry.author), false);
                    inPlaylist.Add(entry.uid);
                    added++;
                }
                if (!newGroupIds.TryGetValue(entry.requestId, out int group))
                    newGroupIds[entry.requestId] = group = ++lastRequestId;
                restored.Add(new RequestQueue(entry.name, entry.uid, entry.user, group)
                {
                    author = entry.author ?? "",
                    workshopId = entry.workshopId,
                    request = entry.request
                });
                requestedUids.Add(entry.uid);
            }

            // Saved requests are older than anything that came in this session, so they go first.
            // They stay saved as well until the playlist has gone out (finishRestore).
            requestQueue.InsertRange(0, restored);
            updateRequestQueueCount();
            surviving.UnionWith(keep.Select(r => r.requestId));
            if (restored.Count > 0)
            {
                // Paused: a restored request may now be next; keep it waiting, as for a new request.
                if (autoQueuePaused)
                    keepRequestsWaiting();
                onRequestAdded();
            }

            handedOff = true;
            finishRestore(saved, generation, lobbyId, restored, dropped, surviving, added, played)
                .Forget("Finish restore");
        }
        finally
        {
            if (!handedOff)
                restoreRunning = false;
        }
    }

    // Sends the playlist with the tracks added back, then forgets the saved requests. If the host
    // lost control first, the restored requests are taken out again and stay saved, so
    // /w2p restore can run again.
    private async Task finishRestore(List<SavedRequest> saved, int generation, string lobbyId,
        List<RequestQueue> restored, List<SavedRequest> dropped, HashSet<int> surviving, int added, int played)
    {
        try
        {
            // Send the playlist, then check the restored tracks are really on it: the server can
            // reject a change ("too fast") or the game can replace the playlist meanwhile. Missing
            // tracks are added and sent again a few times before giving up.
            bool onPlaylist = false;
            bool lost = false;
            bool needSend = added > 0;
            int accepts = hostPlaylistAccepts;
            for (int attempt = 0; attempt < RestoreSendAttempts; attempt++)
            {
                bool sent = !needSend || await asyncUpdateServerPlaylist();
                await MainThread.Switch();
                // A reset or leaving the lobby already dealt with the queue and the saved requests.
                if (generation != restoreGeneration || pendingRestore != saved)
                    return;
                if (!sent || !Utilities.CanControlPlaylist() || ZeepkistNetwork.CurrentLobby?.ID != lobbyId)
                {
                    lost = true;
                    break;
                }
                // The host accepted the playlist menu (e.g. loaded a playlist) since: the restored
                // requests are ordinary requests now ("Keep on playlist change" decides if their
                // tracks stay), so don't put tracks back over the host's choice.
                if (hostPlaylistAccepts != accepts)
                {
                    onPlaylist = true;
                    break;
                }
                var playlist = ZeepkistNetwork.CurrentLobby.Playlist;
                var present = playlist.Select(l => l.UID).ToHashSet();
                // Requests played or removed meanwhile are no longer in the queue and don't count.
                var missing = restored.Where(r => requestQueue.Contains(r) && !present.Contains(r.uid)).ToList();
                if (missing.Count == 0)
                {
                    onPlaylist = true;
                    break;
                }
                Utilities.Log($"{missing.Count} restored track(s) aren't on the playlist after sending it; adding them again (attempt {attempt + 1}).", Utilities.LogLevel.Warning);
                foreach (var request in missing)
                    MultiplayerApi.AddLevelToPlaylist(new PlaylistItem(request.uid, request.workshopId, request.name, request.author), false);
                needSend = true;
            }
            if (!onPlaylist)
            {
                foreach (var request in restored)
                    requestQueue.Remove(request);
                // Ones that played meanwhile are done.
                saved.RemoveAll(r => playedDuringRestore.Contains(r.uid));
                if (saved.Count == 0)
                    pendingRestore = null;
                updateRequestQueueCount();
                foreach (var request in restored)
                    requestedUids.Remove(request.uid);
                Utilities.Log(lost
                    ? "Lost control of the playlist before the restored requests went out; they stay saved."
                    : "The restored tracks didn't stay on the playlist; the requests stay saved.", Utilities.LogLevel.Warning);
                if (pendingRestore != null)
                    Utilities.SendLocalChatMessage("The saved requests couldn't be restored. Type /w2p restore to try again while hosting.");
                return;
            }

            pendingRestore = null;
            // Save first (updateRequestQueueCount saves the queue), so a crash right after the
            // "no longer available" replies can't send them again next session.
            updateRequestQueueCount();
            refundDroppedRequests(dropped, surviving);

            Utilities.Log($"Restored {restored.Count} saved request(s) ({added} added to the playlist again), dropped {dropped.Count}, {played} playing now.", Utilities.LogLevel.Info);
            if (restored.Count > 0 || dropped.Count > 0)
            {
                string text = $"Restored {restored.Count} requested track(s)";
                if (dropped.Count > 0)
                    text += $", {dropped.Count} no longer available";
                Utilities.sendMessenger(text + ".", Plugin.Instance.messengerDuration.Value,
                    dropped.Count > 0 ? Utilities.LogLevel.Warning : Utilities.LogLevel.Info);
            }
        }
        finally
        {
            restoreRunning = false;
        }
    }

    // A saved request whose track was requested again or has played is done: forget it.
    private void retireSavedRequest(string uid)
    {
        if (pendingRestore == null || pendingRestore.RemoveAll(r => r.uid == uid) == 0)
            return;
        if (pendingRestore.Count == 0 && !restoreRunning)
            pendingRestore = null;
        saveQueue();
    }

    /// <summary>
    /// Left the lobby (MultiplayerApi.DisconnectedFromGame): the waiting requests leave with it and
    /// are kept as saved requests, restored by the usual rules (on their own only in a lobby the
    /// host creates, otherwise with /w2p restore). A restore still running is cancelled.
    /// </summary>
    internal void onLeftLobby()
    {
        if (requestQueue.Count == 0)
            return;
        var queuedUids = requestQueue.Select(r => r.uid).ToHashSet();
        var saved = new List<SavedRequest>();
        if (pendingRestore != null)
            saved.AddRange(pendingRestore.Where(r => !queuedUids.Contains(r.uid)));
        saved.AddRange(requestQueue.Select(toSaved));
        pendingRestore = saved;
        restoreGeneration++;
        requestQueue.Clear();
        requestedUids.Clear();
        autoQueueActive = false;
        autoQueueWaiting = false;
        autoQueuePaused = false;
        desiredNextUid = null;
        updateRequestQueueCount();
        Utilities.Log($"Left the lobby with {saved.Count} request(s) waiting; they are saved for /w2p restore.", Utilities.LogLevel.Info);
    }

    // A dropped request is reported as refused through the usual status reply, so Streamer.bot can
    // refund it and tell the viewer. A pack is only reported when none of its tracks came back.
    private static void refundDroppedRequests(List<SavedRequest> dropped, HashSet<int> surviving)
    {
        foreach (var group in dropped.Where(r => r.request != null).GroupBy(r => r.requestId))
        {
            if (surviving.Contains(group.Key))
                continue;
            var request = group.First().request;
            Utilities.Log($"Saved request from {request.User} ({group.First().name}) is no longer available; refusing it.", Utilities.LogLevel.Info);
            var args = statusArgs(request, group.First().workshopId != 0 ? group.First().workshopId.ToString() : null);
            args["trackName"] = group.First().name;
            args["author"] = group.First().author;
            sendStatus(request, args, false, "dropped");
        }
    }

#if DEBUG
    // For the in-game self-test (Debug builds only).
    internal static string debugQueueFilePath => queueFilePath;
    internal bool debugRestorePending => pendingRestore != null || restoreRunning;

    internal static SavedQueueFile debugReadSavedQueue()
    {
        string path = queueFilePath;
        return File.Exists(path) ? JsonConvert.DeserializeObject<SavedQueueFile>(File.ReadAllText(path)) : null;
    }

    // Restores the given saved requests as if they had been read at start-up.
    internal void debugRestore(List<SavedRequest> saved)
    {
        pendingRestore = saved;
        restoreSavedQueueNow();
    }
#endif

    // /w2p reset also forgets the saved queue that wasn't restored yet, including one being restored.
    private void discardPendingRestore()
    {
        pendingRestore = null;
        restoreGeneration++;
    }

#if DEBUG
    // Self-test: pretend the game restarted with the current queue saved.
    internal bool debugHasSavedRequests => pendingRestore != null && pendingRestore.Count > 0;
    internal bool debugRestoreRunning => restoreRunning;
    internal void debugSimulateRestart()
    {
        pendingRestore = requestQueue.Select(toSaved).ToList();
        requestQueue.Clear();
        saveQueue();
    }
#endif
}
