using System;
using System.Collections.Generic;
using System.Linq;
using Imui.Controls;
using Imui.Core;
using Imui.Rendering;
using Imui.Style;
using UnityEngine;
using ZeepSDK.Storage;
using ZeepSDK.UI;
using ZeepkistClient;

namespace Workshop2Playlist.UI;

public enum WindowColorMode
{
    Theme,
    Custom
}

/// <summary>
/// The in-game requests window: the waiting count in its title and the waiting tracks, in play order.
/// Drawn by ZeepSDK's Imui loop, which runs in Unity's Update, so everything here is on the main thread.
/// </summary>
internal class RequestsWindow : IZeepGUIDrawer
{
    // Imui identifies a window by the title it was first drawn with; the shown title is set separately.
    private const string WindowId = "W2P track requests";
    private const string Title = "Track Requests";
    // U+23F8 (pause symbol); Imui's font (NotoSansMono-Merged) has the glyph.
    private const string PausedIcon = "\u23F8";
    private static readonly Color32 PausedIconColor = new Color32(235, 45, 45, 255);
    private const string PositionFile = "requests-window";
    // Wait for the window to sit still this long before saving a move or taking a resize.
    private const float SettleSeconds = 0.75f;

    private readonly IModStorage storage;
    // Saved top-left corner (Imui's Y axis points up, so the top is Y + H).
    private Vector2? savedTopLeft;
    // The size (with the list showing) last taken from or written to the width/height settings.
    private Vector2 appliedSize = new Vector2(-1f, -1f);
    private bool? lastShowList;
    private ImRect lastRect;
    private float lastRectChange = -1f;
    private bool failedOnce;

    // The list shown, rebuilt only when the queue or the lobby playlist changes (not every frame).
    private List<RequestQueue> shown = new List<RequestQueue>();
    private bool shownDirty = true;
    private int shownQueueCount = -1;
    private RequestQueue shownQueueFirst;
    private RequestQueue shownQueueLast;
    private object shownPlaylist;
    private int shownPlaylistCount = -1;
    private int shownNextIndex = -1;

    // The theme's colors as last drawn, for "Copy theme colors".
    private Color32 themeBackground = new Color32(20, 20, 26, 255);
    private Color32 themeTitleBar = new Color32(41, 41, 51, 255);
    private Color32 themeText = new Color32(255, 255, 255, 255);

    public RequestsWindow(IModStorage storage)
    {
        this.storage = storage;
        savedTopLeft = LoadPosition();
        ZeepkistNetwork.LobbyPlaylistChanged += OnLobbyPlaylistChanged;
    }

    /// <summary>Stops listening for playlist changes (the plugin is being unloaded).</summary>
    public void Detach()
    {
        ZeepkistNetwork.LobbyPlaylistChanged -= OnLobbyPlaylistChanged;
    }

    private void OnLobbyPlaylistChanged() => shownDirty = true;

    /// <summary>Copies the current theme's colors into the custom colors and switches to them.</summary>
    public void CopyThemeColors()
    {
        var plugin = Plugin.Instance;
        plugin.requestsWindowBackgroundColor.Value = Opaque(themeBackground);
        plugin.requestsWindowTitleBarColor.Value = Opaque(themeTitleBar);
        plugin.requestsWindowTextColor.Value = Opaque(themeText);
        plugin.requestsWindowColorMode.Value = WindowColorMode.Custom;
    }

    private static Color Opaque(Color32 color)
    {
        color.a = 255;
        return color;
    }

