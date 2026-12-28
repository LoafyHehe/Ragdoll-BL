using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Port of Delirium/Euphoria active-ragdoll upper-body reflex behaviors to BONELAB Quest Marrow:
/// 1. Flinch: Directional bullet/impact torso whip + free-hand defensive shield guard.
/// 2. Electrocute / Shock: High-frequency neuromuscular alternating spasm across spine, limbs &amp; hands.
/// Includes a twist-free Two-Bone Arm IK helper shared with CatchFall &amp; LedgeReach.
/// </summary>
public static class EuphoriaReactionBehaviors
{
    private const float FlinchDuration = 0.40f;

    private static float _flinchTimer;
    private static float _flinchStrength;
    private static Vector3 _flinchDir = Vector3.back;
    private static HitZone _flinchZone = HitZone.Chest;
    private static bool _flinchDrivesModified;

    private static float _shockTimer;
    private static float _shockDuration;
    private static float _shockPhase;
    private static float _nextShockHapticTime;
    private static bool _shockCollapseTriggered;

    public static bool IsShockActive => _shockTimer > 0f;
    public static bool IsFlinchActive => _flinchTimer > 0f;

    public static void Reset()
    {
        _flinchTimer = 0f;
        _flinchStrength = 0f;
        _flinchDrivesModified = false;
        _shockTimer = 0f;
        _shockDuration = 0f;
        _shockPhase = 0f;
        _nextShockHapticTime = 0f;
        _shockCollapseTriggered = false;
    }

    public static void TriggerFlinch(PhysicsRig physRig, HitZone zone, Vector3 shotDir, float damage)
    {
        if (physRig == null || !ModConfig.EuphoriaEnabled || !ModConfig.EuphoriaFlinch)
            return;

        Vector3 dir = Vector3.ProjectOnPlane(shotDir, Vector3.up);
        if (dir.sqrMagnitude < 0.001f)
            dir = physRig.m_pelvis != null ? -physRig.m_pelvis.forward : Vector3.back;
        else
            dir.Normalize();

        _flinchDir = dir;
        _flinchZone = zone;
        _flinchStrength = Mathf.Clamp(damage / 20f, 0.45f, 1.35f);
        _flinchTimer = FlinchDuration;

        EuphoriaAnimator.Play(
            zone == HitZone.Head ? EuphoriaAnimClip.FlinchHead : EuphoriaAnimClip.FlinchChest,
            zone == HitZone.RightArm || zone == HitZone.RightLeg ? 1f : -1f,
            _flinchStrength);
    }

    public static void TriggerShock(float duration)
    {
        if (!ModConfig.EuphoriaEnabled || !ModConfig.EuphoriaShock)
            return;

        float d = Mathf.Clamp(duration, 0.6f, 4.0f);
        _shockTimer = Mathf.Max(_shockTimer, d);
        _shockDuration = Mathf.Max(_shockDuration, d);
        _shockPhase = Random.Range(0f, Mathf.PI * 2f);
        _nextShockHapticTime = 0f;
        _shockCollapseTriggered = false;
        EuphoriaAnimator.Play(EuphoriaAnimClip.ShockSpasm, 1f, 1.15f);
    }

    public static void StepPhysicsFixed(RigManager rig, PhysicsRig physRig, float fdt, bool isRagdolled)
    {
        if (_shockTimer > 0f)
        {
            StepShockFixed(rig, physRig, fdt, isRagdolled);
            return;
        }

        if (_flinchTimer > 0f)
        {
            _flinchTimer = Mathf.Max(0f, _flinchTimer - fdt);
            if (!isRagdolled && !StumbleController.IsStumbling && !InjuryController.IsHeadshotDown)
            {
                StepFlinchFixed(rig, physRig, fdt);
            }
            else if (_flinchDrivesModified)
            {
                RestoreSpineDrives(physRig);
            }
        }
        else if (_flinchDrivesModified)
        {
            RestoreSpineDrives(physRig);
        }
    }

