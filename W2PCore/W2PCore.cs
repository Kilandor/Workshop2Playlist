using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Newtonsoft.Json.Linq;
using ZeepkistClient;
using ZeepkistNetworking;
using ZeepSDK.Level;
using ZeepSDK.Multiplayer;

namespace Workshop2Playlist;
public class RequestQueue
{
    public string name { get; set; }
    public string uid { get; set; }
    // Who requested it, as used for the per-user limit: the Twitch user id when known, else the
    // name ("" for requests without a user, e.g. Zua).
    public string user { get; set; }
    // Tracks added by the same request (one pack) share this id.
    public int requestId { get; set; }
    public string author { get; set; } = "";
    public ulong workshopId { get; set; }
    // Who asked and how to report back (name shown in the requests window, redeem ids for refunds).
    // Shared by the tracks of one request; null when unknown.
    public RequestInfo request { get; set; }

    public RequestQueue(string trackName, string trackUID, string requestUser = "", int requestGroup = 0)
    {
        name = trackName;
        uid = trackUID;
        user = requestUser ?? "";
        requestId = requestGroup;
    }
}
public partial class W2PCore
{
    List<RequestQueue> requestQueue = new List<RequestQueue>();
    // The waiting requests, in play order. Read on the main thread only.
    public IReadOnlyList<RequestQueue> requests => requestQueue;
    // Every UID added as a request, played or not, so resuming never lands on a request.
    private readonly HashSet<string> requestedUids = new HashSet<string>();
    private static readonly SemaphoreSlim updatePlaylistQueue = new SemaphoreSlim(1, 1);
    // One shared client; creating one per request can exhaust sockets.
    private static readonly HttpClient httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    // Workshop requests waiting to be processed, oldest first. Only touched on the main thread.
    private readonly Queue<Func<Task>> pendingWorkshopRequests = new Queue<Func<Task>>();
    private bool processingWorkshopRequests;

    /// <summary>
    /// Queues a workshop request. Requests are processed one at a time in the order
    /// they arrive, so they are added to the playlist in redemption order and the
    /// duplicate check always sees the previous request's levels. Call on the main thread.
    /// </summary>
    public void queueWorkshopItem(string workshopUrl, string user = "", string rewardId = "", string redemptionId = "", bool? randomPack = null)
    {
        queueWorkshopItem(workshopUrl, RequestInfo.Local(user, rewardId, redemptionId, randomPack));
    }

    /// <param name="workshopUrl">A Steam Workshop or zeepki.st link, or text containing one (what the viewer typed).</param>
    public void queueWorkshopItem(string workshopUrl, RequestInfo request)
    {
        // Remember the lobby the request came in for; it's refunded if the host leaves it first.
        string lobbyId = ZeepkistNetwork.CurrentLobby?.ID;
        pendingWorkshopRequests.Enqueue(() => addWorkshopItem(workshopUrl, request, lobbyId));
        if (!processingWorkshopRequests)
            processWorkshopRequests().Forget("Process workshop requests");
    }

    private async Task processWorkshopRequests()
    {
        processingWorkshopRequests = true;
        try
        {
            while (pendingWorkshopRequests.Count > 0)
            {
                Func<Task> request = pendingWorkshopRequests.Dequeue();
                try
                {
                    await request();
                }
                catch (Exception e)
                {
                    Utilities.Log("Workshop request failed: "+e, Utilities.LogLevel.Error);
                }
                // Stay on the main thread between requests.
                await MainThread.Switch();
            }
        }
        finally
        {
            processingWorkshopRequests = false;
        }
    }

