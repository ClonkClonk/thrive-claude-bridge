namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;

/// <summary>
///   Environmental tolerances in the microbe editor. Changes go through the same sliders a player drags, so the
///   game applies its own MP costs, limits and undo actions. Slider fields are private in Thrive 2.0.0 and are
///   reached by reflection. Main thread only.
/// </summary>
public static class ToleranceBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Dictionary<string, string> SliderFields = new()
    {
        ["temperature"] = "temperatureSlider",
        ["temperatureRange"] = "temperatureToleranceRangeSlider",
        ["pressure"] = "pressureSlider",
        ["pressureRange"] = "pressureToleranceRangeSlider",
        ["oxygen"] = "oxygenResistanceSlider",
        ["uv"] = "uvResistanceSlider",
    };

    public static object GetState(Node? scene)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindComponent(editor) is not { } component)
            return new { ok = false, error = "not in the microbe editor or tolerances not found" };

        var current = component.CurrentTolerances;
        var optimal = ((ICellEditorData)editor).GetOptimalTolerancesForCurrentPatch();
        var result = ((ICellEditorData)editor).CalculateCurrentTolerances(current);
        var biome = ((ICellEditorData)editor).CurrentPatch.Biome;

        var sliders = new Dictionary<string, object>();
        foreach (var (name, field) in SliderFields)
        {
            if (GetSlider(component, field) is { } slider)
            {
                sliders[name] = new
                {
                    value = slider.Value, min = slider.MinValue, max = slider.MaxValue, step = slider.Step,
                };
            }
        }

        return new
        {
            ok = true,
            mutationPoints = editor.MutationPoints,
            patch = ((ICellEditorData)editor).CurrentPatch.Name.ToString(),
            environment = new
            {
                temperature = SafeAmbient(biome, Compound.Temperature),
                pressure = biome.Pressure,
                oxygen = SafeAmbient(biome, Compound.Oxygen),
                sunlight = SafeAmbient(biome, Compound.Sunlight),
            },
            current = Describe(current),
            optimal = Describe(optimal),
            scores = new
            {
                overall = result.OverallScore,
                temperature = result.TemperatureScore,
                pressure = result.PressureScore,
                oxygen = result.OxygenScore,
                uv = result.UVScore,
            },
            sliders,
        };
    }

    /// <summary>
    ///   Moves one slider. The game may clamp the value to what the remaining MP allow, or refuse it.
    /// </summary>
    public static object Set(Node? scene, string parameter, float value)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindComponent(editor) is not { } component)
            return new { ok = false, error = "not in the microbe editor or tolerances not found" };

        if (!SliderFields.TryGetValue(parameter, out var field))
            return new { ok = false, error = "unknown parameter", known = SliderFields.Keys };

        var slider = GetSlider(component, field);
        if (slider == null)
            return new { ok = false, error = "slider not found (Thrive version changed?)" };

        int mpBefore = (int)editor.MutationPoints;
        double before = slider.Value;
        slider.Value = Math.Clamp(value, slider.MinValue, slider.MaxValue);

        return new
        {
            ok = true,
            parameter,
            requested = value,
            before,
            after = slider.Value,
            mutationPointsBefore = mpBefore,
            mutationPoints = editor.MutationPoints,
            note = Math.Abs(slider.Value - value) > slider.Step ? "clamped by MP or slider limits" : null,
        };
    }

    /// <summary>
    ///   Moves the sliders towards the patch optimum in the given order until MP run out
    /// </summary>
    public static object Optimize(Node? scene, string order)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindComponent(editor) is not { } component)
            return new { ok = false, error = "not in the microbe editor or tolerances not found" };

        var optimal = ((ICellEditorData)editor).GetOptimalTolerancesForCurrentPatch();
        var targets = new Dictionary<string, float>
        {
            ["temperature"] = optimal.PreferredTemperature,
            ["temperatureRange"] = optimal.TemperatureTolerance,
            ["pressure"] = optimal.PressureMinimum,
            ["pressureRange"] = optimal.PressureTolerance,
            ["oxygen"] = optimal.OxygenResistance,
            ["uv"] = optimal.UVResistance,
        };

        var steps = new List<object>();
        foreach (var raw in order.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!targets.TryGetValue(raw, out var target))
            {
                steps.Add(new { parameter = raw, error = "unknown" });
                continue;
            }

            steps.Add(Set(scene, raw, target));
        }

        return new { ok = true, steps, state = GetState(scene) };
    }

    private static object Describe(IReadOnlyEnvironmentalTolerances t)
    {
        return new
        {
            temperature = t.PreferredTemperature,
            temperatureRange = t.TemperatureTolerance,
            pressure = t.PressureMinimum,
            pressureRange = t.PressureTolerance,
            oxygen = t.OxygenResistance,
            uv = t.UVResistance,
        };
    }

    private static float? SafeAmbient(BiomeConditions biome, Compound compound)
    {
        if (biome.TryGetCompound(compound, CompoundAmountType.Biome, out var properties))
            return properties.Ambient;

        return null;
    }

    private static Godot.Range? GetSlider(TolerancesEditorSubComponent component, string field)
    {
        return typeof(TolerancesEditorSubComponent).GetField(field, Instance)?.GetValue(component) as Godot.Range;
    }

    private static TolerancesEditorSubComponent? FindComponent(Node root)
    {
        if (root is TolerancesEditorSubComponent component)
            return component;

        foreach (var child in root.GetChildren())
        {
            var found = FindComponent(child);
            if (found != null)
                return found;
        }

        return null;
    }
}
