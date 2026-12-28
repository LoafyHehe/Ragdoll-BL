using System;
using Il2CppSLZ.Marrow;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace RagdollPlayerRealistic;

/// <summary>
/// Ultra-optimized procedural blood engine combining the best standalone ideas from
/// Blood Redux and Madness Blood:
/// - 1-draw-call batched decal mesh (96 Quest / 220 PCVR) with wet-to-dried oxidation
/// - True orthonormal cone sprays + non-linear droplet sizes
/// - Arterial vs. venous oxygenation color palette by hit zone
/// - Rhythmic heartbeat arterial spurts on chest/head/exit wounds
/// - Gravity wall drip runs (streaks with rounded bottom bead crawling down walls)
/// - Exit wounds projecting directional smears behind the player
/// - Zero runtime allocations & max 2 raycasts per frame
/// </summary>
public static class BloodSystem
{
    private struct ActiveWound
    {
        public bool Active;
        public Transform Anchor;
        public Vector3 LocalOffset;
        public Vector3 LocalNormal;
        public float TimeRemaining;
        public float SpurtEndTime;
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

    private static int _maxDecals = 96;
    private static int _maxWounds = 14;
    private static int _maxRuns = 10;
    private static int _maxParticles = 140;
    private static int _sprayScale = 1;
    private const int DefaultRaycastLayers = ~(1 << 2);
    private static int _worldRaycastMask = DefaultRaycastLayers;

    private static bool _isInitialized;
    private static Transform _cachedPlayerRoot;
    private static int _raycastsThisFrame;
    private const int MaxRaycastsPerFrame = 2;

    public static void ApplyPerformancePreset(PerformancePreset preset)
    {
        if (preset == PerformancePreset.PCVR_HIGH)
        {
            _maxDecals = 220;
            _maxWounds = 24;
            _maxRuns = 24;
            _maxParticles = 280;
            _sprayScale = 2;
        }
        else
        {
            _maxDecals = 96;
            _maxWounds = 14;
            _maxRuns = 10;
            _maxParticles = 140;
            _sprayScale = 1;
        }

        if (_isInitialized)
        {
            TearDown();
            EnsurePool();
        }
    }

    public static void OnLevelLoaded()
    {
        TearDown();
        _cachedPlayerRoot = null;
        ComputeRaycastMask();

        if (ModConfig.BloodEnabled)
        {
            EnsurePool();
        }
    }

    public static void ClearAll()
    {
        _decalBatch?.Clear();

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
        float severity = Mathf.Clamp((damage / 18f) * typeFactor, 0.45f, 2.2f);
        bool isArterial = zone == HitZone.Head || zone == HitZone.Chest;
        float entryOxy = isArterial ? Random.Range(0.72f, 0.96f) : Random.Range(0.18f, 0.45f);
        Color entryColor = ProceduralBloodAssets.SampleWetColor(entryOxy);

        // 1. Entry mist + heavy droplets using true cone sampling
        int entryDrops = Mathf.Clamp(Mathf.RoundToInt(6 * severity * _sprayScale), 4, 22);
        EmitConeSpray(hitPoint, entryNormal, entryDrops, halfAngleDeg: 34f, speed: 1.9f + severity * 0.8f, oxy: entryOxy, fineMist: true);

        // 2. Attach persistent dripping (and optionally arterial-pulsing) entry wound
        Transform woundAnchor = anchor != null ? anchor : rig.physicsRig.m_pelvis.transform;
        AddWound(woundAnchor, hitPoint, entryNormal, severity, entryOxy, isArterial, isExitWound: false);

        // 3. Immediate small floor drop under hit point
        TryProjectSplatter(
            hitPoint + entryNormal * 0.04f,
            Vector3.down,
            maxDist: 1.2f,
            baseRadius: 0.055f * severity,
            maxRadius: 0.16f * severity,
            wetColor: entryColor,
            cellIndex: 1,
            smearDir: Vector3.zero,
            allowWallRun: false);

        // 4. Exit wound on piercing / ballistic hits
        if (allowExitWound && ModConfig.ExitWounds)
        {
            Vector3 exitPos = ComputeExitPoint(hitPoint, dir, hitCollider, out Vector3 exitNormal);
            float exitOxy = isArterial ? Random.Range(0.85f, 1.0f) : Random.Range(0.45f, 0.72f);
            Color exitColor = ProceduralBloodAssets.SampleWetColor(exitOxy);

            // Narrower, faster exit cone burst
            int exitDrops = Mathf.Clamp(Mathf.RoundToInt(12 * severity * _sprayScale), 8, 34);
            EmitConeSpray(exitPos, exitNormal, exitDrops, halfAngleDeg: 22f, speed: 3.4f + severity * 1.6f, oxy: exitOxy, fineMist: false);

            // Larger arterial exit wound
            AddWound(woundAnchor, exitPos, exitNormal, severity * 1.38f, exitOxy, isArterial: true, isExitWound: true);

            // Directional exit splatter smear projected onto wall/floor behind the player
            TryProjectSplatter(
                exitPos + exitNormal * 0.03f,
                exitNormal,
                maxDist: 3.6f,
                baseRadius: 0.11f * severity,
                maxRadius: 0.28f * severity,
                wetColor: exitColor,
                cellIndex: 2,
                smearDir: exitNormal,
                allowWallRun: true);
        }
    }

