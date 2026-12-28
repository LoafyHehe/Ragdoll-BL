using System.Collections.Generic;
using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Caches key Rigidbodies of the local player's PhysicsRig once per level/avatar
/// so FixedUpdate injury/stumble physics execute with zero GetComponent calls.
/// </summary>
public sealed class RigBodyCache
{
    public PhysicsRig Rig;
    public Rigidbody PelvisRb;
    public Rigidbody ChestRb;
    public Rigidbody HeadRb;
    public Rigidbody LeftHandRb;
    public Rigidbody RightHandRb;
    public readonly List<Rigidbody> AllRbs = new(24);
    public readonly List<float> SavedDrag = new(24);
    public readonly List<float> SavedAngularDrag = new(24);
    public bool DragsOverridden;

    public void Refresh(PhysicsRig physRig)
    {
        AllRbs.Clear();
        SavedDrag.Clear();
        SavedAngularDrag.Clear();
        DragsOverridden = false;
        Rig = physRig;

        if (physRig == null)
        {
            PelvisRb = null;
            ChestRb = null;
            HeadRb = null;
            LeftHandRb = null;
            RightHandRb = null;
            return;
        }

        PelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        HeadRb = physRig.m_head != null ? physRig.m_head.GetComponent<Rigidbody>() : null;
        LeftHandRb = physRig.leftHand != null ? physRig.leftHand.rb : null;
        RightHandRb = physRig.rightHand != null ? physRig.rightHand.rb : null;

        if (physRig.selfRbs != null)
        {
            foreach (Rigidbody rb in physRig.selfRbs)
            {
                if (rb == null) continue;
                AllRbs.Add(rb);
                SavedDrag.Add(rb.drag);
                SavedAngularDrag.Add(rb.angularDrag);
            }
        }

        // Locate the upper-torso / chest RB geometrically (works on every custom avatar)
        ChestRb = PelvisRb;
        if (PelvisRb != null && HeadRb != null && AllRbs.Count > 0)
        {
            Vector3 chestTarget = Vector3.Lerp(PelvisRb.position, HeadRb.position, 0.56f);
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < AllRbs.Count; i++)
            {
                Rigidbody rb = AllRbs[i];
                if (rb == null || rb == HeadRb || rb == LeftHandRb || rb == RightHandRb)
                    continue;

                float d = (rb.position - chestTarget).sqrMagnitude;
                if (d < bestDistSq)
                {
                    bestDistSq = d;
                    ChestRb = rb;
                }
            }
        }
    }

    public void ApplyStiffening(float linearDrag, float angularDrag)
    {
        if (DragsOverridden)
            return;

        for (int i = 0; i < AllRbs.Count; i++)
        {
            Rigidbody rb = AllRbs[i];
            if (rb == null) continue;
            if (rb.drag < linearDrag) rb.drag = linearDrag;
            if (rb.angularDrag < angularDrag) rb.angularDrag = angularDrag;
        }
        DragsOverridden = true;
    }

    public void RestoreDrags()
    {
        if (!DragsOverridden)
            return;

        for (int i = 0; i < AllRbs.Count && i < SavedDrag.Count; i++)
        {
            Rigidbody rb = AllRbs[i];
            if (rb == null) continue;
            rb.drag = SavedDrag[i];
            rb.angularDrag = SavedAngularDrag[i];
        }
        DragsOverridden = false;
    }
}

/// <summary>
/// Manages locational gunshot injury states:
/// - Single leg shot: progressive limp & stride wobble
/// - Both legs shot: severe limp, slow walk, periodic stumble-overs
/// - Chest shot: directional pushback + 5s locked arm clutching directly over the wound
/// - Head shot: realistic straight-down drop + curling arms + stiffened posture
/// </summary>
public static class InjuryController
{
    public static int LeftLegWounds { get; private set; }
    public static int RightLegWounds { get; private set; }
    public static bool IsChestClutchActive => _chestClutchTimer > 0f;
    public static bool IsHeadshotDown { get; private set; }
    public static bool HasInjuredLeg => LeftLegWounds > 0 || RightLegWounds > 0;
    public static bool BothLegsInjured => LeftLegWounds > 0 && RightLegWounds > 0;