    /// <param name="request">Who asked, and the per-request settings. Its RandomPack picks a pack's tracks at
    /// random when trimming it; null uses the config setting (lets a request override it, e.g. per channel redeem).</param>
    /// <param name="lobbyId">The lobby the request was accepted in; null skips the lobby check.</param>
    public async Task<bool> addWorkshopItem(string workshopUrl, RequestInfo request, string lobbyId = null)
    {
        request ??= RequestInfo.Local();
        string user = request.User;
        bool randomTrim = request.RandomPack ?? Plugin.Instance.randomPackSelection.Value;
        // Per-reward limits from Streamer.bot, else the mod's settings.
        int maxTracks = request.MaxTracks ?? Plugin.Instance.maxPackLimit.Value;
        bool allowPacks = request.AllowPacks ?? Plugin.Instance.allowPacks.Value;
        double maxAuthorTime = request.MaxAuthorTimeSec ?? Plugin.Instance.maxAuthorTimeSec.Value;
        // Trims the pack to at most max tracks: random picks, or the first ones in pack order.
        void trimLevels(JArray list, int max)
        {
            while (list.Count > max)
                list.RemoveAt(randomTrim ? UnityEngine.Random.Range(0, list.Count) : list.Count - 1);
        }

        string apiUrlBase = "https://zeepkist.kilandor.com/workshop2playlist/index.php?workshopUrl=";
        string apiSearchBase = "https://zeepkist.kilandor.com/workshop2playlist/index.php?search=";
        // Accept the link anywhere in the text, in any of Steam's URL forms, a zeepki.st workshop
        // link (the same workshop item, so the same pack rules), or a zeepki.st level link (one
        // track, picked out of whichever workshop item holds it by the backend). A v2
        // request is what the viewer typed, so it needs a real link; v1 and local callers pass a
        // URL that was already picked out, so it's used as given if it isn't in a known form.
        // Links to several items are refused below rather than picking one of them.
        bool severalLinks = RequestInfo.HasSeveralLinks(workshopUrl);
        string foundUrl = RequestInfo.FindWorkshopUrl(workshopUrl);
        string levelHash = foundUrl == null ? RequestInfo.FindLevelHash(workshopUrl) : null;
        if (levelHash != null)
            foundUrl = RequestInfo.LevelUrl(levelHash);
        // No link: search for a track by name or author instead (the backend matches it).
        string searchText = foundUrl == null && Plugin.Instance.searchRequestsEnabled.Value
            ? RequestInfo.SearchText(workshopUrl)
            : null;
        workshopUrl = foundUrl ?? workshopUrl?.Trim() ?? "";
        string requestWorkshopId = null;
        if (levelHash == null && searchText == null && (foundUrl != null || request.Version < 2) && Uri.TryCreate(workshopUrl, UriKind.Absolute, out Uri uri))
            requestWorkshopId = HttpUtility.ParseQueryString(uri.Query)["id"];

        var argsObj = severalLinks
            ? statusArgs(request, null, null)
            : statusArgs(request, requestWorkshopId, levelHash);
        if (searchText != null)
        {
            argsObj["idType"] = "search";
            argsObj["query"] = searchText;
        }

        // Tell Streamer.bot the request failed so it can be refunded. Every failure carries a
        // reason; "error" covers anything without a more specific one.
        void sendRedemptionFailure()
        {
            sendStatus(request, argsObj, false, argsObj["reason"]?.ToString() ?? "error");
        }

        // Still hosting the lobby the request came in for (checked before starting and before adding).
        bool stillInLobby() => Utilities.CanControlPlaylist()
                               && (lobbyId == null || ZeepkistNetwork.CurrentLobby?.ID == lobbyId);
        bool rejectIfLeftLobby()
        {
            if (stillInLobby())
                return false;
            Utilities.Log($"No longer hosting the lobby; refunding the request {workshopUrl}", Utilities.LogLevel.Info);
            argsObj["reason"] = "lobby";
            sendRedemptionFailure();
            return true;
        }
        if (rejectIfLeftLobby())
            return false;

        if (severalLinks)
        {
            Utilities.Log($"{user} sent more than one link in a request; refused", Utilities.LogLevel.Info);
            refusalMessenger(request, "Send only one link per request.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
            argsObj["reason"] = "multipleLinks";
            sendRedemptionFailure();
            return false;
        }

        // A request without a link is invalid whatever the user's limit, so check it first.
        if (string.IsNullOrEmpty(requestWorkshopId) && levelHash == null && searchText == null)
        {
            Utilities.Log("No Steam Workshop or zeepki.st link in request: "+workshopUrl, Utilities.LogLevel.Error);
            refusalMessenger(request, "Invalid workshop or zeepki.st link.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            // With search turned off, only a link will do, and the reply should say so.
            argsObj["reason"] = Plugin.Instance.searchRequestsEnabled.Value ? "invalid" : "linkOnly";
            sendRedemptionFailure();
            return false;
        }

        // Per-user limit: how many more tracks this user may have waiting (null = unlimited).
        int? userSlots = remainingUserSlots(request.UserKey);
        if (userSlots == 0)
        {
            Utilities.Log($"{user} has reached the request limit ({Plugin.Instance.maxRequestsPerUser.Value}); rejected {workshopUrl}", Utilities.LogLevel.Info);
            refusalMessenger(request, $"{user} has reached the request limit ({Plugin.Instance.maxRequestsPerUser.Value}).", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
            argsObj["reason"] = "limit";
            sendRedemptionFailure();
            return false;
        }

        try
        {
            // Fetch the API response
            string apiUrl = searchText != null
                ? apiSearchBase + Uri.EscapeDataString(searchText)
                : apiUrlBase + Uri.EscapeDataString(workshopUrl);
            if (searchText != null)
                Utilities.Log($"Searching for a track: {searchText}", Utilities.LogLevel.Info);
            HttpResponseMessage response = await httpClient.GetAsync(apiUrl);
            string responseBody = await response.Content.ReadAsStringAsync();
            // The await above can resume on a thread-pool thread; everything below
            // touches the playlist and game UI, so continue on the main thread.
            await MainThread.Switch();
            // Non-2xx without a JSON body (proxy error page, outage) gets a clear
            // message; a JSON error body still falls through to the normal handling.
            if (!response.IsSuccessStatusCode && !responseBody.TrimStart().StartsWith("{"))
            {
                Utilities.Log($"Server returned HTTP {(int)response.StatusCode}\n URL: {workshopUrl}\n Body: {responseBody}", Utilities.LogLevel.Error);
                Utilities.sendMessenger("Workshop2Playlist server error, please try again later.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                sendRedemptionFailure();
                return false;
            }

            // Parse JSON
            JObject data = JObject.Parse(responseBody);

            // Extract Steam status
            string status = data["status"]?.ToString();

            if (status == "success")
            {
                JArray levels = data["levels"] as JArray;
                if (levels != null)
                {
                    string lastAuthor = "";
                    string lastTrack = "";
                    JObject lastLevel = null;
                    
                    // Per-reward limits, on everything the link points at (before duplicates
                    // are removed), so the answer doesn't depend on what's already in the playlist.
                    if (RequestLimits.Refuse(levels, allowPacks, maxAuthorTime, argsObj, out string refusal))
                    {
                        Utilities.Log($"{refusal}; refunding {workshopUrl}", Utilities.LogLevel.Info);
                        refusalMessenger(request, refusal + ".", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
                        sendRedemptionFailure();
                        return false;
                    }

                    //get a list of all the UID's in the playlist
                    var playlistUids = ZeepkistNetwork.CurrentLobby.Playlist
                        .Select(level => level.UID)
                        .ToHashSet(); // For faster lookups

                    // use the list of UID's to remove any duplicates from the incomming list
                    for (int i = levels.Count - 1; i >= 0; i--)
                    {
                        var levelObj = levels[i] as JObject;
                        if (levelObj != null && levelObj["UID"] != null)
                        {
                            string uid = (string)levelObj["UID"];

                            if (playlistUids.Contains(uid))
                            {
                                levels.RemoveAt(i);
                            }
                        }
                    }

                    if (levels.Count == 0)
                    {
                        refusalMessenger(request, "Track(s) already exist, no new ones added.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                        argsObj["reason"] = "duplicate";
                        sendRedemptionFailure();
                        return false;
                    }
                    
                    trimLevels(levels, maxTracks);

                    // Only take as many tracks as the user has slots left (the limit may have
                    // been reached by an earlier request while this one was waiting).
                    userSlots = remainingUserSlots(request.UserKey);
                    if (userSlots == 0)
                    {
                        refusalMessenger(request, $"{user} has reached the request limit ({Plugin.Instance.maxRequestsPerUser.Value}).", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
                        argsObj["reason"] = "limit";
                        sendRedemptionFailure();
                        return false;
                    }
                    // With "pack counts as one", any free slot takes the whole pack.
                    if (userSlots.HasValue && !Plugin.Instance.packCountsAsOne.Value)
                        trimLevels(levels, userSlots.Value);

                    // Don't start a download for a lobby the host has already left.
                    if (rejectIfLeftLobby())
                        return false;

                    if (Plugin.Instance.preDownloadEnabled.Value)
                    {
                        // Download each workshop item (one per pack) before its levels go into
                        // the playlist, so the game never has to download it on demand.
                        var levelsByItem = levels.OfType<JObject>()
                            .GroupBy(l => l["WorkshopID"]?.ToObject<ulong>() ?? 0)
                            .Where(g => g.Key != 0);
                        foreach (var group in levelsByItem)
                        {
                            var uids = group.Select(l => l["UID"]?.ToString() ?? "").Where(u => u != "").ToList();
                            if (!await WorkshopPreDownload.EnsureReady(group.Key, uids))
                            {
                                refusalMessenger(request, "Couldn't download the requested track, no tracks added.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                                sendRedemptionFailure();
                                return false;
                            }
                        }

                        // The playlist may have changed during the download (e.g. a playlist load):
                        // drop tracks that are now already in it and recheck the user's limit.
                        var nowInPlaylist = ZeepkistNetwork.CurrentLobby.Playlist.Select(l => l.UID).ToHashSet();
                        for (int i = levels.Count - 1; i >= 0; i--)
                            if (nowInPlaylist.Contains(levels[i]["UID"]?.ToString() ?? ""))
                                levels.RemoveAt(i);
                        if (levels.Count == 0)
                        {
                            refusalMessenger(request, "Track(s) already exist, no new ones added.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                            argsObj["reason"] = "duplicate";
                            sendRedemptionFailure();
                            return false;
                        }
                        userSlots = remainingUserSlots(request.UserKey);
                        if (userSlots == 0)
                        {
                            refusalMessenger(request, $"{user} has reached the request limit ({Plugin.Instance.maxRequestsPerUser.Value}).", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
                            argsObj["reason"] = "limit";
                            sendRedemptionFailure();
                            return false;
                        }
                        if (userSlots.HasValue && !Plugin.Instance.packCountsAsOne.Value)
                            trimLevels(levels, userSlots.Value);
                    }

                    if (rejectIfLeftLobby())
                        return false;

                    int requestGroup = ++lastRequestId;
                    foreach (JObject level in levels)
                    {
                        string uid = level["UID"]?.ToString() ?? "";
                        string author = level["Author"]?.ToString() ?? "";
                        string name = level["Name"]?.ToString() ?? "";
                        ulong workshopId = level["WorkshopID"]?.ToObject<ulong>() ?? 0;

                        // Call your function
                        PlaylistItem playlistItem = new PlaylistItem(uid, workshopId, name, author);
                        MultiplayerApi.AddLevelToPlaylist(playlistItem, false);
                        requestQueue.Add(new(name, uid, request.UserKey, requestGroup)
                        {
                            author = author,
                            workshopId = workshopId,
                            request = request
                        });
                        requestedUids.Add(uid);
                        // Requested again: this request replaces any saved copy of the track.
                        retireSavedRequest(uid);

                        Utilities.Log($"Added level {name} by {author} (UID={uid}, WorkshopID={workshopId})", Utilities.LogLevel.Info);
                        lastAuthor = author;
                        lastTrack = name;
                        lastLevel = level;
                    }
                    saveQueue();
                    
                    if(levels.Count > 1)
                        Utilities.sendMessenger("Added "+levels.Count+" tracks by "+lastAuthor+" to the playlist.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
                    else
                        Utilities.sendMessenger("Added "+lastTrack+" by "+lastAuthor+" to the playlist.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
                   
                    
                    asyncUpdateServerPlaylist().Forget("Update server playlist");
                    // Paused: a new request may now be next (in playlist order, or the game's
                    // shuffle pick); keep it waiting.
                    if (autoQueuePaused)
                        keepRequestsWaiting();
                    onRequestAdded();
                    if (request.ReportsBack)
                    {
                        argsObj["queueCount"] = requestQueue.Count;
                        argsObj["count"] = levels.Count;
                        argsObj["trackName"] = lastTrack;
                        argsObj["author"] = lastAuthor;
                        addLevelDetails(argsObj, lastLevel, levels.Count);
                        sendStatus(request, argsObj, true);
                    }
                    return true;
                }
            }
            else if (status == "error")
            {
                // The backend says why when it knows (no such level, not a link it understands,
                // a search that matched several tracks).
                string reason = data["reason"]?.ToString();
                if (reason == "notFound" || reason == "invalid" || reason == "ambiguous" || reason == "tooShort")
                    argsObj["reason"] = reason;
                if (reason == "ambiguous")
                {
                    argsObj["matches"] = data["matches"]?.ToString() ?? "";
                    argsObj["examples"] = data["examples"] is JArray examples
                        ? string.Join("; ", examples.Select(e => e.ToString()))
                        : "";
                }
                Utilities.Log("Server responded error: "+data["message"]+"\n URL: "+workshopUrl, Utilities.LogLevel.Error);
                // A refusal (not found, too short...) is answered in chat; a backend failure isn't, so show it.
                string serverMessage = data["message"]?.ToString() ?? "Server returned an error.";
                if (argsObj["reason"] != null)
                    refusalMessenger(request, serverMessage, Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                else
                    Utilities.sendMessenger(serverMessage, Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            }
            else
            {
                Utilities.Log("Unknown Error \n URL: "+workshopUrl, Utilities.LogLevel.Error);
                Utilities.sendMessenger("Error adding playlist item, please check the log.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            }
            
            sendRedemptionFailure();
            return false;
        }
        catch (HttpRequestException e)
        {
            Utilities.Log("Request error: "+e.Message+"\n URL: "+workshopUrl, Utilities.LogLevel.Error);
            Utilities.sendMessenger("Error adding playlist item, please check the log.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            sendRedemptionFailure();
            return false;
        }
        catch (Exception e)
        {
            Utilities.Log("Unexpected error: "+e.Message+"\n URL: "+workshopUrl, Utilities.LogLevel.Error);
            Utilities.sendMessenger("Error adding playlist item, please check the log.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            sendRedemptionFailure();
            return false;
        }
    }

    // Slots the user has left under the per-user limit, or null when unlimited / no user.
    // Only requests still in the playlist count, so played, skipped or removed tracks free a slot.
    private int lastRequestId;
    private int? remainingUserSlots(string user)
    {
        int limit = Plugin.Instance.maxRequestsPerUser.Value;
        if (limit <= 0 || string.IsNullOrEmpty(user))
            return null;
        var playlistUids = ZeepkistNetwork.CurrentLobby.Playlist.Select(l => l.UID).ToHashSet();
        var waitingTracks = requestQueue.Where(r => string.Equals(r.user, user, StringComparison.OrdinalIgnoreCase)
                                                    && playlistUids.Contains(r.uid));
        int waiting = Plugin.Instance.packCountsAsOne.Value
            ? waitingTracks.Select(r => r.requestId).Distinct().Count()
            : waitingTracks.Count();
        return Math.Max(0, limit - waiting);
    }

    public void nextRequestQueue()
    {
        if (requestQueue.Count == 0)
        {
            if (autoQueuePaused)
            {
                autoQueuePaused = false;
                Utilities.sendMessenger("Requests resumed; the request queue is empty.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
                return;
            }
            Utilities.sendMessenger("Requested tracks list is empty.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            return;
        }

        autoQueuePaused = false;
        RequestQueue request = requestQueue.First();
        var levelIndex = ZeepkistNetwork.CurrentLobby.Playlist.FindIndex(r => r.UID == request.uid);
        if (levelIndex == -1)
        {
            Utilities.sendMessenger("Next level not found in playlist, skipping.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
                
            requestQueue.RemoveAt(0);
            updateRequestQueueCount();
            if(requestQueue.Count > 0)
                nextRequestQueue();
            return;
        }

        if (ZeepkistNetwork.CurrentLobby.NextPlaylistIndex == levelIndex)
        {
            startAutoQueue();
            desiredNextUid = request.uid;
            Utilities.sendMessenger("Next requested track is already queued.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            return;
        }

        startAutoQueue();
        setNextLevel(levelIndex);
        Utilities.sendMessenger($"Requested track {request.name} queued next.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
    }

    // ---- Auto-queue: after one "next", keep queuing requests until the queue is empty ----

    private bool autoQueueActive;
    // The playlist track to resume at once requests are done (shuffle off), by UID with the index as fallback.
    private string resumeUid;
    private int resumeIndex = -1;
    // The level W2P wants played next this round (cleared when a level starts, or when the host
    // picks a different next level by hand, so W2P never overrides the host's choice).
    private string desiredNextUid;
    // Set by "pause": until next is pressed again, waiting requests are kept from playing at each level start.
    private bool autoQueuePaused;
    public bool requestsPaused => autoQueuePaused;

    // Turns auto-queue on (if enabled) and remembers where the normal playlist was going next.
    // Must be called before the next index is changed to the request.
    private void startAutoQueue()
    {
        if (autoQueueActive || !Plugin.Instance.autoQueueEnabled.Value)
            return;

        autoQueueActive = true;
        autoQueueWaiting = false;
        captureResumePoint();
    }

    // Remembers the playlist track to go back to once the requests are done (shuffle off).
    private void captureResumePoint()
    {
        resumeUid = null;
        resumeIndex = -1;

        var lobby = ZeepkistNetwork.CurrentLobby;
        if (lobby.PlaylistRandom || lobby.Playlist.Count == 0)
            return;

        // Prefer the level the game had queued next; walk forward past any request
        // (waiting or already played) and the current level.
        int count = lobby.Playlist.Count;
        int candidate = lobby.NextPlaylistIndex >= 0 && lobby.NextPlaylistIndex < count
            ? lobby.NextPlaylistIndex
            : (lobby.CurrentPlaylistIndex + 1) % count;
        for (int i = 0; i < count && (candidate == lobby.CurrentPlaylistIndex || !isNonRequestIndex(candidate)); i++)
            candidate = (candidate + 1) % count;
        if (candidate != lobby.CurrentPlaylistIndex && isNonRequestIndex(candidate))
        {
            resumeIndex = candidate;
            resumeUid = lobby.Playlist[candidate].UID;
            Utilities.Log($"Auto-queue started; will resume at {lobby.Playlist[candidate].Name} (index {candidate}).", Utilities.LogLevel.Info);
        }
    }

    private bool isNonRequestIndex(int index)
    {
        var playlist = ZeepkistNetwork.CurrentLobby.Playlist;
        return index >= 0 && index < playlist.Count && !requestedUids.Contains(playlist[index].UID)
            && requestQueue.All(r => r.uid != playlist[index].UID);
    }

    // Queues the first request as next; drops requests no longer in the playlist.
    private void autoQueueNext()
    {
        // Was waiting for requests ("stays on"): a new one came in, so remember where the playlist is.
        if (autoQueueWaiting && requestQueue.Count > 0)
        {
            autoQueueWaiting = false;
            captureResumePoint();
        }
        while (requestQueue.Count > 0)
        {
            RequestQueue request = requestQueue.First();
            int levelIndex = ZeepkistNetwork.CurrentLobby.Playlist.FindIndex(r => r.UID == request.uid);
            if (levelIndex >= 0)
            {
                setNextLevel(levelIndex);
                Utilities.sendMessenger($"Auto-queued requested track {request.name} next.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
                return;
            }
            Utilities.Log($"Auto-queue: {request.name} is no longer in the playlist, dropping it.", Utilities.LogLevel.Warning);
            requestQueue.RemoveAt(0);
            updateRequestQueueCount();
        }
        if (Plugin.Instance.autoQueueStayOn.Value)
            waitForRequests();
        else
            finishAutoQueue();
    }

    // "Stays on": the queue is empty, so resume the playlist but keep auto-queue on; the next
    // request that comes in is queued without pressing next.
    private bool autoQueueWaiting;
    // keepNext: leave the current next level alone (e.g. one the host picked) instead of resuming.
    private void waitForRequests(bool keepNext = false)
    {
        if (autoQueueWaiting)
            return;
        autoQueueWaiting = true;
        int index = takeResumeIndex();
        // Keep the next level as it is when asked, or when the host picked it this round.
        if (keepNext || hostPickedThisRound)
            index = -1;
        if (index >= 0)
            setNextLevel(index);
        string resume = index >= 0 ? $", resuming at {ZeepkistNetwork.CurrentLobby.Playlist[index].Name}" : "";
        Utilities.Log($"Requested tracks done; auto-queue waiting for new requests{resume}.", Utilities.LogLevel.Info);
    }

    // A request was just added: if auto-queue is waiting for one, queue it now, unless the host
    // already picked the next level this round (then it's queued when the next level starts).
    private void onRequestAdded()
    {
        if (!autoQueueActive || !autoQueueWaiting || autoQueuePaused || !Utilities.CanControlPlaylist())
            return;
        if (hostPickedThisRound)
        {
            Utilities.Log("New request; host picked the next level this round, so it's queued when the next level starts.", Utilities.LogLevel.Info);
            return;
        }
        autoQueueNext();
    }

    // The resume index (shuffle off), or -1; clears the saved resume point.
    private int takeResumeIndex()
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        int index = -1;
        if (!lobby.PlaylistRandom && lobby.Playlist.Count > 0)
        {
            index = resumeUid != null ? lobby.Playlist.FindIndex(l => l.UID == resumeUid) : -1;
            if (index < 0 && resumeIndex >= 0)
            {
                // The saved track is gone: search forward from its old position for a track that
                // isn't a waiting request; if there is none, leave the next level alone.
                int count = lobby.Playlist.Count;
                int start = Math.Min(resumeIndex, count - 1);
                for (int i = 0; i < count && index < 0; i++)
                    if (!isWaitingRequest((start + i) % count))
                        index = (start + i) % count;
            }
        }
        resumeUid = null;
        resumeIndex = -1;
        return index;
    }

    /// <summary>
    /// Pauses auto-queue without clearing the requests (e.g. the host steps away): the normal
    /// playlist resumes and requests wait until "next" is pressed again, which restarts the chain.
    /// </summary>
    // Pause: hold every request (waiting now or added later) until next is pressed, whether or not
    // auto-queue is running, so nothing requested plays while the host is away.
    public void pauseRequests()
    {
        if (autoQueuePaused)
        {
            Utilities.sendMessenger("Requests are already paused; use next to resume.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Warning);
            return;
        }
        Utilities.Log($"Requests paused by host with {requestQueue.Count} request(s) waiting.", Utilities.LogLevel.Info);
        if (autoQueueActive)
        {
            finishAutoQueue(paused: true);
            return;
        }
        autoQueuePaused = true;
        Utilities.sendMessenger($"Requests paused, {requestQueue.Count} request(s) waiting.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
        keepRequestsWaiting();
    }

    // While paused, at each level start: if the level coming up next is a waiting request,
    // line up one that isn't. With shuffle the game's pick isn't known yet, so pick one each round.
    private void keepRequestsWaiting()
    {
        // A level the host picked in the playlist menu still plays.
        if (requestQueue.Count == 0 || hostPickedThisRound)
            return;
        var lobby = ZeepkistNetwork.CurrentLobby;
        int count = lobby.Playlist.Count;
        if (count == 0)
            return;
        if (!lobby.PlaylistRandom && !isWaitingRequest(effectiveNextIndex()))
            return;
        int index = pausedNextIndex();
        if (index >= 0)
        {
            Utilities.Log($"Requests paused: lining up {lobby.Playlist[index].Name} so requests keep waiting.", Utilities.LogLevel.Info);
            setNextLevel(index);
        }
    }

    // The level the server will play next as far as W2P knows: W2P's own pending pick (which may
    // not be sent yet), else the lobby's next index, else the following level in playlist order.
    private int effectiveNextIndex()
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        int count = lobby.Playlist.Count;
        if (desiredNextUid != null)
        {
            int pending = lobby.Playlist.FindIndex(l => l.UID == desiredNextUid);
            if (pending >= 0)
                return pending;
        }
        if (lobby.NextPlaylistIndex >= 0 && lobby.NextPlaylistIndex < count)
            return lobby.NextPlaylistIndex;
        return (lobby.CurrentPlaylistIndex + 1) % count;
    }

    private bool isWaitingRequest(int index)
    {
        var playlist = ZeepkistNetwork.CurrentLobby.Playlist;
        return index >= 0 && index < playlist.Count && requestQueue.Any(r => r.uid == playlist[index].UID);
    }

    // While paused: the next level that isn't a waiting request. Shuffle off walks forward from the
    // current level (wrapping); shuffle on picks at random. Falls back to replaying the current level.
    private int pausedNextIndex()
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        int count = lobby.Playlist.Count;
        int current = lobby.CurrentPlaylistIndex;
        if (lobby.PlaylistRandom)
        {
            var candidates = Enumerable.Range(0, count).Where(i => i != current && !isWaitingRequest(i)).ToList();
            if (candidates.Count > 0)
                return candidates[UnityEngine.Random.Range(0, candidates.Count)];
        }
        else
        {
            for (int step = 1; step < count; step++)
            {
                int i = (current + step) % count;
                if (!isWaitingRequest(i))
                    return i;
            }
        }
        return current >= 0 && current < count ? current : -1;
    }

    // Requests are done (or auto-queue was paused): turn auto-queue off and, with shuffle off,
    // resume the normal playlist.
    private void finishAutoQueue(bool paused = false, bool keepNext = false)
    {
        if (!autoQueueActive)
            return;
        autoQueueActive = false;
        autoQueueWaiting = false;
        desiredNextUid = null;

        var lobby = ZeepkistNetwork.CurrentLobby;
        int index = takeResumeIndex();

        if (paused)
        {
            // Stay paused until next is pressed: requests wait, enforced at each level start.
            autoQueuePaused = true;
            if (index < 0 || isWaitingRequest(index))
                index = pausedNextIndex();
        }
        // Keep the next level as it is when asked, or when the host picked it this round.
        if (keepNext || hostPickedThisRound)
            index = -1;

        if (index >= 0)
            setNextLevel(index);
        string resume = index >= 0 ? $", resuming at {lobby.Playlist[index].Name}" : "";
        if (paused)
            Utilities.sendMessenger($"Requests paused, {requestQueue.Count} request(s) waiting{resume}.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
        else
            Utilities.Log($"Auto-queue finished{resume}.", Utilities.LogLevel.Info);
    }

    private void setNextLevel(int index)
    {
        // W2P is choosing the next level now, so it's no longer the host's pick.
        hostPickedThisRound = false;
        desiredNextUid = ZeepkistNetwork.CurrentLobby.Playlist[index].UID;
        ZeepkistNetwork.CurrentLobby.NextPlaylistIndex = index;
        sendDesiredNextLevel();
    }

    // The server rejects playlist changes that come too close together ("Tried to change playlist
    // again too fast"), which silently drops the change. Space W2P's next-level changes out from
    // the last playlist change; if one is waiting, the latest choice is what gets sent.
    // The server's limit is 3s; the extra half second covers lag between the client and the server.
    private const float PlaylistChangeGapSeconds = 3.5f;
    private static float lastPlaylistChangeTime = -100f;
    // Seconds since startup, readable from any thread (a playlist send may not be on the main one).
    private static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    internal static float clockNow => (float)clock.Elapsed.TotalSeconds;
    internal static float secondsSincePlaylistSent => clockNow - lastPlaylistChangeTime;

    /// <summary>Any playlist change sent to the server, by W2P or anything else (PlaylistSendPatch).</summary>
    internal static void notePlaylistSent()
    {
        lastPlaylistChangeTime = clockNow;
    }
    private bool nextLevelSendScheduled;

    // A playlist change was just sent. It carries the full current state, so any queued resync is no
    // longer needed; a change from anything but the resync itself also resets the retry count.
    internal static void markPlaylistChanged(bool fromResync = false)
    {
        lastPlaylistChangeTime = clockNow;
        resyncQueued = false;
        resyncToken++;
        if (!fromResync)
            resyncAttempts = 0;
    }

    // ---- "Too fast" watcher ----
    // The server drops a playlist change sent too soon after the previous one and only says so in
    // chat. We can't tell whose change it was, so queue one resend of the full current playlist
    // state; a newer change cancels it, and a rejected resend queues itself again (up to a cap).
    private const string TooFastText = "change playlist again too fast";
    private const int MaxResyncAttempts = 3;
    private static bool resyncQueued;
    private static int resyncToken;
    private static int resyncAttempts;

    internal static void onChatMessage(ZeepkistChatMessage message)
    {
        // Server messages have no player. Replayed chat history doesn't raise this event.
        if (message == null || message.Player != null || message.Message == null
            || message.Message.IndexOf(TooFastText, StringComparison.OrdinalIgnoreCase) < 0)
            return;
        MainThread.Run(() => queueResync(message.Message));
    }

    private static void queueResync(string serverMessage)
    {
        if (resyncQueued || !Utilities.CanControlPlaylist())
            return;
        if (resyncAttempts >= MaxResyncAttempts)
        {
            Utilities.Log($"Server rejected the playlist change {resyncAttempts} times in a row; giving up until the next change.", Utilities.LogLevel.Warning);
            return;
        }

        // "Please wait 1.60 seconds": wait that long plus a margin, but never less than the full gap:
        // a resend inside the window is rejected again and the server's wait grows.
        float wait = PlaylistChangeGapSeconds + 0.5f;
        var match = System.Text.RegularExpressions.Regex.Match(serverMessage, @"wait\s+([0-9]+(?:\.[0-9]+)?)");
        if (match.Success && float.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float seconds))
            wait = Math.Max(wait, seconds + 0.5f);

        resyncQueued = true;
        int token = ++resyncToken;
        Utilities.Log($"Server said playlist change was too fast; resending the playlist in {wait:0.0}s.", Utilities.LogLevel.Info);
        Task.Delay(TimeSpan.FromSeconds(wait)).ContinueWith(_ => MainThread.Run(() =>
        {
            if (!resyncQueued || token != resyncToken)
                return;
            resyncQueued = false;
            if (!Utilities.CanControlPlaylist())
                return;
            resyncAttempts++;
            MultiplayerApi.UpdateServerPlaylist();
            markPlaylistChanged(fromResync: true);
            Utilities.Log($"Resent the playlist to the server (attempt {resyncAttempts}).", Utilities.LogLevel.Info);
        }));
    }

    private void sendDesiredNextLevel()
    {
        float wait = lastPlaylistChangeTime + PlaylistChangeGapSeconds - clockNow;
        if (wait > 0f)
        {
            if (!nextLevelSendScheduled)
            {
                nextLevelSendScheduled = true;
                Task.Delay(TimeSpan.FromSeconds(wait)).ContinueWith(_ => MainThread.Run(() =>
                {
                    nextLevelSendScheduled = false;
                    sendDesiredNextLevel();
                }));
            }
            return;
        }
        if (desiredNextUid == null || !Utilities.CanControlPlaylist())
            return;
        int index = ZeepkistNetwork.CurrentLobby.Playlist.FindIndex(l => l.UID == desiredNextUid);
        if (index < 0)
            return;
        MultiplayerApi.SetNextLevelIndex(index);
        markPlaylistChanged();
    }

    // Used by ManualNextLevelPatch: the host accepted the playlist menu. If they picked a different
    // next level than the one W2P lined up, the host's choice wins: W2P drops its own for this round
    // (including a change still waiting to be sent) and picks up again when the next level starts.
    private bool relineAfterAccept;
    // The menu's own next level after that removal; if the host accepts a different one, they picked it.
    private string relineMenuNextUid;
    // The host accepted the playlist menu with their own next level this round.
    private bool hostPickedThisRound;

    // Counts the host accepting the playlist menu, so a restore can tell the host changed the playlist.
    private int hostPlaylistAccepts;

    internal void onHostAcceptedPlaylist()
    {
        hostPlaylistAccepts++;
        var lobby = ZeepkistNetwork.CurrentLobby;
        int next = lobby.NextPlaylistIndex;
        if (relineAfterAccept)
        {
            relineAfterAccept = false;
            string acceptedUid = next >= 0 && next < lobby.Playlist.Count ? lobby.Playlist[next].UID : null;
            if (relineMenuNextUid == null || acceptedUid == relineMenuNextUid)
            {
                if (autoQueueActive)
                    autoQueueNext();
                return;
            }
            // The host picked something else after the removal: their pick wins (handled below).
        }
        if (desiredNextUid == null)
        {
            // Nothing lined up by W2P: treat the accept as the host's pick for this round.
            hostPickedThisRound = true;
            return;
        }
        if (next >= 0 && next < lobby.Playlist.Count && lobby.Playlist[next].UID == desiredNextUid)
            return;
        hostPickedThisRound = true;
        string name = next >= 0 && next < lobby.Playlist.Count ? lobby.Playlist[next].Name : $"index {next}";
        Utilities.Log($"Host chose {name} as next; W2P won't change it this round.", Utilities.LogLevel.Info);
        desiredNextUid = null;
    }

    // True once the playlist went out; false if the host could no longer change it.
    public static async Task<bool> asyncUpdateServerPlaylist()
    {
        // Ensure only one call runs at a time
        await updatePlaylistQueue.WaitAsync();
        // A waiter is released on a thread-pool thread; UpdateServerPlaylist must run on the main thread.
        await MainThread.Switch();
        try
        {
            // Same spacing as next-level changes, or the server drops this one as "too fast".
            // Recheck after each wait: another change (e.g. the host accepting the menu) may have
            // gone out meanwhile and restarted the gap.
            float wait;
            while ((wait = lastPlaylistChangeTime + PlaylistChangeGapSeconds - clockNow) > 0f)
            {
                await Task.Delay(TimeSpan.FromSeconds(wait));
                await MainThread.Switch();
            }
            if (!Utilities.CanControlPlaylist())
                return false;
            MultiplayerApi.UpdateServerPlaylist();
            markPlaylistChanged();
            // The delay zeepkist has for playlist updates is around 3 seconds
            await Task.Delay(5000); 
            return true;
        }
        finally
        {
            updatePlaylistQueue.Release();
        }
    }

    public void levelLoaded()
    {
        // A new level started, so the level W2P wanted next has been used (or replaced).
        desiredNextUid = null;
        relineAfterAccept = false;
        hostPickedThisRound = false;
        restoreSavedQueueIfPending();

        if((requestQueue.Count == 0 && !autoQueueActive) || !Utilities.CanControlPlaylist() || LevelApi.CurrentLevel == null)
            return;

        //find the index of the level in the queue ( if it exists)
        var request = requestQueue.FindIndex(r => r.uid == LevelApi.CurrentLevel.UID);

        if (request >= 0)
        {
            Utilities.Log(requestQueue[request].name+" played removed from queue.", Utilities.LogLevel.Info);
            requestQueue.RemoveAt(request);
            updateRequestQueueCount();
        }

        // Keep the chain going: queue the next request, or resume the playlist when done.
        if (autoQueueActive)
            autoQueueNext();
        else if (autoQueuePaused)
            keepRequestsWaiting();
    }

    // ---- Playlist menu: loading a playlist / removing a level ----

    // Before a playlist is loaded: the levels of requests still waiting, to put back afterwards.
    internal List<OnlineZeeplevel> snapshotWaitingRequestLevels(List<OnlineZeeplevel> playlist)
    {
        if (!Plugin.Instance.keepRequestsOnPlaylistLoad.Value || !Utilities.CanControlPlaylist() || requestQueue.Count == 0 || playlist == null)
            return null;
        var waiting = requestQueue.Select(r => r.uid).ToHashSet();
        return playlist.Where(l => waiting.Contains(l.UID)).ToList();
    }

    // After a playlist is loaded: append the waiting requests the new playlist doesn't have,
    // in queue order. Returns how many were added.
    internal int restoreRequestLevels(List<OnlineZeeplevel> playlist, List<OnlineZeeplevel> saved)
    {
        if (saved == null || saved.Count == 0 || playlist == null)
            return 0;
        var present = playlist.Select(l => l.UID).ToHashSet();
        int added = 0;
        foreach (var request in requestQueue)
        {
            var level = saved.FirstOrDefault(l => l.UID == request.uid);
            if (level == null || present.Contains(level.UID))
                continue;
            level.played = false;
            playlist.Add(level);
            present.Add(level.UID);
            added++;
        }
        if (added > 0)
        {
            Utilities.Log($"Playlist changed; added {added} waiting requested track(s) to the new playlist.", Utilities.LogLevel.Info);
            Utilities.sendMessenger($"Kept {added} requested track(s) in the new playlist.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
        }
        return added;
    }

    // The host removed a level from the playlist menu: if it was a waiting request, drop it from the queue.
    internal void onHostRemovedLevel(string uid, string menuNextUid)
    {
        if (!Utilities.CanControlPlaylist())
            return;
        // The host removed the menu's replacement too: the menu's new choice is the replacement now.
        if (relineAfterAccept && uid == relineMenuNextUid)
            relineMenuNextUid = menuNextUid;
        int index = requestQueue.FindIndex(r => r.uid == uid);
        if (index < 0)
            return;
        RequestQueue request = requestQueue[index];
        requestQueue.RemoveAt(index);
        // Removed on purpose: a saved copy (a restore still checking its tracks) mustn't bring it back.
        retireSavedRequest(request.uid);
        updateRequestQueueCount();
        Utilities.Log($"{request.name} removed from the playlist; dropped from the request queue.", Utilities.LogLevel.Info);
        Utilities.sendMessenger($"Removed {request.name} from the request queue.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);

        // It was the request auto-queue had lined up next. The menu picks its own next level when a
        // track is removed, so once the host accepts the menu, line up the following request instead
        // (or finish auto-queue if none are left) rather than treating it as the host's choice.
        if (desiredNextUid == uid)
        {
            desiredNextUid = null;
            if (autoQueueActive)
            {
                relineAfterAccept = true;
                relineMenuNextUid = menuNextUid;
            }
        }
    }

    // The W2PHandleRedmptionStatus arguments for a request; filled in further as it's handled.
    // "id" is what the viewer asked for: the workshop id, or the zeepki.st level id ("idType" says which).
    private static JObject statusArgs(RequestInfo request, string workshopId, string levelHash = null)
    {
        return new JObject
        {
            ["v"] = 2,
            ["user"] = request.User,
            ["rewardId"] = request.RewardId,
            ["redemptionId"] = request.RedemptionId,
            ["source"] = request.Source,
            ["workshopId"] = workshopId,
            ["id"] = levelHash ?? workshopId,
            ["idType"] = levelHash != null ? "zeepkist" : "workshop"
        };
    }

    // Details of the added level from the backend, for the chat reply and custom triggers: the
    // workshop item it came from and, for a single track, its author time and upload date.
    private static void addLevelDetails(JObject argsObj, JObject level, int count)
    {
        if (level == null)
            return;
        if (argsObj["workshopId"] == null || argsObj["workshopId"].Type == JTokenType.Null)
            argsObj["workshopId"] = level["WorkshopID"]?.ToString();
        // A search found this level: report its zeepki.st id.
        if ((argsObj["id"] == null || argsObj["id"].Type == JTokenType.Null) && level["Hash"]?.Type == JTokenType.String)
            argsObj["id"] = (string)level["Hash"];
        if (count != 1)
            return;
        if (level["Hash"]?.Type == JTokenType.String)
            argsObj["levelHash"] = (string)level["Hash"];
        if (level["AuthorTime"]?.Type is JTokenType.Float or JTokenType.Integer)
            argsObj["authorTime"] = (double)level["AuthorTime"];
        // A date token, so it reaches Streamer.bot in ISO 8601 whatever the PC's culture.
        if (level["CreatedAt"] is JValue { Type: not JTokenType.Null } created)
            argsObj["createdAt"] = created;
    }

    // A refused request: Streamer.bot already tells the viewer why in chat, where the streamer sees it
    // too, so the on-screen message is only for requests nothing answers (e.g. from older setups).
    // On-screen messages queue up, so skipping these keeps the important ones (like "Added") on time.
    private static void refusalMessenger(RequestInfo request, string message, float duration, Utilities.LogLevel type)
    {
        if (!request.ReportsBack)
            Utilities.sendMessenger(message, duration, type);
    }

    private static void sendStatus(RequestInfo request, JObject argsObj, bool added, string reason = null)
    {
#if DEBUG
        if (!added)
            debugLastRefusal = reason ?? argsObj["reason"]?.ToString();
#endif
        if (!added && !request.ReportsBack)
            return;
        argsObj["status"] = added;
        if (reason != null)
            argsObj["reason"] = reason;
        argsObj["chatReply"] = ChatReplies.For(argsObj);
        ToolLink.RunAction("W2PHandleRedmptionStatus", argsObj);
    }

    /// <summary>
    /// Tells Streamer.bot (protocol v2) that a request arrived, before it's handled. Streamer.bot
    /// refunds a redeem that isn't acknowledged in time, as the game isn't there to handle it.
    /// </summary>
    public static void acknowledge(RequestInfo request)
    {
        if (request.Version < 2 || !request.ReportsBack)
            return;
        var argsObj = statusArgs(request, null);
        argsObj["ack"] = true;
        ToolLink.RunAction("W2PHandleRedmptionStatus", argsObj);
    }

    /// <summary>
    /// Refuses a request that arrived while the mod can't take it (turned off, or not hosting),
    /// so Streamer.bot can refund it instead of leaving it waiting.
    /// </summary>
    public static void refuseUnavailable(RequestInfo request)
    {
        Utilities.Log($"Not hosting or turned off; refusing the request from {request.User}", Utilities.LogLevel.Info);
        sendStatus(request, statusArgs(request, null), false, "offline");
    }

#if DEBUG
    // Read-only views for the in-game self-test (Debug builds only).
    internal IReadOnlyList<RequestQueue> debugRequests => requestQueue;
    internal bool debugBusy => processingWorkshopRequests || pendingWorkshopRequests.Count > 0;
    internal bool debugPaused => autoQueuePaused;
    internal bool debugAutoQueueActive => autoQueueActive;
    internal string debugDesiredNextUid => desiredNextUid;
    // The reason the last request was refused, whether or not it was reported to Streamer.bot.
    internal static string debugLastRefusal;
#endif

    public void updateRequestQueueCount()
    {
        var argsObj = new JObject
        {
            ["queueCount"] = requestQueue.Count
        };
        // Every change to the queue ends up here, so this is where it's saved.
        saveQueue();

        ToolLink.RunAction("UpdateTrackQueueCount", argsObj);
    }
    
    public void resetRequestQueue()
    {
        // Cancel a next-level change still waiting for the send gap.
        desiredNextUid = null;
        // End auto-queue before clearing, so its resume fallback still knows which tracks were
        // requests (its resume pick is set after the cancel above, so it still goes out).
        finishAutoQueue();
        requestQueue.Clear();
        requestedUids.Clear();
        discardPendingRestore();
        autoQueuePaused = false;
        updateRequestQueueCount();
        Utilities.sendMessenger("Request queue reset.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
    }
    
    private bool skipNextCooldown;
    public async Task skipNextRequestQueue()
    {
        if (requestQueue.Count == 0)
        {
            Utilities.sendMessenger("Requested tracks list is empty.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Error);
            return;
        }
        if (skipNextCooldown)
            return;
        
        skipNextCooldown = true;
        try
        {
            RequestQueue request = requestQueue.First();
            var lobby = ZeepkistNetwork.CurrentLobby;
            var levelIndex = lobby.Playlist.FindIndex(r => r.UID == request.uid);

            // The level may already have been removed from the playlist by hand;
            // in that case only drop it from the request queue.
            if (levelIndex >= 0)
            {
                lobby.Playlist.RemoveAt(levelIndex);
                int playlistCount = lobby.Playlist.Count;

                if (levelIndex < lobby.CurrentPlaylistIndex)
                    --lobby.CurrentPlaylistIndex;
                if (levelIndex == lobby.CurrentPlaylistIndex)
                    lobby.CurrentPlaylistIndex = 0;
                if (lobby.CurrentPlaylistIndex >= playlistCount)
                    lobby.CurrentPlaylistIndex = 0;

                // Keep the queued-next pointer on the same level after the removal.
                if (levelIndex < lobby.NextPlaylistIndex)
                    --lobby.NextPlaylistIndex;
                if (lobby.NextPlaylistIndex >= playlistCount)
                    lobby.NextPlaylistIndex = 0;

                asyncUpdateServerPlaylist().Forget("Update server playlist");
            }

            requestQueue.RemoveAt(0);
            // Skipped on purpose: a saved copy (a restore still checking its tracks) mustn't bring it back.
            retireSavedRequest(request.uid);
            updateRequestQueueCount();
            Utilities.sendMessenger($"Skipped {request.name}.", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);

            // Only move the chain on if the skipped request was the one W2P had lined up next;
            // otherwise the next level (e.g. one the host picked) stays as it is.
            bool wasLinedUp = desiredNextUid == request.uid;
            if (wasLinedUp)
                desiredNextUid = null;
            if (autoQueueActive && wasLinedUp)
                autoQueueNext();
            else if (autoQueueActive && requestQueue.Count == 0)
            {
                // The last request is gone but something else is next (e.g. the host's pick):
                // end the chain (or wait, if it stays on) without changing that next level.
                if (Plugin.Instance.autoQueueStayOn.Value)
                    waitForRequests(keepNext: true);
                else
                    finishAutoQueue(keepNext: true);
            }

            await Task.Delay(2000);
        }
        finally
        {
            skipNextCooldown = false;
        }
    }
    
    private bool toggleShuffleCooldown;
    public async Task toggleShuffle()
    {
        if (toggleShuffleCooldown)
            return;
        
        toggleShuffleCooldown = true;
        
        ZeepkistNetwork.CurrentLobby.PlaylistRandom = !ZeepkistNetwork.CurrentLobby.PlaylistRandom;
        asyncUpdateServerPlaylist().Forget("Update server playlist");
        if(ZeepkistNetwork.CurrentLobby.PlaylistRandom)
            Utilities.sendMessenger("Enabled Playlist Shuffle", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
        else
            Utilities.sendMessenger("Disabled Playlist Shuffle", Plugin.Instance.messengerDuration.Value, Utilities.LogLevel.Info);
        
        await Task.Delay(2000);
        toggleShuffleCooldown = false;
        
    }
    
}