    /// <summary>
    /// Leaves subtle venous droplets on the floor when walking with a bleeding leg.
    /// </summary>
    public static void OnInjuredFootstep(Vector3 footWorldPos)
    {
        if (!ModConfig.BloodEnabled || !_isInitialized)
            return;

        Color col = ProceduralBloodAssets.SampleWetColor(Random.Range(0.15f, 0.35f));
        TryProjectSplatter(
            footWorldPos + Vector3.up * 0.15f,
            Vector3.down,
            maxDist: 0.65f,
            baseRadius: 0.042f,
            maxRadius: 0.105f,
            wetColor: col,
            cellIndex: 0,
            smearDir: Vector3.zero,
            allowWallRun: false);
    }

    public static void Update(float dt)
    {
        if (!_isInitialized || !ModConfig.BloodEnabled)
            return;

        _raycastsThisFrame = 0;
        float now = Time.time;

        if (ModConfig.BloodDrips)
        {
            UpdateWounds(dt, now);
        }

        if (ModConfig.WallDripRuns)
        {
            UpdateWallRuns(dt, now);
        }

        // Batched single-draw-call drying curve & GPU upload
        _decalBatch?.Tick(now);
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

            // Arterial heartbeat spurt pulses (chest / head / exit wounds)
            if (ModConfig.ArterialPulses && w.IsArterial && now < w.SpurtEndTime && now >= w.NextPulseTime)
            {
                w.NextPulseTime = now + Random.Range(0.50f, 0.78f);
                float spurtStrength = Mathf.Clamp01((w.SpurtEndTime - now) / 4.5f);
                int count = Mathf.Clamp(Mathf.RoundToInt((2 + 3 * spurtStrength) * _sprayScale), 2, 7);
                EmitConeSpray(
                    worldPos + worldNormal * 0.02f,
                    worldNormal,
                    count,
                    halfAngleDeg: 14f,
                    speed: Mathf.Lerp(0.8f, 2.35f, spurtStrength) * Mathf.Clamp(w.Severity, 0.8f, 1.35f),
                    oxy: w.Oxygenation,
                    fineMist: false);

                if (_raycastsThisFrame < MaxRaycastsPerFrame && spurtStrength > 0.25f)
                {
                    Color wet = ProceduralBloodAssets.SampleWetColor(w.Oxygenation);
                    TryProjectSplatter(
                        worldPos + worldNormal * 0.03f,
                        worldNormal,
                        maxDist: 1.9f,
                        baseRadius: 0.06f * w.Severity,
                        maxRadius: 0.19f * w.Severity,
                        wetColor: wet,
                        cellIndex: 2,
                        smearDir: worldNormal,
                        allowWallRun: true);
                }
            }

            // Steady gravity drips slowing down as the wound clots
            if (now < w.NextDripTime)
                continue;

            float clotFactor = Mathf.Clamp01(w.TimeRemaining / 15f);
            float baseInterval = w.IsExitWound ? 0.30f : 0.50f;
            float interval = Mathf.Lerp(1.85f, baseInterval, clotFactor);
            w.NextDripTime = now + interval * Random.Range(0.75f, 1.28f);

            int dropCount = w.IsExitWound && clotFactor > 0.38f ? 2 : 1;
            EmitGravityDrips(worldPos + worldNormal * 0.014f, worldNormal, dropCount, w.Severity, w.Oxygenation);

            if (_raycastsThisFrame < MaxRaycastsPerFrame)
            {
                Color poolColor = ProceduralBloodAssets.SampleWetColor(Mathf.Lerp(0.15f, w.Oxygenation, clotFactor));
                float baseR = (w.IsExitWound ? 0.058f : 0.038f) * w.Severity;
                float maxR = (w.IsExitWound ? 0.27f : 0.18f) * w.Severity;
                TryProjectSplatter(
                    worldPos,
                    Vector3.down,
                    maxDist: 2.3f,
                    baseRadius: baseR,
                    maxRadius: maxR,
                    wetColor: poolColor,
                    cellIndex: 1,
                    smearDir: Vector3.zero,
                    allowWallRun: false);
            }
        }
    }

