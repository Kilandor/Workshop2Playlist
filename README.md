# Workshop2Playlist
Mod for Zeepkist to bring simplified track requests from the community to the host. Automatically adds them to the playlist without any need to any input from the host.

## Dependencies
ZeepSDK&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/zeepsdk) - [Github](https://github.com/donderjoekel/ZeepSDK/)<br>
Room Service&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/room-service) - [Github](https://github.com/Kilandor/RoomService)<br>
ZtreamerBot&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/ztreamerbot) - [Github](https://github.com/Kilandor/ZtreamerBot)

## Features
- Auto add track to the playlist from Steam Workshop links, or from [zeepki.st](https://zeepki.st) level links (`https://zeepki.st/level/<id>`) to request one track, including a single track out of a pack<br />
  ![](https://zeepkist.kilandor.com/mods/workshop2playlist/images/added_tracks.png)
  ![](https://zeepkist.kilandor.com/mods/workshop2playlist/images/added_tracks_2.png)
- Request by name (on by default, "Search by name"): a request without a link searches [zeepki.st](https://zeepki.st) for the track. See [Requesting by name](#requesting-by-name)
- Integration with Ztreamer to allow for automatic redeems with channel points or commands. This is utilized through Streamerbot
- Integration with Zua for in game commands for submission
- Configure the maximum number of tracks to import from packs; they are picked at random, or in pack order with "Random pack selection" off
- Prevent duplicate tracks
- Optional author-time limit ("Max author time", off by default): tracks whose author medal time is longer are refused, or left out of a pack. Turning off "Allow packs" makes requests single tracks only
- Optional per-user request limit (unlimited by default): how many requested tracks one viewer can have waiting at once. A slot frees up when the track is played, skipped or removed; requests over the limit are refunded. Packs count one per track, or as a single request with the "Pack counts as one request" option
- Requests are processed one at a time in the order they were redeemed; failed or duplicate redemptions are reported back to Streamer.bot so they can be refunded
- Queue the next requested track with a key in-game, Stream Deck, or streamer.bot action. Every command can also be bound to a key in the mod settings (all unbound by default).
- Auto-queue (on by default): after queuing next once, each following request is queued automatically until the queue is empty; with shuffle off the playlist then resumes at the track that was coming up before. Picking a next level yourself in the playlist menu always wins for that round. With "Auto-queue stays on" (off by default), auto-queue keeps running after the queue empties and queues new requests as they come in, until you pause or reset.
- Keep on playlist change (on by default): loading a different playlist adds the tracks still waiting in the request queue to the end of the new one. Removing a requested track from the playlist menu also removes it from the request queue.
- Saved request queue: the waiting requests are saved to disk as they change, so they survive a restart. Leaving a lobby clears the queue but keeps the requests saved. When you create a lobby they come back on their own (setting **Auto-restore in new lobbies**, on by default). If you become host any other way, such as when the host leaves a lobby you joined, nothing changes and a chat message tells you to type `/w2p restore` if you want them back. The requests stay saved until the restored playlist has gone out, so if you lose host partway through you can run `/w2p restore` again. Tracks missing from the playlist are added to it again; a track that can't be added any more (its workshop item is gone) is dropped and reported to Streamer.bot as refused. `/w2p reset` also clears the saved queue.
- Pre-download (on by default): requested workshop items are downloaded before being added to the playlist.
- Requests window (on by default, while hosting): a see-through window titled "Track Requests - <count>" listing the requested tracks still waiting on the playlist: the next one under a "Next" line and the rest under "Upcoming" (each separator has its own color setting); while requests are paused the title ends with a red ⏸. Drag its title bar to move it and its bottom-right corner to resize it; the position is remembered and the size is kept in the Window width/height settings. The settings have their own Window tab: turn the list off to keep just the title bar with the count, set how many tracks it lists (5 by default, the rest show as "+N more"), set the size, background opacity and corner radius, hide it while no requests are waiting, or switch from the ZeepSDK theme colors to your own background, title bar and text colors ("Copy theme colors" fills them in from the current theme as a starting point). It can also be toggled with a key.

## Updating to a new version
Re-import **[Workshop2Playlist.sb](Examples/Workshop2Playlist.sb)** and let it replace the existing actions. Your settings are kept: they are stored in the **w2p_config** global variable, which the import doesn't touch.
The commands are disabled by the import, so enable the ones you use again.

**Updating to 1.5.0:** the mod and the Streamer.bot import must be updated together. Your track request reward and the pause/disable choice carry over automatically. The 15 second gap between requests (**w2p_cooldown**) is gone: the mod handles requests one at a time itself.

## Streamer.bot Setup
1. Import **[Workshop2Playlist.sb](Examples/Workshop2Playlist.sb)** this file can be found in examples. This will add the Actions and Commands.
2. Goto Platforms > Twitch > **Channel Point Rewards** and create the reward for track requests there (right-click > **Add**). Turn **User Input Required** on and leave **Redemption Skips Queue** off. The reward must be made in Streamer.bot, not on the Twitch dashboard, or refunds won't work.
3. Goto Actions, click on **\*\* W2P Setup**, then right-click on the **Test** trigger and choose **Test Trigger**.
4. Setup shows a menu. Choose **Add a reward**, type the number of your reward, then answer its settings (or keep the default to use the mod's settings). You can add more than one reward, each with its own settings:
   - **allowPacks**: whether Steam links to packs are accepted. Set it to no for a singles-only reward; viewers can still pick one track out of a pack with its zeepki.st link or by name.
   - **maxTracks**: the most tracks added from one pack.
   - **randomPack**: pick a pack's tracks at random, or in pack order.
   - **maxAuthorTimeSec**: the longest author time allowed, in seconds or m:ss, or none. For example a cheap reward for tracks up to 1:00 and a more expensive one with no limit.
5. In the same menu you can choose whether rewards are **paused** or **disabled** while requests are off, and which Stream Deck button shows the number of waiting requests. Choose **Done** when finished.
6. Now goto Servers/Clients > UDP Server set **Port** to **12334** Recommended to set **Auto Start** to on, or you will have to manually start it.
7. Now go to Commands and enable the **!w2ptoggle** command. It's set to allow moderators, you can use **!w2ptoggle**, **!toggletrackrequest** or **!ttr**. Track requests are auto-disabled on start-up or on starting a stream.
8. Simply use **!ttr** to enable it and try it out

Viewers can type a Steam Workshop or zeepki.st link on its own or inside a sentence; the mod finds the link. A zeepki.st link adds just that one track, even when it's part of a pack. Invalid links, tracks that can't be found, packs sent to a singles-only reward, tracks over the reward's author-time limit (a track whose author time isn't known yet is let through), duplicates, requests from a viewer who already has the most requests allowed waiting, and requests that arrive while you aren't hosting are refunded with a chat message saying why. A pack is added as long as the viewer has at least one request slot left: if it's trimmed to fit their remaining slots, the reward is still charged. A redeem the game doesn't answer (for example because it's closed) is refunded after 20 seconds.

### Requesting by name
Instead of a link, viewers can type:
- a track name, e.g. `black hole sun`
- a track name and its author, e.g. `black hole sun by kilandor`
- an author, e.g. `by kilandor` (only useful when the author has one track)

Case doesn't matter. An exact name (or author) wins over one that only contains the text, and that wins over one that has all the words in any order, ignoring punctuation (`100 follower collab` finds "100 Follower - Collab"), and the same track uploaded both on its own and in a pack counts once. If exactly one track matches it's added; if several match, the request is refunded and chat lists a few of them so the viewer can be more specific. Names and authors need at least 3 characters. Searches only find tracks [zeepki.st](https://zeepki.st) knows about.

### How it's built
All of the Streamer.bot logic is one C# file, **[StreamerBot/W2P.cs](StreamerBot/W2P.cs)**, held by the **W2P Core** action. Every other action only calls one of its methods. The import string is built from **[StreamerBot/Workshop2Playlist.sb.json](StreamerBot/Workshop2Playlist.sb.json)** by **StreamerBot/Build-Export.ps1**, which can also decode an `.sb` file with `-Decode`.

For your own alerts or overlays, the import adds custom triggers under **Custom > Workshop2Playlist**: **W2P Request Added**, **W2P Request Refused** and **W2P Queue Count**. **W2P Queue Count** carries `w2pQueueCount`, the number of tracks waiting (a pack adds one per track). **W2P Request Added** and **W2P Request Refused** carry `w2pUser`, `w2pReason`, `w2pSource`, `w2pRefunded`, `w2pTrackName`, `w2pAuthor`, `w2pCount`, `w2pWorkshopId` and `w2pId` (the workshop id or zeepki.st level id that was requested; for a request by name, the zeepki.st id of the track that was found, empty if none was). A request by name also carries `w2pQuery`, the text the viewer typed. For a single track that was added, `w2pAuthorTime` (author medal time in seconds) and `w2pCreatedAt` (workshop upload date) are filled in too, when the backend knows them. When it had to fall back to SteamCMD, `w2pCreatedAt` is empty and `w2pAuthorTime` comes from the level file (empty if the level wasn't validated).

## Stream Deck Setup
1. Use the [Elgato Marketplace](https://marketplace.elgato.com/product/streamerbot-5c942a07-4bf6-4207-a2f2-f8599c398f2a) to install the Streamer.bot plugin.
2. In Streamer.bot goto Integrations > Elgato Stream Deck > Turn on **Auto Start** and press **Start Server**
3. In Stream Deck, add a Streamer.bot > **Status Indicator** button, and a **Action** button.
4. Edit the **Status Indicator** button and find **Streamer.bot: No Instance Found** click the ⚙️ button. Then simply click **New** and then just click **Save**. (you only need to do this for one button)
5. Now scroll to the bottom and find **Import** and then open **[StreamDeck.txt](Examples/StreamDeck.txt)** it has two sections find the **Track Queue** block and copy the data and paste it in, and choose import.
6. Repeat the same process in step 5, for the **Action** button, using the **Skip Next Track Request** data
7. Now simply request some tracks and try it out.
### Alternative Stream Deck Setup
This method requires atleast StreamDeck 6.8, though this was tested and exported with 7.2 and may not work for older versions, if so use the above method.
1. Follow steps 1-4 above
2. You can download the profile or individual buttons from [Examples](Examples/)
3. Double click on the downloaded file
4. If it is a Button, Right-click > Paste to add the button, if the profile it will prompt you to import it.


## Zua Setup
So this is more complex as it requires coding, but it is possible.<br>
This is an example script, it can also be found in the examples folder **[workshop2playlist.lua](Examples/workshop2playlist.lua)**<br>
Also without a mod such as **ChatUtils** the URL would have to be manually typed it currently.<br><br>
The ZUA function for this is **Workshop2Playlist.AddWorkshopItem(url)** (a Steam Workshop or zeepki.st link) this currently provides no response as the backend request has to operate asynchronous.

## Commands
These commands (and their keys) only work while you are hosting an online lobby with the mod enabled.
- **/w2p reset** - This command clears the request queue, and resets the information with next queue button, also for Streamer.bot and Stream Deck. This should only need to be used if you have loaded a new playlist but had requests remaining.
- **/w2p restore** - Brings back the requests saved from last session while you host, adding their tracks to the playlist again if they're missing. Works even with auto-restore off.
- **/w2p skip**  - Skips the next request in the queue and removes it.
- **/w2p next**  - Sets the next request in the queue to be played.
- **/w2p shuffle** - Toggles the playlist shuffle setting.
- **/w2p pause** - Pauses requests without clearing them (e.g. when stepping away), whether or not auto-queue is running. Waiting requests, and any that come in while paused, are skipped every round until next is used again. A request you pick yourself from the playlist menu still plays. Streamer.bot: send action **pauseRequests**.
 