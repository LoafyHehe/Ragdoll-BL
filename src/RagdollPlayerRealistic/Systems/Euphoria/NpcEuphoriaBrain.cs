using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.Data;
using Il2CppSLZ.Marrow.Interaction;
using Il2CppSLZ.Marrow.PuppetMasta;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Full Euphoria active-ragdoll brain bound to an individual BONELAB NPC PuppetMaster:
/// - Directional gunshot / collision flinch &amp; wound clutching
/// - Capture-Point balance recovery &amp; procedural leg-stepping stumble
/// - Velocity-predicted Catch-Fall &amp; wall/ground arm bracing
/// - High-Fall airborne leg bicycle &amp; arm windmill
/// - Shock spasm (Fire/energy trauma) &amp; downed live Body Writhe
/// Safely tracks &amp; restores original PuppetMaster muscleWeights and ConfigurableJoint drives
/// whenever the NPC dies, freezes, crumbles, or despawns.
/// </summary>
public sealed class NpcEuphoriaBrain
{
    private sealed class TrackedBone
    {
        public int MuscleIndex;
        public Muscle Drive;
        public Muscle.Props Props;
        public Rigidbody Rb;
        public ConfigurableJoint Joint;
        public Muscle.Group Group;
        public float Mass;

        public bool Overridden;
        public float OrigWeight;
        public float OrigDamper;
        public JointDrive OrigSlerp;
        public JointDrive OrigX;
        public JointDrive OrigY;
        public bool SplitDrive;
    }

    public IntPtr PuppetPtr { get; }
    public IntPtr HealthPtr { get; }
    public PuppetMaster Puppet { get; }
    public SubBehaviourHealth Health { get; }
    public BehaviourBaseNav Nav { get; }

    public Vector3 AnchorPos => _hips?.Rb != null ? _hips.Rb.position : Vector3.zero;
    public float LastHitTime { get; private set; } = -100f;
    public bool IsReleasedDead { get; private set; }

    private readonly List<TrackedBone> _bones = new(16);
    private readonly Dictionary<int, TrackedBone> _byMuscleIdx = new(24);
    private readonly int _rayMask;
    private readonly float _seedPhase;

    // Core skeleton references
    private TrackedBone _hips;
    private TrackedBone _spine;
    private TrackedBone _chest;
    private TrackedBone _head;
    private TrackedBone _armUpperL, _armLowerL, _handL;
    private TrackedBone _armUpperR, _armLowerR, _handR;
    private TrackedBone _legUpperL, _legLowerL, _footL;
    private TrackedBone _legUpperR, _legLowerR, _footR;

    private float _totalMass = 65f;
    private float _legLength = 0.85f;
    private float _armLength = 0.64f;
    private float _scale = 1f;

    // Runtime Euphoria state
    private float _euphoriaActiveUntil;
    private float _stumbleUntil;
    private float _flinchUntil;
    private float _shockUntil;
    private float _writheUntil;
    private float _lostBalanceFor;
    private float _fallTime;
    private float _airTime;
    private float _stepClock;
    private float _flailClock;
    private float _writheClock;
    private float _nextLocoOrderTime;
    private int _stepSide = 1;
    private bool _lostBalance;

    private Vector3 _hitWorldDir;
    private Vector3 _woundLocalPos;
    private HitZone _lastHitZone = HitZone.Chest;
    private float _hitSeverity;
    private float _leftLegImpair;
    private float _rightLegImpair;

    // Smoothed arm brace/flinch goals in chest-local frame
    private Vector3 _smoothFallDir = Vector3.forward;

    private NpcEuphoriaBrain(
        PuppetMaster puppet,
        SubBehaviourHealth health,
        BehaviourBaseNav nav,
        int rayMask)
    {
        Puppet = puppet;
        PuppetPtr = ((Il2CppObjectBase)puppet).Pointer;
        Health = health;
        HealthPtr = health != null ? ((Il2CppObjectBase)health).Pointer : IntPtr.Zero;
        Nav = nav;
        _rayMask = rayMask;
        _seedPhase = (Mathf.Abs(puppet.GetInstanceID()) % 100) * 0.17f;
    }

    public static NpcEuphoriaBrain TryCreate(PuppetMaster puppet)
    {
        if (puppet == null || !puppet.initiated || !puppet.isActiveAndEnabled)
            return null;

        var muscles = puppet.muscles;
        if (muscles == null || muscles.Length < 8)
            return null;

        BehaviourBaseNav nav = null;
        var behaviours = puppet.behaviours;
        if (behaviours != null)
        {
            for (int i = 0; i < behaviours.Length; i++)
            {
                if (behaviours[i] == null) continue;
                var candidate = behaviours[i].TryCast<BehaviourBaseNav>();
                if (candidate != null)
                {
                    nav = candidate;
                    break;
                }
            }
        }

        SubBehaviourHealth health = nav != null ? nav.health : null;

        int npcLayer = -1;
        for (int i = 0; i < muscles.Length; i++)
        {
            Muscle m = muscles[i];
            if (m != null && m.transform != null)
            {
                npcLayer = m.transform.gameObject.layer;
                break;
            }
        }

        int mask = ~(1 << 2); // exclude Ignore Raycast
        int playerLayer = LayerMask.NameToLayer("Player");
        if (playerLayer >= 0) mask &= ~(1 << playerLayer);
        int noCollide = LayerMask.NameToLayer("NoCollide");
        if (noCollide >= 0) mask &= ~(1 << noCollide);
        if (npcLayer >= 0 && npcLayer != 0) mask &= ~(1 << npcLayer);

        var brain = new NpcEuphoriaBrain(puppet, health, nav, mask);
        if (!brain.BindSkeleton(muscles))
            return null;

        return brain;
    }