    private static float _chestClutchTimer;
    private static Vector3 _chestWoundLocalOffset;
    private static Transform _chestWoundFrame;

    private static float _headshotCurlTimer;
    private static float _limpPhase;
    private static float _nextBothLegStumbleTime;
    private static float _legHealTimer;

    // Strong PD spring gains so hands lock unmistakably over the wound & curl tight on headshot
    private const float ClutchSpring = 380f;
    private const float ClutchDamper = 28f;
    private const float MaxHandForce = 4400f;

    public static void ResetAll(RigBodyCache bodies)
    {
        LeftLegWounds = 0;
        RightLegWounds = 0;
        _chestClutchTimer = 0f;
        _chestWoundFrame = null;
        _chestWoundLocalOffset = Vector3.zero;
        _headshotCurlTimer = 0f;
        IsHeadshotDown = false;
        _limpPhase = 0f;
        _nextBothLegStumbleTime = 0f;
        _legHealTimer = 0f;

        RigCrouchController.ClearImmediate();
        bodies?.RestoreDrags();
    }

    public static void ClearDownState(RigBodyCache bodies)
    {
        IsHeadshotDown = false;
        _headshotCurlTimer = 0f;
        RigCrouchController.ClearImmediate();
        bodies?.RestoreDrags();
    }

