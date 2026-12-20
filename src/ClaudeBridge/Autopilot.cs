namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Arch.Core;
using Arch.Core.Extensions;
using Components;
using Godot;

/// <summary>
///   Real-time control of the player cell. Claude sets a goal, this class steers every frame.
///   Uses only what a player has: movement, looking, and the same ability calls the keyboard uses.
///   All methods must be called on the main thread.
/// </summary>
public sealed class Autopilot
{
    public const string PauseLockName = "ClaudeBridge";

    private const float ArriveDistance = 4;
    private const float ThreatDistance = 45;
    private const float ChunkEngulfDistance = 14;
    private const float HazardScanDistance = 60;
    private const float RadiationMargin = 8;
    private const float HazardFleeDistance = 16;
    private const float HazardCloudClearance = 12;
    private const float H2SAvoidDensity = 50;
    private const float IronChunkRange = 220;
    private const float SiderophoreDistance = 22;
    private const float H2SInternalLimit = 0.03f;
    private const float PreyValue = 40;
    private const int MaxEvents = 60;
    private const float RestBelowAtp = 0.2f;
    private const float ResumeAboveAtp = 0.75f;

    private static readonly Vector3 Forward = new(0, 0, -1);

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<object> events = new();
    private readonly Random random = new();
    private readonly Dictionary<Compound, float> cloudSample = new();
    private readonly List<Vector3> hazards = new();
    private readonly List<(Vector3 Position, float Radius)> radiationSources = new();
    private bool inH2S;
    private bool lastRevertOffered;
    private double lastH2STime = -100;
    private float maxH2SSinceCheck;
    private float lastH2SAmount;
    private bool inRadiation;
    private double editorReadySince = -1;

    private PlayerMicrobeInput? disabledInput;
    private bool weEngulfing;
    private double lastTick;
    private double unpausedSeconds;
    private Vector3 wanderDirection = Forward;
    private double wanderUntil;
    private bool lastAlive = true;
    private bool lastCanEdit;
    private bool lastThreat;
    private bool pausedByUs;
    private bool resting;
    private bool weBinding;
    private bool waitingToEnterEditor;
    private bool fuelGatheringBeforeEditor;
    private float healthAtLastCheck = float.MaxValue;
    private int lastColonySize = 1;
    private double lastSampleTime = double.MinValue;
    private readonly List<(double Time, float Progress)> reproductionSamples = new();
    private float lastHealth;
    private float lastAtp;

    public bool InControl { get; private set; }

    public string Mode { get; private set; } = "idle";

    public HashSet<Compound> WantedCompounds { get; } = new();

    public Vector3 MoveTarget { get; private set; }

    public string? CurrentActivity { get; private set; }

    public bool PauseOnThreat { get; set; } = false;

    /// <summary>
    ///   How often engulf mode was switched on for a digestible chunk (for the journal)
    /// </summary>
    public int ChunksTargeted { get; private set; }

    /// <summary>
    ///   Siderophores fired at big iron chunks (for the journal)
    /// </summary>
    public int SiderophoresFired { get; private set; }

    /// <summary>
    ///   How often the cell had to stop swimming because ATP ran low
    /// </summary>
    public int RestCount { get; private set; }

    public bool PauseOnEditorReady { get; set; } = true;

    /// <summary>
    ///   Go into the editor as soon as reproduction is complete (the world is frozen there)
    /// </summary>
    public bool AutoEnterEditor { get; set; } = true;

    /// <summary>
    ///   Colony size the "colony" goal aims for (5 is what the game needs for multicellularity)
    /// </summary>
    public int ColonyTarget { get; set; } = 5;

    public bool PauseOnDeath { get; set; } = true;

    /// <summary>
    ///   Pause after this many unpaused seconds so Claude can check in. 0 disables it.
    /// </summary>
    public double CheckpointSeconds { get; set; }

    public object Status()
    {
        return new
        {
            ok = true,
            inControl = InControl,
            mode = Mode,
            activity = CurrentActivity,
            wantedCompounds = WantedCompounds.Select(c => c.ToString()),
            chunksTargeted = ChunksTargeted,
            siderophoresFired = SiderophoresFired,
            restCount = RestCount,
            reproductionProgress = reproductionSamples.Count > 0 ? Math.Round(reproductionSamples[^1].Progress, 2) : (double?)null,
            editorEtaSeconds = EditorEtaSeconds(),
            resting,
            moveTarget = Mode == "move_to" ? new { x = MoveTarget.X, z = MoveTarget.Z } : null,
            settings = new
            {
                pauseOnThreat = PauseOnThreat,
                pauseOnEditorReady = PauseOnEditorReady,
                autoEnterEditor = AutoEnterEditor,
                pauseOnDeath = PauseOnDeath,
                checkpointSeconds = CheckpointSeconds,
            },
            pausedByClaude = pausedByUs && IsPaused(),
            secondsSinceResume = Math.Round(unpausedSeconds, 1),
        };
    }

    public object Events(bool clear)
    {
        var copy = events.ToList();
        if (clear)
            events.Clear();

        return new { ok = true, events = copy };
    }

    public object TakeControl(Node? scene)
    {
        InControl = true;
        Log("control", "Claude has taken control");
        ApplyInputState(scene as MicrobeStage);
        return Status();
    }

    public object ReleaseControl()
    {
        InControl = false;
        SetMode("idle");
        StopEngulfIfOurs(null);

        if (disabledInput != null && GodotObject.IsInstanceValid(disabledInput) && disabledInput.IsInsideTree())
            InputManager.RegisterReceiver(disabledInput);

