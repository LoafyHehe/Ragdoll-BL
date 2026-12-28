using System.Collections.Generic;
using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Upgrades BONELAB's core player ragdoll physics, keeps VR hands free &amp; gun reloading functional
/// while ragdolled, and provides thumbstick movement steering during stumbles and ragdoll crawls.
/// </summary>
public static class RagdollPhysicsEnhancer
{
    private static readonly List<float> _savedDepenetration = new(24);
    private static bool _depenetrationSaved;
    private static int _worldMask = ~0;
    private static RigManager _maskedRig;

    // Cached hand attachment classification (avoids GetComponent per frame)
    private static GameObject _lastLeftGo;
    private static GameObject _lastRightGo;
    private static bool _leftHasGun;
    private static bool _rightHasGun;
    private static bool _leftHasMag;
    private static bool _rightHasMag;

    public static bool IsHoldingGun => _leftHasGun || _rightHasGun;
    public static bool IsHoldingMagazine => _leftHasMag || _rightHasMag;
    public static bool IsReloadingPose => ModConfig.RagdollReloadAssist && IsHoldingGun;

    public static void Reset()
    {
        _lastLeftGo = null;
        _lastRightGo = null;
        _leftHasGun = false;
        _rightHasGun = false;
        _leftHasMag = false;
        _rightHasMag = false;
        _maskedRig = null;
        _worldMask = ~0;
        _savedDepenetration.Clear();
        _depenetrationSaved = false;
    }

    public static void RefreshHeldItems(PhysicsRig physRig)
    {
        if (physRig == null)
        {
            _leftHasGun = _rightHasGun = _leftHasMag = _rightHasMag = false;
            _lastLeftGo = _lastRightGo = null;
            return;
        }

        if (physRig.leftHand != null)
        {
            GameObject go = physRig.leftHand.m_CurrentAttachedGO;
            if (go != _lastLeftGo)
            {
                _lastLeftGo = go;
                ClassifyAttachment(go, out _leftHasGun, out _leftHasMag);
            }
        }
        else
        {
            _lastLeftGo = null;
            _leftHasGun = _leftHasMag = false;
        }

        if (physRig.rightHand != null)
        {
            GameObject go = physRig.rightHand.m_CurrentAttachedGO;
            if (go != _lastRightGo)
            {
                _lastRightGo = go;
                ClassifyAttachment(go, out _rightHasGun, out _rightHasMag);
            }
        }
        else
        {
            _lastRightGo = null;
            _rightHasGun = _rightHasMag = false;
        }
    }

    /// <summary>
    /// Enters ragdoll cleanly:
    /// - True heavy limp torso + legs (or ARM_CONTROL semi-upright torso)
    /// - Hands remain alive &amp; tracked so you can aim, shoot, grab, and reload while ragdolled
    /// - Preserves body momentum and clamps depenetration velocity for solid weighty landings
    /// </summary>
    public static void ApplyRagdollState(
        RigManager rig,
        PhysicsRig physRig,
        RigBodyCache bodies,
        bool forceDeadArms = false)
    {
        if (physRig == null)
            return;

        EnsureMask(rig);
        Vector3 carryVel = physRig.wholeBodyVelocity;
        if (carryVel.sqrMagnitude < 0.001f && physRig.rbFeet != null)
            carryVel = physRig.rbFeet.velocity;

        bool keepHands = ModConfig.KeepHandsActiveInRagdoll && !forceDeadArms;

        if (!keepHands)
        {
            physRig.ShutdownRig();
            physRig.RagdollRig();
        }
        else if (ModConfig.Mode == RagdollMode.LIMP)
        {
            physRig.DisableBallLoco();
            physRig.PhysicalLegs();
            physRig.legLf?.ShutdownLimb();
            physRig.legRt?.ShutdownLimb();

            if (physRig.torso != null)
            {
                physRig.torso.ZeroTargets();
                physRig.torso.UpdateSpineDrives(0f, 0f, 0f);
                physRig.torso.shutdown = true;
            }

            physRig.RagdollRig();
            ActivateHand(physRig.leftHand);
            ActivateHand(physRig.rightHand);
        }
        else // ARM_CONTROL: legs limp, upper torso gently resists flopping upside down, hands live
        {
            physRig.DisableBallLoco();
            physRig.PhysicalLegs();
            physRig.legLf?.ShutdownLimb();
            physRig.legRt?.ShutdownLimb();
            physRig.RagdollRig();

            if (physRig.torso != null)
            {
                physRig.torso.shutdown = false;
                physRig.torso.UpdateSpineDrives(0.26f, 0.22f, 0.65f);
            }

            ActivateHand(physRig.leftHand);
            ActivateHand(physRig.rightHand);
        }

        if (ModConfig.ImprovedRagdollPhysics)
        {
            ApplyWeightAndMomentum(physRig, bodies, carryVel);
        }
    }

