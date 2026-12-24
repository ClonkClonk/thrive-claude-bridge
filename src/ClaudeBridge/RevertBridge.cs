namespace ClaudeBridge;

using System;
using System.Reflection;
using Godot;

/// <summary>
///   The game's own "revert to editor?" prompt, shown after several deaths since the last editor. The bridge can
///   only accept it while the game is actually showing it. Loading a named save is a separate, explicit request.
///   Main thread only.
/// </summary>
public static class RevertBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static bool IsOffered(Node? scene)
    {
        var hud = Hud(scene);
        return hud != null && Read(hud, "showingRevertPrompt") as bool? == true &&
            Read(scene!, "foundPreviousEditorSave") is string save && !string.IsNullOrEmpty(save);
    }

    public static object State(Node? scene)
    {
        if (scene is not MicrobeStage)
            return new { ok = false, error = "not in the microbe stage" };

        var hud = Hud(scene);
        return new
        {
            ok = true,
            offered = IsOffered(scene),
            promptShowing = hud == null ? null : Read(hud, "showingRevertPrompt") as bool?,
            secondsShown = hud == null ? null : Read(hud, "timeShowingRevertPopup") as double?,
            save = Read(scene, "foundPreviousEditorSave") as string,
            suppressed = Read(scene, "loadSaveAdviseSuppressed") as bool?,
        };
    }

    public static object Accept(Node? scene)
    {
        if (scene is not MicrobeStage)
            return new { ok = false, error = "not in the microbe stage" };

        if (!IsOffered(scene))
            return new { ok = false, error = "the game is not offering a revert to the editor right now" };

        var hud = Hud(scene)!;
        var save = Read(scene, "foundPreviousEditorSave") as string;
        var method = FindMethod(hud.GetType(), "OnAcceptRevertPrompt");
        if (method == null)
            return new { ok = false, error = "prompt handler not found (Thrive version changed?)" };

        method.Invoke(hud, Array.Empty<object>());
        return new { ok = true, loading = save };
    }

    /// <summary>
    ///   Loads an existing save by its exact file name
    /// </summary>
    public static object Load(string name)
    {
        if (!SaveHelper.CreateListOfSaves().Contains(name))
            return new { ok = false, error = "no save with that exact name (include .thrivesave)" };

        SaveHelper.LoadSave(name);
        return new { ok = true, loading = name };
    }

    private static object? Hud(Node? scene)
    {
        if (scene == null)
            return null;

        for (var t = scene.GetType(); t != null; t = t.BaseType)
        {
            var prop = t.GetProperty("HUD", Instance | BindingFlags.DeclaredOnly);
            if (prop != null)
                return prop.GetValue(scene);
        }

        return null;
    }

    private static object? Read(object target, string name)
    {
        for (var t = target.GetType(); t != null; t = t.BaseType)
        {
            var field = t.GetField(name, Instance | BindingFlags.DeclaredOnly);
            if (field != null)
                return field.GetValue(target);
        }

        return null;
    }

    private static MethodInfo? FindMethod(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var m = t.GetMethod(name, Instance | BindingFlags.DeclaredOnly);
            if (m != null)
                return m;
        }

        return null;
    }
}
