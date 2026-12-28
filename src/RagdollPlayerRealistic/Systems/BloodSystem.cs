using System;
using Il2CppSLZ.Marrow;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace RagdollPlayerRealistic;

/// <summary>
/// Ultra-optimized photorealistic blood engine tuned for Meta Quest standalone:
/// - Pooled Quad decal ring buffer (72 max, lazy-allocated) using 4 embedded 256x256 real blood PNGs
/// - Stretched liquid droplet jets (ParticleSystemRenderMode.Stretch) instead of fuzzy spheres
/// - Zone-specific trauma:
///     * Arms: high-pressure brachial arterial spurting for ~9.5s as the arm moves
///     * Guts/Pelvis: massive visceral cone spray, mixed arterial/venous mist, heavy pouring drips
///     * Chest/Head: arterial blast, pulsing spurt, aerosol mist, explosive exit splatter fans
///     * Legs: femoral spurt + heavy venous droplets trailing limping footsteps
/// - Multi-quad layered splatter clusters (1 raycast stamps 3-5 quads in the same draw call)
/// - Crawling gravity wall drip runs + wet-to-dried oxidation over 48s
/// </summary>
public static class BloodSystem
{
    private struct ActiveWound
    {
        public bool Active;
        public HitZone Zone;
        public Transform Anchor;
        public Vector3 LocalOffset;
        public Vector3 LocalNormal;
        public float TimeRemaining;
        public float SpurtEndTime;
        public float SpurtDuration;
        public float PulseIntervalMin;
        public float PulseIntervalMax;
        public float SpurtSpeedMin;
        public float SpurtSpeedMax;
        public float SpurtConeDeg;
        public float NextPulseTime;
        public float NextDripTime;
        public float Severity;
        public float Oxygenation;
        public bool IsArterial;
        public bool IsExitWound;
    }

    private struct WallRun
    {
        public bool Active;
        public Vector3 Top;
        public Vector3 DownTangent;
        public Vector3 Normal;
        public float Length;
        public float MaxLength;
        public float Speed0;
        public float HalfWidth;
        public int SlotIndex;
        public int SlotVersion;
    }

    private static GameObject _root;
    private static ParticleSystem _particleSystem;
    private static BloodDecalBatch _decalBatch;
    private static ActiveWound[] _wounds = Array.Empty<ActiveWound>();
    private static WallRun[] _runs = Array.Empty<WallRun>();

    private static int _woundCursor;
    private static int _runCursor;

    private const int AtlasSize = ProceduralBloodAssets.AtlasSize;
    private const int MaxDecals = 128;
    private const int MaxWounds = 24;
    private const int MaxRuns = 16;
    private const int MaxParticles = 280;
    private const int SprayScale = 1;
    private const int DefaultRaycastLayers = ~(1 << 2);
    private static int _worldRaycastMask = DefaultRaycastLayers;

    private static bool _isInitialized;
    private static bool _warmUpPending;
    private static float _warmUpDelay;
    private static bool _emitDisabled;
    private static Transform _cachedPlayerRoot;
    private static int _raycastsThisFrame;
    private const int MaxRaycastsPerFrame = 4;
    private static float _nextDragTrailTime;
    private static float _nextMatHealthCheck;
    private static float _lastNpcBloodTime;

