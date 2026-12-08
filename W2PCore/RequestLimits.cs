using System;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Workshop2Playlist;

/// <summary>
/// Per-reward limits on what a request may add: packs, and the author medal time.
/// </summary>
internal static class RequestLimits
{
    /// <summary>
    /// Checks the levels the backend returned for a request against the limits. Tracks of a pack
    /// that are over the author-time limit are left out. Returns true when the request has to be
    /// refused, with the reason and its details set on <paramref name="argsObj"/> for Streamer.bot.
    /// </summary>
    /// <param name="allowPacks">False refuses a link to a workshop item with more than one track.</param>
    /// <param name="maxAuthorTime">Longest author time allowed, in seconds; 0 or less = no limit.
    /// A track whose author time isn't known (only SteamCMD knew it) is let through.</param>
    /// <param name="message">Why the request was refused, for the log and the on-screen message.</param>
    public static bool Refuse(JArray levels, bool allowPacks, double maxAuthorTime, JObject argsObj, out string message)
    {
        message = null;
        if (!allowPacks && levels.Count > 1)
        {
            argsObj["reason"] = "packNotAllowed";
            argsObj["count"] = levels.Count;
            message = $"Packs aren't allowed for this request ({levels.Count} tracks)";
            return true;
        }

        if (maxAuthorTime <= 0)
            return false;

        double? shortestTooLong = null;
        for (int i = levels.Count - 1; i >= 0; i--)
        {
            double? authorTime = AuthorTime(levels[i]);
            if (authorTime == null || authorTime.Value <= maxAuthorTime)
                continue;
            shortestTooLong = Math.Min(shortestTooLong ?? double.MaxValue, authorTime.Value);
            Utilities.Log($"Leaving out {levels[i]["Name"]}: author time {FormatTime(authorTime.Value)} is over {FormatTime(maxAuthorTime)}", Utilities.LogLevel.Info);
            levels.RemoveAt(i);
        }
        if (levels.Count > 0 || shortestTooLong == null)
            return false;

        argsObj["reason"] = "tooLong";
        argsObj["authorTime"] = shortestTooLong.Value;
        argsObj["authorTimeText"] = FormatTime(shortestTooLong.Value);
        argsObj["maxAuthorTime"] = maxAuthorTime;
        argsObj["maxAuthorTimeText"] = FormatTime(maxAuthorTime);
        message = $"Author time {FormatTime(shortestTooLong.Value)} is over the {FormatTime(maxAuthorTime)} limit";
        return true;
    }

    private static double? AuthorTime(JToken level)
    {
        JToken time = level?["AuthorTime"];
        return time != null && (time.Type is JTokenType.Float or JTokenType.Integer) && (double)time > 0
            ? (double)time
            : null;
    }

    /// <summary>Seconds as m:ss, with up to three decimals when it isn't whole (e.g. 0:55.546).</summary>
    public static string FormatTime(double seconds)
    {
        int minutes = (int)(seconds / 60);
        double rest = Math.Round(seconds - minutes * 60, 3);
        if (rest >= 60)
        {
            minutes++;
            rest -= 60;
        }
        string secondsText = rest.ToString(rest == Math.Floor(rest) ? "00" : "00.###", CultureInfo.InvariantCulture);
        return $"{minutes}:{secondsText}";
    }
}