    /// <summary>
    /// Runs every fixed frame while the player is down/ragdolled:
    /// - Keeps VR arms/hands &amp; finger colliders live for reloading
    /// - Stabilizes chest slightly while holding a gun so magwell alignment feels crisp
    /// - Applies grounded thumbstick crawl/roll movement
    /// </summary>
    public static void FixedUpdateRagdolled(RigManager rig, PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        if (rig == null || physRig == null)
            return;

        EnsureMask(rig);
        RefreshHeldItems(physRig);

        if (ModConfig.KeepHandsActiveInRagdoll && !InjuryController.IsHeadshotDown)
        {
            MaintainHandForCombatAndReload(physRig.leftHand);
            MaintainHandForCombatAndReload(physRig.rightHand);
        }

        // Gentle torso stability while holding a weapon on the ground so reloading & aiming feel responsive
        if (ModConfig.RagdollReloadAssist && IsHoldingGun && bodies?.ChestRb != null && !bodies.ChestRb.isKinematic)
        {
            Vector3 vel = bodies.ChestRb.velocity;
            if (vel.sqrMagnitude < 2.5f)
            {
                bodies.ChestRb.angularVelocity *= Mathf.Clamp01(1f - fdt * 3.5f);
            }
        }

        // Subtle rest-state angular settle so heavy bodies don't twitch endlessly on Quest floors
        if (ModConfig.ImprovedRagdollPhysics && bodies?.PelvisRb != null && !bodies.PelvisRb.isKinematic)
        {
            float spdSq = bodies.PelvisRb.velocity.sqrMagnitude;
            if (spdSq < 0.25f)
            {
                bodies.PelvisRb.angularVelocity *= Mathf.Clamp01(1f - fdt * 2.4f);
            }
        }

        if (ModConfig.RagdollMoveControl && !InjuryController.IsHeadshotDown)
        {
            ApplyRagdollCrawlMovement(rig, physRig, bodies, fdt);
        }
    }

    public static void PerformSmoothStandUp(RigManager rig, PhysicsRig physRig, RigBodyCache bodies)
    {
        if (physRig == null)
            return;

        RestoreDepenetration(bodies);

        if (physRig.leftHand?.physHand != null)
        {
            physRig.leftHand.physHand.shutdown = false;
            physRig.leftHand.physHand.UpdateArmDrives(1f, 1f, 1f);
        }
        if (physRig.rightHand?.physHand != null)
        {
            physRig.rightHand.physHand.shutdown = false;
            physRig.rightHand.physHand.UpdateArmDrives(1f, 1f, 1f);
        }

        physRig.legLf?.UpdateLimbDrives(1f, 1f, 1f);
        physRig.legRt?.UpdateLimbDrives(1f, 1f, 1f);
        physRig.torso?.UpdateSpineDrives(1f, 1f, 1f);

        physRig.TurnOnRig();
        physRig.UnRagdollRig();
        physRig.KinematicLegs();

        if (physRig.feet != null && physRig.knee != null && physRig.m_pelvis != null)
        {
            Vector3 pelvisPos = physRig.m_pelvis.position;
            Quaternion pelvisRot = physRig.m_pelvis.rotation;
            Vector3 standFeetPos = pelvisPos;

            EnsureMask(rig);
            if (Physics.Raycast(pelvisPos + Vector3.up * 0.25f, Vector3.down, out RaycastHit hit, 1.35f, _worldMask, QueryTriggerInteraction.Ignore))
            {
                standFeetPos = new Vector3(pelvisPos.x, Mathf.Max(hit.point.y + 0.05f, pelvisPos.y - 0.85f), pelvisPos.z);
            }

            Vector3 kneePos = Vector3.Lerp(standFeetPos, pelvisPos, 0.52f);
            physRig.feet.transform.SetPositionAndRotation(standFeetPos, pelvisRot);
            physRig.knee.transform.SetPositionAndRotation(kneePos, pelvisRot);
        }
    }

    /// <summary>
    /// Reads left thumbstick movement axis projected horizontally onto the player's HMD/torso view direction.
    /// Used both to steer stumbling AND crawl/roll while ragdolled.
    /// </summary>
    public static Vector3 GetThumbstickMoveWorld(RigManager rig, PhysicsRig physRig)
    {
        if (rig == null || rig.controllerRig == null)
            return Vector3.zero;

        Vector2 axis = rig.controllerRig.GetPrimaryAxis();
        if (!float.IsFinite(axis.x) || !float.IsFinite(axis.y) || axis.sqrMagnitude < 0.0225f)
            return Vector3.zero;

        Transform refTf = physRig != null && physRig.m_head != null
            ? physRig.m_head
            : (physRig != null && physRig.m_pelvis != null ? physRig.m_pelvis : rig.transform);

        Vector3 fwd = Vector3.ProjectOnPlane(refTf.forward, Vector3.up);
        if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
        else fwd.Normalize();

        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
        Vector3 world = fwd * axis.y + right * axis.x;
        return Vector3.ClampMagnitude(world, 1f);
    }

