using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class PauseRequests : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p pause";
    public string Description => "Pauses requests (they stay queued) until next is used again.";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            Utilities.SendLocalChatMessage("You must be hosting an online lobby with the mod enabled.");
            return;
        }
        Plugin.Core.pauseRequests();
    }
}
