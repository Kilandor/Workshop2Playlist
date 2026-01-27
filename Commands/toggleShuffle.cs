using ZeepSDK.Chat;
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class ToggleShuffle : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p shuffle";
    public string Description => "Toggles the playlist shuffle setting.";
    public void Handle(string arguments)
    {
        Plugin.Core.toggleShuffle();
    }
}