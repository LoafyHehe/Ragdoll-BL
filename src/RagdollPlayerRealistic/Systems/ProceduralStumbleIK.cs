using System;
using Il2CppSLZ.Marrow;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// True Euphoria-style active-ragdoll + procedural Inverse Kinematics (IK) stumble system.
///
/// Architecture built directly from BONELAB Patch 6 Quest (Il2CppSLZ.Marrow):
/// 1. Physics FixedUpdate Pass (via PhysicsRig.OnFixedUpdate Postfix):
///    - Evaluates real-time Capture-Point balance &amp; terrain-raycasted backward footsteps.
///    - Solves analytical Two-Bone Law-of-Cosines IK on AnimationRig leg/spine targets,
///      feeds them into PhysLimb.UpdateLimbTargets() &amp; PhysTorso.UpdateSpineTargets(),
///      then restores AnimationRig so nothing leaks into native systems.
///    - Modulates PhysLimb.UpdateLimbDrives() &amp; PhysTorso.UpdateSpineDrives() servo springs
///      so physical legs flex, stumble, catch weight, and collide with world obstacles.
///    - Adds physical foot-lift &amp; arm-windmill assist impulses on free rigidbodies.
/// 2. Visual ArtRig Pass (via ArtRig.ArtOutputLateUpdate Postfix):
///    - Runs guaranteed AFTER BONELAB's ArtRig maps PhysicsRig -> Avatar.
///    - During stumbles: preserves the true PhysX leg motion while adding subtle free-arm
///      windmill polish and VR head stabilization.
///    - During injured-leg limping: drives gentle asymmetric Two-Bone IK limp directly on
///      ArtRig bones without interfering with native crouching or locomotion.
/// </summary>
public static class ProceduralStumbleIK
{
    private static RigManager _cachedRig;
    private static int _worldRaycastMask = ~0;
    private static float _restLegLength = 0.86f;
    private static bool _drivesWeakened;

    // Active stumble IK state
    private static bool _stumbleActive;
    private static bool _briefTripMode;
    private static float _stumbleDuration = 2.0f;
    private static float _stumbleElapsed;
    private static Vector3 _stumbleDir = Vector3.back;
    private static float _lateralSign = 1f;
    private static float _blendWeight;
    private static float _targetBlendWeight;