    public static int ActiveWoundCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _wounds.Length; i++)
                if (_wounds[i].Active) count++;
            return count;
        }
    }

    public static void OnLevelLoaded()
    {
        TearDown();
        BloodLightSampler.Clear();
        _cachedPlayerRoot = null;
        _emitDisabled = false;
        ComputeRaycastMask();
        // Warm up safely 1.5s after scene load on main Update thread (zero load freeze, zero combat-callback init)
        _warmUpPending = true;
        _warmUpDelay = 1.5f;
    }

    public static void ClearAll()
    {
        _decalBatch?.Clear();
        BloodLightSampler.Clear();

        for (int i = 0; i < _wounds.Length; i++)
            _wounds[i].Active = false;

        for (int i = 0; i < _runs.Length; i++)
            _runs[i].Active = false;

        if (_particleSystem != null)
            _particleSystem.Clear();

        _woundCursor = 0;
        _runCursor = 0;
    }

    public static void RegisterGunshotBlood(
        RigManager rig,
        Transform anchor,
        HitZone zone,
        Vector3 hitPoint,
        Vector3 hitNormal,
        Vector3 shotDirection,
        Collider hitCollider,
        float damage,
        string attackTypeName,
        bool allowExitWound)
    {
        if (!ModConfig.IsEnabled || !ModConfig.BloodEnabled || rig == null)
            return;

        EnsurePool();
        if (!_isInitialized)
            return;

        _cachedPlayerRoot = rig.transform;

        float typeFactor = GetAttackTypeFactor(attackTypeName, allowExitWound);
        if (typeFactor <= 0.05f)
            return;

        Vector3 dir = shotDirection.sqrMagnitude > 0.0001f ? shotDirection.normalized : -hitNormal;
        if (dir.sqrMagnitude < 0.0001f)
            dir = Vector3.back;

        Vector3 entryNormal = hitNormal.sqrMagnitude > 0.0001f ? hitNormal.normalized : -dir;
        float severity = Mathf.Clamp((damage / 16f) * typeFactor, 0.55f, 2.4f);

        bool isArm = zone == HitZone.LeftArm || zone == HitZone.RightArm;
        bool isGut = zone == HitZone.Pelvis;
        bool isLeg = zone == HitZone.LeftLeg || zone == HitZone.RightLeg;
        bool isHead = zone == HitZone.Head;
        bool isChest = zone == HitZone.Chest;

        // Arterial wounds spurt bright crimson rhythmically; gut/leg shots mix rich dark venous blood
        bool isArterial = isHead || isChest || isArm || isGut || (isLeg && severity >= 0.85f);
        float entryOxy = isArm
            ? Random.Range(0.84f, 0.99f)
            : isChest || isHead
                ? Random.Range(0.76f, 0.96f)
                : isGut
                    ? Random.Range(0.28f, 0.52f)
                    : Random.Range(0.22f, 0.48f);

        Color entryColor = ProceduralBloodAssets.SampleWetColor(entryOxy);
        Transform woundAnchor = anchor != null
            ? anchor
            : (rig.physicsRig != null && rig.physicsRig.m_pelvis != null ? rig.physicsRig.m_pelvis.transform : rig.transform);

        // 1. Zone-tuned entry spray burst
        if (isArm)
        {
            // High-pressure brachial arterial jet straight out of the arm
            int jetDrops = Mathf.Clamp(Mathf.RoundToInt(14 * severity * SprayScale), 10, 34);
            EmitConeSpray(hitPoint, entryNormal, jetDrops, halfAngleDeg: 15f, speedMin: 2.6f, speedMax: 5.2f * Mathf.Clamp(severity, 0.9f, 1.3f), oxy: entryOxy, fineMist: false, sizeScale: 1.05f);
            // Secondary fine bright crimson mist around entry
            int mistDrops = Mathf.Clamp(Mathf.RoundToInt(8 * severity * SprayScale), 6, 18);
            EmitConeSpray(hitPoint, entryNormal, mistDrops, halfAngleDeg: 34f, speedMin: 1.4f, speedMax: 3.1f, oxy: 0.92f, fineMist: true, sizeScale: 0.85f);
        }
        else if (isGut)
        {
            // Massive visceral gut spray (2.2x droplets, wide 40° cone, mixed dark venous + bright arterial mist)
            int darkSpray = Mathf.Clamp(Mathf.RoundToInt(20 * severity * SprayScale), 16, 48);
            EmitConeSpray(hitPoint, entryNormal, darkSpray, halfAngleDeg: 40f, speedMin: 1.6f, speedMax: 4.4f * Mathf.Clamp(severity, 0.9f, 1.25f), oxy: Random.Range(0.18f, 0.36f), fineMist: false, sizeScale: 1.25f);
            int arterialMist = Mathf.Clamp(Mathf.RoundToInt(14 * severity * SprayScale), 10, 32);
            EmitConeSpray(hitPoint, entryNormal, arterialMist, halfAngleDeg: 46f, speedMin: 1.2f, speedMax: 3.6f, oxy: Random.Range(0.72f, 0.90f), fineMist: true, sizeScale: 1.0f);
        }
        else if (isHead)
        {
            // Explosive crimson aerosol mist + sharp arterial droplets
            int mistDrops = Mathf.Clamp(Mathf.RoundToInt(16 * severity * SprayScale), 12, 36);
            EmitConeSpray(hitPoint, entryNormal, mistDrops, halfAngleDeg: 42f, speedMin: 1.5f, speedMax: 3.8f, oxy: 0.90f, fineMist: true, sizeScale: 0.92f);
            int heavyDrops = Mathf.Clamp(Mathf.RoundToInt(10 * severity * SprayScale), 8, 24);
            EmitConeSpray(hitPoint, entryNormal, heavyDrops, halfAngleDeg: 28f, speedMin: 2.1f, speedMax: 4.4f, oxy: entryOxy, fineMist: false, sizeScale: 1.12f);
        }
        else
        {
            // Chest / leg high-detail burst
            int entryDrops = Mathf.Clamp(Mathf.RoundToInt((isChest ? 14 : 10) * severity * SprayScale), 8, 30);
            EmitConeSpray(hitPoint, entryNormal, entryDrops, halfAngleDeg: isChest ? 30f : 34f, speedMin: 1.6f, speedMax: 3.8f * Mathf.Clamp(severity, 0.85f, 1.25f), oxy: entryOxy, fineMist: false, sizeScale: 1.08f);
            int mist = Mathf.Clamp(Mathf.RoundToInt(6 * severity * SprayScale), 4, 16);
            EmitConeSpray(hitPoint, entryNormal, mist, halfAngleDeg: 38f, speedMin: 1.1f, speedMax: 2.6f, oxy: Mathf.Clamp01(entryOxy + 0.14f), fineMist: true, sizeScale: 0.85f);
        }

        // 2. Attach persistent dripping & pulsing entry wound
        AddWound(woundAnchor, zone, hitPoint, entryNormal, severity, entryOxy, isArterial, isExitWound: false);

        // 3. Immediate floor splatter under hit point (bypass per-frame cap on real gunshot hit)
        float floorRadius = isGut ? 0.11f * severity : 0.068f * severity;
        TryProjectSplatterCluster(
            hitPoint + entryNormal * 0.04f,
            Vector3.down,
            maxDist: 1.6f,
            baseRadius: floorRadius,
            maxRadius: floorRadius * 2.8f,
            wetColor: entryColor,
            coreCellIndex: isGut ? 0 : 1,
            smearDir: Vector3.zero,
            satelliteCount: isGut ? 3 : 1,
            allowWallRun: false,
            bypassBudget: true);

        // 4. Exit wound on piercing / ballistic hits (massive directional splatter fan behind player!)
        if (allowExitWound && ModConfig.ExitWounds)
        {
            Vector3 exitPos = ComputeExitPoint(hitPoint, dir, hitCollider, out Vector3 exitNormal);
            float exitOxy = isArm || isChest || isHead
                ? Random.Range(0.84f, 1.0f)
                : isGut
                    ? Random.Range(0.24f, 0.58f)
                    : Random.Range(0.45f, 0.72f);
            Color exitColor = ProceduralBloodAssets.SampleWetColor(exitOxy);

            if (isGut)
            {
                // Huge spraying exit plume for gut shots
                int exitHeavy = Mathf.Clamp(Mathf.RoundToInt(24 * severity * SprayScale), 18, 56);
                EmitConeSpray(exitPos, exitNormal, exitHeavy, halfAngleDeg: 36f, speedMin: 2.5f, speedMax: 5.8f * Mathf.Clamp(severity, 0.9f, 1.25f), oxy: exitOxy, fineMist: false, sizeScale: 1.3f);
                int exitMist = Mathf.Clamp(Mathf.RoundToInt(14 * severity * SprayScale), 10, 32);
                EmitConeSpray(exitPos, exitNormal, exitMist, halfAngleDeg: 44f, speedMin: 1.8f, speedMax: 4.2f, oxy: 0.80f, fineMist: true, sizeScale: 1.0f);
            }
            else if (isArm)
            {
                int exitDrops = Mathf.Clamp(Mathf.RoundToInt(18 * severity * SprayScale), 12, 42);
                EmitConeSpray(exitPos, exitNormal, exitDrops, halfAngleDeg: 18f, speedMin: 3.0f, speedMax: 5.6f, oxy: exitOxy, fineMist: false, sizeScale: 1.12f);
            }
            else
            {
                int exitDrops = Mathf.Clamp(Mathf.RoundToInt((isHead ? 20 : 16) * severity * SprayScale), 12, 44);
                EmitConeSpray(exitPos, exitNormal, exitDrops, halfAngleDeg: isHead ? 26f : 22f, speedMin: 3.2f, speedMax: 5.4f * Mathf.Clamp(severity, 0.9f, 1.25f), oxy: exitOxy, fineMist: false, sizeScale: 1.15f);
            }

            AddWound(woundAnchor, zone, exitPos, exitNormal, severity * (isGut ? 1.55f : 1.38f), exitOxy, isArterial: true, isExitWound: true);

            // Multi-quad splatter cluster projected onto wall/floor behind the player (1 raycast, 4-5 quads!)
            int satCount = isGut ? 4 : isHead ? 4 : isArm ? 3 : 3;
            float exitBaseR = (isGut ? 0.21f : isHead ? 0.17f : 0.145f) * severity;
            TryProjectSplatterCluster(
                exitPos + exitNormal * 0.03f,
                exitNormal,
                maxDist: isGut ? 4.4f : 4.0f,
                baseRadius: exitBaseR,
                maxRadius: exitBaseR * 2.5f,
                wetColor: exitColor,
                coreCellIndex: 2,
                smearDir: exitNormal,
                satelliteCount: satCount,
                allowWallRun: true,
                bypassBudget: true);

            // Also cast a secondary angled fan splatter onto nearby floor for gut & head shots
            if (isGut || isHead)
            {
                Vector3 downFan = (exitNormal * 0.65f + Vector3.down * 0.76f).normalized;
                TryProjectSplatterCluster(
                    exitPos + exitNormal * 0.05f,
                    downFan,
                    maxDist: 3.8f,
                    baseRadius: exitBaseR * 0.92f,
                    maxRadius: exitBaseR * 2.4f,
                    wetColor: ProceduralBloodAssets.SampleWetColor(isGut ? 0.25f : 0.85f),
                    coreCellIndex: 0,
                    smearDir: exitNormal,
                    satelliteCount: 2,
                    allowWallRun: true,
                    bypassBudget: true);
            }
        }
        else if (isArm)
        {
            // Even non-exit arm hits splash the nearest wall/floor with arterial spray
            TryProjectSplatterCluster(
                hitPoint + entryNormal * 0.03f,
                entryNormal,
                maxDist: 3.0f,
                baseRadius: 0.11f * severity,
                maxRadius: 0.26f * severity,
                wetColor: entryColor,
                coreCellIndex: 2,
                smearDir: entryNormal,
                satelliteCount: 2,
                allowWallRun: true,
                bypassBudget: true);
        }
    }

    /// <summary>
    /// Emits Quest-budgeted procedural Euphoria blood from NPC gunshots/slashes/blunt trauma.
    /// </summary>
    public static void RegisterNpcHitBlood(
        Transform anchor,
        HitZone zone,
        Vector3 hitPoint,
        Vector3 hitNormal,
        Vector3 shotDirection,
        Collider hitCollider,
        float damage,
        string attackTypeName,
        bool allowExitWound)
    {
        if (!ModConfig.IsEnabled || !ModConfig.BloodEnabled || !ModConfig.NpcBloodEnabled)
            return;

        if (_warmUpPending)
            return;

        EnsurePool();
        if (!_isInitialized)
            return;

        if (!IsFinite(hitPoint))
            return;

        float now = Time.time;
        float typeFactor = GetAttackTypeFactor(attackTypeName, allowExitWound);
        if (typeFactor <= 0.15f)
            return;

        float severity = Mathf.Clamp((damage / 18f) * typeFactor, 0.45f, 1.85f);
        Vector3 dir = shotDirection.sqrMagnitude > 0.0001f ? shotDirection.normalized : -hitNormal;
        if (dir.sqrMagnitude < 0.0001f)
            dir = Vector3.back;
        Vector3 entryNormal = hitNormal.sqrMagnitude > 0.0001f ? hitNormal.normalized : -dir;

        bool isArterial = zone == HitZone.Chest || zone == HitZone.Head || zone == HitZone.LeftArm || zone == HitZone.RightArm || zone == HitZone.Pelvis;
        float oxy = zone == HitZone.Pelvis || zone == HitZone.LeftLeg || zone == HitZone.RightLeg
            ? Random.Range(0.24f, 0.56f)
            : Random.Range(0.76f, 0.96f);
        Color wetCol = ProceduralBloodAssets.SampleWetColor(oxy);

        int burstCount = Mathf.Clamp(Mathf.RoundToInt(9 * severity), 5, 18);
        EmitConeSpray(hitPoint, entryNormal, burstCount, halfAngleDeg: 32f, speedMin: 1.4f, speedMax: 4.1f, oxy: oxy, fineMist: false, sizeScale: 0.95f);

        bool canProject = (now - _lastNpcBloodTime) >= 0.05f;
        if (canProject)
        {
            _lastNpcBloodTime = now;
            TryProjectSplatterCluster(
                hitPoint + entryNormal * 0.03f,
                Vector3.down,
                maxDist: 1.8f,
                baseRadius: 0.068f * severity,
                maxRadius: 0.19f * severity,
                wetColor: wetCol,
                coreCellIndex: zone == HitZone.Pelvis ? 0 : 1,
                smearDir: Vector3.zero,
                satelliteCount: 1,
                allowWallRun: false,
                bypassBudget: false);
        }

        if (allowExitWound && ModConfig.ExitWounds)
        {
            Vector3 exitPos = ComputeExitPoint(hitPoint, dir, hitCollider, out Vector3 exitNormal);
            int exitDrops = Mathf.Clamp(Mathf.RoundToInt(11 * severity), 6, 20);
            EmitConeSpray(exitPos, exitNormal, exitDrops, halfAngleDeg: 22f, speedMin: 2.6f, speedMax: 5.0f, oxy: 0.88f, fineMist: false, sizeScale: 1.05f);

            if (canProject)
            {
                TryProjectSplatterCluster(
                    exitPos + exitNormal * 0.03f,
                    exitNormal,
                    maxDist: 3.4f,
                    baseRadius: 0.13f * severity,
                    maxRadius: 0.30f * severity,
                    wetColor: ProceduralBloodAssets.SampleWetColor(0.88f),
                    coreCellIndex: 2,
                    smearDir: exitNormal,
                    satelliteCount: 2,
                    allowWallRun: true,
                    bypassBudget: false);
            }
        }

        if (anchor != null && (isArterial || severity >= 0.85f))
        {
            AddWound(anchor, zone, hitPoint, entryNormal, severity * 0.80f, oxy, isArterial, isExitWound: allowExitWound && ModConfig.ExitWounds);
        }
    }

    /// <summary>
    /// Leaves rich venous droplets on the floor when walking/limping with a bleeding leg.
    /// </summary>
    public static void OnInjuredFootstep(Vector3 footWorldPos)
    {
        if (!ModConfig.BloodEnabled || !_isInitialized)
            return;

        Color col = ProceduralBloodAssets.SampleWetColor(Random.Range(0.14f, 0.34f));
        TryProjectSplatter(
            footWorldPos + Vector3.up * 0.15f,
            Vector3.down,
            maxDist: 0.7f,
            baseRadius: 0.052f,
            maxRadius: 0.135f,
            wetColor: col,
            cellIndex: 0,
            smearDir: Vector3.zero,
            allowWallRun: false);
    }

    public static void Update(float dt)
    {
        if (!ModConfig.BloodEnabled)
            return;

        if (_warmUpPending)
        {
            // Never initialize blood objects mid-load before the player rig actually exists
            RigManager activeRig = BoneLib.Player.RigManager;
            if (activeRig == null || activeRig.physicsRig == null)
                return;

            _warmUpDelay -= Mathf.Clamp(dt, 0f, 0.05f);
            if (_warmUpDelay <= 0f)
            {
                _warmUpPending = false;
                EnsurePool();
            }
            return;
        }

        if (!_isInitialized)
            return;

        _raycastsThisFrame = 0;
        float now = Time.time;

        try
        {
            if (now >= _nextMatHealthCheck)
            {
                _nextMatHealthCheck = now + 1.5f;
                if (!ProceduralBloodAssets.IsHealthy())
                {
                    ProceduralBloodAssets.EnsureInitialized(AtlasSize);
                    _decalBatch?.RefreshMaterial();
                    if (_particleSystem != null && ProceduralBloodAssets.ParticleMaterial != null)
                    {
                        var r = _particleSystem.GetComponent<ParticleSystemRenderer>();
                        if (r != null) r.sharedMaterial = ProceduralBloodAssets.ParticleMaterial;
                    }
                }
            }

            if (ModConfig.BloodDrips)
            {
                UpdateWounds(dt, now);
            }

            if (ModConfig.WallDripRuns)
            {
                UpdateWallRuns(dt);
            }

            // Batched single-draw-call drying curve & GPU upload
            _decalBatch?.Tick(now);
        }
        catch (Exception ex)
        {
            MelonLoader.MelonLogger.Error($"[RPR] BloodSystem.Update error: {ex.Message}");
        }
    }

    /// <summary>
    /// Leaves elongated smear trails when a bleeding player slides, crawls, or is dragged across the floor.
    /// </summary>
    public static void UpdateDragTrail(RigManager rig, RigBodyCache bodies)
    {
        if (!_isInitialized || !ModConfig.BloodEnabled || !ModConfig.BloodDragTrails)
            return;

        if (rig == null || rig.physicsRig == null || bodies?.PelvisRb == null)
            return;

        float now = Time.time;
        if (now < _nextDragTrailTime || _raycastsThisFrame >= MaxRaycastsPerFrame)
            return;

        if (ActiveWoundCount <= 0)
            return;

        PhysicsRig physRig = rig.physicsRig;
        bool isDown = (physRig.torso != null && physRig.torso.shutdown) || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;
        if (!isDown)
            return;

        Vector3 vel = bodies.PelvisRb.velocity;
        Vector3 flatVel = Vector3.ProjectOnPlane(vel, Vector3.up);
        if (flatVel.sqrMagnitude < 0.20f) // ~0.45 m/s minimum slide speed
            return;

        _nextDragTrailTime = now + 0.28f;
        Vector3 pelvisPos = bodies.PelvisRb.position;
        if (!IsFinite(pelvisPos))
            return;

        Color col = ProceduralBloodAssets.SampleWetColor(Random.Range(0.18f, 0.42f));
        TryProjectSplatter(
            pelvisPos + Vector3.up * 0.12f,
            Vector3.down,
            maxDist: 0.72f,
            baseRadius: 0.072f,
            maxRadius: 0.16f,
            wetColor: col,
            cellIndex: 2,
            smearDir: flatVel.normalized,
            allowWallRun: false);
    }

    private static void UpdateWounds(float dt, float now)
    {
        for (int i = 0; i < _wounds.Length; i++)
        {
            ref ActiveWound w = ref _wounds[i];
            if (!w.Active)
                continue;

            w.TimeRemaining -= dt;
            if (w.TimeRemaining <= 0f || w.Anchor == null)
            {
                w.Active = false;
                continue;
            }

            Vector3 worldPos = w.Anchor.TransformPoint(w.LocalOffset);
            Vector3 worldNormal = w.Anchor.TransformDirection(w.LocalNormal);

            // Rhythmic arterial spurt pulses (super intense on arm shots & gut sprays!)
            if (ModConfig.ArterialPulses && w.IsArterial && now < w.SpurtEndTime && now >= w.NextPulseTime)
            {
                w.NextPulseTime = now + Random.Range(w.PulseIntervalMin, w.PulseIntervalMax);
                float spurtStrength = Mathf.Clamp01((w.SpurtEndTime - now) / Mathf.Max(w.SpurtDuration * 0.75f, 1.5f));
                bool isArm = w.Zone == HitZone.LeftArm || w.Zone == HitZone.RightArm;
                bool isGut = w.Zone == HitZone.Pelvis;

                int baseCount = isGut ? 7 : isArm ? 6 : 3;
                int count = Mathf.Clamp(Mathf.RoundToInt((baseCount + 5 * spurtStrength) * SprayScale), 3, 18);
                float spdMin = Mathf.Lerp(w.SpurtSpeedMin * 0.45f, w.SpurtSpeedMin, spurtStrength);
                float spdMax = Mathf.Lerp(w.SpurtSpeedMax * 0.45f, w.SpurtSpeedMax, spurtStrength) * Mathf.Clamp(w.Severity, 0.85f, 1.35f);

                EmitConeSpray(
                    worldPos + worldNormal * 0.02f,
                    worldNormal,
                    count,
                    halfAngleDeg: w.SpurtConeDeg,
                    speedMin: spdMin,
                    speedMax: spdMax,
                    oxy: isGut ? Random.Range(0.28f, 0.78f) : w.Oxygenation,
                    fineMist: false,
                    sizeScale: isGut ? 1.18f : 1.0f);

                // Project live arterial splatters onto nearby walls/floors as the injured arm/body moves
                if (_raycastsThisFrame < MaxRaycastsPerFrame && spurtStrength > 0.18f)
                {
                    Color wet = ProceduralBloodAssets.SampleWetColor(isGut ? Random.Range(0.22f, 0.58f) : w.Oxygenation);
                    float rBase = (isGut ? 0.11f : isArm ? 0.088f : 0.072f) * w.Severity;
                    TryProjectSplatterCluster(
                        worldPos + worldNormal * 0.03f,
                        worldNormal,
                        maxDist: isArm ? 2.8f : 2.3f,
                        baseRadius: rBase,
                        maxRadius: rBase * 2.7f,
                        wetColor: wet,
                        coreCellIndex: 2,
                        smearDir: worldNormal,
                        satelliteCount: isArm || isGut ? 2 : 1,
                        allowWallRun: true,
                        bypassBudget: false);
                }
            }

            // Steady gravity drips slowing down as the wound clots
            if (now < w.NextDripTime)
                continue;

            float clotFactor = Mathf.Clamp01(w.TimeRemaining / 16f);
            bool heavyBleed = w.Zone == HitZone.Pelvis || w.IsExitWound;
            float baseInterval = heavyBleed ? 0.22f : (w.Zone == HitZone.LeftArm || w.Zone == HitZone.RightArm ? 0.28f : 0.44f);
            float interval = Mathf.Lerp(1.65f, baseInterval, clotFactor);
            w.NextDripTime = now + interval * Random.Range(0.75f, 1.25f);

            int dropCount = heavyBleed && clotFactor > 0.30f ? 3 : (clotFactor > 0.40f ? 2 : 1);
            EmitGravityDrips(worldPos + worldNormal * 0.014f, worldNormal, dropCount, w.Severity, w.Oxygenation);

            if (_raycastsThisFrame < MaxRaycastsPerFrame)
            {
                Color poolColor = ProceduralBloodAssets.SampleWetColor(Mathf.Lerp(0.14f, w.Oxygenation, clotFactor));
                float baseR = (heavyBleed ? 0.075f : 0.048f) * w.Severity;
                float maxR = (heavyBleed ? 0.38f : 0.24f) * w.Severity;
                TryProjectSplatter(
                    worldPos,
                    Vector3.down,
                    maxDist: 2.5f,
                    baseRadius: baseR,
                    maxRadius: maxR,
                    wetColor: poolColor,
                    cellIndex: 1,
                    smearDir: Vector3.zero,
                    allowWallRun: false);
            }
        }
    }

    private static void UpdateWallRuns(float dt)
    {
        for (int i = 0; i < _runs.Length; i++)
        {
            ref WallRun r = ref _runs[i];
            if (!r.Active)
                continue;

            if (_decalBatch == null || !_decalBatch.IsValid(r.SlotIndex, r.SlotVersion))
            {
                r.Active = false;
                continue;
            }

            float rem = Mathf.Clamp01(1f - (r.Length / r.MaxLength));
            float speed = r.Speed0 * rem * rem + 0.0005f;
            r.Length += speed * dt;

            if (r.Length >= r.MaxLength)
            {
                r.Length = r.MaxLength;
                r.Active = false;
            }

            float halfLen = r.Length * 0.5f;
            Vector3 center = r.Top + r.DownTangent * halfLen;
            _decalBatch.UpdateTransform(r.SlotIndex, r.SlotVersion, center, r.HalfWidth, halfLen);
        }
    }

    private static void AddWound(
        Transform anchor,
        HitZone zone,
        Vector3 worldPos,
        Vector3 worldNormal,
        float severity,
        float oxygenation,
        bool isArterial,
        bool isExitWound)
    {
        if (anchor == null || _wounds.Length == 0)
            return;

        int idx = _woundCursor;
        _woundCursor = (_woundCursor + 1) % _wounds.Length;
        float now = Time.time;

        bool isArm = zone == HitZone.LeftArm || zone == HitZone.RightArm;
        bool isGut = zone == HitZone.Pelvis;

        float spurtDuration;
        float pulseMin;
        float pulseMax;
        float spdMin;
        float spdMax;
        float coneDeg;

        if (isArm)
        {
            // Brachial artery: fast rhythmic pulsing bright jets for ~9.5s as the arm moves
            spurtDuration = isExitWound ? 10.0f : 9.2f;
            pulseMin = 0.36f;
            pulseMax = 0.56f;
            spdMin = 2.4f;
            spdMax = 4.9f;
            coneDeg = 14f;
        }
        else if (isGut)
        {
            // Abdominal spray: wide messy pulses with heavy pouring flow
            spurtDuration = isExitWound ? 7.2f : 6.0f;
            pulseMin = 0.32f;
            pulseMax = 0.54f;
            spdMin = 1.6f;
            spdMax = 3.8f;
            coneDeg = 34f;
        }
        else if (zone == HitZone.Chest)
        {
            spurtDuration = isExitWound ? 7.0f : 6.2f;
            pulseMin = 0.44f;
            pulseMax = 0.68f;
            spdMin = 1.6f;
            spdMax = 3.4f;
            coneDeg = 18f;
        }
        else if (zone == HitZone.Head)
        {
            spurtDuration = isExitWound ? 6.5f : 5.0f;
            pulseMin = 0.48f;
            pulseMax = 0.72f;
            spdMin = 1.4f;
            spdMax = 3.0f;
            coneDeg = 22f;
        }
        else
        {
            spurtDuration = isExitWound ? 5.8f : 4.2f;
            pulseMin = 0.50f;
            pulseMax = 0.78f;
            spdMin = 1.3f;
            spdMax = 2.6f;
            coneDeg = 18f;
        }

        _wounds[idx] = new ActiveWound
        {
            Active = true,
            Zone = zone,
            Anchor = anchor,
            LocalOffset = anchor.InverseTransformPoint(worldPos),
            LocalNormal = anchor.InverseTransformDirection(worldNormal),
            TimeRemaining = (isExitWound || isGut ? 30f : isArm ? 26f : 20f) * Mathf.Clamp(severity, 0.75f, 1.45f),
            SpurtEndTime = isArterial ? now + spurtDuration : now,
            SpurtDuration = spurtDuration,
            PulseIntervalMin = pulseMin,
            PulseIntervalMax = pulseMax,
            SpurtSpeedMin = spdMin,
            SpurtSpeedMax = spdMax,
            SpurtConeDeg = coneDeg,
            NextPulseTime = now + Random.Range(0.18f, 0.36f),
            NextDripTime = now + (isExitWound || isGut ? 0.06f : 0.16f),
            Severity = severity,
            Oxygenation = oxygenation,
            IsArterial = isArterial,
            IsExitWound = isExitWound
        };
    }

    private static Vector3 ComputeExitPoint(Vector3 hitPoint, Vector3 shotDir, Collider hitCollider, out Vector3 exitNormal)
    {
        float estimatedThickness = 0.22f;

        if (hitCollider != null)
        {
            Vector3 extents = hitCollider.bounds.extents;
            float projected = Mathf.Abs(shotDir.x) * extents.x
                            + Mathf.Abs(shotDir.y) * extents.y
                            + Mathf.Abs(shotDir.z) * extents.z;
            estimatedThickness = Mathf.Clamp(projected * 1.65f, 0.10f, 0.38f);
        }

        exitNormal = SampleConeDirection(shotDir, halfAngleDeg: 10f);
        return hitPoint + shotDir * estimatedThickness;
    }

    private static void TryProjectSplatter(
        Vector3 origin,
        Vector3 rayDir,
        float maxDist,
        float baseRadius,
        float maxRadius,
        Color wetColor,
        int cellIndex,
        Vector3 smearDir,
        bool allowWallRun)
    {
        TryProjectSplatterCluster(
            origin,
            rayDir,
            maxDist,
            baseRadius,
            maxRadius,
            wetColor,
            cellIndex,
            smearDir,
            satelliteCount: 0,
            allowWallRun: allowWallRun,
            bypassBudget: false);
    }

    /// <summary>
    /// Casts ONE ray and stamps 1 core quad plus optional layered offset smear/burst satellites
    /// directly onto that surface tangent plane in the same single-draw-call BloodDecalBatch.
    /// </summary>
    private static void TryProjectSplatterCluster(
        Vector3 origin,
        Vector3 rayDir,
        float maxDist,
        float baseRadius,
        float maxRadius,
        Color wetColor,
        int coreCellIndex,
        Vector3 smearDir,
        int satelliteCount,
        bool allowWallRun,
        bool bypassBudget)
    {
        if (_decalBatch == null)
            return;

        if (!bypassBudget && _raycastsThisFrame >= MaxRaycastsPerFrame)
            return;

        if (!bypassBudget)
            _raycastsThisFrame++;

        if (!Physics.Raycast(origin, rayDir, out RaycastHit hit, maxDist, _worldRaycastMask, QueryTriggerInteraction.Ignore))
            return;

        if (hit.collider == null)
            return;

        if (_cachedPlayerRoot != null && hit.collider.transform.IsChildOf(_cachedPlayerRoot))
            return;

        // Avoid floating decals pinned onto moving NPC limbs
        if (hit.collider.GetComponentInParent<Il2CppSLZ.Marrow.PuppetMasta.PuppetMaster>() != null)
            return;

        float now = Time.time;
        Vector3 n = hit.normal.normalized;
        Vector3 pos = hit.point + n * 0.008f;
        bool isWall = Mathf.Abs(n.y) < 0.45f;

        // Only merge floor pools (cell 1) so impact bursts and directional spray fans stay crisp!
        if (!isWall && coreCellIndex == 1 && satelliteCount == 0 &&
            _decalBatch.TryMergeNearby(pos, n, baseRadius * 0.42f, maxRadius, now))
        {
            return;
        }

        Vector3 up = Vector3.ProjectOnPlane(smearDir.sqrMagnitude > 0.01f ? smearDir : Vector3.up, n);
        if (up.sqrMagnitude < 0.001f)
            up = Vector3.ProjectOnPlane(Vector3.forward, n);
        up.Normalize();

        if (coreCellIndex != 2)
        {
            up = Quaternion.AngleAxis(Random.Range(0f, 360f), n) * up;
        }
        Vector3 right = Vector3.Cross(n, up).normalized;

        float halfW = baseRadius * Random.Range(0.90f, 1.24f);
        // Stretch directional spray fans longer along their travel direction for realistic cast-off streaks
        float halfH = coreCellIndex == 2 ? halfW * Random.Range(1.55f, 2.35f) : halfW;
        float alpha = Mathf.Clamp(wetColor.a * Random.Range(0.90f, 1.0f), 0.78f, 0.98f);

        _decalBatch.Put(
            pos,
            n,
            right,
            up,
            halfW,
            halfH,
            maxRadius,
            coreCellIndex,
            wetColor,
            alpha,
            canMerge: !isWall && coreCellIndex == 1,
            now,
            out _);

        // Stamp layered satellite splatters/smears along the same hit plane (zero extra raycasts!)
        for (int s = 0; s < satelliteCount; s++)
        {
            float spreadAngle = (s / Mathf.Max(1f, satelliteCount)) * 360f + Random.Range(-32f, 32f);
            float dist = baseRadius * Random.Range(0.62f, 1.55f);
            Vector3 offsetDir = Quaternion.AngleAxis(spreadAngle, n) * (coreCellIndex == 2 ? up : right);
            Vector3 satPos = pos + offsetDir * dist + n * (0.0012f * (s + 1));

            int satCell = (s & 1) == 0 ? 0 : 2;
            Vector3 satUp = satCell == 2
                ? Vector3.ProjectOnPlane(offsetDir, n).normalized
                : Quaternion.AngleAxis(Random.Range(0f, 360f), n) * up;
            if (satUp.sqrMagnitude < 0.001f)
                satUp = up;
            Vector3 satRight = Vector3.Cross(n, satUp).normalized;

            float satW = baseRadius * Random.Range(0.42f, 0.82f);
            float satH = satCell == 2 ? satW * Random.Range(1.50f, 2.25f) : satW;
            // Subtle tone variation between dark oxblood core and slightly brighter outer cast-off
            float shade = Random.Range(0.76f, 1.12f);
            Color satColor = new Color(
                Mathf.Clamp01(wetColor.r * shade),
                Mathf.Clamp01(wetColor.g * shade),
                Mathf.Clamp01(wetColor.b * shade),
                wetColor.a);

            _decalBatch.Put(
                satPos,
                n,
                satRight,
                satUp,
                satW,
                satH,
                satW * 1.4f,
                satCell,
                satColor,
                alpha * Random.Range(0.84f, 0.98f),
                canMerge: false,
                now,
                out _);
        }

        // Start 1-2 crawling gravity drip runs on vertical walls
        if (allowWallRun && isWall && ModConfig.WallDripRuns && baseRadius >= 0.055f)
        {
            TryStartWallRun(pos, n, baseRadius, wetColor, now, lateralOffset: 0f);
            if (satelliteCount >= 3 && baseRadius >= 0.13f)
            {
                TryStartWallRun(pos, n, baseRadius * 0.78f, wetColor, now, lateralOffset: Random.Range(-0.14f, 0.14f));
            }
        }
    }

    private static void TryStartWallRun(
        Vector3 startPos,
        Vector3 normal,
        float baseRadius,
        Color wetColor,
        float now,
        float lateralOffset)
    {
        if (_runs.Length == 0 || _decalBatch == null)
            return;

        Vector3 downTangent = Vector3.ProjectOnPlane(Vector3.down, normal);
        if (downTangent.sqrMagnitude < 0.1f)
            return;
        downTangent.Normalize();

        Vector3 right = Vector3.Cross(normal, downTangent).normalized;
        float halfW = Mathf.Clamp(baseRadius * 0.25f, 0.014f, 0.042f);
        float initHalfLen = 0.026f;
        float maxLen = Mathf.Clamp(baseRadius * Random.Range(4.0f, 7.2f), 0.25f, 0.95f);

        Vector3 top = startPos + normal * 0.0035f + downTangent * (baseRadius * 0.30f) + right * lateralOffset;
        Vector3 center = top + downTangent * initHalfLen;

        int slotIdx = _decalBatch.Put(
            center,
            normal,
            right,
            -downTangent,
            halfW,
            initHalfLen,
            maxLen,
            cellIndex: 3,
            wetColor: wetColor * new Color(0.92f, 0.90f, 0.90f, 1f),
            alpha: 0.95f,
            canMerge: false,
            now,
            out int slotVer);

        int idx = _runCursor;
        _runCursor = (_runCursor + 1) % _runs.Length;
        _runs[idx] = new WallRun
        {
            Active = true,
            Top = top,
            DownTangent = downTangent,
            Normal = normal,
            Length = initHalfLen * 2f,
            MaxLength = maxLen,
            Speed0 = Random.Range(0.09f, 0.24f),
            HalfWidth = halfW,
            SlotIndex = slotIdx,
            SlotVersion = slotVer
        };
    }

    private static void EmitConeSpray(
        Vector3 origin,
        Vector3 axis,
        int count,
        float halfAngleDeg,
        float speedMin,
        float speedMax,
        float oxy,
        bool fineMist,
        float sizeScale)
    {
        if (_particleSystem == null || _emitDisabled || !IsFinite(origin) || !IsFinite(axis))
            return;

        Color baseCol = ProceduralBloodAssets.SampleWetColor(oxy);

        try
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 dir = SampleConeDirection(axis, halfAngleDeg);
                // Non-linear droplet size distribution: mostly crisp flying drops + occasional heavy blobs
                float r = Random.value;
                float size = fineMist
                    ? Mathf.Lerp(0.011f, 0.036f, r * r) * sizeScale
                    : Mathf.Lerp(0.016f, 0.056f, r * r * r) * sizeScale;

                float spd = Mathf.Lerp(speedMin, speedMax, Mathf.Pow(Random.value, 0.72f));
                var ep = new ParticleSystem.EmitParams();
                ep.position = origin + dir * Random.Range(0f, 0.03f);
                ep.velocity = dir * spd;
                ep.startSize = size;
                ep.startLifetime = fineMist ? Random.Range(0.24f, 0.56f) : Random.Range(0.36f, 0.92f);
                ep.startColor = new Color(
                    Mathf.Clamp01(baseCol.r * Random.Range(0.84f, 1.24f)),
                    Mathf.Clamp01(baseCol.g * Random.Range(0.75f, 1.20f)),
                    Mathf.Clamp01(baseCol.b * Random.Range(0.75f, 1.20f)),
                    fineMist ? 0.78f : 0.96f);
                _particleSystem.Emit(ep, 1);
            }
        }
        catch (Exception ex)
        {
            _emitDisabled = true;
            MelonLoader.MelonLogger.Error($"[RPR] ParticleSystem.Emit disabled due to error: {ex.Message}");
        }
    }

    private static void EmitGravityDrips(Vector3 origin, Vector3 normal, int count, float severity, float oxy)
    {
        if (_particleSystem == null || _emitDisabled || !IsFinite(origin) || !IsFinite(normal))
            return;

        Color col = ProceduralBloodAssets.SampleWetColor(oxy * 0.60f);

        try
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 vel = normal * Random.Range(0.06f, 0.28f) + Vector3.down * Random.Range(0.22f, 0.58f);
                var ep = new ParticleSystem.EmitParams();
                ep.position = origin + new Vector3(Random.Range(-0.022f, 0.022f), 0f, Random.Range(-0.022f, 0.022f));
                ep.velocity = vel;
                ep.startSize = Random.Range(0.015f, 0.034f) * Mathf.Clamp(severity, 0.85f, 1.35f);
                ep.startLifetime = Random.Range(0.45f, 0.92f);
                ep.startColor = col;
                _particleSystem.Emit(ep, 1);
            }
        }
        catch (Exception ex)
        {
            _emitDisabled = true;
            MelonLoader.MelonLogger.Error($"[RPR] ParticleSystem drip emit disabled: {ex.Message}");
        }
    }

    private static bool IsFinite(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }

    private static Vector3 SampleConeDirection(Vector3 axis, float halfAngleDeg)
    {
        Vector3 a = axis.sqrMagnitude > 0.0001f ? axis.normalized : Vector3.up;
        float cosMax = Mathf.Cos(halfAngleDeg * Mathf.Deg2Rad);
        float cosTheta = Mathf.Lerp(cosMax, 1f, Mathf.Sqrt(Random.value));
        float sinTheta = Mathf.Sqrt(Mathf.Max(0f, 1f - cosTheta * cosTheta));
        float phi = Random.Range(0f, Mathf.PI * 2f);

        Vector3 refUp = Mathf.Abs(a.y) < 0.9f ? Vector3.up : Vector3.right;
        Vector3 tangent = Vector3.Cross(a, refUp).normalized;
        Vector3 bitangent = Vector3.Cross(a, tangent);

        return (a * cosTheta + (tangent * Mathf.Cos(phi) + bitangent * Mathf.Sin(phi)) * sinTheta).normalized;
    }

    private static float GetAttackTypeFactor(string typeName, bool isPiercing)
    {
        if (isPiercing)
            return 1.0f;

        if (string.IsNullOrEmpty(typeName))
            return 0.65f;

        string lower = typeName.ToLowerInvariant();
        if (lower.Contains("pierc") || lower.Contains("bullet") || lower.Contains("ballis") || lower.Contains("fire"))
            return 1.0f;
        if (lower.Contains("slash") || lower.Contains("cut") || lower.Contains("stab"))
            return 0.78f;
        if (lower.Contains("blunt"))
            return 0.35f;
        if (lower.Contains("none"))
            return 0.25f;
        return 0.65f;
    }

    private static void EnsurePool()
    {
        if (_isInitialized && _root != null && _particleSystem != null && _decalBatch != null)
            return;

        try
        {
            ProceduralBloodAssets.EnsureInitialized(AtlasSize);
            if (ProceduralBloodAssets.DecalMaterial == null || ProceduralBloodAssets.ParticleMaterial == null)
                return;

            GameObject existing = GameObject.Find("RPR_BloodSystem");
            if (existing != null)
                Object.Destroy(existing);

            _root = new GameObject("RPR_BloodSystem");
            Object.DontDestroyOnLoad(_root);

            MelonLoader.MelonLogger.Msg("[RPR] Creating blood ParticleSystem...");
            // 1. Single shared world-space ParticleSystem using Stretched liquid ribbons
            var psGo = new GameObject("RPR_BloodParticles");
            psGo.transform.SetParent(_root.transform, false);
            _particleSystem = psGo.AddComponent<ParticleSystem>();

            var main = _particleSystem.main;
            main.playOnAwake = false;
            main.loop = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = MaxParticles;
            main.gravityModifier = 1.55f;
            main.startSpeed = 0f;
            main.startSize = 0.03f;
            main.startLifetime = 0.75f;

            var emission = _particleSystem.emission;
            emission.enabled = false;

            var psRenderer = psGo.GetComponent<ParticleSystemRenderer>();
            psRenderer.sharedMaterial = ProceduralBloodAssets.ParticleMaterial;
            psRenderer.renderMode = ParticleSystemRenderMode.Stretch;
            psRenderer.velocityScale = 0.068f;
            psRenderer.lengthScale = 2.0f;
            psRenderer.shadowCastingMode = ShadowCastingMode.Off;
            psRenderer.receiveShadows = false;
            MelonLoader.MelonLogger.Msg("[RPR] Blood ParticleSystem ready.");

            MelonLoader.MelonLogger.Msg("[RPR] Creating blood decal batch...");
            // 2. Single-draw-call batched decal mesh (layered splatter clusters, pools, wall drip runs)
            _decalBatch = new BloodDecalBatch(_root.transform, MaxDecals);
            MelonLoader.MelonLogger.Msg("[RPR] Blood decal batch ready.");

            _wounds = new ActiveWound[MaxWounds];
            _runs = new WallRun[MaxRuns];
            _woundCursor = 0;
            _runCursor = 0;
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            MelonLoader.MelonLogger.Error($"[RPR] BloodSystem init failed: {ex}");
            TearDown();
        }
    }

    private static void TearDown()
    {
        _decalBatch?.Dispose();
        _decalBatch = null;

        if (_root != null)
        {
            Object.Destroy(_root);
            _root = null;
        }

        _particleSystem = null;
        _wounds = Array.Empty<ActiveWound>();
        _runs = Array.Empty<WallRun>();
        _woundCursor = 0;
        _runCursor = 0;
        _isInitialized = false;
    }

    private static void ComputeRaycastMask()
    {
        int mask = DefaultRaycastLayers;
        int playerLayer = LayerMask.NameToLayer("Player");
        if (playerLayer >= 0)
            mask &= ~(1 << playerLayer);
        int noCollideLayer = LayerMask.NameToLayer("NoCollide");
        if (noCollideLayer >= 0)
            mask &= ~(1 << noCollideLayer);
        _worldRaycastMask = mask;
    }
}
