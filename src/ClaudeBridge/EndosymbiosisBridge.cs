namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;

/// <summary>
///   The editor's endosymbiosis menu: which swallowed species could become an organelle, starting the process and
///   placing the finished organelle. Uses the same editor methods as the buttons. Main thread only.
/// </summary>
public static class EndosymbiosisBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object GetState(Node? scene)
    {
        if (scene is not MicrobeEditor editor)
            return new { ok = false, error = "not in the microbe editor" };

        var data = editor.EditedBaseSpecies.Endosymbiosis;
        int existing = data.Endosymbionts?.Count ?? 0;

        return new
        {
            ok = true,
            inProgress = data.StartedEndosymbiosis == null ? null : new
            {
                id = data.StartedEndosymbiosis.Species.ID,
                species = data.StartedEndosymbiosis.Species.FormattedName,
                organelle = data.StartedEndosymbiosis.TargetOrganelle.InternalName,
                have = data.StartedEndosymbiosis.CurrentlyAcquiredCount,
                need = data.StartedEndosymbiosis.RequiredCount,
                complete = data.StartedEndosymbiosis.IsComplete,
            },
            endosymbionts = data.Endosymbionts?.Select(e => e.OriginallyFromSpecies.FormattedName),
            canStart = CanStart(editor, existing),
            candidates = Candidates(editor).Select(c => new
            {
                id = c.Species.ID,
                species = c.Species.FormattedName,
                engulfed = c.Engulfed,
                populationHere = editor.CurrentPatch.GetSpeciesSimulationPopulation(c.Species),
                options = c.Options.Select(o => new { organelle = o.Organelle.InternalName, cost = o.Cost }),
            }),
        };
    }

    public static object Start(Node? scene, int speciesId, string organelle)
    {
        if (scene is not MicrobeEditor editor)
            return new { ok = false, error = "not in the microbe editor" };

        var data = editor.EditedBaseSpecies.Endosymbiosis;
        if (data.StartedEndosymbiosis != null)
            return new { ok = false, error = "endosymbiosis already in progress" };

        if (!CanStart(editor, data.Endosymbionts?.Count ?? 0))
            return new { ok = false, error = "prokaryotes can only have one endosymbiont" };

        foreach (var candidate in Candidates(editor).Where(c => c.Species.ID == speciesId))
        {
            foreach (var option in candidate.Options.Where(o => o.Organelle.InternalName == organelle))
            {
                bool started = data.StartEndosymbiosis(speciesId, option.Organelle, option.Cost);
                return new { ok = started, cost = option.Cost };
            }
        }

        return new { ok = false, error = "that species does not offer this organelle" };
    }

    public static object Cancel(Node? scene)
    {
        if (scene is not MicrobeEditor editor)
            return new { ok = false, error = "not in the microbe editor" };

        var started = editor.EditedBaseSpecies.Endosymbiosis.StartedEndosymbiosis;
        return new
        {
            ok = started != null &&
                editor.EditedBaseSpecies.Endosymbiosis.CancelEndosymbiosisTarget((int)started.Species.ID),
        };
    }

    /// <summary>
    ///   Places the organelle of a completed endosymbiosis
    /// </summary>
    public static object Place(Node? scene, int q, int r, int rotation)
    {
        if (scene is not MicrobeEditor editor || EditorBridge.FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        var started = editor.EditedBaseSpecies.Endosymbiosis.StartedEndosymbiosis;
        if (started is not { IsComplete: true })
            return new { ok = false, error = "no completed endosymbiosis" };

        var type = typeof(CellEditorComponent);
        var finish = type.GetMethod("OnEndosymbiosisFinished", Instance);
        var place = type.GetMethod("PerformEndosymbiosisPlace", Instance);
        var rotationField = FindField(type, "placementRotation");
        if (finish == null || place == null || rotationField == null)
            return new { ok = false, error = "endosymbiosis methods not found in this Thrive version" };

        if (cell.PendingEndosymbiontPlace == null)
            finish.Invoke(cell, [(int)started.Species.ID]);

        rotationField.SetValue(cell, ((rotation % 6) + 6) % 6);
        bool placed = (bool)place.Invoke(cell, [q, r])!;
        rotationField.SetValue(cell, 0);

        return new { ok = placed, note = placed ? null : "not a valid spot, the placement is still pending: try another" };
    }

    private static bool CanStart(MicrobeEditor editor, int existing)
    {
        bool prokaryote = editor.EditedCellProperties?.IsBacteria ?? true;
        return !prokaryote || existing < Constants.ENDOSYMBIOSIS_MAX_FOR_PROKARYOTE;
    }

    private static List<(MicrobeSpecies Species, int Engulfed, List<(OrganelleDefinition Organelle, int Cost)> Options)>
        Candidates(MicrobeEditor editor)
    {
        var data = editor.EditedBaseSpecies.Endosymbiosis;
        bool lawk = editor.CurrentGame.GameWorld.WorldSettings.LAWK;
        var result = new List<(MicrobeSpecies, int, List<(OrganelleDefinition, int)>)>();

        // Same filters as the game's own menu
        foreach (var (species, count) in data.EngulfedSpecies)
        {
            if (count < 1 || species.Obsolete || species.IsExtinct || data.IsEndosymbiontAlready(species) ||
                species is not MicrobeSpecies microbe)
            {
                continue;
            }

            var options = new List<(OrganelleDefinition Organelle, int Cost)>();
            MicrobeInternalCalculations.CalculatePossibleEndosymbiontsFromSpecies(microbe, options, lawk);
            result.Add((microbe, count, options));
        }

        return result;
    }

    private static FieldInfo? FindField(Type? type, string name)
    {
        for (; type != null; type = type.BaseType)
        {
            var field = type.GetField(name, Instance | BindingFlags.DeclaredOnly);
            if (field != null)
                return field;
        }

        return null;
    }
}