        disabledInput = null;
        Log("control", "Control given back to the player");
        return Status();
    }

    public object Pause(string reason)
    {
        if (!pausedByUs)
        {
            PauseManager.Instance.AddPause(PauseLockName);
            pausedByUs = true;
            Log("pause", reason);
        }

        return Status();
    }

    public object Resume()
    {
        if (pausedByUs)
        {
            PauseManager.Instance.Resume(PauseLockName);
            pausedByUs = false;
            unpausedSeconds = 0;
            Log("resume", "Game resumed");
        }

        return Status();
    }

    public object SetGoal(string mode, IEnumerable<Compound>? compounds, Vector3? target)
    {
        switch (mode)
        {
            case "idle":
            case "hunt":
            case "wander":
            case "colony":
                break;
            case "gather":
                WantedCompounds.Clear();
                if (compounds != null)
                    WantedCompounds.UnionWith(compounds);

                if (WantedCompounds.Count < 1)
                    return new { ok = false, error = "gather needs at least one compound" };

                break;
            case "move_to":
                if (target == null)
                    return new { ok = false, error = "move_to needs x and z" };

                MoveTarget = target.Value;
                break;
            default:
                return new { ok = false, error = "unknown mode", mode };
        }

        SetMode(mode);
        return Status();
    }

    /// <summary>
    ///   Runs one of the player abilities exactly like the matching key would
    /// </summary>
    public object DoAction(Node? scene, string name)
    {
        if (scene is not MicrobeStage stage || !stage.HasAlivePlayer)
            return new { ok = false, error = "no living player cell" };

        var input = stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput");
        if (input == null)
            return new { ok = false, error = "player input node not found" };

        switch (name)
        {
            case "toggle_engulf":
                input.ToggleEngulf();
                weEngulfing = false;
                break;
            case "toxin":
                input.EmitToxin();
                break;
            case "siderophore":
                input.EmitSiderophore();
                break;
            case "toggle_mucocyst":
                input.ToggleMucocyst();
                break;
            case "eject_engulfed":
                input.EjectAllEngulfed();
                break;
            case "toggle_binding":
                input.ToggleBinding();
                break;
            case "unbind_all":
                input.UnbindAll();
                break;
            default:
                return new { ok = false, error = "unknown action", name };
        }

        Log("action", name);
        return new { ok = true, action = name };
    }

    /// <summary>
    ///   Called once per frame on the main thread
    /// </summary>
    public void Tick(Node? scene)
    {
        double now = clock.Elapsed.TotalSeconds;
        double delta = Math.Min(now - lastTick, 0.25);
        lastTick = now;

        if (scene is not MicrobeStage stage)
            return;

        // Death and editor readiness are tracked even without control so Claude learns about them
        bool alive = stage.HasAlivePlayer;
        if (!alive && lastAlive)
        {
            Log("death", $"My cell died (last seen: health {lastHealth:0.#}, ATP {lastAtp:0.##}, " +
                $"activity {CurrentActivity ?? "none"})");
            if (InControl && PauseOnDeath)
                Pause("auto pause: cell died");
        }

        lastAlive = alive;

        // The game offers to revert to the last editor after several deaths: tell Claude and hold still to decide
        bool revertOffered = RevertBridge.IsOffered(stage);
        if (revertOffered && !lastRevertOffered)
        {
            Log("revert_offered", "The game offers to go back to the previous editor (GET /revert, /revert/accept)");
            if (InControl && !IsPaused())
                Pause("auto pause: revert to editor offered");
        }

        lastRevertOffered = revertOffered;

        if (!alive)
            return;

        var player = stage.Player;
        bool canEdit = player.Has<OrganelleContainer>() && player.Get<OrganelleContainer>().AllOrganellesDivided;
        if (canEdit && !lastCanEdit)
        {
            Log("editor_ready", "Reproduction complete, the editor can be entered");
            waitingToEnterEditor = true;
            editorReadySince = -1;
        }

        // The cell keeps its compounds and health through the editor, so enter only once it is not starving
        if (canEdit && waitingToEnterEditor && !IsPaused())
        {
            var vitals = player.Get<CompoundStorage>().Compounds;
            float atpFill = vitals.GetCompoundAmount(Compound.ATP) /
                Math.Max(0.01f, vitals.GetCapacityForCompound(Compound.ATP));
            bool healthy = !player.Has<Health>() ||
                player.Get<Health>().CurrentHealth >= player.Get<Health>().MaxHealth * 0.5f;

            // Iron eaters run on iron, everyone else on glucose
            var fuelCompound = IsIronEater(player) ? Compound.Iron : Compound.Glucose;
            float glucoseFillNow = vitals.GetCompoundAmount(fuelCompound) /
                Math.Max(0.01f, vitals.GetCapacityForCompound(fuelCompound));
            if (editorReadySince < 0)
                editorReadySince = now;

            // Never wait for fuel forever: after two minutes the editor is entered anyway
            bool waitedTooLong = now - editorReadySince > 120;
            bool fuelled = glucoseFillNow >= 0.4f;

            if (InControl && AutoEnterEditor && !waitedTooLong && atpFill < 0.6f && healthy && glucoseFillNow >= 0.1f)
            {
                // Rest until ATP and health recover (only works while there is glucose to burn)
                ref var restControl = ref player.Get<MicrobeControl>();
                restControl.MovementDirection = Vector3.Zero;
                CurrentActivity = "refuelling before the editor";
                lastCanEdit = canEdit;
                return;
            }

            if (InControl && AutoEnterEditor && !waitedTooLong && healthy && (!fuelled || atpFill < 0.6f))
            {
                // Out of fuel: keep gathering (normal behaviour below) before entering the editor, otherwise the
                // new generation starts starving
                fuelGatheringBeforeEditor = true;
            }
            else
            {
                fuelGatheringBeforeEditor = false;
                waitingToEnterEditor = false;
                editorReadySince = -1;
                if (InControl && AutoEnterEditor && !stage.MovingToEditor && stage.HUD.StartMoveToEditor())
                {
                    // In the editor the game world is frozen, so nothing can happen to the cell while Claude is away
                    Log("editor_entered",
                        "Entered the editor automatically, game time is frozen until Claude finishes");
                }
                else if (InControl && PauseOnEditorReady)
                {
                    Pause("auto pause: editor ready");
                }
            }
        }

        lastCanEdit = canEdit;

        if (!InControl)
            return;

        ApplyInputState(stage);

        if (IsPaused())
            return;

        unpausedSeconds += delta;
        SampleReproduction(stage);
        if (CheckpointSeconds > 0 && unpausedSeconds >= CheckpointSeconds)
        {
            Pause($"auto pause: checkpoint after {CheckpointSeconds:0} s");
            return;
        }

        Steer(stage, player, now);
    }

