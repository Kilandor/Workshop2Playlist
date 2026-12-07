using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class StopAutoQueue : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p stop";
    public string Description => "Stops requests from playing (they stay queued) until next is used again.";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            Utilities.SendLocalChatMessage("You must be hosting an online lobby with the mod enabled.");
            return;
        }
        Plugin.Core.stopAutoQueue();
    }
}
