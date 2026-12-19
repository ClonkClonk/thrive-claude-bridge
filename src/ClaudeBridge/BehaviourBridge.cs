namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using Godot;

/// <summary>
///   Behaviour sliders of the species (how AI members act: aggression, opportunism, fear, activity, focus).
///   Uses the editor's public API, so changes are normal undoable editor actions. Main thread only.
/// </summary>
public static class BehaviourBridge
{
    public static object GetState(Node? scene)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindComponent(editor) is not { } component ||
            component.Behaviour == null)
        {
            return new { ok = false, error = "not in the microbe editor or behaviour not found" };
        }

        var values = new Dictionary<string, float>();
        foreach (BehaviouralValueType type in Enum.GetValues(typeof(BehaviouralValueType)))
            values[type.ToString()] = component.Behaviour[type];

        return new
        {
            ok = true,
            values,
            max = Constants.MAX_SPECIES_AGGRESSION,
            note = "0..400. Aggression: peaceful..aggressive, Opportunism: cautious..opportunistic, " +
                "Fear: brave..fearful, Activity: sessile..active, Focus: responsive..focused. Changes are free.",
        };
    }

    public static object Set(Node? scene, string name, float value)
    {
        if (scene is not EditorBase<EditorAction, MicrobeStage> editor || FindComponent(editor) is not { } component)
            return new { ok = false, error = "not in the microbe editor or behaviour not found" };

        if (!Enum.TryParse<BehaviouralValueType>(name, true, out var type))
            return new { ok = false, error = "unknown behaviour", known = Enum.GetNames(typeof(BehaviouralValueType)) };

        component.SetBehaviouralValue(type, Math.Clamp(value, 0, Constants.MAX_SPECIES_AGGRESSION));
        return GetState(scene);
    }

    private static BehaviourEditorSubComponent? FindComponent(Node root)
    {
        if (root is BehaviourEditorSubComponent component)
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
