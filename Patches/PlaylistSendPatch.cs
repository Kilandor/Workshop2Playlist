using System;
using HarmonyLib;
using ZeepkistNetworking;

namespace Workshop2Playlist.Patches;

/// <summary>
/// Every playlist change this client sends goes out as a ChangeLobbyPlaylistPacket, whoever sends
/// it: the game (a new lobby, the host picking the next level), the playlist menu, ZeepSDK or
/// another mod. The server rejects a change sent within 3 seconds of the previous one, so W2P
/// times its own changes, and the auto-restore, from the last one sent by anyone.
/// Patched by hand rather than by PatchAll: it targets one instance of a generic method, and if
/// that ever fails it shouldn't take the other patches down with it.
/// </summary>
internal static class PlaylistSendPatch
{
    internal static void Apply(Harmony harmony)
    {
        try
        {
            var target = AccessTools.Method(typeof(ClientBase), nameof(ClientBase.SendPacket))
                .MakeGenericMethod(typeof(ChangeLobbyPlaylistPacket));
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(PlaylistSendPatch), nameof(Postfix)));
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't watch playlist sends; only W2P's own are timed: " + e.Message, Utilities.LogLevel.Warning);
        }
    }

    private static void Postfix() => W2PCore.notePlaylistSent();
}