    private void SampleReproduction(MicrobeStage stage)
    {
        if (unpausedSeconds - lastSampleTime < 2)
            return;

        lastSampleTime = unpausedSeconds;
        var progress = StateReader.ReproductionProgress(stage);
        if (progress == null)
            return;

        // A drop means a new generation or death: start the estimate over
        if (reproductionSamples.Count > 0 && progress.Value < reproductionSamples[^1].Progress - 0.05f)
            reproductionSamples.Clear();

        reproductionSamples.Add((unpausedSeconds, progress.Value));
        while (reproductionSamples.Count > 2 && unpausedSeconds - reproductionSamples[0].Time > 90)
            reproductionSamples.RemoveAt(0);
    }

    /// <summary>
    ///   Rough estimate of game seconds until reproduction completes, based on the last 90 seconds
    /// </summary>
    private double? EditorEtaSeconds()
    {
        if (reproductionSamples.Count < 3)
            return null;

        var first = reproductionSamples[0];
        var last = reproductionSamples[^1];
        double rate = (last.Progress - first.Progress) / Math.Max(1, last.Time - first.Time);
        if (rate <= 0.0001)
            return null;

        return Math.Round(Math.Max(0, 1 - last.Progress) / rate);
    }

    private static bool IsPaused()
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

    private static int HexCount(Entity entity)
    {
        if (entity.Has<MicrobeColony>())
            return entity.Get<MicrobeColony>().HexCount;

        return entity.Has<OrganelleContainer>() ? entity.Get<OrganelleContainer>().HexCount : 0;
    }

    private void Steer(MicrobeStage stage, Entity player, double now)
    {
        ref var position = ref player.Get<WorldPosition>();
        ref var control = ref player.Get<MicrobeControl>();
        var here = position.Position;

        // Remember vitals so a death can be explained afterwards
        var bag = player.Get<CompoundStorage>().Compounds;
        float atp = bag.GetCompoundAmount(Compound.ATP);
        float atpCapacity = Math.Max(0.01f, bag.GetCapacityForCompound(Compound.ATP));
        lastAtp = atp;
        float h2sNow = bag.GetCompoundAmount(Compound.Hydrogensulfide);
        // Only fresh uptake counts: a small leftover amount that the cell cannot use stays forever and must not
        // keep the autopilot fleeing (it starved cells in 1.3.0-1.4.1)
        if (h2sNow > lastH2SAmount + 0.002f)
            lastH2STime = now;
        lastH2SAmount = h2sNow;
        maxH2SSinceCheck = Math.Max(maxH2SSinceCheck, h2sNow);
        if (player.Has<Health>())
        {
            float health = player.Get<Health>().CurrentHealth;
            if (health < healthAtLastCheck - 3)
            {
                Log("damage", $"Health {healthAtLastCheck:0.#} -> {health:0.#} (ATP {atp:0.##}, " +
                    $"glucose {bag.GetCompoundAmount(Compound.Glucose):0.##}, " +
                    $"H2S {h2sNow:0.###} (max {maxH2SSinceCheck:0.###}, cloud {H2SAt(stage.WorldSimulation.CloudSystem, here):0.##}), " +
                    $"heat {bag.GetCompoundAmount(Compound.Temperature):0.##}, " +
                    $"activity {CurrentActivity ?? "none"}, nearest other cell: {NearestOtherCell(stage, player, here)}, " +
                    $"sources: {DamageSources(player)}, touch hazards nearby: {hazards.Count}, " +
                    $"radiation {bag.GetCompoundAmount(Compound.Radiation):0.##}, " +
                    $"maxHealth {player.Get<Health>().MaxHealth:0.#}, other compounds: {OtherCompounds(bag)})");
                healthAtLastCheck = health;
                maxH2SSinceCheck = 0;
            }
            else if (health > healthAtLastCheck)
            {
                healthAtLastCheck = health;
            }

            lastHealth = health;
        }

        // Swimming costs ATP. When it runs low, stop and let production catch up instead of starving.
        float restBelow = IsPhototroph(player) ? 0.45f : RestBelowAtp;
        if (!resting && atp < atpCapacity * restBelow)
        {
            resting = true;
            ++RestCount;
        }
        else if (resting && atp > atpCapacity * ResumeAboveAtp)
        {
            resting = false;
        }

        // Safety first: flee from anything that could engulf me, whatever the goal
        var threat = FindThreat(stage, player, here);
        bool threatNow = threat != null;
        if (threatNow && !lastThreat)
        {
            Log("threat", "A larger cell is close");
            if (PauseOnThreat)
            {
                lastThreat = true;
                Pause("auto pause: threat nearby");
                return;
            }
        }

        lastThreat = threatNow;

        if (threat != null)
        {
            var away = here - threat.Value;
            away.Y = 0;
            SwimTowards(ref control, here, here + away.Normalized() * 30);

            // Out of ATP the cell takes starvation damage on top of the attack: flee at half effort to keep some ATP
            if (atp < atpCapacity * 0.15f)
                control.MovementDirection = Forward * 0.5f;

            StopEngulfIfOurs(stage);
            CurrentActivity = atp < atpCapacity * 0.15f ? "fleeing (saving ATP)" : "fleeing";
            return;
        }

        // Touch hazards (ice shards, radioactive or toxic chunks) hurt on contact: steer clear of them first
        hazards.Clear();
        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, DamageOnTouch>(),
            (Entity entity, ref WorldPosition hazardPosition, ref DamageOnTouch damage) =>
            {
                if (entity == player || damage.DamageAmount <= 0)
                    return;

                if ((hazardPosition.Position - here).Length() < HazardScanDistance)
                    hazards.Add(hazardPosition.Position);
            });

