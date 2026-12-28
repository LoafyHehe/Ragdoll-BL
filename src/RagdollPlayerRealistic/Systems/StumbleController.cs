using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives a realistic, crouched procedural-IK stumble synced between physical VR locomotion
/// (rbFeet stagger bursts, pelvis/chest leanback, knee-buckle dips, directional haptics)
/// and ProceduralStumbleIK (capture-point foot stepping, Two-Bone IK legs, windmill arms).
/// </summary>
public static class StumbleController
{
    public static bool IsStumbling { get; private set; }
    public static bool IsBriefLegStumble { get; private set; }

    private static float _elapsed;
    private static float _duration = 2.0f;
    private static float _nextFallbackPulseTime;
    private static float _lateralSign = 1f;
    private static Vector3 _stumbleDir = Vector3.back;
    private static Vector3 _staggerVel = Vector3.zero;
    private static RigManager _targetRig;

    public static void BeginNormalStumble(RigManager rig, float duration)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.6f, duration);
        _elapsed = 0f;
        _nextFallbackPulseTime = 0.28f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        IsBriefLegStumble = false;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        physRig.KinematicLegs();
        if (!physRig.ballLocoEnabled)
            physRig.EnableBallLoco();

        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis.transform : rig.transform;
        Transform head = physRig.m_head != null ? physRig.m_head.transform : pelvis;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        _stumbleDir = forward.sqrMagnitude > 0.001f ? -forward.normalized : Vector3.back;
        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
        _staggerVel = _stumbleDir * 2.25f + rightAxis * (_lateralSign * 0.55f);

        // Start procedural IK stepping & windmill balance arms immediately
        ProceduralStumbleIK.Begin(rig, _stumbleDir, _lateralSign, _duration, isBriefLegStumble: false);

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
            pelvisRb.AddForce(_stumbleDir * 1.9f + Vector3.down * 1.2f, ForceMode.VelocityChange);
        }
    }

    public static void BeginBriefLegStumble(RigManager rig, Vector3 pushDir, float duration)
    {
        if (rig == null || rig.physicsRig == null || IsStumbling)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.75f, duration);
        _elapsed = 0f;
        _nextFallbackPulseTime = 0.25f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        IsBriefLegStumble = true;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        physRig.KinematicLegs();

        Vector3 flat = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.01f
            ? flat.normalized
            : (physRig.m_pelvis != null ? -physRig.m_pelvis.transform.forward : Vector3.back);

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
        _staggerVel = _stumbleDir * 1.65f + rightAxis * (_lateralSign * 0.65f);

        ProceduralStumbleIK.Begin(rig, _stumbleDir, _lateralSign, _duration, isBriefLegStumble: true);

        RigCrouchController.EnsureCached(rig, physRig);
        RigCrouchController.SetBaseTarget(0.38f);
        RigCrouchController.TriggerDip(0.12f);

        Rigidbody pelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        if (physRig.rbFeet != null)
        {
            Vector3 v = physRig.rbFeet.velocity;
            physRig.rbFeet.velocity = new Vector3(_staggerVel.x, v.y, _staggerVel.z);
        }
        if (pelvisRb != null)
        {
            pelvisRb.AddForce(_stumbleDir * 1.4f + Vector3.down * 1.8f, ForceMode.VelocityChange);
        }
    }

    public static void Cancel(bool immediate = false)
    {
        IsStumbling = false;
        IsBriefLegStumble = false;
        _elapsed = 0f;
        _staggerVel = Vector3.zero;
        _targetRig = null;
        RigCrouchController.SetBaseTarget(0f);
        ProceduralStumbleIK.Stop(immediate);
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

        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis.transform : null;
        Transform head = physRig.m_head != null ? physRig.m_head.transform : null;
        if (pelvis == null)
        {
            Cancel(immediate: true);
            return;
        }

        // Smoothly adapt stumble direction while preserving player head orientation
        Vector3 curBack = -Vector3.ProjectOnPlane(head != null ? head.forward : pelvis.forward, Vector3.up);
        if (curBack.sqrMagnitude > 0.01f)
            _stumbleDir = Vector3.Slerp(_stumbleDir, curBack.normalized, fdt * 1.5f).normalized;

        ProceduralStumbleIK.UpdateStumbleDirection(_stumbleDir);
        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;

        // Progressive physical knee-buckle crouch depth
        RigCrouchController.SetBaseTarget(Mathf.Lerp(0.14f, 0.44f, progress * progress));

        Rigidbody pelvisRb = bodies.PelvisRb;
        Rigidbody chestRb = bodies.ChestRb;
        Rigidbody feetRb = physRig.rbFeet;

        // Sync physical lurch & haptics directly with each procedural IK foot strike!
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
            float lurchSpeed = Mathf.Lerp(1.85f, 3.25f, progress);
            _staggerVel = _stumbleDir * lurchSpeed + rightAxis * (sideDir * Mathf.Lerp(0.45f, 1.15f, progress));

            RigCrouchController.TriggerDip(Mathf.Lerp(0.07f, 0.15f, progress));

            if (footSide == 0)
                HapticsFeedback.PulseLeft(0.32f, 0.06f);
            else
                HapticsFeedback.PulseRight(0.32f, 0.06f);

            if (pelvisRb != null)
            {
                pelvisRb.AddForce(_stumbleDir * Mathf.Lerp(1.1f, 2.2f, progress) + Vector3.down * Mathf.Lerp(0.5f, 1.3f, progress), ForceMode.VelocityChange);
                pelvisRb.angularVelocity += rightAxis * Mathf.Lerp(1.6f, 4.0f, progress);
            }

            if (chestRb != null && chestRb != pelvisRb)
            {
                chestRb.AddForce(_stumbleDir * Mathf.Lerp(1.4f, 2.6f, progress), ForceMode.VelocityChange);
                chestRb.angularVelocity += rightAxis * Mathf.Lerp(2.0f, 4.8f, progress);
            }
        }

        // Actively apply stagger velocity onto rbFeet so ballLoco doesn't freeze the VR player in place
        _staggerVel = Vector3.MoveTowards(_staggerVel, _stumbleDir * Mathf.Lerp(0.85f, 1.95f, progress), fdt * 2.2f);
        if (feetRb != null && !feetRb.isKinematic)
        {
            Vector3 vel = feetRb.velocity;
            Vector3 curHoriz = Vector3.ProjectOnPlane(vel, Vector3.up);
            Vector3 blended = curHoriz * 0.35f + _staggerVel;
            feetRb.velocity = new Vector3(blended.x, vel.y, blended.z);
        }

        // Continuous lean-back angular momentum leading into the fall
        float leanTorque = Mathf.Lerp(1.8f, 7.2f, progress * progress) * fdt;
        if (pelvisRb != null)
            pelvisRb.angularVelocity += rightAxis * leanTorque;
        if (chestRb != null && chestRb != pelvisRb)
            chestRb.angularVelocity += rightAxis * (leanTorque * 1.25f);

        if (_elapsed >= _duration)
        {
            FinishFallOver(_targetRig, bodies, rightAxis);
        }
    }

    private static void UpdateBriefLegStumble(PhysicsRig physRig, RigBodyCache bodies, float progress, float fdt)
    {
        RigCrouchController.SetBaseTarget(progress < 0.65f ? 0.38f : Mathf.Lerp(0.38f, 0f, (progress - 0.65f) / 0.35f));

        if (ProceduralStumbleIK.ConsumeStepPlantedEvent(out int footSide))
        {
            float sideDir = footSide == 0 ? -1f : 1f;
            Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;
            _staggerVel = _stumbleDir * Mathf.Lerp(1.55f, 0.75f, progress) + rightAxis * (sideDir * 0.55f);
            RigCrouchController.TriggerDip(0.10f);

            if (footSide == 0)
                HapticsFeedback.PulseLeft(0.28f, 0.05f);
            else
                HapticsFeedback.PulseRight(0.28f, 0.05f);
        }

        _staggerVel = Vector3.MoveTowards(_staggerVel, Vector3.zero, fdt * 2.8f);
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
            Vector3 wobbleAxis = physRig.m_pelvis != null ? physRig.m_pelvis.transform.forward : Vector3.forward;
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
        Cancel(immediate: true);

        // Restore joint crouch offsets cleanly BEFORE handing body over to full ragdoll physics
        RigCrouchController.ClearImmediate();
        RagdollPlayerMod.SetModRagdollOwnership(true);

        if (rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;

        if (ModConfig.Mode == RagdollMode.LIMP)
        {
            physRig.ShutdownRig();
        }

        physRig.RagdollRig();

        if (ModConfig.Mode == RagdollMode.ARM_CONTROL)
        {
            physRig.DisableBallLoco();
            physRig.PhysicalLegs();
            physRig.legLf?.ShutdownLimb();
            physRig.legRt?.ShutdownLimb();
        }

        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(finalBack * 2.8f + Vector3.down * 1.8f, ForceMode.VelocityChange);
            bodies.PelvisRb.angularVelocity += rightAxis * 3.8f;
        }
        if (bodies.ChestRb != null && bodies.ChestRb != bodies.PelvisRb)
        {
            bodies.ChestRb.AddForce(finalBack * 3.2f, ForceMode.VelocityChange);
        }
    }
}
