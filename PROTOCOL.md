# Workshop2Playlist protocol

This page is for building your own integration with Workshop2Playlist (W2P), for example in Firebot, a custom bot, or a script. It lists every message the mod accepts and sends, with their fields. If you use Streamer.bot, you don't need this page: the Streamer.bot import already does all of this.

This is for W2P 1.6.0 or newer. W2P talks to the outside world through [ZtreamerBot](https://github.com/Kilandor/ZtreamerBot) 3.0.0 or newer. ZtreamerBot runs a WebSocket server inside Zeepkist and passes JSON messages between your tool and the mod. The connection details (URL, port, access token, the hello message) are in [ZtreamerBot's PROTOCOL.md](https://github.com/Kilandor/ZtreamerBot/blob/master/PROTOCOL.md).

## The short version

1. Connect to `ws://127.0.0.1:12335/` (add `?token=<token>` if an access token is set in ZtreamerBot).
2. To add a track, send:
   ```json
   {
     "type": "workshop2playlist",
     "v": 2,
     "action": "addRequest",
     "value": "<what the viewer typed>",
     "source": "command",
     "user": {
       "id": "123",
       "login": "viewer",
       "name": "Viewer"
     }
   }
   ```
3. Watch for messages with `"type":"workshop2playlist"` and `"request":"DoAction"`. `action.name` says what they are, and `args` holds the data:
   - `W2PHandleRedmptionStatus` with `args.ack` = true means the mod got the request.
   - `W2PHandleRedmptionStatus` with `args.status` = true or false gives the result.
   - `UpdateTrackQueueCount` with `args.queueCount` is sent whenever the queue changes.

Every connected tool gets every message, so when more than one tool sends requests, use `source` or `redemptionId` to tell which results are yours.

The mod only acts while the streamer is hosting a lobby and W2P is turned on. At any other time, a request is answered with `status: false` and `reason: "offline"`, and controls are ignored.

## Sending to the mod

Every message is a JSON object with `"type":"workshop2playlist"` and an `action`.

### addRequest: add a track or pack

| Field | Required | Meaning |
| --- | --- | --- |
| `type` | yes | `"workshop2playlist"` |
| `v` | yes | Protocol version. Use `2`. |
| `action` | yes | `"addRequest"` |
| `value` | yes | What the viewer typed, as is. The mod finds a Steam Workshop link, a zeepki.st workshop link (`zeepki.st/workshop/<id>`, treated like the Steam link) or a zeepki.st level link anywhere in it. With no link, it searches by track name (`name`, `name by author` or `by author`), unless the streamer turned search off. |
| `user` | for replies | `{ "id", "login", "name" }`. `name` is shown in messages. `id` (or `login` when there is no id) identifies the viewer for the per-user request limit, so use a stable id when you have one. The mod only reports the result back when `user` is set. |
| `source` | no | A label of your choice, such as `"reward"`, `"command"` or `"tip"`. The mod doesn't use it; it sends it back with the result, so you can tell what to refund. |
| `rewardId` | no | Sent back with the result. |
| `redemptionId` | no | Sent back with the result. Use it to match a result to the request. |
| `options` | no | Overrides for this request (see below). Leave one out to use the streamer's setting in the mod. |

Example of a channel point redeem with options:

```json
{
  "type": "workshop2playlist",
  "v": 2,
  "action": "addRequest",
  "value": "https://steamcommunity.com/sharedfiles/filedetails/?id=3482235814",
  "source": "reward",
  "rewardId": "a1b2c3",
  "redemptionId": "d4e5f6",
  "user": {
    "id": "123",
    "login": "viewer",
    "name": "Viewer"
  },
  "options": {
    "allowPacks": false,
    "maxAuthorTimeSec": 120
  }
}
```

`options`:

| Field | Type | Meaning |
| --- | --- | --- |
| `allowPacks` | bool | `false` refuses Steam links to a workshop item with more than one track. |
| `maxTracks` | number, 1 or more | The most tracks to add from one pack. |
| `randomPack` | bool | Pick the pack's tracks at random instead of from the start. |
| `maxAuthorTimeSec` | number | The longest author time allowed, in seconds. `0` means no limit. Longer tracks are left out of a pack; if none are left, the request is refused. |

Version 1 (`"action":"addWorkshopItem"`, `user` as a plain name, no `v`) still works for old setups, but it only reports back for reward redemptions. Use version 2.

### Queue controls

These take no other fields. `value` and `user` are optional (`user` is only logged).

| `action` | What it does |
| --- | --- |
| `queueNext` | Sets the oldest waiting request as the next level. When requests are paused, this resumes them. |
| `queueSkipNext` | Skips the next request. |
| `queueReset` | Clears the request queue. An `UpdateTrackQueueCount` follows. |
| `pauseRequests` | Pauses requests: they stay in the queue but aren't set as the next level. `queueNext` resumes. |
| `toggleShuffle` | Turns the playlist's shuffle on or off. |

Example:

```json
{
  "type": "workshop2playlist",
  "action": "queueNext"
}
```

## Messages from the mod

The mod sends Streamer.bot style action requests. ZtreamerBot sends them to every connected client:

```json
{
  "type": "workshop2playlist",
  "request": "DoAction",
  "action": {
    "name": "W2PHandleRedmptionStatus"
  },
  "args": { },
  "id": "9f0c..."
}
```

The examples below show only `args`, and their values are made up. In Streamer.bot, ZtreamerBot's DoAction Dispatcher runs the action with that name and gives it `args` as arguments. In any other tool, read `action.name` and `args` yourself. Ignore messages with other types.

### W2PHandleRedmptionStatus: acknowledgement

Sent as soon as a version 2 request with a `user` arrives, before the mod has handled it. (A request refused as `offline` gets only the result, with no acknowledgement first.)

| Field | Meaning |
| --- | --- |
| `ack` | `true` |
| `v`, `user`, `rewardId`, `redemptionId`, `source` | Copied from the request (`user` is the name). |

```json
"args": {
  "v": 2,
  "ack": true,
  "user": "Viewer",
  "rewardId": "a1b2c3",
  "redemptionId": "d4e5f6",
  "source": "reward",
  "workshopId": null,
  "id": null,
  "idType": "workshop"
}
```

Streamer.bot refunds a redeem that isn't acknowledged within 20 seconds, because the game isn't there to handle it. Handling a request can take a while (lookup, download, other requests ahead), so the result can come much later. Streamer.bot waits up to 15 minutes for it.

### W2PHandleRedmptionStatus: result

| Field | When | Meaning |
| --- | --- | --- |
| `status` | always | `true` when added, `false` when refused. |
| `reason` | refused | Why (see the table below). |
| `chatReply` | always (1.6.1 or newer) | The reply for the viewer, ready to post in chat. It doesn't mention a refund, so add that yourself if you refunded the request. |
| `v`, `user`, `rewardId`, `redemptionId`, `source` | always | Copied from the request. |
| `id` | when known | What was asked for: a workshop id, or a zeepki.st level id. |
| `idType` | always | `"workshop"`, `"zeepkist"` or `"search"`. |
| `workshopId` | when known | The Steam Workshop item. |
| `query` | searches | What the viewer searched for. |
| `trackName`, `author` | added | The (last) track added and its author. |
| `count` | added, `packNotAllowed` | How many tracks were added, or how many the pack holds. |
| `queueCount` | added | How many requests are now waiting. |
| `levelHash`, `authorTime`, `createdAt` | added, single track | zeepki.st id, author time in seconds, and the workshop upload date (ISO 8601). |
| `matches`, `examples` | `ambiguous` | How many tracks matched, and a few of them, separated by `; `. |
| `authorTime`, `authorTimeText`, `maxAuthorTime`, `maxAuthorTimeText` | `tooLong` | The shortest track that was too long and the limit, in seconds and as text such as `2:05.3`. |

A track that was added:

```json
"args": {
  "v": 2,
  "status": true,
  "chatReply": "@Viewer Thanks! Black Hole Sun by Kilandor has been added.",
  "user": "Viewer",
  "rewardId": "a1b2c3",
  "redemptionId": "d4e5f6",
  "source": "reward",
  "workshopId": "3482235814",
  "id": "3482235814",
  "idType": "workshop",
  "queueCount": 3,
  "count": 1,
  "trackName": "Black Hole Sun",
  "author": "Kilandor",
  "levelHash": "D214F3338CD848BC58678EBE7E99AD6C",
  "authorTime": 95.42,
  "createdAt": "2025-04-02T18:30:00Z"
}
```

A search that matched several tracks:

```json
"args": {
  "v": 2,
  "status": false,
  "reason": "ambiguous",
  "chatReply": "@Viewer 14 tracks match \"sun\", e.g. Black Hole Sun by Kilandor; Sunset Drive by Someone. Please be more specific: add \"by <author>\" or use a zeepki.st link.",
  "user": "Viewer",
  "rewardId": "",
  "redemptionId": "",
  "source": "command",
  "workshopId": null,
  "id": null,
  "idType": "search",
  "query": "sun",
  "matches": "14",
  "examples": "Black Hole Sun by Kilandor; Sunset Drive by Someone"
}
```

Reasons:

| `reason` | Meaning |
| --- | --- |
| `offline` | W2P is off, or the streamer isn't hosting a lobby. |
| `lobby` | The host left the lobby before the request was added. |
| `invalid` | No link was found and the text can't be searched. |
| `linkOnly` | No link was found, and search is turned off. |
| `multipleLinks` | The request has links to more than one item. |
| `tooShort` | The search is under 3 characters. |
| `notFound` | No track matched the link or search. |
| `ambiguous` | The search matched several tracks. |
| `duplicate` | The track is already on the playlist. |
| `limit` | The viewer already has the most requests allowed waiting. |
| `packNotAllowed` | `allowPacks` is false and the link is a pack. |
| `tooLong` | Every track is over `maxAuthorTimeSec`. |
| `error` | Anything else (backend or download failure). Check the game's log. |

Refused requests are meant to be refunded. Streamer.bot does that for channel point redeems and posts `chatReply`, followed by "You have been refunded." when it did. New reasons can be added later, so handle one you don't know like `error`; `chatReply` always fits the reason.

### UpdateTrackQueueCount

Sent whenever the request queue changes (added, played, skipped, reset, restored).

| Field | Meaning |
| --- | --- |
| `queueCount` | How many requests are waiting. |

```json
"args": {
  "queueCount": 3
}
```

## What the Streamer.bot import does (as a reference)

**Connection.** [ZtreamerBot's own Streamer.bot import](https://github.com/Kilandor/ZtreamerBot/blob/master/Examples/StreamerBot/ZtreamerBot-Dispatcher.sb) adds the `ZtreamerBot` WebSocket client and the `ZtreamerBot - DoAction Dispatcher` action. The Dispatcher runs the action named in each message from the mod and gives it `args` as arguments, so `W2PHandleRedmptionStatus` and `UpdateTrackQueueCount` are actions in the W2P import. To send, W2P's code calls `CPH.WebsocketSend(json, client)`. `client` is the client's position in Streamer.bot's list; W2P learns it from `%wsIdx%` when the client connects and forgets it when it disconnects (the `W2P Game Connected` and `W2P Game Disconnected` actions).

**Your own Streamer.bot action** can send a request too. This C# sub-action asks for a track, for a game connected as the first WebSocket client (0):

```csharp
CPH.WebsocketSend("{\"type\":\"workshop2playlist\",\"v\":2,\"action\":\"addRequest\",\"value\":\"Black Hole Sun\",\"source\":\"command\",\"user\":{\"id\":\"123\",\"login\":\"viewer\",\"name\":\"Viewer\"}}", 0);
```

W2P's own actions also raise custom triggers you can use: **W2P Request Added**, **W2P Request Refused** and **W2P Queue Count**.

If you're rebuilding the setup in another tool, these are the parts to copy:

- **Reward redeemed:** send `addRequest` with `source: "reward"`, the reward and redemption ids, and the reward's `options`. Refund if no `ack` arrives within 20 seconds, or no result within 15 minutes.
- **Result:** fulfil the redeem on `status: true` and refund it on `false`, then post the chat reply for the reason.
- **Chat command / tip (optional):** send `addRequest` with `source: "command"` or `"tip"`. There is nothing to refund, so only the chat reply matters.
- **Alt-Stream:** the same, with `source` set to `"altstreamReward"` or `"altstreamCommand"`, and `altstream:` in front of the viewer id so it can't match a Twitch id.
- **Queue count:** show `queueCount` somewhere, for example on a Stream Deck button.
- **Rewards on/off:** that's only Streamer.bot turning its own Twitch rewards on and off. The mod isn't involved.