        // Radioactive chunks irradiate everything within their radius; without melanosomes that kills quickly
        radiationSources.Clear();
        bool radiationProtected = player.Has<OrganelleContainer>() &&
            player.Get<OrganelleContainer>().RadiationProtection > 0;
        if (!radiationProtected)
        {
            stage.WorldSimulation.EntitySystem.Query(
                new QueryDescription().WithAll<WorldPosition, RadiationSource>(),
                (Entity entity, ref WorldPosition sourcePosition, ref RadiationSource source) =>
                {
                    if (source.Radius <= 0)
                        return;

                    if ((sourcePosition.Position - here).Length() < source.Radius + HazardScanDistance)
                        radiationSources.Add((sourcePosition.Position, source.Radius));
                });
        }

        if (Mode != "idle" && radiationSources.Count > 0)
        {
            var push = Vector3.Zero;
            foreach (var (sourcePosition, radius) in radiationSources)
            {
                var away = here - sourcePosition;
                away.Y = 0;
                float distance = away.Length();
                if (distance < radius + RadiationMargin && distance > 0.01f)
                    push += away.Normalized() * (radius + RadiationMargin - distance);
            }

            if (push.LengthSquared() > 0)
            {
                if (!inRadiation)
                    Log("radiation", "Leaving the radius of a radioactive chunk");

                inRadiation = true;
                SwimTowards(ref control, here, here + push.Normalized() * 30);
                StopEngulfIfOurs(stage);
                CurrentActivity = "leaving radiation";
                return;
            }
        }

        inRadiation = false;

        if (Mode != "idle" && hazards.Count > 0)
        {
            var push = Vector3.Zero;
            foreach (var hazard in hazards)
            {
                var away = here - hazard;
                away.Y = 0;
                float distance = away.Length();
                if (distance < HazardFleeDistance && distance > 0.01f)
                    push += away / (distance * distance);
            }

            if (push.LengthSquared() > 0)
            {
                SwimTowards(ref control, here, here + push.Normalized() * 30);
                StopEngulfIfOurs(stage);
                CurrentActivity = "avoiding a hazard";
                return;
            }
        }

        // Hydrogen sulfide poisons cells without chemosynthesizing proteins: leave such clouds before anything else
        if (Mode != "idle" && !HasHydrogenSulfideProtection(player))
        {
            var clouds = stage.WorldSimulation.CloudSystem;
            float h2sHere = H2SAt(clouds, here);
            float h2sInside = bag.GetCompoundAmount(Compound.Hydrogensulfide);
            // A starving iron eater must reach its iron: then only dense clouds count, not trickle uptake
            bool fuelEmpty = IsIronEater(player) && bag.GetCompoundAmount(Compound.Iron) <
                0.25f * Math.Max(0.01f, bag.GetCapacityForCompound(Compound.Iron));
            if (h2sHere > H2SAvoidDensity || (!fuelEmpty && ((h2sInside > H2SInternalLimit && now - lastH2STime < 10) ||
                    now - lastH2STime < 2)))
            {
                Vector3? exit = null;
                float lowest = float.MaxValue;
                for (int i = 0; i < 16; ++i)
                {
                    float angle = i * Mathf.Tau / 16;
                    var direction = new Vector3(Mathf.Sin(angle), 0, -Mathf.Cos(angle));
                    var near = here + direction * 10;
                    if (NearHazard(near))
                        continue;

                    float total = H2SAt(clouds, near) + H2SAt(clouds, here + direction * 25) * 0.7f;
                    if (total < lowest)
                    {
                        lowest = total;
                        exit = here + direction * 30;
                    }
                }

                if (!inH2S)
                    Log("h2s", $"Leaving a hydrogen sulfide cloud (density {h2sHere:0.##}, inside {h2sInside:0.###})");

                inH2S = true;
                resting = false;
                if (exit != null)
                    SwimTowards(ref control, here, exit.Value);

                StopEngulfIfOurs(stage);
                CurrentActivity = "leaving a hydrogen sulfide cloud";
                return;
            }

            inH2S = false;
        }

