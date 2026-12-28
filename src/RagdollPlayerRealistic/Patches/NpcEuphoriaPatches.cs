using System;
using HarmonyLib;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.PuppetMasta;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Harmony hooks connecting BONELAB Patch 6 NPC PuppetMasters, SubBehaviourHealth damage,
/// and MuscleCollisionBroadcaster physical impacts to NpcEuphoriaController + BloodSystem.
/// </summary>
public static class NpcEuphoriaPatches
{
    private static bool _loggedError;

    [HarmonyPatch(typeof(PuppetMaster), nameof(PuppetMaster.FixedUpdate))]
    public static class PuppetFixedUpdatePatch
    {
        [HarmonyPostfix]
        public static void Postfix(PuppetMaster __instance)
        {
            try
            {
                if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || __instance == null)
                    return;

                NpcEuphoriaController.OnPuppetFixedUpdate(__instance);
            }
            catch (Exception ex)
            {
                LogOnce("PuppetFixedUpdate", ex);
            }
        }
    }

    [HarmonyPatch(typeof(SubBehaviourHealth), nameof(SubBehaviourHealth.TakeDamage))]
    public static class SubBehaviourTakeDamagePatch
    {
        [HarmonyPrefix]
        public static void Prefix(SubBehaviourHealth __instance, out float __state)
        {
            __state = float.NaN;
            try
            {
                if (__instance != null && NpcEuphoriaController.TryGetHealthScore(__instance, out float score))
                    __state = score;
            }
            catch (Exception ex)
            {
                LogOnce("TakeDamage.Prefix", ex);
            }
        }

        [HarmonyPostfix]
        public static void Postfix(SubBehaviourHealth __instance, int __0, Attack __1, float __state)
        {
            try
            {
                if (float.IsNaN(__state) || __instance == null)
                    return;

                float after = __instance.cur_hp + 0.5f * (__instance.cur_arm_lf + __instance.cur_arm_rt + __instance.cur_leg_lf + __instance.cur_leg_rt);
                float delta = float.IsFinite(__state - after) ? Mathf.Clamp(__state - after, 0f, 3.0f) : 0.4f;
                NpcEuphoriaController.OnNpcDamaged(__instance, __0, __1, delta);
            }
            catch (Exception ex)
            {
                LogOnce("TakeDamage.Postfix", ex);
            }
        }
    }

    [HarmonyPatch(typeof(MuscleCollisionBroadcaster), nameof(MuscleCollisionBroadcaster.OnCollisionEnter))]
    public static class MuscleCollisionPatch
    {
        [HarmonyPostfix]
        public static void Postfix(MuscleCollisionBroadcaster __instance, Collision __0)
        {
            try
            {
                if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || __instance == null || __0 == null)
                    return;

                Vector3 relVel = __0.relativeVelocity;
                float speed = relVel.magnitude;
                if (speed < 2.2f || !float.IsFinite(speed))
                    return;

                PuppetMaster pm = __instance.puppetMaster;
                if (pm != null)
                    NpcEuphoriaController.OnNpcCollision(pm, __instance.muscleIndex, relVel, speed);
            }
            catch (Exception ex)
            {
                LogOnce("MuscleCollision", ex);
            }
        }
    }

    private static void LogOnce(string tag, Exception ex)
    {
        if (_loggedError)
            return;
        _loggedError = true;
        MelonLogger.Warning($"[RPR] NpcEuphoriaPatches.{tag} warning: {ex.Message}");
    }
}