    public static void StepArtLate(ArtRig art, PhysicsRig physRig, float dt, bool isRagdolled)
    {
        if (isRagdolled || InjuryController.IsHeadshotDown || InjuryController.IsChestClutchActive || RagdollPhysicsEnhancer.IsReloadingPose)
            return;

        // Free-hand defensive flinch shield over the struck zone
        if (_flinchTimer > 0f && !StumbleController.IsStumbling && ModConfig.EuphoriaFlinch)
        {
            float t = Mathf.Clamp01(_flinchTimer / FlinchDuration);
            float w = Mathf.Sin(t * Mathf.PI) * Mathf.Clamp01(_flinchStrength);
            ApplyFlinchShieldIK(art, physRig, w);
            return;
        }

        // Shock tremor visual jitter on free arms
        if (_shockTimer > 0f && ModConfig.EuphoriaShock)
        {
            float w = Mathf.Clamp01(_shockTimer / 0.45f) * 0.65f;
            ApplyShockArmSpasmIK(art, physRig, w);
        }
    }

    private static void StepFlinchFixed(RigManager rig, PhysicsRig physRig, float fdt)
    {
        float u = Mathf.Clamp01(_flinchTimer / FlinchDuration);
        float impulseEnv = Mathf.Sin(u * Mathf.PI) * _flinchStrength;

        Vector3 rightAxis = Vector3.Cross(Vector3.up, _flinchDir).normalized;
        if (rightAxis.sqrMagnitude < 0.001f)
            rightAxis = physRig.m_pelvis != null ? physRig.m_pelvis.right : Vector3.right;

        // Snap AnimationRig spine/chest briefly so PhysTorso servos whip naturally away from hit
        AnimationRig anim = rig != null ? rig.animationRig : null;
        if (anim != null && physRig.torso != null && !physRig.torso.shutdown)
        {
            Quaternion svSpine = anim.m_spine != null ? anim.m_spine.rotation : Quaternion.identity;
            Quaternion svChest = anim.m_chest != null ? anim.m_chest.rotation : Quaternion.identity;
            Quaternion svNeck = anim.m_neck != null ? anim.m_neck.rotation : Quaternion.identity;

            try
            {
                float backDeg = (_flinchZone == HitZone.Head ? 22f : 16f) * impulseEnv;
                float twistDeg = _flinchZone switch
                {
                    HitZone.LeftArm or HitZone.LeftLeg => 16f * impulseEnv,
                    HitZone.RightArm or HitZone.RightLeg => -16f * impulseEnv,
                    _ => 0f
                };

                Quaternion whip =
                    Quaternion.AngleAxis(backDeg, rightAxis) *
                    Quaternion.AngleAxis(twistDeg, Vector3.up);

                if (anim.m_spine != null) anim.m_spine.rotation = whip * svSpine;
                if (anim.m_chest != null) anim.m_chest.rotation = whip * svChest;
                if (anim.m_neck != null) anim.m_neck.rotation = Quaternion.AngleAxis(backDeg * 0.55f, rightAxis) * svNeck;

                physRig.torso.UpdateSpineTargets(anim, fdt);
                float soft = Mathf.Lerp(1f, 0.42f, Mathf.Clamp01(impulseEnv));
                physRig.torso.UpdateSpineDrives(soft, soft * 0.85f, 0.55f);
                _flinchDrivesModified = true;
            }
            finally
            {
                if (anim.m_spine != null) anim.m_spine.rotation = svSpine;
                if (anim.m_chest != null) anim.m_chest.rotation = svChest;
                if (anim.m_neck != null) anim.m_neck.rotation = svNeck;
            }
        }

        // Physical free-hand defensive guard snap (skip when holding a gun/reloading or clutching wound)
        if (!InjuryController.IsChestClutchActive && !RagdollPhysicsEnhancer.IsReloadingPose && physRig.m_chest != null)
        {
            Vector3 fwd = Vector3.ProjectOnPlane(physRig.m_chest.forward, Vector3.up);
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            else fwd.Normalize();
            Vector3 chestRight = Vector3.Cross(Vector3.up, fwd).normalized;

            Vector3 guardCenter = physRig.m_chest.position + fwd * 0.24f + Vector3.up * (_flinchZone == HitZone.Head ? 0.16f : 0.02f);

            if ((_flinchZone == HitZone.LeftArm || _flinchZone == HitZone.Head || _flinchZone == HitZone.Chest) &&
                IsHandFree(physRig.leftHand))
            {
                PullHandRB(physRig.leftHand.rb, guardCenter - chestRight * 0.08f, 16f * impulseEnv);
            }

            if ((_flinchZone == HitZone.RightArm || _flinchZone == HitZone.Head || _flinchZone == HitZone.Chest) &&
                IsHandFree(physRig.rightHand))
            {
                PullHandRB(physRig.rightHand.rb, guardCenter + chestRight * 0.08f, 16f * impulseEnv);
            }
        }
    }

