namespace ClaudeBridge;

using System;
using System.Reflection;
using Arch.Core.Extensions;
using Components;
using Godot;

/// <summary>
///   Stage transitions, done through the same HUD buttons a player presses. Main thread only.
/// </summary>
public static class StageBridge
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object BecomeMulticellular(Node? scene, Autopilot autopilot)
    {
        if (scene is not MicrobeStage stage)
            return new { ok = false, error = "not in the microbe stage" };

        if (!stage.HasAlivePlayer)
            return new { ok = false, error = "no living player cell" };

        var player = stage.Player;
        int size = player.Has<MicrobeColony>() ? player.Get<MicrobeColony>().ColonyMembers.Length : 1;
        if (size < Constants.COLONY_SIZE_REQUIRED_FOR_MULTICELLULAR)
        {
            return new
            {
                ok = false, error = "colony too small", colonySize = size,
                required = Constants.COLONY_SIZE_REQUIRED_FOR_MULTICELLULAR,
            };
        }

        var method = typeof(MicrobeHUD).GetMethod("OnBecomeMulticellularPressed", Instance);
        if (method == null)
            return new { ok = false, error = "multicellular button handler not found (Thrive version changed?)" };

        autopilot.Resume();
        method.Invoke(stage.HUD, null);
        return new { ok = true, note = "moving to the multicellular editor", colonySize = size };
    }
}
