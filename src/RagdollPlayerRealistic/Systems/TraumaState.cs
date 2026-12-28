using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Tracks blood loss, bleeding rate, arm trauma, heartbeat pulses, and hard ground-impact slams
/// inspired by ImpactBlackout, Hemorrhage, and QuestRagdoll.
/// </summary>
public static class TraumaState
{
    public static float BloodVolume { get; private set; } = 100f;
    public static float BleedRate { get; private set; }
    public static bool LeftArmDamaged => _leftArmTimer > 0f;
    public static bool RightArmDamaged => _rightArmTimer > 0f;

    private static float _leftArmTimer;
    private static float _rightArmTimer;
    private static float _nextHeartbeatTime;
    private static float _prevPelvisSpeed;
    private static float _impactCooldown;
    private static bool _criticalCollapseFired;

    public static void Reset()
    {
        BloodVolume = 100f;
        BleedRate = 0f;
        _leftArmTimer = 0f;
        _rightArmTimer = 0f;
        _nextHeartbeatTime = 0f;
        _prevPelvisSpeed = 0f;
        _impactCooldown = 0f;
        _criticalCollapseFired = false;
        TraumaOverlay.Clear();
    }

    public static void OnPlayerHit(HitZone zone, float damage)
    {
        if (!ModConfig.IsEnabled)
            return;

        float strength = Mathf.Clamp(damage / 18f, 0.45f, 1.8f);
        bool isHead = zone == HitZone.Head;

        // Zone-scaled bleeding rates (%/sec) that clot down over time
        float addedBleed = zone switch
        {
            HitZone.LeftArm or HitZone.RightArm => 2.6f * strength,
            HitZone.Pelvis => 3.2f * strength,
            HitZone.Chest => 2.8f * strength,
            HitZone.Head => 4.0f * strength,
            _ => 1.5f * strength
        };

        if (ModConfig.BleedOutSystem)
        {
            BleedRate = Mathf.Min(12f, BleedRate + addedBleed);
            BloodVolume = Mathf.Max(0f, BloodVolume - addedBleed * 1.4f);
        }

        if (zone == HitZone.LeftArm) _leftArmTimer = Mathf.Max(_leftArmTimer, 8.5f);
        if (zone == HitZone.RightArm) _rightArmTimer = Mathf.Max(_rightArmTimer, 8.5f);

        TraumaOverlay.AddHitSplatter(Mathf.Clamp01(strength / 1.4f), isHead);
        HapticsFeedback.PulseHit(zone, strength);
    }

    public static void Update(float dt, RigManager rig, RigBodyCache bodies)
    {
        if (!ModConfig.IsEnabled)
            return;

        if (_leftArmTimer > 0f) _leftArmTimer = Mathf.Max(0f, _leftArmTimer - dt);
        if (_rightArmTimer > 0f) _rightArmTimer = Mathf.Max(0f, _rightArmTimer - dt);
        if (_impactCooldown > 0f) _impactCooldown = Mathf.Max(0f, _impactCooldown - dt);

        if (ModConfig.BleedOutSystem)
        {
            if (BleedRate > 0.05f)
            {
                BloodVolume = Mathf.Max(0f, BloodVolume - BleedRate * dt);
                // Natural clotting gradually slows bleeding
                BleedRate = Mathf.Max(0f, BleedRate - dt * 0.16f);
            }
            else if (BloodVolume < 100f)
            {
                BloodVolume = Mathf.Min(100f, BloodVolume + dt * 2.1f);
            }

            // Heartbeat pulse when injured/bleeding
            if (BloodVolume < 78f && Time.time >= _nextHeartbeatTime)
            {
                float loss01 = Mathf.Clamp01(1f - BloodVolume / 100f);
                float bpmInterval = Mathf.Lerp(1.05f, 0.44f, loss01);
                _nextHeartbeatTime = Time.time + bpmInterval;
                TraumaOverlay.TriggerHeartbeatPulse(loss01);
                HapticsFeedback.PulseHeartbeat(loss01);
            }

            // Critical bleed-out collapse
            if (BloodVolume <= 22f && !_criticalCollapseFired && rig != null && rig.physicsRig != null && !InjuryController.IsHeadshotDown)
            {
                _criticalCollapseFired = true;
                TraumaOverlay.AddImpactBlackout(0.85f);
                RagdollPlayerMod.TriggerRagdoll(rig);
            }
            else if (BloodVolume > 38f)
            {
                _criticalCollapseFired = false;
            }
        }

        // Detect hard ground slams while ragdolled (QuestRagdoll impact haptics + flash)
        if (rig != null && rig.physicsRig != null && bodies?.PelvisRb != null)
        {
            float speed = bodies.PelvisRb.velocity.magnitude;
            bool isDown = (rig.physicsRig.torso != null && rig.physicsRig.torso.shutdown) || !rig.physicsRig.ballLocoEnabled || InjuryController.IsHeadshotDown;
            if (isDown && _impactCooldown <= 0f)
            {
                float deltaSpeed = _prevPelvisSpeed - speed;
                if (deltaSpeed > 4.6f)
                {
                    float sev = Mathf.Clamp01((deltaSpeed - 4.6f) / 7.5f);
                    _impactCooldown = 0.28f;
                    HapticsFeedback.PulseImpact(sev);
                    TraumaOverlay.AddImpactBlackout(sev * 0.65f);
                }
            }
            _prevPelvisSpeed = speed;
        }
        else
        {
            _prevPelvisSpeed = 0f;
        }
    }
}
