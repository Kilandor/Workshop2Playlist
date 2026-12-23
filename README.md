# Workshop2Playlist
Mod for Zeepkist to bring simplified track requests from the community to the host. Automatically adds them to the playlist without any need to any input from the host.

## Dependencies
ZeepSDK&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/zeepsdk) - [Github](https://github.com/donderjoekel/ZeepSDK/)<br>
Room Service&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/room-service) - [Github](https://github.com/Kilandor/RoomService)<br>
ZtreamerBot&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;[Mod.io](https://mod.io/g/zeepkist/m/ztreamerbot) - [Github](https://github.com/Kilandor/ZtreamerBot) (3.0.0 or newer)

## Features
- Request tracks with a Steam Workshop link, a [zeepki.st](https://zeepki.st) link (a level, even one from a pack, or a whole pack), or by name or author<br />
  ![](https://zeepkist.kilandor.com/mods/workshop2playlist/images/added_tracks.png)
  ![](https://zeepkist.kilandor.com/mods/workshop2playlist/images/added_tracks_2.png)
- Channel point rewards and commands through Streamer.bot (Twitch, and Alt-Stream through its Streamer.bot integration), or in-game through Zua
- Bad, duplicate and over-limit requests are refunded with a chat message saying why
- Limits: requests per viewer, tracks per pack (random or in order), max author time, and singles-only rewards. Each reward can have its own limits
- Queue the next request by key, Stream Deck or Streamer.bot; auto-queue keeps queuing the rest
- Pause requests without losing them
- Waiting requests carry over to a new playlist and are saved across restarts
- Requests window showing what's next and what's upcoming, with its own size, colors and opacity settings
- Every command can be bound to a key in the mod settings

## Updating
Re-import **[Workshop2Playlist.sb](Examples/Workshop2Playlist.sb)** and let it replace the existing actions. Your settings are kept. When it asks to run an action afterwards, you can say no (or yes to look over your settings). The import disables the commands, so enable the ones you use again.

**From 1.5.0 or older:** Streamer.bot now talks to the game over WebSocket instead of UDP. Also do step 2 of the setup below (ZtreamerBot's import), then restart Zeepkist. Once it works, you can turn off Streamer.bot's UDP Server if nothing else uses it.

An older import still works with the new mod as long as UDP stays on in Streamer.bot and in ZtreamerBot's settings, but ZtreamerBot will remove UDP in 4.0.

## Streamer.bot Setup
1. Import **[Workshop2Playlist.sb](Examples/Workshop2Playlist.sb)** from the examples folder. This adds the actions and commands. When it asks to run an action, choose yes to open setup right away if your reward already exists (step 5), or no to do it after step 3.
2. Import **[ZtreamerBot-Dispatcher.sb](https://github.com/Kilandor/ZtreamerBot/blob/master/Examples/StreamerBot/ZtreamerBot-Dispatcher.sb)** from ZtreamerBot. This adds the connection to the game. With Zeepkist running, check that **ZtreamerBot** is connected in Servers/Clients > WebSocket Clients, and that **Auto Connect** is on for it.
3. Go to Platforms > Twitch > **Channel Point Rewards** and create the track request reward there (right-click > **Add**). Turn **User Input Required** on and leave **Redemption Skips Queue** off. Make it in Streamer.bot, not on the Twitch dashboard, or refunds won't work.
4. To open setup at any time, go to Actions, click **\*\* W2P Setup**, then right-click its **Test** trigger and choose **Test Trigger**.
5. Choose **Add a reward**, pick your reward, then **Default all** to use the mod's settings, or choose each limit yourself. You can add more than one reward, each with its own limits.
6. The top of the menu says whether Streamer.bot is connected to Zeepkist. In the same menu, choose whether rewards are **paused** or **disabled** while requests are off, and which Stream Deck button shows the request count. Choose **Done** when finished.
7. Go to Commands and enable **!w2ptoggle** (also **!toggletrackrequest** and **!ttr**, moderators only). Requests start off when Streamer.bot starts or a stream goes live.
8. Use **!ttr** to turn requests on and try it out.

## Alt-Stream Setup
Alt-Stream redeems work through the [Alt-Stream Streamer.bot integration](https://forgejo.bear-den.org/Ixvari/streamer-bot-altstream). It's a separate project, still in beta.
1. Install the Alt-Stream integration by following its own instructions, then do the **Streamer.bot Setup** above (you can skip the Twitch reward steps if you only stream on Alt-Stream).
2. On Alt-Stream, create the track request reward and turn its user input on.
3. Run **\*\* W2P Setup** again, choose **Platforms** and turn **Alt-Stream** on. This also turns on the same chat commands as on Twitch (**!ttr**, **!w2pnext** and the rest, with the same permissions) for Alt-Stream chat. Turn **Twitch** off there if you don't use it (this also closes its track request rewards).
4. Choose **Add a reward**, then **Alt-Stream**, pick your reward from the list (it has to be enabled on Alt-Stream to show up), and set its limits the same way. If the list can't be read, setup asks for the reward's name instead.

Alt-Stream rewards can't be paused or disabled by W2P. While requests are off (**!ttr**), Alt-Stream redeems are refunded automatically, with a chat message. Replies to Alt-Stream requests go to Alt-Stream chat, and "requests on/off" announcements go to every platform that's turned on.

## FAQ
**Requests do nothing, or are refunded with "The game didn't respond".**<br>
Run **\*\* W2P Setup** in Streamer.bot: the top of the menu says what's wrong with the connection to Zeepkist. Usually [ZtreamerBot's import](https://github.com/Kilandor/ZtreamerBot/blob/master/Examples/StreamerBot/ZtreamerBot-Dispatcher.sb) is missing, or its client isn't connected in Servers/Clients > WebSocket Clients.

**Setup says "not connected", but the game is running.**<br>
Streamer.bot may have connected before the W2P import was added, or its list of WebSocket clients was reordered. Disconnect and connect **ZtreamerBot** in Servers/Clients > WebSocket Clients once.

**Every chat reply comes twice.**<br>
Streamer.bot has two connections to the game. Restart Streamer.bot, or disconnect and connect the **ZtreamerBot** client.

**I set an access token in ZtreamerBot.**<br>
Add it to the client's endpoint in Streamer.bot: `ws://127.0.0.1:12335/?token=<token>`.

**Can I use Firebot or my own bot instead of Streamer.bot?**<br>
Yes. **[PROTOCOL.md](PROTOCOL.md)** lists every message the mod accepts and sends.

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
These only work while you host an online lobby with the mod enabled.
- **/w2p next** - Queue the next request.
- **/w2p skip** - Skip and remove the next request.
- **/w2p pause** - Pause requests without clearing them; **next** resumes.
- **/w2p reset** - Clear all requests, including saved ones.
- **/w2p restore** - Bring back saved requests.
- **/w2p shuffle** - Toggle playlist shuffle.
