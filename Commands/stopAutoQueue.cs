using ZeepSDK.Chat;
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class StopAutoQueue : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p stop";
    public string Description => "Stops auto-queue without clearing requests; the playlist resumes and requests wait until next is used again.";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            ChatApi.AddLocalMessage("W2P: you must be hosting an online lobby with the mod enabled.");
            return;
        }
        Plugin.Core.stopAutoQueue();
    }
}