    private bool BindSkeleton(Il2CppReferenceArray<Muscle> muscles)
    {
        Vector3 rootRight = Puppet.targetRoot != null ? Puppet.targetRoot.right : Vector3.right;
        Vector3 pelvisRef = Vector3.zero;

        float totalMass = 0f;
        for (int i = 0; i < muscles.Length; i++)
        {
            Muscle m = muscles[i];
            if (m == null || m.transform == null || m.props == null)
                continue;

            if (m.props.group == Muscle.Group.Prop || m.props.group == Muscle.Group.Tail)
                continue;

            Rigidbody rb = m.transform.GetComponent<Rigidbody>();
            if (rb == null)
                continue;

            ConfigurableJoint cj = (m.marrowJoint != null && m.marrowJoint._configurableJoint != null)
                ? m.marrowJoint._configurableJoint
                : m.transform.GetComponent<ConfigurableJoint>();

            var tb = new TrackedBone
            {
                MuscleIndex = i,
                Drive = m,
                Props = m.props,
                Rb = rb,
                Joint = cj,
                Group = m.props.group,
                Mass = Mathf.Max(rb.mass, 0.25f)
            };

            totalMass += tb.Mass;
            _bones.Add(tb);
            _byMuscleIdx[i] = tb;

            if (tb.Group == Muscle.Group.Hips && _hips == null)
            {
                _hips = tb;
                pelvisRef = rb.position;
            }
        }

        if (_hips == null || _bones.Count < 6)
            return false;

        _totalMass = Mathf.Max(totalMass, 25f);
        if (Puppet.targetRoot != null)
            rootRight = Puppet.targetRoot.right;

        // Assign lateral limbs cleanly by side relative to pelvis & group
        for (int i = 0; i < _bones.Count; i++)
        {
            TrackedBone b = _bones[i];
            Vector3 refPos = b.Drive.target != null ? b.Drive.target.position : b.Rb.position;
            float sideDot = Vector3.Dot(refPos - pelvisRef, rootRight);
            string bName = (b.Drive.transform.name ?? string.Empty).ToLowerInvariant();
            bool isLeft = bName.Contains("lf") || bName.Contains("left") || bName.Contains("_l")
                || (!bName.Contains("rt") && !bName.Contains("right") && !bName.Contains("_r") && sideDot < 0f);

            switch (b.Group)
            {
                case Muscle.Group.Spine:
                    if (_spine == null) _spine = b;
                    _chest = b; // topmost spine becomes chest
                    break;
                case Muscle.Group.Head:
                    _head = b;
                    break;
                case Muscle.Group.Arm:
                    if (isLeft)
                    {
                        if (_armUpperL == null) _armUpperL = b;
                        else _armLowerL = b;
                    }
                    else
                    {
                        if (_armUpperR == null) _armUpperR = b;
                        else _armLowerR = b;
                    }
                    break;
                case Muscle.Group.Hand:
                    if (isLeft) _handL = b;
                    else _handR = b;
                    break;
                case Muscle.Group.Leg:
                    if (isLeft)
                    {
                        if (_legUpperL == null) _legUpperL = b;
                        else _legLowerL = b;
                    }
                    else
                    {
                        if (_legUpperR == null) _legUpperR = b;
                        else _legLowerR = b;
                    }
                    break;
                case Muscle.Group.Foot:
                    if (isLeft) _footL = b;
                    else _footR = b;
                    break;
            }
        }

        if (_chest == null) _chest = _spine ?? _hips;

        // Estimate anatomical limb lengths for scale-accurate IK
        if (_hips != null && (_footL != null || _legLowerL != null))
        {
            Vector3 footP = (_footL ?? _legLowerL).Rb.position;
            _legLength = Mathf.Clamp(Mathf.Abs(_hips.Rb.position.y - footP.y), 0.50f, 1.40f);
        }
        _scale = Mathf.Clamp(_legLength / 0.85f, 0.65f, 1.65f);
        _armLength = 0.64f * _scale;

        return _legUpperL != null || _legUpperR != null || _armUpperL != null || _armUpperR != null;
    }

    public bool IsStillValid()
    {
        if (Puppet == null || !Puppet.isActiveAndEnabled || !Puppet.initiated)
            return false;

        if (_hips?.Rb == null)
            return false;

        var muscles = Puppet.muscles;
        if (muscles == null || muscles.Length < 8)
            return false;

        return true;
    }

