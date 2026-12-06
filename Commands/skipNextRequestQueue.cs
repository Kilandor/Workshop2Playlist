using ZeepSDK.Chat;
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class SkipNextRequestQueue : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p skip";
    public string Description => "Skips the next request in the queue and removes it.";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            ChatApi.AddLocalMessage("W2P: you must be hosting an online lobby with the mod enabled.");
            return;
        }
        Plugin.Core.skipNextRequestQueue().Forget("Skip next request");
        ChatApi.AddLocalMessage("W2P skipped next request in queue.");
    }
}