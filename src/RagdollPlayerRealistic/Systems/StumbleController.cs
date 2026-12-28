using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives the 2-second backward stumble before a normal ragdoll fall.
/// Leaves ball locomotion active during the stumble so the player can still move
/// and steer while Bonelab's procedural walking legs react and try to catch balance.
/// </summary>
public static class StumbleController
{
    public static bool IsStumbling { get; private set; }
    public static bool IsBriefLegStumble { get; private set; }

    private static float _elapsed;
    private static float _duration = 2.0f;
    private static float _stepPhase;
    private static float _nextLateralFlip;
    private static float _lateralSign = 1f;
    private static Vector3 _stumbleDir = Vector3.back;
    private static RigManager _targetRig;

    public static void BeginNormalStumble(RigManager rig, float duration)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.4f, duration);
        _elapsed = 0f;
        _stepPhase = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _nextLateralFlip = 0.42f;
        IsBriefLegStumble = false;
        IsStumbling = true;

        Transform pelvis = rig.physicsRig.m_pelvis != null ? rig.physicsRig.m_pelvis.transform : rig.transform;
        Transform head = rig.physicsRig.m_head != null ? rig.physicsRig.m_head.transform : pelvis;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);

        _stumbleDir = forward.sqrMagnitude > 0.001f ? -forward.normalized : Vector3.back;
    }

    public static void BeginBriefLegStumble(RigManager rig, Vector3 pushDir, float duration)
    {
        if (rig == null || rig.physicsRig == null || IsStumbling)
            return;

        _targetRig = rig;
        _duration = Mathf.Max(0.55f, duration);
        _elapsed = 0f;
        _stepPhase = 0f;
        _lateralSign = Random.value > 0.5f ? 1f : -1f;
        _nextLateralFlip = 0.30f;
        IsBriefLegStumble = true;
        IsStumbling = true;

        Vector3 flat = Vector3.ProjectOnPlane(pushDir, Vector3.up);
        _stumbleDir = flat.sqrMagnitude > 0.01f ? flat.normalized : -rig.physicsRig.m_pelvis.transform.forward;

        // Briefly cut leg drive while leaving hands and steering usable
        PhysicsRig physRig = rig.physicsRig;
        physRig.PhysicalLegs();
        physRig.legLf?.ShutdownLimb();
        physRig.legRt?.ShutdownLimb();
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

        // Smoothly steer the backward stumble axis with the player's current facing
        Transform pelvis = physRig.m_pelvis?.transform;
        Transform head = physRig.m_head?.transform;
        if (pelvis == null)
        {
            Cancel();
            return;
        }

        Vector3 curBack = -Vector3.ProjectOnPlane(head != null ? head.forward : pelvis.forward, Vector3.up);
        if (curBack.sqrMagnitude > 0.01f)
        {
            _stumbleDir = Vector3.Slerp(_stumbleDir, curBack.normalized, fdt * 1.4f).normalized;
        }

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _stumbleDir).normalized;

        if (_elapsed >= _nextLateralFlip)
        {
            _lateralSign = -_lateralSign;
            _nextLateralFlip = _elapsed + Random.Range(0.32f, 0.52f);
        }

        // Rhythmically pulse backward steps so Bonelab's procedural walking rig reacts naturally
        _stepPhase += fdt * Mathf.Lerp(5.8f, 8.6f, progress);
        float stepWave = Mathf.Sin(_stepPhase);
        float stepBurst = Mathf.Max(0f, stepWave);

        // Keep ball locomotion alive during the 2-second stumble so player can still move around!
        Rigidbody pelvisRb = bodies.PelvisRb;
        Rigidbody chestRb = bodies.ChestRb;
        Rigidbody feetRb = physRig.rbFeet;
        Rigidbody kneeRb = physRig.rbKnee;

        // Progressive backward lean + unsteady drift
        float leanAccel = Mathf.Lerp(2.2f, 9.5f, progress * progress);
        Vector3 backForce = _stumbleDir * (leanAccel + stepBurst * 3.8f);
        Vector3 lateralForce = rightAxis * (_lateralSign * Mathf.Lerp(1.0f, 3.2f, progress) * Mathf.Cos(_stepPhase * 0.7f));
        Vector3 downwardDip = Vector3.down * (Mathf.Lerp(0.8f, 5.2f, progress) * stepBurst);

        if (pelvisRb != null)
        {
            pelvisRb.AddForce(backForce * 0.85f + lateralForce + downwardDip, ForceMode.Acceleration);
            // Gradually tilt pelvis backward (realistic leaning back)
            pelvisRb.AddTorque(rightAxis * Mathf.Lerp(1.8f, 11.5f, progress * progress), ForceMode.Acceleration);
        }

        if (chestRb != null && chestRb != pelvisRb)
        {
            // Upper torso lags and leans further backward than the feet
            chestRb.AddForce(_stumbleDir * (leanAccel * 1.25f) + lateralForce * 0.7f, ForceMode.Acceleration);
            chestRb.AddTorque(rightAxis * Mathf.Lerp(2.5f, 13.0f, progress * progress), ForceMode.Acceleration);
        }

        if (head != null && bodies.HeadRb != null)
        {
            bodies.HeadRb.AddForce(_stumbleDir * Mathf.Lerp(1.5f, 6.0f, progress), ForceMode.Acceleration);
        }

        // Subtle counter-step pulses on rbFeet / rbKnee so procedural legs shuffle backward under the body
        if (feetRb != null)
        {
            feetRb.AddForce(_stumbleDir * (2.6f + stepBurst * 4.5f) - lateralForce * 0.35f, ForceMode.Acceleration);
        }

        if (kneeRb != null)
        {
            kneeRb.AddForce(_stumbleDir * (1.8f + stepBurst * 3.2f) + Vector3.down * (stepBurst * 2.0f), ForceMode.Acceleration);
        }

        // Phase 2: After ~2 seconds of leaning back and stumbling, actually fall over!
        if (_elapsed >= _duration)
        {
            FinishFallOver(_targetRig, bodies, rightAxis);
        }
    }

    private static void UpdateBriefLegStumble(PhysicsRig physRig, RigBodyCache bodies, float progress, float fdt)
    {
        if (bodies.PelvisRb != null)
        {
            Vector3 slump = (_stumbleDir * (1f - progress) * 4.5f) + Vector3.down * 3.2f;
            bodies.PelvisRb.AddForce(slump, ForceMode.Acceleration);
        }

        if (progress >= 1.0f)
        {
            RigManager rig = _targetRig;
            Cancel();
            if (rig != null && rig.physicsRig != null && !InjuryController.IsHeadshotDown)
            {
                // Recover legs back to walking state so the player keeps limping forward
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

        // Gentle backward follow-through so the fall completes smoothly instead of snapping straight down
        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(finalBack * 1.9f + Vector3.down * 1.5f, ForceMode.VelocityChange);
            bodies.PelvisRb.AddTorque(rightAxis * 4.5f, ForceMode.Acceleration);
        }
        if (bodies.ChestRb != null && bodies.ChestRb != bodies.PelvisRb)
        {
            bodies.ChestRb.AddForce(finalBack * 2.2f, ForceMode.VelocityChange);
        }
    }
}
