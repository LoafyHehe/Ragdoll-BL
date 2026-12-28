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
    public const string Version = "2.1.0";
    private const float DoubleTapTimer = 0.32f;

    private static float _lastTimeInput;
    private static bool _ragdollNextButton;
    private static readonly List<FootstepSFX> _footsteps = new(2);
    private static readonly RigBodyCache _bodyCache = new();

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

        // Tick pooled dripping blood wounds (max 2 raycasts/frame, zero allocations)
        BloodSystem.Update(Time.deltaTime);

        RigManager rig = Player.RigManager;
        if (!rig || rig.activeSeat || (UIRig.Instance != null && UIRig.Instance.popUpMenu.m_IsCursorShown))
            return;

        EnsureBodyCache(rig);

        if (GetInput(GetController()))
        {
            PhysicsRig physRig = rig.physicsRig;
            bool isDown = physRig.torso.shutdown || !physRig.ballLocoEnabled || InjuryController.IsHeadshotDown;

            if (StumbleController.IsStumbling || isDown)
            {
                UnragdollRig(rig);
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
            return;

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

        return physicsRig.torso.shutdown || !physicsRig.ballLocoEnabled || InjuryController.IsHeadshotDown;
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

    public static void HandlePlayerHit(RigManager rig, HitZone zone, Vector3 hitPoint, Vector3 shotDir, float damage)
    {
        EnsureBodyCache(rig);
        InjuryController.RegisterHit(rig, _bodyCache, zone, hitPoint, shotDir, damage);
    }

    public static void HealPlayerInjuries()
    {
        StumbleController.Cancel();
        InjuryController.ResetAll(_bodyCache);
    }

    public static void TriggerRagdoll(RigManager rig)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        EnsureBodyCache(rig);

        if (ModConfig.RealisticStumble && !InjuryController.IsHeadshotDown)
        {
            // Phase 1: 2-second backward stumble with procedural walking legs & full movement steering
            StumbleController.BeginNormalStumble(rig, ModConfig.StumbleDuration);
            return;
        }

        // Instant ragdoll fallback if stumble toggle is off
        PhysicsRig physicsRig = rig.physicsRig;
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
    }

    public static void UnragdollRig(RigManager rig)
    {
        if (rig == null || rig.physicsRig == null)
            return;

        StumbleController.Cancel();
        InjuryController.ClearDownState(_bodyCache);

        PhysicsRig physicsRig = rig.physicsRig;
        Transform feet = physicsRig.feet.transform;
        Transform knee = physicsRig.knee.transform;
        Transform pelvis = physicsRig.m_pelvis.transform;

        physicsRig.TurnOnRig();
        physicsRig.UnRagdollRig();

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
            StumbleController.Cancel();
            RigCrouchController.Reset();
            InjuryController.ResetAll(_bodyCache);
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
        StumbleController.Cancel();
        RigCrouchController.ClearImmediate();
        InjuryController.ResetAll(_bodyCache);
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
