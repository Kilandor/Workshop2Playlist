using System.Collections.Generic;
using ZeepkistClient;
using UnityEngine;
using ZeepSDK.Chat;
using ZeepSDK.Messaging;

namespace Workshop2Playlist;
public partial class Utilities
{
    public static ITaggedMessenger messenger = MessengerApi.CreateTaggedMessenger("W2P");
    public const string chatPrefix = "W2P";

    //quickly format chat messages
    public static Dictionary<string, string> FormatChatMessage(string prefix, string message,
        bool prefixBrackets = true, string prefixColor = "#18a81e", string messageColor = "#FFC531")
    {
        if (prefixBrackets)
            prefix = "[<color=" + prefixColor + ">" + prefix + "</color>]";
        else
            prefix = "<color=" + prefixColor + ">" + prefix + "</color>";
        return new Dictionary<string, string>
        {
            { "prefix", prefix },
            { "message", "<color=" + messageColor + ">" + message + "</color>" }
        };
    }

    //Local (only you) chat message in the standard prefix/message style
    public static void SendLocalChatMessage(string message)
    {
        var formatted = FormatChatMessage(chatPrefix, message);
        ChatApi.AddLocalMessage(formatted["prefix"] + " " + formatted["message"]);
    }
    
    //Check to see if we are the host
    public static bool IsOnlineHost()
    {
        return ZeepkistNetwork.IsConnectedToGame && ZeepkistNetwork.IsMasterClient;
    }

    //Check the mod is enabled and we are hosting, so queue/playlist actions are valid
    public static bool CanControlPlaylist()
    {
        return Plugin.Instance.modEnabled.Value && IsOnlineHost();
    }

    // Seconds left in the online round, or null when no round timer is running (not online,
    // between rounds, podium, or a lobby with no time limit). Worked out the way the game's own
    // timer does it: the lobby's RoundTime minus the network time since LevelLoadedAtTime.
    // GameState 0 is the round in progress; 1 and 2 are the end-of-round buffer and the podium.
    public static double? RoundSecondsLeft()
    {
        try
        {
            var lobby = ZeepkistNetwork.CurrentLobby;
            if (!ZeepkistNetwork.IsConnectedToGame || lobby == null || lobby.GameState != 0)
                return null;
            double total = lobby.RoundTime;
            // No time limit: the game sends a huge (or infinite) round time.
            if (double.IsNaN(total) || double.IsInfinity(total) || total <= 0 || total > 1e7)
                return null;
            double now = ZeepkistNetwork.Time;
            if (now <= 0)
                return null;
            double left = total - (now - lobby.LevelLoadedAtTime);
            return left < 0 ? 0 : left;
        }
        catch
        {
            return null;
        }
    }
    
    //quickly format chat messages
    public static Dictionary<string, string> formatChatMessage(string prefix, string message,
        bool prefixBrackets = true, string prefixColor = "#18a81e", string messageColor = "#FFC531")
    {
        if (prefixBrackets)
            prefix = "[<color=" + prefixColor + ">" + prefix + "</color>]";
        else
            prefix = "<color=" + prefixColor + ">" + prefix + "</color>";
        return new Dictionary<string, string>
        {
            { "prefix", prefix },
            { "message", "<color=" + messageColor + ">" + message + "</color>" }
        };
    }
    
    private class QueuedMessage
    {
        public string Message;
        public float Duration;
        public LogLevel Type;
    }

    // Messages waiting to be shown. Drained only on the main thread by ProcessMessengerQueue,
    // because the game's messenger touches Unity UI and breaks (blank bubble) off the main thread.
    private static readonly Queue<QueuedMessage> messengerQueue = new Queue<QueuedMessage>();
    private static readonly object messengerLock = new object();
    // Pause after a message before showing the next one, so the previous bubble is gone.
    private const float MessageGapSeconds = 0.1f;
    private static float nextMessageTime;
    // Text of the most recent message: the last one waiting, or the one on screen if none are waiting.
    // Null once the on-screen message has finished.
    private static string latestMessageText;

    //handle working with On screen Messsages; safe to call from any thread
    public static void sendMessenger(string message, float duration, LogLevel type)
    {
        lock (messengerLock)
        {
            // Drop back-to-back repeats (e.g. spamming queue-next) so they don't
            // stack up and delay newer messages.
            if (message == latestMessageText)
                return;

            messengerQueue.Enqueue(new QueuedMessage { Message = message, Duration = duration, Type = type });
            latestMessageText = message;
        }
    }

    // Called from Plugin.Update (main thread): shows the next message once the previous one is gone.
    internal static void ProcessMessengerQueue()
    {
        if (Time.unscaledTime < nextMessageTime)
            return;

        QueuedMessage next;
        lock (messengerLock)
        {
            if (messengerQueue.Count == 0)
            {
                // Nothing waiting and the last message has finished, so the same text may show again.
                latestMessageText = null;
                return;
            }
            next = messengerQueue.Dequeue();
        }

        if (next.Type == LogLevel.Info)
            messenger.LogSuccess(next.Message, next.Duration);
        else if (next.Type == LogLevel.Warning)
            messenger.LogWarning(next.Message, next.Duration);
        else if (next.Type == LogLevel.Error || next.Type == LogLevel.Debug)
            messenger.LogError(next.Message, next.Duration);

        //wait duration of the message + gap to ensure it is gone
        nextMessageTime = Time.unscaledTime + next.Duration + MessageGapSeconds;
    }
}