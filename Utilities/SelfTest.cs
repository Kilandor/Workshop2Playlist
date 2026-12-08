#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ZeepkistClient;
using ZeepkistNetworking;

namespace Workshop2Playlist;

// In-game self-test (Debug builds only): runs scripted scenarios against the real hosted lobby
// and logs "[SELFTEST] PASS/FAIL" lines to Player.log. Changes the playlist and resets the
// request queue, so only run it in a test lobby.
internal static class SelfTest
{
    // Kilandor's own workshop items: one single track and one pack.
    private const string SingleUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3482235814";
    private const string PackUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3408894557";
    private const string TestUser = "w2p_selftest";
    // Stay clear of the server's 3s "too fast" playlist-change gap between steps.
    private const int StepGapMs = 3500;

    private static bool running;
    private static int passed, failed, skipped;

    public static async Task Run()
    {
        if (running)
        {
            Utilities.SendLocalChatMessage("Self-test is already running.");
            return;
        }
        running = true;
        passed = failed = skipped = 0;

        string url1 = SingleUrl;
        string url2 = PackUrl;

        var plugin = Plugin.Instance;
        var core = Plugin.Core;
        // Settings the tests change, restored at the end.
        bool autoQueue = plugin.autoQueueEnabled.Value;
        bool stayOn = plugin.autoQueueStayOn.Value;
        int limit = plugin.maxRequestsPerUser.Value;
        bool packAsOne = plugin.packCountsAsOne.Value;

        Log("Starting.");
        try
        {
            plugin.autoQueueEnabled.Value = true;
            plugin.autoQueueStayOn.Value = false;
            plugin.maxRequestsPerUser.Value = 0;
            core.resetRequestQueue();
            await Gap();

            // 1. Add a request
            await AddRequest(url1);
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
            await AddRequest(url1);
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
                Check("pause: next level is not a request",
                    core.debugRequests.All(r => r.uid != NextUid()), $"next={NextUid()}");
            else
                Skip("pause: next level is not a request", "playlist has only requests");
            await Gap();

            // 5. Next resumes
            await OnMain(core.nextRequestQueue);
            Check("resume: not paused", !core.debugPaused);
            Check("resume: request lined up again", NextUid() == core.debugRequests[0].uid, $"next={NextUid()}");
            await Gap();

            // 6. Skip removes the request from queue and playlist
            int before = core.debugRequests.Count;
            string skippedUid = core.debugRequests[0].uid;
            await core.skipNextRequestQueue();
            Check("skip: queue shrank", core.debugRequests.Count == before - 1, $"queue={core.debugRequests.Count}");
            Check("skip: track removed from playlist", Playlist.All(l => l.UID != skippedUid));
            await Gap();

            // 7. Reset clears everything
            await OnMain(core.resetRequestQueue);
            Check("reset: queue empty", core.debugRequests.Count == 0);
            Check("reset: not paused", !core.debugPaused);
            Check("reset: auto-queue off", !core.debugAutoQueueActive);
            await Gap();

            // 8. A pack adds several tracks, capped at the pack limit
            await AddRequest(url2);
            int packTracks = core.debugRequests.Count;
            int packMax = plugin.maxPackLimit.Value;
            Check("pack: several tracks added", packTracks > 1, $"queue={packTracks}");
            Check("pack: capped at max tracks per pack", packTracks <= packMax, $"queue={packTracks}, max={packMax}");
            Check("pack: tracks share one request id", core.debugRequests.Select(r => r.requestId).Distinct().Count() == 1);
            await OnMain(core.resetRequestQueue);
            await Gap();

            // 9. Per-user limit: one request allowed, the second refused
            plugin.maxRequestsPerUser.Value = 1;
            plugin.packCountsAsOne.Value = true;
            await AddRequest(url1);
            int afterFirst = core.debugRequests.Count;
            Check("limit: first request accepted", afterFirst > 0, $"queue={afterFirst}");
            await Gap();
            await AddRequest(url2);
            Check("limit: second request refused", core.debugRequests.Count == afterFirst, $"queue={core.debugRequests.Count}");
            await OnMain(core.resetRequestQueue);
            await Gap();
        }
        catch (Exception e)
        {
            failed++;
            Log("FAIL exception: " + e, Utilities.LogLevel.Error);
        }
        finally
        {
            plugin.autoQueueEnabled.Value = autoQueue;
            plugin.autoQueueStayOn.Value = stayOn;
            plugin.maxRequestsPerUser.Value = limit;
            plugin.packCountsAsOne.Value = packAsOne;
            running = false;
            string summary = $"Done: {passed} passed, {failed} failed, {skipped} skipped.";
            Log(summary, failed > 0 ? Utilities.LogLevel.Error : Utilities.LogLevel.Info);
            Utilities.SendLocalChatMessage("W2P self-test " + summary);
        }
    }

    private static List<OnlineZeeplevel> Playlist => ZeepkistNetwork.CurrentLobby.Playlist;

    private static string NextUid()
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        int i = lobby.NextPlaylistIndex;
        return i >= 0 && i < lobby.Playlist.Count ? lobby.Playlist[i].UID : null;
    }

    // Queues a request as Streamer.bot would (without redemption ids, so nothing is refunded)
    // and waits until it has been processed.
    private static async Task AddRequest(string url)
    {
        await MainThread.Switch();
        Plugin.Core.queueWorkshopItem(url, TestUser);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        do
        {
            await Task.Delay(250);
            await MainThread.Switch();
        } while (Plugin.Core.debugBusy && DateTime.UtcNow < deadline);
        if (Plugin.Core.debugBusy)
            Log("Request still processing after 90s.", Utilities.LogLevel.Warning);
    }

    private static async Task OnMain(Action action)
    {
        await MainThread.Switch();
        action();
    }

    private static async Task Gap()
    {
        await Task.Delay(StepGapMs);
        await MainThread.Switch();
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