    public static void RegisterHit(
        RigManager rig,
        RigBodyCache bodies,
        HitZone zone,
        Vector3 hitPoint,
        Vector3 shotDirection,
        float damage)
    {
        if (!ModConfig.IsEnabled || !ModConfig.LocationalInjuries || rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        RigCrouchController.EnsureCached(rig, physRig);
        Vector3 fallbackFwd = physRig.m_pelvis != null ? -physRig.m_pelvis.transform.forward : -rig.transform.forward;
        Vector3 dir = shotDirection.sqrMagnitude > 0.001f ? shotDirection.normalized : fallbackFwd;
        float strength = Mathf.Clamp(damage / 18f, 0.7f, 1.8f);

        switch (zone)
        {
            case HitZone.LeftLeg:
                LeftLegWounds = Mathf.Min(LeftLegWounds + 1, 3);
                _legHealTimer = 35f;
                ApplyLegJolt(bodies, physRig, dir, sideSign: -1f, strength);
                if (BothLegsInjured)
                    _nextBothLegStumbleTime = Time.time + Random.Range(0.9f, 2.0f);
                break;

            case HitZone.RightLeg:
                RightLegWounds = Mathf.Min(RightLegWounds + 1, 3);
                _legHealTimer = 35f;
                ApplyLegJolt(bodies, physRig, dir, sideSign: 1f, strength);
                if (BothLegsInjured)
                    _nextBothLegStumbleTime = Time.time + Random.Range(0.9f, 2.0f);
                break;

            case HitZone.Chest:
            case HitZone.Pelvis:
                TriggerChestShot(physRig, bodies, hitPoint, dir, strength);
                break;

            case HitZone.Head:
                TriggerHeadShot(rig, physRig, bodies, dir);
                break;

            case HitZone.LeftArm:
                if (bodies.LeftHandRb != null)
                    bodies.LeftHandRb.AddForce(dir * (2.8f * strength), ForceMode.VelocityChange);
                break;

            case HitZone.RightArm:
                if (bodies.RightHandRb != null)
                    bodies.RightHandRb.AddForce(dir * (2.8f * strength), ForceMode.VelocityChange);
                break;
        }
    }

    public static void OnFootstep(RigManager rig, RigBodyCache bodies)
    {
        if (!HasInjuredLeg || IsHeadshotDown || rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;
        if (physRig.torso.shutdown || !physRig.ballLocoEnabled)
            return;

        Transform pelvis = physRig.m_pelvis?.transform;
        if (pelvis == null)
            return;

        float sideSign = (RightLegWounds > LeftLegWounds) ? 1f : (LeftLegWounds > RightLegWounds ? -1f : (Random.value > 0.5f ? 1f : -1f));
        float severity = BothLegsInjured ? 1.55f : 0.85f;

        // Visible crouched dip on every injured step
        RigCrouchController.TriggerDip(BothLegsInjured ? 0.19f : 0.13f);

        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(Vector3.down * (2.0f * severity) + pelvis.right * (sideSign * 1.05f * severity), ForceMode.VelocityChange);
        }

        // Leave an occasional blood drop when stepping with an injured leg
        if (physRig.feet != null && Random.value < (BothLegsInjured ? 0.85f : 0.45f))
        {
            BloodSystem.OnInjuredFootstep(physRig.feet.transform.position);
        }
    }

    public static void FixedUpdate(float fdt, RigManager rig, RigBodyCache bodies)
    {
        if (!ModConfig.IsEnabled || !ModConfig.LocationalInjuries || rig == null || rig.physicsRig == null)
            return;

        PhysicsRig physRig = rig.physicsRig;

        // Gradual natural recovery if player stops getting shot for a long time
        if (HasInjuredLeg && !IsHeadshotDown)
        {
            _legHealTimer -= fdt;
            if (_legHealTimer <= 0f)
            {
                if (LeftLegWounds > 0) LeftLegWounds--;
                if (RightLegWounds > 0) RightLegWounds--;
                _legHealTimer = HasInjuredLeg ? 20f : 0f;
            }
        }

        // 1. Headshot: drop straight down, curl arms inward, hold stiff posture
        if (IsHeadshotDown)
        {
            UpdateHeadshotPosture(physRig, bodies, fdt);
            return;
        }

        // 2. Chest shot: lock both arms onto the exact gunshot wound for 5 seconds + hunched crouch
        if (_chestClutchTimer > 0f)
        {
            _chestClutchTimer -= fdt;
            UpdateChestClutch(physRig, bodies);
        }

        // 3. Drive smooth base crouch height when not actively stumbling
        if (!StumbleController.IsStumbling)
        {
            float baseCrouch = 0f;
            if (BothLegsInjured)
                baseCrouch = 0.34f;
            else if (HasInjuredLeg)
                baseCrouch = 0.16f;

            if (_chestClutchTimer > 0f)
            {
                float chestCrouch = 0.24f * Mathf.Clamp01(_chestClutchTimer / 1.5f);
                if (chestCrouch > baseCrouch) baseCrouch = chestCrouch;
            }

            RigCrouchController.SetBaseTarget(baseCrouch);
        }

        // 4. Leg injury: crouched limp drag & knee-drop stumble-overs (legs stay firm!)
        if (HasInjuredLeg && !physRig.torso.shutdown && physRig.ballLocoEnabled && !StumbleController.IsStumbling)
        {
            UpdateLegLimp(rig, physRig, bodies, fdt);
        }

        // 5. Arm injury: subtle shock recoil jitter on the damaged hand
        if (TraumaState.LeftArmDamaged && bodies.LeftHandRb != null && !bodies.LeftHandRb.isKinematic)
        {
            bodies.LeftHandRb.AddForce(Random.insideUnitSphere * 65f, ForceMode.Force);
        }
        if (TraumaState.RightArmDamaged && bodies.RightHandRb != null && !bodies.RightHandRb.isKinematic)
        {
            bodies.RightHandRb.AddForce(Random.insideUnitSphere * 65f, ForceMode.Force);
        }
    }

    private static void ApplyLegJolt(RigBodyCache bodies, PhysicsRig physRig, Vector3 dir, float sideSign, float strength)
    {
        // Keep legs firm and drop straight into a knee-bent crouch instead of floppy spaghetti legs
        physRig.KinematicLegs();
        RigCrouchController.TriggerDip(BothLegsInjured ? 0.26f : 0.18f);

        Vector3 flatDir = Vector3.ProjectOnPlane(dir, Vector3.up);
        if (flatDir.sqrMagnitude > 0.0001f)
            flatDir.Normalize();
        else
            flatDir = Vector3.zero;

        if (physRig.rbFeet != null && !physRig.rbFeet.isKinematic)
            physRig.rbFeet.AddForce(flatDir * (1.8f * strength), ForceMode.VelocityChange);

        if (bodies.PelvisRb != null && !bodies.PelvisRb.isKinematic)
        {
            bodies.PelvisRb.AddForce(flatDir * (2.0f * strength) + Vector3.down * (2.6f * strength), ForceMode.VelocityChange);
            if (physRig.m_pelvis != null)
                bodies.PelvisRb.angularVelocity += physRig.m_pelvis.transform.forward * (-sideSign * 2.4f * strength);
        }
    }

    private static void TriggerChestShot(PhysicsRig physRig, RigBodyCache bodies, Vector3 hitPoint, Vector3 dir, float strength)
    {
        // 1. Crisp directional pushback across locomotion ball, pelvis, and chest
        Vector3 knockDir = Vector3.ProjectOnPlane(dir, Vector3.up);
        if (knockDir.sqrMagnitude < 0.01f)
            knockDir = -physRig.m_pelvis.transform.forward;
        knockDir = (knockDir.normalized + Vector3.up * 0.12f).normalized;

        Vector3 rightAxis = Vector3.Cross(Vector3.up, knockDir).normalized;

        if (physRig.rbFeet != null)
            physRig.rbFeet.AddForce(knockDir * (3.8f * strength), ForceMode.VelocityChange);

        if (physRig.rbKnee != null)
            physRig.rbKnee.AddForce(knockDir * (3.2f * strength), ForceMode.VelocityChange);

        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(knockDir * (5.8f * strength), ForceMode.VelocityChange);
            bodies.PelvisRb.angularVelocity += rightAxis * (2.6f * strength);
        }

        if (bodies.ChestRb != null && bodies.ChestRb != bodies.PelvisRb)
        {
            bodies.ChestRb.AddForce(knockDir * (6.8f * strength), ForceMode.VelocityChange);
            bodies.ChestRb.angularVelocity += rightAxis * (3.4f * strength);
        }

        // 2. Store exact wound offset relative to the torso frame so hands stay clamped over it
        _chestWoundFrame = physRig.m_pelvis != null ? physRig.m_pelvis.transform : physRig.transform;
        Vector3 clampedWound = hitPoint;
        if (physRig.m_head != null && physRig.m_pelvis != null)
        {
            Vector3 chestCenter = Vector3.Lerp(physRig.m_pelvis.transform.position, physRig.m_head.transform.position, 0.56f);
            Vector3 offset = hitPoint - chestCenter;
            if (offset.magnitude > 0.34f)
                clampedWound = chestCenter + offset.normalized * 0.34f;
        }
        _chestWoundLocalOffset = _chestWoundFrame.InverseTransformPoint(clampedWound);

        // 3. Optionally drop held weapons/items so hands cleanly rush to clutch the wound
        if (ModConfig.DetachHandsOnChestShot)
        {
            DetachHand(physRig.leftHand);
            DetachHand(physRig.rightHand);
        }

        _chestClutchTimer = ModConfig.ChestHoldDuration;
        RigCrouchController.TriggerDip(0.22f);
    }