    private static void StepShockFixed(RigManager rig, PhysicsRig physRig, float fdt, bool isRagdolled)
    {
        _shockTimer = Mathf.Max(0f, _shockTimer - fdt);
        _shockPhase += fdt * (Mathf.PI * 2f * 18.5f); // 18.5 Hz neuromuscular lockup pulse

        float intensity = Mathf.Clamp01(_shockTimer / Mathf.Max(0.4f, _shockDuration * 0.45f));
        float pulse = Mathf.Sin(_shockPhase);
        float crossPulse = Mathf.Cos(_shockPhase * 0.72f);

        if (Time.time >= _nextShockHapticTime)
        {
            _nextShockHapticTime = Time.time + 0.075f;
            HapticsFeedback.PulseBoth(0.55f * intensity, 0.055f);
        }

        // Neuromuscular arch & tremor on torso
        PhysTorso torso = physRig.torso;
        if (torso != null)
        {
            if (torso.rbChest != null && !torso.rbChest.isKinematic)
            {
                Transform chestTf = physRig.m_chest != null ? physRig.m_chest : torso.rbChest.transform;
                torso.rbChest.AddTorque(
                    (chestTf.right * (-14f + pulse * 26f) + chestTf.forward * (crossPulse * 18f)) * intensity,
                    ForceMode.Acceleration);
            }

            if (torso.rbPelvis != null && !torso.rbPelvis.isKinematic)
            {
                torso.rbPelvis.AddTorque(
                    Vector3.up * (pulse * 12f * intensity) + Vector3.right * (crossPulse * 10f * intensity),
                    ForceMode.Acceleration);
            }

            if (!torso.shutdown)
            {
                torso.UpdateSpineDrives(
                    slerpForceMult: Mathf.Lerp(1f, 0.55f, intensity),
                    slerpSpringMult: Mathf.Lerp(1f, 0.45f, intensity),
                    slerpDampMult: 0.40f);
                _flinchDrivesModified = true;
            }
        }

        // Alternating limb spasm on free hands and legs
        if (IsHandFree(physRig.leftHand) && physRig.leftHand.rb != null && !physRig.leftHand.rb.isKinematic)
        {
            Vector3 sp = new Vector3(pulse * 14f, Mathf.Abs(crossPulse) * 11f, -pulse * 10f) * intensity;
            physRig.leftHand.rb.AddForce(sp, ForceMode.Acceleration);
        }
        if (IsHandFree(physRig.rightHand) && physRig.rightHand.rb != null && !physRig.rightHand.rb.isKinematic)
        {
            Vector3 sp = new Vector3(-pulse * 14f, Mathf.Abs(pulse) * 11f, crossPulse * 10f) * intensity;
            physRig.rightHand.rb.AddForce(sp, ForceMode.Acceleration);
        }

        // Halfway through an intense standing electrocution, collapse into staggerFall!
        if (!isRagdolled && !_shockCollapseTriggered && _shockTimer < _shockDuration * 0.48f && !StumbleController.IsStumbling && ModConfig.RealisticStumble)
        {
            _shockCollapseTriggered = true;
            Vector3 push = physRig.m_pelvis != null ? -physRig.m_pelvis.forward : Vector3.back;
            StumbleController.BeginNormalStumble(rig, Mathf.Min(1.6f, ModConfig.StumbleDuration), recoverable: true);
        }

        if (_shockTimer <= 0f && _flinchDrivesModified)
        {
            RestoreSpineDrives(physRig);
        }
    }