        // Resting only helps when there is fuel to turn into ATP. Without glucose the cell must find food instead.
        float glucoseFill = bag.GetCompoundAmount(Compound.Glucose) /
            Math.Max(0.01f, bag.GetCapacityForCompound(Compound.Glucose));
        // Iron eaters run on iron, not glucose
        if (IsIronEater(player))
        {
            glucoseFill = bag.GetCompoundAmount(Compound.Iron) /
                Math.Max(0.01f, bag.GetCapacityForCompound(Compound.Iron));
        }
        // Phototrophs make their own glucose: resting still pays off for them without stored fuel
        bool phototroph = IsPhototroph(player);
        if (resting && glucoseFill < 0.1f && Mode != "idle" && !phototroph)
            resting = false;

        if (resting && Mode != "idle")
        {
            control.MovementDirection = Vector3.Zero;
            StopEngulfIfOurs(stage);
            CurrentActivity = "resting to recover ATP";
            return;
        }

        switch (Mode)
        {
            case "idle":
                control.MovementDirection = Vector3.Zero;
                StopEngulfIfOurs(stage);
                CurrentActivity = "waiting";
                break;
            case "move_to":
                if ((MoveTarget - here).Length() < ArriveDistance)
                {
                    control.MovementDirection = Vector3.Zero;
                    Log("arrived", "Reached the move target");
                    SetMode("idle");
                    break;
                }

                SwimTowards(ref control, here, MoveTarget);
                CurrentActivity = "moving to target";
                break;
            case "gather":
                Gather(stage, player, ref control, here, now);
                break;
            case "hunt":
                Hunt(stage, player, ref control, here, now);
                break;
            case "colony":
                BuildColony(stage, player, ref control, here, now);
                break;
            case "wander":
                Wander(ref control, here, now);
                break;
        }
    }

    private void Gather(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now)
    {
        var storage = player.Get<CompoundStorage>().Compounds;

        // Compounds that are already nearly full matter less
        var weights = new Dictionary<Compound, float>();
        foreach (var compound in WantedCompounds)
        {
            float capacity = storage.GetCapacityForCompound(compound);
            float fill = capacity > 0 ? storage.GetCompoundAmount(compound) / capacity : 0;
            weights[compound] = Math.Max(0.05f, 1 - fill);
        }

        // Without chemosynthesizing proteins or a chemoplast hydrogen sulfide is poison: never seek it out
        if (!HasHydrogenSulfideProtection(player))
            weights.Remove(Compound.Hydrogensulfide);

        // Starving: energy sources first
        bool ironEater = IsIronEater(player);
        var fuel = ironEater ? Compound.Iron : Compound.Glucose;
        if (ironEater && !weights.ContainsKey(Compound.Iron))
            weights[Compound.Iron] = 1;

        float glucoseCapacity = storage.GetCapacityForCompound(fuel);
        bool starving = glucoseCapacity > 0 &&
            storage.GetCompoundAmount(fuel) / glucoseCapacity < 0.3f;
        if (starving)
        {
            // Raw materials the cell turns into glucose itself count as energy too
            bool empty = storage.GetCompoundAmount(fuel) / glucoseCapacity < 0.1f;
            float factor = empty ? 10 : 4;

            // With no fuel left, chasing reproduction compounds only burns ATP: look for energy alone
            if (empty)
            {
                foreach (var key in weights.Keys.ToList())
                {
                    if (key != Compound.Glucose && key != Compound.Hydrogensulfide && key != Compound.Temperature &&
                        key != Compound.Iron)
                        weights[key] = 0;
                }
            }

            foreach (var energy in new[]
                         { Compound.Glucose, Compound.Hydrogensulfide, Compound.Temperature, Compound.Iron })
            {
                if (weights.ContainsKey(energy))
                    weights[energy] *= factor;
            }
        }

        // Best cloud direction
        var clouds = stage.WorldSimulation.CloudSystem;
        bool avoidH2S = !HasHydrogenSulfideProtection(player);
        Vector3? bestPoint = null;
        float bestScore = 0;
        for (int i = 0; i < 16; ++i)
        {
            float angle = i * Mathf.Tau / 16;
            var direction = new Vector3(Mathf.Sin(angle), 0, -Mathf.Cos(angle));
            foreach (var distance in starving ? new[] { 8.0f, 20.0f, 40.0f, 70.0f } : new[] { 8.0f, 20.0f, 40.0f })
            {
                cloudSample.Clear();
                var point = here + direction * distance;
                if (NearHazard(point))
                    continue;

                if (avoidH2S && (H2SAt(clouds, point) > H2SAvoidDensity ||
                        H2SAt(clouds, here + direction * (distance * 0.5f)) > H2SAvoidDensity))
                {
                    continue;
                }

                cloudSample.Clear();
                clouds.GetAllAvailableAt(point, cloudSample, true);

                float score = 0;
                foreach (var entry in cloudSample)
                {
                    if (weights.TryGetValue(entry.Key, out var weight))
                        score += entry.Value * weight;
                }

                score /= 1 + distance * 0.05f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPoint = point;
                }
            }
        }

        // Best engulfable thing I can actually swallow and digest (chunks, remnants, snow). Wanted compounds count
        // fully, other useful compounds a little, so digestible material is eaten even when it is not on the list.
        Vector3? chunkPoint = null;
        float chunkScore = 0;
        bool canEngulf = player.Has<CellProperties>() && player.Get<CellProperties>().MembraneType.CanEngulf;
        if (canEngulf && player.Has<Engulfer>() && player.Has<OrganelleContainer>())
        {
            var engulfer = player.Get<Engulfer>();
            var organelles = player.Get<OrganelleContainer>();
            uint mySpecies = player.Get<SpeciesMember>().ID;
            stage.WorldSimulation.EntitySystem.Query(
                new QueryDescription().WithAll<WorldPosition, Engulfable, CompoundStorage>()
                    .WithNone<SpeciesMember, DamageOnTouch>(),
                (Entity entity, ref WorldPosition chunkPosition, ref Engulfable engulfable,
                    ref CompoundStorage chunkStorage) =>
                {
                    float distance = (chunkPosition.Position - here).Length();
                    if (NearHazard(chunkPosition.Position))
                        return;

                    if (distance > (ironEater ? IronChunkRange : 70) ||
                        engulfable.PhagocytosisStep != PhagocytosisPhase.None)
                        return;

                    if (organelles.CanDigestObject(ref engulfable) != DigestCheckResult.Ok ||
                        engulfer.CanEngulfObject(mySpecies, entity) != EngulfCheckResult.Ok)
                    {
                        return;
                    }

                    float score = 0;
                    foreach (var pair in chunkStorage.Compounds.Compounds)
                    {
                        if (!storage.IsUseful(pair.Key))
                            continue;

                        float weight = weights.TryGetValue(pair.Key, out var w) ? w : 0.3f;

                        // Energy chunks (H2S, glucose) feed the cell for a long time: value them highly
                        bool energy = pair.Key == Compound.Hydrogensulfide || pair.Key == Compound.Glucose ||
                            (ironEater && pair.Key == Compound.Iron);
                        score += Math.Min(pair.Value, energy ? 200 : 50) * weight * (energy ? 3 : 1);
                    }

                    if (engulfable.AdditionalEngulfableCompounds != null)
                    {
                        foreach (var pair in engulfable.AdditionalEngulfableCompounds)
                        {
                            float weight = weights.TryGetValue(pair.Key, out var w) ? w : 0.3f;
                            score += Math.Min(pair.Value, 50) * weight;
                        }
                    }

                    score /= 1 + distance * 0.1f;
                    if (score > chunkScore)
                    {
                        chunkScore = score;
                        chunkPoint = chunkPosition.Position;
                    }
                });

            // Smaller cells of other species are digestible food too: their organelles turn into ammonia and
            // phosphates, exactly what reproduction needs
            stage.WorldSimulation.EntitySystem.Query(
                new QueryDescription().WithAll<WorldPosition, Engulfable, SpeciesMember>(),
                (Entity entity, ref WorldPosition preyPosition, ref Engulfable engulfable, ref SpeciesMember member) =>
                {
                    if (entity == player || member.ID == mySpecies)
                        return;

                    float distance = (preyPosition.Position - here).Length();
                    if (distance > 45 || engulfable.PhagocytosisStep != PhagocytosisPhase.None)
                        return;

                    if (organelles.CanDigestObject(ref engulfable) != DigestCheckResult.Ok ||
                        engulfer.CanEngulfObject(mySpecies, entity) != EngulfCheckResult.Ok)
                    {
                        return;
                    }

                    float score = PreyValue / (1 + distance * 0.1f);
                    if (score > chunkScore)
                    {
                        chunkScore = score;
                        chunkPoint = preyPosition.Position;
                    }
                });
        }

        if (chunkPoint != null && chunkScore > bestScore)
        {
            SwimTowards(ref control, here, chunkPoint.Value);
            if ((chunkPoint.Value - here).Length() < ChunkEngulfDistance)
            {
                if (control.State != MicrobeState.Engulf)
                    ++ChunksTargeted;

                StartEngulf(stage, ref control);
            }
            else
                StopEngulfIfOurs(stage);

            CurrentActivity = "going for a chunk";
            return;
        }

        StopEngulfIfOurs(stage);

        // Iron eaters break pieces off big iron chunks with siderophores when iron runs low and no small piece is
        // in reach. The small chunks that split off are then engulfed by the code above.
        // Siderophores are an experimental feature in Thrive 2.0: only use them when this game allows them
        // Big iron chunks also vent iron into the water around them, so iron eaters stay close to one
        bool siderophoresAllowed = stage.WorldSettings.ExperimentalFeatures;
        if (ironEater && player.Has<OrganelleContainer>() &&
            player.Get<OrganelleContainer>().IronBreakdownEfficiency >= 1)
        {
            float ironFill = storage.GetCompoundAmount(Compound.Iron) /
                Math.Max(0.01f, storage.GetCapacityForCompound(Compound.Iron));
            if (ironFill < 0.9f)
            {
                var bigIron = NearestBigIronChunk(stage, here, IronChunkRange);
                if (bigIron != null)
                {
                    float distance = (bigIron.Value - here).Length();
                    if (distance > SiderophoreDistance)
                    {
                        SwimTowards(ref control, here, bigIron.Value);
                        CurrentActivity = "swimming to a big iron chunk";
                    }
                    else
                    {
                        control.MovementDirection = Vector3.Zero;
                        control.LookAtPoint = bigIron.Value;
                        ref var organelleContainer = ref player.Get<OrganelleContainer>();
                        if (siderophoresAllowed && control.EmitSiderophore(ref organelleContainer, player))
                            ++SiderophoresFired;

                        CurrentActivity = siderophoresAllowed ?
                            "firing siderophores at a big iron chunk" :
                            "resting at a big iron chunk";
                    }

                    return;
                }
            }
        }

        if (bestPoint != null && bestScore > 0.001f)
        {
            SwimTowards(ref control, here, bestPoint.Value);
            CurrentActivity = "following a compound cloud";
            return;
        }

        // A phototroph with nothing worth chasing saves energy by drifting in the light
        if (IsPhototroph(player))
        {
            control.MovementDirection = Vector3.Zero;
            CurrentActivity = "basking (nothing wanted nearby)";
            return;
        }

        Wander(ref control, here, now);
        CurrentActivity = "searching (nothing wanted nearby)";
    }

    private void Hunt(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now)
    {
        int myHexes = Math.Max(1, HexCount(player));
        uint mySpecies = player.Get<SpeciesMember>().ID;

        Vector3? preyPoint = null;
        float preyDistance = float.MaxValue;
        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, SpeciesMember>(),
            (Entity entity, ref WorldPosition preyPosition, ref SpeciesMember member) =>
            {
                if (entity == player || member.ID == mySpecies || entity.Has<MicrobeColonyMember>())
                    return;

                if (entity.Has<Health>() && entity.Get<Health>().Dead)
                    return;

                if (HexCount(entity) * Constants.ENGULF_SIZE_RATIO_REQ > myHexes)
                    return;

                float distance = (preyPosition.Position - here).Length();
                if (distance < preyDistance && distance < 90)
                {
                    preyDistance = distance;
                    preyPoint = preyPosition.Position;
                }
            });

        if (preyPoint == null)
        {
            StopEngulfIfOurs(stage);
            Wander(ref control, here, now);
            CurrentActivity = "searching for prey";
            return;
        }

        SwimTowards(ref control, here, preyPoint.Value);
        if (preyDistance < 20)
            StartEngulf(stage, ref control);
        else
            StopEngulfIfOurs(stage);

        CurrentActivity = "chasing prey";
    }

    /// <summary>
    ///   Binding mode on, swim into the nearest free cell of my own species. The game does the binding on contact.
    /// </summary>
    private void BuildColony(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now)
    {
        int colonySize = player.Has<MicrobeColony>() ? player.Get<MicrobeColony>().ColonyMembers.Length : 1;
        if (colonySize != lastColonySize)
        {
            if (colonySize > lastColonySize)
                Log("colony", $"Colony grew to {colonySize} cells");

            lastColonySize = colonySize;
        }

        if (colonySize >= ColonyTarget)
        {
            SetBinding(stage, ref control, false);
            control.MovementDirection = Vector3.Zero;
            CurrentActivity = $"colony complete ({colonySize})";
            return;
        }

        uint mySpecies = player.Get<SpeciesMember>().ID;
        Vector3? matePoint = null;
        float mateDistance = float.MaxValue;
        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, SpeciesMember>(),
            (Entity entity, ref WorldPosition matePosition, ref SpeciesMember member) =>
            {
                if (entity == player || member.ID != mySpecies)
                    return;

                if (entity.Has<MicrobeColonyMember>() || entity.Has<MicrobeColony>() || entity.Has<AttachedToEntity>())
                    return;

                if (entity.Has<Health>() && entity.Get<Health>().Dead)
                    return;

                float distance = (matePosition.Position - here).Length();
                if (distance < mateDistance)
                {
                    mateDistance = distance;
                    matePoint = matePosition.Position;
                }
            });

        if (matePoint == null)
        {
            SetBinding(stage, ref control, false);
            Wander(ref control, here, now);
            CurrentActivity = $"searching for my own species (colony {colonySize}/{ColonyTarget})";
            return;
        }

        SwimTowards(ref control, here, matePoint.Value);
        SetBinding(stage, ref control, mateDistance < 25);
        CurrentActivity = $"approaching a relative {mateDistance:0} away (colony {colonySize}/{ColonyTarget})";
    }

    private void SetBinding(MicrobeStage stage, ref MicrobeControl control, bool on)
    {
        bool binding = control.State is MicrobeState.Binding;
        if (binding == on)
            return;

        // Only switch off a binding mode we switched on ourselves
        if (!on && !weBinding)
            return;

        stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput")?.ToggleBinding();
        weBinding = on;
    }

    private void Wander(ref MicrobeControl control, Vector3 here, double now)
    {
        if (now > wanderUntil)
        {
            float angle = (float)(random.NextDouble() * Mathf.Tau);
            wanderDirection = new Vector3(Mathf.Sin(angle), 0, -Mathf.Cos(angle));
            wanderUntil = now + 4 + random.NextDouble() * 4;
        }

        SwimTowards(ref control, here, here + wanderDirection * 30);
        CurrentActivity ??= "wandering";
    }

    private Vector3? FindThreat(MicrobeStage stage, Entity player, Vector3 here)
    {
        int myHexes = Math.Max(1, HexCount(player));
        uint mySpecies = player.Get<SpeciesMember>().ID;
        Vector3? closest = null;
        float closestDistance = ThreatDistance;

        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, SpeciesMember>(),
            (Entity entity, ref WorldPosition otherPosition, ref SpeciesMember member) =>
            {
                if (entity == player || member.ID == mySpecies)
                    return;

                if (entity.Has<MicrobeColonyMember>() && !entity.Has<MicrobeColony>())
                    return;

                float distance = (otherPosition.Position - here).Length();

                // Big enough to engulf me, or armed with a pilus and close / in engulf mode (whirlpool cilia pull
                // cells onto the pilus, which deals steady damage without ever engulfing)
                bool canEngulf = HexCount(entity) >= myHexes * Constants.ENGULF_SIZE_RATIO_REQ;
                if (!canEngulf && !(HasPilus(member) &&
                        (distance < ThreatDistance || InEngulfMode(entity))))
                {
                    return;
                }

                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    closest = otherPosition.Position;
                }
            });

        return closest;
    }

    private static bool HasPilus(SpeciesMember member)
    {
        try
        {
            return member.Species is MicrobeSpecies microbe &&
                microbe.Organelles.Any(o => o.Definition.HasPilusComponent);
        }
        catch
        {
            return false;
        }
    }

    private static bool InEngulfMode(Entity entity)
    {
        return entity.Has<MicrobeControl>() && entity.Get<MicrobeControl>().State == MicrobeState.Engulf;
    }

    private float H2SAt(CompoundCloudSystem clouds, Vector3 point)
    {
        cloudSample.Clear();
        clouds.GetAllAvailableAt(point, cloudSample, false);
        return cloudSample.TryGetValue(Compound.Hydrogensulfide, out var amount) ? amount : 0;
    }

    private bool NearHazard(Vector3 point)
    {
        foreach (var hazard in hazards)
        {
            if ((hazard - point).Length() < HazardCloudClearance)
                return true;
        }

        foreach (var (sourcePosition, radius) in radiationSources)
        {
            if ((sourcePosition - point).Length() < radius + RadiationMargin)
                return true;
        }

        return false;
    }

    private static string OtherCompounds(CompoundBag bag)
    {
        try
        {
            return string.Join(", ", bag.Compounds
                .Where(c => c.Value > 0.01f && c.Key != Compound.ATP && c.Key != Compound.Glucose)
                .Select(c => $"{c.Key} {c.Value:0.##}"));
        }
        catch (Exception e)
        {
            return "n/a: " + e.GetType().Name;
        }
    }

    private static string DamageSources(Entity player)
    {
        var recent = player.Get<Health>().RecentDamageReceived;
        if (recent == null || recent.Count < 1)
            return "unknown";

        return string.Join(", ", recent.GroupBy(d => d.DamageSource)
            .Select(g => $"{g.Key} {g.Sum(d => d.Amount):0.#}"));
    }

    private static bool IsPhototroph(Entity player)
    {
        if (!player.Has<OrganelleContainer>())
            return false;

        var organelles = player.Get<OrganelleContainer>().Organelles;
        return organelles != null && organelles.Count(o =>
            o.Definition.InternalName is "chromatophore" or "chloroplast") >= 3;
    }

    private static bool IsIronEater(Entity player)
    {
        if (!player.Has<OrganelleContainer>())
            return false;

        var organelles = player.Get<OrganelleContainer>().Organelles;
        return organelles != null && organelles.Any(o =>
            o.Definition.InternalName is "rusticyanin" or "ferroplast");
    }

    private Vector3? NearestBigIronChunk(MicrobeStage stage, Vector3 here, float range)
    {
        Vector3? best = null;
        float bestDistance = range;
        stage.WorldSimulation.EntitySystem.Query(
            new QueryDescription().WithAll<WorldPosition, SiderophoreTarget, CompoundStorage>(),
            (Entity entity, ref WorldPosition position, ref CompoundStorage chunkStorage) =>
            {
                if (chunkStorage.Compounds.GetCompoundAmount(Compound.Iron) < 50 || NearHazard(position.Position))
                    return;

                float distance = (position.Position - here).Length();
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = position.Position;
                }
            });

        return best;
    }

    private static bool HasHydrogenSulfideProtection(Entity player)
    {
        if (!player.Has<OrganelleContainer>())
            return false;

        var organelles = player.Get<OrganelleContainer>().Organelles;
        return organelles != null && organelles.Any(o =>
            o.Definition.InternalName is "chemoSynthesizingProteins" or "chemoplast");
    }

    private static string NearestOtherCell(MicrobeStage stage, Entity player, Vector3 here)
    {
        uint mySpecies = player.Get<SpeciesMember>().ID;
        string result = "none within 60";
        float best = 60;
        stage.WorldSimulation.EntitySystem.Query(new QueryDescription().WithAll<WorldPosition, SpeciesMember>(),
            (Entity entity, ref WorldPosition position, ref SpeciesMember member) =>
            {
                if (entity == player || member.ID == mySpecies)
                    return;

                float distance = (position.Position - here).Length();
                if (distance < best)
                {
                    best = distance;
                    result = $"{member.Species.FormattedName} at {distance:0} ({HexCount(entity)} hexes)";
                }
            });

        return result;
    }

    private void SwimTowards(ref MicrobeControl control, Vector3 here, Vector3 target)
    {
        target.Y = here.Y;
        control.LookAtPoint = target;
        control.MovementDirection = Forward;
    }

    private void StartEngulf(MicrobeStage stage, ref MicrobeControl control)
    {
        if (control.State == MicrobeState.Engulf)
            return;

        stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput")?.ToggleEngulf();
        weEngulfing = true;
    }

    private void StopEngulfIfOurs(MicrobeStage? stage)
    {
        if (!weEngulfing || stage == null || !stage.HasAlivePlayer)
            return;

        if (stage.Player.Get<MicrobeControl>().State == MicrobeState.Engulf)
            stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput")?.ToggleEngulf();

        weEngulfing = false;
    }

    private void SetMode(string mode)
    {
        if (Mode != mode)
            Log("goal", $"Goal set to {mode}");

        Mode = mode;
        CurrentActivity = null;
    }

    /// <summary>
    ///   While Claude is in control the keyboard is ignored, so player input can't fight the autopilot
    /// </summary>
    private void ApplyInputState(MicrobeStage? stage)
    {
        if (!InControl || stage == null)
            return;

        var input = stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput");
        if (input == null || input == disabledInput || !input.IsInsideTree())
            return;

        InputManager.UnregisterReceiver(input);
        disabledInput = input;
    }

    private void Log(string type, string message)
    {
        events.Add(new { time = DateTime.Now.ToString("HH:mm:ss"), type, message });
        if (events.Count > MaxEvents)
            events.RemoveAt(0);

        GD.Print("[ClaudeBridge] ", type, ": ", message);
    }
}
