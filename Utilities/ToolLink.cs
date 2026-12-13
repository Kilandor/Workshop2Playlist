using System;
using Newtonsoft.Json.Linq;
using ZtreamerBot;

namespace Workshop2Playlist;

/// <summary>
/// The connection to Streamer.bot (or another tool) through ZtreamerBot. See PROTOCOL.md for the
/// messages. Received messages and sends both happen on the main thread.
/// </summary>
public static class ToolLink
{
    public const string MessageType = "workshop2playlist";

    private static ZtreamerChannel channel;
    // Set while the tool talks over ZtreamerBot's old UDP relay (a Streamer.bot import from before
    // 1.6.0): it only listens there, and the channel only sends over WebSocket.
    private static ZtreamerMessage udpPeer;

    public static void Open(Action<JObject> onMessage)
    {
        channel = Ztreamer.Register(MessageType);
        channel.MessageReceived += message =>
        {
            udpPeer = message.Source == MessageSource.Udp ? message : null;
            onMessage(message.Json);
        };
    }

    public static void Close()
    {
        channel?.Unregister();
        channel = null;
        udpPeer = null;
    }

    /// <summary>Asks the tool to run one of its actions, with these arguments.</summary>
    public static void RunAction(string name, JObject args)
    {
        if (udpPeer == null)
        {
            channel?.DoAction(name, args);
            return;
        }
        udpPeer.Reply(new JObject
        {
            ["request"] = "DoAction",
            ["action"] = new JObject { ["name"] = name },
            ["args"] = args
        });
    }
}