    public void OnZeepGUI(ImGui gui)
    {
        themeBackground = gui.Style.Window.Box.BackColor;
        themeTitleBar = gui.Style.Window.TitleBar.BackColor;
        themeText = gui.Style.Text.Color;

        var plugin = Plugin.Instance;
        if (plugin == null || Plugin.Core == null || !plugin.requestsWindowEnabled.Value || !Utilities.CanControlPlaylist())
            return;
        var requests = DisplayedRequests(Plugin.Core.requests);
        if (requests.Count == 0 && plugin.requestsWindowHideWhenEmpty.Value)
            return;
        if (!NearRoundEnd(plugin.requestsWindowNearRoundEnd.Value, plugin.requestsWindowRoundEndSeconds.Value))
            return;
        bool showList = plugin.requestsWindowShowList.Value;

        // Opacity only applies to the backgrounds; text stays solid.
        byte alpha = (byte)Mathf.RoundToInt(Mathf.Clamp01(plugin.requestsWindowOpacity.Value) * 255f);
        bool customColors = plugin.requestsWindowColorMode.Value == WindowColorMode.Custom;
        var box = gui.Style.Window.Box;
        var titleBar = gui.Style.Window.TitleBar;
        if (customColors)
        {
            box.BackColor = plugin.requestsWindowBackgroundColor.Value;
            titleBar.BackColor = plugin.requestsWindowTitleBarColor.Value;
            titleBar.FrontColor = plugin.requestsWindowTextColor.Value;
        }
        box.BackColor.a = alpha;
        // Imui rounds the title bar and clips the content to the same corners.
        // The title bar's corners can't be rounder than half its height, so the window's aren't either,
        // or the title bar would show a second, tighter set of corners inside the window's.
        float radius = Math.Min(plugin.requestsWindowCornerRadius.Value, ImWindow.GetTitleBarHeight(gui) / 2f);
        box.BorderRadius = new ImRectRadius(radius);
        // The resize handle is a triangle cut by the bottom-right curve: grow it with the radius so
        // enough of it stays inside the window to see and grab.
        float handleSize = Math.Max(gui.Style.Window.ResizeHandleSize, radius * 1.6f);
        box.BorderColor.a = (byte)Math.Min((int)box.BorderColor.a, alpha);
        titleBar.BackColor.a = alpha;
        titleBar.FrontColor.a = 255;
        Color32 textColor = customColors ? (Color32)plugin.requestsWindowTextColor.Value : gui.Style.Text.Color;
        textColor.a = 255;

        gui.PushStyle(ref gui.Style.Window.Box, box);
        gui.PushStyle(ref gui.Style.Window.TitleBar, titleBar);
        gui.PushStyle(ref gui.Style.Window.ResizeHandleSize, handleSize);
        try
        {
            // Without the list only the title bar shows, so there is nothing to resize.
            var flags = ImWindowFlag.NoCloseButton | (showList ? ImWindowFlag.None : ImWindowFlag.NoResizing);
            gui.BeginWindow(WindowId, InitialRect(gui, showList), flags);
            ImRect windowRect = default;
            int windowOrder = -1;
            string pausedPrefix = null;
            try
            {
                if (gui.WindowManager.TryGetDrawingWindowId(out uint id))
                {
                    ref ImWindowState state = ref gui.WindowManager.GetWindowState(id);
                    windowRect = state.Rect;
                    windowOrder = state.Order;
                    if (Plugin.Core.requestsPaused)
                    {
                        // The title bar draws in one color, so it gets blank space where the pause
                        // icon goes and the icon is drawn over it in red (below).
                        pausedPrefix = $"{Title} - {requests.Count} ";
                        state.Title = pausedPrefix + IconSpace(gui);
                    }
                    else
                        state.Title = TitleText(requests.Count);
                    UpdateSize(gui, ref state, showList);
                    if (showList)
                        DrawList(gui, ImWindow.GetContentRect(gui, in state), requests,
                            plugin.requestsWindowMaxTracks.Value, textColor,
                            plugin.requestsWindowNextSeparatorColor.Value,
                            plugin.requestsWindowUpcomingSeparatorColor.Value);
                }
            }
            catch (Exception e)
            {
                // Logged once; a broken frame shouldn't flood the log every Update.
                if (!failedOnce)
                    Utilities.Log("Requests window failed to draw: " + e, Utilities.LogLevel.Error);
                failedOnce = true;
            }
            gui.EndWindow();
            if (pausedPrefix != null && windowOrder >= 0)
                DrawPausedIcon(gui, windowRect, windowOrder, pausedPrefix);
        }
        finally
        {
            gui.PopStyle<float>();
            gui.PopStyle<ImStyleWindowTitleBar>();
            gui.PopStyle<ImStyleBox>();
        }
    }

    // With "Show only near round end" on, true once the round timer is below its seconds setting.
    // Also true when there's no running timer (between rounds), so the window is up while the next
    // track loads. Always true with the option off.
    private static bool NearRoundEnd(bool enabled, int underSeconds)
    {
        if (!enabled)
            return true;
        double? left = Utilities.RoundSecondsLeft();
        return left == null || left.Value < underSeconds;
    }

