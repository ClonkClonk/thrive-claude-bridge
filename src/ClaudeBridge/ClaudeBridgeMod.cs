namespace ClaudeBridge;

using System;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using Godot;

/// <summary>
///   Stage 1 "hello world" of the ClaudeBridge: shows a marker in the game and answers a local ping,
///   so we can check that code mods load in this Thrive build and that the local server works.
/// </summary>
public class ClaudeBridgeMod : IMod
{
    public const int Port = 47811;

    private IModInterface? modInterface;
    private HttpListener? listener;
    private Thread? listenerThread;
    private CanvasLayer? overlay;
    private volatile string currentSceneName = "unknown";
    private DateTime startedAt;

    public bool Initialize(IModInterface modInterface, ModInfo currentModInfo)
    {
        this.modInterface = modInterface;
        startedAt = DateTime.UtcNow;
        GD.Print("[ClaudeBridge] Initialize, mod version ", currentModInfo.Version);

        modInterface.OnSceneChanged += OnSceneChanged;

        try
        {
            listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            listenerThread = new Thread(ListenLoop) { IsBackground = true, Name = "ClaudeBridgeHttp" };
            listenerThread.Start();
            GD.Print("[ClaudeBridge] Listening on http://localhost:", Port, "/ping");
        }
        catch (Exception e)
        {
            // The marker still shows, so a failing server is visible separately from a failing mod load
            GD.PrintErr("[ClaudeBridge] Could not start local server: ", e);
            listener = null;
        }

        return true;
    }

    public bool Unload()
    {
        if (modInterface != null)
            modInterface.OnSceneChanged -= OnSceneChanged;

        try
        {
            listener?.Stop();
            listener?.Close();
        }
        catch (Exception e)
        {
            GD.PrintErr("[ClaudeBridge] Error stopping server: ", e);
        }

        listener = null;

        if (overlay != null && GodotObject.IsInstanceValid(overlay))
            overlay.QueueFree();

        overlay = null;
        GD.Print("[ClaudeBridge] Unloaded");
        return true;
    }

    public void CanAttachNodes(Node currentScene)
    {
        currentSceneName = currentScene.Name;

        overlay = new CanvasLayer { Layer = 128, Name = "ClaudeBridgeOverlay" };
        var label = new Label
        {
            Text = listener != null ?
                $"ClaudeBridge aktiv (localhost:{Port})" :
                "ClaudeBridge geladen, Server-Fehler (siehe Log)",
            Position = new Vector2(12, 8),
        };
        label.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1.0f));
        label.AddThemeFontSizeOverride("font_size", 18);
        overlay.AddChild(label);

        // Attach to the root so the marker survives scene changes
        modInterface!.SceneTree.Root.CallDeferred(Node.MethodName.AddChild, overlay);
    }

    private void OnSceneChanged(Node newScene)
    {
        currentSceneName = newScene.Name;
        GD.Print("[ClaudeBridge] Scene changed to ", currentSceneName);
    }

    private void ListenLoop()
    {
        while (listener is { IsListening: true })
        {
            HttpListenerContext context;
            try
            {
                context = listener.GetContext();
            }
            catch (Exception)
            {
                // Listener was stopped
                return;
            }

            try
            {
                HandleRequest(context);
            }
            catch (Exception e)
            {
                GD.PrintErr("[ClaudeBridge] Request failed: ", e);
            }
        }
    }

    private void HandleRequest(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath ?? "/";
        object body;
        int status = 200;

        if (path == "/ping")
        {
            body = new
            {
                ok = true,
                mod = "ClaudeBridge",
                stage = 1,
                scene = currentSceneName,
                uptimeSeconds = (int)(DateTime.UtcNow - startedAt).TotalSeconds,
            };
        }
        else
        {
            status = 404;
            body = new { ok = false, error = "unknown path", path };
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.OutputStream.Close();
    }
}
