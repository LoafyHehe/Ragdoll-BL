using System.Collections.Generic;
using BoneLib;
using Il2CppSLZ.Bonelab;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.Audio;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

public class RagdollPlayerMod : MelonMod
{
    public const string Version = "0.0.0";
    private const float DoubleTapTimer = 0.32f;
    private const float DoubleStandUpWindow = 0.45f;

    /// <summary>
    /// Tracks whether this mod initiated the active ragdoll so recovery logic stays compatible
    /// with other ragdoll/trauma mods.
    /// </summary>
    public static bool IsModControllingRagdoll { get; private set; }

    public static void SetModRagdollOwnership(bool active)
    {
        IsModControllingRagdoll = active;
    }

    private struct PendingHit
    {
        public RigManager Rig;
        public Transform Anchor;
        public HitZone Zone;
        public Vector3 HitPoint;
        public Vector3 HitNormal;
        public Vector3 ShotDir;
        public Collider HitCollider;
        public float Damage;
        public string AttackTypeName;
        public bool AllowExitWound;
    }

    private static float _lastTimeInput;
    private static bool _ragdollNextButton;
    private static float _lastStandUpTapTime = -10f;
    private static readonly List<FootstepSFX> _footsteps = new(2);
    private static readonly RigBodyCache _bodyCache = new();
    private static readonly List<PendingHit> _pendingHits = new(8);
    private static bool _firstHitLogged;

    public override void OnInitializeMelon()
    {
        Hooking.OnLevelLoaded += OnLevelLoaded;
        Hooking.OnPlayerResurrected += OnPlayerResurrected;

        ModConfig.SetupPreferences();
        ModConfig.SetupBoneMenu();
        MelonLogger.Msg($"[RPR] v{Version} initialized (Quest Standalone / net8).");
    }

    public override void OnPreferencesLoaded()
    {
        ModConfig.OnPreferencesLoaded();
    }

    public override void OnUpdate()
    {
        if (!ModConfig.IsEnabled)
            return;

        float dt = Time.deltaTime;
        // Tick pooled dripping blood wounds & VR trauma overlay (deferred warmup after level load)
        BloodSystem.Update(dt);
        TraumaOverlay.Update(dt);

        RigManager rig = Player.RigManager;
        if (!rig || rig.physicsRig == null || rig.activeSeat ||
            (UIRig.Instance != null && UIRig.Instance.popUpMenu != null && UIRig.Instance.popUpMenu.m_IsCursorShown))
            return;

        EnsureBodyCache(rig);
        TraumaState.Update(dt, rig, _bodyCache);
        BloodSystem.UpdateDragTrail(rig, _bodyCache);

        if (GetInput(GetController()))
        {
            PhysicsRig physRig = rig.physicsRig;
            bool isDown = (physRig.torso != null && physRig.torso.shutdown) || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;

            if (StumbleController.IsStumbling || isDown)
            {
                if (ModConfig.DoublePressStandUp && !StumbleController.IsStumbling)
                {
                    float now = Time.realtimeSinceStartup;
                    if (now - _lastStandUpTapTime <= DoubleStandUpWindow)
                    {
                        _lastStandUpTapTime = -10f;
                        UnragdollRig(rig);
                    }
                    else
                    {
                        _lastStandUpTapTime = now;
                        HapticsFeedback.PulseBoth(0.20f, 0.05f);
                    }
                }
                else
                {
                    UnragdollRig(rig);
                }
            }
            else
            {
                TriggerRagdoll(rig);
            }
        }
    }

    public override void OnFixedUpdate()
    {
        if (!ModConfig.IsEnabled)
        {
            _pendingHits.Clear();
            return;
        }

        DrainPendingHits();

        RigManager rig = Player.RigManager;
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureBodyCache(rig);

        float fdt = Time.fixedDeltaTime;
        StumbleController.FixedUpdate(fdt, _bodyCache);
        InjuryController.FixedUpdate(fdt, rig, _bodyCache);
        RigCrouchController.FixedUpdate(fdt, rig, rig.physicsRig);
    }

    public static bool DisableFootstep(FootstepSFX sfx)
    {
        if (!ModConfig.IsEnabled || sfx == null || !_footsteps.Contains(sfx))
            return false;

        PhysicsRig physicsRig = Player.PhysicsRig;
        if (physicsRig == null)
            return false;

        return (physicsRig.torso != null && physicsRig.torso.shutdown) || !physicsRig.ballLocoEnabled || InjuryController.IsHeadshotDown;
    }

    public static void OnPlayerFootstep(FootstepSFX sfx)
    {
        if (!ModConfig.IsEnabled || sfx == null || !_footsteps.Contains(sfx))
            return;

        RigManager rig = Player.RigManager;
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureBodyCache(rig);
        InjuryController.OnFootstep(rig, _bodyCache);
    }

