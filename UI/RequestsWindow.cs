using System;
using System.Collections.Generic;
using Imui.Controls;
using Imui.Core;
using Imui.Rendering;
using Imui.Style;
using UnityEngine;
using ZeepSDK.Storage;
using ZeepSDK.UI;

namespace Workshop2Playlist.UI;

/// <summary>
/// The in-game requests window: the waiting count in its title and the waiting tracks, in play order.
/// Drawn by ZeepSDK's Imui loop, which runs in Unity's Update, so everything here is on the main thread.
/// </summary>
internal class RequestsWindow : IZeepGUIDrawer
{
    // Imui identifies a window by the title it was first drawn with; the shown title is set separately.
    private const string WindowId = "W2P track requests";
    private const string Title = "Track Requests";
    private const string RectFile = "requests-window";
    private const float DefaultWidth = 300f;
    private const float DefaultHeight = 200f;
    // Wait for the window to sit still this long before saving where it was moved to.
    private const float SaveDelaySeconds = 1f;

    private readonly IModStorage storage;
    // Where the window is and how big it is with the list showing (what gets saved).
    private ImRect? savedRect;
    private float listHeight;
    private ImRect lastRect;
    private float lastRectChange = -1f;
    private bool failedOnce;

    public RequestsWindow(IModStorage storage)
    {
        this.storage = storage;
        savedRect = LoadRect();
        listHeight = savedRect?.H ?? DefaultHeight;
    }

