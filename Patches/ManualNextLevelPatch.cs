using HarmonyLib;

namespace Workshop2Playlist.Patches;

/// <summary>
/// The host confirming the playlist menu (including choosing a next level or skipping to one)
/// goes through PlaylistMenu.AcceptPlaylist. If the host picked a different next level than the
/// level W2P lined up, the host's choice wins for this round: W2P drops its own change.
/// Auto-queue picks up again when the next level starts.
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
