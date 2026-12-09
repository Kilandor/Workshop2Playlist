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

// Keeps the request queue across game restarts. The queue is saved whenever it changes. The saved
// requests come back on their own the first time a level loads in a lobby the host created (if
// "Auto-restore" is on); in a lobby the host was handed, or with auto-restore off, the host is
// told to use /w2p restore, so the saved tracks never land in someone else's playlist unasked.
// Tracks still in the playlist go straight back in the queue, missing ones are added to the
// playlist again, and ones that can't be added are dropped and reported to Streamer.bot as
// refused, like any other failed request.
public partial class W2PCore
{
    private const string QueueFileName = "request-queue.json";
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
        if (pendingRestore == null || restoreRunning || !Utilities.CanControlPlaylist()
            || ZeepkistNetwork.CurrentLobby?.Playlist == null)
            return;
        string lobbyId = ZeepkistNetwork.CurrentLobby.ID;
        bool createdHere = createdLobbyId != null && lobbyId == createdLobbyId;
        if (createdHere && Plugin.Instance.restoreQueueEnabled.Value)
        {
            startRestore();
            return;
        }
        if (restoreHintLobbyId == lobbyId)
            return;
        restoreHintLobbyId = lobbyId;
        Utilities.SendLocalChatMessage($"{pendingRestore.Count} request(s) were saved from last session. Type /w2p restore to add them back.");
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
    private void startRestore()
    {
        restoreRunning = true;
        playedDuringRestore.Clear();
        string lobbyId = ZeepkistNetwork.CurrentLobby.ID;
        pendingWorkshopRequests.Enqueue(() => restoreSavedQueue(lobbyId));
        if (!processingWorkshopRequests)
            processWorkshopRequests().Forget("Process workshop requests");
    }

    private async Task restoreSavedQueue(string lobbyId)
    {
        try
        {
            var saved = pendingRestore;
            if (saved == null)
                return;
            int generation = restoreGeneration;
            // Still hosting the same lobby, and no reset since the restore started.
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

            // Left the lobby while downloading (the saved queue stays for the next lobby), or reset.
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
            requestQueue.InsertRange(0, restored);
            pendingRestore = null;
            if (added > 0)
                asyncUpdateServerPlaylist().Forget("Update server playlist");

            surviving.UnionWith(keep.Select(r => r.requestId));
            refundDroppedRequests(dropped, surviving);
            updateRequestQueueCount();

            Utilities.Log($"Restored {restored.Count} saved request(s) ({added} added to the playlist again), dropped {dropped.Count}, {played} playing now.", Utilities.LogLevel.Info);
            if (restored.Count > 0 || dropped.Count > 0)
            {
                string text = $"Restored {restored.Count} requested track(s) from last session";
                if (dropped.Count > 0)
                    text += $", {dropped.Count} no longer available";
                Utilities.sendMessenger(text + ".", Plugin.Instance.messengerDuration.Value,
                    dropped.Count > 0 ? Utilities.LogLevel.Warning : Utilities.LogLevel.Info);
            }
            if (restored.Count > 0)
                onRequestAdded();
        }
        finally
        {
            restoreRunning = false;
        }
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