    private static void ApplyFlinchShieldIK(ArtRig art, PhysicsRig physRig, float weight)
    {
        if (weight <= 0.01f || art == null)
            return;

        Vector3 fwd = physRig.m_chest != null ? Vector3.ProjectOnPlane(physRig.m_chest.forward, Vector3.up) : Vector3.forward;
        if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
        else fwd.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

        Vector3 headBase = art.artHead != null ? art.artHead.position : (art.artChest != null ? art.artChest.position + Vector3.up * 0.28f : Vector3.zero);
        Vector3 chestBase = art.artChest != null ? art.artChest.position : headBase - Vector3.up * 0.28f;
        Vector3 guardTarget = (_flinchZone == HitZone.Head ? headBase - Vector3.up * 0.04f : chestBase + Vector3.up * 0.05f) + fwd * 0.26f;

        if (IsHandFree(physRig.leftHand) && (_flinchZone == HitZone.LeftArm || _flinchZone == HitZone.Head || _flinchZone == HitZone.Chest))
        {
            Vector3 pole = (-fwd * 0.7f - right * 0.65f + Vector3.down * 0.4f).normalized;
            SolveTwoBoneArmIK(art.artUpperArmLf, art.artLowerArmLf, art.artHandLf, guardTarget - right * 0.08f, pole, weight);
        }

        if (IsHandFree(physRig.rightHand) && (_flinchZone == HitZone.RightArm || _flinchZone == HitZone.Head || _flinchZone == HitZone.Chest))
        {
            Vector3 pole = (-fwd * 0.7f + right * 0.65f + Vector3.down * 0.4f).normalized;
            SolveTwoBoneArmIK(art.artUpperArmRt, art.artLowerArmRt, art.artHandRt, guardTarget + right * 0.08f, pole, weight);
        }
    }

    private static void ApplyShockArmSpasmIK(ArtRig art, PhysicsRig physRig, float weight)
    {
        if (weight <= 0.01f || art == null)
            return;

        Vector3 fwd = physRig.m_chest != null ? Vector3.ProjectOnPlane(physRig.m_chest.forward, Vector3.up) : Vector3.forward;
        if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
        else fwd.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

        float s = Mathf.Sin(_shockPhase);
        float c = Mathf.Cos(_shockPhase);

        if (IsHandFree(physRig.leftHand) && art.artUpperArmLf != null)
        {
            Vector3 target = art.artUpperArmLf.position + fwd * (0.28f + 0.06f * s) - right * (0.14f + 0.04f * c) + Vector3.up * (0.04f * s);
            Vector3 pole = (-fwd * 0.6f - right * 0.7f + Vector3.down * 0.3f).normalized;
            SolveTwoBoneArmIK(art.artUpperArmLf, art.artLowerArmLf, art.artHandLf, target, pole, weight);
        }

        if (IsHandFree(physRig.rightHand) && art.artUpperArmRt != null)
        {
            Vector3 target = art.artUpperArmRt.position + fwd * (0.28f + 0.06f * c) + right * (0.14f + 0.04f * s) + Vector3.up * (0.04f * c);
            Vector3 pole = (-fwd * 0.6f + right * 0.7f + Vector3.down * 0.3f).normalized;
            SolveTwoBoneArmIK(art.artUpperArmRt, art.artLowerArmRt, art.artHandRt, target, pole, weight);
        }
    }

