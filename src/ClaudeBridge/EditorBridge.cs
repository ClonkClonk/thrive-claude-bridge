namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Arch.Core.Extensions;
using Godot;

/// <summary>
///   Lets Claude use the microbe editor like a player: same actions, same MP costs and placement rules.
///   Some editor methods are private in Thrive, so they are reached by reflection; these names are tied to
///   Thrive 2.0.0 and are checked when used. Must only be called on the main thread.
/// </summary>
public static class EditorBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object Enter(Node? scene, Autopilot autopilot)
    {
        if (scene is not MicrobeStage stage)
            return new { ok = false, error = "not in the microbe stage" };

        if (!stage.HasAlivePlayer)
            return new { ok = false, error = "no living player cell" };

        if (stage.MovingToEditor)
            return new { ok = true, note = "already moving to the editor" };

        var player = stage.Player;
        if (!player.Has<Components.OrganelleContainer>() ||
            !player.Get<Components.OrganelleContainer>().AllOrganellesDivided)
        {
            return new { ok = false, error = "reproduction is not complete yet" };
        }

        // The editor transition needs a running game
        autopilot.Resume();

        bool started = stage.HUD.StartMoveToEditor();
        return new { ok = started, note = started ? "entering the editor" : "the game refused editor entry" };
    }

    public static object GetState(Node? scene)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor)
            return new { ok = false, error = "not in the microbe editor", scene = scene?.GetType().Name };

        var cell = FindCellEditor(editor);
        if (cell == null)
            return new { ok = false, error = "cell editor component not found" };

        var organelles = cell.GetLatestEditedOrganelles();
        var placed = organelles.Organelles.Select(o => new
        {
            organelle = o.Definition.InternalName,
            name = o.Definition.NameWithoutSpecialCharacters,
            q = o.Position.Q,
            r = o.Position.R,
            rotation = o.Orientation,
            hexes = o.RotatedHexes.Select(h => new[] { h.Q + o.Position.Q, h.R + o.Position.R }),
        });

        var game = editor.CurrentGame;
        var available = SimulationParameters.Instance.GetAllOrganelles()
            .Where(o => !o.Unimplemented && o.EditorButtonGroup != OrganelleDefinition.OrganelleGroup.Hidden)
            .Where(o => game.GameWorld.UnlockProgress.IsUnlocked(o, ((ICellEditorData)editor).UnlocksDataSource, game, false))
            .Select(o => new
            {
                organelle = o.InternalName,
                name = o.NameWithoutSpecialCharacters,
                mpCost = o.MPCost,
                hexCount = o.HexCount,
                requiresNucleus = o.RequiresNucleus,
                unique = o.Unique,
                processes = o.Processes?.Keys,
            });

        object? energy = null;

        // The game only refreshes this on some GUI events, so recalculate it for the current layout first
        try
        {
            typeof(CellEditorComponent).GetMethod("CalculateEnergyAndCompoundBalance", Instance)?.Invoke(cell,
                new object?[] { organelles.Organelles, cell.Membrane, null });
        }
        catch (Exception)
        {
            // Fall back to whatever the game last calculated
        }

        if (typeof(CellEditorComponent).GetField("energyBalanceInfo", Instance)?.GetValue(cell) is
            EnergyBalanceInfoFull balance)
        {
            energy = new
            {
                production = balance.TotalProduction,
                consumptionMoving = balance.TotalConsumption,
                consumptionStationary = balance.TotalConsumptionStationary,
                movement = balance.TotalMovement,
                osmoregulation = balance.Osmoregulation,
                excessWhileMoving = balance.TotalProduction - balance.TotalConsumption,
                excessStationary = balance.TotalProduction - balance.TotalConsumptionStationary,
                producers = balance.Production,
                consumers = balance.Consumption,
            };
        }

        // Per compound: how much the organelles could make and use per second in this patch
        object? metabolism = null;
        try
        {
            var tolerances = new ResolvedMicrobeTolerances
            {
                ProcessSpeedModifier = 1, OsmoregulationModifier = 1, HealthModifier = 1,
                SliderOsmoregulationAdditionalModifier = 1,
            };

            var maxRates = new Dictionary<Compound, CompoundBalance>();
            Systems.ProcessSystem.ComputeCompoundBalance(organelles.Organelles, ((ICellEditorData)editor).CurrentPatch.Biome, tolerances, 1,
                CompoundAmountType.Biome, false, null, maxRates);

            var atNeed = new Dictionary<Compound, CompoundBalance>();
            if (typeof(CellEditorComponent).GetField("energyBalanceInfo", Instance)?.GetValue(cell) is
                EnergyBalanceInfoFull eb && eb.TotalProduction > 0)
            {
                Systems.ProcessSystem.ComputeCompoundBalanceAtEquilibrium(organelles.Organelles, ((ICellEditorData)editor).CurrentPatch.Biome,
                    tolerances, 1, CompoundAmountType.Biome, null, eb, atNeed);
            }

            metabolism = new
            {
                note = "per second; maxRates = every process at full speed, atEquilibrium = only as much ATP as " +
                    "moving needs",
                maxRates = maxRates.ToDictionary(c => c.Key.ToString(), c => new
                {
                    production = Math.Round(c.Value.Production, 4),
                    consumption = Math.Round(c.Value.Consumption, 4),
                    balance = Math.Round(c.Value.Balance, 4),
                }),
                atEquilibrium = atNeed.ToDictionary(c => c.Key.ToString(), c => new
                {
                    production = Math.Round(c.Value.Production, 4),
                    consumption = Math.Round(c.Value.Consumption, 4),
                    balance = Math.Round(c.Value.Balance, 4),
                }),
            };
        }
        catch (Exception e)
        {
            metabolism = new { error = e.Message };
        }

        var membranes = SimulationParameters.Instance.GetAllMembranes()
            .Select(m => new { membrane = m.InternalName, name = m.Name, mpCost = m.EditorCost });

        string? autoEvo = null;
        try
        {
            autoEvo = editor.PreviousAutoEvoResults?.MakeSummary(true).ToString();
        }
        catch (Exception e)
        {
            autoEvo = "unavailable: " + e.Message;
        }

        bool? negativeAtp = null;
        try
        {
            negativeAtp = (bool?)typeof(CellEditorComponent).GetMethod("IsNegativeAtpProduction", Instance)
                ?.Invoke(cell, null);
        }
        catch (Exception)
        {
            // Not critical
        }

        return new
        {
            ok = true,
            editorReady = editor.EditorReady,
            mutationPoints = Math.Round(editor.MutationPoints, 1),
            species = editor.EditedBaseSpecies.FormattedName,
            membrane = cell.Membrane.InternalName,
            hasNucleus = cell.HasNucleus,
            hexCount = organelles.HexCount,
            speed = Math.Round(cell.CalculateSpeed(), 2),
            speedDisplayed = Math.Round(cell.CalculateSpeed() * 100, 1),
            rotationDisplayed = Math.Round(
                MicrobeInternalCalculations.RotationSpeedToUserReadableNumber(cell.CalculateRotationSpeed()), 1),
            shape = ShapeInfo(organelles.Organelles),
            symmetry = SymmetryInfo(organelles.Organelles),
            colour = "#" + cell.Colour.ToHtml(false),
            hitpoints = Math.Round(cell.CalculateHitpoints(), 1),
            negativeAtpProduction = negativeAtp,
            energy,
            metabolism,
            patch = ((ICellEditorData)editor).CurrentPatch.Name.ToString(),
            organelles = placed,
            availableOrganelles = available,
            membranes,
            autoEvoSummary = autoEvo,
            hint = "Hexes use axial coordinates (q, r). A new organelle must touch an existing one.",
        };
    }

    /// <summary>
    ///   Rough body shape: extent along the movement axis (r) versus sideways (q), and average distance from the
    ///   centre (a big value means more rotational inertia, so slower turning)
    /// </summary>
    /// <summary>
    ///   Left/right mirror symmetry around the swimming axis (the q = 0 line). The mirror of hex (q, r) is
    ///   (-q, r + q). Score = share of organelle hexes whose mirror hex holds the same organelle type.
    /// </summary>
    private static object SymmetryInfo(IEnumerable<OrganelleTemplate> organelles)
    {
        var map = new Dictionary<(int Q, int R), string>();
        foreach (var o in organelles)
        {
            foreach (var h in o.RotatedHexes)
                map[(h.Q + o.Position.Q, h.R + o.Position.R)] = o.Definition.InternalName;
        }

        var unmatched = map.Where(p => !map.TryGetValue((-p.Key.Q, p.Key.R + p.Key.Q), out var m) || m != p.Value)
            .Select(p => new { q = p.Key.Q, r = p.Key.R, organelle = p.Value, mirrorQ = -p.Key.Q,
                mirrorR = p.Key.R + p.Key.Q })
            .ToList();

        return new
        {
            score = map.Count == 0 ? 1 : Math.Round(1 - (double)unmatched.Count / map.Count, 3),
            note = "mirror of (q,r) is (-q, r+q); hexes on q = 0 are their own mirror",
            unmatched,
        };
    }

    /// <summary>
    ///   The editor's own auto-evo prediction for the current (unsaved) design: what the game would show in the
    ///   report tab (predicted global population, best and worst patch, energy sources per patch). The game
    ///   recomputes it a few seconds after each change.
    /// </summary>
    public static object Prediction(Node? scene)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var panel = typeof(CellEditorComponent).GetField("autoEvoPredictionPanel", flags)?.GetValue(cell);
        if (panel == null)
            return new { ok = false, error = "prediction panel not found" };

        object? Field(string name) => panel.GetType().GetField(name, flags)?.GetValue(panel);

        string? total = null;
        if (Field("totalEnergyLabel") is Node label)
        {
            foreach (var property in new[] { "Description", "Text", "Value" })
            {
                var value = label.GetType().GetProperty(property, flags)?.GetValue(label);
                if (value != null)
                    total = (total == null ? string.Empty : total + " | ") + property + ": " + value;
            }
        }

        return new
        {
            ok = true,
            successful = Field("autoEvoPredictionRunSuccessful"),
            total,
            bestPatch = Field("bestPatchName"),
            bestPatchPopulation = Field("bestPatchPopulation"),
            bestPatchEnergy = Field("bestPatchEnergyGathered"),
            worstPatch = Field("worstPatchName"),
            worstPatchPopulation = Field("worstPatchPopulation"),
            details = Field("predictionDetailsText")?.ToString(),
            note = "the game recomputes this about 5 s after a change; read it again if it still shows the old design",
        };
    }

    /// <summary>Sets the species name that the editor applies when it is left ("Genus epithet")</summary>
    public static object Rename(Node? scene, string name)
    {
        if (scene is MulticellularEditor)
            return MulticellularBridge.Rename(scene, name);

        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        if (!System.Text.RegularExpressions.Regex.IsMatch(name, Constants.SPECIES_NAME_REGEX))
            return new { ok = false, error = "name must look like 'Genus epithet'", regex = Constants.SPECIES_NAME_REGEX };

        var field = typeof(CellEditorComponent).GetField("newName", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field == null)
            return new { ok = false, error = "newName field not found" };

        field.SetValue(cell, name);
        var buttons = typeof(CellEditorComponent).GetField("componentBottomLeftButtons",
            BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(cell) as EditorComponentBottomLeftButtons;
        buttons?.SetNewName(name);

        return new { ok = true, pendingName = name, note = "applied when the editor is finished" };
    }

    /// <summary>Changes the membrane colour (free in the game)</summary>
    public static object SetColour(Node? scene, string html)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        if (!Color.HtmlIsValid(html))
            return new { ok = false, error = "colour must be a hex code such as 3fa7c9" };

        var method = typeof(CellEditorComponent).GetMethod("OnColorChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method == null)
            return new { ok = false, error = "OnColorChanged not found" };

        method.Invoke(cell, [Color.FromHtml(html)]);
        return new { ok = true, colour = "#" + cell.Colour.ToHtml(false) };
    }

    private static object ShapeInfo(IEnumerable<OrganelleTemplate> organelles)
    {
        int minR = int.MaxValue, maxR = int.MinValue, minQ = int.MaxValue, maxQ = int.MinValue;
        double distSum = 0;
        int count = 0;
        foreach (var o in organelles)
        {
            foreach (var hex in o.RotatedHexes)
            {
                int hq = hex.Q + o.Position.Q, hr = hex.R + o.Position.R;
                minR = Math.Min(minR, hr);
                maxR = Math.Max(maxR, hr);
                minQ = Math.Min(minQ, hq);
                maxQ = Math.Max(maxQ, hq);
            }

            distSum += Hex.AxialToCartesian(o.Position).Length();
            ++count;
        }

        if (count == 0)
            return new { };

        return new
        {
            lengthR = maxR - minR + 1,
            widthQ = maxQ - minQ + 1,
            averageCentreDistance = Math.Round(distSum / count, 2),
            note = "the cell swims towards negative r; flagella work best at the back (positive r), " +
                "cilia turn faster the further they are from the centre",
        };
    }

    /// <summary>
    ///   Lists valid spots for an organelle, closest to the cell centre first, so placements can be planned
    ///   without seeing the screen
    /// </summary>
    public static object ValidPositions(Node? scene, string organelleName, int limit)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        var definition = TryGetOrganelle(organelleName);
        if (definition == null)
            return new { ok = false, error = "unknown organelle", organelle = organelleName };

        var isValid = typeof(CellEditorComponent).GetMethod("IsValidPlacement", Instance);
        if (isValid == null)
            return new { ok = false, error = "IsValidPlacement not found in this Thrive version" };

        var results = new List<(int Distance, object Info)>();
        for (int q = -8; q <= 8; ++q)
        {
            for (int r = -8; r <= 8; ++r)
            {
                for (int rotation = 0; rotation < 6; ++rotation)
                {
                    var template = new OrganelleTemplate(definition, new Hex(q, r), rotation);
                    if (!(bool)isValid.Invoke(cell, [template, true])!)
                        continue;

                    int distance = (Math.Abs(q) + Math.Abs(r) + Math.Abs(q + r)) / 2;
                    results.Add((distance, new { q, r, rotation, distanceFromCentre = distance }));

                    // Single hex organelles look the same in every rotation
                    if (definition.HexCount == 1)
                        break;
                }
            }
        }

        return new
        {
            ok = true,
            organelle = definition.InternalName,
            positions = results.OrderBy(r => r.Distance).Take(Math.Clamp(limit, 1, 60)).Select(r => r.Info),
            totalValid = results.Count,
        };
    }

    public static object Place(Node? scene, string organelleName, int q, int r, int rotation)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        var definition = TryGetOrganelle(organelleName);
        if (definition == null)
            return new { ok = false, error = "unknown organelle", organelle = organelleName };

        // Fair play: only organelles the player has unlocked may be placed
        var game = editor.CurrentGame;
        if (!game.GameWorld.UnlockProgress.IsUnlocked(definition, ((ICellEditorData)editor).UnlocksDataSource, game,
                false))
        {
            return new { ok = false, error = "organelle is not unlocked yet", organelle = organelleName };
        }

        double before = editor.MutationPoints;
        var template = new OrganelleTemplate(definition, new Hex(q, r), ((rotation % 6) + 6) % 6);

        // The preview mode (eye button) blocks all hex edits
        if (cell.MicrobePreviewMode)
            cell.MicrobePreviewMode = false;

        var create = typeof(CellEditorComponent).GetMethod("CreatePlaceActionIfPossible", Instance);
        if (create == null)
            return new { ok = false, error = "CreatePlaceActionIfPossible not found in this Thrive version" };

        var action = create.Invoke(cell, [template]);
        if (action == null)
        {
            return new
            {
                ok = false,
                error = "placement not allowed here (must touch the cell, not overlap, nucleus/unique/membrane rules)",
            };
        }

        bool done = EnqueueOnComponent(cell, action);
        return new
        {
            ok = done && editor.MutationPoints < before,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
            note = done ? null : "the editor rejected the action (probably not enough MP)",
        };
    }

    public static object Remove(Node? scene, int q, int r)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        double before = editor.MutationPoints;
        int countBefore = cell.GetLatestEditedOrganelles().Organelles.Count;
        cell.RemoveHex(new Hex(q, r));
        int countAfter = cell.GetLatestEditedOrganelles().Organelles.Count;

        return new
        {
            ok = countAfter < countBefore,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    public static object SetMembrane(Node? scene, string membraneName)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindCellEditor(editor) is not { } cell)
            return new { ok = false, error = "not in the microbe editor" };

        if (!SimulationParameters.Instance.GetAllMembranes().Any(m => m.InternalName == membraneName))
            return new { ok = false, error = "unknown membrane", membrane = membraneName };

        double before = editor.MutationPoints;
        cell.OnMembraneSelected(membraneName);
        return new
        {
            ok = cell.Membrane.InternalName == membraneName,
            membrane = cell.Membrane.InternalName,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    public static object Undo(Node? scene, bool redo)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor)
            return new { ok = false, error = "not in the microbe editor" };

        if (redo)
            editor.Redo();
        else
            editor.Undo();

        return new { ok = true, mutationPoints = Math.Round(editor.MutationPoints, 1) };
    }

    public static object Finish(Node? scene, bool allowNegativeAtp)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor)
            return new { ok = false, error = "not in the microbe editor" };

        var overrides = new List<EditorUserOverride>();
        if (allowNegativeAtp)
            overrides.Add(EditorUserOverride.NotProducingEnoughATP);

        bool finished = editor.OnFinishEditing(overrides);
        return new
        {
            ok = finished,
            note = finished ?
                "leaving the editor" :
                "the editor refused; possible reasons: negative ATP (use allowNegativeAtp after checking), " +
                "pending endosymbiosis, or an active tutorial step",
        };
    }

    private static OrganelleDefinition? TryGetOrganelle(string name)
    {
        return SimulationParameters.Instance.GetAllOrganelles()
            .FirstOrDefault(o => string.Equals(o.InternalName, name, StringComparison.OrdinalIgnoreCase));
    }

    internal static CellEditorComponent? FindCellEditor(Node root)
    {
        // The microbe editor has exactly one cell editor tab
        foreach (var child in root.GetChildren())
        {
            if (child is CellEditorComponent cell)
                return cell;

            var found = FindCellEditor(child);
            if (found != null)
                return found;
        }

        return null;
    }

    private static bool EnqueueOnComponent(CellEditorComponent cell, object action)
    {
        // HexEditorComponentBase.EnqueueAction(TCombinedAction) is protected; it checks MP and applies the action
        for (var type = cell.GetType(); type != null; type = type.BaseType)
        {
            var method = type.GetMethods(Instance | BindingFlags.DeclaredOnly).FirstOrDefault(m =>
                m.Name == "EnqueueAction" && m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType.IsInstanceOfType(action));

            if (method != null)
                return (bool)method.Invoke(cell, [action])!;
        }

        throw new MissingMethodException("EnqueueAction not found on the cell editor");
    }
}
