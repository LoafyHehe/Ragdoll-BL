using System;
using BoneLib;
using HarmonyLib;
using Il2CppSLZ.Marrow;
using MelonLoader;

namespace RagdollPlayerRealistic;

/// <summary>
/// Hooks BONELAB's PhysicsRig.OnFixedUpdate and ArtRig.ArtOutputLateUpdate directly so
/// our procedural Euphoria active-ragdoll IK runs inside the exact native simulation and
/// post-render art pipeline without ever being overwritten by AnimationRig or ArtRig.
/// </summary>
public static class EuphoriaRigPatches
{
    private static bool _loggedFixedErr;
    private static bool _loggedArtErr;

    [HarmonyPatch(typeof(PhysicsRig), nameof(PhysicsRig.OnFixedUpdate))]
    public static class PhysicsRigFixedPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PhysicsRig __instance, float deltaTime)
        {
            try
            {
                if (!ModConfig.IsEnabled || __instance == null)
                    return;

                RigManager rm = Player.RigManager;
                if (rm == null || __instance != rm.physicsRig || rm.activeSeat)
                    return;

                EuphoriaController.OnPhysicsFixedUpdate(rm, __instance, RagdollPlayerMod.GetBodyCache(rm), deltaTime);
            }
            catch (Exception ex)
            {
                if (!_loggedFixedErr)
                {
                    _loggedFixedErr = true;
                    MelonLogger.Error($"[RPR] Euphoria PhysicsRig Postfix error: {ex}");
                }
            }
        }
    }

    [HarmonyPatch(typeof(ArtRig), nameof(ArtRig.ArtOutputLateUpdate))]
    public static class ArtRigLatePatch
    {
        [HarmonyPostfix]
        public static void Postfix(ArtRig __instance, PhysicsRig inRig)
        {
            try
            {
                if (!ModConfig.IsEnabled || __instance == null || inRig == null)
                    return;

                RigManager rm = Player.RigManager;
                if (rm == null || inRig != rm.physicsRig || rm.activeSeat)
                    return;

                EuphoriaController.OnArtOutputLateUpdate(rm, __instance, inRig);
            }
            catch (Exception ex)
            {
                if (!_loggedArtErr)
                {
                    _loggedArtErr = true;
                    MelonLogger.Error($"[RPR] Euphoria ArtRig Postfix error: {ex}");
                }
            }
        }
    }
}
