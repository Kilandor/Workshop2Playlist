using System;
using ZeepkistClient;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Workshop2Playlist.Commands;
using Workshop2Playlist.UI;
using ZeepSDK.ChatCommands;
using ZeepSDK.Racing;
using ZeepSDK.Scripting;
using ZeepSDK.Settings;
using ZeepSDK.Settings.Drawers;
using ZeepSDK.Storage;
using ZeepSDK.UI;

namespace Workshop2Playlist;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
[BepInDependency("ZeepSDK", "2.7.6")] // settings tabs need 2.7.6
[BepInDependency("ZtreamerBot")]
public class Plugin : BaseUnityPlugin
{
    private Harmony harmony;
    public static Plugin Instance;
    public static W2PCore Core;
    public static ManualLogSource baseLogger;
    
    public ConfigEntry<bool> modEnabled;
    public ConfigEntry<bool> debugEnabled;
    
    public ConfigEntry<float> messengerDuration;
    public ConfigEntry<int> maxPackLimit;
    public ConfigEntry<int> maxRequestsPerUser;
    public ConfigEntry<bool> packCountsAsOne;
    public ConfigEntry<bool> allowPacks;
    public ConfigEntry<int> maxAuthorTimeSec;
    public ConfigEntry<bool> randomPackSelection;
    public ConfigEntry<bool> keepRequestsOnPlaylistLoad;
    public ConfigEntry<bool> preDownloadEnabled;
    public ConfigEntry<bool> restoreQueueEnabled;
    public ConfigEntry<bool> autoQueueEnabled;
    public ConfigEntry<bool> autoQueueStayOn;
    public ConfigEntry<bool> searchRequestsEnabled;

    public ConfigEntry<bool> requestsWindowEnabled;
    public ConfigEntry<bool> requestsWindowShowList;
    public ConfigEntry<bool> requestsWindowHideWhenEmpty;
    public ConfigEntry<bool> requestsWindowNearRoundEnd;
    public ConfigEntry<int> requestsWindowRoundEndSeconds;
    public ConfigEntry<int> requestsWindowMaxTracks;
    public ConfigEntry<float> requestsWindowOpacity;
    public ConfigEntry<int> requestsWindowWidth;
    public ConfigEntry<int> requestsWindowHeight;
    public ConfigEntry<WindowColorMode> requestsWindowColorMode;
    public ConfigEntry<bool> requestsWindowCopyThemeColors;
    public ConfigEntry<int> requestsWindowCornerRadius;
    public ConfigEntry<Color> requestsWindowBackgroundColor;
    public ConfigEntry<Color> requestsWindowTitleBarColor;
    public ConfigEntry<Color> requestsWindowTextColor;
    public ConfigEntry<Color> requestsWindowNextSeparatorColor;
    public ConfigEntry<Color> requestsWindowUpcomingSeparatorColor;
    private RequestsWindow requestsWindow;
    
    public static ConfigEntry<KeyCode> keyQueueNext { get; private set; }
    public static ConfigEntry<KeyCode> keySkipNext { get; private set; }
    public static ConfigEntry<KeyCode> keyResetQueue { get; private set; }
    public static ConfigEntry<KeyCode> keyPauseRequests { get; private set; }
    public static ConfigEntry<KeyCode> keyToggleShuffle { get; private set; }
    public static ConfigEntry<KeyCode> keyToggleRequestsWindow { get; private set; }
    

