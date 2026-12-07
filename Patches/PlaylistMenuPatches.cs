using System.Collections.Generic;
using HarmonyLib;
using ZeepkistClient;
using ZeepkistNetworking;

namespace Workshop2Playlist.Patches;

/// <summary>
/// Loading a saved playlist replaces the whole list. Keep the requests still waiting by
/// adding their levels to the end of the new playlist.
/// </summary>
[HarmonyPatch(typeof(PlaylistMenu), nameof(PlaylistMenu.LoadThisPlaylist))]
internal static class LoadPlaylistPatch
{
    private static void Prefix(PlaylistMenu __instance, out List<OnlineZeeplevel> __state)
    {
        __state = Plugin.Core?.snapshotWaitingRequestLevels(__instance.thePlaylist);
    }

    private static void Postfix(PlaylistMenu __instance, List<OnlineZeeplevel> __state)
    {
        if (Plugin.Core == null || __state == null)
            return;
        if (Plugin.Core.restoreRequestLevels(__instance.thePlaylist, __state) > 0)
        {
            ZeepkistNetwork.CurrentLobby.Playlist = __instance.thePlaylist;
            __instance.RefreshPlaylist();
        }
    }
}

/// <summary>
/// The host removing a level in the playlist menu: if it is a waiting request, drop it from the queue.
/// </summary>
[HarmonyPatch(typeof(PlaylistMenu), nameof(PlaylistMenu.RebuildPlaylist))]
internal static class RemoveLevelPatch
{
    private static void Prefix(PlaylistMenu __instance, PlaylistMenu.RebuildPlaylistOptions options, int index, out string __state)
    {
        __state = null;
        // The game only removes when more than one level is left.
        if (options == PlaylistMenu.RebuildPlaylistOptions.trash && __instance.thePlaylist.Count > 1
            && index >= 0 && index < __instance.thePlaylist.Count)
            __state = __instance.thePlaylist[index].UID;
    }

    private static void Postfix(PlaylistMenu __instance, string __state)
    {
        if (__state == null)
            return;
        // The next level the menu chose by itself after the removal, so a later pick by the host
        // can be told apart from it.
        int next = __instance.nextPlayListIndex;
        string menuNextUid = next >= 0 && next < __instance.thePlaylist.Count ? __instance.thePlaylist[next].UID : null;
        Plugin.Core?.onHostRemovedLevel(__state, menuNextUid);
    }
}