    private static void UpdateWallRuns(float dt, float now)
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

            // Smoothly decelerate as the streak thins out (Blood Redux curve)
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

        _wounds[idx] = new ActiveWound
        {
            Active = true,
            Anchor = anchor,
            LocalOffset = anchor.InverseTransformPoint(worldPos),
            LocalNormal = anchor.InverseTransformDirection(worldNormal),
            TimeRemaining = (isExitWound ? 26f : 18f) * Mathf.Clamp(severity, 0.7f, 1.45f),
            SpurtEndTime = isArterial ? now + (isExitWound ? 6.0f : 4.2f) : now,
            NextPulseTime = now + Random.Range(0.28f, 0.52f),
            NextDripTime = now + (isExitWound ? 0.08f : 0.22f),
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

        exitNormal = SampleConeDirection(shotDir, halfAngleDeg: 11f);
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
        if (_decalBatch == null || _raycastsThisFrame >= MaxRaycastsPerFrame)
            return;

        _raycastsThisFrame++;

        if (!Physics.Raycast(origin, rayDir, out RaycastHit hit, maxDist, _worldRaycastMask, QueryTriggerInteraction.Ignore))
            return;

        if (hit.collider == null)
            return;

        if (_cachedPlayerRoot != null && hit.collider.transform.IsChildOf(_cachedPlayerRoot))
            return;

        float now = Time.time;
        Vector3 n = hit.normal.normalized;
        Vector3 pos = hit.point + n * 0.008f;
        bool isWall = Mathf.Abs(n.y) < 0.45f;

        // Expand an existing nearby pool instead of allocating a new quad
        if (!isWall && _decalBatch.TryMergeNearby(pos, n, baseRadius * 0.35f, maxRadius, now))
            return;

        // Orient quad cleanly along surface tangent (or stretched along shot smear direction)
        Vector3 up = Vector3.ProjectOnPlane(smearDir.sqrMagnitude > 0.01f ? smearDir : Vector3.up, n);
        if (up.sqrMagnitude < 0.001f)
            up = Vector3.ProjectOnPlane(Vector3.forward, n);
        up.Normalize();

        if (cellIndex != 2)
        {
            // Randomize non-directional floor/pool rotation for organic variety
            up = Quaternion.AngleAxis(Random.Range(0f, 360f), n) * up;
        }
        Vector3 right = Vector3.Cross(n, up).normalized;

        float halfW = baseRadius * Random.Range(0.85f, 1.25f);
        float halfH = cellIndex == 2 ? halfW * Random.Range(1.25f, 1.65f) : halfW;
        float alpha = Mathf.Clamp(wetColor.a * Random.Range(0.88f, 1.0f), 0.72f, 0.98f);

        _decalBatch.Put(
            pos,
            n,
            right,
            up,
            halfW,
            halfH,
            maxRadius,
            cellIndex,
            wetColor,
            alpha,
            canMerge: !isWall,
            now,
            out _);

        // Start a crawling gravity drip run on vertical walls!
        if (allowWallRun && isWall && ModConfig.WallDripRuns && baseRadius >= 0.055f)
        {
            TryStartWallRun(pos, n, baseRadius, wetColor, now);
        }
    }

