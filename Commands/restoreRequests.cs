using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class RestoreRequests : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p restore";
    public string Description => "Adds the requests saved from last session back to the queue and playlist.";
    public void Handle(string arguments)
    {
        Plugin.Core.restoreSavedQueueNow();
    }
}
