using HarmonyLib;
using ZeepkistClient;

namespace Workshop2Playlist.Patches;

/// <summary>
/// At the end of a round the game picks the next level (current + 1, or random with shuffle)
/// and sends it to the server in one call. When auto-queue wants a specific level next
/// (the next request, or the track to resume at), swap it in here so the server receives
/// W2P's choice in that same update instead of a second, competing playlist change.
/// </summary>
[HarmonyPatch(typeof(ZeepkistNetwork), "SendLobbyPlaylistToServer")]
internal static class SelectNextLevelPatch
{
    private static void Prefix(ref int nextIndex)
    {
        int? desired = Plugin.Core?.getDesiredNextIndex(nextIndex);
        if (!desired.HasValue || desired.Value == nextIndex)
            return;

        Utilities.Log($"W2P: game picked index {nextIndex} as next, using {desired.Value} instead.", Utilities.LogLevel.Info);
        nextIndex = desired.Value;
        // The game reads this back after sending; keep it in step.
        ZeepkistNetwork.CurrentLobby.NextPlaylistIndex = desired.Value;
    }
}
