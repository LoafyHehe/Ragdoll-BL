using System;
using Il2CppSLZ.Marrow;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Purely procedural Inverse Kinematics (IK) stumble, dynamic capture-point stepping,
/// terrain-raycast foot placement, knee-buckle pelvis solver, windmill balance arms IK,
/// and asymmetric injured-leg limp IK for BONELAB Humanoid avatars.
/// Runs in OnLateUpdate() after Animator/HeptaRig so leg &amp; arm targets never get
/// overridden by baked animations, while remaining 100% additive/non-blocking to native crouch.
/// </summary>
public static class ProceduralStumbleIK
{
    private static RigManager _cachedRig;
    private static Animator _animator;
    private static int _worldRaycastMask = ~0;

    // Cached Humanoid skeleton transforms (resolved once per avatar)
    private static Transform _hips;
    private static Transform _spine;
    private static Transform _chest;
    private static Transform _head;
    private static Transform _lUpperLeg;
    private static Transform _lLowerLeg;
    private static Transform _lFoot;
    private static Transform _rUpperLeg;
    private static Transform _rLowerLeg;
    private static Transform _rFoot;
    private static Transform _lUpperArm;
    private static Transform _lLowerArm;
    private static Transform _lHand;
    private static Transform _rUpperArm;
    private static Transform _rLowerArm;
    private static Transform _rHand;
    private static bool _hasValidLegs;
    private static bool _hasValidArms;
    private static float _restLegLength = 0.86f;

    // Active stumble IK state
    private static bool _stumbleActive;
    private static bool _briefTripMode;
    private static float _stumbleDuration = 2.0f;
    private static float _stumbleElapsed;
    private static Vector3 _stumbleDir = Vector3.back;
    private static float _lateralSign = 1f;
    private static float _blendWeight;
    private static float _targetBlendWeight;

    // Capture-point dynamic foot state
    private static bool _feetInitialized;
    private static Vector3 _leftFootPos;
    private static Vector3 _rightFootPos;
    private static Vector3 _leftFootNormal = Vector3.up;
    private static Vector3 _rightFootNormal = Vector3.up;
    private static int _swingLeg = -1; // -1 none, 0 left, 1 right
    private static float _swingProgress = 1f;
    private static float _swingDuration = 0.22f;
    private static float _swingHeight = 0.14f;
    private static Vector3 _swingStartPos;
    private static Vector3 _swingTargetPos;
    private static Vector3 _swingTargetNormal = Vector3.up;
    private static int _pendingFootPlantEvent = -1;
    private static float _armFlailPhase;
    private static float _limpCycle;

    public static bool IsActive => _stumbleActive || _blendWeight > 0.002f;

    public static void Reset()
    {
        _stumbleActive = false;
        _briefTripMode = false;
        _stumbleElapsed = 0f;
        _blendWeight = 0f;
        _targetBlendWeight = 0f;
        _feetInitialized = false;
        _swingLeg = -1;
        _swingProgress = 1f;
        _pendingFootPlantEvent = -1;
        ClearBoneCache();
    }

