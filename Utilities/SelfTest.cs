#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using ZeepkistClient;
using ZeepkistNetworking;
using ZeepSDK.Multiplayer;

namespace Workshop2Playlist;

// In-game self-test (Debug builds only): runs scripted scenarios against the real hosted lobby
// and logs "[SELFTEST] PASS/FAIL" lines to Player.log. Changes the playlist, the request queue
// and some settings (restored at the end), so only run it in a test lobby whose playlist doesn't
// already hold the test tracks.
internal static class SelfTest
{
    // Kilandor's own workshop items: three single tracks and one pack of 9.
    private const string SingleUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3482235814";
    private const string Single2Url = "https://steamcommunity.com/sharedfiles/filedetails/?id=3726718273";
    private const string Single3Url = "https://steamcommunity.com/sharedfiles/filedetails/?id=3726718524";
    private const string PackUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3408894557";
    // zeepki.st links: Black Hole Sun (uploaded as SingleUrl and inside a 39-track pack; the single
    // upload should be picked) and Test_Level1 (one track of PackUrl).
    private const string LevelSingleUrl = "https://zeepki.st/level/D214F3338CD848BC58678EBE7E99AD6C";
    private const string LevelPackTrackUrl = "https://zeepki.st/level/CE560AE5E7FE499458EEF4605B2D3A83";
    // zeepki.st workshop links to the same items as SingleUrl and PackUrl.
    private const string ZeepkistSingleUrl = "https://zeepki.st/workshop/3482235814";
    private const string ZeepkistPackUrl = "https://zeepki.st/workshop/3408894557";
    // Searches: one match (Black Hole Sun), several (100 and 200 Follower - Collab), none.
    private const string SearchOne = "black hole sun";
    private const string SearchSeveral = "collab by kilandor";
    private const string SearchNone = "zzqq w2p selftest no such track";
    // Author-time cap for the pack test, in seconds: some of the pack's tracks are under it, some over.
    private const double PackTimeCap = 4;
    private const string ApiUrlBase = "https://zeepkist.kilandor.com/workshop2playlist/index.php?workshopUrl=";
    private const string TestUser = "w2p_selftest";
    private const int PackCap = 3;
    // Stay clear of the server's 3s "too fast" playlist-change gap (W2P keeps 3.5s) between steps.
    private const int StepGapMs = 4000;
    // Longer than the pre-download's own 2 minute timeout plus the backend lookup.
    private const int RequestTimeoutSeconds = 180;

    private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    private static bool running;
    private static int passed, failed, skipped;
    private static string lobbyId;

    // Stops the run: the host left the test lobby, lost control of it, or a request hung.
    private class AbortTest : Exception
    {
        public AbortTest(string message) : base(message) { }
    }

