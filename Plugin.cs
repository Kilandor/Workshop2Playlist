using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Workshop2Playlist.Commands;
using ZeepSDK.ChatCommands;
using ZeepSDK.Racing;
using ZeepSDK.Scripting;

namespace Workshop2Playlist;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
[BepInDependency("ZeepSDK")]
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
    public ConfigEntry<bool> randomPackSelection;
    public ConfigEntry<bool> keepRequestsOnPlaylistLoad;
    public ConfigEntry<bool> preDownloadEnabled;
    public ConfigEntry<bool> autoQueueEnabled;
    
    public static ConfigEntry<KeyCode> keyQueueNext { get; private set; }
    

    private void Awake()
    {
        Instance = this;
        Core = new W2PCore();
        baseLogger = Logger;
        ConfigSetup();

        harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        harmony.PatchAll();
        
        //Register Chat Commands
        ChatCommandApi.RegisterLocalChatCommand<ResetRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<SkipNextRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<NextRequestQueue>();
        ChatCommandApi.RegisterLocalChatCommand<ToggleShuffle>();
        ChatCommandApi.RegisterLocalChatCommand<StopAutoQueue>();
        
        RacingApi.LevelLoaded += Core.levelLoaded;
        //Register Events
        ZtreamerBot.Plugin.Instance.StreamerBotUDPAction += OnStreamerbotUDPEvent;
        
        //Register Zua Functions
        ScriptingApi.RegisterFunction<ZuaFunctions.AddWorkshopItem>();
       
        Logger.LogInfo($"Plugin {MyPluginInfo.PLUGIN_GUID} is loaded!");
    }

    private void OnDestroy()
    {
        RacingApi.LevelLoaded -= Core.levelLoaded;
        ZtreamerBot.Plugin.Instance.StreamerBotUDPAction -= OnStreamerbotUDPEvent;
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

    private void ConfigSetup()
    {
        modEnabled = Config.Bind("1. General", "Plugin Enabled", true, "Is the plugin currently enabled?");
        messengerDuration = Config.Bind("1. General", "Messenger duration", 5f, "How long the message shows up for.");
        maxPackLimit = Config.Bind("1. General", "Maximum pack import", 5,
            new ConfigDescription(Tooltip("The maximum number of tracks from a pack to import, picked at random unless \"Random pack selection\" is off."),
                new AcceptableValueRange<int>(1, 100)));
        maxRequestsPerUser = Config.Bind("1. General", "Maximum requests per user", 0,
            new ConfigDescription(Tooltip("How many requested tracks one user can have waiting in the queue at once (0 = unlimited). " +
                "A slot frees up once the track is played, skipped or removed from the playlist."),
                new AcceptableValueRange<int>(0, 100)));
        packCountsAsOne = Config.Bind("1. General", "Pack counts as one request", false,
            Tooltip("For the per-user limit, count a pack as a single request instead of one per track. " +
            "Its slot frees up once all of its tracks are played, skipped or removed."));
        randomPackSelection = Config.Bind("1. General", "Random pack selection", true,
            Tooltip("When a pack has more tracks than can be added, pick them at random. Disable to take them in the pack's own order, from the start."));
        keepRequestsOnPlaylistLoad = Config.Bind("1. General", "Keep requests on playlist change", true,
            Tooltip("When you load a different playlist, add the tracks still waiting in the request queue to the end of the new one, so the queue keeps working."));
        preDownloadEnabled = Config.Bind("1. General", "Pre-download workshop items", true,
            Tooltip("Download a requested workshop item (subscribing if the game's auto-subscribe setting is on) before adding its levels to the playlist. " +
            "Avoids errors when an item is downloaded on demand as its level comes up. Disable to add levels immediately and let the game download them."));
        autoQueueEnabled = Config.Bind("1. General", "Auto-queue requests", true,
            Tooltip("After pressing queue next once, keep queuing the next request each time a level starts until the request queue is empty. " +
            "With shuffle off, the playlist then resumes at the track that was coming up before. Disable to queue one request per press."));
        
        keyQueueNext = Config.Bind("2. Keys", "queueNext", KeyCode.Keypad5, "Key to press to queue the next request track.");
        
        debugEnabled = Config.Bind("9. Dev / Debug", "Debug Logs", false, "Provides extra output in logs for troubleshooting.");
        
    }
    
    // Raised on ZtreamerBot's UDP listener thread; hand off to the main thread.
    public static void OnStreamerbotUDPEvent(string json)
    {
        MainThread.Run(() => HandleStreamerbotMessage(json));
    }

    private static void HandleStreamerbotMessage(string json)
    {
        if (!Utilities.CanControlPlaylist())
            return;
    
        Utilities.Log($"Received StreamerBot message: {json}", Utilities.LogLevel.Debug);
        try
        {
            var parsed = JObject.Parse(json);
            Utilities.Log($"Payload: {parsed}", Utilities.LogLevel.Debug);

            string payloadType   = parsed["type"]?.ToString();
            string payloadAction = parsed["action"]?.ToString();
            string payloadValue  = parsed["value"]?.ToString();
            
            // Extract user-related fields for error handling
            string payloadUser = parsed["user"]?.ToString();
            string payloadRewardId = parsed["rewardId"]?.ToString();
            string payloadRedemptionId = parsed["redemptionId"]?.ToString();

        
            if (payloadType == "workshop2playlist")
            {
                Utilities.Log($"Type: {payloadType} | Action: {payloadAction}", Utilities.LogLevel.Debug);
                switch (payloadAction)
                {
                    case "addWorkshopItem":
                        Core.queueWorkshopItem(payloadValue, payloadUser, payloadRewardId, payloadRedemptionId);
                        break;
                    case "queueNext":
                        Core.nextRequestQueue();
                        break;
                    case "queueSkipNext":
                        Core.skipNextRequestQueue().Forget("Skip next request");
                        break;
                    case "queueReset":
                        Core.resetRequestQueue();
                        break;
                    case "autoQueueStop":
                        Core.stopAutoQueue();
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
    
    
    private void Update()
    {
        MainThread.Drain();
        Utilities.ProcessMessengerQueue();

        if (Input.GetKeyDown(keyQueueNext.Value) && Utilities.CanControlPlaylist())
        {
            Core.nextRequestQueue();
        }
    }
}
