using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Workshop2Playlist;

/// <summary>
/// The chat reply to a request, sent finished with its result ("chatReply"), so new or changed
/// wording only needs a mod update. Streamer.bot posts it and adds whether the viewer was
/// refunded, which only it knows.
/// </summary>
internal static class ChatReplies
{
    // Search text and examples are cut short so a reply stays readable in chat.
    private const int MaxQueryLength = 30;
    private const int MaxExampleName = 30;
    private const int MaxExampleAuthor = 25;
    private const int MaxExamples = 2;

    /// <param name="args">The W2PHandleRedmptionStatus arguments, with the result filled in.</param>
    public static string For(JObject args)
    {
        string Arg(string name) => args[name]?.ToString() ?? "";
        string Or(string value, string fallback) => value != "" ? value : fallback;

        string query = Shorten(Arg("query"), MaxQueryLength);
        string searched = query != "" ? $"\"{query}\"" : "that track";
        string id = Or(Arg("id"), Arg("workshopId"));
        if (id != "")
            id = $" (ID {id})";
        return $"@{Arg("user")} " + Text();

        string Text()
        {
            if (args["status"]?.Type == JTokenType.Boolean && (bool)args["status"])
            {
                string author = Or(Arg("author"), "unknown");
                return args["count"]?.Type == JTokenType.Integer && (int)args["count"] > 1
                    ? $"Thanks! {Arg("count")} tracks by {author} have been added."
                    : $"Thanks! {Or(Arg("trackName"), "your track")} by {author} has been added.";
            }
            return Arg("reason") switch
            {
                "duplicate" => "That track is already on the playlist.",
                "limit" => "You already have the most requests allowed waiting.",
                "lobby" => "The host left the lobby before your request was added.",
                "offline" => "Track requests can't be added right now.",
                "invalid" => "Send a Steam Workshop or zeepki.st link, or a track name (add \"by <author>\" to narrow it down).",
                "linkOnly" => "Send a Steam Workshop or zeepki.st link.",
                "multipleLinks" => "Send only one link per request.",
                "tooShort" => $"{searched} is too short to search for. Use at least 3 characters of a track name, or a link.",
                "notFound" => $"Couldn't find {searched}{id}.",
                "ambiguous" => $"{Or(Arg("matches"), "Several")} tracks match {searched}, e.g. {ShortExamples(Arg("examples"))}. "
                               + "Please be more specific: add \"by <author>\" or use a zeepki.st link.",
                "tooLong" => $"That track's author time is {Arg("authorTimeText")}, longer than this reward allows ({Arg("maxAuthorTimeText")}).",
                "packNotAllowed" => $"This reward only takes single tracks, and that link is a pack of {Arg("count")}. "
                                    + "To request one track from it, use its zeepki.st level link or its name.",
                _ => $"There was a problem adding your request{id}."
            };
        }
    }

    // Cuts text to at most max characters, ending in "..." when it was cut.
    private static string Shorten(string text, int max)
    {
        text = text.Trim();
        return text.Length <= max ? text : text.Substring(0, max - 3).TrimEnd() + "...";
    }

    // The name and author of each "Name by Author" are shortened separately, so the author (what
    // viewers add to narrow it down) always shows.
    private static string ShortExamples(string examples)
    {
        IEnumerable<string> kept = examples
            .Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries)
            .Take(MaxExamples)
            .Select(example =>
            {
                int by = example.LastIndexOf(" by ", StringComparison.Ordinal);
                return by < 0
                    ? Shorten(example, MaxExampleName)
                    : Shorten(example.Substring(0, by), MaxExampleName) + " by " + Shorten(example.Substring(by + 4), MaxExampleAuthor);
            });
        return string.Join("; ", kept);
    }
}
