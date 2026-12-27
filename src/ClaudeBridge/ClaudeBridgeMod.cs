namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

/// <summary>
///   Entry point of the ClaudeBridge mod. Starts the local server and shows a small marker in the game.
/// </summary>
public class ClaudeBridgeMod : IMod
{
    public const int Port = 47811;
    public const int Stage = 7;

    private IModInterface? modInterface;
    private MainThreadDispatcher? dispatcher;
    private BridgeServer? server;
    private CanvasLayer? overlay;
    private volatile string currentSceneName = "unknown";
    private DateTime startedAt;
    private string modVersion = "?";
    private string token = string.Empty;
    private Autopilot? autopilot;

    public bool Initialize(IModInterface modInterface, ModInfo currentModInfo)
    {
        this.modInterface = modInterface;
        startedAt = DateTime.UtcNow;
        modVersion = currentModInfo.Version;
        GD.Print("[ClaudeBridge] Initialize, mod version ", modVersion);

        modInterface.OnSceneChanged += OnSceneChanged;

        autopilot = new Autopilot();
        modInterface.SceneTree.ProcessFrame += OnProcessFrame;
        token = CreateToken();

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
        {
            modInterface.OnSceneChanged -= OnSceneChanged;
            modInterface.SceneTree.ProcessFrame -= OnProcessFrame;
        }

        if (autopilot is { InControl: true })
            autopilot.ReleaseControl();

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

        bridge.OnMainThread("/autopilot", _ => autopilot!.Status());
        bridge.OnMainThread("/events", request => autopilot!.Events(ReadBool(request, "clear") == true));

        Controlled(bridge, "/control/take", _ => autopilot!.TakeControl(modInterface!.CurrentScene));
        Controlled(bridge, "/control/release", _ => autopilot!.ReleaseControl());
        Controlled(bridge, "/pause", _ => autopilot!.Pause("paused by Claude"));
        Controlled(bridge, "/resume", _ => autopilot!.Resume());
        bridge.OnMainThread("/extinction", _ => ExtinctionBridge.State(modInterface!.CurrentScene));
        Controlled(bridge, "/extinction/move", request =>
            ExtinctionBridge.Move(modInterface!.CurrentScene, ReadInt(request, "patch") ?? -1));
        bridge.OnMainThread("/revert", _ => RevertBridge.State(modInterface!.CurrentScene));
        Controlled(bridge, "/saves/load", request => RevertBridge.Load(request.QueryString["name"] ?? string.Empty));
        Controlled(bridge, "/revert/accept", _ => RevertBridge.Accept(modInterface!.CurrentScene));
        Controlled(bridge, "/goal", request => autopilot!.SetGoal(request.QueryString["mode"] ?? "idle",
            ReadCompounds(request.QueryString["compounds"]), ReadTarget(request)));
        Controlled(bridge, "/action", request =>
            autopilot!.DoAction(modInterface!.CurrentScene, request.QueryString["name"] ?? string.Empty));
        bridge.OnMainThread("/editor/state", _ => EditorBridge.GetState(modInterface!.CurrentScene));
        bridge.OnMainThread("/editor/prediction", _ => EditorBridge.Prediction(modInterface!.CurrentScene));
        bridge.OnMainThread("/editor/positions", request => EditorBridge.ValidPositions(modInterface!.CurrentScene,
            request.QueryString["organelle"] ?? string.Empty, ReadInt(request, "limit") ?? 20));
        Controlled(bridge, "/editor/enter", _ => EditorBridge.Enter(modInterface!.CurrentScene, autopilot!));
        Controlled(bridge, "/editor/place", request => EditorBridge.Place(modInterface!.CurrentScene,
            request.QueryString["organelle"] ?? string.Empty, ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0,
            ReadInt(request, "rotation") ?? 0));
        Controlled(bridge, "/editor/remove", request => EditorBridge.Remove(modInterface!.CurrentScene,
            ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0));
        Controlled(bridge, "/editor/membrane", request => EditorBridge.SetMembrane(modInterface!.CurrentScene,
            request.QueryString["membrane"] ?? string.Empty));
        bridge.OnMainThread("/editor/patches", _ => PatchBridge.ListPatches(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/migrate", request => PatchBridge.Migrate(modInterface!.CurrentScene,
            ReadInt(request, "patch") ?? -1));
        bridge.OnMainThread("/editor/tolerances", _ => ToleranceBridge.GetState(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/tolerance", request =>
        {
            if (!float.TryParse(request.QueryString["value"], NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var value))
            {
                return new { ok = false, error = "value missing" };
            }

            return ToleranceBridge.Set(modInterface!.CurrentScene, request.QueryString["parameter"] ?? string.Empty,
                value);
        });
        Controlled(bridge, "/editor/tolerances/optimize", request => ToleranceBridge.Optimize(
            modInterface!.CurrentScene, request.QueryString["order"] ?? "temperature,pressure,oxygen,uv"));
        bridge.OnMainThread("/editor/behaviour", _ => BehaviourBridge.GetState(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/behaviour/set", request =>
        {
            if (!float.TryParse(request.QueryString["value"], NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var value))
            {
                return new { ok = false, error = "value missing" };
            }

            return BehaviourBridge.Set(modInterface!.CurrentScene, request.QueryString["name"] ?? string.Empty, value);
        });
        Controlled(bridge, "/editor/rename", request => EditorBridge.Rename(modInterface!.CurrentScene,
            request.QueryString["name"] ?? string.Empty));
        Controlled(bridge, "/editor/colour", request => EditorBridge.SetColour(modInterface!.CurrentScene,
            request.QueryString["hex"] ?? string.Empty));
        Controlled(bridge, "/editor/undo", _ => EditorBridge.Undo(modInterface!.CurrentScene, false));
        Controlled(bridge, "/editor/redo", _ => EditorBridge.Undo(modInterface!.CurrentScene, true));
        Controlled(bridge, "/editor/finish", request => EditorBridge.Finish(modInterface!.CurrentScene,
            ReadBool(request, "allowNegativeAtp") == true));

        bridge.OnMainThread("/editor/endosymbiosis", _ => EndosymbiosisBridge.GetState(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/endosymbiosis/start", request => EndosymbiosisBridge.Start(
            modInterface!.CurrentScene, ReadInt(request, "species") ?? -1,
            request.QueryString["organelle"] ?? string.Empty));
        Controlled(bridge, "/editor/endosymbiosis/cancel", _ => EndosymbiosisBridge.Cancel(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/endosymbiosis/place", request => EndosymbiosisBridge.Place(
            modInterface!.CurrentScene, ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0,
            ReadInt(request, "rotation") ?? 0));

        bridge.OnMainThread("/editor/upgrades", _ => UpgradeBridge.GetState(modInterface!.CurrentScene));
        Controlled(bridge, "/editor/upgrade", request => UpgradeBridge.Apply(modInterface!.CurrentScene,
            ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0, request.QueryString["name"],
            float.TryParse(request.QueryString["value"], NumberStyles.Float, CultureInfo.InvariantCulture,
                out var upgradeValue) ?
                upgradeValue :
                null, request.QueryString["species"]));

        bridge.OnMainThread("/multi/state", _ => MulticellularBridge.GetState(modInterface!.CurrentScene));
        bridge.OnMainThread("/multi/positions", request => MulticellularBridge.ValidPositions(
            modInterface!.CurrentScene, request.QueryString["type"] ?? string.Empty, ReadInt(request, "limit") ?? 20));
        Controlled(bridge, "/multi/place", request => MulticellularBridge.Place(modInterface!.CurrentScene,
            request.QueryString["type"] ?? string.Empty, ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0,
            ReadInt(request, "rotation") ?? 0));
        Controlled(bridge, "/multi/remove", request => MulticellularBridge.Remove(modInterface!.CurrentScene,
            ReadInt(request, "q") ?? 0, ReadInt(request, "r") ?? 0));
        Controlled(bridge, "/multi/duplicate", request => MulticellularBridge.Duplicate(modInterface!.CurrentScene,
            request.QueryString["from"] ?? string.Empty, request.QueryString["name"] ?? string.Empty));
        Controlled(bridge, "/multi/edit", request => MulticellularBridge.EditType(modInterface!.CurrentScene,
            request.QueryString["type"] ?? string.Empty));
        Controlled(bridge, "/multi/reproduction", request => MulticellularBridge.SetReproduction(
            modInterface!.CurrentScene, request.QueryString["method"] ?? "", ReadInt(request, "budSize")));
        Controlled(bridge, "/multi/body", _ => MulticellularBridge.ToBodyPlan(modInterface!.CurrentScene));

        Controlled(bridge, "/multicellular/become", _ => StageBridge.BecomeMulticellular(modInterface!.CurrentScene,
            autopilot!));

        Controlled(bridge, "/settings", request =>
        {
            var pilot = autopilot!;
            pilot.PauseOnThreat = ReadBool(request, "pauseOnThreat") ?? pilot.PauseOnThreat;
            pilot.PauseOnEditorReady = ReadBool(request, "pauseOnEditorReady") ?? pilot.PauseOnEditorReady;
            pilot.PauseOnDeath = ReadBool(request, "pauseOnDeath") ?? pilot.PauseOnDeath;
            pilot.AutoEnterEditor = ReadBool(request, "autoEnterEditor") ?? pilot.AutoEnterEditor;
            if (float.TryParse(request.QueryString["huntCloudsBelow"], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var cloudsBelow))
            {
                pilot.HuntCloudsBelow = Math.Clamp(cloudsBelow, 0, 1);
            }

            pilot.HuntRange = Math.Clamp(ReadInt(request, "huntRange") ?? (int)pilot.HuntRange, 20, 400);
            pilot.ShootRange = Math.Clamp(ReadInt(request, "shootRange") ?? (int)pilot.ShootRange, 0, 400);
            pilot.ColonyTarget = Math.Clamp(ReadInt(request, "colonyTarget") ?? pilot.ColonyTarget, 2, 30);
            if (double.TryParse(request.QueryString["checkpointSeconds"], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var seconds))
            {
                pilot.CheckpointSeconds = Math.Max(0, seconds);
            }

            return pilot.Status();
        });
    }

    private static string CreateToken()
    {
        var value = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
            .ToLowerInvariant();

        // The MCP server reads the token from here; only programs on this PC can see it
        try
        {
            var folder = System.IO.Path.Combine(OS.GetUserDataDir(), "mods", "ClaudeBridge");
            System.IO.Directory.CreateDirectory(folder);
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "bridge_token.txt"), value);
        }
        catch (Exception e)
        {
            GD.PrintErr("[ClaudeBridge] Could not write token file: ", e);
        }

        return value;
    }