    // The requests to show: only those whose track is still on the playlist (with "Keep on playlist
    // change" off, a new playlist can leave some behind that can't play), and the one the lobby
    // will play next first, in case the host picked a later request in the playlist menu.
    // Rebuilt only when something it depends on changed: the playlist (the server sent a new one,
    // or it was replaced or edited here) or the queue (every change to it adds or removes entries).
    private List<RequestQueue> DisplayedRequests(IReadOnlyList<RequestQueue> queue)
    {
        var lobby = ZeepkistNetwork.CurrentLobby;
        var playlist = lobby?.Playlist;
        int next = lobby?.NextPlaylistIndex ?? -1;
        var first = queue.Count > 0 ? queue[0] : null;
        var last = queue.Count > 0 ? queue[queue.Count - 1] : null;
        if (!shownDirty && queue.Count == shownQueueCount && first == shownQueueFirst && last == shownQueueLast
            && ReferenceEquals(playlist, shownPlaylist) && (playlist?.Count ?? -1) == shownPlaylistCount
            && next == shownNextIndex)
            return shown;
        shownDirty = false;
        shownQueueCount = queue.Count;
        shownQueueFirst = first;
        shownQueueLast = last;
        shownPlaylist = playlist;
        shownPlaylistCount = playlist?.Count ?? -1;
        shownNextIndex = next;

        shown = new List<RequestQueue>(queue.Count);
        if (playlist == null || queue.Count == 0)
            return shown;
        var onPlaylist = new HashSet<string>(playlist.Select(l => l.UID));
        foreach (var request in queue)
            if (onPlaylist.Contains(request.uid))
                shown.Add(request);
        if (shown.Count > 1 && next >= 0 && next < playlist.Count)
        {
            int index = shown.FindIndex(r => r.uid == playlist[next].UID);
            if (index > 0)
            {
                var picked = shown[index];
                shown.RemoveAt(index);
                shown.Insert(0, picked);
            }
        }
        return shown;
    }

    private static ImTextSettings TitleTextSettings(ImGui gui) =>
        new ImTextSettings(gui.Style.Layout.TextSize, gui.Style.Window.TitleBar.Alignment, false,
            gui.Style.Window.TitleBar.Overflow);

    // Spaces about as wide as the pause icon.
    private static string IconSpace(ImGui gui)
    {
        var settings = TitleTextSettings(gui);
        float icon = gui.MeasureTextSize(PausedIcon, in settings).x;
        float space = gui.MeasureTextSize(" ", in settings).x;
        int count = space > 0f ? Mathf.Max(1, Mathf.CeilToInt(icon / space)) : 1;
        return new string(' ', count);
    }

    // Draws the red pause icon where the title left room for it, laid out the way Imui lays out
    // the title text (ImWindow.DrawTitleBar), just above the title bar.
    private static void DrawPausedIcon(ImGui gui, ImRect window, int order, string prefix)
    {
        var settings = TitleTextSettings(gui);
        ImRect titleBar = ImWindow.GetTitleBarRect(gui, window);
        ImRect textRect = titleBar.TakeLeft(titleBar.W - (gui.GetRowHeight() - gui.Style.Layout.InnerSpacing))
            .WithPadding(gui.Style.Layout.InnerSpacing);
        float titleWidth = gui.MeasureTextSize(prefix + IconSpace(gui), in settings).x;
        // Too narrow: Imui cuts the title short, so there's no room for the icon.
        if (titleWidth > textRect.W)
            return;
        float x = textRect.X + (textRect.W - titleWidth) * settings.Align.X + gui.MeasureTextSize(prefix, in settings).x;
        float iconWidth = gui.MeasureTextSize(PausedIcon, in settings).x;
        var iconRect = new ImRect(x, textRect.Y, iconWidth + 1f, textRect.H);
        var iconSettings = new ImTextSettings(settings.Size, new ImAlignment(0f, settings.Align.Y), false, ImTextOverflow.Overflow);
        gui.Canvas.PushOrder((order + 1) * 128 + 65);
        try
        {
            gui.Canvas.Text(PausedIcon, PausedIconColor, in iconRect, in iconSettings);
        }
        finally
        {
            gui.Canvas.PopOrder();
        }
    }