    // Capture-point dynamic stepping state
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
    private static bool _pendingFootSnagEvent;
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
        _pendingFootSnagEvent = false;
        _drivesWeakened = false;
        _cachedRig = null;
    }

    public static void Begin(
        RigManager rig,
        Vector3 stumbleDir,
        float lateralSign,
        float duration,
        bool isBriefLegStumble)
    {
        EnsureCached(rig);

        Vector3 flat = Vector3.ProjectOnPlane(stumbleDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.001f ? flat.normalized : Vector3.back;
        _lateralSign = lateralSign >= 0f ? 1f : -1f;
        _stumbleDuration = Mathf.Max(0.5f, duration);
        _stumbleElapsed = 0f;
        _briefTripMode = isBriefLegStumble;
        _stumbleActive = true;
        _targetBlendWeight = 1f;
        _blendWeight = Mathf.Max(_blendWeight, 0.35f);
        _pendingFootPlantEvent = -1;
        _armFlailPhase = UnityEngine.Random.Range(0f, Mathf.PI * 2f);

        InitializeFeetFromRig(rig);
        if (_feetInitialized)
        {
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

    public static void Stop(bool immediate, PhysicsRig physRig = null)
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
            if (physRig != null && _drivesWeakened)
                RestoreDrives(physRig);
        }
    }

    public static void RestoreDrives(PhysicsRig physRig)
    {
        _drivesWeakened = false;
        if (physRig == null)
            return;

        try
        {
            physRig.legLf?.UpdateLimbDrives(1f, 1f, 1f);
            physRig.legRt?.UpdateLimbDrives(1f, 1f, 1f);
            physRig.torso?.UpdateSpineDrives(1f, 1f, 1f);
        }
        catch
        {
            // Ignore destroyed rig on level swap
        }
    }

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

    public static bool ConsumeFootSnagEvent()
    {
        if (_pendingFootSnagEvent)
        {
            _pendingFootSnagEvent = false;
            return true;
        }
        return false;
    }

    public static float GetBalanceErrorMeters(PhysicsRig physRig)
    {
        if (!_feetInitialized || physRig == null || physRig.m_pelvis == null)
            return 0f;

        Vector3 flatVel = physRig.rbFeet != null ? Vector3.ProjectOnPlane(physRig.rbFeet.velocity, Vector3.up) : Vector3.zero;
        Vector3 capture = physRig.m_pelvis.position + flatVel * 0.22f;
        Vector3 footMid = (_leftFootPos + _rightFootPos) * 0.5f;
        return Vector3.ProjectOnPlane(capture - footMid, Vector3.up).magnitude;
    }

    /// <summary>
    /// Runs inside PhysicsRig.OnFixedUpdate Postfix.
    /// Drives real PhysLimb &amp; PhysTorso Servo muscles toward procedural Capture-Point IK steps
    /// with weakened Euphoria joint springs so the physics body collides, buckles, and catches itself.
    /// </summary>
    public static void OnPhysicsFixedUpdate(RigManager rig, PhysicsRig physRig, float fdt)
    {
        if (rig == null || physRig == null || fdt <= 0f)
            return;

        bool isRagdolled = (physRig.torso != null && physRig.torso.shutdown) || InjuryController.IsHeadshotDown;
        if (isRagdolled)
        {
            if (_stumbleActive || _blendWeight > 0f)
                Stop(immediate: true);
            _drivesWeakened = false;
            return;
        }

        if (!_stumbleActive && _blendWeight <= 0.002f)
        {
            if (_drivesWeakened)
                RestoreDrives(physRig);
            return;
        }

        EnsureCached(rig);

        if (_stumbleActive)
        {
            _stumbleElapsed += fdt;
            _blendWeight = Mathf.MoveTowards(_blendWeight, _targetBlendWeight, fdt * 10f);
        }
        else
        {
            _blendWeight = Mathf.MoveTowards(_blendWeight, 0f, fdt * 5.5f);
            if (_blendWeight <= 0.002f)
            {
                _blendWeight = 0f;
                _feetInitialized = false;
                RestoreDrives(physRig);
                return;
            }
        }

        if (!_feetInitialized)
            InitializeFeetFromRig(rig);
        if (!_feetInitialized)
            return;

        float progress = _stumbleDuration > 0.01f ? Mathf.Clamp01(_stumbleElapsed / _stumbleDuration) : 1f;
        float w = Mathf.Clamp01(_blendWeight);

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        // 1. Advance dynamic capture-point stepping
        UpdateSteppingState(fdt, rig, physRig, progress);

        Vector3 curLeftFoot = _leftFootPos;
        Vector3 curRightFoot = _rightFootPos;
        if (_swingLeg == 0 && _swingProgress < 1f)
            curLeftFoot = EvaluateSwingArc(_swingStartPos, _swingTargetPos, _swingProgress, _swingHeight);
        else if (_swingLeg == 1 && _swingProgress < 1f)
            curRightFoot = EvaluateSwingArc(_swingStartPos, _swingTargetPos, _swingProgress, _swingHeight);

        // 2. Drive real PhysLimb & PhysTorso servos using BONELAB's AnimationRig skeleton targets
        AnimationRig anim = rig.animationRig;
        if (anim != null &&
            anim.m_pelvis != null &&
            anim.m_hipLf != null && anim.m_kneeLf != null && anim.m_footLf != null &&
            anim.m_hipRt != null && anim.m_kneeRt != null && anim.m_footRt != null)
        {
            DrivePhysicalIKServos(anim, physRig, torsoFwd, torsoRight, curLeftFoot, curRightFoot, progress, w, fdt);
        }

        // 3. Modulate Euphoria muscle springs (legs buckle & catch weight, spine flexes instead of rigid stick)
        ApplyEuphoriaMuscleDrives(physRig, progress, w);

        // 4. Physical foot-swing velocity & free-arm balance flail forces in PhysX
        ApplyPhysicalStepAndArmForces(physRig, curLeftFoot, curRightFoot, torsoFwd, torsoRight, progress, w, fdt);
    }

    /// <summary>
    /// Runs inside ArtRig.ArtOutputLateUpdate Postfix (guaranteed last before render!).
    /// Handles visual windmill arm polish during stumbles and clean asymmetric limp IK when wounded.
    /// </summary>
    public static void OnArtOutputLateUpdate(RigManager rig, ArtRig art, PhysicsRig physRig)
    {
        if (rig == null || art == null || physRig == null)
            return;

        bool isRagdolled = (physRig.torso != null && physRig.torso.shutdown) || InjuryController.IsHeadshotDown;
        if (isRagdolled)
            return;

        EnsureCached(rig);
        float dt = Time.deltaTime;
        if (dt <= 0f)
            return;

        // A. During active Euphoria stumble, PhysicsRig + ArtRig already move the real legs!
        // Only add subtle free-arm windmill polish if hands aren't holding weapons or clutching chest.
        if (_stumbleActive || _blendWeight > 0.002f)
        {
            float progress = _stumbleDuration > 0.01f ? Mathf.Clamp01(_stumbleElapsed / _stumbleDuration) : 1f;
            float w = Mathf.Clamp01(_blendWeight);
            if (!InjuryController.IsChestClutchActive)
            {
                Vector3 torsoFwd = GetTorsoForward(physRig);
                Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
                if (torsoRight.sqrMagnitude < 0.001f)
                    torsoRight = Vector3.right;
                ApplyArtWindmillArms(dt, art, physRig, torsoFwd, torsoRight, progress, w * 0.55f);
            }
            return;
        }

        // B. Outside stumbles, render smooth procedural asymmetric limp IK on ArtRig when a leg is shot
        // (reads post-ArtRig pose so standing OR native crouching both stay 100% intact!)
        if (ModConfig.LocationalInjuries && InjuryController.HasInjuredLeg)
        {
            SolveArtLimpIK(dt, art, physRig);
        }
    }

    private static void DrivePhysicalIKServos(
        AnimationRig anim,
        PhysicsRig physRig,
        Vector3 torsoFwd,
        Vector3 torsoRight,
        Vector3 leftFootTarget,
        Vector3 rightFootTarget,
        float progress,
        float w,
        float fdt)
    {
        // Snapshot AnimationRig transforms so we can compute exact Servo targets and restore cleanly
        Vector3 svPelvisPos = anim.m_pelvis.position;
        Quaternion svPelvisRot = anim.m_pelvis.rotation;
        Quaternion svSpineRot = anim.m_spine != null ? anim.m_spine.rotation : Quaternion.identity;
        Quaternion svChestRot = anim.m_chest != null ? anim.m_chest.rotation : Quaternion.identity;

        Quaternion svHipLfRot = anim.m_hipLf.rotation;
        Quaternion svKneeLfRot = anim.m_kneeLf.rotation;
        Quaternion svFootLfRot = anim.m_footLf.rotation;
        Quaternion svHipRtRot = anim.m_hipRt.rotation;
        Quaternion svKneeRtRot = anim.m_kneeRt.rotation;
        Quaternion svFootRtRot = anim.m_footRt.rotation;

        try
        {
            // Pitch spine & chest backward + sway side-to-side like Euphoria losing balance
            float backPitch = _briefTripMode
                ? Mathf.Lerp(16f, 6f, progress)
                : Mathf.Lerp(10f, 32f, progress);
            float sideRoll = Mathf.Sin(_stumbleElapsed * 7.2f) * 12f * _lateralSign;
            Quaternion leanRot =
                Quaternion.AngleAxis(backPitch * w, torsoRight) *
                Quaternion.AngleAxis(sideRoll * w, torsoFwd);

            if (anim.m_spine != null)
                anim.m_spine.rotation = Quaternion.Slerp(svSpineRot, leanRot * svSpineRot, 0.78f * w);
            if (anim.m_chest != null)
                anim.m_chest.rotation = Quaternion.Slerp(svChestRot, leanRot * svChestRot, 0.65f * w);

            // Solve Two-Bone Law-of-Cosines IK onto AnimationRig's leg transforms (pure planar swing, zero axial twist flip!)
            Vector3 leftPole = (torsoFwd - torsoRight * 0.22f + Vector3.up * 0.14f).normalized;
            Vector3 rightPole = (torsoFwd + torsoRight * 0.22f + Vector3.up * 0.14f).normalized;

            SolveTwoBoneIK(anim.m_hipLf, anim.m_kneeLf, anim.m_footLf, anim.m_kneeLf.rotation, anim.m_footLf.rotation, leftFootTarget, leftPole, torsoFwd, _swingLeg == 0 ? _swingTargetNormal : _leftFootNormal, _swingLeg == 0 ? _swingProgress : 1f, w);
            SolveTwoBoneIK(anim.m_hipRt, anim.m_kneeRt, anim.m_footRt, anim.m_kneeRt.rotation, anim.m_footRt.rotation, rightFootTarget, rightPole, torsoFwd, _swingLeg == 1 ? _swingTargetNormal : _rightFootNormal, _swingLeg == 1 ? _swingProgress : 1f, w);

            // Feed those exact procedural IK targets into BONELAB's PhysLimb & PhysTorso ConfigurableJoint Servos!
            physRig.legLf?.UpdateLimbTargets(anim.m_pelvis, anim.m_hipLf, anim.m_kneeLf, anim.m_footLf, fdt);
            physRig.legRt?.UpdateLimbTargets(anim.m_pelvis, anim.m_hipRt, anim.m_kneeRt, anim.m_footRt, fdt);
            physRig.torso?.UpdateSpineTargets(anim, fdt);
        }
        finally
        {
            anim.m_pelvis.SetPositionAndRotation(svPelvisPos, svPelvisRot);
            if (anim.m_spine != null) anim.m_spine.rotation = svSpineRot;
            if (anim.m_chest != null) anim.m_chest.rotation = svChestRot;

            anim.m_hipLf.rotation = svHipLfRot;
            anim.m_kneeLf.rotation = svKneeLfRot;
            anim.m_footLf.rotation = svFootLfRot;
            anim.m_hipRt.rotation = svHipRtRot;
            anim.m_kneeRt.rotation = svKneeRtRot;
            anim.m_footRt.rotation = svFootRtRot;
        }
    }

    private static void ApplyEuphoriaMuscleDrives(PhysicsRig physRig, float progress, float w)
    {
        _drivesWeakened = true;

        // Progressive fatigue/give: starts fairly reactive (catching balance), weakens toward fall
        float stanceStrength = Mathf.Lerp(1f, _briefTripMode ? 0.48f : Mathf.Lerp(0.68f, 0.28f, progress), w);
        float swingStrength = Mathf.Lerp(1f, _briefTripMode ? 0.38f : Mathf.Lerp(0.56f, 0.22f, progress), w);

        // Wounded leg buckles noticeably weaker than healthy leg!
        float leftInjuryMult = InjuryController.LeftLegWounds > 0 ? 0.62f : 1f;
        float rightInjuryMult = InjuryController.RightLegWounds > 0 ? 0.62f : 1f;

        float leftMult = (_swingLeg == 0 ? swingStrength : stanceStrength) * leftInjuryMult;
        float rightMult = (_swingLeg == 1 ? swingStrength : stanceStrength) * rightInjuryMult;

        physRig.legLf?.UpdateLimbDrives(
            slerpForceMult: leftMult,
            slerpSpringMult: leftMult * 0.90f,
            slerpDampMult: Mathf.Lerp(0.85f, 0.48f, progress));

        physRig.legRt?.UpdateLimbDrives(
            slerpForceMult: rightMult,
            slerpSpringMult: rightMult * 0.90f,
            slerpDampMult: Mathf.Lerp(0.85f, 0.48f, progress));

        // Loose, springy Euphoria torso so impacts and stumbles whip the upper body naturally
        float torsoMult = Mathf.Lerp(1f, _briefTripMode ? 0.58f : Mathf.Lerp(0.62f, 0.24f, progress), w);
        physRig.torso?.UpdateSpineDrives(
            slerpForceMult: torsoMult,
            slerpSpringMult: torsoMult * 0.85f,
            slerpDampMult: Mathf.Lerp(0.80f, 0.45f, progress));
    }

    private static void ApplyPhysicalStepAndArmForces(
        PhysicsRig physRig,
        Vector3 leftFootTarget,
        Vector3 rightFootTarget,
        Vector3 torsoFwd,
        Vector3 torsoRight,
        float progress,
        float w,
        float fdt)
    {
        // Assist the swinging physical foot rigidbody gently toward its parabolic IK step trajectory
        // and detect real physical foot snags against world obstacles!
        if (_swingLeg == 0 && physRig.legLf != null && physRig.legLf.rbEnd != null && !physRig.legLf.rbEnd.isKinematic)
        {
            Vector3 err = leftFootTarget - physRig.legLf.rbEnd.position;
            if (err.sqrMagnitude < 1.5f)
            {
                Vector3 accel = Vector3.ClampMagnitude(err * 22f - physRig.legLf.rbEnd.velocity * 2.5f, 12f) * w;
                physRig.legLf.rbEnd.AddForce(accel, ForceMode.Acceleration);
            }
            if (_swingProgress > 0.35f && _swingProgress < 0.88f && err.magnitude > 0.28f && physRig.legLf.rbEnd.velocity.sqrMagnitude < 0.35f)
                _pendingFootSnagEvent = true;
        }
        else if (_swingLeg == 1 && physRig.legRt != null && physRig.legRt.rbEnd != null && !physRig.legRt.rbEnd.isKinematic)
        {
            Vector3 err = rightFootTarget - physRig.legRt.rbEnd.position;
            if (err.sqrMagnitude < 1.5f)
            {
                Vector3 accel = Vector3.ClampMagnitude(err * 22f - physRig.legRt.rbEnd.velocity * 2.5f, 12f) * w;
                physRig.legRt.rbEnd.AddForce(accel, ForceMode.Acceleration);
            }
            if (_swingProgress > 0.35f && _swingProgress < 0.88f && err.magnitude > 0.28f && physRig.legRt.rbEnd.velocity.sqrMagnitude < 0.35f)
                _pendingFootSnagEvent = true;
        }

        // Physical free-hand Euphoria balance flail (only on hands NOT grabbing a weapon/object)
        if (!InjuryController.IsChestClutchActive)
        {
            _armFlailPhase += fdt * Mathf.Lerp(8.5f, 13.0f, progress);
            float reach = Mathf.Clamp(_restLegLength * 0.52f, 0.30f, 0.60f);

            if (physRig.leftHand != null && physRig.leftHand.m_CurrentAttachedGO == null && physRig.leftHand.rb != null && !physRig.leftHand.rb.isKinematic)
            {
                float s = Mathf.Sin(_armFlailPhase);
                Vector3 desiredOffset = (-torsoRight) * (0.28f + 0.14f * s) + torsoFwd * (0.18f + 0.16f * Mathf.Cos(_armFlailPhase)) + Vector3.up * (0.10f + 0.18f * s);
                Vector3 shoulderRef = physRig.m_head != null ? physRig.m_head.position - torsoRight * 0.18f + Vector3.down * 0.18f : physRig.leftHand.rb.position;
                Vector3 err = (shoulderRef + desiredOffset * (reach * 1.4f)) - physRig.leftHand.rb.position;
                physRig.leftHand.rb.AddForce(Vector3.ClampMagnitude(err * 28f, 18f) * w, ForceMode.Acceleration);
            }

            if (physRig.rightHand != null && physRig.rightHand.m_CurrentAttachedGO == null && physRig.rightHand.rb != null && !physRig.rightHand.rb.isKinematic)
            {
                float s = Mathf.Sin(_armFlailPhase + Mathf.PI);
                Vector3 desiredOffset = torsoRight * (0.28f + 0.14f * s) + torsoFwd * (0.18f + 0.16f * Mathf.Cos(_armFlailPhase + Mathf.PI)) + Vector3.up * (0.10f + 0.18f * s);
                Vector3 shoulderRef = physRig.m_head != null ? physRig.m_head.position + torsoRight * 0.18f + Vector3.down * 0.18f : physRig.rightHand.rb.position;
                Vector3 err = (shoulderRef + desiredOffset * (reach * 1.4f)) - physRig.rightHand.rb.position;
                physRig.rightHand.rb.AddForce(Vector3.ClampMagnitude(err * 28f, 18f) * w, ForceMode.Acceleration);
            }
        }
    }

    private static void ApplyArtWindmillArms(
        float dt,
        ArtRig art,
        PhysicsRig physRig,
        Vector3 torsoFwd,
        Vector3 torsoRight,
        float progress,
        float weight)
    {
        if (weight <= 0.002f)
            return;

        bool leftFree = physRig.leftHand == null || physRig.leftHand.m_CurrentAttachedGO == null;
        bool rightFree = physRig.rightHand == null || physRig.rightHand.m_CurrentAttachedGO == null;
        float reachScale = Mathf.Clamp(_restLegLength * 0.58f, 0.34f, 0.68f);

        if (leftFree && art.artUpperArmLf != null && art.artLowerArmLf != null && art.artHandLf != null)
        {
            float s = Mathf.Sin(_armFlailPhase);
            float c = Mathf.Cos(_armFlailPhase);
            Vector3 target = art.artUpperArmLf.position
                + (-torsoRight) * (reachScale * (0.55f + 0.18f * s))
                + torsoFwd * (reachScale * (0.26f + 0.22f * c))
                + Vector3.up * (reachScale * (0.10f + 0.25f * s));
            Vector3 elbowPole = (-torsoFwd * 0.85f - torsoRight * 0.55f + Vector3.down * 0.25f).normalized;
            SolveTwoBoneIK(art.artUpperArmLf, art.artLowerArmLf, art.artHandLf, art.artLowerArmLf.rotation, art.artHandLf.rotation, target, elbowPole, torsoFwd, Vector3.up, 1f, weight, alignEndToGround: false);
        }

        if (rightFree && art.artUpperArmRt != null && art.artLowerArmRt != null && art.artHandRt != null)
        {
            float s = Mathf.Sin(_armFlailPhase + Mathf.PI);
            float c = Mathf.Cos(_armFlailPhase + Mathf.PI);
            Vector3 target = art.artUpperArmRt.position
                + torsoRight * (reachScale * (0.55f + 0.18f * s))
                + torsoFwd * (reachScale * (0.26f + 0.22f * c))
                + Vector3.up * (reachScale * (0.10f + 0.25f * s));
            Vector3 elbowPole = (-torsoFwd * 0.85f + torsoRight * 0.55f + Vector3.down * 0.25f).normalized;
            SolveTwoBoneIK(art.artUpperArmRt, art.artLowerArmRt, art.artHandRt, art.artLowerArmRt.rotation, art.artHandRt.rotation, target, elbowPole, torsoFwd, Vector3.up, 1f, weight, alignEndToGround: false);
        }
    }

    /// <summary>
    /// Twist-free sagittal knee-flexion limp on ArtRig: bends thigh/knee/ankle cleanly around torsoRight
    /// without ever introducing axial bone twist (compatible with twist helper bones on any custom avatar).
    /// </summary>
    private static void SolveArtLimpIK(float dt, ArtRig art, PhysicsRig physRig)
    {
        if (art.artHips == null ||
            art.artUpperLegLf == null || art.artLowerLegLf == null || art.artFootLf == null ||
            art.artUpperLegRt == null || art.artLowerLegRt == null || art.artFootRt == null)
            return;

        Vector3 vel = physRig.rbFeet != null ? physRig.rbFeet.velocity : Vector3.zero;
        float speed = Vector3.ProjectOnPlane(vel, Vector3.up).magnitude;

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        float limpIntensity = InjuryController.BothLegsInjured ? 1.0f : 0.72f;
        bool hurtLeft = InjuryController.LeftLegWounds > InjuryController.RightLegWounds;
        bool hurtRight = InjuryController.RightLegWounds >= InjuryController.LeftLegWounds && InjuryController.RightLegWounds > 0;

        if (speed < 0.20f)
        {
            // Subtle idle knee-favoring bend on the wounded leg (zero axial twist!)
            float idleBend = 14f * limpIntensity;
            if (hurtLeft)
                ApplySagittalLegFlex(art.artUpperLegLf, art.artLowerLegLf, art.artFootLf, torsoRight, hipFwdDeg: idleBend * 0.75f, kneeBackDeg: idleBend * 1.45f);
            if (hurtRight)
                ApplySagittalLegFlex(art.artUpperLegRt, art.artLowerLegRt, art.artFootRt, torsoRight, hipFwdDeg: idleBend * 0.75f, kneeBackDeg: idleBend * 1.45f);
            return;
        }

        _limpCycle += dt * (InjuryController.BothLegsInjured ? 5.2f : 6.2f);
        float hitch = Mathf.Max(0f, Mathf.Sin(_limpCycle));
        float hurtSideSign = hurtLeft && !hurtRight ? -1f : (hurtRight && !hurtLeft ? 1f : Mathf.Sign(Mathf.Cos(_limpCycle)));

        art.artHips.position += Vector3.down * (hitch * 0.055f * limpIntensity) + torsoRight * (hurtSideSign * hitch * 0.04f * limpIntensity);
        if (art.artSpine != null)
            art.artSpine.rotation = Quaternion.AngleAxis(-hurtSideSign * hitch * 6.5f * limpIntensity, torsoFwd) * art.artSpine.rotation;

        float strideFlex = (8f + hitch * 18f) * limpIntensity;
        if (hurtLeft)
            ApplySagittalLegFlex(art.artUpperLegLf, art.artLowerLegLf, art.artFootLf, torsoRight, hipFwdDeg: strideFlex * 0.75f, kneeBackDeg: strideFlex * 1.50f);
        if (hurtRight)
            ApplySagittalLegFlex(art.artUpperLegRt, art.artLowerLegRt, art.artFootRt, torsoRight, hipFwdDeg: strideFlex * 0.75f, kneeBackDeg: strideFlex * 1.50f);
    }

    private static void ApplySagittalLegFlex(
        Transform upper,
        Transform lower,
        Transform foot,
        Vector3 torsoRight,
        float hipFwdDeg,
        float kneeBackDeg)
    {
        if (upper == null || lower == null || foot == null)
            return;

        // Rotating thigh forward (negative around torsoRight) raises knee;
        // rotating shin backward (positive around torsoRight) bends knee relative to thigh!
        Quaternion thighRot = Quaternion.AngleAxis(-hipFwdDeg, torsoRight);
        upper.rotation = thighRot * upper.rotation;

        Quaternion kneeFlex = Quaternion.AngleAxis(kneeBackDeg, torsoRight);
        lower.rotation = kneeFlex * lower.rotation;

        // Net world tilt inherited by foot is (kneeBackDeg - hipFwdDeg); undo 90% so sole stays flat
        float netFootTilt = kneeBackDeg - hipFwdDeg;
        foot.rotation = Quaternion.AngleAxis(-netFootTilt * 0.90f, torsoRight) * foot.rotation;
    }

    private static void UpdateSteppingState(float dt, RigManager rig, PhysicsRig physRig, float progress)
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

        Vector3 pelvisPos = physRig.m_pelvis != null ? physRig.m_pelvis.position : rig.transform.position;
        Vector3 flatVel = physRig.rbFeet != null ? Vector3.ProjectOnPlane(physRig.rbFeet.velocity, Vector3.up) : Vector3.zero;
        Vector3 capturePoint = pelvisPos + flatVel * 0.22f + _stumbleDir * Mathf.Lerp(0.16f, 0.34f, progress);
        Vector3 footMid = (_leftFootPos + _rightFootPos) * 0.5f;

        Vector3 supportError = Vector3.ProjectOnPlane(capturePoint - footMid, Vector3.up);
        float maxStepTrigger = _briefTripMode ? 0.14f : 0.10f;

        if (_stumbleActive && (supportError.magnitude > maxStepTrigger || _swingLeg < 0))
        {
            float leftAhead = Vector3.Dot(Vector3.ProjectOnPlane(_leftFootPos - capturePoint, Vector3.up), -_stumbleDir);
            float rightAhead = Vector3.Dot(Vector3.ProjectOnPlane(_rightFootPos - capturePoint, Vector3.up), -_stumbleDir);
            int nextLeg = leftAhead >= rightAhead ? 0 : 1;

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
        Vector3 pelvisPos = physRig != null && physRig.m_pelvis != null ? physRig.m_pelvis.position : rig.transform.position;
        Vector3 flatVel = physRig != null && physRig.rbFeet != null ? Vector3.ProjectOnPlane(physRig.rbFeet.velocity, Vector3.up) : Vector3.zero;

        Vector3 torsoFwd = GetTorsoForward(physRig);
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;
        if (torsoRight.sqrMagnitude < 0.001f)
            torsoRight = Vector3.right;

        float sideSign = legIndex == 0 ? -1f : 1f;
        float stanceWidth = UnityEngine.Random.Range(0.12f, 0.23f);
        float strideLen = _briefTripMode
            ? UnityEngine.Random.Range(0.16f, 0.30f)
            : Mathf.Lerp(0.24f, 0.44f, progress);

        Vector3 desiredFlat = pelvisPos
            + flatVel * 0.18f
            + _stumbleDir * strideLen
            + torsoRight * (sideSign * stanceWidth);

        Vector3 currentPos = legIndex == 0 ? _leftFootPos : _rightFootPos;
        Vector3 grounded = RaycastFloor(desiredFlat, currentPos.y, out Vector3 normal);

        float minFootY = pelvisPos.y - (_restLegLength * 1.05f);
        float maxFootY = pelvisPos.y - 0.18f;
        grounded.y = Mathf.Clamp(grounded.y, minFootY, maxFootY);

        _swingLeg = legIndex;
        _swingProgress = 0f;
        _swingDuration = _briefTripMode ? 0.26f : Mathf.Lerp(0.23f, 0.16f, progress);
        _swingHeight = _briefTripMode ? 0.11f : Mathf.Lerp(0.13f, 0.21f, progress);
        _swingStartPos = currentPos;
        _swingTargetPos = grounded;
        _swingTargetNormal = normal;
    }

    /// <summary>
    /// Twist-free analytical Two-Bone Law-of-Cosines IK solver.
    /// Uses shortest-arc swing ONLY (never applies arbitrary axial twist that can flip legs 180 deg)
    /// and aligns end-effector ground orientation relative to world up delta instead of bone local axes.
    /// </summary>
    private static void SolveTwoBoneIK(
        Transform upper,
        Transform lower,
        Transform end,
        Quaternion lowerOrigRot,
        Quaternion endOrigRot,
        Vector3 targetPos,
        Vector3 poleDir,
        Vector3 torsoFwd,
        Vector3 groundNormal,
        float swingProgress,
        float weight,
        bool alignEndToGround = true)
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

        float minDist = Mathf.Max(Mathf.Abs(len1 - len2) + 0.04f, (len1 + len2) * 0.42f);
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

        Quaternion upperOrigRot = upper.rotation;
        Quaternion upperSwing = Quaternion.FromToRotation(curAB, dirABTarget);
        Quaternion upperTargetRot = upperSwing * upperOrigRot;

        if (IsFinite(upperTargetRot))
            upper.rotation = Quaternion.Slerp(upperOrigRot, upperTargetRot, weight);

        Vector3 bcAfter = end.position - lower.position;
        float bcAfterLen = bcAfter.magnitude;
        if (bcAfterLen > 0.01f)
        {
            Quaternion lowerDelta = Quaternion.FromToRotation(bcAfter / bcAfterLen, dirBCTarget);
            Quaternion lowerTargetRot = lowerDelta * lower.rotation;
            if (IsFinite(lowerTargetRot))
                lower.rotation = Quaternion.Slerp(lowerOrigRot, lowerTargetRot, weight);
        }

        if (alignEndToGround)
        {
            // Keep foot sole aligned to world ground normal by undoing only the lower-leg tilt relative to world up!
            Quaternion netLowerChange = lower.rotation * Quaternion.Inverse(lowerOrigRot);
            Vector3 tiltedUp = netLowerChange * Vector3.up;
            Vector3 upTarget = groundNormal.sqrMagnitude > 0.1f ? groundNormal.normalized : Vector3.up;
            Quaternion counterTilt = Quaternion.FromToRotation(tiltedUp, upTarget);
            Quaternion targetEndRot = counterTilt * end.rotation;

            if (swingProgress < 1f)
            {
                float droopDeg = Mathf.Sin(Mathf.Clamp01(swingProgress) * Mathf.PI) * 22f;
                Vector3 right = Vector3.Cross(upTarget, torsoFwd).normalized;
                if (right.sqrMagnitude > 0.01f)
                    targetEndRot = Quaternion.AngleAxis(droopDeg, right) * targetEndRot;
            }

            if (IsFinite(targetEndRot))
                end.rotation = Quaternion.Slerp(endOrigRot, targetEndRot, weight * 0.85f);
        }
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

    private static void InitializeFeetFromRig(RigManager rig)
    {
        Vector3 lPos = Vector3.zero;
        Vector3 rPos = Vector3.zero;
        bool found = false;

        PhysicsRig phys = rig?.physicsRig;
        if (phys?.legLf?.rbEnd != null && phys.legRt?.rbEnd != null)
        {
            lPos = phys.legLf.rbEnd.position;
            rPos = phys.legRt.rbEnd.position;
            found = true;
        }
        else if (rig?.animationRig?.m_footLf != null && rig.animationRig.m_footRt != null)
        {
            lPos = rig.animationRig.m_footLf.position;
            rPos = rig.animationRig.m_footRt.position;
            found = true;
        }

        if (!found)
        {
            _feetInitialized = false;
            return;
        }

        _leftFootPos = RaycastFloor(lPos, lPos.y, out _leftFootNormal);
        _rightFootPos = RaycastFloor(rPos, rPos.y, out _rightFootNormal);
        _swingLeg = -1;
        _swingProgress = 1f;
        _feetInitialized = true;
    }

    private static Vector3 GetTorsoForward(PhysicsRig physRig)
    {
        Vector3 f = Vector3.zero;
        if (physRig != null && physRig.m_head != null)
            f = Vector3.ProjectOnPlane(physRig.m_head.forward, Vector3.up);
        if (f.sqrMagnitude < 0.001f && physRig != null && physRig.m_pelvis != null)
            f = Vector3.ProjectOnPlane(physRig.m_pelvis.forward, Vector3.up);
        return f.sqrMagnitude > 0.001f ? f.normalized : Vector3.forward;
    }

    private static void EnsureCached(RigManager rig)
    {
        if (rig == null || _cachedRig == rig)
            return;

        _cachedRig = rig;
        BuildRaycastMask(rig);

        AnimationRig anim = rig.animationRig;
        if (anim != null && anim.m_hipLf != null && anim.m_kneeLf != null && anim.m_footLf != null)
        {
            float len = Vector3.Distance(anim.m_hipLf.position, anim.m_kneeLf.position)
                      + Vector3.Distance(anim.m_kneeLf.position, anim.m_footLf.position);
            _restLegLength = Mathf.Clamp(len, 0.35f, 2.2f);
        }
    }

    private static void BuildRaycastMask(RigManager rig)
    {
        int mask = ~0;
        mask &= ~(1 << 2);
        if (rig.physicsRig != null)
        {
            if (rig.physicsRig.m_pelvis != null)
                mask &= ~(1 << rig.physicsRig.m_pelvis.gameObject.layer);
            if (rig.physicsRig.rbFeet != null)
                mask &= ~(1 << rig.physicsRig.rbFeet.gameObject.layer);
        }
        _worldRaycastMask = mask;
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
