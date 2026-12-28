using System;
using BoneLib;
using HarmonyLib;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.Data;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

[HarmonyPatch(typeof(PlayerDamageReceiver))]
public static class PlayerDamagePatches
{
    private static bool _errorLogged;

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PlayerDamageReceiver.ReceiveAttack))]
    public static void ReceiveAttack(PlayerDamageReceiver __instance, ref Attack attack)
    {
        try
        {
            if (!ModConfig.IsEnabled || __instance == null || __instance.health == null)
                return;

            RigManager rm = __instance.health._rigManager;
            if (rm == null || rm != Player.RigManager || rm.physicsRig == null)
                return;

            float damage = attack.damage;
            if (!float.IsFinite(damage) || damage <= 0.05f)
                return;

            AttackType attackType = attack.attackType;
            string typeName = attackType.ToString();
            bool isPiercing = attackType == AttackType.Piercing
                || typeName.IndexOf("Ballistic", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0;

            // Ignore tiny environmental bumps so normal walking never triggers gunshots/blood
            if (!isPiercing && attackType != AttackType.Fire && damage < 2.0f)
                return;

            Vector3 origin = attack.origin;
            Vector3 hitPoint = IsFinite(origin) ? origin : __instance.transform.position;

            Collider col = attack.collider;
            if (col != null && IsFinite(origin) && CanQueryClosestPoint(col))
            {
                Vector3 closest = col.ClosestPoint(origin);
                if (IsFinite(closest))
                    hitPoint = closest;
            }
            else if (hitPoint.sqrMagnitude < 0.0001f)
            {
                hitPoint = __instance.transform.position;
            }

            Vector3 shotDir = IsFinite(attack.direction) ? attack.direction : Vector3.zero;
            Vector3 hitNormalRaw = IsFinite(attack.normal) ? attack.normal : Vector3.zero;
            if (shotDir.sqrMagnitude < 0.0001f && hitNormalRaw.sqrMagnitude > 0.0001f)
            {
                shotDir = -hitNormalRaw;
            }

            Vector3 hitNormal = hitNormalRaw.sqrMagnitude > 0.0001f ? hitNormalRaw : -shotDir;
            if (!IsFinite(hitPoint))
                return;

            HitZone zone = HitZoneClassifier.Classify(__instance.bodyPart, rm.physicsRig, hitPoint);
            Transform anchor = HitZoneClassifier.GetAnchorTransform(rm.physicsRig, zone);

            // Queue for safe main-thread processing in OnUpdate/OnFixedUpdate
            // (avoids creating GameObjects/ParticleSystems/Meshes or calling KinematicLegs inside combat callback)
            RagdollPlayerMod.QueuePlayerHit(
                rm,
                anchor,
                zone,
                hitPoint,
                hitNormal,
                shotDir,
                col,
                damage,
                typeName,
                allowExitWound: isPiercing);
        }
        catch (Exception ex)
        {
            if (!_errorLogged)
            {
                _errorLogged = true;
                MelonLogger.Error($"[RPR] ReceiveAttack error: {ex}");
            }
        }
    }

    private static bool CanQueryClosestPoint(Collider col)
    {
        var mc = col.TryCast<MeshCollider>();
        return mc == null || mc.convex;
    }

    private static bool IsFinite(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }
}