    public static async Task Run()
    {
        if (running)
        {
            Utilities.SendLocalChatMessage("Self-test is already running.");
            return;
        }
        running = true;
        passed = failed = skipped = 0;
        lobbyId = ZeepkistNetwork.CurrentLobby?.ID;

        var plugin = Plugin.Instance;
        var core = Plugin.Core;
        // Settings the tests change, saved just before and restored at the end.
        bool autoQueue = false, stayOn = false, packAsOne = false, search = false, allowPacks = false;
        int limit = 0, packLimit = 0, maxAuthorTime = 0;

        Log("Starting.");
        bool overridden = false;
        try
        {
            // A request still being processed could land in the middle of the test.
            EnsureIdle();
            // Debug only: start from a clean slate every time. Waiting and saved requests are thrown
            // away and the playlist is replaced by just Level A-01, so none of the test tracks are
            // on it and duplicate filtering can't decide the results.
            var single1 = await FixtureUids(SingleUrl);
            var pack = await FixtureUids(PackUrl);
            await ResetToStartPlaylist();

            EnsureIdle();
            autoQueue = plugin.autoQueueEnabled.Value;
            stayOn = plugin.autoQueueStayOn.Value;
            limit = plugin.maxRequestsPerUser.Value;
            packAsOne = plugin.packCountsAsOne.Value;
            packLimit = plugin.maxPackLimit.Value;
            search = plugin.searchRequestsEnabled.Value;
            allowPacks = plugin.allowPacks.Value;
            maxAuthorTime = plugin.maxAuthorTimeSec.Value;
            overridden = true;
            plugin.searchRequestsEnabled.Value = true;
            plugin.allowPacks.Value = true;
            plugin.maxAuthorTimeSec.Value = 0;
            plugin.autoQueueEnabled.Value = true;
            plugin.autoQueueStayOn.Value = false;
            plugin.maxRequestsPerUser.Value = 0;
            plugin.packCountsAsOne.Value = false;
            plugin.maxPackLimit.Value = PackCap;
            await OnMain(core.resetRequestQueue);
            await Gap();

            // New-feature checks first. Each one skips its tracks again, which takes them off the
            // playlist, so the steps after them still start from a playlist without the test tracks.
            await TestRequestsWindow();
            await TestPersistentQueue();
            await TestLinksSearchAndLimits(single1, pack);

            // 1. Add a request
            await AddRequest(SingleUrl);
            int added = core.debugRequests.Count;
            Check("add: request queued", added > 0, $"queue={added}");
            Check("add: tracks are in the playlist",
                core.debugRequests.All(r => Playlist.Any(l => l.UID == r.uid)));
            if (added == 0)
            {
                Log("Nothing was added; stopping (check the URL and the backend).");
                return;
            }

            // 2. Duplicate is rejected
            await AddRequest(SingleUrl);
            Check("duplicate: not added again", core.debugRequests.Count == added, $"queue={core.debugRequests.Count}");

            // 3. Next lines up the first request
            await OnMain(core.nextRequestQueue);
            string first = core.debugRequests[0].uid;
            Check("next: first request lined up", core.debugDesiredNextUid == first);
            Check("next: lobby next index is the request", NextUid() == first, $"next={NextUid()}");
            Check("next: auto-queue active", core.debugAutoQueueActive);
            await Gap();

            // 4. Pause keeps requests waiting
            await OnMain(core.pauseRequests);
            Check("pause: paused", core.debugPaused);
            Check("pause: auto-queue off", !core.debugAutoQueueActive);
            if (Playlist.Count > core.debugRequests.Count)
            {
                string next = NextUid();
                Check("pause: an ordinary track is next",
                    next != null && core.debugRequests.All(r => r.uid != next), $"next={next ?? "none"}");
            }
            else
                Skip("pause: an ordinary track is next", "playlist has only requests");
            await Gap();

            // 5. Next resumes
            await OnMain(core.nextRequestQueue);
            Check("resume: not paused", !core.debugPaused);
            Check("resume: request lined up again", NextUid() == core.debugRequests[0].uid, $"next={NextUid()}");
            await Gap();

            // 6. Skip removes the request from queue and playlist
            int before = core.debugRequests.Count;
            string skippedUid = core.debugRequests[0].uid;
            EnsureLobby();
            await core.skipNextRequestQueue();
            Check("skip: queue shrank", core.debugRequests.Count == before - 1, $"queue={core.debugRequests.Count}");
            Check("skip: track removed from playlist", Playlist.All(l => l.UID != skippedUid));
            await Gap();

            // 7a. Reset while auto-queue is running ends it and clears the queue
            await AddRequest(Single2Url);
            await OnMain(core.nextRequestQueue);
            Check("reset (auto-queue): set up", core.debugRequests.Count > 0 && core.debugAutoQueueActive,
                $"queue={core.debugRequests.Count}, autoQueue={core.debugAutoQueueActive}");
            await Gap();
            await OnMain(core.resetRequestQueue);
            Check("reset (auto-queue): queue empty", core.debugRequests.Count == 0, $"queue={core.debugRequests.Count}");
            Check("reset (auto-queue): auto-queue off", !core.debugAutoQueueActive);
            await Gap();

            // 7b. Reset while paused with a request waiting clears both
            await AddRequest(SingleUrl); // removed from the playlist by the skip, so fresh again
            await OnMain(core.pauseRequests);
            Check("reset (paused): set up", core.debugRequests.Count > 0 && core.debugPaused,
                $"queue={core.debugRequests.Count}, paused={core.debugPaused}");
            await Gap();
            await OnMain(core.resetRequestQueue);
            Check("reset (paused): queue empty", core.debugRequests.Count == 0, $"queue={core.debugRequests.Count}");
            Check("reset (paused): not paused", !core.debugPaused);
            await Gap();

            // 8. A pack is trimmed to exactly the pack limit, as one request
            await AddRequest(PackUrl);
            int packTracks = core.debugRequests.Count;
            Check($"pack: trimmed to the limit of {PackCap}", packTracks == Math.Min(PackCap, pack.Count),
                $"queue={packTracks}, pack={pack.Count}");
            Check("pack: tracks share one request id", core.debugRequests.Select(r => r.requestId).Distinct().Count() == 1);
            await OnMain(core.resetRequestQueue);
            await Gap();

            // 9. Per-user limit: one request allowed, the second refused because of the limit
            plugin.maxRequestsPerUser.Value = 1;
            plugin.packCountsAsOne.Value = true;
            await AddRequest(Single3Url);
            int afterFirst = core.debugRequests.Count;
            Check("limit: first request accepted", afterFirst > 0, $"queue={afterFirst}");
            await Gap();
            // The pack still has tracks that aren't on the playlist, so duplicate filtering alone
            // can't refuse it: if nothing is added, the limit did it.
            var freshPackTracks = pack.Where(uid => Playlist.All(l => l.UID != uid)).ToList();
            if (freshPackTracks.Count == 0)
                Skip("limit: second request refused by the limit", "no pack tracks left that aren't on the playlist");
            else
            {
                await AddRequest(PackUrl);
                Check("limit: second request refused by the limit",
                    core.debugRequests.Count == afterFirst && freshPackTracks.All(uid => Playlist.All(l => l.UID != uid)),
                    $"queue={core.debugRequests.Count}");
            }
            await Gap();

            // Restore after a restart: the waiting requests are saved, the game "restarts", the
            // first one's track is taken off the playlist, and /w2p restore brings them all back.
            await RestoreScenario();
            await OnMain(core.resetRequestQueue);
            await Gap();
        }
        catch (AbortTest e)
        {
            failed++;
            Log("Stopped: " + e.Message, Utilities.LogLevel.Error);
        }
        catch (Exception e)
        {
            failed++;
            Log("FAIL exception: " + e, Utilities.LogLevel.Error);
        }
        finally
        {
            // Don't hand the settings back or allow another run while a test request is still
            // being processed.
            var drainUntil = DateTime.UtcNow.AddMinutes(5);
            if (core.debugBusy)
                Log("Waiting for a test request to finish before restoring settings.", Utilities.LogLevel.Warning);
            while (core.debugBusy && DateTime.UtcNow < drainUntil)
                await Task.Delay(500);
            await MainThread.Switch();

            // Only put back settings the test changed, so a stop before that keeps any change
            // the host made meanwhile.
            if (overridden)
            {
                plugin.autoQueueEnabled.Value = autoQueue;
                plugin.autoQueueStayOn.Value = stayOn;
                plugin.maxRequestsPerUser.Value = limit;
                plugin.packCountsAsOne.Value = packAsOne;
                plugin.maxPackLimit.Value = packLimit;
                plugin.searchRequestsEnabled.Value = search;
                plugin.allowPacks.Value = allowPacks;
                plugin.maxAuthorTimeSec.Value = maxAuthorTime;
            }
            running = false;
            string summary = $"Done: {passed} passed, {failed} failed, {skipped} skipped. The test tracks stay on the playlist until the next run clears it.";
            Log(summary, failed > 0 ? Utilities.LogLevel.Error : Utilities.LogLevel.Info);
            Utilities.SendLocalChatMessage("W2P self-test " + summary);
        }
    }