    public void OnDamaged(int muscleIndex, Attack attack, float damageDelta)
    {
        if (attack == null || IsDeadOrInactive())
            return;

        float now = Time.time;
        LastHitTime = now;

        TrackedBone hitBone = _byMuscleIdx.TryGetValue(muscleIndex, out var b) ? b : _chest;
        HitZone zone = ClassifyZone(hitBone);
        _lastHitZone = zone;

        Vector3 origin = IsFinite(attack.origin) ? attack.origin : hitBone.Rb.position;
        Vector3 dir = IsFinite(attack.direction) && attack.direction.sqrMagnitude > 0.001f
            ? attack.direction.normalized
            : (IsFinite(attack.normal) && attack.normal.sqrMagnitude > 0.001f ? -attack.normal.normalized : -_chest.Rb.transform.forward);

        float rawDmg = Mathf.Max(damageDelta, attack.damage);
        float sev = Mathf.Clamp(rawDmg / 14f, 0.45f, 2.2f);
        _hitSeverity = sev;
        _hitWorldDir = dir;

        Transform chestTr = _chest.Rb.transform;
        _woundLocalPos = chestTr.InverseTransformPoint(origin);

        // Emit Quest-optimized NPC blood!
        if (ModConfig.BloodEnabled && ModConfig.NpcBloodEnabled)
        {
            AttackType at = attack.attackType;
            string tName = at.ToString();
            bool isPiercing = at == AttackType.Piercing || at == AttackType.Stabbing || at == AttackType.Slicing;
            Vector3 hitNormal = IsFinite(attack.normal) && attack.normal.sqrMagnitude > 0.001f ? attack.normal.normalized : -dir;
            BloodSystem.RegisterNpcHitBlood(
                hitBone.Rb.transform,
                zone,
                origin,
                hitNormal,
                dir,
                attack.collider,
                Mathf.Clamp(rawDmg * 10f, 8f, 36f),
                tName,
                allowExitWound: isPiercing);
        }

        // Trigger Euphoria reaction suite
        float reactionWindow = Mathf.Clamp(1.8f + sev * 1.1f, 1.8f, 4.8f);
        _euphoriaActiveUntil = Mathf.Max(_euphoriaActiveUntil, now + reactionWindow);

        if (ModConfig.NpcEuphoriaFlinch)
            _flinchUntil = Mathf.Max(_flinchUntil, now + Mathf.Clamp(0.55f + sev * 0.30f, 0.55f, 1.45f));

        if (ModConfig.NpcEuphoriaStumble)
            _stumbleUntil = Mathf.Max(_stumbleUntil, now + Mathf.Clamp(1.25f + sev * 0.85f, 1.25f, 3.4f));

        if (ModConfig.NpcEuphoriaShock && attack.attackType == AttackType.Fire && sev >= 0.7f)
            _shockUntil = Mathf.Max(_shockUntil, now + 1.9f);

        if (ModConfig.NpcEuphoriaWrithe)
            _writheUntil = Mathf.Max(_writheUntil, now + 3.2f);

        // Physical ballistic whip on hit bone + upper spine
        if (!hitBone.Rb.isKinematic)
        {
            float impulse = Mathf.Clamp(sev * 2.1f, 0.8f, 4.6f);
            hitBone.Rb.AddForceAtPosition(dir * impulse, origin, ForceMode.Impulse);
        }

        // Leg buckle impairment on leg/foot shots
        if (zone == HitZone.LeftLeg)
            _leftLegImpair = Mathf.Clamp01(_leftLegImpair + 0.55f * sev);
        else if (zone == HitZone.RightLeg)
            _rightLegImpair = Mathf.Clamp01(_rightLegImpair + 0.55f * sev);

        // Critical head/chest blast immediately destabilizes posture into catch-fall if severe
        if ((zone == HitZone.Head || zone == HitZone.Chest) && sev >= 1.45f && _hips?.Rb != null && !_hips.Rb.isKinematic)
        {
            _hips.Rb.AddForce(dir * (1.8f * sev) + Vector3.up * 0.35f, ForceMode.Impulse);
        }
    }

    public void OnPhysicalCollision(int muscleIndex, Vector3 relVel, float speed)
    {
        if (IsDeadOrInactive() || speed < 2.2f)
            return;

        TrackedBone bone = _byMuscleIdx.TryGetValue(muscleIndex, out var b) ? b : _chest;
        if (bone.Group == Muscle.Group.Foot && speed < 4.5f)
            return; // Ignore normal footsteps / gentle ground contacts

        float now = Time.time;
        LastHitTime = now;

        float sev = Mathf.Clamp((speed - 2.0f) / 4.0f, 0.35f, 1.8f);
        _hitSeverity = Mathf.Max(_hitSeverity, sev);
        _hitWorldDir = relVel.sqrMagnitude > 0.01f ? relVel.normalized : -_chest.Rb.transform.forward;
        _lastHitZone = ClassifyZone(bone);

        float dur = Mathf.Clamp(1.3f + sev * 0.8f, 1.3f, 3.2f);
        _euphoriaActiveUntil = Mathf.Max(_euphoriaActiveUntil, now + dur);

        if (ModConfig.NpcEuphoriaFlinch)
            _flinchUntil = Mathf.Max(_flinchUntil, now + 0.65f);
        if (ModConfig.NpcEuphoriaStumble)
            _stumbleUntil = Mathf.Max(_stumbleUntil, now + 1.8f);
    }

