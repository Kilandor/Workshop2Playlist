using ZeepSDK.Chat;
using ZeepSDK.ChatCommands;

namespace Workshop2Playlist.Commands;

// Debug command for the blank messenger toast investigation:
// queues a burst of messages with a custom gap between them.
internal class TestMessenger : ILocalChatCommand
{
    private const int BurstCount = 10;

    public string Prefix => "/";
    public string Command => "w2p test";
    public string Description => "Debug: shows 10 messages with a custom gap in ms after each (default 100). Usage: /w2p test 750";
    public void Handle(string arguments)
    {
        int gapMs = 100;
        if (!string.IsNullOrWhiteSpace(arguments) && !int.TryParse(arguments.Trim(), out gapMs))
        {
            ChatApi.AddLocalMessage("W2P test: gap must be a whole number of milliseconds, e.g. /w2p test 750");
            return;
        }
        if (gapMs < 0)
            gapMs = 0;

        float duration = Plugin.Instance.messengerDuration.Value;
        ChatApi.AddLocalMessage($"W2P test: {BurstCount} messages, {duration}s each, {gapMs}ms gap.");
        Utilities.Log($"Messenger test burst: count={BurstCount}, duration={duration}s, gap={gapMs}ms", Utilities.LogLevel.Info);

        for (int i = 1; i <= BurstCount; i++)
        {
            Utilities.sendMessenger($"Test {i}/{BurstCount} (gap {gapMs}ms)", duration, Utilities.LogLevel.Info, gapMs)
                .Forget("Messenger test");
        }
    }
}
