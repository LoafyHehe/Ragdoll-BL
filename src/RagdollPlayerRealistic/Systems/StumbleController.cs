using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives a firm, crouched 2-second backward stumble before a normal ragdoll fall.
/// Keeps KinematicLegs() and ballLocoEnabled ACTIVE so the legs actually bend, crouch,
/// and step backward instead of flopping around like spaghetti.
/// </summary>
public static class StumbleController
{
    public static bool IsStumbling { get; private set; }
    public static bool IsBriefLegStumble { get; private set; }

    private static float _elapsed;
    private static float _duration = 2.0f;
    private static float _nextStepImpulseTime;
    private static float _lateralSign = 1f;
    private static Vector3 _stumbleDir = Vector3.back;
    private static RigManager _targetRig;

    public static void BeginNormalStumble(RigManager rig, float duration)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.6f, duration);
        _elapsed = 0f;
        _nextStepImpulseTime = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        IsBriefLegStumble = false;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        // Keep legs firm & procedurally stepping (NO ShutdownLimb / PhysicalLegs during stumble!)
        physRig.KinematicLegs();
        if (!physRig.ballLocoEnabled)
            physRig.EnableBallLoco();

        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis.transform : rig.transform;
        Transform head = physRig.m_head != null ? physRig.m_head.transform : pelvis;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        _stumbleDir = forward.sqrMagnitude > 0.001f ? -forward.normalized : Vector3.back;

        // Start dropping immediately into a staggered crouch
        RigCrouchController.EnsureCached(rig, physRig);
        RigCrouchController.SetBaseTarget(0.18f);
        RigCrouchController.TriggerDip(0.14f);

        Rigidbody pelvisRb = pelvis.GetComponent<Rigidbody>();
        if (physRig.rbFeet != null)
            physRig.rbFeet.AddForce(_stumbleDir * 2.2f, ForceMode.VelocityChange);
        if (pelvisRb != null)
            pelvisRb.AddForce(_stumbleDir * 2.0f + Vector3.down * 1.4f, ForceMode.VelocityChange);
    }

    public static void BeginBriefLegStumble(RigManager rig, Vector3 pushDir, float duration)
    {
        if (rig == null || rig.physicsRig == null || IsStumbling)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.75f, duration);
        _elapsed = 0f;
        _nextStepImpulseTime = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        IsBriefLegStumble = true;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        // Firm crouched knee-buckle instead of floppy spaghetti legs!
        physRig.KinematicLegs();

        Vector3 flat = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.01f
            ? flat.normalized
            : (physRig.m_pelvis != null ? -physRig.m_pelvis.transform.forward : Vector3.back);

        RigCrouchController.EnsureCached(rig, physRig);
        RigCrouchController.SetBaseTarget(0.56f);
        RigCrouchController.TriggerDip(0.12f);

        Rigidbody pelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        if (physRig.rbFeet != null)
            physRig.rbFeet.AddForce(_stumbleDir * 1.9f, ForceMode.VelocityChange);
        if (pelvisRb != null)
            pelvisRb.AddForce(_stumbleDir * 1.5f + Vector3.down * 2.2f, ForceMode.VelocityChange);
    }

    public static void Cancel()
    {
        IsStumbling = false;
        IsBriefLegStumble = false;
        _elapsed = 0f;
        _targetRig = null;
    }

    public static void FixedUpdate(float fdt, RigBodyCache bodies)
    {
        if (!IsStumbling)
            return;

        if (_targetRig == null || _targetRig.physicsRig == null)
        {
            Cancel();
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
            Cancel();
            return;
        }

        // Smoothly follow facing direction while player keeps thumbstick steering!
        Vector3 curBack = -Vector3.ProjectOnPlane(head != null ? head.forward : pelvis.forward, Vector3.up);
        if (curBack.sqrMagnitude > 0.01f)
            _stumbleDir = Vector3.Slerp(_stumbleDir, curBack.normalized, fdt * 1.6f).normalized;

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;

        // Progressively crouch lower (0.18m -> 0.54m) as knees bend under the stagger
        RigCrouchController.SetBaseTarget(Mathf.Lerp(0.18f, 0.54f, progress * progress));

        Rigidbody pelvisRb = bodies.PelvisRb;
        Rigidbody chestRb = bodies.ChestRb;
        Rigidbody headRb = bodies.HeadRb;
        Rigidbody feetRb = physRig.rbFeet;
        Rigidbody kneeRb = physRig.rbKnee;

        // Rhythmic backward stagger steps (keeps legs firmly stepping!)
        if (_elapsed >= _nextStepImpulseTime)
        {
            _lateralSign = -_lateralSign;
            _nextStepImpulseTime = _elapsed + Mathf.Lerp(0.40f, 0.28f, progress);
            RigCrouchController.TriggerDip(Mathf.Lerp(0.08f, 0.16f, progress));

            float beatStrength = Mathf.Lerp(1.65f, 3.35f, progress);
            Vector3 lat = rightAxis * (_lateralSign * Mathf.Lerp(0.55f, 1.25f, progress));
            Vector3 footKick = _stumbleDir * (beatStrength * 0.90f) + lat * 0.65f;
            Vector3 upperKick = _stumbleDir * (beatStrength * 1.15f) + lat * 0.40f;

            if (feetRb != null)
                feetRb.AddForce(footKick, ForceMode.VelocityChange);

            if (kneeRb != null)
                kneeRb.AddForce(footKick * 0.65f, ForceMode.VelocityChange);

            if (pelvisRb != null)
            {
                pelvisRb.AddForce(upperKick * 0.75f + Vector3.down * Mathf.Lerp(0.5f, 1.6f, progress), ForceMode.VelocityChange);
                pelvisRb.angularVelocity += rightAxis * Mathf.Lerp(1.8f, 4.6f, progress);
            }

            if (chestRb != null && chestRb != pelvisRb)
            {
                chestRb.AddForce(upperKick * 1.1f, ForceMode.VelocityChange);
                chestRb.angularVelocity += rightAxis * Mathf.Lerp(2.4f, 5.8f, progress);
            }
        }

        // Progressive lean-back torque over the full 2 seconds
        float leanPush = Mathf.Lerp(1.6f, 8.2f, progress * progress) * fdt;
        Vector3 continuousBack = _stumbleDir * leanPush;

        if (pelvisRb != null)
        {
            pelvisRb.AddForce(continuousBack * 0.85f, ForceMode.VelocityChange);
            pelvisRb.angularVelocity += rightAxis * (Mathf.Lerp(2.0f, 8.8f, progress * progress) * fdt);
        }

        if (chestRb != null && chestRb != pelvisRb)
        {
            chestRb.AddForce(continuousBack * 1.15f, ForceMode.VelocityChange);
            chestRb.angularVelocity += rightAxis * (Mathf.Lerp(2.6f, 10.5f, progress * progress) * fdt);
        }

        if (headRb != null)
        {
            headRb.AddForce(continuousBack * 0.8f, ForceMode.VelocityChange);
        }

        // Only drop into full ragdoll at the end of the 2-second crouched stagger
        if (_elapsed >= _duration)
        {
            FinishFallOver(_targetRig, bodies, rightAxis);
        }
    }

    private static void UpdateBriefLegStumble(PhysicsRig physRig, RigBodyCache bodies, float progress, float fdt)
    {
        // Hold a deep shaky crouched knee-drop and strongly slow horizontal movement
        RigCrouchController.SetBaseTarget(progress < 0.7f ? 0.56f : Mathf.Lerp(0.56f, 0.34f, (progress - 0.7f) / 0.3f));

        Rigidbody locoRb = physRig.rbFeet != null ? physRig.rbFeet : bodies.PelvisRb;
        if (locoRb != null)
        {
            Vector3 vel = locoRb.velocity;
            Vector3 flat = Vector3.ProjectOnPlane(vel, Vector3.up);
            float maxSpeed = progress < 0.7f ? 0.55f : 1.05f;
            if (flat.magnitude > maxSpeed)
            {
                Vector3 clamped = flat * (maxSpeed / flat.magnitude);
                locoRb.velocity = new Vector3(clamped.x, vel.y, clamped.z);
            }
        }

        if (bodies.PelvisRb != null && progress < 0.65f)
        {
            Vector3 wobbleAxis = physRig.m_pelvis != null ? physRig.m_pelvis.transform.forward : Vector3.forward;
            bodies.PelvisRb.angularVelocity += wobbleAxis * (_lateralSign * 3.8f * fdt);
        }

        if (progress >= 1.0f)
        {
            Cancel();
        }
    }

    private static void FinishFallOver(RigManager rig, RigBodyCache bodies, Vector3 rightAxis)
    {
        Vector3 finalBack = _stumbleDir;
        Cancel();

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
