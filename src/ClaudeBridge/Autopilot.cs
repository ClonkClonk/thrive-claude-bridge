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
    private const float HunterThreatDistance = 30;
    private const float HunterPilusDistance = 18;
    private const float HunterCalmDistance = 14;

    // Cells that cannot be swallowed only give scraps, so they are not worth a long swim
    private const float AttackDistance = 25;

    /// <summary>
    ///   How far a hunter with an almost empty tank still goes for prey
    /// </summary>
    private const float LowFuelHuntRange = 130;

    // A cell with killing toxin shoots from here instead of ramming its prey
    private const float ShootingDistance = 20;

    // What one full shot of killing toxin does before the resistance of the membrane
    private const float ToxinShotDamage = 38;
    private const float LootRadius = 35;
    private const double LootSeconds = 8;
    private const float ToxinRange = 45;
    private const float SlowingToxinRange = 30;
    private const float ToxinSpeed = 25;
    private const double HuntGiveUpSeconds = 15;
    private const float FuelCloudRange = 45;
    
    // The cell only absorbs 0.0000125 of the cloud density per grid cell, so thinner clouds than this give back less
    // glucose than swimming through them costs
    private const float FuelCloudMinimum = 200;
    private const double FuelScanInterval = 0.4;
    private const double IgnorePreySeconds = 40;
    private const float ChunkEngulfDistance = 14;
    private const float HazardScanDistance = 60;
    private const float RadiationMargin = 8;
    private const float HazardFleeDistance = 16;

    // Even a slow cell covers more than this in the time, unless something is in the way
    private const float StuckDistance = 3;
    private const double StuckCheckSeconds = 1.5;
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
    private Vector3? fuelTarget;
    private double nextFuelScan;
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

    private double steerTime;
    private double lastSwimTime = -100;
    private double stuckCheckTime;
    private Vector3 stuckCheckPosition;
    private double detourStart;
    private double detourUntil = -100;
    private int detourSide = 1;
    private int detourAttempts;
    private Vector3 detourDirection;
    private bool fuelGatheringBeforeEditor;
    private float healthAtLastCheck = float.MaxValue;
    private int lastColonySize = 1;
    private double lastSampleTime = double.MinValue;
    private readonly List<(double Time, float Progress)> reproductionSamples = new();
    private float lastHealth;
    private float lastAtp;

    private readonly Dictionary<Entity, double> ignoredPrey = new();
    private Entity huntTarget;
    private bool hasHuntTarget;
    private double huntStarted;
    private double huntPatience;
    private Entity shotTarget;
    private bool hasShotTarget;
    private Vector3 shotTargetPosition;
    private Vector3 lootPosition;
    private double lootUntil;
    private bool huntFallback;
    private int lastEngulfedCount;
    private double lastEjectTime = -100;
    private bool digestingToxins;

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
    /// <summary>How often the cell had to swim around an obstacle</summary>
    public int DetourCount { get; private set; }

    public bool AutoEnterEditor { get; set; } = true;

    /// <summary>
    ///   Colony size the "colony" goal aims for (5 is what the game needs for multicellularity)
    /// </summary>
    public int ColonyTarget { get; set; } = 5;

    public bool PauseOnDeath { get; set; } = true;

    /// <summary>
    ///   In hunt mode clouds are only an emergency ration: below this glucose fill the cell gathers instead.
    ///   0 means strictly prey only.
    /// </summary>
    public float HuntCloudsBelow { get; set; } = 0.2f;

    /// <summary>
    ///   How far a hunter looks for cells it can swallow. Cells exist up to about 350 away.
    /// </summary>
    public float HuntRange { get; set; } = 250;

    /// <summary>
    ///   How far a hunter with killing toxin goes for cells that it cannot swallow whole
    /// </summary>
    public float ShootRange { get; set; } = 90;

    public int PreyKilled { get; private set; }

    /// <summary>
    ///   Why the cells around me are or are not prey, counted in the last hunting step
    /// </summary>
    public string PreyInView { get; private set; } = string.Empty;

    /// <summary>
    ///   Cells of other species swallowed since the mod started (for the journal)
    /// </summary>
    public int PreySwallowed { get; private set; }

    /// <summary>
    ///   Toxin shots fired since the mod started (for the journal)
    /// </summary>
    public int ToxinsFired { get; private set; }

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
            preySwallowed = PreySwallowed,
            preyKilled = PreyKilled,
            preyInView = PreyInView,
            toxinsFired = ToxinsFired,
            restCount = RestCount,
            detours = DetourCount,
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
                huntCloudsBelow = HuntCloudsBelow,
                huntRange = HuntRange,
                shootRange = ShootRange,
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
            bool waitedTooLong = now - editorReadySince > (Mode == "hunt" ? 40 : 120);

            // A hunter in poor waters starved while waiting to refuel, so it leaves as soon as that costs health
            if (Mode == "hunt" && player.Has<Health>() &&
                player.Get<Health>().CurrentHealth < player.Get<Health>().MaxHealth * 0.8f && glucoseFillNow < 0.05f)
            {
                waitedTooLong = true;
            }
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
        control.Sprinting = false;
        steerTime = now;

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

        digestingToxins = HandleToxicMeals(stage, player, now);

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
            // A starving cell must reach its food: then only dense clouds count, not trickle uptake
            var fuelNeeded = IsIronEater(player) ? Compound.Iron : Compound.Glucose;
            bool fuelEmpty = bag.GetCompoundAmount(fuelNeeded) <
                0.25f * Math.Max(0.01f, bag.GetCapacityForCompound(fuelNeeded));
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

    private void Gather(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now,
        bool useClouds = true, bool drift = false)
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
                if (useClouds && score > bestScore)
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

        // Swimming doubles the energy use: a hunter that is low on fuel waits for prey to come close
        if (drift)
        {
            control.MovementDirection = Vector3.Zero;
            CurrentActivity = "lurking (saving fuel)";
            return;
        }

        Wander(ref control, here, now);
        CurrentActivity = "searching (nothing wanted nearby)";
    }

    /// <summary>
    ///   Predator mode: live prey first (swallow it, or kill it with pilus and toxins), then the remains of dead
    ///   cells. Clouds are only used when glucose runs low, see <see cref="HuntCloudsBelow"/>.
    /// </summary>
    private void Hunt(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now)
    {
        var storage = player.Get<CompoundStorage>().Compounds;
        float glucoseFill = storage.GetCompoundAmount(Compound.Glucose) /
            Math.Max(0.01f, storage.GetCapacityForCompound(Compound.Glucose));

        // Hysteresis, so the cell does not switch between clouds and prey every frame
        if (glucoseFill < HuntCloudsBelow)
            huntFallback = true;
        else if (glucoseFill > Math.Min(0.9f, HuntCloudsBelow + 0.35f))
            huntFallback = false;

        foreach (var expired in ignoredPrey.Where(p => p.Value < now).Select(p => p.Key).ToList())
            ignoredPrey.Remove(expired);

        ref var organelles = ref player.Get<OrganelleContainer>();
        ref var engulfer = ref player.Get<Engulfer>();
        CountSwallowedPrey(ref engulfer);

        uint mySpecies = player.Get<SpeciesMember>().ID;
        bool canEngulfAtAll = player.Get<CellProperties>().MembraneType.CanEngulf;
        bool hasPilus = HasPilus(player.Get<SpeciesMember>());
        bool hasToxin = organelles.AgentVacuoleCount > 0;
        float toxin = storage.GetCompoundAmount(Compound.Oxytoxy);
        bool killingToxin = hasToxin && !HasSlowingToxin(player.Get<SpeciesMember>());

        if (EatLoot(stage, player, ref control, here, now))
            return;

        // ref locals cannot be captured by the query below
        var myOrganelles = organelles;
        var myEngulfer = engulfer;

        // One toxic meal at a time, and only when healthy
        bool noToxicPrey = digestingToxins || (player.Has<Health>() &&
            player.Get<Health>().CurrentHealth < player.Get<Health>().MaxHealth * 0.5f);

        // Prey is the only real fuel of a hunter, so it is worth the full distance even with a half empty tank. Only
        // the last reserve calls for shorter chases. Fights with cells that cannot be swallowed only pay off with
        // plenty of fuel and health
        float range = glucoseFill > 0.1f ? HuntRange : LowFuelHuntRange;
        bool fitToFight = glucoseFill > 0.5f && (!player.Has<Health>() ||
            player.Get<Health>().CurrentHealth > player.Get<Health>().MaxHealth * 0.7f);

        int preyTooFar = 0;
        int preyNearHazard = 0;
        int preyToxic = 0;
        int preyIndigestible = 0;
        int preyTooBig = 0;
        int preyGood = 0;

        bool healthyEnoughToShoot = !player.Has<Health>() ||
            player.Get<Health>().CurrentHealth > player.Get<Health>().MaxHealth * 0.4f;

        bool found = false;
        Entity best = default;
        Vector3 bestPosition = default;
        bool bestSwallowable = false;
        float bestScore = 0;

        stage.WorldSimulation.EntitySystem.Query(
            new QueryDescription().WithAll<WorldPosition, Engulfable, SpeciesMember>(),
            (Entity entity, ref WorldPosition preyPosition, ref Engulfable engulfable, ref SpeciesMember member) =>
            {
                if (entity == player || member.ID == mySpecies || ignoredPrey.ContainsKey(entity))
                    return;

                if (engulfable.PhagocytosisStep != PhagocytosisPhase.None ||
                    (entity.Has<Health>() && entity.Get<Health>().Dead))
                {
                    return;
                }

                float distance = (preyPosition.Position - here).Length();
                if (distance > range)
                {
                    ++preyTooFar;
                    return;
                }

                if (NearHazard(preyPosition.Position))
                {
                    ++preyNearHazard;
                    return;
                }

                bool swallowable = false;
                if (noToxicPrey && IsToxic(member))
                {
                    ++preyToxic;
                }
                else if (myOrganelles.CanDigestObject(ref engulfable) != DigestCheckResult.Ok)
                {
                    ++preyIndigestible;
                }
                else if (myEngulfer.CanEngulfObject(mySpecies, entity) != EngulfCheckResult.Ok)
                {
                    ++preyTooBig;
                }
                else
                {
                    swallowable = canEngulfAtAll;
                    ++preyGood;
                }

                // Weapons also work on cells that are too big to swallow, but not on ones that would swallow me
                // Killing toxin works from a safe distance: it only needs enough of it for a kill
                bool killable;
                if (killingToxin)
                {
                    bool engaged = hasHuntTarget && entity == huntTarget;
                    killable = healthyEnoughToShoot && distance < ShootRange && toxin > (engaged ? 0.2f : 1.5f) &&
                        !CanSwallow(entity, player);
                }
                else
                {
                    killable = fitToFight && distance < AttackDistance && hasPilus && !CanSwallow(entity, player);
                }

                if (!swallowable && !killable)
                    return;

                float size = Math.Min(engulfable.AdjustedEngulfSize, 20);
                float worth = swallowable ? 2 : 1;
                if (!swallowable && killingToxin)
                    worth = 1.6f / ShotsToKill(entity) * (IsToxic(member) ? 0.6f : 1);

                // From a distance a pilus is no danger
                float danger = HasPilus(member) && (swallowable || !killingToxin) ? 0.4f : 1;
                float score = worth * danger * (1 + size * 0.15f) / (1 + distance * 0.06f);

                // Stay with a prey once chosen instead of zigzagging between two
                if (hasHuntTarget && entity == huntTarget)
                    score *= 1.6f;

                if (score > bestScore)
                {
                    found = true;
                    bestScore = score;
                    best = entity;
                    bestPosition = preyPosition.Position;
                    bestSwallowable = swallowable;
                }
            });

        PreyInView = $"good {preyGood}, too big {preyTooBig}, indigestible {preyIndigestible}, toxic {preyToxic}, " +
            $"near hazard {preyNearHazard}, too far {preyTooFar}";

        // When hungry, only prey that is practically in reach is worth more than food that cannot run away
        bool closeEnough = found &&
            (bestPosition - here).Length() < (bestSwallowable ? 20 : killingToxin ? ShootingDistance * 1.5f : 0);
        if (!found || (huntFallback && !closeEnough))
        {
            hasHuntTarget = false;

            if (huntFallback)
            {
                UpdateFuelTarget(stage.WorldSimulation.CloudSystem, player, here, now);
                if (fuelTarget != null)
                {
                    StopEngulfIfOurs(stage);
                    SwimTowards(ref control, here, fuelTarget.Value);
                    CurrentActivity = $"refuelling at a glucose cloud {(fuelTarget.Value - here).Length():0} away";
                    return;
                }
            }

            if (found)
            {
                // No cloud in reach after all, so the prey is the best bet
                huntFallback = false;
            }
        }

        if (!found)
        {
            ForageRemains(stage, player, ref control, here, now, glucoseFill);
            return;
        }

        if (!hasHuntTarget || best != huntTarget)
        {
            hasHuntTarget = true;
            huntTarget = best;
            huntStarted = now;
            huntPatience = HuntGiveUpSeconds + (bestPosition - here).Length() / 12;
        }
        else if (now - huntStarted > huntPatience)
        {
            // Too fast for me: leave it alone for a while instead of burning all ATP behind it
            ignoredPrey[best] = now + IgnorePreySeconds;
            hasHuntTarget = false;
            StopEngulfIfOurs(stage);
            return;
        }

        float preyDistance = (bestPosition - here).Length();

        // Aim ahead of the prey
        var velocity = best.Has<Physics>() ? best.Get<Physics>().Velocity : Vector3.Zero;
        velocity.Y = 0;
        var aim = bestPosition + velocity * Math.Min(preyDistance / ToxinSpeed, 1.5f);
        if (killingToxin && !bestSwallowable && preyDistance < ShootingDistance)
        {
            control.MovementDirection = Vector3.Zero;
            control.LookAtPoint = aim;
        }
        else
        {
            SwimTowards(ref control, here, aim);
        }

        float atpFill = storage.GetCompoundAmount(Compound.ATP) /
            Math.Max(0.01f, storage.GetCapacityForCompound(Compound.ATP));
        control.Sprinting = preyDistance is > 5 and < 18 && atpFill > 0.6f && glucoseFill > 0.25f &&
            !control.OutOfSprint;

        // Swallowable prey is worth more alive, so toxins are for the ones that are too big or keep escaping
        // The slowing toxin does no damage: it is fired first at anything that is about to be chased, and again only once
        // the prey is up to speed again
        bool slowing = hasToxin && HasSlowingToxin(player.Get<SpeciesMember>());
        bool preySlowed = best.Has<MicrobeTemporaryEffects>() &&
            best.Get<MicrobeTemporaryEffects>().SpeedDebuffDuration > 0.5f;
        bool wantToxin = slowing ?
            !preySlowed && toxin > 0.4f && preyDistance is > 6 and < SlowingToxinRange :
            !bestSwallowable || now - huntStarted > 8;
        if (hasToxin && wantToxin && toxin > 0.2f && preyDistance < ToxinRange && FacingTarget(player, here, aim) &&
            control.EmitToxin(ref organelles, storage, player))
        {
            ++ToxinsFired;
            if (killingToxin)
            {
                hasShotTarget = true;
                shotTarget = best;
            }
        }

        if (hasShotTarget && shotTarget == best)
            shotTargetPosition = bestPosition;

        // Engulf mode slows the cell to 59 % and costs ATP, so it is only switched on for the final metres
        // (measured in game: switching it on 13 units away let prey escape at 10 units again and again)
        float reach = 1.5f + 1.2f * MathF.Sqrt(HexCount(player)) + 1.2f * MathF.Sqrt(HexCount(best));
        if (bestSwallowable && preyDistance < reach)
            StartEngulf(stage, ref control);
        else if (preyDistance > reach * 1.3f || !bestSwallowable)
            StopEngulfIfOurs(stage);

        CurrentActivity = $"{(bestSwallowable ? "chasing" : "attacking")} " +
            $"{best.Get<SpeciesMember>().Species.FormattedName} at {preyDistance:0}";
    }

    /// <summary>
    ///   Shots of killing toxin that this cell can take, at least one
    /// </summary>
    private static float ShotsToKill(Entity entity)
    {
        if (!entity.Has<Health>())
            return 1;

        float toughness = entity.Get<Health>().CurrentHealth;
        if (entity.Has<CellProperties>())
            toughness *= entity.Get<CellProperties>().MembraneType.ToxinResistance;

        return Math.Max(1, MathF.Ceiling(toughness / ToxinShotDamage));
    }

    /// <summary>
    ///   Notices when a cell that I shot has died and swallows its pieces before the next hunt starts. Returns true
    ///   while there is something to do here.
    /// </summary>
    private bool EatLoot(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now)
    {
        if (hasShotTarget && (!shotTarget.IsAlive() ||
                (shotTarget.Has<Health>() && shotTarget.Get<Health>().Dead)))
        {
            hasShotTarget = false;

            // Further away it was not my shot but the game removing a distant cell
            if ((shotTargetPosition - here).Length() < ToxinRange * 1.5f)
            {
                ++PreyKilled;
                Log("prey", $"Killed a cell with toxin (total {PreyKilled})");
                lootPosition = shotTargetPosition;
                lootUntil = now + LootSeconds;
            }
        }

        if (now > lootUntil)
            return false;

        ref var engulfer = ref player.Get<Engulfer>();
        ref var organelles = ref player.Get<OrganelleContainer>();
        var myEngulfer = engulfer;
        var myOrganelles = organelles;
        uint mySpecies = player.Get<SpeciesMember>().ID;
        var center = lootPosition;

        Vector3? nearest = null;
        float nearestDistance = float.MaxValue;
        stage.WorldSimulation.EntitySystem.Query(
            new QueryDescription().WithAll<WorldPosition, Engulfable, CompoundStorage>()
                .WithNone<SpeciesMember, DamageOnTouch>(),
            (Entity entity, ref WorldPosition position, ref Engulfable engulfable, ref CompoundStorage _) =>
            {
                float distance = (position.Position - here).Length();
                if (distance > nearestDistance || (position.Position - center).Length() > LootRadius ||
                    engulfable.PhagocytosisStep != PhagocytosisPhase.None || NearHazard(position.Position))
                {
                    return;
                }

                if (myOrganelles.CanDigestObject(ref engulfable) != DigestCheckResult.Ok ||
                    myEngulfer.CanEngulfObject(mySpecies, entity) != EngulfCheckResult.Ok)
                {
                    return;
                }

                nearest = position.Position;
                nearestDistance = distance;
            });

        if (nearest == null)
        {
            // The pieces take a moment to appear
            if (now > lootUntil - LootSeconds + 2.5)
            {
                lootUntil = 0;
                StopEngulfIfOurs(stage);
                return false;
            }

            SwimTowards(ref control, here, lootPosition);
            CurrentActivity = "swimming to my kill";
            return true;
        }

        SwimTowards(ref control, here, nearest.Value);
        if (nearestDistance < ChunkEngulfDistance)
        {
            StartEngulf(stage, ref control);
        }
        else
        {
            StopEngulfIfOurs(stage);
        }

        CurrentActivity = $"eating my kill, next piece at {nearestDistance:0}";
        return true;
    }

    /// <summary>
    ///   No prey worth chasing: eat what dead cells left behind. Clouds only count in an emergency.
    /// </summary>
    private void ForageRemains(MicrobeStage stage, Entity player, ref MicrobeControl control, Vector3 here, double now,
        float glucoseFill)
    {
        WantedCompounds.Clear();
        WantedCompounds.UnionWith([Compound.Glucose, Compound.Ammonia, Compound.Phosphates]);

        // Swimming after ammonia and phosphates starved low hunters. They keep looking for prey while there is fuel
        // for it and only wait on the last reserve
        Gather(stage, player, ref control, here, now, glucoseFill > 0.5f, glucoseFill is < 0.12f and > 0.01f);
        CurrentActivity = $"no prey in range, {CurrentActivity}";
    }

    /// <summary>
    ///   Finds the glucose cloud that is most worth swimming to and sticks to it until it is used up. The coarse ring
    ///   sampling in <see cref="Gather"/> moves along with the cell, which made hungry hunters zigzag past clouds.
    /// </summary>
    private void UpdateFuelTarget(CompoundCloudSystem clouds, Entity player, Vector3 here, double now)
    {
        if (now < nextFuelScan)
            return;

        nextFuelScan = now + FuelScanInterval;
        bool avoidH2S = !HasHydrogenSulfideProtection(player);

        float bestScore = 0;
        if (fuelTarget != null)
        {
            bestScore = 1.3f * FuelScore(clouds, fuelTarget.Value, here, avoidH2S);
            if (bestScore <= 0)
                fuelTarget = null;
        }

        const float step = 5;
        int steps = (int)(FuelCloudRange / step);
        for (int x = -steps; x <= steps; ++x)
        {
            for (int z = -steps; z <= steps; ++z)
            {
                if (x * x + z * z > steps * steps)
                    continue;

                var point = here + new Vector3(x * step, 0, z * step);
                float score = FuelScore(clouds, point, here, avoidH2S);
                if (score > bestScore)
                {
                    bestScore = score;
                    fuelTarget = point;
                }
            }
        }
    }

    private float FuelScore(CompoundCloudSystem clouds, Vector3 point, Vector3 here, bool avoidH2S)
    {
        cloudSample.Clear();
        clouds.GetAllAvailableAt(point, cloudSample, true);
        if (!cloudSample.TryGetValue(Compound.Glucose, out var amount) || amount < FuelCloudMinimum)
            return 0;

        if (avoidH2S && cloudSample.TryGetValue(Compound.Hydrogensulfide, out var poison) && poison > H2SAvoidDensity)
            return 0;

        // A trip has to bring in clearly more than the swim costs
        float distance = (point - here).Length();
        if (amount < FuelCloudMinimum + distance * 3)
            return 0;

        return NearHazard(point) ? 0 : Math.Min(amount, 4000) / (15 + distance);
    }

    private void CountSwallowedPrey(ref Engulfer engulfer)
    {
        int count = 0;
        if (engulfer.EngulfedObjects != null)
        {
            foreach (var entity in engulfer.EngulfedObjects)
            {
                if (entity.IsAlive() && entity.Has<SpeciesMember>())
                    ++count;
            }
        }

        if (count > lastEngulfedCount)
        {
            PreySwallowed += count - lastEngulfedCount;
            Log("prey", $"Swallowed a cell (total {PreySwallowed})");
            hasHuntTarget = false;
        }

        lastEngulfedCount = count;
    }

    private static bool FacingTarget(Entity player, Vector3 here, Vector3 target)
    {
        var direction = target - here;
        direction.Y = 0;
        if (direction.LengthSquared() < 0.01f)
            return true;

        var facing = player.Get<WorldPosition>().Rotation * Forward;
        return facing.Dot(direction.Normalized()) > 0.985f;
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
            // Hunters keep a straight course, turning on the spot only searches the same water again
            wanderUntil = now + (Mode == "hunt" ? 15 : 4) + random.NextDouble() * 4;
        }

        SwimTowards(ref control, here, here + wanderDirection * 30);
        CurrentActivity ??= "wandering";
    }

    private Vector3? FindThreat(MicrobeStage stage, Entity player, Vector3 here)
    {
        uint mySpecies = player.Get<SpeciesMember>().ID;
        Vector3? closest = null;

        // A hunter that keeps running from everything never eats: it only yields to cells that can swallow it, at a
        // shorter distance, and to pili once it is wounded
        bool hunting = Mode == "hunt";
        float closestDistance = hunting ? HunterThreatDistance : ThreatDistance;
        bool hunterHoldsGround = hunting && (!player.Has<Health>() ||
            player.Get<Health>().CurrentHealth > player.Get<Health>().MaxHealth * 0.6f);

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
                bool canEngulf = CanSwallow(entity, player);
                bool pilusThreat = HasPilus(member) && (distance < ThreatDistance || InEngulfMode(entity));

                // One stab takes more than half the health of a small cell. A healthy hunter still goes for armed
                // cells it can swallow, and only keeps its distance from the ones it cannot
                if (pilusThreat && hunterHoldsGround)
                    pilusThreat = distance < HunterPilusDistance && !CanSwallow(player, entity);

                // Most big cells just drift past. Running from all of them emptied the tank of a hunter without prey,
                // so it only yields early to one that is coming for it
                if (hunting && canEngulf && !pilusThreat && distance > HunterCalmDistance &&
                    !InEngulfMode(entity) && !IsApproaching(entity, here - otherPosition.Position))
                {
                    return;
                }

                if (!canEngulf && !pilusThreat)
                    return;

                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    closest = otherPosition.Position;
                }
            });

        return closest;
    }

    /// <summary>
    ///   Whether one cell could engulf the other, by the sizes the game itself compares (nuclei count double)
    /// </summary>
    private static bool CanSwallow(Entity eater, Entity target)
    {
        if (eater.Has<CellProperties>() && !eater.Get<CellProperties>().MembraneType.CanEngulf)
            return false;

        if (!eater.Has<Engulfer>() || !target.Has<Engulfable>())
            return HexCount(eater) >= HexCount(target) * Constants.ENGULF_SIZE_RATIO_REQ;

        return eater.Get<Engulfer>().EngulfingSize >=
            target.Get<Engulfable>().AdjustedEngulfSize * Constants.ENGULF_SIZE_RATIO_REQ;
    }

    /// <summary>
    ///   Whether the toxin of this species is macrolide, which slows cells down instead of hurting them
    /// </summary>
    private static bool HasSlowingToxin(SpeciesMember member)
    {
        return member.Species is MicrobeSpecies microbe && microbe.Organelles.Any(o =>
            o.Definition.HasAgentVacuoleComponent && o.Upgrades?.UnlockedFeatures.Contains("macrolide") == true);
    }

    private static bool IsApproaching(Entity entity, Vector3 towardsMe)
    {
        if (!entity.Has<Physics>())
            return true;

        var velocity = entity.Get<Physics>().Velocity;
        velocity.Y = 0;
        towardsMe.Y = 0;
        return velocity.Length() > 3 && velocity.Normalized().Dot(towardsMe.Normalized()) > 0.85f;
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

    /// <summary>
    ///   Cells with toxin organelles keep poisoning the predator that digests them
    /// </summary>
    private static bool IsToxic(SpeciesMember member)
    {
        return member.Species is MicrobeSpecies microbe &&
            microbe.Organelles.Any(o => o.Definition.HasAgentVacuoleComponent);
    }

    /// <summary>
    ///   Spits out swallowed cells when their toxins are about to kill me. Returns true while there is no room for
    ///   another toxic meal.
    /// </summary>
    private bool HandleToxicMeals(MicrobeStage stage, Entity player, double now)
    {
        var engulfed = player.Get<Engulfer>().EngulfedObjects;
        if (engulfed == null)
            return false;

        int toxicMeals = 0;
        foreach (var entity in engulfed)
        {
            if (entity.IsAlive() && entity.Has<SpeciesMember>() && IsToxic(entity.Get<SpeciesMember>()))
                ++toxicMeals;
        }

        if (toxicMeals < 1 || !player.Has<Health>())
            return false;

        var health = player.Get<Health>();
        if (health.CurrentHealth < health.MaxHealth * 0.35f && now - lastEjectTime > 3)
        {
            lastEjectTime = now;
            stage.GetNodeOrNull<PlayerMicrobeInput>("PlayerMicrobeInput")?.EjectAllEngulfed();
            Log("eject", $"Spat out toxic prey at {health.CurrentHealth:0} health");
        }

        return true;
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
        control.LookAtPoint = AvoidObstacle(here, target);
        control.MovementDirection = Forward;
    }

    /// <summary>
    ///   Rocks are not sensed, but a cell that swims without getting anywhere is pushing against one. It then swims
    ///   around: first sideways and slightly back, then diagonally past it, wider with each failed attempt.
    /// </summary>
    private Vector3 AvoidObstacle(Vector3 here, Vector3 target)
    {
        double now = steerTime;
        var direction = target - here;
        float distance = direction.Length();
        if (distance < 0.01f)
            return target;

        // Resting or a pause in between makes the last position meaningless
        if (now - lastSwimTime > 0.5)
        {
            stuckCheckTime = now;
            stuckCheckPosition = here;
        }

        lastSwimTime = now;

        if (now >= detourUntil)
        {
            if (now - stuckCheckTime >= StuckCheckSeconds)
            {
                // Right at the target (prey, cloud) standing still is normal
                bool stuck = (here - stuckCheckPosition).Length() < StuckDistance && distance > 6 &&
                    !weEngulfing;
                stuckCheckTime = now;
                stuckCheckPosition = here;

                if (stuck)
                {
                    if (now - detourUntil > 8)
                    {
                        detourAttempts = 0;
                        detourSide = random.Next(2) == 0 ? 1 : -1;
                    }
                    else if (++detourAttempts % 2 == 0)
                    {
                        detourSide = -detourSide;
                    }

                    detourStart = now;
                    detourUntil = now + 2.5 + Math.Min(detourAttempts, 4);
                    detourDirection = direction / distance;
                    ++DetourCount;
                    Log("stuck", $"No headway, swimming around an obstacle (attempt {detourAttempts + 1})");
                }
            }
        }

        if (now >= detourUntil)
            return target;

        // The side is kept relative to the direction in which the cell got stuck
        bool backingOff = now - detourStart < (detourUntil - detourStart) * 0.45;
        float angle = detourSide * (backingOff ? 1.95f : 1.0f);
        stuckCheckTime = now;
        stuckCheckPosition = here;
        return here + detourDirection.Rotated(Vector3.Up, angle) * 30;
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