    public void Step(float dt)
    {
        if (dt <= 0.0001f || dt > 0.1f)
            return;

        if (IsDeadOrInactive())
        {
            ReleaseAllOverrides(alive: false);
            IsReleasedDead = true;
            return;
        }

        // Decay leg impairments gradually if alive
        _leftLegImpair = Mathf.Max(0f, _leftLegImpair - dt * 0.14f);
        _rightLegImpair = Mathf.Max(0f, _rightLegImpair - dt * 0.14f);

        float now = Time.time;
        bool isFallenLoco = Nav != null && Nav.locoState == BehaviourBaseNav.LocoState.Fallen;

        // Check passive airborne / tilt even without recent gunshot so NPCs pushed off ledges still catch-fall!
        Vector3 hipsPos = _hips.Rb.position;
        Vector3 chestUp = _chest.Rb.transform.up;
        float tiltDeg = Vector3.Angle(chestUp, Vector3.up);
        bool tilted = tiltDeg > 34f;
        bool hasGround = Physics.Raycast(hipsPos + Vector3.up * (0.15f * _scale), Vector3.down, out RaycastHit groundHit, 2.5f * _legLength, _rayMask, QueryTriggerInteraction.Ignore);
        float groundY = hasGround ? groundHit.point.y : (hipsPos.y - 2.2f * _legLength);
        float hipHeight = hipsPos.y - groundY;
        bool airborneHigh = !hasGround || hipHeight > 1.38f * _legLength;

        if (airborneHigh || tilted || isFallenLoco)
            _euphoriaActiveUntil = Mathf.Max(_euphoriaActiveUntil, now + 0.45f);

        if (now > _euphoriaActiveUntil && _leftLegImpair < 0.1f && _rightLegImpair < 0.1f)
        {
            _lostBalance = false;
            _lostBalanceFor = 0f;
            _fallTime = 0f;
            _airTime = 0f;
            ReleaseAllOverrides(alive: true);
            return;
        }

        // Compute whole-body CoM and velocity
        ComputeCoM(out Vector3 com, out Vector3 comVel);
        Vector3 flatVel = Vector3.ProjectOnPlane(comVel, Vector3.up);

        if (airborneHigh) _airTime += dt;
        else _airTime = 0f;

        if (tiltDeg > 50f || isFallenLoco || (_leftLegImpair > 0.7f && _rightLegImpair > 0.7f))
        {
            _lostBalanceFor += dt;
            if (_lostBalanceFor > 0.22f || tiltDeg > 64f || isFallenLoco)
                _lostBalance = true;
        }
        else if (tiltDeg < 26f && !airborneHigh && flatVel.magnitude < 1.2f)
        {
            _lostBalanceFor = 0f;
            _lostBalance = false;
        }

        if (_lostBalance && Nav != null && now >= _nextLocoOrderTime && Nav.locoState != BehaviourBaseNav.LocoState.Fallen && !airborneHigh)
        {
            _nextLocoOrderTime = now + 0.35f;
            try { Nav.SwitchLocoState(BehaviourBaseNav.LocoState.Fallen, 0.55f, true); } catch { }
        }

        // Reset target muscle scales before applying active behavior mix
        if (_shockUntil > now && ModConfig.NpcEuphoriaShock)
        {
            RunShockSpasm(dt, now);
        }
        else if (airborneHigh && _airTime > 0.12f && comVel.y < -1.8f && ModConfig.NpcEuphoriaCatchFall)
        {
            _fallTime += dt;
            RunHighFall(dt, comVel);
        }
        else if (_lostBalance)
        {
            _fallTime += dt;
            if (hipHeight > 0.42f * _legLength && ModConfig.NpcEuphoriaCatchFall)
            {
                RunCatchFallAndBrace(dt, groundY, comVel);
            }
            else if (ModConfig.NpcEuphoriaWrithe && now < _writheUntil)
            {
                RunDownedBodyWrithe(dt, now);
            }
            else
            {
                // Relaxed grounded collapse while keeping subtle protective neck tone
                ApplyLimbWeights(torsoScale: 0.10f, headScale: 0.30f, armLScale: 0.16f, armRScale: 0.16f, legLScale: 0.08f, legRScale: 0.08f);
            }
        }
        else
        {
            _fallTime = 0f;
            RunStumbleAndFlinch(dt, now, com, comVel, groundY, tiltDeg);
        }
    }

