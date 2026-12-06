using ZeepSDK.Chat;
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class NextRequestQueue : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p next";
    public string Description => "Sets the next request in the queue to be played.";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            ChatApi.AddLocalMessage("W2P: you must be hosting an online lobby with the mod enabled.");
            return;
        }
        Plugin.Core.nextRequestQueue();
    }
}