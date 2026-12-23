using System.Collections.Generic;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Workshop2Playlist;

/// <summary>
/// Who made a request and how to report back on it.
/// </summary>
public class RequestInfo
{
    // Name shown in messages.
    public string User = "";
    // Identifies the user for the per-user limit: the Twitch user id when Streamer.bot sends one
    // (stable across renames), otherwise the name.
    public string UserKey = "";
    public string RewardId = "";
    public string RedemptionId = "";
    // reward, tip or command; "" when the request didn't come from Streamer.bot protocol v2.
    public string Source = "";
    // Streamer.bot message version: 1 = the original addWorkshopItem payload, 2 = addRequest.
    public int Version = 1;
    // Per-request overrides (a Streamer.bot reward's settings); null uses the config setting.
    // "Random pack selection".
    public bool? RandomPack;
    // "Max tracks per pack" (1 or more).
    public int? MaxTracks;
    // "Max author time" in seconds; 0 = no limit.
    public double? MaxAuthorTimeSec;
    // "Allow packs": false refuses Steam links to workshop items with more than one track.
    public bool? AllowPacks;

    // v1 only reported reward redemptions; v2 reports every request that has a user, and
    // Streamer.bot decides whether there is anything to refund.
    public bool ReportsBack => User != ""
                               && (Version >= 2 || (RewardId != "" && RedemptionId != ""));

    public static RequestInfo Local(string user = "", string rewardId = "", string redemptionId = "", bool? randomPack = null)
    {
        user ??= "";
        return new RequestInfo
        {
            User = user,
            UserKey = user,
            RewardId = rewardId ?? "",
            RedemptionId = redemptionId ?? "",
            RandomPack = randomPack
        };
    }

    /// <summary>
    /// Reads a Streamer.bot request. v1: user is the display name. v2: user is
    /// { id, login, name } and per-reward settings come in "options".
    /// </summary>
    public static RequestInfo FromStreamerbot(JObject payload)
    {
        var info = new RequestInfo
        {
            Version = payload["v"]?.Type == JTokenType.Integer ? (int)payload["v"] : 1,
            RewardId = payload["rewardId"]?.ToString() ?? "",
            RedemptionId = payload["redemptionId"]?.ToString() ?? "",
            Source = payload["source"]?.ToString() ?? ""
        };

        if (payload["user"] is JObject user)
        {
            string login = user["login"]?.ToString() ?? "";
            info.User = FirstNonEmpty(user["name"]?.ToString(), login);
            info.UserKey = FirstNonEmpty(user["id"]?.ToString(), login, info.User);
        }
        else
        {
            info.User = payload["user"]?.ToString() ?? "";
            info.UserKey = info.User;
        }

        if (payload["options"] is JObject options)
        {
            info.RandomPack = ReadBool(options["randomPack"]);
            info.AllowPacks = ReadBool(options["allowPacks"]);
            double? maxTracks = ReadNumber(options["maxTracks"]);
            if (maxTracks >= 1)
                info.MaxTracks = (int)System.Math.Min(maxTracks.Value, int.MaxValue);
            double? maxAuthorTime = ReadNumber(options["maxAuthorTimeSec"]);
            if (maxAuthorTime >= 0)
                info.MaxAuthorTimeSec = maxAuthorTime;
        }

        return info;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
            if (!string.IsNullOrEmpty(value))
                return value;
        return "";
    }

    private static bool? ReadBool(JToken token)
    {
        if (token == null || token.Type == JTokenType.Null)
            return null;
        if (token.Type == JTokenType.Boolean)
            return (bool)token;
        return bool.TryParse(token.ToString(), out bool value) ? value : null;
    }

    private static double? ReadNumber(JToken token)
    {
        if (token == null || token.Type == JTokenType.Null)
            return null;
        if (token.Type is JTokenType.Integer or JTokenType.Float)
            return (double)token;
        return double.TryParse(token.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : null;
    }

    private static readonly Regex SteamWorkshopLink = new Regex(
        // The id has to be in the query: [^\s#] stops at a fragment, so "#?id=1" doesn't count.
        @"https?://(?:www\.)?steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/[^\s#]*?[?&]id=(\d+)",
        RegexOptions.IgnoreCase);

    // zeepki.st workshop pages (single uploads and packs): the number is the Steam Workshop id.
    private static readonly Regex ZeepkistWorkshopLink = new Regex(
        @"https?://(?:www\.)?zeepki\.st/workshop/(\d{1,20})(?![0-9a-z])",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds a Steam Workshop link, or a zeepki.st link to a workshop item, anywhere in what the
    /// viewer typed and returns it as a standard Steam link, or null if there is none.
    /// </summary>
    public static string FindWorkshopUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        Match match = SteamWorkshopLink.Match(text);
        if (!match.Success)
            match = ZeepkistWorkshopLink.Match(text);
        return match.Success
            ? $"https://steamcommunity.com/sharedfiles/filedetails/?id={match.Groups[1].Value}"
            : null;
    }

    // zeepki.st level pages: the id is the level's xxHash (32 hex digits).
    private static readonly Regex ZeepkistLevelLink = new Regex(
        @"https?://(?:www\.)?zeepki\.st/level/([0-9a-f]{32})(?![0-9a-z])",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds a zeepki.st level link anywhere in what the viewer typed and returns the level's id
    /// (upper case, as zeepki.st shows it), or null if there is none.
    /// </summary>
    public static string FindLevelHash(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        Match match = ZeepkistLevelLink.Match(text);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// True if the text has links to more than one item. The same item twice counts once, also as
    /// a Steam link and a zeepki.st workshop link.
    /// </summary>
    public static bool HasSeveralLinks(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var targets = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (Regex link in new[] { SteamWorkshopLink, ZeepkistWorkshopLink, ZeepkistLevelLink })
            foreach (Match match in link.Matches(text))
                targets.Add((link == ZeepkistLevelLink ? "level " : "workshop ") + match.Groups[1].Value);
        return targets.Count > 1;
    }

    public static string LevelUrl(string levelHash) => "https://zeepki.st/level/" + levelHash;

    private static readonly Regex Whitespace = new Regex(@"\s+");

    /// <summary>
    /// What the viewer typed as a search (a track name, "name by author" or "by author"), on one
    /// line with single spaces, or null if it's empty or looks like a link the mod doesn't know.
    /// The backend does the matching.
    /// </summary>
    public static string SearchText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string search = Whitespace.Replace(text, " ").Trim();
        if (search.IndexOf("://", System.StringComparison.Ordinal) >= 0
            || search.IndexOf("steamcommunity.com", System.StringComparison.OrdinalIgnoreCase) >= 0
            || search.IndexOf("zeepki.st", System.StringComparison.OrdinalIgnoreCase) >= 0)
            return null;
        return search.Length > 100 ? search.Substring(0, 100) : search;
    }
}