    /// <summary>
    /// Shared twist-free analytical Two-Bone Arm IK for ArtRig visual polish (Flinch, CatchFall, LedgeReach).
    /// Zero arbitrary axial twist -> clean elbow flexion on every avatar skeleton.
    /// </summary>
    public static void SolveTwoBoneArmIK(
        Transform upper,
        Transform lower,
        Transform hand,
        Vector3 targetPos,
        Vector3 poleDir,
        float weight)
    {
        if (weight <= 0.002f || upper == null || lower == null || hand == null)
            return;

        weight = Mathf.Clamp01(weight);
        Vector3 pA = upper.position;
        Vector3 pB = lower.position;
        Vector3 pC = hand.position;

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

        float dist = Mathf.Clamp(rawDist, Mathf.Max(Mathf.Abs(len1 - len2) + 0.03f, (len1 + len2) * 0.35f), (len1 + len2) * 0.99f);
        Vector3 dirAT = at / rawDist;

        Vector3 poleProj = poleDir - dirAT * Vector3.Dot(poleDir, dirAT);
        if (poleProj.sqrMagnitude < 1e-5f)
            poleProj = Vector3.Cross(dirAT, Vector3.up);
        if (poleProj.sqrMagnitude < 1e-5f)
            poleProj = Vector3.Cross(dirAT, Vector3.right);
        poleProj.Normalize();

        float cosAlpha = Mathf.Clamp((len1 * len1 + dist * dist - len2 * len2) / (2f * len1 * dist), -1f, 1f);
        float sinAlpha = Mathf.Sqrt(Mathf.Max(0f, 1f - cosAlpha * cosAlpha));

        Vector3 dirABTarget = (dirAT * cosAlpha + poleProj * sinAlpha).normalized;
        Vector3 pBTarget = pA + dirABTarget * len1;
        Vector3 pCTarget = pA + dirAT * dist;
        Vector3 dirBCTarget = (pCTarget - pBTarget).normalized;

        Quaternion upperOrig = upper.rotation;
        Quaternion upperTarget = Quaternion.FromToRotation(ab / len1, dirABTarget) * upperOrig;
        if (IsFinite(upperTarget))
            upper.rotation = Quaternion.Slerp(upperOrig, upperTarget, weight);

        Vector3 bcAfter = hand.position - lower.position;
        float bcAfterLen = bcAfter.magnitude;
        if (bcAfterLen > 0.01f)
        {
            Quaternion lowerOrig = lower.rotation;
            Quaternion lowerTarget = Quaternion.FromToRotation(bcAfter / bcAfterLen, dirBCTarget) * lowerOrig;
            if (IsFinite(lowerTarget))
                lower.rotation = Quaternion.Slerp(lowerOrig, lowerTarget, weight);
        }
    }

    private static void RestoreSpineDrives(PhysicsRig physRig)
    {
        _flinchDrivesModified = false;
        try
        {
            physRig?.torso?.UpdateSpineDrives(1f, 1f, 1f);
        }
        catch
        {
            // Ignore destroyed rig
        }
    }

    private static void PullHandRB(Rigidbody rb, Vector3 targetWorld, float maxAccel)
    {
        if (rb == null || rb.isKinematic || !IsFinite(targetWorld))
            return;
        Vector3 err = targetWorld - rb.position;
        Vector3 accel = Vector3.ClampMagnitude(err * 32f - rb.velocity * 3.5f, Mathf.Max(2f, maxAccel));
        rb.AddForce(accel, ForceMode.Acceleration);
    }

    public static bool IsHandFree(Hand hand)
    {
        return hand != null && hand.m_CurrentAttachedGO == null;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    private static bool IsFinite(Quaternion q) => float.IsFinite(q.x) && float.IsFinite(q.y) && float.IsFinite(q.z) && float.IsFinite(q.w);
}