    public static void QueuePlayerHit(
        RigManager rig,
        Transform anchor,
        HitZone zone,
        Vector3 hitPoint,
        Vector3 hitNormal,
        Vector3 shotDir,
        Collider hitCollider,
        float damage,
        string attackTypeName,
        bool allowExitWound)
    {
        if (_pendingHits.Count >= 8)
            _pendingHits.RemoveAt(0);

        _pendingHits.Add(new PendingHit
        {
            Rig = rig,
            Anchor = anchor,
            Zone = zone,
            HitPoint = hitPoint,
            HitNormal = hitNormal,
            ShotDir = shotDir,
            HitCollider = hitCollider,
            Damage = damage,
            AttackTypeName = attackTypeName,
            AllowExitWound = allowExitWound
        });
    }

    private static void DrainPendingHits()
    {
        if (_pendingHits.Count == 0)
            return;

        for (int i = 0; i < _pendingHits.Count; i++)
        {
            PendingHit h = _pendingHits[i];
            if (h.Rig == null || h.Rig.physicsRig == null)
                continue;

            bool logFirst = !_firstHitLogged;
            if (logFirst)
            {
                _firstHitLogged = true;
                MelonLogger.Msg($"[RPR] Processing first hit: zone={h.Zone}, dmg={h.Damage:F1}, type={h.AttackTypeName}");
            }

            try
            {
                // 1. Optimized procedural blood
                BloodSystem.RegisterGunshotBlood(
                    h.Rig,
                    h.Anchor,
                    h.Zone,
                    h.HitPoint,
                    h.HitNormal,
                    h.ShotDir,
                    h.HitCollider,
                    h.Damage,
                    h.AttackTypeName,
                    allowExitWound: h.AllowExitWound);

                if (logFirst)
                    MelonLogger.Msg("[RPR] First hit blood OK.");
            }
            catch (System.Exception ex)
            {
                MelonLogger.Error($"[RPR] Blood hit error: {ex}");
            }

            try
            {
                // 2. Locational gunshot physics + Euphoria behaviors + trauma/overlay/haptics
                EnsureBodyCache(h.Rig);
                InjuryController.RegisterHit(h.Rig, _bodyCache, h.Zone, h.HitPoint, h.ShotDir, h.Damage);
                EuphoriaController.OnPlayerHit(h.Rig, _bodyCache, h.Zone, h.HitPoint, h.ShotDir, h.Damage, h.AttackTypeName);
                TraumaState.OnPlayerHit(h.Zone, h.Damage);

                if (logFirst)
                    MelonLogger.Msg("[RPR] First hit injury OK.");
            }
            catch (System.Exception ex)
            {
                MelonLogger.Error($"[RPR] Injury hit error: {ex}");
            }
        }

        _pendingHits.Clear();
    }

    public static void TriggerTestShock()
    {
        RigManager rig = Player.RigManager;
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureBodyCache(rig);
        EuphoriaController.TriggerTestShock(rig);
    }

    public static void HealPlayerInjuries()
    {
        _pendingHits.Clear();
        StumbleController.Cancel(immediate: true);
        EuphoriaController.Reset();
        InjuryController.ResetAll(_bodyCache);
        TraumaState.Reset();
        IsModControllingRagdoll = false;
    }

    public static void TriggerRagdoll(RigManager rig)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureBodyCache(rig);
        IsModControllingRagdoll = true;

        // Momentum-preserving directional dive (QuestRagdoll-style) when running fast
        Vector3 moveVel = rig.physicsRig.rbFeet != null ? rig.physicsRig.rbFeet.velocity : Vector3.zero;
        Vector3 flatMove = Vector3.ProjectOnPlane(moveVel, Vector3.up);
        bool isDiving = ModConfig.DirectionalDive && flatMove.magnitude > 2.8f;

        if (!isDiving && ModConfig.RealisticStumble && !InjuryController.IsHeadshotDown)
        {
            // Phase 1: 2-second backward stumble with procedural walking legs & full movement steering
            StumbleController.BeginNormalStumble(rig, ModConfig.StumbleDuration);
            return;
        }

        // Instant ragdoll or action dive
        PhysicsRig physicsRig = rig.physicsRig;
        RigCrouchController.ClearImmediate();
        if (ModConfig.Mode == RagdollMode.LIMP)
        {
            physicsRig.ShutdownRig();
        }
        physicsRig.RagdollRig();

        if (ModConfig.Mode == RagdollMode.ARM_CONTROL)
        {
            physicsRig.DisableBallLoco();
            physicsRig.PhysicalLegs();
            physicsRig.legLf?.ShutdownLimb();
            physicsRig.legRt?.ShutdownLimb();
        }