    private static void ApplyWeightAndMomentum(PhysicsRig physRig, RigBodyCache bodies, Vector3 carryVel)
    {
        physRig.SetFrictionNatural();

        if (carryVel.sqrMagnitude > 0.04f && bodies != null)
        {
            Vector3 clampedCarry = Vector3.ClampMagnitude(carryVel, 7.5f);
            if (bodies.PelvisRb != null && !bodies.PelvisRb.isKinematic)
                bodies.PelvisRb.velocity = Vector3.Lerp(bodies.PelvisRb.velocity, clampedCarry, 0.55f);
            if (bodies.ChestRb != null && !bodies.ChestRb.isKinematic)
                bodies.ChestRb.velocity = Vector3.Lerp(bodies.ChestRb.velocity, clampedCarry * 1.05f, 0.55f);
            if (bodies.HeadRb != null && !bodies.HeadRb.isKinematic)
                bodies.HeadRb.velocity = Vector3.Lerp(bodies.HeadRb.velocity, clampedCarry * 1.08f, 0.50f);
        }

        if (bodies != null && bodies.AllRbs.Count > 0 && !_depenetrationSaved)
        {
            _savedDepenetration.Clear();
            for (int i = 0; i < bodies.AllRbs.Count; i++)
            {
                Rigidbody rb = bodies.AllRbs[i];
                if (rb == null)
                {
                    _savedDepenetration.Add(10f);
                    continue;
                }
                _savedDepenetration.Add(rb.maxDepenetrationVelocity);
                rb.maxDepenetrationVelocity = Mathf.Min(rb.maxDepenetrationVelocity, 3.4f);
            }
            _depenetrationSaved = true;
        }
    }

    private static void RestoreDepenetration(RigBodyCache bodies)
    {
        if (!_depenetrationSaved || bodies == null)
            return;

        for (int i = 0; i < bodies.AllRbs.Count && i < _savedDepenetration.Count; i++)
        {
            Rigidbody rb = bodies.AllRbs[i];
            if (rb != null)
                rb.maxDepenetrationVelocity = _savedDepenetration[i];
        }
        _depenetrationSaved = false;
    }

    private static void ActivateHand(Hand hand)
    {
        if (hand == null)
            return;

        hand.EnableCollider();
        hand.HoverUnlock();

        PhysHand ph = hand.physHand;
        if (ph != null)
        {
            ph.shutdown = false;
            ph.SetRangeOfMotionActive();
            ph.SetFrictionNatural();
            ph.UpdateArmDrives(1f, 1f, 1f);
            ph.EnableFingerCollider();
        }
    }

    private static void MaintainHandForCombatAndReload(Hand hand)
    {
        if (hand == null)
            return;

        PhysHand ph = hand.physHand;
        if (ph != null)
        {
            if (ph.shutdown)
                ph.shutdown = false;
            ph.UpdateArmDrives(1f, 1f, 1f);
        }

        if (ModConfig.RagdollReloadAssist && hand.m_CurrentAttachedGO == null && hand.hoverLocked)
        {
            hand.HoverUnlock();
        }
    }

    private static void ApplyRagdollCrawlMovement(RigManager rig, PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        Vector3 input = GetThumbstickMoveWorld(rig, physRig);
        if (input.sqrMagnitude < 0.01f)
            return;

        Rigidbody pelvis = bodies?.PelvisRb;
        Rigidbody chest = bodies?.ChestRb;
        if (pelvis == null || pelvis.isKinematic)
            return;

        // Only push when near ground / not hurtling rapidly through the air
        Vector3 pVel = pelvis.velocity;
        if (Mathf.Abs(pVel.y) > 2.2f)
            return;

        Vector3 flatVel = Vector3.ProjectOnPlane(pVel, Vector3.up);
        const float maxCrawlSpeed = 1.45f;
        if (flatVel.magnitude < maxCrawlSpeed)
        {
            Vector3 drive = input * 4.2f;
            pelvis.AddForce(drive, ForceMode.Acceleration);
            if (chest != null && chest != pelvis && !chest.isKinematic)
            {
                chest.AddForce(drive * 0.85f, ForceMode.Acceleration);
                Vector3 rollAxis = Vector3.Cross(Vector3.up, input).normalized;
                chest.AddTorque(rollAxis * 3.0f, ForceMode.Acceleration);
            }
        }
    }

    private static void ClassifyAttachment(GameObject go, out bool isGun, out bool isMag)
    {
        isGun = false;
        isMag = false;
        if (go == null)
            return;

        isGun = go.GetComponentInParent<Gun>() != null;
        if (!isGun)
            isMag = go.GetComponentInParent<Magazine>() != null;
    }

    private static void EnsureMask(RigManager rig)
    {
        if (rig == null || _maskedRig == rig)
            return;

        _maskedRig = rig;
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