    private static void TriggerHeadShot(RigManager rig, PhysicsRig physRig, RigBodyCache bodies, Vector3 dir)
    {
        StumbleController.Cancel();
        RigCrouchController.ClearImmediate();
        _chestClutchTimer = 0f;

        IsHeadshotDown = true;
        _headshotCurlTimer = 10.0f;

        // Release held objects so arms curl realistically
        DetachHand(physRig.leftHand);
        DetachHand(physRig.rightHand);

        // Kill leg support immediately so the body drops straight down (not cartoon fly-back)
        physRig.DisableBallLoco();
        physRig.PhysicalLegs();
        physRig.legLf?.ShutdownLimb();
        physRig.legRt?.ShutdownLimb();
        physRig.ShutdownRig();
        physRig.RagdollRig();

        // Straight-down realistic crumple with only a tiny bullet nudge
        Vector3 tinyNudge = Vector3.ProjectOnPlane(dir, Vector3.up).normalized * 0.9f;
        if (bodies.HeadRb != null)
        {
            bodies.HeadRb.AddForce(tinyNudge * 1.1f + Vector3.down * 2.2f, ForceMode.VelocityChange);
        }
        if (bodies.ChestRb != null && bodies.ChestRb != bodies.PelvisRb)
        {
            bodies.ChestRb.AddForce(Vector3.down * 2.8f + tinyNudge * 0.35f, ForceMode.VelocityChange);
        }
        if (bodies.PelvisRb != null)
        {
            bodies.PelvisRb.AddForce(Vector3.down * 3.4f, ForceMode.VelocityChange);
        }
        if (physRig.rbKnee != null)
        {
            physRig.rbKnee.AddForce(Vector3.down * 2.5f, ForceMode.VelocityChange);
        }

        // Body stiffening (elevated drag & angular drag gives heavy rigid posture on impact)
        if (ModConfig.HeadshotStiffening)
        {
            bodies.ApplyStiffening(linearDrag: 1.6f, angularDrag: 9.5f);
        }
    }

