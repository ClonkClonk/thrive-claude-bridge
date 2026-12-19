namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Linq;
using Arch.Core;
using Arch.Core.Extensions;
using Components;
using Godot;

/// <summary>
///   Reads the game state into plain objects for JSON. Must only be called on the main thread.
///   Only reads what a player could also see or work out; never changes anything.
/// </summary>
public static class StateReader
{
    private static readonly (string Name, Vector3 Direction)[] SampleDirections =
    [
        ("north", new Vector3(0, 0, -1)), ("northeast", new Vector3(1, 0, -1).Normalized()),
        ("east", new Vector3(1, 0, 0)), ("southeast", new Vector3(1, 0, 1).Normalized()),
        ("south", new Vector3(0, 0, 1)), ("southwest", new Vector3(-1, 0, 1).Normalized()),
        ("west", new Vector3(-1, 0, 0)), ("northwest", new Vector3(-1, 0, -1).Normalized()),
    ];

    public static object GetState(Node? scene)
    {
        bool paused = TryGetPaused();

        if (scene is MicrobeStage stage)
            return new { ok = true, scene = "MicrobeStage", paused, stage = ReadMicrobeStage(stage) };

        return new { ok = true, scene = scene?.GetType().Name ?? "none", paused, stage = (object?)null };
    }

    public static object GetSurroundings(Node? scene, float radius)
    {
        if (scene is not MicrobeStage stage)
            return new { ok = false, error = "not in the microbe or multicellular stage" };

        if (!stage.HasAlivePlayer)
            return new { ok = false, error = "player is not alive" };

        var player = stage.Player;
        var playerPosition = player.Get<WorldPosition>().Position;
        uint playerSpeciesId = player.Get<SpeciesMember>().ID;

        var cells = new List<(float Distance, object Info)>();
        var chunks = new List<(float Distance, object Info)>();

        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, SpeciesMember>(),
            (Entity entity, ref WorldPosition position, ref SpeciesMember member) =>
            {
                if (entity == player)
                    return;

                // Colony members are reported through their colony leader
                if (entity.Has<MicrobeColonyMember>() && !entity.Has<MicrobeColony>())
                    return;

                var offset = position.Position - playerPosition;
                float distance = offset.Length();
                if (distance > radius)
                    return;

                int hexCount = entity.Has<OrganelleContainer>() ? entity.Get<OrganelleContainer>().HexCount : 0;
                float? health = null;
                if (entity.Has<Health>())
                {
                    ref var h = ref entity.Get<Health>();
                    if (h.Dead)
                        return;

                    health = h.MaxHealth > 0 ? Round(h.CurrentHealth / h.MaxHealth) : null;
                }

                int colonySize = entity.Has<MicrobeColony>() ? entity.Get<MicrobeColony>().ColonyMembers.Length : 1;

                cells.Add((distance, new
                {
                    species = member.Species.FormattedName,
                    ownSpecies = member.ID == playerSpeciesId,
                    distance = Round(distance),
                    dx = Round(offset.X),
                    dz = Round(offset.Z),
                    hexCount,
                    colonySize,
                    healthFraction = health,
                    sizeRatioToMe = Round(hexCount / (float)Math.Max(1, ReadHexCount(player))),
                }));
            });

        stage.WorldSimulation.EntitySystem.Query(
            new QueryDescription().WithAll<WorldPosition, Engulfable, CompoundStorage>().WithNone<SpeciesMember>(),
            (Entity entity, ref WorldPosition position, ref CompoundStorage storage) =>
            {
                var offset = position.Position - playerPosition;
                float distance = offset.Length();
                if (distance > radius)
                    return;

                chunks.Add((distance, new
                {
                    distance = Round(distance),
                    dx = Round(offset.X),
                    dz = Round(offset.Z),
                    compounds = storage.Compounds.Compounds.Where(c => c.Value > 0.01f)
                        .OrderByDescending(c => c.Value).Take(3)
                        .ToDictionary(c => c.Key.ToString(), c => Round(c.Value)),
                }));
            });

