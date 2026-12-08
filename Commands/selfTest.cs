#if DEBUG
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

internal class SelfTestCommand : ILocalChatCommand
{
    public string Prefix => "/";
    public string Command => "w2p selftest";
    public string Description => "Debug build only: runs the W2P self-test (changes the playlist; use a test lobby).";
    public void Handle(string arguments)
    {
        if (!Utilities.CanControlPlaylist())
        {
            Utilities.SendLocalChatMessage("You must be hosting an online lobby with the mod enabled.");
            return;
        }
        SelfTest.Run().Forget("Self-test");
    }
}
#endif