    private static void UpdateChestClutch(PhysicsRig physRig, RigBodyCache bodies)
    {
        if (_chestWoundFrame == null)
        {
            _chestClutchTimer = 0f;
            return;
        }

        Vector3 woundWorld = _chestWoundFrame.TransformPoint(_chestWoundLocalOffset);
        Vector3 right = _chestWoundFrame.right;

        // Slight left/right offset so hands cup side-by-side over the wound without fighting colliders
        Vector3 leftTarget = woundWorld - right * 0.05f;
        Vector3 rightTarget = woundWorld + right * 0.05f;

        Vector3 refVel = bodies.ChestRb != null ? bodies.ChestRb.velocity : Vector3.zero;
        ApplyHandPull(bodies.LeftHandRb, leftTarget, refVel, ClutchSpring, ClutchDamper);
        ApplyHandPull(bodies.RightHandRb, rightTarget, refVel, ClutchSpring, ClutchDamper);
    }

    private static void UpdateHeadshotPosture(PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        if (_headshotCurlTimer > 0f)
            _headshotCurlTimer -= fdt;

        if (physRig.m_pelvis == null || physRig.m_head == null)
            return;

        Transform pelvis = physRig.m_pelvis.transform;
        Transform head = physRig.m_head.transform;
        Vector3 chestCenter = Vector3.Lerp(pelvis.position, head.position, 0.62f);
        Vector3 fwd = Vector3.ProjectOnPlane(pelvis.forward, Vector3.up);
        if (fwd.sqrMagnitude < 0.01f) fwd = pelvis.forward;
        fwd.Normalize();
        Vector3 right = pelvis.right;

        // Classic post-headshot curling / decorticate posture: forearms folded tight up to chest
        float curlStrength = _headshotCurlTimer > 0f ? 240f : 125f;
        Vector3 leftCurl = chestCenter - right * 0.13f + fwd * 0.16f + pelvis.up * 0.04f;
        Vector3 rightCurl = chestCenter + right * 0.13f + fwd * 0.16f + pelvis.up * 0.04f;

        Vector3 refVel = bodies.ChestRb != null ? bodies.ChestRb.velocity : Vector3.zero;
        ApplyHandPull(bodies.LeftHandRb, leftCurl, refVel, curlStrength, 24f);
        ApplyHandPull(bodies.RightHandRb, rightCurl, refVel, curlStrength, 24f);

        // Keep torso/legs locked stiff while on the ground
        if (ModConfig.HeadshotStiffening)
        {
            for (int i = 0; i < bodies.AllRbs.Count; i++)
            {
                Rigidbody rb = bodies.AllRbs[i];
                if (rb == null) continue;
                rb.angularVelocity *= Mathf.Clamp01(1f - fdt * 7.5f);
            }
        }
    }

