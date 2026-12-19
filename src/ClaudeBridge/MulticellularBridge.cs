namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;

/// <summary>
///   Lets Claude use the multicellular editor: body plan (which cell type sits where), duplicating cell types and
///   opening a cell type in the cell editor tab (whose organelles are then edited with the normal /editor/*
///   endpoints). Private Thrive 2.0.0 members are reached by reflection. Main thread only.
/// </summary>
public static class MulticellularBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object GetState(Node? scene)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor", scene = scene?.GetType().Name };

        var species = editor.EditedSpecies;
        var cells = body.GetCurrentCellsWithLatestTypes();

        var conditions = new List<(bool FulFilled, string Description)>();
        try
        {
            CellBodyPlanInternalCalculations.CalculateMacroscopicConditions(cells.AsModifiable().ToList(),
                body.ReproductionMethod, conditions);
        }
        catch (Exception e)
        {
            conditions.Add((false, "could not calculate: " + e.Message));
        }

        var editing = typeof(MulticellularEditor).GetField("selectedCellTypeToEdit", Instance)?.GetValue(editor)
            as CellType;
        var getEdited = typeof(CellBodyPlanEditorComponent).GetMethod("GetEditedCellDataIfEdited", Instance);
        CellType Latest(CellType t) => getEdited?.Invoke(body, [t]) as CellType ?? t;
        var negativeAtp = typeof(CellBodyPlanEditorComponent).GetField("hasNegativeATPCells", Instance)
            ?.GetValue(body) as bool?;

        var tab = typeof(EditorBase<EditorAction, MicrobeStage>).GetField("selectedEditorTab", Instance)
            ?.GetValue(editor)?.ToString();

        return new
        {
            ok = true,
            editorReady = editor.EditorReady,
            mutationPoints = Math.Round(editor.MutationPoints, 1),
            species = species.FormattedName,
            tab,
            editingCellType = editing?.CellTypeName,
            reproductionMethod = body.ReproductionMethod.ToString(),
            massBuddingCellCount = body.DesiredMassBuddingCellCount,
            hasNegativeAtpCells = negativeAtp,
            cellTypes = species.ModifiableCellTypes.Select(Latest).Select(t => new
            {
                name = t.CellTypeName,
                membrane = t.MembraneType.InternalName,
                hexCount = t.ModifiableOrganelles.HexCount,
                specialization = Math.Round(t.CellTypeSpecializationBonus, 3),
                organelles = t.ModifiableOrganelles.Organelles
                    .GroupBy(o => o.Definition.InternalName)
                    .ToDictionary(g => g.Key, g => g.Count()),
                usedInBody = cells.AsModifiable().Count(c => c.Data?.CellType.CellTypeName == t.CellTypeName),
            }),
            body = cells.AsModifiable().Select(c => new
            {
                type = c.Data?.CellType.CellTypeName,
                q = c.Position.Q,
                r = c.Position.R,
                rotation = c.Orientation,
            }),
            cellCount = cells.Count,
            macroscopicConditions = conditions.Select(c => new { fulfilled = c.FulFilled, text = c.Description }),
            reproductionMethods = "change with /multi/reproduction?method=MassBudding|Sporulation|SexualIsogamy|Budding" +
                "&budSize= (costs 50 MP)",
            hint = "place cells with /multi/place?type=&q=&r=; edit a type with /multi/edit?type= then the " +
                "/editor/* endpoints; /multi/body returns to the body plan; /editor/finish leaves",
        };
    }

    public static object ValidPositions(Node? scene, string typeName, int limit)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        var type = editor.EditedSpecies.ModifiableCellTypes.FirstOrDefault(t => t.CellTypeName == typeName);
        if (type == null)
            return new { ok = false, error = "unknown cell type", type = typeName };

        var isValid = typeof(CellBodyPlanEditorComponent).GetMethod("IsValidPlacement", Instance);
        if (isValid == null)
            return new { ok = false, error = "IsValidPlacement not found" };

        var results = new List<(int Distance, object Info)>();
        for (int q = -10; q <= 10; ++q)
        {
            for (int r = -10; r <= 10; ++r)
            {
                var hex = new Hex(q, r);
                var cell = new HexWithData<CellTemplate>(new CellTemplate(type, hex, 0), hex, 0);
                if ((bool)isValid.Invoke(body, [cell])!)
                    results.Add(((Math.Abs(q) + Math.Abs(r) + Math.Abs(q + r)) / 2, new { q, r }));
            }
        }

        return new
        {
            ok = true,
            type = typeName,
            positions = results.OrderBy(p => p.Distance).Take(limit).Select(p => p.Info),
            totalValid = results.Count,
        };
    }

    public static object Place(Node? scene, string typeName, int q, int r, int rotation)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        var type = editor.EditedSpecies.ModifiableCellTypes.FirstOrDefault(t => t.CellTypeName == typeName);
        if (type == null)
            return new { ok = false, error = "unknown cell type", type = typeName };

        EnsureBodyPlanTab(editor);

        double before = editor.MutationPoints;
        var create = typeof(CellBodyPlanEditorComponent).GetMethod("CreatePlaceActionIfPossible", Instance);
        var action = create?.Invoke(body, [type, q, r, ((rotation % 6) + 6) % 6]) as EditorAction;
        if (action == null)
            return new { ok = false, error = "placement not allowed here (must touch the body and not overlap)" };

        bool done = Enqueue(body, new CombinedEditorAction(action));
        return new
        {
            ok = done && editor.MutationPoints < before,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    public static object Remove(Node? scene, int q, int r)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        EnsureBodyPlanTab(editor);
        double before = editor.MutationPoints;
        int countBefore = body.GetCurrentCellsWithLatestTypes().Count;
        body.RemoveHex(new Hex(q, r));
        int countAfter = body.GetCurrentCellsWithLatestTypes().Count;
        return new
        {
            ok = countAfter < countBefore,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    public static object Duplicate(Node? scene, string fromName, string newName)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        var type = editor.EditedSpecies.ModifiableCellTypes.FirstOrDefault(t => t.CellTypeName == fromName);
        if (type == null)
            return new { ok = false, error = "unknown cell type", type = fromName };

        var nameError = editor.GetNewCellTypeNameValidationError(newName);
        if (nameError != null)
            return new { ok = false, error = "bad name: " + nameError };

        EnsureBodyPlanTab(editor);

        // Same steps as the game's duplicate dialog (OnNewCellTypeConfirmed)
        var getEdited = typeof(CellBodyPlanEditorComponent).GetMethod("GetEditedCellDataIfEdited", Instance);
        var source = getEdited?.Invoke(body, [type]) as CellType ?? type;
        var newType = (CellType)source.Clone();
        newType.CellTypeName = newName;
        newType.SplitFromTypeName = type.CellTypeName;

        var duplicate = typeof(CellBodyPlanEditorComponent).GetMethod("DuplicateCellType", Instance);
        var delete = typeof(CellBodyPlanEditorComponent).GetMethod("DeleteCellType", Instance);
        if (duplicate == null || delete == null)
            return new { ok = false, error = "duplicate/delete methods not found" };

        var redo = (Action<DuplicateDeleteCellTypeData>)Delegate.CreateDelegate(
            typeof(Action<DuplicateDeleteCellTypeData>), body, duplicate);
        var undo = (Action<DuplicateDeleteCellTypeData>)Delegate.CreateDelegate(
            typeof(Action<DuplicateDeleteCellTypeData>), body, delete);

        var data = new DuplicateDeleteCellTypeData(newType, false);
        var action = new SingleEditorAction<DuplicateDeleteCellTypeData>(redo, undo, data);
        double before = editor.MutationPoints;
        bool done = Enqueue(body, new CombinedEditorAction(action));
        return new
        {
            ok = done,
            newType = newName,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    /// <summary>Changes the reproduction method the same way the dropdown does</summary>
    public static object SetReproduction(Node? scene, string method, int? budSize)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        int index = method switch
        {
            "Budding" => 0,
            "MassBudding" => 1,
            "Sporulation" => 2,
            "SexualIsogamy" => 3,
            _ => -1,
        };

        if (index < 0)
            return new { ok = false, error = "method must be Budding, MassBudding, Sporulation or SexualIsogamy" };

        EnsureBodyPlanTab(editor);
        double before = editor.MutationPoints;
        body.OnReproductionMethodSelected(index);

        if (budSize != null && body.ReproductionMethod == MulticellularReproductionMethod.MassBudding)
            body.OnMassBuddingCellCountChanged(budSize.Value);

        return new
        {
            ok = body.ReproductionMethod.ToString() == method,
            reproductionMethod = body.ReproductionMethod.ToString(),
            massBuddingCellCount = body.DesiredMassBuddingCellCount,
            mutationPointsBefore = Math.Round(before, 1),
            mutationPoints = Math.Round(editor.MutationPoints, 1),
        };
    }

    /// <summary>Opens a cell type in the cell editor tab, so /editor/* changes its organelles</summary>
    public static object EditType(Node? scene, string typeName)
    {
        if (scene is not MulticellularEditor editor)
            return new { ok = false, error = "not in the multicellular editor" };

        var type = editor.EditedSpecies.ModifiableCellTypes.FirstOrDefault(t => t.CellTypeName == typeName);
        if (type == null)
            return new { ok = false, error = "unknown cell type", type = typeName };

        var open = typeof(MulticellularEditor).GetMethod("OpenEditorForCellType", Instance);
        if (open == null)
            return new { ok = false, error = "OpenEditorForCellType not found" };

        open.Invoke(editor, [type, true]);
        var editing = typeof(MulticellularEditor).GetField("selectedCellTypeToEdit", Instance)?.GetValue(editor)
            as CellType;
        return new { ok = editing?.CellTypeName == typeName, editing = editing?.CellTypeName };
    }

    /// <summary>Back to the body plan tab; the game applies the pending cell type edits on this switch</summary>
    public static object ToBodyPlan(Node? scene)
    {
        if (scene is not MulticellularEditor editor)
            return new { ok = false, error = "not in the multicellular editor" };

        EnsureBodyPlanTab(editor);
        return new { ok = true };
    }

    private static void EnsureBodyPlanTab(MulticellularEditor editor)
    {
        var field = typeof(EditorBase<EditorAction, MicrobeStage>).GetField("selectedEditorTab", Instance);
        if (field?.GetValue(editor) is EditorTab current && current == EditorTab.CellEditor)
            return;

        typeof(EditorBase<EditorAction, MicrobeStage>).GetMethod("SetEditorTab", Instance)
            ?.Invoke(editor, [EditorTab.CellEditor]);
    }

    private static bool Enqueue(object component, object action)
    {
        for (var type = component.GetType(); type != null; type = type.BaseType)
        {
            var method = type.GetMethods(Instance | BindingFlags.DeclaredOnly).FirstOrDefault(m =>
                m.Name == "EnqueueAction" && m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType.IsInstanceOfType(action));

            if (method != null)
                return (bool)method.Invoke(component, [action])!;
        }

        throw new MissingMethodException("EnqueueAction not found");
    }

    /// <summary>Sets the species name the body plan editor applies when the editor is left</summary>
    public static object Rename(Node? scene, string name)
    {
        if (scene is not MulticellularEditor editor || FindBodyPlan(editor) is not { } body)
            return new { ok = false, error = "not in the multicellular editor" };

        if (!System.Text.RegularExpressions.Regex.IsMatch(name, Constants.SPECIES_NAME_REGEX))
            return new { ok = false, error = "name must look like 'Genus epithet'", regex = Constants.SPECIES_NAME_REGEX };

        var field = typeof(CellBodyPlanEditorComponent).GetField("newName", Instance);
        if (field == null)
            return new { ok = false, error = "newName field not found" };

        field.SetValue(body, name);
        return new { ok = true, pendingName = name, note = "applied when the editor is finished" };
    }

    private static CellBodyPlanEditorComponent? FindBodyPlan(Node root)
    {
        foreach (var child in root.GetChildren())
        {
            if (child is CellBodyPlanEditorComponent body)
                return body;

            var found = FindBodyPlan(child);
            if (found != null)
                return found;
        }

        return null;
    }
}