    // Only used the first time the window is drawn: the saved position (top right by default)
    // and the size from the settings.
    private ImRect InitialRect(ImGui gui, bool showList)
    {
        var plugin = Plugin.Instance;
        float width = plugin.requestsWindowWidth.Value;
        float height = showList ? plugin.requestsWindowHeight.Value : ImWindow.GetTitleBarHeight(gui);
        ImRect screen = gui.Canvas.SafeScreenRect;
        Vector2 topLeft = savedTopLeft ?? new Vector2(screen.X + screen.W - width - 20f, screen.Y + screen.H - 120f);
        return new ImRect(topLeft.x, topLeft.y - height, width, height);
    }

    // Keeps the window size and the width/height settings in step: a changed setting resizes the
    // window, and a resize by its corner is written back to the settings once it's done. With the
    // list off the window shrinks to its title bar. The top edge stays put either way.
    private void UpdateSize(ImGui gui, ref ImWindowState state, bool showList)
    {
        var plugin = Plugin.Instance;
        var configured = new Vector2(plugin.requestsWindowWidth.Value, plugin.requestsWindowHeight.Value);
        float titleHeight = ImWindow.GetTitleBarHeight(gui);
        float now = Time.unscaledTime;

        bool settingsChanged = configured != appliedSize;
        bool listToggled = lastShowList != showList;
        bool wasShowingList = lastShowList == true;
        lastShowList = showList;
        // The list was turned off before a resize by the corner settled: keep the new size.
        if (listToggled && wasShowingList && !settingsChanged
            && (state.Rect.W != appliedSize.x || state.Rect.H != appliedSize.y))
        {
            WriteSize(new Vector2(state.Rect.W, state.Rect.H));
            configured = appliedSize;
        }
        if (settingsChanged || listToggled)
        {
            appliedSize = configured;
            SetSize(ref state, configured.x, showList ? configured.y : titleHeight);
        }
        else if (!showList && !Mathf.Approximately(state.Rect.H, titleHeight))
        {
            SetSize(ref state, appliedSize.x, titleHeight);
        }

        // Wait until the window stops changing, then save a move or take a resize.
        if (!state.Rect.Equals(lastRect))
        {
            lastRect = state.Rect;
            lastRectChange = now;
            return;
        }
        if (lastRectChange < 0f || now - lastRectChange < SettleSeconds)
            return;
        lastRectChange = -1f;

        var topLeft = new Vector2(state.Rect.X, state.Rect.Top);
        if (savedTopLeft != topLeft)
        {
            savedTopLeft = topLeft;
            SavePosition(topLeft);
        }
        var size = new Vector2(state.Rect.W, showList ? state.Rect.H : appliedSize.y);
        if (size != appliedSize)
        {
            WriteSize(size);
            SetSize(ref state, appliedSize.x, showList ? appliedSize.y : titleHeight);
            lastRect = state.Rect;
        }
    }

    private void WriteSize(Vector2 size)
    {
        var plugin = Plugin.Instance;
        plugin.requestsWindowWidth.Value = Mathf.RoundToInt(size.x);
        plugin.requestsWindowHeight.Value = Mathf.RoundToInt(size.y);
        // The settings may have clamped or rounded it: show what was saved.
        appliedSize = new Vector2(plugin.requestsWindowWidth.Value, plugin.requestsWindowHeight.Value);
    }

    /// <summary>
    /// On shutdown: saves a move or resize that hadn't settled yet, so it isn't lost.
    /// </summary>
    public void SavePending()
    {
        if (lastRectChange < 0f)
            return;
        lastRectChange = -1f;
        try
        {
            var topLeft = new Vector2(lastRect.X, lastRect.Top);
            if (savedTopLeft != topLeft)
            {
                savedTopLeft = topLeft;
                SavePosition(topLeft);
            }
            // Only if the settings still hold the size last applied: one changed since (e.g. while
            // the window was off) wins over an unsettled resize.
            var plugin = Plugin.Instance;
            var configured = new Vector2(plugin.requestsWindowWidth.Value, plugin.requestsWindowHeight.Value);
            if (lastShowList == true && configured == appliedSize
                && (lastRect.W != appliedSize.x || lastRect.H != appliedSize.y))
                WriteSize(new Vector2(lastRect.W, lastRect.H));
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't save the requests window: " + e.Message, Utilities.LogLevel.Warning);
        }
    }

