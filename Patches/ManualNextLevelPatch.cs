using HarmonyLib;

namespace Workshop2Playlist.Patches;

/// <summary>
/// The host confirming the playlist menu (including choosing a next level or skipping to one)
/// goes through PlaylistMenu.AcceptPlaylist. If the host picked a different next level than the
/// request W2P queued, let the host's choice win for this round instead of swapping the request
/// back in at round end. Auto-queue picks up again when the next level starts.
/// </summary>
[HarmonyPatch(typeof(PlaylistMenu), nameof(PlaylistMenu.AcceptPlaylist))]
internal static class ManualNextLevelPatch
{
    private static void Postfix()
    {
        W2PCore.markPlaylistChanged();
        Plugin.Core?.onHostAcceptedPlaylist();
    }
}
