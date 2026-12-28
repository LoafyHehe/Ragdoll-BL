using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Port of Delirium/Euphoria falling, bracing, ledge-reaching &amp; ground-writhe behaviors to BONELAB Quest:
/// 1. CatchFall &amp; BraceForImpact: Spherecasts along velocity; reaches free hands toward incoming surface + tucks head.
/// 2. HighFall &amp; LedgeReach: Airborne leg bicycle pedaling, free-arm windmilling, and edge reach when dangling/falling.
/// 3. BodyWrithe: Organic wounded squirming &amp; abdomen curling while downed with active trauma.
/// </summary>
public static class EuphoriaFallBehaviors
{
    private static float _airPhase;
    private static float _writhePhase;
    private static bool _hasBraceTarget;
    private static Vector3 _bracePoint;
    private static Vector3 _braceNormal = Vector3.up;
    private static float _braceUrgency;
    private static bool _hasLedgeTarget;
    private static Vector3 _ledgePoint;

    public static void Reset()
    {
        _airPhase = 0f;
        _writhePhase = 0f;
        _hasBraceTarget = false;
        _hasLedgeTarget = false;
        _braceUrgency = 0f;
    }

    public static void StepPhysicsFixed(PhysicsRig physRig, RigBodyCache bodies, float fdt, bool isRagdolled, int worldMask)
    {
        if (physRig == null || !ModConfig.EuphoriaEnabled)
            return;

        _hasBraceTarget = false;
        _hasLedgeTarget = false;
        _braceUrgency = 0f;

        Vector3 bodyVel = physRig.wholeBodyVelocity;
        if (bodyVel.sqrMagnitude < 0.001f && bodies?.PelvisRb != null)
            bodyVel = bodies.PelvisRb.velocity;

        bool isDangling = physRig.stepState == PhysicsRig.StepState.Dangle || physRig.CheckDangle();
        bool airborneDrop = physRig.footSupported < 0.25f && bodyVel.y < -2.35f;
        bool fallingRagdoll = isRagdolled && (bodyVel.y < -1.35f || bodyVel.sqrMagnitude > 2.2f || physRig.footSupported < 0.25f);

        // 1. HighFall & LedgeReach (airborne bicycle legs + edge reach while falling or dangling)
        if (ModConfig.EuphoriaHighFall && (isDangling || airborneDrop || (isRagdolled && bodyVel.y < -2.8f)))
        {
            StepHighFallAndLedge(physRig, bodies, bodyVel, fdt, isDangling, isRagdolled, worldMask);
            if (!StumbleController.IsStumbling)
                EuphoriaAnimator.Play(EuphoriaAnimClip.HighFallFlail, 1f, 1.0f);
        }

        // 2. CatchFall & BraceForImpact (hands reach toward imminent wall/ground impact, chin tucks)
        if (ModConfig.EuphoriaCatchFall && (fallingRagdoll || airborneDrop))
        {
            StepCatchFallAndBrace(physRig, bodies, bodyVel, worldMask, airborneDrop);
            if (_hasBraceTarget && _braceUrgency > 0.25f && !StumbleController.IsStumbling)
                EuphoriaAnimator.Play(EuphoriaAnimClip.CatchFallBrace, 1f, _braceUrgency);
        }

        // 3. BodyWrithe (downed ground agony/squirming when wounded & settled on ground)
        if (ModConfig.EuphoriaWrithe && isRagdolled && !InjuryController.IsHeadshotDown && !airborneDrop && bodyVel.sqrMagnitude < 2.2f)
        {
            StepBodyWrithe(physRig, bodies, fdt);
        }
    }

