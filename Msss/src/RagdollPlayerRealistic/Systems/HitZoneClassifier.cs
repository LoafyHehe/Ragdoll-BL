using System;
using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Safely classifies which anatomical zone of the player was hit using both
/// BodyPart enum names (resilient to minor Marrow enum changes) and world-space fallback.
/// </summary>
public static class HitZoneClassifier
{
    public static HitZone Classify(PlayerDamageReceiver.BodyPart part, PhysicsRig physRig, Vector3 hitPoint)
    {
        string name = Enum.GetName(typeof(PlayerDamageReceiver.BodyPart), part);
        if (!string.IsNullOrEmpty(name))
        {
            string lower = name.ToLowerInvariant();
            bool isLeft = lower.Contains("left") || lower.Contains("lf");
            bool isRight = lower.Contains("right") || lower.Contains("rt");

            if (lower.Contains("head") || lower.Contains("neck") || lower.Contains("skull") || lower.Contains("face"))
                return HitZone.Head;

            if (lower.Contains("leg") || lower.Contains("foot") || lower.Contains("feet") ||
                lower.Contains("knee") || lower.Contains("calf") || lower.Contains("shin") ||
                lower.Contains("thigh") || lower.Contains("ankle"))
            {
                if (isLeft) return HitZone.LeftLeg;
                if (isRight) return HitZone.RightLeg;
                return PickSideByPosition(physRig, hitPoint, HitZone.LeftLeg, HitZone.RightLeg);
            }

            if (lower.Contains("arm") || lower.Contains("hand") || lower.Contains("wrist") ||
                lower.Contains("elbow") || lower.Contains("shoulder") || lower.Contains("forearm"))
            {
                if (isLeft) return HitZone.LeftArm;
                if (isRight) return HitZone.RightArm;
                return PickSideByPosition(physRig, hitPoint, HitZone.LeftArm, HitZone.RightArm);
            }

            if (lower.Contains("chest") || lower.Contains("torso") || lower.Contains("spine") ||
                lower.Contains("rib") || lower.Contains("heart") || lower.Contains("upper"))
                return HitZone.Chest;

            if (lower.Contains("pelvis") || lower.Contains("hip") || lower.Contains("groin") ||
                lower.Contains("lower") || lower.Contains("abdomen") || lower.Contains("belly"))
                return HitZone.Pelvis;
        }

        return ClassifyByWorldPosition(physRig, hitPoint);
    }

    public static Transform GetAnchorTransform(PhysicsRig physRig, HitZone zone)
    {
        if (physRig == null)
            return null;

        return zone switch
        {
            HitZone.Head => physRig.m_head != null ? physRig.m_head.transform : physRig.m_pelvis?.transform,
            HitZone.LeftArm => physRig.leftHand != null ? physRig.leftHand.transform : physRig.m_pelvis?.transform,
            HitZone.RightArm => physRig.rightHand != null ? physRig.rightHand.transform : physRig.m_pelvis?.transform,
            HitZone.LeftLeg => physRig.legLf != null ? physRig.legLf.transform : physRig.feet?.transform,
            HitZone.RightLeg => physRig.legRt != null ? physRig.legRt.transform : physRig.feet?.transform,
            _ => physRig.m_pelvis != null ? physRig.m_pelvis.transform : physRig.transform
        };
    }

    private static HitZone ClassifyByWorldPosition(PhysicsRig physRig, Vector3 hitPoint)
    {
        if (physRig == null || physRig.m_head == null || physRig.m_pelvis == null)
            return HitZone.Chest;

        float headY = physRig.m_head.transform.position.y;
        float pelvisY = physRig.m_pelvis.transform.position.y;

        if (hitPoint.y >= headY - 0.14f)
            return HitZone.Head;

        if (hitPoint.y <= pelvisY - 0.05f)
            return PickSideByPosition(physRig, hitPoint, HitZone.LeftLeg, HitZone.RightLeg);

        return HitZone.Chest;
    }

    private static HitZone PickSideByPosition(PhysicsRig physRig, Vector3 hitPoint, HitZone leftZone, HitZone rightZone)
    {
        if (physRig == null || physRig.m_pelvis == null)
            return leftZone;

        Transform pelvis = physRig.m_pelvis.transform;
        float side = Vector3.Dot(hitPoint - pelvis.position, pelvis.right);
        return side < 0f ? leftZone : rightZone;
    }
}
