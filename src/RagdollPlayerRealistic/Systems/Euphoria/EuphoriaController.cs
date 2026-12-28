using System;
using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Unified Euphoria / Delirium-inspired Active-Ragdoll Coordinator for BONELAB Quest.
/// Coordinates ProceduralStumbleIK (bodyBalance &amp; staggerFall), EuphoriaReactionBehaviors
/// (flinch &amp; shock spasm), and EuphoriaFallBehaviors (catchFall, braceForImpact, highFall,
/// ledgeReach, bodyWrithe) cleanly inside PhysicsRig.OnFixedUpdate and ArtRig.ArtOutputLateUpdate.
/// </summary>
public static class EuphoriaController
{
    private static RigManager _cachedRig;
    private static int _worldMask = ~0;

    public static void Reset()
    {
        _cachedRig = null;
        _worldMask = ~0;
        EuphoriaReactionBehaviors.Reset();
        EuphoriaFallBehaviors.Reset();
        EuphoriaAnimator.Reset();
        ProceduralStumbleIK.Reset();
    }

    public static void OnLevelLoaded()
    {
        Reset();
    }

    public static void OnPlayerHit(
        RigManager rig,
        RigBodyCache bodies,
        HitZone zone,
        Vector3 hitPoint,
        Vector3 shotDir,
        float damage,
        string attackTypeName)
    {
        if (!ModConfig.IsEnabled || !ModConfig.EuphoriaEnabled || rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        EnsureMask(rig);

        bool isShockAttack = !string.IsNullOrEmpty(attackTypeName) && (
            attackTypeName.IndexOf("Fire", StringComparison.OrdinalIgnoreCase) >= 0 ||
            attackTypeName.IndexOf("Shock", StringComparison.OrdinalIgnoreCase) >= 0 ||
            attackTypeName.IndexOf("Electr", StringComparison.OrdinalIgnoreCase) >= 0);

        if (isShockAttack && ModConfig.EuphoriaShock)
        {
            EuphoriaReactionBehaviors.TriggerShock(Mathf.Clamp(1.2f + damage * 0.04f, 1.3f, 2.8f));
        }
        else if (ModConfig.EuphoriaFlinch)
        {
            EuphoriaReactionBehaviors.TriggerFlinch(physRig, zone, shotDir, damage);
        }

        // Dynamic Delirium staggerFall vs bodyBalance recovery on non-fatal medium/heavy impacts
        bool isDown = (physRig.torso != null && physRig.torso.shutdown) || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;
        if (!isDown && ModConfig.RealisticStumble && zone != HitZone.Head)
        {
            if (zone == HitZone.LeftLeg || zone == HitZone.RightLeg)
            {
                if (damage >= 16f && !StumbleController.IsStumbling)
                {
                    StumbleController.BeginBriefLegStumble(rig, shotDir, Mathf.Clamp(0.95f + damage * 0.025f, 1.0f, 1.75f));
                }
            }
            else if ((zone == HitZone.Chest || zone == HitZone.Pelvis) && damage >= 22f && !StumbleController.IsStumbling)
            {
                // Medium hits try to recover balance; heavy hits stagger over into a fall!
                bool canRecover = ModConfig.EuphoriaRecovery && damage < 34f && !InjuryController.BothLegsInjured;
                StumbleController.BeginDirectionalStumble(rig, shotDir, Mathf.Clamp(1.1f + damage * 0.03f, 1.15f, ModConfig.StumbleDuration), recoverable: canRecover);
            }
        }
    }

    public static void TriggerTestShock(RigManager rig)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureMask(rig);
        EuphoriaReactionBehaviors.TriggerShock(2.2f);
    }

    public static void OnPhysicsFixedUpdate(RigManager rig, PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        if (rig == null || physRig == null || fdt <= 0f)
            return;

        EnsureMask(rig);
        bool isRagdolled = (physRig.torso != null && physRig.torso.shutdown) || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;

        // 1. Stumble & Capture-Point Balance IK (drives PhysLimb + PhysTorso servos when stumbling)
        ProceduralStumbleIK.OnPhysicsFixedUpdate(rig, physRig, fdt);

        if (!ModConfig.EuphoriaEnabled)
            return;

        // 2. Unity AnimationCurve Euphoria pose evaluator
        EuphoriaAnimator.Advance(fdt);
        if (!StumbleController.IsStumbling && !EuphoriaReactionBehaviors.IsFlinchActive)
        {
            EuphoriaAnimator.ApplyToPhysicsRig(rig, physRig, fdt);
        }

        // 3. Flinch & Shock reactions
        EuphoriaReactionBehaviors.StepPhysicsFixed(rig, physRig, fdt, isRagdolled);

        // 4. CatchFall, BraceForImpact, HighFall, LedgeReach & BodyWrithe
        EuphoriaFallBehaviors.StepPhysicsFixed(physRig, bodies, fdt, isRagdolled, _worldMask);
    }

    public static void OnArtOutputLateUpdate(RigManager rig, ArtRig art, PhysicsRig physRig)
    {
        if (rig == null || art == null || physRig == null)
            return;

        float dt = Time.deltaTime;
        if (dt <= 0f)
            return;

        bool isRagdolled = (physRig.torso != null && physRig.torso.shutdown) || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;

        // 1. Stumble windmill / limp IK (existing twist-free solver)
        ProceduralStumbleIK.OnArtOutputLateUpdate(rig, art, physRig);

        if (!ModConfig.EuphoriaEnabled)
            return;

        // 2. Unity AnimationCurve Euphoria pose polish
        EuphoriaAnimator.ApplyToArtRig(art, physRig, isRagdolled);

        // 3. Flinch arm guard & shock tremor polish
        EuphoriaReactionBehaviors.StepArtLate(art, physRig, dt, isRagdolled);

        // 4. CatchFall / LedgeReach free-arm brace polish
        EuphoriaFallBehaviors.StepArtLate(art, physRig, isRagdolled);
    }

    private static void EnsureMask(RigManager rig)
    {
        if (rig == null || _cachedRig == rig)
            return;

        _cachedRig = rig;
        int mask = ~0;
        mask &= ~(1 << 2);
        if (rig.physicsRig != null)
        {
            if (rig.physicsRig.m_pelvis != null)
                mask &= ~(1 << rig.physicsRig.m_pelvis.gameObject.layer);
            if (rig.physicsRig.rbFeet != null)
                mask &= ~(1 << rig.physicsRig.rbFeet.gameObject.layer);
        }
        _worldMask = mask;
    }
}
