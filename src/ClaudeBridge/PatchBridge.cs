namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;

/// <summary>
///   Patch (environment) information and patch migration in the editor, as the patch map tab offers it.
///   Must only be called on the main thread.
/// </summary>
public static class PatchBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object DescribePatch(Patch patch, Species player)
    {
        return new
        {
            id = patch.ID,
            name = patch.Name.ToString(),
            biome = patch.BiomeType.ToString(),
            depthMeters = patch.Depth,
            compounds = patch.Biome.Compounds
                .Where(c => c.Value.Amount > 0 || c.Value.Density > 0 || c.Value.Ambient > 0)
                .ToDictionary(c => c.Key.ToString(), c => new
                {
                    ambient = Math.Round(c.Value.Ambient, 3),
                    amount = Math.Round(c.Value.Amount, 2),
                    density = Math.Round(c.Value.Density, 5),
                }),
            species = patch.SpeciesInPatch.OrderByDescending(s => s.Value).Select(s => new
            {
                name = s.Key.FormattedName,
                population = s.Value,
                isMe = s.Key == player,
            }),
            neighbours = patch.Adjacent.Select(a => a.Name.ToString()),
        };
    }

    public static object ListPatches(Node? scene)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindPatchMap(editor) is not { } map)
            return new { ok = false, error = "not in the microbe editor" };

        var player = editor.CurrentGame.GameWorld.PlayerSpecies;
        var movable = GetMovable(map);

        return new
        {
            ok = true,
            currentPatch = DescribePatch(((ICellEditorData)editor).CurrentPatch, player),
            movablePatches = movable.Where(p => p != ((ICellEditorData)editor).CurrentPatch).Select(p => DescribePatch(p, player)),
            note = "ambient = gas fraction or light; amount and density describe compound clouds",
        };
    }

    public static object Migrate(Node? scene, int patchId)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindPatchMap(editor) is not { } map)
            return new { ok = false, error = "not in the microbe editor" };

        var target = GetMovable(map).FirstOrDefault(p => p.ID == patchId);
        if (target == null)
            return new { ok = false, error = "that patch is not reachable from here", patchId };

        var setPatch = FindMethod(map.GetType(), "SetPlayerPatch");
        if (setPatch == null)
            return new { ok = false, error = "SetPlayerPatch not found in this Thrive version" };

        setPatch.Invoke(map, [target]);
        return new { ok = ((ICellEditorData)editor).CurrentPatch == target, currentPatch = ((ICellEditorData)editor).CurrentPatch.Name.ToString() };
    }

    private static List<Patch> GetMovable(Node map)
    {
        var method = FindMethod(map.GetType(), "GetMovablePatches") ??
            throw new MissingMethodException("GetMovablePatches not found");
        return ((IEnumerable<Patch>)method.Invoke(map, null)!).ToList();
    }

    private static MethodInfo? FindMethod(Type? type, string name)
    {
        for (; type != null; type = type.BaseType)
        {
            var method = type.GetMethod(name, Instance | BindingFlags.DeclaredOnly);
            if (method != null)
                return method;
        }

        return null;
    }

    private static MicrobeEditorPatchMap? FindPatchMap(Node root)
    {
        foreach (var child in root.GetChildren())
        {
            if (child is MicrobeEditorPatchMap map)
                return map;

            var found = FindPatchMap(child);
            if (found != null)
                return found;
        }

        return null;
    }
}