    public void OnZeepGUI(ImGui gui)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || Plugin.Core == null || !plugin.requestsWindowEnabled.Value || !Utilities.CanControlPlaylist())
            return;
        var requests = Plugin.Core.requests;
        if (requests.Count == 0 && plugin.requestsWindowHideWhenEmpty.Value)
            return;
        bool showList = plugin.requestsWindowShowList.Value;

        // Opacity only applies to the backgrounds; text stays solid.
        byte alpha = (byte)Mathf.RoundToInt(Mathf.Clamp01(plugin.requestsWindowOpacity.Value) * 255f);
        bool customColors = plugin.requestsWindowCustomColors.Value;
        var box = gui.Style.Window.Box;
        var titleBar = gui.Style.Window.TitleBar;
        if (customColors)
        {
            box.BackColor = plugin.requestsWindowBackgroundColor.Value;
            titleBar.BackColor = plugin.requestsWindowTitleBarColor.Value;
            titleBar.FrontColor = plugin.requestsWindowTextColor.Value;
        }
        box.BackColor.a = alpha;
        box.BorderColor.a = (byte)Math.Min((int)box.BorderColor.a, alpha);
        titleBar.BackColor.a = alpha;
        titleBar.FrontColor.a = 255;
        Color32 textColor = customColors ? (Color32)plugin.requestsWindowTextColor.Value : gui.Style.Text.Color;
        textColor.a = 255;

        gui.PushStyle(ref gui.Style.Window.Box, box);
        gui.PushStyle(ref gui.Style.Window.TitleBar, titleBar);
        try
        {
            // Without the list only the title bar shows, so there is nothing to resize.
            var flags = ImWindowFlag.NoCloseButton | (showList ? ImWindowFlag.None : ImWindowFlag.NoResizing);
            gui.BeginWindow(WindowId, savedRect ?? DefaultRect(gui), flags);
            try
            {
                if (gui.WindowManager.TryGetDrawingWindowId(out uint id))
                {
                    ref ImWindowState state = ref gui.WindowManager.GetWindowState(id);
                    state.Title = TitleText(requests.Count, Plugin.Core.requestsPaused);
                    FitHeight(gui, ref state, showList);
                    if (showList)
                        DrawList(gui, ImWindow.GetContentRect(gui, in state), requests, textColor);
                    TrackRect(state.Rect, showList);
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
        }
        finally
        {
            gui.PopStyle<ImStyleWindowTitleBar>();
            gui.PopStyle<ImStyleBox>();
        }
    }

    // With the list off the window shrinks to its title bar; turning it back on restores the height.
    // The top edge stays where it is either way (Imui's Y axis points up).
    private void FitHeight(ImGui gui, ref ImWindowState state, bool showList)
    {
        float titleHeight = ImWindow.GetTitleBarHeight(gui);
        if (showList && state.Rect.H > titleHeight + 1f)
        {
            // Showing the list at whatever height the user resized it to.
            listHeight = state.Rect.H;
            return;
        }
        float height = showList ? Math.Max(listHeight, ImWindow.MIN_HEIGHT) : titleHeight;
        if (Mathf.Approximately(state.Rect.H, height))
            return;
        float top = state.Rect.Top;
        state.Rect.H = height;
        state.Rect.Y = top - height;
    }

    // One line per track, as many as fit; the rest are summed up on the last line. The text is
    // drawn straight into the content area, outside the layout, so the window never scrolls.
    private static void DrawList(ImGui gui, ImRect content, IReadOnlyList<RequestQueue> requests, Color32 color)
    {
        if (requests.Count == 0)
            return;
        float rowHeight = gui.GetTextLineHeight() + 2f;
        int rows = Mathf.FloorToInt(content.H / rowHeight);
        if (rows <= 0)
            return;
        int shown = requests.Count <= rows ? requests.Count : rows - 1;
        for (int i = 0; i < shown; i++)
            gui.Text(LineText(i, requests[i]), color, Row(content, i, rowHeight), false, ImTextOverflow.Ellipsis);
        if (shown < requests.Count)
            gui.Text($"+{requests.Count - shown} more", color, Row(content, shown, rowHeight), false, ImTextOverflow.Ellipsis);
    }

    // The title with the count, e.g. "Track Requests - 2 (paused)".
    internal static string TitleText(int count, bool paused)
    {
        return paused ? $"{Title} - {count} (paused)" : $"{Title} - {count}";
    }

    // One list line: position and track name.
    internal static string LineText(int index, RequestQueue request)
    {
        return $"{index + 1}. {request.name}";
    }

    private static ImRect Row(ImRect content, int index, float rowHeight)
    {
        return new ImRect(content.X, content.Top - (index + 1) * rowHeight, content.W, rowHeight);
    }

    // Top right, below the game's own top bar; the user can move and resize it from there.
    private static ImRect DefaultRect(ImGui gui)
    {
        ImRect screen = gui.Canvas.SafeScreenRect;
        float width = Math.Min(DefaultWidth, screen.W);
        float height = Math.Min(DefaultHeight, screen.H);
        return new ImRect(screen.X + screen.W - width - 20f, screen.Y + screen.H - height - 120f, width, height);
    }

    // Remembers where the user moved or resized the window, saved once it stops changing. The
    // saved size is always the one with the list showing.
    private void TrackRect(ImRect rect, bool showList)
    {
        if (!showList)
            rect = new ImRect(rect.X, rect.Top - listHeight, rect.W, listHeight);
        float now = Time.unscaledTime;
        if (!rect.Equals(lastRect))
        {
            lastRect = rect;
            lastRectChange = now;
            return;
        }
        if (lastRectChange >= 0f && now - lastRectChange >= SaveDelaySeconds)
        {
            lastRectChange = -1f;
            if (!savedRect.HasValue || !savedRect.Value.Equals(rect))
            {
                savedRect = rect;
                SaveRect(rect);
            }
        }
    }

    private ImRect? LoadRect()
    {
        try
        {
            if (!storage.JsonFileExists(RectFile))
                return null;
            var values = storage.LoadFromJson<float[]>(RectFile);
            if (values == null || values.Length != 4 || values[2] < ImWindow.MIN_WIDTH || values[3] < ImWindow.MIN_HEIGHT)
                return null;
            return new ImRect(values[0], values[1], values[2], values[3]);
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't read the requests window position: " + e.Message, Utilities.LogLevel.Warning);
            return null;
        }
    }

    private void SaveRect(ImRect rect)
    {
        try
        {
            storage.SaveToJson(RectFile, new[] { rect.X, rect.Y, rect.W, rect.H });
        }
        catch (Exception e)
        {
            Utilities.Log("Couldn't save the requests window position: " + e.Message, Utilities.LogLevel.Warning);
        }
    }
}
