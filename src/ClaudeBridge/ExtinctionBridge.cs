namespace ClaudeBridge;

using System;
using System.Linq;
using System.Reflection;
using Godot;

/// <summary>
///   The "extinct in this patch" dialog: lets the bridge pick a new patch the same way the player would click one
///   on the dialog's map. Only patches the dialog itself enables (player species population &gt; 0) are allowed.
///   Main thread only.
/// </summary>
public static class ExtinctionBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object State(Node? scene)
    {
        if (scene is not StageBase stage)
            return new { ok = false, error = "not in a stage" };

        var world = stage.GameWorld;
        var species = world.PlayerSpecies;
        return new
        {
            ok = true,
            extinctInPatch = ReadBool(scene, "playerExtinctInCurrentPatch"),
            gameOver = ReadBool(scene, "gameOver"),
            currentPatch = world.Map.CurrentPatch == null
                ? null
                : new { id = world.Map.CurrentPatch.ID, name = world.Map.CurrentPatch.Name.ToString() },
            choices = world.Map.Patches.Values
                .Where(p => p.GetSpeciesGameplayPopulation(species) > 0)
                .Select(p => new
                {
                    id = p.ID, name = p.Name.ToString(), population = p.GetSpeciesGameplayPopulation(species),
                })
                .OrderByDescending(p => p.population)
                .ToArray(),
        };
    }

    public static object Move(Node? scene, int patchId)
    {
        if (scene is not StageBase stage)
            return new { ok = false, error = "not in a stage" };

        if (ReadBool(scene, "playerExtinctInCurrentPatch") != true)
            return new { ok = false, error = "player is not extinct in the current patch (dialog not shown)" };

        if (ReadBool(scene, "gameOver") == true)
            return new { ok = false, error = "game over: species is extinct everywhere" };

        var world = stage.GameWorld;
        if (!world.Map.Patches.TryGetValue(patchId, out var patch))
            return new { ok = false, error = "unknown patch id" };

        if (patch.GetSpeciesGameplayPopulation(world.PlayerSpecies) <= 0)
            return new { ok = false, error = "species has no population there; the dialog does not allow it" };

        var hud = FindMember(scene.GetType(), "BaseHUD") is PropertyInfo hudProp ? hudProp.GetValue(scene) : null;
        if (hud == null)
            return new { ok = false, error = "HUD not found" };

        var method = FindMethod(hud.GetType(), "MoveToNewPatchAfterExtinctInCurrent");
        if (method == null)
            return new { ok = false, error = "dialog handler not found (Thrive version changed?)" };

        method.Invoke(hud, new object[] { patch });
        return new { ok = true, movedTo = new { id = patch.ID, name = patch.Name.ToString() } };
    }

    private static bool? ReadBool(object target, string name)
    {
        for (var t = target.GetType(); t != null; t = t.BaseType)
        {
            var field = t.GetField(name, Instance | BindingFlags.DeclaredOnly);
            if (field != null)
                return field.GetValue(target) as bool?;
        }

        return null;
    }

    private static MemberInfo? FindMember(Type type, string name)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var prop = t.GetProperty(name, Instance | BindingFlags.DeclaredOnly);
            if (prop != null)
                return prop;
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
