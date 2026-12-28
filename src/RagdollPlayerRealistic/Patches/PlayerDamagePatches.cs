using System;
using BoneLib;
using HarmonyLib;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.Data;
using UnityEngine;

namespace RagdollPlayerRealistic;

[HarmonyPatch(typeof(PlayerDamageReceiver))]
public static class PlayerDamagePatches
{
    [HarmonyPostfix]
    [HarmonyPatch(nameof(PlayerDamageReceiver.ReceiveAttack))]
    public static void ReceiveAttack(PlayerDamageReceiver __instance, ref Attack attack)
    {
        if (!ModConfig.IsEnabled || __instance == null || __instance.health == null)
            return;

        RigManager rm = __instance.health._rigManager;
        if (rm == null || rm != Player.RigManager || rm.physicsRig == null)
            return;

        float damage = attack.damage;
        if (damage <= 0.05f)
            return;

        AttackType attackType = attack.attackType;
        string typeName = attackType.ToString();
        bool isPiercing = attackType == AttackType.Piercing
            || typeName.IndexOf("Ballistic", StringComparison.OrdinalIgnoreCase) >= 0
            || typeName.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0;

        // Ignore tiny environmental bumps so normal walking never triggers gunshots/blood
        if (!isPiercing && damage < 2.0f)
            return;

        Vector3 hitPoint = attack.origin;
        if (attack.collider != null)
        {
            hitPoint = attack.collider.ClosestPoint(attack.origin);
        }
        else if (hitPoint.sqrMagnitude < 0.0001f)
        {
            hitPoint = __instance.transform.position;
        }

        Vector3 shotDir = attack.direction;
        if (shotDir.sqrMagnitude < 0.0001f && attack.normal.sqrMagnitude > 0.0001f)
        {
            shotDir = -attack.normal;
        }

        Vector3 hitNormal = attack.normal.sqrMagnitude > 0.0001f ? attack.normal : -shotDir;

        HitZone zone = HitZoneClassifier.Classify(__instance.bodyPart, rm.physicsRig, hitPoint);
        Transform anchor = HitZoneClassifier.GetAnchorTransform(rm.physicsRig, zone);

        // 1. Optimized procedural blood (1-draw-call atlas, arterial pulses, wall drip runs, exit wounds)
        BloodSystem.RegisterGunshotBlood(
            rm,
            anchor,
            zone,
            hitPoint,
            hitNormal,
            shotDir,
            attack.collider,
            damage,
            typeName,
            allowExitWound: isPiercing);

        // 2. Locational gunshot physics (limp, both-legs stumble, 5s chest clutch, headshot collapse/curl/stiffen)
        RagdollPlayerMod.HandlePlayerHit(rm, zone, hitPoint, shotDir, damage);
    }
}