    private static void TryStartWallRun(Vector3 startPos, Vector3 normal, float baseRadius, Color wetColor, float now)
    {
        if (_runs.Length == 0 || _decalBatch == null)
            return;

        Vector3 downTangent = Vector3.ProjectOnPlane(Vector3.down, normal);
        if (downTangent.sqrMagnitude < 0.1f)
            return;
        downTangent.Normalize();

        Vector3 right = Vector3.Cross(normal, downTangent).normalized;
        float halfW = Mathf.Clamp(baseRadius * 0.24f, 0.012f, 0.032f);
        float initHalfLen = 0.024f;
        float maxLen = Mathf.Clamp(baseRadius * Random.Range(3.2f, 6.0f), 0.18f, 0.68f);

        // Offset slightly off the wall to prevent z-fighting with the main splatter
        Vector3 top = startPos + normal * 0.003f + downTangent * (baseRadius * 0.35f);
        Vector3 center = top + downTangent * initHalfLen;

        // Cell 3 is vertical drip streak + rounded bottom bead; orient Up = -downTangent so bead sits at bottom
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
            alpha: 0.94f,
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
            Speed0 = Random.Range(0.08f, 0.20f),
            HalfWidth = halfW,
            SlotIndex = slotIdx,
            SlotVersion = slotVer
        };
    }

    private static void EmitConeSpray(Vector3 origin, Vector3 axis, int count, float halfAngleDeg, float speed, float oxy, bool fineMist)
    {
        if (_particleSystem == null)
            return;

        Color baseCol = ProceduralBloodAssets.SampleWetColor(oxy);

        for (int i = 0; i < count; i++)
        {
            Vector3 dir = SampleConeDirection(axis, halfAngleDeg);
            // Non-linear droplet size distribution: mostly crisp small drops, rare heavy blobs
            float r = Random.value;
            float size = fineMist
                ? Mathf.Lerp(0.014f, 0.044f, r * r)
                : Mathf.Lerp(0.018f, 0.056f, r * r * r);

            float spd = speed * Mathf.Lerp(0.45f, 1.32f, Random.value);
            var ep = new ParticleSystem.EmitParams
            {
                position = origin,
                velocity = dir * spd,
                startSize = size,
                startLifetime = Random.Range(0.32f, 0.78f),
                startColor = new Color(
                    Mathf.Clamp01(baseCol.r * Random.Range(0.88f, 1.22f)),
                    Mathf.Clamp01(baseCol.g * Random.Range(0.8f, 1.2f)),
                    Mathf.Clamp01(baseCol.b * Random.Range(0.8f, 1.2f)),
                    0.95f)
            };
            _particleSystem.Emit(ep, 1);
        }
    }

    private static void EmitGravityDrips(Vector3 origin, Vector3 normal, int count, float severity, float oxy)
    {
        if (_particleSystem == null)
            return;

        Color col = ProceduralBloodAssets.SampleWetColor(oxy * 0.65f);

        for (int i = 0; i < count; i++)
        {
            Vector3 vel = normal * Random.Range(0.04f, 0.22f) + Vector3.down * Random.Range(0.18f, 0.50f);
            var ep = new ParticleSystem.EmitParams
            {
                position = origin + new Vector3(Random.Range(-0.018f, 0.018f), 0f, Random.Range(-0.018f, 0.018f)),
                velocity = vel,
                startSize = Random.Range(0.016f, 0.032f) * Mathf.Clamp(severity, 0.8f, 1.3f),
                startLifetime = Random.Range(0.45f, 0.85f),
                startColor = col
            };
            _particleSystem.Emit(ep, 1);
        }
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
            return 0.72f;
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

        ProceduralBloodAssets.EnsureInitialized();

        _root = new GameObject("RPR_BloodSystem");
        Object.DontDestroyOnLoad(_root);

        // 1. Single shared world-space ParticleSystem (no runtime allocations)
        var psGo = new GameObject("RPR_BloodParticles");
        psGo.transform.SetParent(_root.transform, false);
        _particleSystem = psGo.AddComponent<ParticleSystem>();

        var main = _particleSystem.main;
        main.playOnAwake = false;
        main.loop = false;
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.maxParticles = _maxParticles;
        main.gravityModifier = 1.65f;
        main.startSpeed = 0f;
        main.startSize = 0.03f;
        main.startLifetime = 0.65f;

        var emission = _particleSystem.emission;
        emission.enabled = false;

        var psRenderer = psGo.GetComponent<ParticleSystemRenderer>();
        psRenderer.sharedMaterial = ProceduralBloodAssets.ParticleMaterial;
        psRenderer.shadowCastingMode = ShadowCastingMode.Off;
        psRenderer.receiveShadows = false;

        // 2. Single-draw-call batched decal mesh (puddles, smears, wall gravity runs)
        _decalBatch = new BloodDecalBatch(_root.transform, _maxDecals);

        _wounds = new ActiveWound[_maxWounds];
        _runs = new WallRun[_maxRuns];
        _woundCursor = 0;
        _runCursor = 0;
        _isInitialized = true;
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