    public static void Begin(
        RigManager rig,
        Vector3 stumbleDir,
        float lateralSign,
        float duration,
        bool isBriefLegStumble)
    {
        EnsureBound(rig);

        Vector3 flat = Vector3.ProjectOnPlane(stumbleDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.001f ? flat.normalized : Vector3.back;
        _lateralSign = lateralSign >= 0f ? 1f : -1f;
        _stumbleDuration = Mathf.Max(0.5f, duration);
        _stumbleElapsed = 0f;
        _briefTripMode = isBriefLegStumble;
        _stumbleActive = true;
        _targetBlendWeight = 1f;
        _blendWeight = Mathf.Max(_blendWeight, 0.25f);
        _pendingFootPlantEvent = -1;
        _armFlailPhase = UnityEngine.Random.Range(0f, Mathf.PI * 2f);

        InitializeFeetFromAvatar(rig);
        if (_feetInitialized)
        {
            // Kick off immediate first recovery step on the trailing / side-weighted leg
            int firstLeg = _lateralSign < 0f ? 0 : 1;
            StartStep(rig, firstLeg, progress: 0f);
        }
    }

    public static void UpdateStumbleDirection(Vector3 stumbleDir)
    {
        Vector3 flat = Vector3.ProjectOnPlane(stumbleDir, Vector3.up);
        if (flat.sqrMagnitude > 0.001f)
            _stumbleDir = flat.normalized;
    }

    public static void Stop(bool immediate)
    {
        _stumbleActive = false;
        _targetBlendWeight = 0f;
        _pendingFootPlantEvent = -1;
        if (immediate)
        {
            _blendWeight = 0f;
            _feetInitialized = false;
            _swingLeg = -1;
            _swingProgress = 1f;
        }
    }

    /// <summary>
    /// Consumed by StumbleController.FixedUpdate so physical rbFeet lurches &amp; haptics
    /// fire on the exact frame the procedural IK foot touches down.
    /// </summary>
    public static bool ConsumeStepPlantedEvent(out int footSide)
    {
        if (_pendingFootPlantEvent >= 0)
        {
            footSide = _pendingFootPlantEvent;
            _pendingFootPlantEvent = -1;
            return true;
        }
        footSide = -1;
        return false;
    }

    public static void LateUpdate(float dt, RigManager rig, RigBodyCache bodies)
    {
        if (dt <= 0f || rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        bool isRagdolled = (physRig.torso != null && physRig.torso.shutdown) || InjuryController.IsHeadshotDown;
        if (isRagdolled)
        {
            if (_blendWeight > 0f || _stumbleActive)
                Stop(immediate: true);
            return;
        }

        EnsureBound(rig);
        if (!_hasValidLegs)
            return;

        if (_stumbleActive)
        {
            _stumbleElapsed += dt;
            _blendWeight = Mathf.MoveTowards(_blendWeight, _targetBlendWeight, dt * 11f);
            SolveProceduralStumble(dt, rig, physRig);
            return;
        }

        // Smooth blend-out after a brief leg trip finishes
        if (_blendWeight > 0.002f)
        {
            _blendWeight = Mathf.MoveTowards(_blendWeight, 0f, dt * 5.2f);
            if (_blendWeight <= 0.002f)
            {
                _blendWeight = 0f;
                _feetInitialized = false;
                return;
            }
            SolveProceduralStumble(dt, rig, physRig);
            return;
        }

        // Subtle procedural asymmetric limp IK when legs are wounded (never overrides manual crouch!)
        if (ModConfig.LocationalInjuries && InjuryController.HasInjuredLeg)
        {
            SolveProceduralLimp(dt, physRig);
        }
    }

    private static void SolveProceduralStumble(float dt, RigManager rig, PhysicsRig physRig)
    {
        if (!_feetInitialized)
            InitializeFeetFromAvatar(rig);
        if (!_feetInitialized)
            return;

        float progress = _stumbleDuration > 0.01f ? Mathf.Clamp01(_stumbleElapsed / _stumbleDuration) : 1f;
        float w = Mathf.Clamp01(_blendWeight);

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        // 1. Advance active foot swing & check capture-point stability to trigger next backward step
        UpdateSteppingState(dt, rig, physRig, torsoRight, progress);

        // Current dynamic foot world positions (stance = planted, swing = parabolic arc)
        Vector3 curLeftFoot = _leftFootPos;
        Vector3 curRightFoot = _rightFootPos;
        if (_swingLeg == 0 && _swingProgress < 1f)
            curLeftFoot = EvaluateSwingArc(_swingStartPos, _swingTargetPos, _swingProgress, _swingHeight);
        else if (_swingLeg == 1 && _swingProgress < 1f)
            curRightFoot = EvaluateSwingArc(_swingStartPos, _swingTargetPos, _swingProgress, _swingHeight);

        // 2. Procedural pelvis drop, backward sway & torso lean-back (preserving VR head orientation)
        Vector3 animHipsPos = _hips.position;
        Quaternion animHeadRot = _head != null ? _head.rotation : Quaternion.identity;

        float stepBounce = _swingLeg >= 0 ? Mathf.Sin(Mathf.Clamp01(_swingProgress) * Mathf.PI) * 0.055f : 0f;
        float hipDrop = _briefTripMode
            ? Mathf.Lerp(0.24f, 0.14f, progress) + stepBounce
            : Mathf.Lerp(0.09f, 0.30f, progress * progress) + stepBounce;

        float swaySide = Mathf.Sin(_stumbleElapsed * 7.8f) * 0.075f * _lateralSign;
        Vector3 hipsOffset = Vector3.down * hipDrop + _stumbleDir * Mathf.Lerp(0.05f, 0.16f, progress) + torsoRight * swaySide;
        Vector3 targetHipsPos = animHipsPos + hipsOffset * w;

        // Clamp hips height relative to foot midpoint so legs never over-stretch awkwardly
        Vector3 footMid = (curLeftFoot + curRightFoot) * 0.5f;
        float maxHipsAboveFeet = _restLegLength * 0.94f;
        if (targetHipsPos.y - footMid.y > maxHipsAboveFeet)
            targetHipsPos.y = footMid.y + maxHipsAboveFeet;

        _hips.position = targetHipsPos;

        // Procedural spine pitch-back + roll instability
        float backPitchDeg = _briefTripMode
            ? Mathf.Lerp(18f, 6f, progress)
            : Mathf.Lerp(8f, 29f, progress);
        float sideRollDeg = Mathf.Sin(_stumbleElapsed * 6.5f) * 11f * _lateralSign;

        Quaternion leanRot =
            Quaternion.AngleAxis(backPitchDeg * w, torsoRight) *
            Quaternion.AngleAxis(sideRollDeg * w, torsoFwd);

        _hips.rotation = Quaternion.Slerp(_hips.rotation, Quaternion.AngleAxis(backPitchDeg * 0.45f * w, torsoRight) * _hips.rotation, w);
        if (_spine != null)
            _spine.rotation = Quaternion.Slerp(_spine.rotation, leanRot * _spine.rotation, 0.72f * w);
        if (_chest != null)
            _chest.rotation = Quaternion.Slerp(_chest.rotation, leanRot * _chest.rotation, 0.55f * w);

        // Counter-compensate head bone 75% back toward Animator head orientation so VR first-person body stays aligned
        if (_head != null)
            _head.rotation = Quaternion.Slerp(_head.rotation, animHeadRot, 0.75f * w);

        // 3. Analytical Two-Bone Law-of-Cosines IK on BOTH legs
        Vector3 leftKneePole = (torsoFwd * 1.0f - torsoRight * 0.24f + Vector3.up * 0.12f).normalized;
        Vector3 rightKneePole = (torsoFwd * 1.0f + torsoRight * 0.24f + Vector3.up * 0.12f).normalized;

        SolveTwoBoneIK(_lUpperLeg, _lLowerLeg, _lFoot, curLeftFoot, leftKneePole, w);
        SolveTwoBoneIK(_rUpperLeg, _rLowerLeg, _rFoot, curRightFoot, rightKneePole, w);

        AlignFoot(_lFoot, _swingLeg == 0 ? _swingTargetNormal : _leftFootNormal, torsoFwd, _swingLeg == 0 ? _swingProgress : 1f, w);
        AlignFoot(_rFoot, _swingLeg == 1 ? _swingTargetNormal : _rightFootNormal, torsoFwd, _swingLeg == 1 ? _swingProgress : 1f, w);

        // 4. Procedural Windmill Balance Arms IK (never fights held weapons or chest-clutch!)
        if (_hasValidArms && !InjuryController.IsChestClutchActive)
        {
            ApplyWindmillArms(dt, physRig, torsoFwd, torsoRight, progress, w);
        }
    }

    private static void UpdateSteppingState(
        float dt,
        RigManager rig,
        PhysicsRig physRig,
        Vector3 torsoRight,
        float progress)
    {
        if (_swingLeg >= 0 && _swingProgress < 1f)
        {
            _swingProgress += dt / Mathf.Max(0.11f, _swingDuration);
            if (_swingProgress >= 1f)
            {
                _swingProgress = 1f;
                if (_swingLeg == 0)
                {
                    _leftFootPos = _swingTargetPos;
                    _leftFootNormal = _swingTargetNormal;
                }
                else
                {
                    _rightFootPos = _swingTargetPos;
                    _rightFootNormal = _swingTargetNormal;
                }

                _pendingFootPlantEvent = _swingLeg;
                _lateralSign = _swingLeg == 0 ? 1f : -1f;
                _swingLeg = -1;
            }
            return;
        }

        // Capture point: where the body's center of mass is falling in ~0.24s
        Vector3 pelvisPos = physRig.m_pelvis != null ? physRig.m_pelvis.transform.position : _hips.position;
        Vector3 flatVel = physRig.rbFeet != null ? Vector3.ProjectOnPlane(physRig.rbFeet.velocity, Vector3.up) : Vector3.zero;
        Vector3 capturePoint = pelvisPos + flatVel * 0.22f + _stumbleDir * Mathf.Lerp(0.16f, 0.34f, progress);
        Vector3 footMid = (_leftFootPos + _rightFootPos) * 0.5f;

        Vector3 supportError = Vector3.ProjectOnPlane(capturePoint - footMid, Vector3.up);
        float maxStepTrigger = _briefTripMode ? 0.14f : 0.10f;

        if (_stumbleActive && (supportError.magnitude > maxStepTrigger || _swingLeg < 0))
        {
            // Pick whichever foot is farther ahead of the backward stumble (needs to step back to catch balance)
            float leftAhead = Vector3.Dot(Vector3.ProjectOnPlane(_leftFootPos - capturePoint, Vector3.up), -_stumbleDir);
            float rightAhead = Vector3.Dot(Vector3.ProjectOnPlane(_rightFootPos - capturePoint, Vector3.up), -_stumbleDir);
            int nextLeg = leftAhead >= rightAhead ? 0 : 1;

            // Keep feet alternating cleanly so one leg doesn't hop twice unless far behind
            if (_lateralSign > 0f && Mathf.Abs(leftAhead - rightAhead) < 0.08f)
                nextLeg = 0;
            else if (_lateralSign < 0f && Mathf.Abs(leftAhead - rightAhead) < 0.08f)
                nextLeg = 1;

            StartStep(rig, nextLeg, progress);
        }
    }

    private static void StartStep(RigManager rig, int legIndex, float progress)
    {
        PhysicsRig physRig = rig.physicsRig;
        Vector3 pelvisPos = physRig != null && physRig.m_pelvis != null ? physRig.m_pelvis.transform.position : _hips.position;
        Vector3 flatVel = physRig != null && physRig.rbFeet != null ? Vector3.ProjectOnPlane(physRig.rbFeet.velocity, Vector3.up) : Vector3.zero;

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        float sideSign = legIndex == 0 ? -1f : 1f;
        float stanceWidth = UnityEngine.Random.Range(0.11f, 0.22f);
        float strideLen = _briefTripMode
            ? UnityEngine.Random.Range(0.16f, 0.30f)
            : Mathf.Lerp(0.24f, 0.44f, progress);

        Vector3 desiredFlat = pelvisPos
            + flatVel * 0.18f
            + _stumbleDir * strideLen
            + torsoRight * (sideSign * stanceWidth);

        Vector3 currentPos = legIndex == 0 ? _leftFootPos : _rightFootPos;
        Vector3 normal = Vector3.up;
        Vector3 grounded = RaycastFloor(desiredFlat, currentPos.y, out normal);

        // Clamp foot target height cleanly relative to pelvis so short/tall avatars stay valid
        float minFootY = pelvisPos.y - (_restLegLength * 1.05f);
        float maxFootY = pelvisPos.y - 0.18f;
        grounded.y = Mathf.Clamp(grounded.y, minFootY, maxFootY);

        _swingLeg = legIndex;
        _swingProgress = 0f;
        _swingDuration = _briefTripMode ? 0.26f : Mathf.Lerp(0.23f, 0.16f, progress);
        _swingHeight = _briefTripMode ? 0.11f : Mathf.Lerp(0.13f, 0.20f, progress);
        _swingStartPos = currentPos;
        _swingTargetPos = grounded;
        _swingTargetNormal = normal;
    }

    private static void ApplyWindmillArms(
        float dt,
        PhysicsRig physRig,
        Vector3 torsoFwd,
        Vector3 torsoRight,
        float progress,
        float weight)
    {
        _armFlailPhase += dt * Mathf.Lerp(8.5f, 13.5f, progress);

        bool leftFree = physRig.leftHand == null || physRig.leftHand.m_CurrentAttachedGO == null;
        bool rightFree = physRig.rightHand == null || physRig.rightHand.m_CurrentAttachedGO == null;

        float reachScale = Mathf.Clamp(_restLegLength * 0.62f, 0.35f, 0.72f);

        if (leftFree && _lUpperArm != null && _lLowerArm != null && _lHand != null)
        {
            float s = Mathf.Sin(_armFlailPhase);
            float c = Mathf.Cos(_armFlailPhase);
            Vector3 target = _lUpperArm.position
                + (-torsoRight) * (reachScale * (0.58f + 0.18f * s))
                + torsoFwd * (reachScale * (0.28f + 0.24f * c))
                + Vector3.up * (reachScale * (0.12f + 0.28f * s));
            Vector3 elbowPole = (-torsoFwd * 0.85f - torsoRight * 0.55f + Vector3.down * 0.25f).normalized;
            SolveTwoBoneIK(_lUpperArm, _lLowerArm, _lHand, target, elbowPole, weight * 0.78f);
        }

        if (rightFree && _rUpperArm != null && _rLowerArm != null && _rHand != null)
        {
            float s = Mathf.Sin(_armFlailPhase + Mathf.PI);
            float c = Mathf.Cos(_armFlailPhase + Mathf.PI);
            Vector3 target = _rUpperArm.position
                + torsoRight * (reachScale * (0.58f + 0.18f * s))
                + torsoFwd * (reachScale * (0.28f + 0.24f * c))
                + Vector3.up * (reachScale * (0.12f + 0.28f * s));
            Vector3 elbowPole = (-torsoFwd * 0.85f + torsoRight * 0.55f + Vector3.down * 0.25f).normalized;
            SolveTwoBoneIK(_rUpperArm, _rLowerArm, _rHand, target, elbowPole, weight * 0.78f);
        }
    }

    /// <summary>
    /// Gentle, non-intrusive procedural limp IK when a leg is wounded outside active stumble.
    /// Reads the Animator's current pose (so standing OR manual crouching are always preserved!).
    /// </summary>
    private static void SolveProceduralLimp(float dt, PhysicsRig physRig)
    {
        Vector3 vel = physRig.rbFeet != null ? physRig.rbFeet.velocity : Vector3.zero;
        float speed = Vector3.ProjectOnPlane(vel, Vector3.up).magnitude;

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        float limpIntensity = InjuryController.BothLegsInjured ? 0.82f : 0.58f;
        bool hurtLeft = InjuryController.LeftLegWounds > InjuryController.RightLegWounds;
        bool hurtRight = InjuryController.RightLegWounds >= InjuryController.LeftLegWounds && InjuryController.RightLegWounds > 0;

        if (speed < 0.20f)
        {
            // Subtle idle weight-offload: slightly bend the hurt knee & lean away from wounded side
            if (hurtLeft)
            {
                Vector3 footTarget = _lFoot.position + Vector3.up * 0.035f + torsoFwd * 0.04f;
                Vector3 pole = (torsoFwd - torsoRight * 0.18f).normalized;
                SolveTwoBoneIK(_lUpperLeg, _lLowerLeg, _lFoot, footTarget, pole, 0.40f * limpIntensity);
            }
            if (hurtRight)
            {
                Vector3 footTarget = _rFoot.position + Vector3.up * 0.035f + torsoFwd * 0.04f;
                Vector3 pole = (torsoFwd + torsoRight * 0.18f).normalized;
                SolveTwoBoneIK(_rUpperLeg, _rLowerLeg, _rFoot, footTarget, pole, 0.40f * limpIntensity);
            }
            return;
        }

        _limpCycle += dt * (InjuryController.BothLegsInjured ? 5.2f : 6.2f);
        float hitch = Mathf.Max(0f, Mathf.Sin(_limpCycle));
        float hurtSideSign = hurtLeft && !hurtRight ? -1f : (hurtRight && !hurtLeft ? 1f : Mathf.Sign(Mathf.Cos(_limpCycle)));

        // Asymmetric hip dip + lean away from the wounded leg during weight-bearing phase
        _hips.position += Vector3.down * (hitch * 0.055f * limpIntensity) + torsoRight * (hurtSideSign * hitch * 0.04f * limpIntensity);
        if (_spine != null)
        {
            _spine.rotation = Quaternion.AngleAxis(-hurtSideSign * hitch * 6.5f * limpIntensity, torsoFwd) * _spine.rotation;
        }

        if (hurtLeft)
        {
            Vector3 pole = (torsoFwd - torsoRight * 0.22f).normalized;
            Vector3 footTarget = _lFoot.position + Vector3.up * (hitch * 0.04f);
            SolveTwoBoneIK(_lUpperLeg, _lLowerLeg, _lFoot, footTarget, pole, 0.65f * limpIntensity);
        }
        if (hurtRight)
        {
            Vector3 pole = (torsoFwd + torsoRight * 0.22f).normalized;
            Vector3 footTarget = _rFoot.position + Vector3.up * (hitch * 0.04f);
            SolveTwoBoneIK(_rUpperLeg, _rLowerLeg, _rFoot, footTarget, pole, 0.65f * limpIntensity);
        }
    }

    /// <summary>
    /// Axis-agnostic analytical Two-Bone Law-of-Cosines IK solver.
    /// Works on any Humanoid skeleton regardless of bone bind-pose local axes.
    /// </summary>
    private static void SolveTwoBoneIK(
        Transform upper,
        Transform lower,
        Transform end,
        Vector3 targetPos,
        Vector3 poleDir,
        float weight)
    {
        if (weight <= 0.001f || upper == null || lower == null || end == null)
            return;

        weight = Mathf.Clamp01(weight);

        Vector3 pA = upper.position;
        Vector3 pB = lower.position;
        Vector3 pC = end.position;

        Vector3 ab = pB - pA;
        Vector3 bc = pC - pB;
        float len1 = ab.magnitude;
        float len2 = bc.magnitude;
        if (len1 < 0.01f || len2 < 0.01f)
            return;

        Vector3 at = targetPos - pA;
        float rawDist = at.magnitude;
        if (rawDist < 0.001f || !IsFinite(at))
            return;

        float minDist = Mathf.Abs(len1 - len2) + 0.025f;
        float maxDist = (len1 + len2) * 0.992f;
        float dist = Mathf.Clamp(rawDist, minDist, maxDist);
        Vector3 dirAT = at / rawDist;

        Vector3 poleProj = poleDir - dirAT * Vector3.Dot(poleDir, dirAT);
        if (poleProj.sqrMagnitude < 1e-5f)
        {
            poleProj = Vector3.Cross(dirAT, Vector3.right);
            if (poleProj.sqrMagnitude < 1e-5f)
                poleProj = Vector3.Cross(dirAT, Vector3.forward);
        }
        poleProj.Normalize();

        float cosAlpha = Mathf.Clamp((len1 * len1 + dist * dist - len2 * len2) / (2f * len1 * dist), -1f, 1f);
        float sinAlpha = Mathf.Sqrt(Mathf.Max(0f, 1f - cosAlpha * cosAlpha));

        Vector3 dirABTarget = (dirAT * cosAlpha + poleProj * sinAlpha).normalized;
        Vector3 pBTarget = pA + dirABTarget * len1;
        Vector3 pCTarget = pA + dirAT * dist;
        Vector3 dirBCTarget = (pCTarget - pBTarget).normalized;

        Vector3 curAB = ab / len1;
        Vector3 curBC = bc / len2;

        Quaternion upperOrigRot = upper.rotation;
        Quaternion lowerOrigRot = lower.rotation;

        // 1. Align upper limb along Law-of-Cosines vector + twist joint apex cleanly toward poleProj
        Quaternion upperSwing = Quaternion.FromToRotation(curAB, dirABTarget);
        Quaternion upperTargetRot = upperSwing * upperOrigRot;

        Vector3 curApex = curAB - curBC;
        if (curApex.sqrMagnitude > 0.015f)
        {
            Vector3 rotatedApex = upperSwing * curApex;
            Vector3 curApexProj = Vector3.ProjectOnPlane(rotatedApex, dirABTarget);
            Vector3 desiredApexProj = Vector3.ProjectOnPlane(dirABTarget - dirBCTarget, dirABTarget);
            if (curApexProj.sqrMagnitude > 0.002f && desiredApexProj.sqrMagnitude > 0.002f)
            {
                Quaternion twist = Quaternion.FromToRotation(curApexProj.normalized, desiredApexProj.normalized);
                upperTargetRot = twist * upperTargetRot;
            }
        }

        if (IsFinite(upperTargetRot))
            upper.rotation = Quaternion.Slerp(upperOrigRot, upperTargetRot, weight);

        // 2. Align lower limb directly to reach targetPos (using updated lower/end world positions)
        Vector3 bcAfter = end.position - lower.position;
        float bcAfterLen = bcAfter.magnitude;
        if (bcAfterLen > 0.01f)
        {
            Quaternion lowerDelta = Quaternion.FromToRotation(bcAfter / bcAfterLen, dirBCTarget);
            Quaternion lowerTargetRot = lowerDelta * lower.rotation;
            if (IsFinite(lowerTargetRot))
                lower.rotation = Quaternion.Slerp(lowerOrigRot, lowerTargetRot, weight);
        }
    }

    private static void AlignFoot(
        Transform foot,
        Vector3 groundNormal,
        Vector3 torsoFwd,
        float swingProgress,
        float weight)
    {
        if (foot == null || weight <= 0.001f)
            return;

        Vector3 up = groundNormal.sqrMagnitude > 0.1f ? groundNormal.normalized : Vector3.up;
        Quaternion alignUp = Quaternion.FromToRotation(foot.up, up);
        Quaternion targetRot = alignUp * foot.rotation;

        // Droop toes naturally while swinging foot in mid-air
        if (swingProgress < 1f)
        {
            float droopDeg = Mathf.Sin(Mathf.Clamp01(swingProgress) * Mathf.PI) * 26f;
            Vector3 right = Vector3.Cross(up, torsoFwd).normalized;
            if (right.sqrMagnitude > 0.01f)
                targetRot = Quaternion.AngleAxis(droopDeg, right) * targetRot;
        }

        if (IsFinite(targetRot))
            foot.rotation = Quaternion.Slerp(foot.rotation, targetRot, weight * 0.72f);
    }

    private static Vector3 EvaluateSwingArc(Vector3 start, Vector3 end, float t, float height)
    {
        float u = Mathf.Clamp01(t);
        float smooth = u * u * (3f - 2f * u);
        Vector3 pos = Vector3.Lerp(start, end, smooth);
        pos.y += Mathf.Sin(u * Mathf.PI) * height;
        return pos;
    }

    private static Vector3 RaycastFloor(Vector3 desiredFlat, float fallbackY, out Vector3 normal)
    {
        Vector3 rayOrigin = new Vector3(desiredFlat.x, fallbackY + 0.65f, desiredFlat.z);
        if (Physics.Raycast(rayOrigin, Vector3.down, out RaycastHit hit, 1.85f, _worldRaycastMask, QueryTriggerInteraction.Ignore))
        {
            normal = hit.normal.sqrMagnitude > 0.1f ? hit.normal.normalized : Vector3.up;
            return hit.point + Vector3.up * 0.05f;
        }

        normal = Vector3.up;
        return new Vector3(desiredFlat.x, fallbackY, desiredFlat.z);
    }

    private static void InitializeFeetFromAvatar(RigManager rig)
    {
        if (!_hasValidLegs)
        {
            _feetInitialized = false;
            return;
        }

        _leftFootPos = RaycastFloor(_lFoot.position, _lFoot.position.y, out _leftFootNormal);
        _rightFootPos = RaycastFloor(_rFoot.position, _rFoot.position.y, out _rightFootNormal);
        _swingLeg = -1;
        _swingProgress = 1f;
        _feetInitialized = true;
    }

    private static Vector3 GetTorsoForward(PhysicsRig physRig)
    {
        Vector3 f = Vector3.zero;
        if (physRig != null && physRig.m_head != null)
            f = Vector3.ProjectOnPlane(physRig.m_head.transform.forward, Vector3.up);
        if (f.sqrMagnitude < 0.001f && physRig != null && physRig.m_pelvis != null)
            f = Vector3.ProjectOnPlane(physRig.m_pelvis.transform.forward, Vector3.up);
        if (f.sqrMagnitude < 0.001f && _hips != null)
            f = Vector3.ProjectOnPlane(_hips.forward, Vector3.up);
        return f.sqrMagnitude > 0.001f ? f.normalized : Vector3.forward;
    }

    private static void EnsureBound(RigManager rig)
    {
        if (rig == null)
            return;

        if (_cachedRig == rig && _animator != null && _animator.gameObject.activeInHierarchy && _hasValidLegs)
            return;

        ClearBoneCache();
        _cachedRig = rig;
        BuildRaycastMask(rig);

        try
        {
            Animator[] animators = rig.GetComponentsInChildren<Animator>(false);
            if (animators == null || animators.Length == 0)
                return;

            Animator best = null;
            bool bestHasSkinnedMesh = false;

            for (int i = 0; i < animators.Length; i++)
            {
                Animator a = animators[i];
                if (a == null || !a.isActiveAndEnabled || !a.isHuman)
                    continue;

                if (a.GetBoneTransform(HumanBodyBones.Hips) == null ||
                    a.GetBoneTransform(HumanBodyBones.LeftUpperLeg) == null ||
                    a.GetBoneTransform(HumanBodyBones.LeftLowerLeg) == null ||
                    a.GetBoneTransform(HumanBodyBones.LeftFoot) == null ||
                    a.GetBoneTransform(HumanBodyBones.RightUpperLeg) == null ||
                    a.GetBoneTransform(HumanBodyBones.RightLowerLeg) == null ||
                    a.GetBoneTransform(HumanBodyBones.RightFoot) == null)
                    continue;

                bool hasMesh = a.GetComponentInChildren<SkinnedMeshRenderer>(true) != null;
                if (best == null || (hasMesh && !bestHasSkinnedMesh))
                {
                    best = a;
                    bestHasSkinnedMesh = hasMesh;
                }
            }

            if (best == null)
                return;

            _animator = best;
            _hips = best.GetBoneTransform(HumanBodyBones.Hips);
            _spine = best.GetBoneTransform(HumanBodyBones.Spine);
            _chest = best.GetBoneTransform(HumanBodyBones.Chest) ?? best.GetBoneTransform(HumanBodyBones.UpperChest);
            _head = best.GetBoneTransform(HumanBodyBones.Head);

            _lUpperLeg = best.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
            _lLowerLeg = best.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
            _lFoot = best.GetBoneTransform(HumanBodyBones.LeftFoot);
            _rUpperLeg = best.GetBoneTransform(HumanBodyBones.RightUpperLeg);
            _rLowerLeg = best.GetBoneTransform(HumanBodyBones.RightLowerLeg);
            _rFoot = best.GetBoneTransform(HumanBodyBones.RightFoot);

            _lUpperArm = best.GetBoneTransform(HumanBodyBones.LeftUpperArm);
            _lLowerArm = best.GetBoneTransform(HumanBodyBones.LeftLowerArm);
            _lHand = best.GetBoneTransform(HumanBodyBones.LeftHand);
            _rUpperArm = best.GetBoneTransform(HumanBodyBones.RightUpperArm);
            _rLowerArm = best.GetBoneTransform(HumanBodyBones.RightLowerArm);
            _rHand = best.GetBoneTransform(HumanBodyBones.RightHand);

            _hasValidLegs = _hips != null && _lUpperLeg != null && _lLowerLeg != null && _lFoot != null &&
                            _rUpperLeg != null && _rLowerLeg != null && _rFoot != null;
            _hasValidArms = _lUpperArm != null && _lLowerArm != null && _lHand != null &&
                            _rUpperArm != null && _rLowerArm != null && _rHand != null;

            if (_hasValidLegs)
            {
                float l1 = Vector3.Distance(_lUpperLeg.position, _lLowerLeg.position) + Vector3.Distance(_lLowerLeg.position, _lFoot.position);
                float r1 = Vector3.Distance(_rUpperLeg.position, _rLowerLeg.position) + Vector3.Distance(_rLowerLeg.position, _rFoot.position);
                _restLegLength = Mathf.Clamp((l1 + r1) * 0.5f, 0.35f, 2.2f);
                MelonLogger.Msg($"[RPR] ProceduralStumbleIK bound humanoid '{best.name}' (legLen={_restLegLength:F2}m, arms={_hasValidArms}).");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] ProceduralStumbleIK bind error: {ex.Message}");
            ClearBoneCache();
        }
    }

    private static void BuildRaycastMask(RigManager rig)
    {
        int mask = ~0;
        mask &= ~(1 << 2); // Ignore Raycast layer
        if (rig.physicsRig != null)
        {
            if (rig.physicsRig.m_pelvis != null)
                mask &= ~(1 << rig.physicsRig.m_pelvis.gameObject.layer);
            if (rig.physicsRig.rbFeet != null)
                mask &= ~(1 << rig.physicsRig.rbFeet.gameObject.layer);
        }
        _worldRaycastMask = mask;
    }

    private static void ClearBoneCache()
    {
        _cachedRig = null;
        _animator = null;
        _hips = null;
        _spine = null;
        _chest = null;
        _head = null;
        _lUpperLeg = null;
        _lLowerLeg = null;
        _lFoot = null;
        _rUpperLeg = null;
        _rLowerLeg = null;
        _rFoot = null;
        _lUpperArm = null;
        _lLowerArm = null;
        _lHand = null;
        _rUpperArm = null;
        _rLowerArm = null;
        _rHand = null;
        _hasValidLegs = false;
        _hasValidArms = false;
    }

    private static bool IsFinite(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }

    private static bool IsFinite(Quaternion q)
    {
        return float.IsFinite(q.x) && float.IsFinite(q.y) && float.IsFinite(q.z) && float.IsFinite(q.w);
    }
}