    private void RunStumbleAndFlinch(float dt, float now, Vector3 com, Vector3 comVel, float groundY, float tiltDeg)
    {
        float weightTorso = 0.48f;
        float weightArmL = 0.55f;
        float weightArmR = 0.55f;
        float weightLegL = Mathf.Lerp(0.68f, 0.14f, _leftLegImpair);
        float weightLegR = Mathf.Lerp(0.68f, 0.14f, _rightLegImpair);

        if (now < _flinchUntil && ModConfig.NpcEuphoriaFlinch)
        {
            weightTorso = 0.34f;
            weightArmL = 0.78f;
            weightArmR = 0.78f;
        }

        ApplyLimbWeights(weightTorso, headScale: 0.55f, weightArmL, weightArmR, weightLegL, weightLegR);

        // Capture-Point upright torso support & active stumbling steps
        if (ModConfig.NpcEuphoriaStumble && now < _stumbleUntil)
        {
            float h = Mathf.Max(com.y - groundY, 0.45f * _legLength);
            Vector3 cp = new Vector3(com.x, groundY, com.z)
                       + Vector3.ProjectOnPlane(comVel, Vector3.up) * Mathf.Sqrt(h / 9.81f);

            // Slight upright pelvic/chest spring so NPC leans into stumble instead of stiffly snapping
            Vector3 leanFwd = Vector3.ProjectOnPlane(comVel, Vector3.up);
            Vector3 desiredUp = (Vector3.up + leanFwd * 0.22f).normalized;
            ApplyTorqueAlign(_chest.Rb, _chest.Rb.transform.up, desiredUp, _totalMass * 1.9f * _scale, _totalMass * 0.32f);

            // Active alternating leg swing toward the Capture Point
            _stepClock += dt * Mathf.Clamp(7.5f + leanFwd.magnitude * 2.4f, 7.5f, 13.5f);
            if (_stepClock > Mathf.PI)
            {
                _stepClock -= Mathf.PI;
                _stepSide = -_stepSide;
            }

            float swingSin = Mathf.Sin(_stepClock);
            float swingCos = Mathf.Cos(_stepClock);
            Vector3 right = _hips.Rb.transform.right;

            Vector3 stepAnchorL = cp - right * (0.14f * _scale);
            Vector3 stepAnchorR = cp + right * (0.14f * _scale);

            if (_stepSide < 0 && _leftLegImpair < 0.75f)
            {
                DriveStepLeg(_legUpperL, _legLowerL, _footL, stepAnchorL, swingSin, swingCos, dt);
            }
            else if (_stepSide > 0 && _rightLegImpair < 0.75f)
            {
                DriveStepLeg(_legUpperR, _legLowerR, _footR, stepAnchorR, swingSin, swingCos, dt);
            }
        }

        // Directional Hit Flinch & Wound Clutch
        if (now < _flinchUntil && ModConfig.NpcEuphoriaFlinch)
        {
            float flinchFade = Mathf.Clamp01((_flinchUntil - now) / 0.7f);
            Vector3 chestUp = _chest.Rb.transform.up;
            Vector3 whipTilt = (chestUp + _hitWorldDir * (0.45f * flinchFade)).normalized;
            ApplyTorqueAlign(_chest.Rb, chestUp, whipTilt, _totalMass * 1.45f * _scale, _totalMass * 0.22f);

            if (_head != null && _lastHitZone == HitZone.Head)
            {
                ApplyTorqueAlign(_head.Rb, _head.Rb.transform.up, (_head.Rb.transform.up + _hitWorldDir * 0.75f).normalized, _totalMass * 0.45f, _totalMass * 0.08f);
            }

            // Reach nursing arm toward wound on chest/stomach/arm, or raise defensive guard!
            Vector3 woundWorld = _chest.Rb.transform.TransformPoint(_woundLocalPos);
            if (_lastHitZone == HitZone.LeftArm || _lastHitZone == HitZone.Chest || _lastHitZone == HitZone.Pelvis)
            {
                DriveHandToward(_armUpperR, _armLowerR, _handR, woundWorld, 0.85f * flinchFade, dt);
            }
            if (_lastHitZone == HitZone.RightArm || _lastHitZone == HitZone.Head || _lastHitZone == HitZone.Chest)
            {
                Vector3 guardTarget = _head != null && _lastHitZone == HitZone.Head
                    ? _head.Rb.position + _chest.Rb.transform.forward * (0.14f * _scale)
                    : woundWorld;
                DriveHandToward(_armUpperL, _armLowerL, _handL, guardTarget, 0.85f * flinchFade, dt);
            }
        }
    }