    // ---- Requests window (what it shows; drawing itself needs a person to look) ----
    private static async Task TestRequestsWindow()
    {
        var core = Plugin.Core;
        await AddRequest(SingleUrl);
        if (core.debugRequests.Count != 1)
        {
            Check("window: set up", false, $"queue={core.debugRequests.Count}");
            await ClearRequests();
            return;
        }
        var request = core.debugRequests[0];
        string title = UI.RequestsWindow.TitleText(core.debugRequests.Count);
        Check("window: title shows the count", title == "Track Requests - 1", title);
        string line = UI.RequestsWindow.LineText(request);
        Check("window: list line shows the track", line == request.name, line);
        await OnMain(core.pauseRequests);
        Check("window: paused", core.debugPaused);
        await Gap();
        await ClearRequests();
        // Next with an empty queue only lifts the pause.
        await OnMain(core.nextRequestQueue);
        Check("window: set back to not paused", !core.debugPaused);
        await Gap();
    }

    // ---- Persistent queue: saved on every change, and a saved request is restored ----
    private static async Task TestPersistentQueue()
    {
        var core = Plugin.Core;
        if (core.debugRestorePending)
        {
            Skip("persistent queue", "requests saved from the last session are still waiting to be restored");
            return;
        }
        await AddRequest(SingleUrl);
        if (core.debugRequests.Count != 1)
        {
            Check("persist: set up", false, $"queue={core.debugRequests.Count}");
            await ClearRequests();
            return;
        }
        string uid = core.debugRequests[0].uid;
        var saved = W2PCore.debugReadSavedQueue()?.requests?.Where(r => r.uid == uid).ToList() ?? new List<SavedRequest>();
        Check("persist: request saved to disk", saved.Count == 1 && saved[0].request?.User == TestUser,
            W2PCore.debugQueueFileName);

        // Take it off the playlist and the queue, as if the game was closed and the playlist changed.
        await ClearRequests();
        int left = W2PCore.debugReadSavedQueue()?.requests?.Count ?? 0;
        Check("persist: saved queue follows the queue", left == 0, $"saved={left}");
        if (saved.Count != 1)
            return;

        await OnMain(() => core.debugRestore(saved));
        await WaitIdle("restoring the saved queue");
        Check("persist: restored into the queue", core.debugRequests.Any(r => r.uid == uid), $"queue={core.debugRequests.Count}");
        Check("persist: restored track added to the playlist again", Playlist.Any(l => l.UID == uid));
        Check("persist: restored request keeps the requester",
            core.debugRequests.FirstOrDefault(r => r.uid == uid)?.request?.User == TestUser);
        await ClearRequests();
    }

