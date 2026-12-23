// Workshop2Playlist for Streamer.bot: the shared code module.
//
// This is the "Execute C# Code" sub-action named `W2P` in the "W2P Core" action. Every other
// Workshop2Playlist action is a trigger plus an "Execute C# Method" sub-action that calls one
// public method here. Streamer.bot requires those methods to be `public bool` with no
// parameters, so everything comes in through the action's arguments.
//
// Streamer.bot only relays between the stream platform and the mod. The mod decides what happens
// to a request (finding the link, duplicates, limits, order) and reports back by running the
// W2PHandleRedmptionStatus and UpdateTrackQueueCount actions; this code turns that into
// fulfils, refunds and chat replies on the platform the request came from.
//
// Platforms: Twitch is built into Streamer.bot. Alt-Stream comes from the separate Alt-Stream
// Streamer.bot integration (its "Altstream API" action). Its methods are only called by name
// through CPH.ExecuteMethod, so this code compiles and runs without it installed. Streamer.bot
// runs each C# action isolated from the others, so nothing else of the integration (its library,
// its connection) can be reached from here. Setup turns each platform's actions on or off.
//
// The game: messages go both ways through ZtreamerBot's WebSocket server in Zeepkist. ZtreamerBot's
// own Streamer.bot import adds the "ZtreamerBot" WebSocket client and the Dispatcher action that
// runs the mod's requests here. PROTOCOL.md in the repository lists the messages.
//
// Settings live in one persisted global, `w2p_config` (JSON), so re-importing an update never
// loses them. Run the "** W2P Setup" action's test trigger to change them.
//
// References: mscorlib.dll, System.dll, Newtonsoft.Json.dll

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public class CPHInline
{
    private const string ConfigVar = "w2p_config";
    private const string SetupStateVar = "w2p_setup_state";
    private const string SetupContinueVar = "w2p_setup_continue";
    private const string SetupAction = "** W2P Setup";
    private const string TriggerCategory = "Workshop2Playlist";
    private const int ProtocolVersion = 2;
    // ZtreamerBot's Streamer.bot import, and where its WebSocket client is in Streamer.bot's list.
    private const string DispatcherAction = "ZtreamerBot - DoAction Dispatcher";
    private const string GameClientVar = "w2p_game_client";

    // Platforms. Each one's actions are turned on or off with it by setup (see ApplyPlatforms).
    // Optional actions (off in the import, for the streamer to turn on) are only turned off with
    // their platform, never on.
    private const string Twitch = "twitch";
    private const string Altstream = "altstream";
    // Actions are found by their id from the import, so renaming one doesn't break this.
    private class PlatformAction
    {
        public string Id;
        public string Name;
        public bool Optional;
    }

    private static readonly Dictionary<string, PlatformAction[]> PlatformActions = new Dictionary<string, PlatformAction[]>
    {
        {
            Twitch, new[]
            {
                new PlatformAction { Id = "8091eead-aa03-4bf7-b38c-667be1dea746", Name = "AddWorkshopItem - Twitch" },
                new PlatformAction { Id = "dcef289d-a523-40a6-8844-cdc40934ad1b", Name = "Stream Online Disable Rewards - Twitch" },
                new PlatformAction { Id = "a8a6c897-dcbe-4ffb-8320-68f50fe4138b", Name = "AddWorkshopItem Command - Twitch", Optional = true },
            }
        },
        {
            Altstream, new[]
            {
                new PlatformAction { Id = "49ae903d-1769-4d67-a4b6-901af4c0d5f2", Name = "AddWorkshopItem - AltStream" },
                new PlatformAction { Id = "758bb883-8cee-4e88-9ee0-1a6bdc4bdfc0", Name = "W2P Chat Commands - AltStream" },
            }
        },
    };

    // The Alt-Stream integration's code action, and the prefix of Alt-Stream reward keys in
    // w2p_config's "rewards" (Twitch rewards are keyed by their plain reward id).
    private const string AltstreamApi = "Altstream API";
    private const string AltstreamKeyPrefix = "altstream:";
    // Request "source" for an Alt-Stream redeem or chat command; the mod sends it back with the result.
    private const string AltstreamRewardSource = "altstreamReward";
    private const string AltstreamCommandSource = "altstreamCommand";

    // Chat replies. The mod (1.6.1 or newer) sends its reply to a request ready to post, so new or
    // changed wording goes in the mod (W2PCore/ChatReplies.cs), not here. These are for messages
    // the mod isn't part of, and for replies to requests with an older mod. Either way, custom text
    // in w2p_config's "messages" wins. Keyed by the reason codes the mod sends. {refund} becomes
    // " You have been refunded." when a channel point redeem was refunded. {query} is what the
    // viewer searched for (cut short) and {searched} is that in quotes, or "that track" for a link.
    private static readonly Dictionary<string, string> DefaultMessages = new Dictionary<string, string>
    {
        { "added", "@{user} Thanks! {track} by {author} has been added." },
        { "addedPack", "@{user} Thanks! {count} tracks by {author} have been added." },
        { "duplicate", "@{user} That track is already on the playlist.{refund}" },
        { "limit", "@{user} You already have the most requests allowed waiting.{refund}" },
        { "lobby", "@{user} The host left the lobby before your request was added.{refund}" },
        { "offline", "@{user} Track requests can't be added right now.{refund}" },
        { "noResponse", "@{user} The game didn't respond, so your request wasn't added.{refund}" },
        { "invalid", "@{user} Send a Steam Workshop or zeepki.st link, or a track name (add \"by <author>\" to narrow it down).{refund}" },
        { "linkOnly", "@{user} Send a Steam Workshop or zeepki.st link.{refund}" },
        { "tooShort", "@{user} {searched} is too short to search for. Use at least 3 characters of a track name, or a link.{refund}" },
        { "notFound", "@{user} Couldn't find {searched}{id}.{refund}" },
        { "ambiguous", "@{user} {matches} tracks match {searched}, e.g. {examples}. Please be more specific: add \"by <author>\" or use a zeepki.st link.{refund}" },
        { "tooLong", "@{user} That track's author time is {authorTime}, longer than this reward allows ({maxAuthorTime}).{refund}" },
        { "packNotAllowed", "@{user} This reward only takes single tracks, and that link is a pack of {count}. To request one track from it, use its zeepki.st link or its name.{refund}" },
        { "error", "@{user} There was a problem adding your request{id}.{refund}" },
        { "requestsOn", "Track requests are now enabled. Use the channel points reward to submit a Steam Workshop or zeepki.st link, or a track name." },
        { "requestsOff", "Track requests are now disabled." },
        { "rewardsFailed", "Couldn't turn {state} on Twitch: {details}" },
    };

    // Per-reward settings offered in setup. Each one is sent to the mod in "options"; a setting
    // that isn't set uses the mod's own config. Add an entry here to offer a new setting.
    private class RewardSetting
    {
        public string Key;
        public string Question;
        public string Kind; // "bool", "count" (a whole number, 1 or more) or "time" (seconds, "none" = no limit)
    }

    private static readonly RewardSetting[] RewardSettings =
    {
        new RewardSetting
        {
            Key = "allowPacks",
            Question = "Allow links to packs? With no, this reward only takes single tracks "
                       + "(a track from a pack can still be requested by its zeepki.st level link or by name).",
            Kind = "bool"
        },
        new RewardSetting
        {
            Key = "maxTracks",
            Question = "Most tracks to add from one pack?",
            Kind = "count"
        },
        new RewardSetting
        {
            Key = "randomPack",
            Question = "When a pack has more tracks than the limit, pick them at random?",
            Kind = "bool"
        },
        new RewardSetting
        {
            Key = "maxAuthorTimeSec",
            Question = "Longest author time allowed, in seconds or m:ss (e.g. 90 or 1:30)? "
                       + "Longer tracks are refused, or left out of a pack. Type none for no limit.",
            Kind = "time"
        },
    };

    public bool Execute()
    {
        return true;
    }

    // Runs when the code is compiled (Streamer.bot start with precompile on).
    public void Init()
    {
        CPH.RegisterCustomTrigger("W2P Request Added", "w2p_request_added", new[] { TriggerCategory });
        CPH.RegisterCustomTrigger("W2P Request Refused", "w2p_request_refused", new[] { TriggerCategory });
        CPH.RegisterCustomTrigger("W2P Queue Count", "w2p_queue_count", new[] { TriggerCategory });
        JObject config = LoadConfig();
        SaveConfig(config);
        // Re-importing an update resets every action to the import's on/off state: put the
        // streamer's platform choice back.
        try
        {
            ApplyPlatforms(config);
        }
        catch (Exception e)
        {
            CPH.LogWarn("[W2P] Applying the platform settings failed: " + e);
        }
    }

    // ---------------------------------------------------------------- requests

    // Twitch channel reward redemption (any reward; only W2P rewards are handled).
    public bool OnRedeem()
    {
        string rewardId = Arg("rewardId");
        JObject reward = RewardConfig(LoadConfig(), rewardId);
        if (reward == null)
            return true;

        JObject payload = RequestPayload("reward", Arg("rawInput"));
        payload["rewardId"] = rewardId;
        payload["redemptionId"] = Arg("redemptionId");
        payload["options"] = RewardOptions(reward);
        // Watch first, so an acknowledgement that comes back straight away isn't missed (and a
        // send that fails is still refunded).
        WatchRedemption(Twitch, rewardId, Arg("redemptionId"), FirstNonEmpty(Arg("user"), Arg("userName")));
        SendToMod(payload);
        return true;
    }

    // The last Alt-Stream reward redeemed that isn't set up; setup offers its name when adding one.
    private static string unmatchedAltstreamReward = "";

    // Alt-Stream "Redemption Received" (any reward; only W2P rewards are handled). Alt-Stream
    // can't pick the reward on the trigger, so the reward is found here by its name or id.
    public bool OnAltstreamRedeem()
    {
        JObject config = LoadConfig();
        string rewardId = Arg("RewardId");
        string redemptionId = Arg("RedemptionId");
        string key = AltstreamRewardKey(config, rewardId, Arg("RewardName"));
        if (key == null)
        {
            unmatchedAltstreamReward = Arg("RewardName").Trim();
            CPH.LogInfo("[W2P] Ignored an Alt-Stream redeem of \"" + unmatchedAltstreamReward
                        + "\": that reward isn't set up for track requests. To use it, run ** W2P Setup and choose Add a reward.");
            return true;
        }
        JObject reward = RewardConfig(config, key);
        // Learn the reward's id, so it's still found after a rename on Alt-Stream.
        if (rewardId != "" && (string)reward["rewardId"] != rewardId)
        {
            reward["rewardId"] = rewardId;
            SaveConfig(config);
        }

        string user = FirstNonEmpty(Arg("DisplayName"), Arg("ChannelName"), Arg("Username"));
        // Alt-Stream rewards can't be turned off from here, so requests that are off are refused.
        if ((bool?)config["requestsOn"] == false)
        {
            bool refunded = redemptionId != "" && AltstreamRedemption(redemptionId, false);
            CPH.LogInfo("[W2P] Refused an Alt-Stream redeem: track requests are off. Refunded: " + refunded);
            if (user != "")
                Say("offline", new Dictionary<string, string>
                {
                    { "user", user },
                    { "refund", refunded ? " You have been refunded." : "" },
                }, Altstream);
            return true;
        }

        JObject payload = RequestPayload(AltstreamRewardSource, Arg("UserInput"));
        payload["user"] = AltstreamUser(user);
        payload["rewardId"] = rewardId;
        payload["redemptionId"] = redemptionId;
        payload["options"] = RewardOptions(reward);
        WatchRedemption(Altstream, rewardId, redemptionId, user);
        SendToMod(payload);
        return true;
    }

    // The Alt-Stream viewer for a request. The id is prefixed, so an Alt-Stream id can never count
    // against a Twitch viewer's limit. (A redeem's viewer may come as FromId instead of AuthorId.)
    private JObject AltstreamUser(string name)
    {
        string id = FirstNonEmpty(Arg("AuthorId"), Arg("FromId"));
        return new JObject
        {
            ["id"] = id != "" ? AltstreamKeyPrefix + id : "",
            ["login"] = Arg("ChannelName"),
            ["name"] = name
        };
    }

    // Alt-Stream "Message Received": the same chat commands as the Twitch ones, with the same
    // permissions. Streamer.bot's own commands don't see Alt-Stream chat. On with the platform.
    public bool OnAltstreamChat()
    {
        if (!PlatformOn(LoadConfig(), Altstream) || ArgBool("IsBot"))
            return true;
        string text = Arg("Text").Trim();
        if (!text.StartsWith("!", StringComparison.Ordinal))
            return true;
        int space = text.IndexOf(' ');
        string command = (space < 0 ? text : text.Substring(0, space)).ToLowerInvariant();
        string rest = space < 0 ? "" : text.Substring(space + 1).Trim();
        bool moderator = ArgBool("Broadcaster") || ArgBool("Moderator");
        bool supporter = moderator || ArgBool("ChannelSubscriber");
        string user = FirstNonEmpty(Arg("DisplayName"), Arg("ChannelName"));
        // For SendControl, which reads the Twitch-style "user" argument.
        args["user"] = user;

        switch (command)
        {
            case "!w2ptoggle": case "!toggletrackrequest": case "!ttr":
                return !moderator || RewardsToggle();
            case "!w2penable": case "!enabletrackrequest": case "!etr":
                return !moderator || RewardsOn();
            case "!w2pdisable": case "!disabletrackrequest": case "!dtr":
                return !moderator || RewardsOff();
            case "!w2pnext":
                return !supporter || QueueNext();
            case "!w2ppause":
                return !supporter || QueuePause();
            case "!w2pskip":
                return !moderator || QueueSkip();
            case "!w2preset":
                return !moderator || QueueReset();
            case "!w2pshuffle":
                return !moderator || ToggleShuffle();
            case "!w2ptr":
                if (moderator && rest != "")
                {
                    JObject payload = RequestPayload(AltstreamCommandSource, rest);
                    payload["user"] = AltstreamUser(user);
                    SendToMod(payload);
                }
                return true;
        }
        return true;
    }

    // The w2p_config key of the Alt-Stream reward with this id or (case aside) this name. The name
    // only counts while one of the ids isn't known: once a reward's id is saved, another reward
    // that takes over its name is a different one.
    private static string AltstreamRewardKey(JObject config, string rewardId, string rewardName)
    {
        string byName = null;
        foreach (var property in ((JObject)config["rewards"]).Properties())
        {
            var reward = property.Value as JObject;
            if (!IsAltstreamKey(property.Name) || reward == null)
                continue;
            if (rewardId != "" && (string)reward["rewardId"] == rewardId)
                return property.Name;
            if (byName == null && rewardName != ""
                && (rewardId == "" || string.IsNullOrEmpty((string)reward["rewardId"]))
                && string.Equals(((string)reward["name"] ?? "").Trim(), rewardName.Trim(), StringComparison.OrdinalIgnoreCase))
                byName = property.Name;
        }
        return byName;
    }

    private static bool IsAltstreamKey(string key)
    {
        return key.StartsWith(AltstreamKeyPrefix, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- no-reply fallback
    //
    // A redeem the mod never answers (game closed, mod not loaded, packet lost) is refunded.
    // The mod acknowledges a request as soon as it arrives, then reports the result once it has
    // been handled, which can take a while (backend lookup, download, other requests ahead).

    // No acknowledgement within this time: the game isn't there.
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(20);
    // Acknowledged but no result within this time: the game was closed before it was handled.
    private static readonly TimeSpan ResultTimeout = TimeSpan.FromMinutes(15);

    private class PendingRedeem
    {
        public string Platform;
        public string RewardId;
        public string User;
        public DateTime Deadline;
    }

    private static readonly object PendingLock = new object();
    private static readonly Dictionary<string, PendingRedeem> Pending = new Dictionary<string, PendingRedeem>();
    // Redemptions refunded for no reply (true), or being refunded right now (false): a late answer
    // from the mod isn't acted on. One whose refund failed is taken out again, so a late answer can
    // still settle it.
    // (A Dictionary, not HashSet: the W2P Core action only references mscorlib and System.)
    private static readonly Dictionary<string, bool> TimedOut = new Dictionary<string, bool>();

    // Pending redemptions are keyed by platform and redemption id, as ids from two platforms
    // could match.
    private static string PendingKey(string platform, string redemptionId)
    {
        return platform + ":" + redemptionId;
    }

    private void WatchRedemption(string platform, string rewardId, string redemptionId, string user)
    {
        // Alt-Stream refunds only need the redemption id.
        if ((platform == Twitch && rewardId == "") || redemptionId == "")
            return;
        string key = PendingKey(platform, redemptionId);
        lock (PendingLock)
            Pending[key] = new PendingRedeem { Platform = platform, RewardId = rewardId, User = user, Deadline = DateTime.UtcNow + AckTimeout };
        System.Threading.Tasks.Task.Run(() => WaitForReply(key, redemptionId));
    }

    private async System.Threading.Tasks.Task WaitForReply(string key, string redemptionId)
    {
        while (true)
        {
            TimeSpan wait;
            PendingRedeem entry;
            lock (PendingLock)
            {
                if (!Pending.TryGetValue(key, out entry))
                    return; // answered
                wait = entry.Deadline - DateTime.UtcNow;
                if (wait <= TimeSpan.Zero)
                {
                    Pending.Remove(key);
                    TimedOut[key] = false;
                }
            }
            if (wait > TimeSpan.Zero)
            {
                await System.Threading.Tasks.Task.Delay(wait);
                continue;
            }

            bool refunded = false;
            try
            {
                CPH.LogWarn("[W2P] No reply from the game for redemption " + redemptionId + "; refunding it");
                refunded = entry.Platform == Altstream
                    ? AltstreamRedemption(redemptionId, false)
                    : CPH.TwitchRedemptionCancel(entry.RewardId, redemptionId);
            }
            catch (Exception e)
            {
                CPH.LogWarn("[W2P] Refunding unanswered redemption " + redemptionId + " failed: " + e);
            }
            if (!refunded)
            {
                // Leave it to a late answer from the mod (if one comes) to fulfil or refund it.
                CPH.LogWarn("[W2P] Couldn't refund redemption " + redemptionId + "; a late reply from the game will still settle it");
                lock (PendingLock)
                    TimedOut.Remove(key);
                return;
            }
            lock (PendingLock)
                TimedOut[key] = true;

            try
            {
                if (entry.User != "")
                    Say("noResponse", new Dictionary<string, string>
                    {
                        { "user", entry.User },
                        { "refund", " You have been refunded." },
                    }, entry.Platform);
                CPH.TriggerCodeEvent("w2p_request_refused", new Dictionary<string, object>
                {
                    { "w2pUser", entry.User },
                    { "w2pReason", "noResponse" },
                    { "w2pSource", entry.Platform == Altstream ? AltstreamRewardSource : "reward" },
                    { "w2pPlatform", entry.Platform },
                    { "w2pRefunded", true },
                    { "w2pTrackName", "" },
                    { "w2pAuthor", "" },
                    { "w2pCount", 0 },
                    { "w2pWorkshopId", "" },
                    { "w2pId", "" },
                    { "w2pQuery", "" },
                    { "w2pAuthorTime", "" },
                    { "w2pCreatedAt", "" },
                });
            }
            catch (Exception e)
            {
                CPH.LogWarn("[W2P] Announcing the refund of redemption " + redemptionId + " failed: " + e);
            }
            return;
        }
    }

    // The mod got the request: give it time to finish.
    private static void Acknowledged(string key)
    {
        lock (PendingLock)
        {
            PendingRedeem entry;
            if (Pending.TryGetValue(key, out entry))
                entry.Deadline = DateTime.UtcNow + ResultTimeout;
        }
    }

    // The mod sent the result. False if the redemption was already refunded for no reply. If that
    // refund is running right now, waits to see whether it works: if it fails, this result is the
    // only thing left to settle the redemption.
    private static bool Answered(string key)
    {
        DateTime giveUp = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            lock (PendingLock)
            {
                Pending.Remove(key);
                bool refunded;
                if (!TimedOut.TryGetValue(key, out refunded))
                    return true;
                if (refunded || DateTime.UtcNow > giveUp)
                {
                    TimedOut.Remove(key);
                    return false;
                }
            }
            System.Threading.Thread.Sleep(100);
        }
    }

    // Tip (with the link in the tip message) or the request chat command. Off by default.
    public bool OnExtraRequest()
    {
        JObject payload;
        if (HasArg("tipMessage"))
        {
            payload = RequestPayload("tip", Arg("tipMessage"));
            string tipper = Arg("tipUsername");
            payload["user"] = new JObject { ["id"] = "", ["login"] = tipper, ["name"] = tipper };
        }
        else
        {
            payload = RequestPayload("command", Arg("rawInput"));
        }
        SendToMod(payload);
        return true;
    }

    private JObject RequestPayload(string source, string text)
    {
        return new JObject
        {
            ["type"] = "workshop2playlist",
            ["v"] = ProtocolVersion,
            ["action"] = "addRequest",
            ["value"] = (text ?? "").Trim(),
            ["source"] = source,
            ["user"] = new JObject
            {
                ["id"] = Arg("userId"),
                ["login"] = Arg("userName"),
                ["name"] = FirstNonEmpty(Arg("user"), Arg("userName"))
            }
        };
    }

    private static JObject RewardOptions(JObject reward)
    {
        var options = new JObject();
        foreach (RewardSetting setting in RewardSettings)
        {
            JToken value = reward[setting.Key];
            if (value != null && value.Type != JTokenType.Null)
                options[setting.Key] = value;
        }
        return options;
    }

    // ---------------------------------------------------------------- from the mod

    // Run by the mod (as the W2PHandleRedmptionStatus action) when a request was added or refused.
    public bool OnModStatus()
    {
        RememberGameClient();
        string user = Arg("user");
        string rewardId = Arg("rewardId");
        string redemptionId = Arg("redemptionId");
        string source = Arg("source");
        bool added = ArgBool("status");
        string platform = SourcePlatform(source);
        string pendingKey = PendingKey(platform, redemptionId);

        // v2 mods acknowledge a request as soon as it arrives; the result follows later.
        if (ArgBool("ack"))
        {
            Acknowledged(pendingKey);
            return true;
        }

        // Mods before protocol v2 don't send a source; they only report reward redemptions.
        bool isRedeem = source == "reward" || source == AltstreamRewardSource
                        || (source == "" && rewardId != "" && redemptionId != "");

        // Already refunded because the game took too long: don't fulfil, cancel or announce it now.
        if (isRedeem && redemptionId != "" && !Answered(pendingKey))
        {
            CPH.LogWarn("[W2P] Late reply for redemption " + redemptionId + " (already refunded); added=" + added);
            return true;
        }

        bool refunded = false;
        if (isRedeem && platform == Altstream && redemptionId != "")
        {
            bool done = AltstreamRedemption(redemptionId, added);
            refunded = !added && done;
        }
        else if (isRedeem && rewardId != "" && redemptionId != "")
        {
            if (added)
                CPH.TwitchRedemptionFulfill(rewardId, redemptionId);
            else
                refunded = CPH.TwitchRedemptionCancel(rewardId, redemptionId);
        }

        string chatReply = Arg("chatReply");
        string reason = added ? "added" : FirstNonEmpty(Arg("reason"), "error");
        int count = ArgInt("count", 1);
        string key = added && count > 1 ? "addedPack" : reason;
        if (!added && chatReply == "" && !DefaultMessages.ContainsKey(key))
            key = "error";

        // What the viewer asked for: a workshop id or a zeepki.st level id. Older mods only
        // send workshopId.
        string requestedId = FirstNonEmpty(Arg("id"), Arg("workshopId"));
        // Search text and examples are cut short so a reply stays readable in chat.
        string query = Shorten(Arg("query"), MaxQueryLength);
        if (user != "")
        {
            Say(key, new Dictionary<string, string>
            {
                { "user", user },
                { "track", FirstNonEmpty(Arg("trackName"), "your track") },
                { "author", FirstNonEmpty(Arg("author"), "unknown") },
                { "count", count.ToString() },
                { "id", requestedId != "" ? " (ID " + requestedId + ")" : "" },
                { "query", query },
                { "searched", query != "" ? "\"" + query + "\"" : "that track" },
                { "matches", FirstNonEmpty(Arg("matches"), "Several") },
                { "examples", ShortExamples(Arg("examples")) },
                { "authorTime", Arg("authorTimeText") },
                { "maxAuthorTime", Arg("maxAuthorTimeText") },
                { "refund", refunded ? " You have been refunded." : "" },
            }, platform, chatReply != "" && refunded ? chatReply + " You have been refunded." : chatReply);
        }

        CPH.TriggerCodeEvent(added ? "w2p_request_added" : "w2p_request_refused", new Dictionary<string, object>
        {
            { "w2pUser", user },
            { "w2pReason", reason },
            { "w2pSource", source },
            { "w2pPlatform", platform },
            { "w2pRefunded", refunded },
            { "w2pTrackName", Arg("trackName") },
            { "w2pAuthor", Arg("author") },
            { "w2pCount", count },
            { "w2pWorkshopId", Arg("workshopId") },
            { "w2pId", requestedId },
            // What the viewer searched for, when the request wasn't a link.
            { "w2pQuery", Arg("query") },
            // Single tracks only: author medal time in seconds and the workshop upload date.
            { "w2pAuthorTime", Arg("authorTime") },
            { "w2pCreatedAt", Arg("createdAt") },
        });

        if (added && HasArg("queueCount"))
            ShowQueueCount(ArgInt("queueCount", 0));
        return true;
    }

    // Run by the mod (as the UpdateTrackQueueCount action) whenever the request queue changes.
    public bool OnQueueCount()
    {
        RememberGameClient();
        ShowQueueCount(ArgInt("queueCount", 0));
        return true;
    }

    private void ShowQueueCount(int count)
    {
        string button = (string)LoadConfig()["streamDeckButton"] ?? "";
        if (button != "")
            CPH.StreamDeckSetValue(button, count.ToString());
        CPH.TriggerCodeEvent("w2p_queue_count", new Dictionary<string, object> { { "w2pQueueCount", count } });
    }

    // ---------------------------------------------------------------- queue control

    public bool QueueNext() { return SendControl("queueNext"); }
    public bool QueueSkip() { return SendControl("queueSkipNext"); }
    public bool QueuePause() { return SendControl("pauseRequests"); }
    public bool ToggleShuffle() { return SendControl("toggleShuffle"); }

    // The mod reports the new count (UpdateTrackQueueCount) once it has actually cleared the queue.
    public bool QueueReset() { return SendControl("queueReset"); }

    private bool SendControl(string action)
    {
        SendToMod(new JObject
        {
            ["type"] = "workshop2playlist",
            ["v"] = ProtocolVersion,
            ["action"] = action,
            ["value"] = "",
            ["user"] = FirstNonEmpty(Arg("user"), Arg("userName"))
        });
        return true;
    }

    // A redeem that can't be sent is refunded by the no-reply fallback, like one the game never answers.
    private void SendToMod(JObject payload)
    {
        string json = payload.ToString(Formatting.None);
        int client = GameClient();
        if (client < 0 || !GameConnected(client))
        {
            CPH.LogWarn("[W2P] Not sent, the game isn't connected (" + GameConnectionProblem() + "): " + json);
            return;
        }
        CPH.WebsocketSend(json, client);
        CPH.LogDebug("[W2P] Sent to mod: " + json);
    }

    // ---------------------------------------------------------------- connection to the game
    //
    // Streamer.bot sends by a WebSocket client's position in its list, and has no way to look a
    // client up by name. Its WebSocket client events say the position (wsIdx), so it's taken from
    // those. It's forgotten when the game disconnects, as the list can be reordered before the next
    // connection, and a message must never go to another client.

    // The ZtreamerBot client connected (its "Websocket Client Open" trigger).
    public bool OnGameConnected()
    {
        RememberGameClient();
        return true;
    }

    // The ZtreamerBot client disconnected, or failed to connect (its "Websocket Client Close" trigger).
    public bool OnGameDisconnected()
    {
        ForgetGameClient();
        return true;
    }

    private void ForgetGameClient()
    {
        if (GameClient() < 0)
            return;
        CPH.UnsetGlobalVar(GameClientVar, true);
        CPH.LogInfo("[W2P] The game disconnected.");
    }

    // Also called for what the mod sends: the Dispatcher passes its trigger's arguments on.
    private void RememberGameClient()
    {
        int client = ArgInt("wsIdx", -1);
        if (client < 0 || client == GameClient())
            return;
        CPH.SetGlobalVar(GameClientVar, client.ToString(CultureInfo.InvariantCulture), true);
        CPH.LogInfo("[W2P] The game is on WebSocket client " + client + ".");
    }

    // -1 while the game isn't connected.
    private int GameClient()
    {
        int client;
        return int.TryParse(CPH.GetGlobalVar<string>(GameClientVar, true), out client) ? client : -1;
    }

    private bool GameConnected(int client)
    {
        try
        {
            return client >= 0 && CPH.WebsocketIsConnected(client);
        }
        catch (Exception e)
        {
            // E.g. the client was deleted.
            CPH.LogWarn("[W2P] Checking WebSocket client " + client + " failed: " + e.Message);
            return false;
        }
    }

    // What's wrong with the connection to the game, for setup and the log; null if it's fine.
    private string GameConnectionProblem()
    {
        if (!CPH.ActionExists(DispatcherAction))
            return "ZtreamerBot's Streamer.bot import is missing: import it from github.com/Kilandor/ZtreamerBot";
        return GameConnected(GameClient())
            ? null
            : "not connected: start Zeepkist, or if it's running, disconnect and connect ZtreamerBot in Servers/Clients > WebSocket Clients";
    }

    // ---------------------------------------------------------------- rewards on / off

    public bool RewardsOn()
    {
        SetRequestsOn(true);
        Say("requestsOn", null);
        ReportRewardFailures(SetRewards(true), true);
        return true;
    }

    public bool RewardsOff()
    {
        SetRequestsOn(false);
        Say("requestsOff", null);
        ReportRewardFailures(SetRewards(false), false);
        return true;
    }

    // Any W2P reward currently usable means requests are on, so toggling turns them all off.
    // Alt-Stream rewards can't be checked from here, so for them the last on/off counts.
    public bool RewardsToggle()
    {
        JObject config = LoadConfig();
        bool anyOn = (PlatformOn(config, Twitch) && RequestsAreOn(config, null))
                     || (PlatformOn(config, Altstream) && (bool?)config["requestsOn"] == true);
        SetRequestsOn(!anyOn);
        Say(anyOn ? "requestsOff" : "requestsOn", null);
        ReportRewardFailures(SetRewards(!anyOn), !anyOn);
        return true;
    }

    // Whether requests are on, for Alt-Stream rewards: they can't be turned off from here, so
    // their redeems are refused while this is off.
    private void SetRequestsOn(bool on)
    {
        JObject config = LoadConfig();
        config["requestsOn"] = on;
        SaveConfig(config);
    }

    // Requests are on when any W2P reward (other than skipRewardId) is usable right now.
    private bool RequestsAreOn(JObject config, string skipRewardId)
    {
        foreach (var reward in CPH.TwitchGetRewards())
        {
            if (reward.Id != skipRewardId && RewardConfig(config, reward.Id) != null && reward.Enabled && !reward.Paused)
                return true;
        }
        return false;
    }

    // Streamer.bot start and stream online: requests start off. Failures are only logged.
    public bool OnStartup()
    {
        // Streamer.bot may have been closed while connected: only keep the position if it still is.
        if (!GameConnected(GameClient()))
            ForgetGameClient();
        ApplyPlatforms(LoadConfig());
        SetRequestsOn(false);
        SetRewards(false);
        return true;
    }

    // Turns every W2P Twitch reward on or off; returns one line per reward that didn't change.
    // (Alt-Stream rewards aren't changed: see SetRequestsOn.)
    private List<string> SetRewards(bool on)
    {
        JObject config = LoadConfig();
        var failures = new List<string>();
        if (!PlatformOn(config, Twitch))
            return failures;
        bool pause = (string)config["rewardMethod"] == "pause";
        foreach (var property in ((JObject)config["rewards"]).Properties())
        {
            if (IsAltstreamKey(property.Name))
                continue;
            string problem = SetRewardState(property.Name, on, pause);
            if (problem != null)
                failures.Add(RewardTitle(property.Name, (JObject)property.Value) + " (" + problem + ")");
        }
        return failures;
    }

    // Closes every W2P Twitch reward, for turning Twitch off. Returns one line per reward that may
    // still be open.
    private List<string> CloseTwitchRewards(JObject config)
    {
        var open = new List<string>();
        bool pause = (string)config["rewardMethod"] == "pause";
        foreach (var property in ((JObject)config["rewards"]).Properties())
        {
            if (IsAltstreamKey(property.Name))
                continue;
            string problem = SetRewardState(property.Name, false, pause);
            // Deleted on Twitch. Only trusted when Streamer.bot does see other rewards, so a lost
            // Twitch connection doesn't count as deleted.
            if (problem == null || (problem == RewardNotFound && CPH.TwitchGetRewards().Count > 0))
                continue;
            open.Add(RewardTitle(property.Name, (JObject)property.Value) + " (" + problem + ")");
        }
        return open;
    }

    private void ReportRewardFailures(List<string> failures, bool on)
    {
        if (failures.Count == 0)
            return;
        Say("rewardsFailed", new Dictionary<string, string>
        {
            { "state", on ? "on" : "off" },
            { "details", string.Join("; ", failures) },
        }, Twitch);
    }

    private Streamer.bot.Plugin.Interface.TwitchReward FindReward(string rewardId)
    {
        foreach (var reward in CPH.TwitchGetRewards())
            if (reward.Id == rewardId)
                return reward;
        return null;
    }

    private const string RewardNotFound = "not found on Twitch";

    private static bool InState(Streamer.bot.Plugin.Interface.TwitchReward reward, bool on, bool pause)
    {
        if (on)
            return reward.Enabled && !reward.Paused;
        return pause ? reward.Paused : !reward.Enabled;
    }

    // Turns one reward on, or off by pausing or disabling it, then checks Twitch actually made the
    // change: Streamer.bot's reward calls don't report failures. Returns null when it worked,
    // otherwise why not.
    private string SetRewardState(string rewardId, bool on, bool pause)
    {
        var reward = FindReward(rewardId);
        if (reward == null)
            return RewardNotFound;
        // Already as wanted (e.g. turned off by hand): fine even if Streamer.bot can't change it.
        if (InState(reward, on, pause))
            return null;
        if (!reward.IsOurs)
            return "made outside Streamer.bot, so Twitch won't let Streamer.bot change it; recreate it in Streamer.bot";
        try
        {
            if (on)
            {
                CPH.UnPauseReward(rewardId);
                CPH.EnableReward(rewardId);
            }
            else if (pause)
                CPH.PauseReward(rewardId);
            else
                CPH.DisableReward(rewardId);
        }
        catch (Exception e)
        {
            CPH.LogWarn("[W2P] Changing reward " + rewardId + " failed: " + e);
            return e.Message;
        }
        // Give Twitch a moment to apply it.
        for (int i = 0; i < 6; i++)
        {
            System.Threading.Thread.Sleep(500);
            reward = FindReward(rewardId);
            if (reward != null && InState(reward, on, pause))
                return null;
        }
        CPH.LogWarn("[W2P] Twitch didn't confirm reward " + rewardId + " is now " + (on ? "on" : pause ? "paused" : "disabled"));
        return "Twitch didn't confirm the change; check Streamer.bot is still connected to Twitch (Platforms > Twitch > Accounts)";
    }

    // ---------------------------------------------------------------- setup
    //
    // The "** W2P Setup" action runs SetupPrompt, then a Get Input dialog showing %w2pTitle%,
    // %w2pPrompt% and %w2pDefault%, then SetupAnswer. SetupAnswer saves the answer and starts
    // the action again for the next question until the streamer picks Done or cancels.
    // Where setup is up to is kept in a non-persisted global between runs.
    //
    // Every answer is saved as soon as it is given, so cancelling keeps the earlier answers and
    // drops only the question being cancelled. The exception is a new reward: it's added to the
    // config only once all its settings are answered, so leaving setup before that (0, Cancel, the
    // timeout or closing Streamer.bot) doesn't add it, and nothing turns it on later. A run that SetupAnswer didn't start (the test
    // trigger) always opens at the menu, so a cancel that stopped the action can't leave the next
    // setup halfway through.

    public bool SetupPrompt()
    {
        JObject config = LoadConfig();
        bool continuing = CPH.GetGlobalVar<bool>(SetupContinueVar, false);
        CPH.UnsetGlobalVar(SetupContinueVar, false);
        JObject state = continuing ? SetupState() : new JObject { ["step"] = "menu" };
        string step = (string)state["step"] ?? "menu";
        string title = "Workshop2Playlist setup";
        string prompt;
        string answer = "";

        switch (step)
        {
            case "add":
            {
                var list = new JArray();
                var lines = new StringBuilder("Pick the reward to use for track requests (number):\n\n");
                foreach (var reward in CPH.TwitchGetRewards())
                {
                    if (RewardConfig(config, reward.Id) != null)
                        continue;
                    list.Add(reward.Id);
                    lines.Append(list.Count).Append(". ").Append(reward.Title).Append(" (").Append(reward.Cost).Append(")");
                    if (!reward.IsOurs)
                        lines.Append("  [made outside Streamer.bot: refunds won't work, recreate it in Streamer.bot]");
                    if (!reward.InputRequired)
                        lines.Append("  [User Input Required is off]");
                    lines.Append("\n");
                }
                if (list.Count == 0)
                    lines.Append("No other rewards found. Create one in Platforms > Twitch > Channel Point Rewards first.\n");
                lines.Append("\nType 0 to go back.");
                state["list"] = list;
                prompt = lines.ToString();
                break;
            }
            case "edit":
            case "remove":
            {
                var list = new JArray();
                var lines = new StringBuilder(step == "edit"
                    ? "Which reward's settings do you want to change (number)?\n\n"
                    : "Which reward should stop taking track requests (number)? A Twitch reward is also disabled on Twitch.\n\n");
                foreach (var property in ((JObject)config["rewards"]).Properties())
                {
                    list.Add(property.Name);
                    lines.Append(list.Count).Append(". ").Append(RewardTitle(property.Name, (JObject)property.Value)).Append("\n");
                }
                if (list.Count == 0)
                    lines.Append("No rewards are set up yet.\n");
                lines.Append("\nType 0 to go back.");
                state["list"] = list;
                prompt = lines.ToString();
                break;
            }
            case "settings":
            {
                string rewardId = (string)state["rewardId"];
                JObject reward = SetupReward(config, state) ?? new JObject();
                title = "W2P setup: " + RewardTitle(rewardId, reward);
                string current = SettingsSummary(reward);
                prompt = "Settings for this reward:" + (current == "" ? " all default" : current) + "\n\n"
                         + "1. Default all (use the mod's settings)\n"
                         + "2. Choose each setting\n\nType 0 to go back without changing them.";
                // Pressing OK on a reward that has its own settings shouldn't clear them.
                answer = current == "" ? "1" : "2";
                break;
            }
            case "setting":
            {
                string rewardId = (string)state["rewardId"];
                JObject reward = SetupReward(config, state) ?? new JObject();
                RewardSetting setting = RewardSettings[(int)state["setting"]];
                title = "W2P setup: " + RewardTitle(rewardId, reward);
                string choices = setting.Kind == "bool" ? "yes / no"
                    : setting.Kind == "count" ? "a number"
                    : "seconds, m:ss or none";
                prompt = setting.Question + "\n\n" + choices + " / default (use the mod's setting)\nType 0 to go back without changing it.";
                answer = SettingText(setting, reward[setting.Key]);
                break;
            }
            case "addPlatform":
                prompt = "Which platform is the reward on (number)?\n\n1. Twitch\n2. Alt-Stream\n\nType 0 to go back.";
                break;
            case "altstreamChannel":
                prompt = "What's your Alt-Stream channel name, as in altstream.online/<name>? Your rewards are read from it.\n\n"
                         + "Type 0 to go back.";
                break;
            case "addAltstream":
            {
                List<AltstreamReward> found = AltstreamRewards((string)state["altstreamChannel"] ?? "");
                if (found != null)
                {
                    var list = new JArray();
                    var lines = new StringBuilder("Pick the reward to use for track requests (number), from Alt-Stream channel "
                                                  + (string)state["altstreamChannel"] + ":\n\n");
                    foreach (AltstreamReward reward in found)
                    {
                        if (AltstreamRewardKey(config, reward.Id, reward.Name) != null)
                            continue;
                        list.Add(new JObject { ["id"] = reward.Id, ["name"] = reward.Name });
                        lines.Append(list.Count).Append(". ").Append(reward.Name).Append(" (").Append(reward.Cost).Append(")");
                        if (!reward.InputRequired)
                            lines.Append("  [user input is off: turn it on on Alt-Stream]");
                        lines.Append("\n");
                    }
                    if (list.Count == 0)
                        lines.Append("No other rewards found.\n");
                    lines.Append("\nOnly rewards that are enabled on Alt-Stream are listed. While requests are off, "
                                 + "redeems are refunded: Streamer.bot can't turn Alt-Stream rewards on or off.\n\n"
                                 + "Type 0 to go back.");
                    state["altstreamList"] = list;
                    prompt = lines.ToString();
                    break;
                }
                // The list couldn't be read: ask for the name.
                state.Remove("altstreamList");
                prompt = "Couldn't read the rewards from Alt-Stream (the Streamer.bot log says why), so type the name of the Alt-Stream reward to use for track requests, exactly as it's "
                         + "named on Alt-Stream. Turn on its user input there, so viewers can type a link or name.\n\n"
                         + "Alt-Stream rewards can't be turned on or off from Streamer.bot: while requests are off, "
                         + "their redeems are refunded.\n\nType 0 to go back.";
                answer = unmatchedAltstreamReward;
                break;
            }
            case "platforms":
            {
                string notice = (string)state["notice"];
                state.Remove("notice");
                var lines = new StringBuilder();
                if (!string.IsNullOrEmpty(notice))
                    lines.Append(notice).Append("\n\n");
                lines.Append("Platforms that take track requests. Type a number to turn it on or off.\n\n");
                lines.Append("1. Twitch: ").Append(PlatformOn(config, Twitch) ? "on" : "off").Append("\n");
                lines.Append("2. Alt-Stream: ").Append(PlatformOn(config, Altstream) ? "on" : "off");
                if (!AltstreamInstalled())
                    lines.Append("  [Alt-Stream integration not found: install it first]");
                lines.Append("\n\nType 0 to go back.");
                prompt = lines.ToString();
                break;
            }
            case "button":
                prompt = "Stream Deck button id that shows the number of waiting requests.\n\n"
                         + "Type none to not update a Stream Deck button.\nType 0 to go back without changing it.";
                answer = (string)config["streamDeckButton"] ?? "";
                break;
            default:
            {
                // A note about the last answer (e.g. a removed reward), shown once.
                string notice = (string)state["notice"];
                state = new JObject { ["step"] = "menu" };
                var lines = new StringBuilder();
                if (!string.IsNullOrEmpty(notice))
                    lines.Append(notice).Append("\n\n");
                lines.Append("Zeepkist: ").Append(GameConnectionProblem() ?? "connected").Append("\n\n");
                lines.Append("Track request rewards:\n");
                var rewards = (JObject)config["rewards"];
                if (!rewards.HasValues)
                    lines.Append("  none yet\n");
                foreach (var property in rewards.Properties())
                    lines.Append("  ").Append(RewardTitle(property.Name, (JObject)property.Value)).Append(SettingsSummary((JObject)property.Value)).Append("\n");
                lines.Append("When requests are off, Twitch rewards are: ").Append((string)config["rewardMethod"] == "pause" ? "paused" : "disabled").Append("\n");
                lines.Append("Platforms: Twitch ").Append(PlatformOn(config, Twitch) ? "on" : "off")
                     .Append(", Alt-Stream ").Append(PlatformOn(config, Altstream) ? "on" : "off").Append("\n\n");
                lines.Append("1. Add a reward\n");
                lines.Append("2. Change a reward's settings\n");
                lines.Append("3. Remove a reward\n");
                lines.Append("4. Switch to ").Append((string)config["rewardMethod"] == "pause" ? "disabling" : "pausing").Append(" Twitch rewards when requests are off\n");
                lines.Append("5. Stream Deck queue count button\n");
                lines.Append("6. Platforms (Twitch, Alt-Stream)\n");
                lines.Append("7. Done\n\nType a number. Cancel also closes setup.");
                prompt = lines.ToString();
                break;
            }
        }

        SaveSetupState(state);
        CPH.SetArgument("w2pTitle", title);
        CPH.SetArgument("w2pPrompt", prompt);
        CPH.SetArgument("w2pDefault", answer);
        return true;
    }

    public bool SetupAnswer()
    {
        // Cancel or close ends setup; nothing more is saved.
        if (HasArg("success") && !ArgBool("success"))
        {
            EndSetup("Setup closed.");
            return true;
        }

        JObject config = LoadConfig();
        JObject state = SetupState();
        string step = (string)state["step"] ?? "menu";
        string input = Arg("w2pInput").Trim();
        string next = "menu";

        // The prompt this answers was shown too long ago (or its state is gone): the list it
        // showed may be out of date, so don't act on the answer, just show the menu again.
        if (step == "expired")
        {
            state = new JObject { ["step"] = "menu", ["notice"] = "Setup timed out, so that answer wasn't used." };
            SaveSetupState(state);
            CPH.SetGlobalVar(SetupContinueVar, true, false);
            CPH.RunAction(SetupAction, false);
            return true;
        }

        // Streamer.bot's input dialog treats an empty answer like Cancel, so "0" is the way back.
        // From a list or a setting it returns to the menu without changing anything. A new reward
        // whose settings weren't finished isn't added and stays closed.
        if (input == "0" && step != "menu")
        {
            var dropped = state["newReward"] as JObject;
            if (dropped != null)
            {
                string left = RewardTitle((string)state["rewardId"], dropped) + " wasn't added, because its settings weren't finished.";
                string problem = (string)state["notice"];
                state["notice"] = string.IsNullOrEmpty(problem) ? left : left + " " + problem;
                state.Remove("newReward");
            }
            state["step"] = "menu";
            SaveSetupState(state);
            CPH.SetGlobalVar(SetupContinueVar, true, false);
            CPH.RunAction(SetupAction, false);
            return true;
        }

        switch (step)
        {
            case "menu":
                switch (input)
                {
                    case "1":
                    {
                        bool twitch = PlatformOn(config, Twitch);
                        bool altstream = PlatformOn(config, Altstream);
                        if (twitch && altstream)
                            next = "addPlatform";
                        else if (altstream)
                            next = AddAltstreamStep(state);
                        else if (twitch)
                            next = "add";
                        else
                            state["notice"] = "Turn on a platform first (6).";
                        break;
                    }
                    case "2": next = "edit"; break;
                    case "3": next = "remove"; break;
                    case "4":
                        config["rewardMethod"] = (string)config["rewardMethod"] == "pause" ? "disable" : "pause";
                        SaveConfig(config);
                        break;
                    case "5": next = "button"; break;
                    case "6": next = "platforms"; break;
                    case "7":
                    case "":
                        EndSetup("Setup finished.");
                        return true;
                }
                break;
            case "addPlatform":
                next = input == "1" ? "add"
                    : input != "2" ? "addPlatform"
                    : AddAltstreamStep(state);
                break;
            case "altstreamChannel":
            {
                // A pasted channel address works too.
                string channel = input.TrimEnd('/');
                channel = channel.Substring(channel.LastIndexOf('/') + 1).TrimStart('@');
                next = "altstreamChannel";
                if (channel == "")
                    break;
                state["altstreamChannel"] = channel;
                next = "addAltstream";
                break;
            }
            case "addAltstream":
            {
                string name = input;
                string id = "";
                var list = state["altstreamList"] as JArray;
                if (list != null)
                {
                    int number;
                    if (!int.TryParse(input, out number) || number < 1 || number > list.Count)
                    {
                        next = "addAltstream"; // not on the list: ask again
                        break;
                    }
                    id = (string)list[number - 1]["id"];
                    name = (string)list[number - 1]["name"];
                    state.Remove("altstreamList");
                }
                if (name == "")
                {
                    next = "addAltstream";
                    break;
                }
                if (AltstreamRewardKey(config, id, name) != null)
                {
                    state["notice"] = name + " is already set up.";
                    break;
                }
                string key = AltstreamKeyPrefix + name.ToLowerInvariant();
                // Taken by a reward that had this name before it was renamed on Alt-Stream.
                if (RewardConfig(config, key) != null)
                    key += ":" + id;
                var added = new JObject { ["name"] = name };
                if (id != "")
                    added["rewardId"] = id;
                state["rewardId"] = key;
                state["newReward"] = added;
                next = "settings";
                if (RewardSettings.Length == 0)
                {
                    FinishReward(config, state);
                    next = "menu";
                }
                break;
            }
            case "platforms":
            {
                string platform = input == "1" ? Twitch : input == "2" ? Altstream : null;
                next = "platforms";
                if (platform == null)
                    break;
                bool on = !PlatformOn(config, platform);
                if (on && platform == Altstream && !AltstreamInstalled())
                {
                    state["notice"] = "The Alt-Stream integration isn't installed (no \"" + AltstreamApi + "\" action), so Alt-Stream stays off.";
                    break;
                }
                if (!on && platform == Twitch)
                {
                    // Nothing handles Twitch redeems once it's off, so its rewards are closed first.
                    // One that can't be closed keeps Twitch on, unless the streamer asks again.
                    bool anyway = (bool?)state["twitchOffAnyway"] == true;
                    state.Remove("twitchOffAnyway");
                    List<string> open = CloseTwitchRewards(config);
                    if (open.Count > 0 && !anyway)
                    {
                        state["twitchOffAnyway"] = true;
                        state["notice"] = "Twitch is still on, because these rewards couldn't be closed: " + string.Join("; ", open)
                                          + ". Turn them off on Twitch, then type 1 again. Typing 1 again turns Twitch off here "
                                          + "either way, and redeems of a reward that's still open won't be added or refunded.";
                        break;
                    }
                    state["notice"] = "Twitch is off" + (open.Count > 0 ? "." : ", and its track request rewards are closed.");
                }
                config["platforms"][platform] = on;
                SaveConfig(config);
                ApplyPlatforms(config);
                if (!on && platform == Altstream)
                    state["notice"] = "Alt-Stream is off. Turn your track request reward off on Alt-Stream too: it can't be "
                                      + "turned off from here, and its redeems are no longer added or refunded.";
                if (on && platform == Twitch)
                    state["notice"] = "Twitch is on. Use !ttr to open its track request rewards.";
                if (on && platform == Altstream)
                    state["notice"] = "Alt-Stream is on, with its chat commands. Add your Alt-Stream reward with 1 in the menu.";
                break;
            }
            case "add":
            case "edit":
            case "remove":
            {
                string rewardId = PickFromList(state, input);
                if (rewardId == null)
                    break;
                var rewards = (JObject)config["rewards"];
                if (step == "remove" && IsAltstreamKey(rewardId))
                {
                    // Alt-Stream rewards can't be turned off from here.
                    string title = RewardTitle(rewardId, RewardConfig(config, rewardId));
                    rewards.Remove(rewardId);
                    SaveConfig(config);
                    state["notice"] = "Removed " + title + ". Turn it off or delete it on Alt-Stream: its redeems "
                                      + "are no longer handled here.";
                    break;
                }
                if (step == "remove")
                {
                    // Disable the reward on Twitch first, so it's gone from the channel: otherwise
                    // viewers could still redeem it with nothing here to add or refund their request.
                    // (Rewards can't be deleted from C#; it stays in Streamer.bot to re-add or delete.)
                    string title = RewardTitle(rewardId, RewardConfig(config, rewardId));
                    string problem = SetRewardState(rewardId, false, false);
                    // Deleted on Twitch: nothing left to turn off. Only trusted when Streamer.bot
                    // does see other rewards, so a lost Twitch connection doesn't count as deleted.
                    if (problem == RewardNotFound && CPH.TwitchGetRewards().Count > 0)
                    {
                        rewards.Remove(rewardId);
                        SaveConfig(config);
                        state["notice"] = "Removed " + title + ". It no longer exists on Twitch.";
                        break;
                    }
                    if (problem != null)
                    {
                        state["notice"] = "Couldn't disable " + title + " on Twitch (" + problem
                                          + "), so it was kept. Disable it on Twitch first, then remove it here.";
                        break;
                    }
                    rewards.Remove(rewardId);
                    SaveConfig(config);
                    state["notice"] = "Removed " + title + ". It's now disabled on Twitch; delete it in "
                                      + "Streamer.bot if you don't need it anymore.";
                    break;
                }
                state["rewardId"] = rewardId;
                next = RewardSettings.Length > 0 ? "settings" : "menu";
                if (step == "add")
                {
                    // Keep the new reward closed while its settings are asked, so nobody redeems it
                    // before it's added; it opens (if requests are on) once they're answered.
                    bool pause = (string)config["rewardMethod"] == "pause";
                    var added = new JObject { ["name"] = LiveRewardTitle(rewardId) };
                    state["newReward"] = added;
                    string problem = SetRewardState(rewardId, false, pause);
                    if (problem != null)
                        state["notice"] = "Couldn't " + (pause ? "pause" : "disable") + " " + RewardTitle(rewardId, added)
                                          + " on Twitch while setting it up (" + problem + ").";
                    if (next == "menu")
                        FinishReward(config, state);
                }
                break;
            }
            case "settings":
            {
                JObject reward = SetupReward(config, state);
                if (reward == null)
                    break;
                if (input == "2")
                {
                    state["setting"] = 0;
                    next = "setting";
                    break;
                }
                if (input != "1" && !IsDefault(input))
                {
                    next = "settings"; // not understood: ask again
                    break;
                }
                foreach (RewardSetting setting in RewardSettings)
                    reward.Remove(setting.Key);
                FinishReward(config, state);
                break;
            }
            case "setting":
            {
                JObject reward = SetupReward(config, state);
                int index = (int)state["setting"];
                if (reward != null)
                {
                    RewardSetting setting = RewardSettings[index];
                    JToken value = ParseSetting(setting, input);
                    if (value == null && !IsDefault(input))
                    {
                        next = "setting"; // not understood: ask again
                        break;
                    }
                    if (value == null)
                        reward.Remove(setting.Key);
                    else
                        reward[setting.Key] = value;
                    if (state["newReward"] == null)
                        SaveConfig(config);
                }
                if (reward != null && index + 1 < RewardSettings.Length)
                {
                    state["setting"] = index + 1;
                    next = "setting";
                }
                else if (reward != null)
                    FinishReward(config, state);
                break;
            }
            case "button":
                config["streamDeckButton"] = input.ToLowerInvariant() == "none" ? "" : input;
                SaveConfig(config);
                break;
        }

        state["step"] = next;
        SaveSetupState(state);
        CPH.SetGlobalVar(SetupContinueVar, true, false);
        CPH.RunAction(SetupAction, false);
        return true;
    }

    // The reward setup is asking about: a new one that isn't in the config yet, or a saved one.
    private static JObject SetupReward(JObject config, JObject state)
    {
        return state["newReward"] as JObject ?? RewardConfig(config, (string)state["rewardId"]);
    }

    // Saves a reward whose settings are all answered. A new one is added to the config here, and
    // only then turned on (if requests are on).
    private void FinishReward(JObject config, JObject state)
    {
        string rewardId = (string)state["rewardId"];
        var added = state["newReward"] as JObject;
        if (added != null)
        {
            state.Remove("newReward");
            ((JObject)config["rewards"])[rewardId] = added;
        }
        SaveConfig(config);
        if (added == null)
            return;
        string problem = (string)state["notice"];
        state["notice"] = "Added " + RewardTitle(rewardId, added) + "." + (string.IsNullOrEmpty(problem) ? "" : " " + problem);
        if (!IsAltstreamKey(rewardId))
            MatchOtherRewards(config, rewardId, state);
    }

    // A newly added reward, once its settings are saved: on if requests are on (any other W2P
    // reward is usable), otherwise left paused or disabled like the rest.
    private void MatchOtherRewards(JObject config, string rewardId, JObject state)
    {
        if (!RequestsAreOn(config, rewardId))
            return;
        string problem = SetRewardState(rewardId, true, (string)config["rewardMethod"] == "pause");
        if (problem != null)
            state["notice"] = "Couldn't turn " + RewardTitle(rewardId, RewardConfig(config, rewardId))
                              + " on to match the other rewards (" + problem + "). Use !ttr to turn requests off and on again.";
    }

    private void EndSetup(string message)
    {
        // Again on the way out: when setup runs straight after an import, Streamer.bot may still be
        // applying the import's on/off states while it's open.
        ApplyPlatforms(LoadConfig());
        CPH.UnsetGlobalVar(SetupStateVar, false);
        CPH.UnsetGlobalVar(SetupContinueVar, false);
        CPH.LogInfo("[W2P] " + message + " Config: " + LoadConfig().ToString(Formatting.None));
    }

    private JObject SetupState()
    {
        string json = CPH.GetGlobalVar<string>(SetupStateVar, false);
        // "expired" opens the menu like an unknown step, and SetupAnswer won't act on its answer.
        if (string.IsNullOrEmpty(json))
            return new JObject { ["step"] = "expired" };
        try
        {
            var state = JObject.Parse(json);
            // A setup left open for a long time starts over at the menu. JObject.Parse has already
            // turned the time into a DateTime in UTC; reading it as text would lose that it's UTC.
            JToken time = state["time"];
            if (time == null || time.Type != JTokenType.Date
                || DateTime.UtcNow - ((DateTime)time).ToUniversalTime() > TimeSpan.FromMinutes(15))
                return new JObject { ["step"] = "expired" };
            return state;
        }
        catch (JsonException)
        {
            return new JObject { ["step"] = "expired" };
        }
    }

    private void SaveSetupState(JObject state)
    {
        state["time"] = DateTime.UtcNow.ToString("o");
        CPH.SetGlobalVar(SetupStateVar, state.ToString(Formatting.None), false);
    }

    private static string PickFromList(JObject state, string input)
    {
        var list = state["list"] as JArray;
        int number;
        if (list == null || !int.TryParse(input, out number) || number < 1 || number > list.Count)
            return null;
        return (string)list[number - 1];
    }

    private static bool? ParseYesNo(string input)
    {
        switch (input.ToLowerInvariant())
        {
            case "yes": case "y": case "true": case "on":
                return true;
            case "no": case "n": case "false": case "off":
                return false;
            default:
                return null;
        }
    }

    // The answer for a setting as a value to save, or null if it isn't one.
    private static JToken ParseSetting(RewardSetting setting, string input)
    {
        if (setting.Kind == "bool")
        {
            bool? yes = ParseYesNo(input);
            return yes == null ? null : new JValue(yes.Value);
        }
        if (setting.Kind == "count")
        {
            int count;
            return int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count >= 1 && count <= 100
                ? new JValue(count)
                : null;
        }
        // "time": seconds or m:ss, or none (no limit; overrides a limit set in the mod).
        string text = input.Trim().ToLowerInvariant();
        if (text == "none" || text == "no")
            return new JValue(0);
        int minutes = 0;
        int colon = text.IndexOf(':');
        if (colon >= 0)
        {
            if (!int.TryParse(text.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
                return null;
            text = text.Substring(colon + 1);
        }
        double seconds;
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds)
            || (colon >= 0 && seconds >= 60))
            return null;
        double total = minutes * 60 + seconds;
        return total > 0 && total <= 3600 ? new JValue(total) : null;
    }

    // A saved setting as setup shows it (and offers it as the answer).
    private static string SettingText(RewardSetting setting, JToken value)
    {
        if (value == null || value.Type == JTokenType.Null)
            return "default";
        if (setting.Kind == "bool")
            return (bool)value ? "yes" : "no";
        if (setting.Kind == "time")
        {
            double seconds = (double)value;
            if (seconds <= 0)
                return "none";
            int minutes = (int)(seconds / 60);
            double rest = seconds - minutes * 60;
            return minutes > 0
                ? minutes + ":" + rest.ToString("00.###", CultureInfo.InvariantCulture)
                : rest.ToString("0.###", CultureInfo.InvariantCulture);
        }
        return value.ToString();
    }

    private static bool IsDefault(string input)
    {
        string value = input.ToLowerInvariant();
        return value == "default" || value == "d";
    }

    private static string SettingsSummary(JObject reward)
    {
        var parts = new List<string>();
        foreach (RewardSetting setting in RewardSettings)
        {
            JToken value = reward[setting.Key];
            if (value != null && value.Type != JTokenType.Null)
                parts.Add(setting.Key + "=" + SettingText(setting, value));
        }
        return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
    }

    private string RewardTitle(string rewardId, JObject reward)
    {
        if (IsAltstreamKey(rewardId))
            return FirstNonEmpty((string)reward?["name"], rewardId.Substring(AltstreamKeyPrefix.Length)) + " (Alt-Stream)";
        return FirstNonEmpty((string)reward?["name"], LiveRewardTitle(rewardId), rewardId);
    }

    private string LiveRewardTitle(string rewardId)
    {
        if (IsAltstreamKey(rewardId))
            return "";
        foreach (var reward in CPH.TwitchGetRewards())
            if (reward.Id == rewardId)
                return reward.Title;
        return "";
    }

    // ---------------------------------------------------------------- config

    // {
    //   "version": 2,
    //   "rewardMethod": "pause" | "disable",
    //   "rewards": { "<reward id>": { "name": "...", "randomPack": true, "allowPacks": false,
    //                                 "maxTracks": 3, "maxAuthorTimeSec": 90 },
    //                "altstream:<name>": { "name": "...", "rewardId": "<id, if known>", ... } },
    //   "platforms": { "twitch": true, "altstream": false },
    //   "requestsOn": false,
    //   "messages": { "<message key>": "custom text" },
    //   "streamDeckButton": "<button id>"
    // }
    private JObject LoadConfig()
    {
        JObject config = null;
        string json = CPH.GetGlobalVar<string>(ConfigVar, true);
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                config = JObject.Parse(json);
            }
            catch (JsonException e)
            {
                CPH.LogError("[W2P] w2p_config is not valid JSON, starting from defaults: " + e.Message);
            }
        }

        if (config == null)
            config = MigrateOldSettings();

        if (config["version"] == null) config["version"] = 2;
        if (config["rewardMethod"] == null) config["rewardMethod"] = "disable";
        if (!(config["rewards"] is JObject)) config["rewards"] = new JObject();
        if (!(config["messages"] is JObject)) config["messages"] = new JObject();
        if (!(config["platforms"] is JObject)) config["platforms"] = new JObject();
        if (config["platforms"][Twitch] == null) config["platforms"][Twitch] = true;
        if (config["platforms"][Altstream] == null) config["platforms"][Altstream] = false;
        if (config["requestsOn"] == null) config["requestsOn"] = false;
        if (config["streamDeckButton"] == null) config["streamDeckButton"] = "3EVAPAWvhyYBBQ8VISPAg";
        config.Remove("modPort"); // the UDP port, before 1.6.0
        return config;
    }

    // Settings from the earlier Streamer.bot import (one reward id and the pause/disable choice).
    private JObject MigrateOldSettings()
    {
        var config = new JObject { ["rewards"] = new JObject() };
        string oldMethod = CPH.GetGlobalVar<string>("w2p_reward_method", true);
        config["rewardMethod"] = oldMethod == "pause" ? "pause" : "disable";
        string oldReward = CPH.GetGlobalVar<string>("w2p_reward_id_track", true);
        if (!string.IsNullOrEmpty(oldReward))
            ((JObject)config["rewards"])[oldReward] = new JObject { ["name"] = "" };
        return config;
    }

    private void SaveConfig(JObject config)
    {
        CPH.SetGlobalVar(ConfigVar, config.ToString(Formatting.None), true);
    }

    private static JObject RewardConfig(JObject config, string rewardId)
    {
        if (string.IsNullOrEmpty(rewardId))
            return null;
        return ((JObject)config["rewards"])[rewardId] as JObject;
    }

    // ---------------------------------------------------------------- helpers

    private const int MaxQueryLength = 30;
    private const int MaxExampleName = 30;
    private const int MaxExampleAuthor = 25;
    private const int MaxExamples = 2;

    // Cuts text to at most max characters, ending in "..." when it was cut.
    private static string Shorten(string text, int max)
    {
        text = (text ?? "").Trim();
        return text.Length <= max ? text : text.Substring(0, max - 3).TrimEnd() + "...";
    }

    // The mod sends up to three "Name by Author" examples joined with "; ": keep two, with the
    // name and author shortened separately so the author (what viewers add to narrow it down)
    // always shows.
    private static string ShortExamples(string examples)
    {
        var kept = new List<string>();
        foreach (string example in examples.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (kept.Count == MaxExamples)
                break;
            int by = example.LastIndexOf(" by ", StringComparison.Ordinal);
            kept.Add(by < 0
                ? Shorten(example, MaxExampleName)
                : Shorten(example.Substring(0, by), MaxExampleName) + " by " + Shorten(example.Substring(by + 4), MaxExampleAuthor));
        }
        return string.Join("; ", kept);
    }

    // Sends a chat message to one platform's chat, or with platform null (an announcement) to
    // every platform that's turned on. A finished text (the mod's reply) is posted as it is, unless
    // the streamer has their own wording for this message.
    private void Say(string key, Dictionary<string, string> values, string platform = null, string finished = "")
    {
        JObject config = LoadConfig();
        string text = (string)config["messages"][key];
        bool useFinished = string.IsNullOrEmpty(text) && finished != "";
        if (useFinished)
            text = finished;
        else if (string.IsNullOrEmpty(text) && !DefaultMessages.TryGetValue(key, out text))
            return;
        if (values != null && !useFinished)
            foreach (var pair in values)
                text = text.Replace("{" + pair.Key + "}", pair.Value);
        if (platform == null || platform == Twitch)
        {
            if (platform == Twitch || PlatformOn(config, Twitch))
                CPH.SendMessage(text, true, true);
        }
        if (platform == Altstream || (platform == null && PlatformOn(config, Altstream)))
            AltstreamCall("SendChatMessage", new Dictionary<string, object> { { "Message", text }, { "ReplyTo", "" } });
    }

    // ---------------------------------------------------------------- platforms

    // Which platform a request came from, by the "source" the mod sends back.
    private static string SourcePlatform(string source)
    {
        return source == AltstreamRewardSource || source == AltstreamCommandSource ? Altstream : Twitch;
    }

    private static bool PlatformOn(JObject config, string platform)
    {
        return (bool?)config["platforms"]?[platform] == true;
    }

    private bool AltstreamInstalled()
    {
        return CPH.ActionExists(AltstreamApi);
    }

    // Turns each platform's actions on or off to match w2p_config. Optional ones are only turned off.
    private void ApplyPlatforms(JObject config)
    {
        foreach (var pair in PlatformActions)
        {
            bool on = PlatformOn(config, pair.Key);
            foreach (PlatformAction action in pair.Value)
            {
                if (on && action.Optional)
                    continue;
                try
                {
                    if (on)
                        CPH.EnableActionById(action.Id);
                    else
                        CPH.DisableActionById(action.Id);
                    CPH.LogInfo("[W2P] Turned " + (on ? "on " : "off ") + action.Name);
                }
                catch (Exception e)
                {
                    CPH.LogWarn("[W2P] Couldn't turn " + (on ? "on " : "off ") + action.Name + ": " + e.Message);
                }
            }
        }
    }

    private class AltstreamReward
    {
        public string Id;
        public string Name;
        public int Cost;
        public bool InputRequired;
    }

    // The setup step for adding an Alt-Stream reward: asks for the channel if it isn't known.
    private string AddAltstreamStep(JObject state)
    {
        string channel = AltstreamChannel();
        state["altstreamChannel"] = channel;
        return channel == "" ? "altstreamChannel" : "addAltstream";
    }

    // The streamer's Alt-Stream channel name, from the integration. "" if it doesn't say.
    private string AltstreamChannel()
    {
        // The integration answers by setting the action's arguments.
        CPH.SetArgument("Username", "");
        object channel;
        if (AltstreamCall("GetBroadcasterInfo", new Dictionary<string, object>()) && CPH.TryGetArg("Username", out channel))
            return (channel as string ?? "").Trim();
        return "";
    }

    // The channel's enabled rewards, from Alt-Stream's public API (no login or token needed).
    // Null if they couldn't be read.
    private List<AltstreamReward> AltstreamRewards(string channel)
    {
        if (channel == "")
            return null;
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(
                "https://altstream.online/api/v1/channels/" + Uri.EscapeDataString(channel) + "/rewards");
            request.UserAgent = "Workshop2Playlist";
            request.Timeout = 10000;
            request.ReadWriteTimeout = 10000;
            string json;
            using (var response = request.GetResponse())
            using (var reader = new System.IO.StreamReader(response.GetResponseStream(), Encoding.UTF8))
                json = reader.ReadToEnd();

            var rewards = new List<AltstreamReward>();
            foreach (JToken reward in (JArray)JObject.Parse(json)["data"]["rewards"])
            {
                // "Highlight my message" rewards don't arrive as redeems.
                if ((bool?)reward["isHighlight"] == true)
                    continue;
                rewards.Add(new AltstreamReward
                {
                    Id = (string)reward["id"] ?? "",
                    Name = ((string)reward["name"] ?? "").Trim(),
                    Cost = (int?)reward["cost"] ?? 0,
                    InputRequired = (bool?)reward["requireUserInput"] != false,
                });
            }
            CPH.LogInfo("[W2P] Read " + rewards.Count + " Alt-Stream rewards.");
            return rewards;
        }
        catch (Exception e)
        {
            CPH.LogWarn("[W2P] Reading the rewards of Alt-Stream channel \"" + channel + "\" failed: " + e);
            return null;
        }
    }

    // Fulfils (or refunds) an Alt-Stream redemption. True only if the integration says it worked:
    // the call itself also succeeds when Alt-Stream refused or couldn't be reached.
    private bool AltstreamRedemption(string redemptionId, bool fulfil)
    {
        string method = fulfil ? "RewardFulfill" : "RewardRefund";
        // Held until the answer is read, so another call can't change it in between.
        lock (AltstreamLock)
        {
            object success;
            bool confirmed = false;
            // "Success" is cleared first, so an earlier call's answer isn't taken for this one's.
            if (AltstreamCall(method, new Dictionary<string, object> { { "RedemptionId", redemptionId }, { "Success", "" } })
                && CPH.TryGetArg("Success", out success))
                bool.TryParse(Convert.ToString(success, CultureInfo.InvariantCulture), out confirmed);
            if (!confirmed)
                CPH.LogWarn("[W2P] Alt-Stream didn't confirm " + method + " for redemption " + redemptionId
                            + "; check it in the Alt-Stream redemption queue");
            return confirmed;
        }
    }

    private static readonly object AltstreamLock = new object();

    // Runs one of the Alt-Stream integration's methods. They read their input from the action's
    // arguments, so those are set first (one call at a time, so calls can't mix them up).
    private bool AltstreamCall(string method, Dictionary<string, object> arguments)
    {
        try
        {
            if (!AltstreamInstalled())
            {
                CPH.LogWarn("[W2P] Alt-Stream: the \"" + AltstreamApi + "\" action is missing, so " + method + " wasn't run. Is the Alt-Stream integration installed?");
                return false;
            }
            lock (AltstreamLock)
            {
                foreach (var pair in arguments)
                {
                    args[pair.Key] = pair.Value;
                    CPH.SetArgument(pair.Key, pair.Value);
                }
                return CPH.ExecuteMethod(AltstreamApi, method);
            }
        }
        catch (Exception e)
        {
            CPH.LogWarn("[W2P] Alt-Stream " + method + " failed: " + e);
            return false;
        }
    }

    private bool HasArg(string name)
    {
        return args.ContainsKey(name) && args[name] != null;
    }

    private string Arg(string name)
    {
        // Invariant, so numbers (e.g. authorTime) read the same whatever the PC's culture.
        return HasArg(name) ? Convert.ToString(args[name], CultureInfo.InvariantCulture) : "";
    }

    private bool ArgBool(string name)
    {
        bool value;
        return bool.TryParse(Arg(name), out value) && value;
    }

    private int ArgInt(string name, int fallback)
    {
        int value;
        return int.TryParse(Arg(name), out value) ? value : fallback;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
            if (!string.IsNullOrEmpty(value))
                return value;
        return "";
    }
}