    private void Awake()
    {
        Instance = this;
        Core = new W2PCore();
        baseLogger = Logger;
        ConfigSetup();
        SettingsTabs();

        harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        harmony.PatchAll();
        Patches.PlaylistSendPatch.Apply(harmony);
        
        //Register Chat Commands
        ChatCommandApi.RegisterLocalChatCommand<ResetRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<SkipNextRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<NextRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<ToggleShuffle>();
        ChatCommandApi.RegisterLocalChatCommand<PauseRequests>();
        ChatCommandApi.RegisterLocalChatCommand<RestoreRequests>();
#if DEBUG
        ChatCommandApi.RegisterLocalChatCommand<SelfTestCommand>();
#endif
        
        // Restored the first time a level loads while hosting.
        // One mod storage folder for the saved queue and the window position.
        var storage = StorageApi.CreateModStorage(this);
        Core.loadSavedQueue(storage);
        RacingApi.LevelLoaded += Core.levelLoaded;
        ZeepSDK.Multiplayer.MultiplayerApi.CreatedRoom += Core.onCreatedLobby;
        ZeepSDK.Multiplayer.MultiplayerApi.DisconnectedFromGame += Core.onLeftLobby;
        ZeepkistNetwork.ChatMessageReceived += W2PCore.onChatMessage;
        //Register Events
        ZtreamerBot.Plugin.Instance.StreamerBotUDPAction += OnStreamerbotUDPEvent;
        
        //Register Zua Functions
        ScriptingApi.RegisterFunction<ZuaFunctions.AddWorkshopItem>();

        requestsWindow = new RequestsWindow(storage);
        UIApi.AddZeepGUIDrawer(requestsWindow);
       
        Logger.LogInfo($"Plugin {MyPluginInfo.PLUGIN_GUID} is loaded!");
    }

    private void OnDestroy()
    {
        RacingApi.LevelLoaded -= Core.levelLoaded;
        ZeepSDK.Multiplayer.MultiplayerApi.CreatedRoom -= Core.onCreatedLobby;
        ZeepSDK.Multiplayer.MultiplayerApi.DisconnectedFromGame -= Core.onLeftLobby;
        ZeepkistNetwork.ChatMessageReceived -= W2PCore.onChatMessage;
        ZtreamerBot.Plugin.Instance.StreamerBotUDPAction -= OnStreamerbotUDPEvent;
        if (requestsWindow != null)
        {
            requestsWindow.SavePending();
            requestsWindow.Detach();
            UIApi.RemoveZeepGUIDrawer(requestsWindow);
        }
        harmony?.UnpatchSelf();
        harmony = null;
    }
    