    // ---- zeepki.st links, search by name, per-reward limits (need the new backend) ----
    private static async Task TestLinksSearchAndLimits(List<string> single1, List<string> pack)
    {
        var core = Plugin.Core;
        var plugin = Plugin.Instance;
        JObject packData = await Fixture(PackUrl);
        if (!await BackendKnows(LevelSingleUrl))
        {
            Skip("zeepki.st links, search and limits", "the backend doesn't resolve zeepki.st links yet; upload the new index.php");
            return;
        }

        // zeepki.st link to a level that is both a single and in a pack: the single upload's track.
        await AddRequest(LevelSingleUrl);
        Check("zeepki.st: one track added", core.debugRequests.Count == 1, $"queue={core.debugRequests.Count}");
        Check("zeepki.st: the single upload's track", core.debugRequests.Count == 1 && single1.Contains(core.debugRequests[0].uid),
            core.debugRequests.FirstOrDefault()?.uid);
        await ClearRequests();

        // zeepki.st link to one track of a pack: only that track, not the pack.
        await AddRequest(LevelPackTrackUrl);
        Check("zeepki.st pack track: only that track", core.debugRequests.Count == 1 && pack.Contains(core.debugRequests[0].uid),
            $"queue={core.debugRequests.Count}");
        await ClearRequests();

        // zeepki.st workshop links: the same item as the Steam link, with the same pack rules.
        await AddRequest(ZeepkistSingleUrl);
        Check("zeepki.st workshop, single: its track added", core.debugRequests.Count == 1 && single1.Contains(core.debugRequests[0].uid),
            $"queue={core.debugRequests.Count}");
        await ClearRequests();
        await AddRequest(ZeepkistPackUrl);
        Check($"zeepki.st workshop, pack: trimmed to the limit of {PackCap}",
            core.debugRequests.Count == Math.Min(PackCap, pack.Count) && core.debugRequests.All(r => pack.Contains(r.uid)),
            $"queue={core.debugRequests.Count}, pack={pack.Count}");
        await ClearRequests();
        await AddRequest(ZeepkistPackUrl, r => r.AllowPacks = false);
        Check("zeepki.st workshop, pack: refused with allowPacks off", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "packNotAllowed",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        await ClearRequests();

        // More than one link in a request is refused, whichever kinds they are. The same item twice is one.
        foreach (string links in new[] { SingleUrl + " " + Single2Url, ZeepkistPackUrl + " " + LevelSingleUrl, SingleUrl + " " + ZeepkistPackUrl })
        {
            await AddRequest(links);
            Check("several links: refused", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "multipleLinks",
                $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
            await ClearRequests();
        }
        await AddRequest(SingleUrl + " " + ZeepkistSingleUrl);
        Check("several links: the same item twice is accepted", core.debugRequests.Count == 1 && single1.Contains(core.debugRequests[0].uid),
            $"queue={core.debugRequests.Count}");
        await ClearRequests();

        // Search
        await AddRequest(SearchOne);
        Check("search: one match added", core.debugRequests.Count == 1 && single1.Contains(core.debugRequests[0].uid),
            $"queue={core.debugRequests.Count}, refused={W2PCore.debugLastRefusal ?? "no"}");
        await ClearRequests();
        await AddRequest(SearchSeveral);
        Check("search: several matches refused as ambiguous", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "ambiguous",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        await ClearRequests();
        await AddRequest(SearchNone);
        Check("search: no match refused as notFound", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "notFound",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        plugin.searchRequestsEnabled.Value = false;
        await AddRequest(SearchOne);
        Check("search off: text refused as link-only", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "linkOnly",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        plugin.searchRequestsEnabled.Value = true;
        await ClearRequests();

        // Per-reward limits, as Streamer.bot sends them in "options"
        await AddRequest(PackUrl, r => r.AllowPacks = false);
        Check("allowPacks off: pack refused", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "packNotAllowed",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        await ClearRequests();
        await AddRequest(LevelSingleUrl, r => r.MaxAuthorTimeSec = 30);
        Check("max author time: a 0:55 track refused as tooLong", core.debugRequests.Count == 0 && W2PCore.debugLastRefusal == "tooLong",
            $"queue={core.debugRequests.Count}, reason={W2PCore.debugLastRefusal}");
        await ClearRequests();

        // A pack with an author-time cap and a reward's own track limit: only short tracks, at most 2.
        var times = new Dictionary<string, double?>();
        foreach (var level in (packData?["levels"] as JArray ?? new JArray()).OfType<JObject>())
        {
            string uid = level["UID"]?.ToString() ?? "";
            JToken time = level["AuthorTime"];
            times[uid] = time != null && (time.Type is JTokenType.Float or JTokenType.Integer) ? (double)time : null;
        }
        int eligible = times.Values.Count(t => t == null || t <= PackTimeCap);
        if (eligible == 0 || eligible == times.Count)
            Skip("max author time / maxTracks on a pack", $"needs a pack with tracks on both sides of {PackTimeCap}s");
        else
        {
            await AddRequest(PackUrl, r =>
            {
                r.MaxAuthorTimeSec = PackTimeCap;
                r.MaxTracks = 2;
            });
            var uids = core.debugRequests.Select(r => r.uid).ToList();
            Check("max author time: pack keeps only tracks under the cap",
                uids.Count > 0 && uids.All(u => times.TryGetValue(u, out double? t) && (t == null || t <= PackTimeCap)),
                $"queue={uids.Count}");
            Check("maxTracks: pack trimmed to the reward's 2", uids.Count == Math.Min(2, eligible), $"queue={uids.Count}");
            await ClearRequests();
        }
    }

    // Skips every waiting request, which also takes its track off the playlist.
    private static async Task ClearRequests()
    {
        var core = Plugin.Core;
        for (int i = 0; core.debugRequests.Count > 0 && i < 20; i++)
        {
            await MainThread.Switch();
            EnsureLobby();
            await core.skipNextRequestQueue();
        }
        await Gap();
    }

    // The backend answers this link with levels (false: it's an older backend, or it's down).
    private static async Task<bool> BackendKnows(string url)
    {
        try
        {
            return (string)(await Fixture(url))?["status"] == "success";
        }
        catch (Exception e)
        {
            Log("Backend check failed: " + e.Message, Utilities.LogLevel.Warning);
            return false;
        }
    }

    private static async Task<JObject> Fixture(string url)
    {
        var response = await http.GetAsync(ApiUrlBase + Uri.EscapeDataString(url));
        string body = await response.Content.ReadAsStringAsync();
        await MainThread.Switch();
        return JObject.Parse(body);
    }

    private static async Task WaitIdle(string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(RequestTimeoutSeconds);
        do
        {
            await Task.Delay(250);
            await MainThread.Switch();
        } while ((Plugin.Core.debugRestoreRunning || Plugin.Core.debugBusy) && DateTime.UtcNow < deadline);
        if (Plugin.Core.debugRestoreRunning || Plugin.Core.debugBusy)
            throw new AbortTest($"still {what} after {RequestTimeoutSeconds}s");
        EnsureLobby();
    }

    private static List<OnlineZeeplevel> Playlist => ZeepkistNetwork.CurrentLobby.Playlist;

    // The one track the playlist is cut down to before the test (a built-in adventure level).
    private const string StartLevelUid = "ea1";
    private const string StartLevelName = "Level A-01";
    private const string StartLevelAuthor = "Yannic";

    // Resets the request queue (and the saved requests) and replaces the playlist with just the
    // start level. The send waits out the gap since the last playlist change like any other.
    private static async Task ResetToStartPlaylist()
    {
        await OnMain(Plugin.Core.resetRequestQueue);
        EnsureLobby();
        var lobby = ZeepkistNetwork.CurrentLobby;
        lobby.Playlist.Clear();
        MultiplayerApi.AddLevelToPlaylist(new PlaylistItem(StartLevelUid, 0, StartLevelName, StartLevelAuthor), false);
        lobby.CurrentPlaylistIndex = 0;
        lobby.NextPlaylistIndex = 0;
        if (!await W2PCore.asyncUpdateServerPlaylist())
            throw new AbortTest("couldn't send the cleared playlist");
        await MainThread.Switch();
        EnsureLobby();
        Log($"Playlist cleared to {StartLevelName}.");
    }

    private static async Task RestoreScenario()
    {
        var core = Plugin.Core;
        await MainThread.Switch();
        EnsureLobby();
        if (core.debugRequests.Count == 0)
        {
            Skip("restore: requests come back", "no requests waiting to save");
            return;
        }
        var before = core.debugRequests.Select(r => r.uid).ToList();
        string removedUid = before[0];
        core.debugSimulateRestart();
        Check("restore: restart leaves the queue empty and the requests saved",
            core.debugRequests.Count == 0 && core.debugHasSavedRequests, $"queue={core.debugRequests.Count}");

        // Take the first request's track off the playlist, as a playlist change between sessions would.
        var lobby = ZeepkistNetwork.CurrentLobby;
        int index = lobby.Playlist.FindIndex(l => l.UID == removedUid);
        if (index >= 0)
        {
            lobby.Playlist.RemoveAt(index);
            int count = lobby.Playlist.Count;
            if (index < lobby.CurrentPlaylistIndex)
                lobby.CurrentPlaylistIndex--;
            if (index < lobby.NextPlaylistIndex)
                lobby.NextPlaylistIndex--;
            if (lobby.CurrentPlaylistIndex >= count)
                lobby.CurrentPlaylistIndex = 0;
            if (lobby.NextPlaylistIndex >= count)
                lobby.NextPlaylistIndex = 0;
            await W2PCore.asyncUpdateServerPlaylist();
            await MainThread.Switch();
            EnsureLobby();
        }
        Check("restore: track removed from the playlist", Playlist.All(l => l.UID != removedUid));

        core.restoreSavedQueueNow();
        var deadline = DateTime.UtcNow.AddSeconds(RequestTimeoutSeconds);
        do
        {
            await Task.Delay(250);
            await MainThread.Switch();
        } while ((core.debugRestoreRunning || core.debugBusy) && DateTime.UtcNow < deadline);
        if (core.debugRestoreRunning || core.debugBusy)
            throw new AbortTest($"restore still running after {RequestTimeoutSeconds}s");
        EnsureLobby();

        var after = core.debugRequests.Select(r => r.uid).ToList();
        Check("restore: requests back in the same order", after.SequenceEqual(before),
            $"before={before.Count}, after={after.Count}");
        Check("restore: removed track added to the playlist again", Playlist.Any(l => l.UID == removedUid));
        Check("restore: nothing left to restore", !core.debugHasSavedRequests);
        await Gap();
    }

    private static string NextUid()
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        int i = lobby.NextPlaylistIndex;
        return i >= 0 && i < lobby.Playlist.Count ? lobby.Playlist[i].UID : null;
    }

    // Every step runs in the lobby the test started in, while still hosting it.
    private static void EnsureLobby()
    {
        if (!Utilities.CanControlPlaylist() || ZeepkistNetwork.CurrentLobby?.ID != lobbyId)
            throw new AbortTest("no longer hosting the lobby the test started in");
    }

    private static void EnsureIdle()
    {
        if (Plugin.Core.debugBusy)
            throw new AbortTest("a request is still being processed; wait for it to finish and run again");
    }

    // The level UIDs a workshop item resolves to, from the same backend the mod uses.
    private static async Task<List<string>> FixtureUids(string url)
    {
        string body = await http.GetStringAsync(ApiUrlBase + Uri.EscapeDataString(url));
        await MainThread.Switch();
        var data = JObject.Parse(body);
        var levels = data["levels"] as JArray;
        if ((string)data["status"] != "success" || levels == null || levels.Count == 0)
            throw new AbortTest("the backend returned no levels for " + url);
        return levels.Select(l => l["UID"]?.ToString()).Where(uid => !string.IsNullOrEmpty(uid)).ToList();
    }

    // Queues a request as Streamer.bot would (without redemption ids, so nothing is refunded)
    // and waits until it has been processed. A request that doesn't finish stops the test.
    // A backend or network failure (refused as "error": a timeout, a 5xx) has nothing to do with
    // what is being tested, so the request is tried again a couple of times before it counts.
    private const int RequestAttempts = 3;
    private const int RetryDelayMs = 3000;

    private static async Task AddRequest(string url, Action<RequestInfo> options = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            await MainThread.Switch();
            EnsureLobby();
            var request = RequestInfo.Local(TestUser);
            options?.Invoke(request);
            W2PCore.debugLastRefusal = null;
            Plugin.Core.queueWorkshopItem(url, request);
            var deadline = DateTime.UtcNow.AddSeconds(RequestTimeoutSeconds);
            do
            {
                await Task.Delay(250);
                await MainThread.Switch();
            } while (Plugin.Core.debugBusy && DateTime.UtcNow < deadline);
            if (Plugin.Core.debugBusy)
                throw new AbortTest($"request still processing after {RequestTimeoutSeconds}s: {url}");
            EnsureLobby();
            if (W2PCore.debugLastRefusal != "error" || attempt == RequestAttempts)
                return;
            Log($"Backend error for {url}; trying again ({attempt + 1}/{RequestAttempts}).", Utilities.LogLevel.Warning);
            await Task.Delay(RetryDelayMs);
        }
    }

    private static async Task OnMain(Action action)
    {
        await MainThread.Switch();
        EnsureLobby();
        action();
    }

    private static async Task Gap()
    {
        await Task.Delay(StepGapMs);
        await MainThread.Switch();
        EnsureLobby();
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) passed++; else failed++;
        string extra = detail != null ? $" ({detail})" : "";
        Log($"{(ok ? "PASS" : "FAIL")} {name}{extra}", ok ? Utilities.LogLevel.Info : Utilities.LogLevel.Error);
    }

    private static void Skip(string name, string reason)
    {
        skipped++;
        Log($"SKIP {name}: {reason}", Utilities.LogLevel.Warning);
    }

    private static void Log(string message, Utilities.LogLevel level = Utilities.LogLevel.Info)
    {
        Utilities.Log("[SELFTEST] " + message, level);
    }
}
#endif