    private static void SetSize(ref ImWindowState state, float width, float height)
    {
        float top = state.Rect.Top;
        state.Rect.W = width;
        state.Rect.H = height;
        state.Rect.Y = top - height;
    }

    // One line per row, as many as fit; if they don't all fit, the last line sums up the tracks
    // left out. Everything is drawn straight into the content area, outside the layout, so the
    // window never scrolls.
    // The next track sits under a "Next" separator and the rest under "Upcoming".
    private static void DrawList(ImGui gui, ImRect content, IReadOnlyList<RequestQueue> requests, int maxTracks,
        Color32 color, Color32 nextColor, Color32 upcomingColor)
    {
        if (requests.Count == 0)
            return;
        float rowHeight = gui.GetTextLineHeight() + 2f;
        int fit = Mathf.FloorToInt(content.H / rowHeight);
        if (fit <= 0)
            return;

        // Rows: a separator label (isLabel) or a track; index is the track's place in the queue.
        // Only the first maxTracks tracks get a row; the rest go in the "+N more" line.
        int tracks = Math.Min(requests.Count, Math.Max(1, maxTracks));
        var rows = new List<(string text, bool isLabel, int index)>(tracks + 2);
        rows.Add(("Next", true, -1));
        rows.Add((LineText(requests[0]), false, 0));
        if (tracks > 1)
            rows.Add(("Upcoming", true, -1));
        for (int i = 1; i < tracks; i++)
            rows.Add((LineText(requests[i]), false, i));
        bool cappedByMax = tracks < requests.Count;

        // Room for every row, plus the "+N more" line when some tracks are left out by the maximum.
        int shownRows = rows.Count + (cappedByMax ? 1 : 0) <= fit ? rows.Count : fit - 1;
        // Don't end on a separator with nothing under it.
        if (shownRows < rows.Count && shownRows > 0 && rows[shownRows - 1].isLabel)
            shownRows--;
        int shownTracks = 0;

        for (int row = 0; row < shownRows; row++)
        {
            var (text, isLabel, _) = rows[row];
            ImRect rect = Row(content, row, rowHeight);
            if (isLabel)
            {
                // Each separator has its own color (line and label) so it stands out from the tracks.
                Color32 separatorColor = row == 0 ? nextColor : upcomingColor;
                separatorColor.a = 255;
                var separator = gui.Style.Separator;
                separator.TextColor = separatorColor;
                separator.Color = separatorColor;
                gui.PushStyle(ref gui.Style.Separator, separator);
                try
                {
                    ImSeparator.Separator(gui, text, rect);
                }
                finally
                {
                    gui.PopStyle<ImStyleSeparator>();
                }
                continue;
            }
            gui.Text(text, color, rect, false, ImTextOverflow.Ellipsis);
            shownTracks++;
        }

        if (shownTracks < requests.Count)
            gui.Text($"+{requests.Count - shownTracks} more", color, Row(content, shownRows, rowHeight), false, ImTextOverflow.Ellipsis);
    }

    // The title with the count, e.g. "Track Requests - 2" (while paused a red icon is drawn after it).
    internal static string TitleText(int count)
    {
        return $"{Title} - {count}";
    }

    // One list line: the track name.
    internal static string LineText(RequestQueue request)
    {
        return request.name;
    }

    private static ImRect Row(ImRect content, int index, float rowHeight)
    {
        return new ImRect(content.X, content.Top - (index + 1) * rowHeight, content.W, rowHeight);
    }

    private Vector2? LoadPosition()
    {
        try
        {
            if (!storage.JsonFileExists(PositionFile))
                return null;
            var values = storage.LoadFromJson<float[]>(PositionFile);
            if (values == null)
                return null;
            if (values.Length == 2)
                return new Vector2(values[0], values[1]);
            // Earlier test builds saved the whole rect (x, y, width, height).
            if (values.Length == 4)
                return new Vector2(values[0], values[1] + values[3]);
            return null;
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't read the requests window position: " + e.Message, Utilities.LogLevel.Warning);
            return null;
        }
    }

    private void SavePosition(Vector2 topLeft)
    {
        try
        {
            storage.SaveToJson(PositionFile, new[] { topLeft.x, topLeft.y });
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't save the requests window position: " + e.Message, Utilities.LogLevel.Warning);
        }
    }
}