    private void RunCatchFallAndBrace(float dt, float groundY, Vector3 comVel)
    {
        // Limp legs so body folds realistically while arms actively try to catch ground/wall!
        ApplyLimbWeights(torsoScale: 0.22f, headScale: 0.65f, armLScale: 0.82f, armRScale: 0.82f, legLScale: 0.12f, legRScale: 0.12f);

        Vector3 chestPos = _chest.Rb.position;
        Vector3 chestUp = _chest.Rb.transform.up;
        Vector3 flatUp = Vector3.ProjectOnPlane(chestUp, Vector3.up);
        Vector3 rawDir = (Vector3.ProjectOnPlane(comVel, Vector3.up) * 0.45f + flatUp * 1.2f);
        if (rawDir.sqrMagnitude > 0.01f)
            _smoothFallDir = Vector3.Slerp(_smoothFallDir, rawDir.normalized, Mathf.Clamp01(dt * 10f));

        Vector3 castDir = (comVel.sqrMagnitude > 0.4f ? comVel.normalized : (Vector3.down + _smoothFallDir * 0.5f).normalized);
        Vector3 braceCenter = chestPos + _smoothFallDir * (0.38f * _armLength) + Vector3.down * (0.45f * _armLength);
        braceCenter.y = Mathf.Max(groundY + 0.04f * _scale, braceCenter.y);

        if (Physics.SphereCast(chestPos, 0.12f * _scale, castDir, out RaycastHit hit, 1.05f * _armLength, _rayMask, QueryTriggerInteraction.Ignore))
        {
            braceCenter = hit.point + hit.normal * (0.04f * _scale);
        }

        Vector3 side = Vector3.Cross(Vector3.up, _smoothFallDir).normalized;
        if (side.sqrMagnitude < 0.01f) side = _chest.Rb.transform.right;

        DriveHandToward(_armUpperL, _armLowerL, _handL, braceCenter - side * (0.24f * _scale), 0.95f, dt);
        DriveHandToward(_armUpperR, _armLowerR, _handR, braceCenter + side * (0.24f * _scale), 0.95f, dt);

        // Tuck chin away from predicted ground impact
        if (_head != null)
        {
            Vector3 chinUp = (chestUp + Vector3.up * 0.55f - _smoothFallDir * 0.45f).normalized;
            ApplyTorqueAlign(_head.Rb, _head.Rb.transform.up, chinUp, _totalMass * 0.50f, _totalMass * 0.09f);
        }
    }

    private void RunHighFall(float dt, Vector3 comVel)
    {
        ApplyLimbWeights(torsoScale: 0.25f, headScale: 0.55f, armLScale: 0.78f, armRScale: 0.78f, legLScale: 0.45f, legRScale: 0.45f);
        _flailClock += dt;

        Transform chestTr = _chest.Rb.transform;
        float t = _flailClock * 9.5f + _seedPhase;
        Vector3 lGoal = chestTr.position + chestTr.right * (-0.52f * _armLength) + chestTr.up * (0.20f + 0.48f * Mathf.Sin(t)) * _armLength + chestTr.forward * (0.35f * Mathf.Cos(t)) * _armLength;
        Vector3 rGoal = chestTr.position + chestTr.right * (0.52f * _armLength) + chestTr.up * (0.20f + 0.48f * Mathf.Sin(t + 2.4f)) * _armLength + chestTr.forward * (0.35f * Mathf.Cos(t + 2.4f)) * _armLength;

        DriveHandToward(_armUpperL, _armLowerL, _handL, lGoal, 0.85f, dt);
        DriveHandToward(_armUpperR, _armLowerR, _handR, rGoal, 0.85f, dt);

        // Leg bicycle pedaling in midair
        float legPhase = _flailClock * 8.2f + _seedPhase;
        Vector3 hipPos = _hips.Rb.position;
        Vector3 fwd = _hips.Rb.transform.forward;
        Vector3 lFoot = hipPos - Vector3.up * ((0.74f - 0.16f * Mathf.Cos(legPhase)) * _legLength) + fwd * (0.38f * Mathf.Sin(legPhase) * _legLength) - _hips.Rb.transform.right * (0.14f * _scale);
        Vector3 rFoot = hipPos - Vector3.up * ((0.74f - 0.16f * Mathf.Cos(legPhase + Mathf.PI)) * _legLength) + fwd * (0.38f * Mathf.Sin(legPhase + Mathf.PI) * _legLength) + _hips.Rb.transform.right * (0.14f * _scale);

        DriveFootToward(_legUpperL, _legLowerL, _footL, lFoot, 0.65f, dt);
        DriveFootToward(_legUpperR, _legLowerR, _footR, rFoot, 0.65f, dt);
    }

    private void RunShockSpasm(float dt, float now)
    {
        ApplyLimbWeights(torsoScale: 0.40f, headScale: 0.45f, armLScale: 0.62f, armRScale: 0.62f, legLScale: 0.38f, legRScale: 0.38f);
        float osc = Mathf.Sin(now * 18.5f * Mathf.PI * 2f + _seedPhase);
        Vector3 torqueAxis = _chest.Rb.transform.right;
        if (!_chest.Rb.isKinematic)
            _chest.Rb.AddTorque(torqueAxis * (osc * _totalMass * 1.15f), ForceMode.Force);
        if (_armLowerL?.Rb != null && !_armLowerL.Rb.isKinematic)
            _armLowerL.Rb.AddForce(_chest.Rb.transform.up * (osc * _totalMass * 0.45f), ForceMode.Force);
        if (_armLowerR?.Rb != null && !_armLowerR.Rb.isKinematic)
            _armLowerR.Rb.AddForce(_chest.Rb.transform.up * (-osc * _totalMass * 0.45f), ForceMode.Force);
    }