    private static void UpdateLegLimp(RigManager rig, PhysicsRig physRig, RigBodyCache bodies, float fdt)
    {
        Rigidbody feetRb = physRig.rbFeet;
        Rigidbody pelvisRb = bodies.PelvisRb;
        if (pelvisRb == null && feetRb == null)
            return;

        // Measure and damp rbFeet directly — damping only pelvisRb gets overwritten by ballLoco!
        Rigidbody locoRb = feetRb != null ? feetRb : pelvisRb;
        Vector3 vel = locoRb.velocity;
        Vector3 flatVel = Vector3.ProjectOnPlane(vel, Vector3.up);
        float speed = flatVel.magnitude;

        if (speed < 0.22f)
            return;

        // Limp speed cap directly on locomotion ball
        float maxSpeed = BothLegsInjured ? 1.35f : 2.45f;
        if (speed > maxSpeed)
        {
            Vector3 clamped = flatVel * (maxSpeed / speed);
            locoRb.velocity = new Vector3(clamped.x, vel.y, clamped.z);
        }

        // Asymmetric crouched limp gait hitch (firm knees, zero flopping!)
        float prevSin = Mathf.Sin(_limpPhase);
        _limpPhase += fdt * (BothLegsInjured ? 4.6f : 5.6f);
        float curSin = Mathf.Sin(_limpPhase);

        float hurtSide = (RightLegWounds > LeftLegWounds) ? 1f : (LeftLegWounds > RightLegWounds ? -1f : (curSin >= 0f ? 1f : -1f));

        // On each hurt-leg beat, dip down visibly into a crouched limp & tilt sideways
        if (prevSin <= 0.72f && curSin > 0.72f)
        {
            float sev = BothLegsInjured ? 1.55f : 0.9f;
            RigCrouchController.TriggerDip(BothLegsInjured ? 0.18f : 0.14f);
            Vector3 sideHitch = physRig.m_pelvis.transform.right * (hurtSide * 0.85f * sev);
            Vector3 slowBurst = -flatVel.normalized * (0.72f * sev);

            if (feetRb != null)
                feetRb.AddForce(slowBurst + sideHitch * 0.45f, ForceMode.VelocityChange);

            if (pelvisRb != null)
            {
                pelvisRb.AddForce(Vector3.down * (1.45f * sev) + sideHitch, ForceMode.VelocityChange);
                pelvisRb.angularVelocity += physRig.m_pelvis.transform.forward * (-hurtSide * 2.1f * sev);
            }
        }

        // If BOTH legs are shot, periodically trip and stumble over while trying to walk!
        if (BothLegsInjured && speed > 0.55f && Time.time >= _nextBothLegStumbleTime)
        {
            _nextBothLegStumbleTime = Time.time + Random.Range(2.1f, 3.8f);
            Vector3 push = flatVel.normalized + physRig.m_pelvis.transform.right * (Random.value > 0.5f ? 0.65f : -0.65f);
            StumbleController.BeginBriefLegStumble(rig, push, duration: Random.Range(1.0f, 1.45f));
        }
    }

    private static void ApplyHandPull(Rigidbody handRb, Vector3 targetWorld, Vector3 refVelocity, float kp, float kd)
    {
        if (handRb == null)
            return;

        Vector3 error = targetWorld - handRb.position;
        Vector3 relVel = handRb.velocity - refVelocity;
        Vector3 force = error * kp - relVel * kd;

        float mag = force.magnitude;
        if (mag > MaxHandForce)
            force = force * (MaxHandForce / mag);

        handRb.AddForce(force, ForceMode.Force);
    }

    private static void DetachHand(Hand hand)
    {
        if (hand == null)
            return;

        GameObject attachedGo = hand.m_CurrentAttachedGO;
        if (attachedGo == null)
            return;

        Grip grip = attachedGo.GetComponent<Grip>();
        if (grip != null && hand.m_CurrentAttachedGO == grip.gameObject)
        {
            grip.ForceDetach(hand);
        }
    }
}
