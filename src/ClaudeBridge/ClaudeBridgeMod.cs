namespace ClaudeBridge;

using System;
using System.Globalization;
using Godot;

/// <summary>
///   Entry point of the ClaudeBridge mod. Starts the local server and shows a small marker in the game.
/// </summary>
public class ClaudeBridgeMod : IMod
{
    public const int Port = 47811;
    public const int Stage = 2;

    private IModInterface? modInterface;
    private MainThreadDispatcher? dispatcher;
    private BridgeServer? server;
    private CanvasLayer? overlay;
    private volatile string currentSceneName = "unknown";
    private DateTime startedAt;
    private string modVersion = "?";

    public bool Initialize(IModInterface modInterface, ModInfo currentModInfo)
    {
        this.modInterface = modInterface;
        startedAt = DateTime.UtcNow;
        modVersion = currentModInfo.Version;
        GD.Print("[ClaudeBridge] Initialize, mod version ", modVersion);

        modInterface.OnSceneChanged += OnSceneChanged;

        try
        {
            dispatcher = new MainThreadDispatcher(modInterface.SceneTree);
            server = new BridgeServer(Port, dispatcher);
            RegisterRoutes(server);
            server.Start();
            GD.Print("[ClaudeBridge] Listening on http://localhost:", Port, "/");
        }
        catch (Exception e)
        {
            // The marker still shows, so a failing server is visible separately from a failing mod load
            GD.PrintErr("[ClaudeBridge] Could not start local server: ", e);
            server = null;
        }

        return true;
    }

    public bool Unload()
    {
        if (modInterface != null)
            modInterface.OnSceneChanged -= OnSceneChanged;

        server?.Dispose();
        server = null;
        dispatcher?.Dispose();
        dispatcher = null;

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
            Text = server != null ?
                $"ClaudeBridge aktiv (localhost:{Port}, Etappe {Stage})" :
                "ClaudeBridge geladen, Server-Fehler (siehe Log)",
            Position = new Vector2(12, 8),
        };
        label.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1.0f));
        label.AddThemeFontSizeOverride("font_size", 18);
        overlay.AddChild(label);

        // Attach to the root so the marker survives scene changes
        modInterface!.SceneTree.Root.CallDeferred(Node.MethodName.AddChild, overlay);
    }

    private void RegisterRoutes(BridgeServer bridge)
    {
        bridge.OnBackground("/ping", _ => new
        {
            ok = true,
            mod = "ClaudeBridge",
            version = modVersion,
            stage = Stage,
            scene = currentSceneName,
            uptimeSeconds = (int)(DateTime.UtcNow - startedAt).TotalSeconds,
        });

        bridge.OnMainThread("/state", _ => StateReader.GetState(modInterface!.CurrentScene));

        bridge.OnMainThread("/surroundings", request =>
        {
            float radius = 80;
            var raw = request.QueryString["radius"];
            if (raw != null && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                radius = Math.Clamp(parsed, 5, 300);

            return StateReader.GetSurroundings(modInterface!.CurrentScene, radius);
        });
    }

    private void OnSceneChanged(Node newScene)
    {
        currentSceneName = newScene.Name;
        GD.Print("[ClaudeBridge] Scene changed to ", currentSceneName);
    }
}