    private void RunDownedBodyWrithe(float dt, float now)
    {
        ApplyLimbWeights(torsoScale: 0.20f, headScale: 0.42f, armLScale: 0.68f, armRScale: 0.68f, legLScale: 0.22f, legRScale: 0.22f);
        _writheClock += dt;

        float curl = Mathf.Sin(_writheClock * 3.1f + _seedPhase);
        Vector3 woundWorld = _chest.Rb.transform.TransformPoint(_woundLocalPos);
        DriveHandToward(_armUpperL, _armLowerL, _handL, woundWorld, 0.72f, dt);

        Vector3 reachOther = _chest.Rb.position + _chest.Rb.transform.right * (0.36f * _armLength) + _chest.Rb.transform.forward * (0.28f * _armLength * curl);
        DriveHandToward(_armUpperR, _armLowerR, _handR, reachOther, 0.55f, dt);

        if (!_chest.Rb.isKinematic)
            _chest.Rb.AddTorque(_chest.Rb.transform.right * (curl * _totalMass * 0.55f), ForceMode.Force);
    }

    private void DriveStepLeg(TrackedBone upper, TrackedBone lower, TrackedBone foot, Vector3 targetPos, float swingSin, float swingCos, float dt)
    {
        Vector3 liftTarget = targetPos + Vector3.up * (Mathf.Max(0f, swingSin) * 0.24f * _legLength);
        DriveFootToward(upper, lower, foot, liftTarget, 0.78f, dt);
    }

    private void DriveFootToward(TrackedBone upper, TrackedBone lower, TrackedBone foot, Vector3 goal, float effort, float dt)
    {
        TrackedBone tip = foot ?? lower;
        if (tip?.Rb == null || tip.Rb.isKinematic)
            return;

        Vector3 err = goal - tip.Rb.position;
        float maxDist = 0.65f * _legLength;
        if (err.magnitude > maxDist)
            err = err.normalized * maxDist;

        Vector3 vel = tip.Rb.velocity - _hips.Rb.velocity;
        float fMag = _totalMass * 0.42f * effort;
        Vector3 f = Vector3.ClampMagnitude(err * (fMag * 18f) - vel * (fMag * 1.4f), fMag * 9.5f);
        tip.Rb.AddForce(f, ForceMode.Force);
        if (lower?.Rb != null && lower != tip && !lower.Rb.isKinematic)
            lower.Rb.AddForce(_hips.Rb.transform.forward * (fMag * 1.4f), ForceMode.Force);
    }

    private void DriveHandToward(TrackedBone upper, TrackedBone lower, TrackedBone hand, Vector3 goal, float effort, float dt)
    {
        TrackedBone tip = hand ?? lower;
        if (tip?.Rb == null || tip.Rb.isKinematic)
            return;

        Vector3 shoulder = upper?.Rb != null ? upper.Rb.position : _chest.Rb.position;
        Vector3 toGoal = goal - shoulder;
        float maxReach = _armLength * 0.98f;
        if (toGoal.magnitude > maxReach)
            goal = shoulder + toGoal.normalized * maxReach;

        Vector3 err = goal - tip.Rb.position;
        Vector3 relVel = tip.Rb.velocity - _chest.Rb.velocity;
        float scaleMass = tip.Mass + (lower?.Mass ?? 1f) * 0.5f;
        Vector3 force = err * (160f * scaleMass * effort) - relVel * (22f * scaleMass * effort);
        force = Vector3.ClampMagnitude(force, _totalMass * 2.2f * effort);

        tip.Rb.AddForce(force, ForceMode.Force);
        if (!_chest.Rb.isKinematic)
            _chest.Rb.AddForceAtPosition(-force * 0.35f, shoulder, ForceMode.Force);
    }

    private static void ApplyTorqueAlign(Rigidbody rb, Vector3 curAxis, Vector3 targetAxis, float gain, float damper)
    {
        if (rb == null || rb.isKinematic)
            return;

        Vector3 cross = Vector3.Cross(curAxis, targetAxis);
        Vector3 torque = cross * gain - rb.angularVelocity * damper;
        rb.AddTorque(Vector3.ClampMagnitude(torque, gain * 1.8f), ForceMode.Force);
    }