    public static void StepArtLate(ArtRig art, PhysicsRig physRig, bool isRagdolled)
    {
        if (art == null || !ModConfig.EuphoriaEnabled || RagdollPhysicsEnhancer.IsReloadingPose)
            return;

        // Subtle ArtRig polish ONLY during active ragdoll / fall reach on free arms
        if (_hasBraceTarget && ModConfig.EuphoriaCatchFall && _braceUrgency > 0.1f)
        {
            Vector3 right = physRig.m_chest != null ? physRig.m_chest.right : Vector3.right;
            Vector3 fwd = physRig.m_chest != null ? physRig.m_chest.forward : Vector3.forward;
            float w = Mathf.Clamp01(_braceUrgency * (isRagdolled ? 0.65f : 0.45f));

            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand))
            {
                Vector3 pole = (-fwd * 0.6f - right * 0.7f + Vector3.up * 0.35f).normalized;
                EuphoriaReactionBehaviors.SolveTwoBoneArmIK(art.artUpperArmLf, art.artLowerArmLf, art.artHandLf, _bracePoint - right * 0.16f, pole, w);
            }
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand))
            {
                Vector3 pole = (-fwd * 0.6f + right * 0.7f + Vector3.up * 0.35f).normalized;
                EuphoriaReactionBehaviors.SolveTwoBoneArmIK(art.artUpperArmRt, art.artLowerArmRt, art.artHandRt, _bracePoint + right * 0.16f, pole, w);
            }
            return;
        }

        if (_hasLedgeTarget && ModConfig.EuphoriaHighFall)
        {
            Vector3 right = physRig.m_chest != null ? physRig.m_chest.right : Vector3.right;
            Vector3 fwd = physRig.m_chest != null ? physRig.m_chest.forward : Vector3.forward;

            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand))
            {
                Vector3 pole = (-fwd * 0.4f - right * 0.7f + Vector3.down * 0.45f).normalized;
                EuphoriaReactionBehaviors.SolveTwoBoneArmIK(art.artUpperArmLf, art.artLowerArmLf, art.artHandLf, _ledgePoint - right * 0.18f, pole, 0.50f);
            }
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand))
            {
                Vector3 pole = (-fwd * 0.4f + right * 0.7f + Vector3.down * 0.45f).normalized;
                EuphoriaReactionBehaviors.SolveTwoBoneArmIK(art.artUpperArmRt, art.artLowerArmRt, art.artHandRt, _ledgePoint + right * 0.18f, pole, 0.50f);
            }
        }
    }

    private static void StepHighFallAndLedge(
        PhysicsRig physRig,
        RigBodyCache bodies,
        Vector3 bodyVel,
        float fdt,
        bool isDangling,
        bool isRagdolled,
        int worldMask)
    {
        float fallSpeed = Mathf.Max(0f, -bodyVel.y);
        float cycleRate = isDangling ? 6.5f : Mathf.Lerp(7.5f, 12.5f, Mathf.Clamp01(fallSpeed / 9f));
        _airPhase += fdt * cycleRate;

        Vector3 torsoFwd = physRig.m_pelvis != null ? Vector3.ProjectOnPlane(physRig.m_pelvis.forward, Vector3.up) : Vector3.forward;
        if (torsoFwd.sqrMagnitude < 0.001f) torsoFwd = Vector3.forward;
        else torsoFwd.Normalize();
        Vector3 torsoRight = Vector3.Cross(Vector3.up, torsoFwd).normalized;

        // 1. Scan for nearby climbable ledge/edge around upper body so free hands reach out naturally
        Transform chestTf = physRig.m_chest != null ? physRig.m_chest : physRig.m_pelvis;
        if (chestTf != null)
        {
            Vector3 probeOrigin = chestTf.position + Vector3.up * 0.35f;
            Vector3 probeDir = bodyVel.sqrMagnitude > 0.4f
                ? (Vector3.ProjectOnPlane(bodyVel, Vector3.up).normalized * 0.65f + torsoFwd * 0.35f).normalized
                : torsoFwd;

            if (Physics.Raycast(probeOrigin + probeDir * 0.52f, Vector3.down, out RaycastHit ledgeHit, 0.85f, worldMask, QueryTriggerInteraction.Ignore))
            {
                if (ledgeHit.normal.y > 0.6f && ledgeHit.point.y > chestTf.position.y - 0.15f)
                {
                    _hasLedgeTarget = true;
                    _ledgePoint = ledgeHit.point + Vector3.up * 0.04f;
                }
            }
        }

        if (_hasLedgeTarget)
        {
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand))
                PullHand(physRig.leftHand.rb, _ledgePoint - torsoRight * 0.20f, bodyVel, 14f);
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand))
                PullHand(physRig.rightHand.rb, _ledgePoint + torsoRight * 0.20f, bodyVel, 14f);
        }
        else if (isRagdolled || fallSpeed > 3.6f)
        {
            // HighFall panic windmill arm flail on free hands
            float reach = 0.45f;
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand) && physRig.leftHand.rb != null && chestTf != null)
            {
                Vector3 target = chestTf.position - torsoRight * 0.32f + torsoFwd * (0.24f * Mathf.Cos(_airPhase)) + Vector3.up * (0.22f + 0.26f * Mathf.Sin(_airPhase));
                PullHand(physRig.leftHand.rb, target + torsoFwd * reach * 0.3f, bodyVel, 13f);
            }
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand) && physRig.rightHand.rb != null && chestTf != null)
            {
                Vector3 target = chestTf.position + torsoRight * 0.32f + torsoFwd * (0.24f * Mathf.Cos(_airPhase + Mathf.PI)) + Vector3.up * (0.22f + 0.26f * Mathf.Sin(_airPhase + Mathf.PI));
                PullHand(physRig.rightHand.rb, target + torsoFwd * reach * 0.3f, bodyVel, 13f);
            }
        }

        // 2. Airborne leg bicycle pedaling on physical feet rigidbodies (when ragdolled or dangling)
        if ((isRagdolled || isDangling) && physRig.legLf?.rbEnd != null && physRig.legRt?.rbEnd != null)
        {
            float s = Mathf.Sin(_airPhase);
            float c = Mathf.Cos(_airPhase);

            if (!physRig.legLf.rbEnd.isKinematic)
            {
                Vector3 kickL = torsoFwd * (5.2f * s) + Vector3.up * (3.8f * Mathf.Max(0f, c));
                physRig.legLf.rbEnd.AddForce(kickL, ForceMode.Acceleration);
            }
            if (!physRig.legRt.rbEnd.isKinematic)
            {
                Vector3 kickR = torsoFwd * (-5.2f * s) + Vector3.up * (3.8f * Mathf.Max(0f, -c));
                physRig.legRt.rbEnd.AddForce(kickR, ForceMode.Acceleration);
            }
        }

        // 3. Subtle angular stabilization (angular velocity damping against uncontrolled helicopter spin)
        if (isRagdolled && bodies?.ChestRb != null && !bodies.ChestRb.isKinematic)
        {
            bodies.ChestRb.AddTorque(-bodies.ChestRb.angularVelocity * 1.4f, ForceMode.Acceleration);
        }
    }

    private static void StepCatchFallAndBrace(
        PhysicsRig physRig,
        RigBodyCache bodies,
        Vector3 bodyVel,
        int worldMask,
        bool isAirborneDrop)
    {
        float speed = bodyVel.magnitude;
        if (speed < 0.75f)
            return;

        Vector3 castOrigin = physRig.m_chest != null ? physRig.m_chest.position : (physRig.m_pelvis != null ? physRig.m_pelvis.position : Vector3.zero);
        Vector3 castDir = bodyVel / speed;
        float lookAhead = Mathf.Clamp(speed * 0.42f, 0.45f, 1.75f);

        if (!Physics.SphereCast(castOrigin, 0.16f, castDir, out RaycastHit hit, lookAhead, worldMask, QueryTriggerInteraction.Ignore))
            return;

        float dist = hit.distance;
        _hasBraceTarget = true;
        _bracePoint = hit.point + hit.normal * 0.08f;
        _braceNormal = hit.normal.sqrMagnitude > 0.1f ? hit.normal.normalized : Vector3.up;
        _braceUrgency = Mathf.Clamp01(1f - dist / lookAhead) * Mathf.Clamp01(speed / 3.2f);

        if (_braceUrgency <= 0.05f)
            return;

        // Only reach hands out if NOT holding/reloading a gun on the ground
        if (isAirborneDrop || !RagdollPhysicsEnhancer.IsReloadingPose)
        {
            Vector3 torsoRight = physRig.m_chest != null ? physRig.m_chest.right : Vector3.right;
            Vector3 lat = Vector3.ProjectOnPlane(torsoRight, _braceNormal);
            if (lat.sqrMagnitude < 0.01f) lat = Vector3.Cross(_braceNormal, Vector3.forward);
            lat = lat.sqrMagnitude > 0.001f ? lat.normalized : Vector3.right;

            float handForce = Mathf.Lerp(10f, 22f, _braceUrgency);
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand))
                PullHand(physRig.leftHand.rb, _bracePoint - lat * 0.18f, bodyVel * 0.25f, handForce);
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand))
                PullHand(physRig.rightHand.rb, _bracePoint + lat * 0.18f, bodyVel * 0.25f, handForce);
        }

        // Tuck head/chin slightly away from incoming surface normal to protect the skull!
        if (bodies?.HeadRb != null && !bodies.HeadRb.isKinematic)
        {
            bodies.HeadRb.AddForce(_braceNormal * (4.8f * _braceUrgency), ForceMode.Acceleration);
        }
    }

    private static void StepBodyWrithe(PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        // Only writhe when player actually has active trauma/bleeding or fresh ragdoll agony
        float traumaWeight = Mathf.Clamp01(TraumaState.BleedRate / 4.0f);
        if (traumaWeight < 0.12f)
            return;

        if (!StumbleController.IsStumbling)
            EuphoriaAnimator.Play(EuphoriaAnimClip.BodyWrithe, 1f, traumaWeight);

        _writhePhase += fdt * Mathf.Lerp(2.6f, 4.2f, traumaWeight);
        float slowRoll = Mathf.Sin(_writhePhase);
        float pulse = Mathf.Sin(_writhePhase * 1.63f);

        if (bodies?.ChestRb != null && !bodies.ChestRb.isKinematic && physRig.m_chest != null)
        {
            Vector3 torque = physRig.m_chest.forward * (slowRoll * 4.2f * traumaWeight)
                           + physRig.m_chest.right * (pulse * 3.1f * traumaWeight);
            bodies.ChestRb.AddTorque(torque, ForceMode.Acceleration);
        }

        if (bodies?.PelvisRb != null && !bodies.PelvisRb.isKinematic && physRig.m_pelvis != null)
        {
            Vector3 torque = physRig.m_pelvis.forward * (-slowRoll * 2.8f * traumaWeight);
            bodies.PelvisRb.AddTorque(torque, ForceMode.Acceleration);
        }

        // Curl one free hand intermittently toward chest ONLY if player is NOT holding a gun / reloading!
        if (!InjuryController.IsChestClutchActive && !RagdollPhysicsEnhancer.IsReloadingPose && physRig.m_chest != null)
        {
            Vector3 chestCore = physRig.m_chest.position + physRig.m_chest.forward * 0.12f - physRig.m_chest.up * 0.08f;
            float reachWeight = Mathf.Max(0f, pulse) * 7.5f * traumaWeight;
            if (reachWeight > 0.5f && EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand))
            {
                PullHand(physRig.leftHand.rb, chestCore - physRig.m_chest.right * 0.08f, bodies?.ChestRb != null ? bodies.ChestRb.velocity : Vector3.zero, reachWeight);
            }
        }
    }

    private static void PullHand(Rigidbody rb, Vector3 targetWorld, Vector3 refVel, float maxAccel)
    {
        if (rb == null || rb.isKinematic)
            return;
        if (!float.IsFinite(targetWorld.x) || !float.IsFinite(targetWorld.y) || !float.IsFinite(targetWorld.z))
            return;

        Vector3 err = targetWorld - rb.position;
        Vector3 accel = Vector3.ClampMagnitude(err * 28f - (rb.velocity - refVel) * 3.2f, maxAccel);
        rb.AddForce(accel, ForceMode.Acceleration);
    }
}
