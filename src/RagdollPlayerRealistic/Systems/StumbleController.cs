using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives a realistic Euphoria-style active-ragdoll stumble synced between physical VR locomotion
/// (PhysicalLegs with Servo muscle modulation, rbFeet stagger bursts, pelvis/chest leanback,
/// knee-buckle dips, directional haptics) and ProceduralStumbleIK (Capture-Point stepping &amp; Two-Bone IK).
/// </summary>
public static class StumbleController
{
    public static bool IsStumbling { get; private set; }
    public static bool IsBriefLegStumble { get; private set; }

    private static float _elapsed;
    private static float _duration = 2.0f;
    private static float _nextFallbackPulseTime;
    private static float _lateralSign = 1f;
    private static bool _recoverable;
    private static Vector3 _stumbleDir = Vector3.back;
    private static Vector3 _staggerVel = Vector3.zero;
    private static RigManager _targetRig;

    public static void BeginNormalStumble(RigManager rig, float duration, bool recoverable = false)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis : rig.transform;
        Transform head = physRig.m_head != null ? physRig.m_head : pelvis;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        Vector3 dir = forward.sqrMagnitude > 0.001f ? -forward.normalized : Vector3.back;
        BeginDirectionalStumble(rig, dir, duration, recoverable);
    }

    public static void BeginDirectionalStumble(RigManager rig, Vector3 pushDir, float duration, bool recoverable)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.6f, duration);
        _elapsed = 0f;
        _nextFallbackPulseTime = 0.26f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _recoverable = recoverable;
        IsBriefLegStumble = false;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        // Enable REAL colliding physical legs (WITHOUT ShutdownLimb!) so Euphoria Servo muscles + IK control them!
        physRig.PhysicalLegs();
        if (!physRig.ballLocoEnabled)
            physRig.EnableBallLoco();

        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis : rig.transform;
        Vector3 flatDir = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        if (flatDir.sqrMagnitude < 0.001f)
            flatDir = -Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        _stumbleDir = flatDir.sqrMagnitude > 0.001f ? flatDir.normalized : Vector3.back;
        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
        _staggerVel = _stumbleDir * (recoverable ? 1.85f : 2.35f) + rightAxis * (_lateralSign * 0.60f);

        ProceduralStumbleIK.Begin(rig, _stumbleDir, _lateralSign, _duration, isBriefLegStumble: false);
        EuphoriaAnimator.Play(EuphoriaAnimClip.StaggerBack, _lateralSign, recoverable ? 0.85f : 1.05f);

        RigCrouchController.EnsureCached(rig, physRig);
        RigCrouchController.SetBaseTarget(0.14f);
        RigCrouchController.TriggerDip(0.12f);

        Rigidbody pelvisRb = pelvis.GetComponent<Rigidbody>();
        if (physRig.rbFeet != null)
        {
            Vector3 v = physRig.rbFeet.velocity;
            physRig.rbFeet.velocity = new Vector3(_staggerVel.x, v.y, _staggerVel.z);
        }
        if (pelvisRb != null)
        {
            pelvisRb.AddForce(_stumbleDir * (recoverable ? 1.45f : 2.0f) + Vector3.down * 1.2f, ForceMode.VelocityChange);
        }
    }

    public static void BeginBriefLegStumble(RigManager rig, Vector3 pushDir, float duration)
    {
        if (rig == null || rig.physicsRig == null || IsStumbling)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.75f, duration);
        _elapsed = 0f;
        _nextFallbackPulseTime = 0.24f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _recoverable = true;
        IsBriefLegStumble = true;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        physRig.PhysicalLegs();

        Vector3 flat = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.01f
            ? flat.normalized
            : (physRig.m_pelvis != null ? -physRig.m_pelvis.forward : Vector3.back);

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
        _staggerVel = _stumbleDir * 1.75f + rightAxis * (_lateralSign * 0.65f);

        ProceduralStumbleIK.Begin(rig, _stumbleDir, _lateralSign, _duration, isBriefLegStumble: true);
        EuphoriaAnimator.Play(EuphoriaAnimClip.StaggerTrip, _lateralSign, 1.0f);

        RigCrouchController.EnsureCached(rig, physRig);
        RigCrouchController.SetBaseTarget(0.36f);
        RigCrouchController.TriggerDip(0.12f);

        Rigidbody pelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        if (physRig.rbFeet != null)
        {
            Vector3 v = physRig.rbFeet.velocity;
            physRig.rbFeet.velocity = new Vector3(_staggerVel.x, v.y, _staggerVel.z);
        }
        if (pelvisRb != null)
        {
            pelvisRb.AddForce(_stumbleDir * 1.5f + Vector3.down * 1.8f, ForceMode.VelocityChange);
        }
    }

    public static void Cancel(bool immediate = false)
    {
        RigManager rig = _targetRig;
        IsStumbling = false;
        IsBriefLegStumble = false;
        _recoverable = false;
        _elapsed = 0f;
        _staggerVel = Vector3.zero;
        _targetRig = null;

        RigCrouchController.SetBaseTarget(0f);

        PhysicsRig physRig = rig != null ? rig.physicsRig : null;
        ProceduralStumbleIK.Stop(immediate, physRig);
        EuphoriaAnimator.Stop(immediate);

        if (physRig != null && (physRig.torso == null || !physRig.torso.shutdown))
        {
            ProceduralStumbleIK.RestoreDrives(physRig);
            physRig.KinematicLegs();
        }
    }

    public static void FixedUpdate(float fdt, RigBodyCache bodies)
    {
        if (!IsStumbling)
            return;

        if (_targetRig == null || _targetRig.physicsRig == null)
        {
            Cancel(immediate: true);
            return;
        }

        PhysicsRig physRig = _targetRig.physicsRig;
        _elapsed += fdt;
        float progress = Mathf.Clamp01(_elapsed / _duration);

        if (IsBriefLegStumble)
        {
            UpdateBriefLegStumble(physRig, bodies, progress, fdt);
            return;
        }

        Transform pelvis = physRig.m_pelvis;
        Transform head = physRig.m_head;
        if (pelvis == null)
        {
            Cancel(immediate: true);
            return;
        }

        // Custom thumbstick movement system during stumbles: lets the player steer/fight their stumble!
        Vector3 stickMove = ModConfig.RagdollMoveControl
            ? RagdollPhysicsEnhancer.GetThumbstickMoveWorld(_targetRig, physRig)
            : Vector3.zero;

        if (!_recoverable && stickMove.sqrMagnitude < 0.04f)
        {
            Vector3 curBack = -Vector3.ProjectOnPlane(head != null ? head.forward : pelvis.forward, Vector3.up);
            if (curBack.sqrMagnitude > 0.01f)
                _stumbleDir = Vector3.Slerp(_stumbleDir, curBack.normalized, fdt * 1.5f).normalized;
        }
        else if (stickMove.sqrMagnitude >= 0.04f)
        {
            _stumbleDir = Vector3.Slerp(_stumbleDir, stickMove.normalized, fdt * 3.4f).normalized;
        }

        ProceduralStumbleIK.UpdateStumbleDirection(_stumbleDir);
        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;

        RigCrouchController.SetBaseTarget(Mathf.Lerp(0.14f, _recoverable ? 0.28f : 0.42f, progress * progress));

        Rigidbody pelvisRb = bodies.PelvisRb;
        Rigidbody chestRb = bodies.ChestRb;
        Rigidbody feetRb = physRig.rbFeet;

        // Check real physical obstacle trip while stepping
        if (ProceduralStumbleIK.ConsumeFootSnagEvent())
        {
            HapticsFeedback.PulseBoth(0.45f, 0.08f);
            if (chestRb != null)
            {
                chestRb.AddForce(_stumbleDir * 1.8f + Vector3.down * 1.1f, ForceMode.VelocityChange);
                chestRb.angularVelocity += rightAxis * 3.2f;
            }
            // Heavy obstacle snag drops a borderline stumble into full staggerFall
            if (_elapsed > 0.45f && physRig.m_chest != null && Vector3.Angle(physRig.m_chest.up, Vector3.up) > 30f)
            {
                FinishFallOver(_targetRig, bodies, rightAxis);
                return;
            }
        }

        bool planted = ProceduralStumbleIK.ConsumeStepPlantedEvent(out int footSide);
        if (!planted && _elapsed >= _nextFallbackPulseTime)
        {
            planted = true;
            footSide = _lateralSign < 0f ? 0 : 1;
            _lateralSign = -_lateralSign;
        }

        if (planted)
        {
            _nextFallbackPulseTime = _elapsed + Mathf.Lerp(0.32f, 0.22f, progress);
            float sideDir = footSide == 0 ? -1f : 1f;
            float lurchSpeed = Mathf.Lerp(_recoverable ? 1.55f : 1.90f, _recoverable ? 1.85f : 3.35f, progress);
            _staggerVel = _stumbleDir * lurchSpeed + rightAxis * (sideDir * Mathf.Lerp(0.45f, 1.15f, progress)) + stickMove * 0.95f;

            RigCrouchController.TriggerDip(Mathf.Lerp(0.07f, 0.15f, progress));

            if (footSide == 0)
                HapticsFeedback.PulseLeft(0.32f, 0.06f);
            else
                HapticsFeedback.PulseRight(0.32f, 0.06f);

            if (pelvisRb != null)
            {
                pelvisRb.AddForce(_stumbleDir * Mathf.Lerp(1.0f, _recoverable ? 1.35f : 2.3f, progress) + Vector3.down * Mathf.Lerp(0.5f, 1.1f, progress), ForceMode.VelocityChange);
                pelvisRb.angularVelocity += rightAxis * Mathf.Lerp(1.4f, _recoverable ? 2.4f : 4.0f, progress);
            }

            if (chestRb != null && chestRb != pelvisRb)
            {
                chestRb.AddForce(_stumbleDir * Mathf.Lerp(1.2f, _recoverable ? 1.6f : 2.7f, progress), ForceMode.VelocityChange);
                chestRb.angularVelocity += rightAxis * Mathf.Lerp(1.8f, _recoverable ? 2.8f : 4.8f, progress);
            }
        }

        Vector3 desiredBase = _stumbleDir * Mathf.Lerp(0.9f, _recoverable ? 1.1f : 2.0f, progress) + stickMove * 1.45f;
        _staggerVel = Vector3.MoveTowards(_staggerVel, desiredBase, fdt * 2.8f);
        if (feetRb != null && !feetRb.isKinematic)
        {
            Vector3 vel = feetRb.velocity;
            Vector3 curHoriz = Vector3.ProjectOnPlane(vel, Vector3.up);
            Vector3 blended = curHoriz * 0.35f + _staggerVel;
            feetRb.velocity = new Vector3(blended.x, vel.y, blended.z);
        }

        float leanTorque = Mathf.Lerp(1.8f, _recoverable ? 3.8f : 7.2f, progress * progress) * fdt;
        if (pelvisRb != null)
            pelvisRb.angularVelocity += rightAxis * leanTorque;
        if (chestRb != null && chestRb != pelvisRb)
            chestRb.angularVelocity += rightAxis * (leanTorque * 1.25f);

        // Euphoria bodyBalance check: severe tilt collapses early; stable recoverable stumbles catch themselves!
        Transform chestTf = physRig.m_chest != null ? physRig.m_chest : pelvis;
        float tiltDeg = Vector3.Angle(chestTf.up, Vector3.up);
        float balanceErr = ProceduralStumbleIK.GetBalanceErrorMeters(physRig);

        if (_recoverable && ModConfig.EuphoriaRecovery && progress >= 0.72f && tiltDeg < 24f && balanceErr < 0.28f)
        {
            Cancel(immediate: false);
            return;
        }

        if ((tiltDeg > 44f && _elapsed > 0.35f) || _elapsed >= _duration)
        {
            if (_recoverable && ModConfig.EuphoriaRecovery && tiltDeg < 26f && balanceErr < 0.32f)
                Cancel(immediate: false);
            else
                FinishFallOver(_targetRig, bodies, rightAxis);
        }
    }

    private static void UpdateBriefLegStumble(PhysicsRig physRig, RigBodyCache bodies, float progress, float fdt)
    {
        RigCrouchController.SetBaseTarget(progress < 0.65f ? 0.36f : Mathf.Lerp(0.36f, 0f, (progress - 0.65f) / 0.35f));

        Vector3 stickMove = ModConfig.RagdollMoveControl
            ? RagdollPhysicsEnhancer.GetThumbstickMoveWorld(_targetRig, physRig)
            : Vector3.zero;
        if (stickMove.sqrMagnitude >= 0.04f)
        {
            _stumbleDir = Vector3.Slerp(_stumbleDir, stickMove.normalized, fdt * 3.0f).normalized;
            ProceduralStumbleIK.UpdateStumbleDirection(_stumbleDir);
        }

        if (ProceduralStumbleIK.ConsumeStepPlantedEvent(out int footSide))
        {
            float sideDir = footSide == 0 ? -1f : 1f;
            Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
            _staggerVel = _stumbleDir * Mathf.Lerp(1.60f, 0.75f, progress) + rightAxis * (sideDir * 0.55f) + stickMove * 0.85f;
            RigCrouchController.TriggerDip(0.10f);

            if (footSide == 0)
                HapticsFeedback.PulseLeft(0.28f, 0.05f);
            else
                HapticsFeedback.PulseRight(0.28f, 0.05f);
        }

        _staggerVel = Vector3.MoveTowards(_staggerVel, stickMove * 1.15f, fdt * 2.8f);
        Rigidbody locoRb = physRig.rbFeet != null ? physRig.rbFeet : bodies.PelvisRb;
        if (locoRb != null && !locoRb.isKinematic)
        {
            Vector3 vel = locoRb.velocity;
            Vector3 flat = Vector3.ProjectOnPlane(vel, Vector3.up) * 0.45f + _staggerVel;
            float maxSpeed = progress < 0.7f ? 1.45f : 1.75f;
            if (flat.magnitude > maxSpeed)
                flat = flat * (maxSpeed / flat.magnitude);
            locoRb.velocity = new Vector3(flat.x, vel.y, flat.z);
        }

        if (bodies.PelvisRb != null && progress < 0.65f)
        {
            Vector3 wobbleAxis = physRig.m_pelvis != null ? physRig.m_pelvis.forward : Vector3.forward;
            bodies.PelvisRb.angularVelocity += wobbleAxis * (_lateralSign * 3.4f * fdt);
        }

        if (progress >= 1.0f)
        {
            Cancel(immediate: false);
        }
    }

    private static void FinishFallOver(RigManager rig, RigBodyCache bodies, Vector3 rightAxis)
    {
        Vector3 finalBack = _stumbleDir;
        IsStumbling = false;
        IsBriefLegStumble = false;
        _recoverable = false;
        _elapsed = 0f;
        _staggerVel = Vector3.zero;
        _targetRig = null;

        ProceduralStumbleIK.Stop(immediate: true, rig?.physicsRig);
        EuphoriaAnimator.Stop(immediate: true);
        RigCrouchController.ClearImmediate();
        RagdollPlayerMod.SetModRagdollOwnership(true);

        if (rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        RagdollPhysicsEnhancer.ApplyRagdollState(rig, physRig, bodies);

        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(finalBack * 2.8f + Vector3.down * 1.8f, ForceMode.VelocityChange);
            bodies.PelvisRb.angularVelocity += rightAxis * 3.8f;
        }
        if (bodies.ChestRb != null && bodies.ChestRb != pelvisRbFallback(bodies))
        {
            bodies.ChestRb.AddForce(finalBack * 3.2f, ForceMode.VelocityChange);
        }
    }

    private static Rigidbody pelvisRbFallback(RigBodyCache bodies) => bodies?.PelvisRb;
}