    private void ApplyLimbWeights(float torsoScale, float headScale, float armLScale, float armRScale, float legLScale, float legRScale)
    {
        if (Puppet.isFrozen || Puppet.activeMode != PuppetMaster.Mode.Active || Puppet.isKilling)
        {
            ReleaseAllOverrides(alive: true);
            return;
        }

        if (!Puppet.angularLimitsEnabled)
            Puppet.SetAngularLimits(true);

        for (int i = 0; i < _bones.Count; i++)
        {
            TrackedBone b = _bones[i];
            float targetScale = 1f;
            if (b == _hips || b == _spine || b == _chest) targetScale = torsoScale;
            else if (b == _head) targetScale = headScale;
            else if (b == _armUpperL || b == _armLowerL || b == _handL) targetScale = armLScale;
            else if (b == _armUpperR || b == _armLowerR || b == _handR) targetScale = armRScale;
            else if (b == _legUpperL || b == _legLowerL || b == _footL) targetScale = legLScale;
            else if (b == _legUpperR || b == _legLowerR || b == _footR) targetScale = legRScale;

            WriteBoneOverride(b, Mathf.Clamp01(targetScale));
        }
    }

    private static void WriteBoneOverride(TrackedBone b, float scale)
    {
        if (b.Props == null)
            return;

        if (!b.Overridden)
        {
            b.Overridden = true;
            b.OrigWeight = b.Props.muscleWeight;
            b.OrigDamper = b.Props.muscleDamper;
            if (b.Joint != null)
            {
                b.SplitDrive = b.Joint.rotationDriveMode == RotationDriveMode.XYAndZ;
                if (b.SplitDrive)
                {
                    b.OrigX = b.Joint.angularXDrive;
                    b.OrigY = b.Joint.angularYZDrive;
                }
                else
                {
                    b.OrigSlerp = b.Joint.slerpDrive;
                }
            }
        }

        b.Props.muscleWeight = Mathf.Max(0.02f, b.OrigWeight * scale);
        b.Props.muscleDamper = Mathf.Max(0.2f, b.OrigDamper * Mathf.Lerp(0.4f, 1.0f, scale));

        if (b.Joint != null)
        {
            if (b.SplitDrive)
            {
                JointDrive jd = b.OrigX;
                jd.positionSpring = b.OrigX.positionSpring * scale;
                jd.positionDamper = b.OrigX.positionDamper * Mathf.Lerp(0.35f, 1.0f, scale);
                b.Joint.angularXDrive = jd;

                JointDrive jdY = b.OrigY;
                jdY.positionSpring = b.OrigY.positionSpring * scale;
                jdY.positionDamper = b.OrigY.positionDamper * Mathf.Lerp(0.35f, 1.0f, scale);
                b.Joint.angularYZDrive = jdY;
            }
            else
            {
                JointDrive jd = b.OrigSlerp;
                jd.positionSpring = b.OrigSlerp.positionSpring * scale;
                jd.positionDamper = b.OrigSlerp.positionDamper * Mathf.Lerp(0.35f, 1.0f, scale);
                b.Joint.slerpDrive = jd;
            }
        }
    }

    public void ReleaseAllOverrides(bool alive)
    {
        for (int i = 0; i < _bones.Count; i++)
        {
            TrackedBone b = _bones[i];
            if (!b.Overridden)
                continue;

            b.Overridden = false;
            if (b.Props != null)
            {
                b.Props.muscleWeight = b.OrigWeight;
                b.Props.muscleDamper = b.OrigDamper;
            }

            if (alive && b.Joint != null)
            {
                if (b.SplitDrive)
                {
                    b.Joint.angularXDrive = b.OrigX;
                    b.Joint.angularYZDrive = b.OrigY;
                }
                else
                {
                    b.Joint.slerpDrive = b.OrigSlerp;
                }
            }
        }
    }

    private void ComputeCoM(out Vector3 com, out Vector3 vel)
    {
        Vector3 pSum = Vector3.zero;
        Vector3 vSum = Vector3.zero;
        float mSum = 0f;

        for (int i = 0; i < _bones.Count; i++)
        {
            Rigidbody rb = _bones[i].Rb;
            if (rb == null) continue;
            float m = _bones[i].Mass;
            pSum += rb.worldCenterOfMass * m;
            vSum += rb.velocity * m;
            mSum += m;
        }

        if (mSum > 0.01f)
        {
            com = pSum / mSum;
            vel = vSum / mSum;
        }
        else
        {
            com = _hips.Rb.position;
            vel = _hips.Rb.velocity;
        }
    }

    private HitZone ClassifyZone(TrackedBone b)
    {
        if (b == null) return HitZone.Chest;
        if (b == _head) return HitZone.Head;
        if (b == _hips) return HitZone.Pelvis;
        if (b == _armUpperL || b == _armLowerL || b == _handL) return HitZone.LeftArm;
        if (b == _armUpperR || b == _armLowerR || b == _handR) return HitZone.RightArm;
        if (b == _legUpperL || b == _legLowerL || b == _footL) return HitZone.LeftLeg;
        if (b == _legUpperR || b == _legLowerR || b == _footR) return HitZone.RightLeg;
        return HitZone.Chest;
    }

    private bool IsDeadOrInactive()
    {
        if (Puppet == null || !Puppet.isActiveAndEnabled)
            return true;

        if (Puppet.isDead || Puppet.isKilling || Puppet.state != PuppetMaster.State.Alive)
            return true;

        if (Health != null && Health.cur_hp <= 0f)
            return true;

        return false;
    }

    private static bool IsFinite(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }
}