        if (isDiving)
        {
            Vector3 diveBoost = flatMove.normalized * 2.4f + Vector3.up * 1.15f;
            if (_bodyCache.PelvisRb != null && !_bodyCache.PelvisRb.isKinematic)
                _bodyCache.PelvisRb.AddForce(diveBoost, ForceMode.VelocityChange);
            if (_bodyCache.ChestRb != null && _bodyCache.ChestRb != _bodyCache.PelvisRb && !_bodyCache.ChestRb.isKinematic)
                _bodyCache.ChestRb.AddForce(diveBoost * 1.15f, ForceMode.VelocityChange);
            HapticsFeedback.PulseImpact(0.35f);
        }
    }

    public static void UnragdollRig(RigManager rig)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        IsModControllingRagdoll = false;
        StumbleController.Cancel(immediate: true);
        EuphoriaController.Reset();
        InjuryController.ClearDownState(_bodyCache);

        PhysicsRig physicsRig = rig.physicsRig;
        if (physicsRig.feet == null || physicsRig.knee == null || physicsRig.m_pelvis == null)
            return;

        Transform feet = physicsRig.feet.transform;
        Transform knee = physicsRig.knee.transform;
        Transform pelvis = physicsRig.m_pelvis.transform;

        physicsRig.TurnOnRig();
        physicsRig.UnRagdollRig();
        physicsRig.KinematicLegs();
        ProceduralStumbleIK.RestoreDrives(physicsRig);

        Vector3 position = pelvis.position;
        Quaternion rotation = pelvis.rotation;
        knee.SetPositionAndRotation(position, rotation);
        feet.SetPositionAndRotation(position, rotation);
    }

    private void OnLevelLoaded(LevelInfo info)
    {
        try
        {
            _footsteps.Clear();
            _pendingHits.Clear();
            _firstHitLogged = false;
            _lastStandUpTapTime = -10f;
            IsModControllingRagdoll = false;
            StumbleController.Cancel(immediate: true);
            EuphoriaController.OnLevelLoaded();
            RigCrouchController.Reset();
            InjuryController.ResetAll(_bodyCache);
            TraumaState.Reset();
            TraumaOverlay.OnLevelLoaded();
            BloodSystem.OnLevelLoaded();

            RigManager rig = Player.RigManager;
            if (rig == null)
                return;

            EnsureBodyCache(rig);

            var footsteps = rig.animationRig?.body?.locomotion?.footsteps;
            if (footsteps != null && footsteps.Length >= 2)
            {
                _footsteps.Add(footsteps[0].stepSfx);
                _footsteps.Add(footsteps[1].stepSfx);
            }

            MelonLogger.Msg("[RPR] Level loaded OK.");
        }
        catch (System.Exception ex)
        {
            MelonLogger.Error($"[RPR] OnLevelLoaded error: {ex}");
        }
    }

    private void OnPlayerResurrected(RigManager rig)
    {
        _pendingHits.Clear();
        _lastStandUpTapTime = -10f;
        IsModControllingRagdoll = false;
        StumbleController.Cancel(immediate: true);
        EuphoriaController.Reset();
        RigCrouchController.ClearImmediate();
        InjuryController.ResetAll(_bodyCache);
        TraumaState.Reset();
    }

    internal static RigBodyCache GetBodyCache(RigManager rig)
    {
        EnsureBodyCache(rig);
        return _bodyCache;
    }

    private static void EnsureBodyCache(RigManager rig)
    {
        if (rig != null && rig.physicsRig != null && _bodyCache.Rig != rig.physicsRig)
        {
            _bodyCache.Refresh(rig.physicsRig);
        }
    }

    private static BaseController GetController()
    {
        return ModConfig.Hand == RagdollHand.LEFT_HAND
            ? Player.LeftController
            : Player.RightController;
    }

    private static bool GetInput(BaseController controller)
    {
        if (controller == null)
            return false;

        switch (ModConfig.Binding)
        {
            default:
            case RagdollBinding.THUMBSTICK_PRESS:
                _lastTimeInput = 0f;
                _ragdollNextButton = false;
                return controller.GetThumbStickDown();

            case RagdollBinding.DOUBLE_TAP_B:
                bool isDown = controller.GetBButtonDown();
                float time = Time.realtimeSinceStartup;

                if (isDown && _ragdollNextButton)
                {
                    if (time - _lastTimeInput <= DoubleTapTimer)
                    {
                        _ragdollNextButton = false;
                        _lastTimeInput = 0f;
                        return true;
                    }
                    _ragdollNextButton = false;
                    _lastTimeInput = 0f;
                }
                else if (isDown)
                {
                    _lastTimeInput = time;
                    _ragdollNextButton = true;
                }
                else if (time - _lastTimeInput > DoubleTapTimer)
                {
                    _ragdollNextButton = false;
                    _lastTimeInput = 0f;
                }
                return false;
        }
    }
}