    // ZeepSDK's settings tooltip doesn't wrap, so long descriptions run off screen: break them into lines.
    private static string Tooltip(string text, int width = 70)
    {
        var lines = new System.Collections.Generic.List<string>();
        var line = new System.Text.StringBuilder();
        foreach (string word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0)
                line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0)
            lines.Add(line.ToString());
        return string.Join("\n", lines);
    }

    // The settings window sorts entries alphabetically within a section, so names are picked
    // to read in a sensible order ("Enabled" first in General).
    private void ConfigSetup()
    {
        // 1. General
        modEnabled = Bind("1. General", "Enabled", true, "Turn the mod on or off.",
            renamedFrom: ("1. General", "Plugin Enabled"));
        messengerDuration = Bind("1. General", "Messenger duration", 5f, "How long on-screen messages stay up, in seconds.");

        // 2. Requests
        autoQueueEnabled = Bind("2. Requests", "Auto-queue", true,
            "After you queue next once, keep queuing requests until the queue is empty.");
        autoQueueStayOn = Bind("2. Requests", "Auto-queue stays on", false,
            "Keep auto-queue on after the queue empties, so new requests are queued without pressing next.");
        keepRequestsOnPlaylistLoad = Bind("2. Requests", "Keep on playlist change", true,
            "Carry waiting requests over when you load a different playlist.");
        preDownloadEnabled = Bind("2. Requests", "Pre-download tracks", true,
            "Download requested tracks before adding them to the playlist.");
        searchRequestsEnabled = Bind("2. Requests", "Search by name", true,
            "Requests without a link search for a track by name, \"name by author\" or \"by author\". Only a search that finds exactly one track is added; otherwise it's refunded.");
        restoreQueueEnabled = Bind("2. Requests", "Auto-restore in new lobbies", true,
            "Waiting requests are always saved. When you create a lobby, bring them back on their own, adding missing tracks to the playlist again. Anywhere else, or with this off, use /w2p restore.");

        // 3. Limits
        maxRequestsPerUser = Bind("3. Limits", "Max requests per user", 0,
            "How many tracks one user can have waiting at once (0 = unlimited).",
            new AcceptableValueRange<int>(0, 100));
        maxPackLimit = Bind("3. Limits", "Max tracks per pack", 5,
            "Most tracks added from one pack.",
            new AcceptableValueRange<int>(1, 100), renamedFrom: ("1. General", "Maximum pack import"));
        packCountsAsOne = Bind("3. Limits", "Pack counts as one request", false,
            "Count a whole pack as one request toward the per-user limit.");
        randomPackSelection = Bind("3. Limits", "Random pack selection", true,
            "Pick a pack's tracks at random; off takes them in order.");
        allowPacks = Bind("3. Limits", "Allow packs", true,
            "Accept Steam links to packs. Off: single tracks only (a track from a pack can still be requested by its zeepki.st link or by name). A Streamer.bot reward can override this.");
        maxAuthorTimeSec = Bind("3. Limits", "Max author time", 0,
            "Refuse tracks whose author medal time is longer than this, in seconds (0 = no limit). Pack tracks over it are left out. A Streamer.bot reward can override this.",
            new AcceptableValueRange<int>(0, 3600));

        // 4. Keys (all unbound by default)
        keyQueueNext = Bind("4. Keys", "Queue next", KeyCode.None, "Key to queue the next requested track.",
            renamedFrom: ("2. Keys", "queueNext"));
        keySkipNext = Bind("4. Keys", "Skip next", KeyCode.None, "Key to skip the next requested track.");
        keyResetQueue = Bind("4. Keys", "Reset queue", KeyCode.None, "Key to clear the request queue.");
        keyPauseRequests = Bind("4. Keys", "Pause requests", KeyCode.None, "Key to pause requests, keeping them queued.");
        keyToggleShuffle = Bind("4. Keys", "Toggle shuffle", KeyCode.None, "Key to toggle playlist shuffle.");
        keyToggleRequestsWindow = Bind("4. Keys", "Toggle requests window", KeyCode.None, "Key to show or hide the requests window.");

        // 5. Requests window (drag its title bar to move it, its corner to resize it).
        // Key names are picked so the settings list them in a sensible order.
        requestsWindowEnabled = Bind("5. Requests window", "Enabled", true,
            "Show a window with the requests still waiting while you host.");
        requestsWindowHideWhenEmpty = Bind("5. Requests window", "Hide when empty", true,
            "Hide the window while no requests are waiting.");
        requestsWindowNearRoundEnd = Bind("5. Requests window", "Show only near round end", false,
            "Show the window only near the end of a round, and between rounds.");
        requestsWindowRoundEndSeconds = Bind("5. Requests window", "Round end seconds", 30,
            "With \"Show only near round end\" on, the window shows once the round timer is below this many seconds.",
            new AcceptableValueRange<int>(1, 3600));
        requestsWindowOpacity = Bind("5. Requests window", "Opacity", 0.6f,
            "How see-through the window background is (0.1 = almost clear, 1 = solid). Text stays solid.",
            new AcceptableValueRange<float>(0.1f, 1f));
        requestsWindowShowList = Bind("5. Requests window", "Show list", true,
            "List the waiting tracks, next one first. Off shows only the title bar with the count.");
        requestsWindowMaxTracks = Bind("5. Requests window", "Max tracks shown", 5,
            "The most tracks the list shows; the rest are summed up as \"+N more\".",
            new AcceptableValueRange<int>(1, 50));
        requestsWindowHeight = Bind("5. Requests window", "Window height", 200,
            "Height of the window with the list showing, in pixels. Resizing the window by its corner updates it.",
            new AcceptableValueRange<int>(80, 1200));
        requestsWindowWidth = Bind("5. Requests window", "Window width", 300,
            "Width of the window, in pixels. Resizing the window by its corner updates it.",
            new AcceptableValueRange<int>(120, 1600));

        // 6. Window style
        requestsWindowColorMode = Bind("6. Window style", "Color mode", WindowColorMode.Theme,
            "Theme uses the ZeepSDK theme's colors; Custom uses the colors below.");
        requestsWindowCopyThemeColors = Bind("6. Window style", "Copy theme colors", false,
            "[button] Fill the custom colors with the current theme's colors and switch to Custom, as a starting point.");
        requestsWindowCornerRadius = Bind("6. Window style", "Corner radius", 8,
            "How rounded the window corners are, in pixels (0 = square). Limited to half the title bar's height.",
            new AcceptableValueRange<int>(0, 20));
        requestsWindowBackgroundColor = Bind("6. Window style", "Custom background", new Color(0.08f, 0.08f, 0.1f),
            "Window background (Opacity sets how see-through it is).");
        requestsWindowTextColor = Bind("6. Window style", "Custom text", Color.white,
            "Title and track text.");
        requestsWindowTitleBarColor = Bind("6. Window style", "Custom title bar", new Color(0.16f, 0.16f, 0.2f),
            "Title bar background (Opacity applies too).");
        requestsWindowNextSeparatorColor = Bind("6. Window style", "Next separator color", new Color(1f, 0.773f, 0.192f),
            "The \"Next\" line and label, in both color modes.");
        requestsWindowUpcomingSeparatorColor = Bind("6. Window style", "Upcoming separator color", new Color(0.4f, 0.7f, 1f),
            "The \"Upcoming\" line and label, in both color modes.");
        requestsWindowCopyThemeColors.SettingChanged += (_, _) => requestsWindow?.CopyThemeColors();

        // 9. Dev / Debug
        debugEnabled = Bind("9. Dev / Debug", "Debug Logs", false, "Extra log output for troubleshooting.");
    }

    // Groups the sections into tabs in ZeepSDK's mod settings. Section names stay as they are, so
    // saved settings carry over. Every section has to be listed: one that isn't is left out.
    // ZeepSDK lists a section's settings by name and has no order option, so the "5. Requests
    // window" section is laid out by hand to put "Round end seconds" right under its toggle.
    private void SettingsTabs()
    {
        SettingsApi.RegisterModSettingsDrawers(this, context => new IZeepSettingsDrawer[]
        {
            context.CreateTabbedSectionsDrawer(tabs =>
            {
                tabs.Tab("General", "1. General", "9. Dev / Debug");
                tabs.Tab("Requests", "2. Requests");
                tabs.Tab("Limits", "3. Limits");
                tabs.Tab("Keys", "4. Keys");
                var window = tabs.Tab("Window");
                window.Drawer(new ZeepSettingsHeaderDrawer("5. Requests window"));
                foreach (var entry in RequestsWindowSettingsOrder(context))
                    window.Entry(entry);
                window.Section("6. Window style");
            })
        });
    }

    // The "5. Requests window" settings in ZeepSDK's usual (by name) order, with "Round end
    // seconds" moved to just below "Show only near round end".
    private System.Collections.Generic.List<ConfigEntryBase> RequestsWindowSettingsOrder(ModSettingsDrawerBuildContext context)
    {
        var entries = new System.Collections.Generic.List<ConfigEntryBase>();
        if (context.EntriesBySection.TryGetValue("5. Requests window", out var section))
            entries.AddRange(section);
        if (entries.Remove(requestsWindowRoundEndSeconds))
        {
            int toggle = entries.IndexOf(requestsWindowNearRoundEnd);
            entries.Insert(toggle < 0 ? entries.Count : toggle + 1, requestsWindowRoundEndSeconds);
        }
        return entries;
    }

    // Config.Bind with a wrapped tooltip, carrying over the saved value of a renamed/moved setting.
    private ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description,
        AcceptableValueBase acceptableValues = null, (string section, string key)? renamedFrom = null)
    {
        var entry = Config.Bind(section, key, defaultValue, new ConfigDescription(Tooltip(description), acceptableValues));
        if (renamedFrom.HasValue)
        {
            // Settings not bound under their old name are kept by BepInEx as orphaned entries.
            var orphans = HarmonyLib.Traverse.Create(Config).Property("OrphanedEntries")
                .GetValue<System.Collections.Generic.Dictionary<ConfigDefinition, string>>();
            var oldDefinition = new ConfigDefinition(renamedFrom.Value.section, renamedFrom.Value.key);
            if (orphans != null && orphans.TryGetValue(oldDefinition, out string oldValue))
            {
                entry.SetSerializedValue(oldValue);
                orphans.Remove(oldDefinition);
                Config.Save();
            }
        }
        return entry;
    }
    
    // Raised on ZtreamerBot's UDP listener thread; hand off to the main thread.
    public static void OnStreamerbotUDPEvent(string json)
    {
        MainThread.Run(() => HandleStreamerbotMessage(json));
    }

    private static void HandleStreamerbotMessage(string json)
    {
        if (!Utilities.CanControlPlaylist())
        {
            refuseIfRequest(json);
            return;
        }
    
        Utilities.Log($"Received StreamerBot message: {json}", Utilities.LogLevel.Debug);
        try
        {
            var parsed = JObject.Parse(json);
            Utilities.Log($"Payload: {parsed}", Utilities.LogLevel.Debug);

            string payloadType   = parsed["type"]?.ToString();
            string payloadAction = parsed["action"]?.ToString();
            string payloadValue  = parsed["value"]?.ToString();

            if (payloadType == "workshop2playlist")
            {
                Utilities.Log($"Type: {payloadType} | Action: {payloadAction}", Utilities.LogLevel.Debug);
                switch (payloadAction)
                {
                    // v2: value is whatever the viewer typed; the link is found here, not in Streamer.bot.
                    case "addRequest":
                    // v1: value is an already cleaned workshop URL.
                    case "addWorkshopItem":
                    {
                        var request = RequestInfo.FromStreamerbot(parsed);
                        W2PCore.acknowledge(request);
                        Core.queueWorkshopItem(payloadValue, request);
                        break;
                    }
                    case "queueNext":
                        Core.nextRequestQueue();
                        break;
                    case "queueSkipNext":
                        Core.skipNextRequestQueue().Forget("Skip next request");
                        break;
                    case "queueReset":
                        Core.resetRequestQueue();
                        break;
                    case "pauseRequests":
                        Core.pauseRequests();
                        break;
                    case "toggleShuffle":
                        Core.toggleShuffle().Forget("Toggle shuffle");
                        break;
                    default:
                        Utilities.Log($"Unknown or missing action '{payloadAction}' in StreamerBot message.", Utilities.LogLevel.Warning);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Utilities.Log($"Failed to handle StreamerBot message: {ex}", Utilities.LogLevel.Error);
        }
    }
    
    
    // A request that can't be taken still gets an answer, so Streamer.bot can refund it.
    // Controls (next, skip, ...) are just ignored.
    private static void refuseIfRequest(string json)
    {
        try
        {
            var parsed = JObject.Parse(json);
            string action = parsed["action"]?.ToString();
            if (parsed["type"]?.ToString() == "workshop2playlist" && (action == "addRequest" || action == "addWorkshopItem"))
                W2PCore.refuseUnavailable(RequestInfo.FromStreamerbot(parsed));
        }
        catch (Exception ex)
        {
            Utilities.Log($"Failed to read StreamerBot message: {ex}", Utilities.LogLevel.Debug);
        }
    }

    private static bool KeyPressed(ConfigEntry<KeyCode> key)
    {
        return key.Value != KeyCode.None && Input.GetKeyDown(key.Value);
    }

    private void Update()
    {
        MainThread.Drain();
        Utilities.ProcessMessengerQueue();

        if (!Utilities.CanControlPlaylist())
            return;
        if (KeyPressed(keyToggleRequestsWindow))
            requestsWindowEnabled.Value = !requestsWindowEnabled.Value;
        if (KeyPressed(keyQueueNext))
            Core.nextRequestQueue();
        if (KeyPressed(keySkipNext))
            Core.skipNextRequestQueue().Forget("Skip next request");
        if (KeyPressed(keyResetQueue))
            Core.resetRequestQueue();
        if (KeyPressed(keyPauseRequests))
            Core.pauseRequests();
        if (KeyPressed(keyToggleShuffle))
            Core.toggleShuffle().Forget("Toggle shuffle");
    }
}