    private static Vector3? ReadTarget(System.Net.HttpListenerRequest request)
    {
        if (float.TryParse(request.QueryString["x"], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
            float.TryParse(request.QueryString["z"], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
        {
            return new Vector3(x, 0, z);
        }

        return null;
    }

    private static List<Compound> ReadCompounds(string? raw)
    {
        var result = new List<Compound>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<Compound>(part, true, out var compound))
                result.Add(compound);
        }

        return result;
    }

    private static int? ReadInt(System.Net.HttpListenerRequest request, string name)
    {
        return int.TryParse(request.QueryString[name], NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var value) ?
            value :
            null;
    }

    private static bool? ReadBool(System.Net.HttpListenerRequest request, string name)
    {
        var raw = request.QueryString[name];
        return raw == null ? null : raw is "1" or "true" or "yes";
    }

    private bool Authorized(System.Net.HttpListenerRequest request)
    {
        var given = request.QueryString["token"] ?? request.Headers["X-Bridge-Token"] ?? string.Empty;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(token));
    }

    private void Controlled(BridgeServer bridge, string path, Func<System.Net.HttpListenerRequest, object> handler)
    {
        bridge.OnMainThread(path, request => Authorized(request) ?
            handler(request) :
            new { ok = false, error = "missing or wrong token (see mods/ClaudeBridge/bridge_token.txt)" });
    }

    private void OnProcessFrame()
    {
        try
        {
            autopilot?.Tick(modInterface?.CurrentScene);
        }
        catch (Exception e)
        {
            GD.PrintErr("[ClaudeBridge] Autopilot error: ", e);
        }
    }

    private void OnSceneChanged(Node newScene)
    {
        currentSceneName = newScene.Name;
        GD.Print("[ClaudeBridge] Scene changed to ", currentSceneName);
    }
}
