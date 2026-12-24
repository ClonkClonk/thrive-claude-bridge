namespace ClaudeBridge;

using System;
using System.Linq;
using System.Reflection;
using Godot;

/// <summary>
///   Modifies placed organelles like the editor's "Modify" menu: pilus to injectisome, toxin type and toxicity,
///   flagellum length, chemoreceptor target. Same actions and MP costs as the menu. Main thread only.
/// </summary>
public static class UpgradeBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object GetState(Node? scene)
    {
        if (scene is not MicrobeEditor editor || Layout(editor, out _) is not { } layout)
            return new { ok = false, error = "not in the microbe editor" };

        return new
        {
            ok = true,
            organelles = layout.Organelles
                .Where(o => o.Definition.AvailableUpgrades.Count > 0 || !string.IsNullOrEmpty(o.Definition.UpgradeGUI))
                .Select(o => new
                {
                    organelle = o.Definition.InternalName,
                    q = o.Position.Q,
                    r = o.Position.R,
                    current = o.Upgrades?.UnlockedFeatures,
                    custom = Describe(o.Upgrades?.CustomUpgradeData),
                    available = o.Definition.AvailableUpgrades.Select(u => new { upgrade = u.Key, mpCost = u.Value.MPCost }),
                }),
        };
    }

    /// <param name="scene">Current scene</param>
    /// <param name="q">Position of the organelle</param>
    /// <param name="r">Position of the organelle, second coordinate</param>
    /// <param name="upgrade">Name of the upgrade, "none" for the default, null to keep the current one</param>
    /// <param name="value">Toxicity (-1 to 1) for toxins, length (-1 to 3) for flagella</param>
    /// <param name="species">Name of the species a chemoreceptor should find</param>
    public static object Apply(Node? scene, int q, int r, string? upgrade, float? value, string? species)
    {
        if (scene is not MicrobeEditor editor || Layout(editor, out var cell) is not { } layout)
            return new { ok = false, error = "not in the microbe editor" };

        var target = layout.Organelles.FirstOrDefault(o =>
            o.RotatedHexes.Any(h => h.Q + o.Position.Q == q && h.R + o.Position.R == r));
        if (target == null)
            return new { ok = false, error = "no organelle there" };

        var old = target.ModifiableUpgrades ?? new OrganelleUpgrades();
        var changed = old.Clone();

        if (upgrade != null)
        {
            if (!target.Definition.AvailableUpgrades.ContainsKey(upgrade))
                return new { ok = false, error = "that organelle has no such upgrade" };

            changed.ModifiableUnlockedFeatures = upgrade == Constants.ORGANELLE_UPGRADE_SPECIAL_NONE ? [] : [upgrade];
        }

        if (target.Definition.HasAgentVacuoleComponent)
        {
            string feature = changed.UnlockedFeatures.FirstOrDefault() ?? Constants.ORGANELLE_UPGRADE_SPECIAL_NONE;
            float toxicity = value ?? (changed.CustomUpgradeData as ToxinUpgrades)?.Toxicity ??
                Constants.DEFAULT_TOXICITY;
            changed.CustomUpgradeData = new ToxinUpgrades(ToxinUpgradeNames.ToxinTypeFromName(feature),
                Math.Clamp(toxicity, -1, 1));
        }
        else if (target.Definition.HasMovementComponent && value != null)
        {
            changed.CustomUpgradeData = new FlagellumUpgrades(Math.Clamp(value.Value,
                Constants.FLAGELLA_MIN_UPGRADE_LENGHT, Constants.FLAGELLA_MAX_UPGRADE_LENGHT));
        }
        else if (target.Definition.HasChemoreceptorComponent && species != null)
        {
            var found = editor.CurrentGame.GameWorld.Map.FindAllSpeciesWithPopulation()
                .FirstOrDefault(s => string.Equals(s.FormattedName, species, StringComparison.OrdinalIgnoreCase));
            if (found == null)
                return new { ok = false, error = "unknown species" };

            changed.CustomUpgradeData = new ChemoreceptorUpgrades(Compound.Invalid, found,
                Constants.CHEMORECEPTOR_RANGE_DEFAULT, Constants.CHEMORECEPTOR_AMOUNT_DEFAULT, found.SpeciesColour);
        }

        if (changed.Equals(old))
            return new { ok = false, error = "nothing to change" };

        double before = editor.MutationPoints;
        bool done = cell!.ApplyOrganelleUpgrade(new OrganelleUpgradeActionData(old, changed, target));
        return new
        {
            ok = done,
            organelle = target.Definition.InternalName,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
            note = done ? null : "the editor rejected the action (probably not enough MP)",
        };
    }

    private static OrganelleLayout<OrganelleTemplate>? Layout(MicrobeEditor editor, out CellEditorComponent? cell)
    {
        cell = EditorBridge.FindCellEditor(editor);
        return cell == null ?
            null :
            typeof(CellEditorComponent).GetField("editedMicrobeOrganelles", Instance)?.GetValue(cell) as
                OrganelleLayout<OrganelleTemplate>;
    }

    private static object? Describe(object? data)
    {
        return data switch
        {
            ToxinUpgrades toxin => new { type = toxin.BaseType.ToString(), toxicity = toxin.Toxicity },
            FlagellumUpgrades flagellum => new { length = flagellum.LengthFraction },
            ChemoreceptorUpgrades receptor => new { species = receptor.TargetSpecies?.FormattedName },
            _ => null,
        };
    }
}
