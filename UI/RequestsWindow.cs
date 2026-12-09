using System;
using Imui.Controls;
using Imui.Core;
using Imui.Rendering;
using Imui.Style;
using UnityEngine;
using ZeepSDK.Storage;
using ZeepSDK.UI;

namespace Workshop2Playlist.UI;

/// <summary>
/// The in-game requests window: how many requests are waiting and which tracks, in play order.
/// Drawn by ZeepSDK's Imui loop, which runs in Unity's Update, so everything here is on the main thread.
/// </summary>
internal class RequestsWindow : IZeepGUIDrawer
{
    private const string Title = "Track requests";
    private const string RectFile = "requests-window";
    private const float DefaultWidth = 320f;
    private const float DefaultHeight = 220f;
    // Wait for the window to sit still this long before saving where it was moved to.
    private const float SaveDelaySeconds = 1f;

    private readonly IModStorage storage;
    private ImRect? savedRect;
    private ImRect lastRect;
    private float lastRectChange = -1f;
    private bool failedOnce;

    public RequestsWindow(IModStorage storage)
    {
        this.storage = storage;
        savedRect = LoadRect();
    }

    public void OnZeepGUI(ImGui gui)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || Plugin.Core == null || !plugin.requestsWindowEnabled.Value || !Utilities.CanControlPlaylist())
            return;
        bool showCount = plugin.requestsWindowShowCount.Value;
        bool showList = plugin.requestsWindowShowList.Value;
        var requests = Plugin.Core.requests;
        if ((!showCount && !showList) || (requests.Count == 0 && plugin.requestsWindowHideWhenEmpty.Value))
            return;

        // Only the backgrounds are see-through; text stays fully readable.
        byte alpha = (byte)Mathf.RoundToInt(Mathf.Clamp01(plugin.requestsWindowOpacity.Value) * 255f);
        var box = gui.Style.Window.Box;
        box.BackColor.a = alpha;
        box.BorderColor.a = (byte)Math.Min((int)box.BorderColor.a, alpha);
        var titleBar = gui.Style.Window.TitleBar;
        titleBar.BackColor.a = alpha;
        gui.PushStyle(ref gui.Style.Window.Box, box);
        gui.PushStyle(ref gui.Style.Window.TitleBar, titleBar);
        try
        {
            gui.BeginWindow(Title, savedRect ?? DefaultRect(gui), ImWindowFlag.NoCloseButton);
            try
            {
                DrawContents(gui, requests, showCount, showList);
                TrackRect(gui);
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

    private static void DrawContents(ImGui gui, System.Collections.Generic.IReadOnlyList<RequestQueue> requests,
        bool showCount, bool showList)
    {
        if (showCount)
            gui.Text(CountText(requests.Count, Plugin.Core.requestsPaused));
        if (!showList || requests.Count == 0)
            return;
        if (showCount)
            gui.Separator();

        gui.BeginScrollable();
        for (int i = 0; i < requests.Count; i++)
            gui.Text(LineText(i, requests[i]), false, ImTextOverflow.Ellipsis);
        gui.EndScrollable();
    }

    // The count line, e.g. "2 requests waiting (paused)".
    internal static string CountText(int count, bool paused)
    {
        string text = count == 1 ? "1 request waiting" : $"{count} requests waiting";
        return paused ? text + " (paused)" : text;
    }

    // One list line: position, track and who asked for it.
    internal static string LineText(int index, RequestQueue request)
    {
        string requester = request.request?.User ?? "";
        string line = $"{index + 1}. {request.name}";
        return requester != "" ? line + $"  ({requester})" : line;
    }

    // Top right, below the game's own top bar; the user can move and resize it from there.
    private static ImRect DefaultRect(ImGui gui)
    {
        ImRect screen = gui.Canvas.SafeScreenRect;
        float width = Math.Min(DefaultWidth, screen.W);
        float height = Math.Min(DefaultHeight, screen.H);
        return new ImRect(screen.X + screen.W - width - 20f, screen.Y + screen.H - height - 120f, width, height);
    }

    // Remembers where the user moved or resized the window, saved once it stops changing.
    private void TrackRect(ImGui gui)
    {
        if (!gui.WindowManager.TryGetDrawingWindowId(out uint id))
            return;
        ImRect rect = gui.WindowManager.GetWindowState(id).Rect;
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