        return new
        {
            ok = true,
            radius,
            note = "dx/dz are world offsets from my cell; -z is north",
            cells = cells.OrderBy(c => c.Distance).Take(25).Select(c => c.Info),
            chunks = chunks.OrderBy(c => c.Distance).Take(15).Select(c => c.Info),
            clouds = ReadClouds(stage, playerPosition),
        };
    }

    private static object ReadMicrobeStage(MicrobeStage stage)
    {
        var world = stage.GameWorld;
        var species = world.PlayerSpecies;

        return new
        {
            kind = species is MulticellularSpecies ? "multicellular" : "microbe",
            gameTimeYears = Math.Round(world.TotalPassedTime),
            playerAlive = stage.HasAlivePlayer,
            movingToEditor = stage.MovingToEditor,
            species = ReadSpecies(species),
            player = stage.HasAlivePlayer ? ReadPlayer(stage) : null,
            patch = ReadPatch(world),
        };
    }

    private static object ReadSpecies(Species species)
    {
        bool? readyForPhase3 = species is MulticellularSpecies multicellular ?
            multicellular.IsReadyForMacroscopic :
            null;

        return new
        {
            name = species.FormattedName,
            generation = species.Generation,
            population = species.Population,
            readyForPhase3,
        };
    }

    /// <summary>
    ///   Fraction 0..1 of the compounds needed for reproduction, or null when it can't be calculated
    /// </summary>
    public static float? ReproductionProgress(MicrobeStage stage)
    {
        try
        {
            var player = stage.Player;
            var gathered = new Dictionary<Compound, float>();
            var total = new Dictionary<Compound, float>();
            player.Get<OrganelleContainer>().CalculateReproductionProgress(
                ref player.Get<ReproductionStatus>(), ref player.Get<SpeciesMember>(), player,
                player.Get<CompoundStorage>().Compounds, stage.GameWorld.WorldSettings, gathered, total);

            float totalNeeded = total.Values.Sum();
            if (totalNeeded <= 0)
                return null;

            return total.Keys.Sum(k => Math.Min(gathered.GetValueOrDefault(k), total[k])) / totalNeeded;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static object ReadPlayer(MicrobeStage stage)
    {
        var player = stage.Player;
        ref var health = ref player.Get<Health>();
        var compounds = player.Get<CompoundStorage>().Compounds;

        object? reproductionInfo;
        try
        {
            var gathered = new Dictionary<Compound, float>();
            var total = new Dictionary<Compound, float>();
            player.Get<OrganelleContainer>().CalculateReproductionProgress(
                ref player.Get<ReproductionStatus>(), ref player.Get<SpeciesMember>(), player, compounds,
                stage.GameWorld.WorldSettings, gathered, total);

            float totalNeeded = total.Values.Sum();
            float totalHave = total.Keys.Sum(k => Math.Min(gathered.GetValueOrDefault(k), total[k]));

            reproductionInfo = new
            {
                progress = totalNeeded > 0 ? Round(totalHave / totalNeeded) : 0,
                perCompound = total.Where(t => t.Value > 0).ToDictionary(t => t.Key.ToString(), t => new
                {
                    have = Round(gathered.GetValueOrDefault(t.Key)),
                    need = Round(t.Value),
                }),
            };
        }
        catch (Exception e)
        {
            // Multicellular players may not support this calculation the same way
            reproductionInfo = new { error = e.Message };
        }

        int colonySize = player.Has<MicrobeColony>() ? player.Get<MicrobeColony>().ColonyMembers.Length : 1;
        var position = player.Get<WorldPosition>().Position;

        return new
        {
            position = new { x = Round(position.X), z = Round(position.Z) },
            health = Round(health.CurrentHealth),
            maxHealth = Round(health.MaxHealth),
            hexCount = ReadHexCount(player),
            colonySize,
            compounds = compounds.Compounds
                .Where(c => compounds.IsUseful(c.Key))
                .ToDictionary(c => c.Key.ToString(), c => new
                {
                    amount = Round(c.Value),
                    capacity = Round(compounds.GetCapacityForCompound(c.Key)),
                }),
            reproduction = reproductionInfo,
        };
    }

    private static object? ReadPatch(GameWorld world)
    {
        var patch = world.Map.CurrentPatch;
        if (patch == null)
            return null;

        return PatchBridge.DescribePatch(patch, world.PlayerSpecies);
    }

    private static object ReadClouds(MicrobeStage stage, Vector3 playerPosition)
    {
        var clouds = stage.WorldSimulation.CloudSystem;
        var here = new Dictionary<Compound, float>();
        clouds.GetAllAvailableAt(playerPosition, here, false);

        // Sample around the cell so the strongest direction per compound can be followed
        var best = new Dictionary<Compound, (string Direction, float Amount)>();
        var sample = new Dictionary<Compound, float>();
        foreach (var (name, direction) in SampleDirections)
        {
            foreach (var step in new[] { 15.0f, 35.0f })
            {
                sample.Clear();
                clouds.GetAllAvailableAt(playerPosition + direction * step, sample, false);
                foreach (var entry in sample)
                {
                    if (!best.TryGetValue(entry.Key, out var current) || entry.Value > current.Amount)
                        best[entry.Key] = ($"{name} ({step:0})", entry.Value);
                }
            }
        }

        return new
        {
            here = here.Where(h => h.Value > 0.01f).ToDictionary(h => h.Key.ToString(), h => Round(h.Value)),
            strongestNearby = best.Where(b => b.Value.Amount > 0.01f).ToDictionary(b => b.Key.ToString(),
                b => new { direction = b.Value.Direction, amount = Round(b.Value.Amount) }),
        };
    }

    private static int ReadHexCount(Entity entity)
    {
        if (entity.Has<MicrobeColony>())
            return entity.Get<MicrobeColony>().HexCount;

        return entity.Has<OrganelleContainer>() ? entity.Get<OrganelleContainer>().HexCount : 0;
    }

    private static bool TryGetPaused()
    {
        try
        {
            return PauseManager.Instance.Paused;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static float Round(float value)
    {
        return MathF.Round(value, 2);
    }
}
