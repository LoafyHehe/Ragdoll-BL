using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives a real, unmistakable 2-second backward stumble before a normal ragdoll fall.
/// Pushes rbFeet (Bonelab's locomotion ball) directly with VelocityChange impulses so
/// procedural walking legs actually step backward trying to catch balance while the
/// player can still steer and fight back during the stumble.
/// </summary>
public static class StumbleController
{
    public static bool IsStumbling { get; private set; }
    public static bool IsBriefLegStumble { get; private set; }

    private static float _elapsed;
    private static float _duration = 2.0f;
    private static float _nextStepImpulseTime;
    private static float _lateralSign = 1f;
    private static bool _legsBuckled;
    private static Vector3 _stumbleDir = Vector3.back;
    private static RigManager _targetRig;

    public static void BeginNormalStumble(RigManager rig, float duration)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.5f, duration);
        _elapsed = 0f;
        _nextStepImpulseTime = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _legsBuckled = false;
        IsBriefLegStumble = false;
        IsStumbling = true;

        PhysicsRig physRig = rig.physicsRig;
        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis.transform : rig.transform;
        Transform head = physRig.m_head != null ? physRig.m_head.transform : pelvis;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        _stumbleDir = forward.sqrMagnitude > 0.001f ? -forward.normalized : Vector3.back;

        // Immediate initial jolt so the player immediately feels themselves knocked off balance
        Rigidbody pelvisRb = pelvis.GetComponent<Rigidbody>();
        if (physRig.rbFeet != null)
            physRig.rbFeet.AddForce(_stumbleDir * 2.4f, ForceMode.VelocityChange);
        if (pelvisRb != null)
            pelvisRb.AddForce(_stumbleDir * 2.6f, ForceMode.VelocityChange);
    }

    public static void BeginBriefLegStumble(RigManager rig, Vector3 pushDir, float duration)
    {
        if (rig == null || rig.physicsRig == null || IsStumbling)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.65f, duration);
        _elapsed = 0f;
        _nextStepImpulseTime = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _legsBuckled = true;
        IsBriefLegStumble = true;
        IsStumbling = true;

        Vector3 flat = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        PhysicsRig physRig = rig.physicsRig;
        _stumbleDir = flat.sqrMagnitude > 0.01f
            ? flat.normalized
            : (physRig.m_pelvis != null ? -physRig.m_pelvis.transform.forward : Vector3.back);

        // Cut leg stiffness immediately so both-legs injury causes a real trip/fall
        physRig.PhysicalLegs();
        physRig.legLf?.ShutdownLimb();
        physRig.legRt?.ShutdownLimb();

        Rigidbody pelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        if (physRig.rbFeet != null)
            physRig.rbFeet.AddForce(_stumbleDir * 2.8f + Vector3.down * 1.4f, ForceMode.VelocityChange);
        if (pelvisRb != null)
            pelvisRb.AddForce(_stumbleDir * 2.6f + Vector3.down * 2.8f, ForceMode.VelocityChange);
    }

    public static void Cancel()
    {
        IsStumbling = false;
        IsBriefLegStumble = false;
        _elapsed = 0f;
        _legsBuckled = false;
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
            UpdateBriefLegStumble(physRig, bodies, progress);
            return;
        }

        Transform pelvis = physRig.m_pelvis != null ? physRig.m_pelvis.transform : null;
        Transform head = physRig.m_head != null ? physRig.m_head.transform : null;
        if (pelvis == null)
        {
            Cancel();
            return;
        }

        // Gently follow player's facing direction while keeping ball locomotion active so they can steer!
        Vector3 curBack = -Vector3.ProjectOnPlane(head != null ? head.forward : pelvis.forward, Vector3.up);
        if (curBack.sqrMagnitude > 0.01f)
            _stumbleDir = Vector3.Slerp(_stumbleDir, curBack.normalized, fdt * 1.6f).normalized;

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;

        Rigidbody pelvisRb = bodies.PelvisRb;
        Rigidbody chestRb = bodies.ChestRb;
        Rigidbody headRb = bodies.HeadRb;
        Rigidbody feetRb = physRig.rbFeet;
        Rigidbody kneeRb = physRig.rbKnee;

        // Rhythmic VelocityChange stumble beats overpower Bonelab's upright PD springs
        if (_elapsed >= _nextStepImpulseTime)
        {
            _lateralSign = -_lateralSign;
            _nextStepImpulseTime = _elapsed + Mathf.Lerp(0.38f, 0.28f, progress);

            float beatStrength = Mathf.Lerp(1.85f, 3.65f, progress);
            Vector3 lat = rightAxis * (_lateralSign * Mathf.Lerp(0.55f, 1.35f, progress));
            Vector3 footKick = _stumbleDir * (beatStrength * 0.95f) + lat * 0.7f;
            Vector3 upperKick = _stumbleDir * (beatStrength * 1.15f) + lat * 0.45f + Vector3.down * Mathf.Lerp(0.25f, 1.3f, progress);

            if (feetRb != null)
                feetRb.AddForce(footKick, ForceMode.VelocityChange);

            if (kneeRb != null)
                kneeRb.AddForce(footKick * 0.75f + Vector3.down * (progress * 1.1f), ForceMode.VelocityChange);

            if (pelvisRb != null)
            {
                pelvisRb.AddForce(upperKick * 0.85f, ForceMode.VelocityChange);
                pelvisRb.angularVelocity += rightAxis * Mathf.Lerp(1.6f, 4.8f, progress);
            }

            if (chestRb != null && chestRb != pelvisRb)
            {
                chestRb.AddForce(upperKick * 1.15f, ForceMode.VelocityChange);
                chestRb.angularVelocity += rightAxis * Mathf.Lerp(2.2f, 5.8f, progress);
            }
        }

        // Continuous progressive lean-back over the full 2 seconds
        float leanPush = Mathf.Lerp(1.8f, 9.2f, progress * progress) * fdt;
        Vector3 continuousBack = _stumbleDir * leanPush;

        if (pelvisRb != null)
        {
            pelvisRb.AddForce(continuousBack * 0.9f + Vector3.down * (progress * 2.8f * fdt), ForceMode.VelocityChange);
            pelvisRb.angularVelocity += rightAxis * (Mathf.Lerp(2.0f, 9.5f, progress * progress) * fdt);
        }

        if (chestRb != null && chestRb != pelvisRb)
        {
            chestRb.AddForce(continuousBack * 1.2f, ForceMode.VelocityChange);
            chestRb.angularVelocity += rightAxis * (Mathf.Lerp(2.5f, 11.0f, progress * progress) * fdt);
        }

        if (headRb != null)
        {
            headRb.AddForce(continuousBack * 0.85f, ForceMode.VelocityChange);
        }

        // Buckle knees slightly before the end so the player drops naturally into the fall
        if (!_legsBuckled && progress >= 0.76f)
        {
            _legsBuckled = true;
            physRig.PhysicalLegs();
            physRig.legLf?.ShutdownLimb();
            physRig.legRt?.ShutdownLimb();
        }

        // Final transition into ragdoll fall with real backward momentum
        if (_elapsed >= _duration)
        {
            FinishFallOver(_targetRig, bodies, rightAxis);
        }
    }

    private static void UpdateBriefLegStumble(PhysicsRig physRig, RigBodyCache bodies, float progress)
    {
        if (progress < 0.6f && bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(Vector3.down * 0.14f, ForceMode.VelocityChange);
        }

        if (progress >= 1.0f)
        {
            RigManager rig = _targetRig;
            Cancel();
            if (rig != null && rig.physicsRig != null && !InjuryController.IsHeadshotDown)
            {
                rig.physicsRig.UnRagdollRig();
                rig.physicsRig.KinematicLegs();
            }
        }
    }

    private static void FinishFallOver(RigManager rig, RigBodyCache bodies, Vector3 rightAxis)
    {
        Vector3 finalBack = _stumbleDir;
        Cancel();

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
