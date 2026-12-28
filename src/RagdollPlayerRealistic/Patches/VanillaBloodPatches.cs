using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.Pool;
using Il2CppSLZ.Marrow.PuppetMasta;
using Il2CppSLZ.VFX;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Optional suppression of BONELAB's stock pooled particle/splat blood effects near body hits
/// so our procedural high-detail blood system stands out cleanly without muddy overlap.
/// Controlled via ModConfig.HideVanillaBlood (zero cost when disabled).
/// </summary>
public static class VanillaBloodPatches
{
    private struct HitMark
    {
        public Vector3 Pos;
        public float Time;
    }

    private static readonly HitMark[] _recentHits = new HitMark[32];
    private static int _cursor;
    private static readonly Dictionary<IntPtr, bool> _isBodyCache = new(128);
    private static readonly HashSet<IntPtr> _hiddenPoolees = new();
    private static readonly Dictionary<IntPtr, IntPtr> _spawnerPoolee = new();
    private static bool _loggedError;

    public static bool Active => ModConfig.IsEnabled && ModConfig.BloodEnabled && ModConfig.HideVanillaBlood;

    public static void ClearAll()
    {
        Array.Clear(_recentHits, 0, _recentHits.Length);
        _cursor = 0;
        _isBodyCache.Clear();
        _hiddenPoolees.Clear();
        _spawnerPoolee.Clear();
    }

    public static void RecordHit(Vector3 worldPos)
    {
        if (!float.IsFinite(worldPos.x))
            return;

        _recentHits[_cursor] = new HitMark { Pos = worldPos, Time = Time.time };
        _cursor = (_cursor + 1) % _recentHits.Length;
    }

    private static bool NearRecentHit(Vector3 pos, float windowSec, float radius)
    {
        float now = Time.time;
        float rSq = radius * radius;
        for (int i = 0; i < _recentHits.Length; i++)
        {
            if (_recentHits[i].Time <= 0f || (now - _recentHits[i].Time) > windowSec)
                continue;
            if ((_recentHits[i].Pos - pos).sqrMagnitude < rSq)
                return true;
        }
        return false;
    }

    private static bool IsBodyCollider(Collider col)
    {
        if (col == null)
            return false;

        IntPtr ptr = ((Il2CppObjectBase)col).Pointer;
        if (_isBodyCache.TryGetValue(ptr, out bool cached))
            return cached;

        bool result = col.GetComponentInParent<PuppetMaster>() != null || col.GetComponentInParent<RigManager>() != null;
        if (_isBodyCache.Count > 2048)
            _isBodyCache.Clear();
        _isBodyCache[ptr] = result;
        return result;
    }

    private static bool LooksLikeVanillaBlood(Poolee p)
    {
        if (p.GetComponentInChildren<ParticleImpactSpawn>(true) != null)
            return true;

        string name = (p.gameObject.name ?? string.Empty).ToLowerInvariant();
        if (name.Contains("blood") || name.Contains("gore") || name.Contains("splat") || name.Contains("flesh"))
            return true;

        return name.Contains("impact")
            && p.GetComponentInChildren<ParticleSystem>(true) != null
            && p.GetComponentInChildren<Rigidbody>(true) == null;
    }

    [HarmonyPatch(typeof(ImpactProperties), nameof(ImpactProperties.ReceiveAttack))]
    public static class ImpactReceivePatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref Attack attack)
        {
            try
            {
                if (!Active || attack.collider == null)
                    return;

                if (IsBodyCollider(attack.collider))
                    RecordHit(attack.origin);
            }
            catch (Exception ex)
            {
                LogOnce(ex);
            }
        }
    }

    [HarmonyPatch(typeof(Poolee), nameof(Poolee.OnSpawn))]
    public static class PooleeSpawnPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Poolee __instance)
        {
            try
            {
                if (__instance == null)
                    return;

                IntPtr ptr = ((Il2CppObjectBase)__instance).Pointer;
                bool wasHidden = _hiddenPoolees.Contains(ptr);
                bool shouldHide = Active && NearRecentHit(__instance.transform.position, 0.55f, 0.80f) && LooksLikeVanillaBlood(__instance);
                if (shouldHide == wasHidden)
                    return;

                var renderers = __instance.GetComponentsInChildren<ParticleSystemRenderer>(true);
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null)
                            renderers[i].enabled = !shouldHide;
                    }
                }

                if (shouldHide)
                    _hiddenPoolees.Add(ptr);
                else
                    _hiddenPoolees.Remove(ptr);
            }
            catch (Exception ex)
            {
                LogOnce(ex);
            }
        }
    }

    [HarmonyPatch(typeof(ParticleImpactSpawn), nameof(ParticleImpactSpawn.OnParticleCollision))]
    public static class ParticleSplatterPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(ParticleImpactSpawn __instance)
        {
            try
            {
                if (!Active || __instance == null)
                    return true;

                IntPtr ptr = ((Il2CppObjectBase)__instance).Pointer;
                if (!_spawnerPoolee.TryGetValue(ptr, out IntPtr pooleePtr))
                {
                    Poolee p = __instance.GetComponentInParent<Poolee>();
                    pooleePtr = p != null ? ((Il2CppObjectBase)p).Pointer : IntPtr.Zero;
                    if (_spawnerPoolee.Count > 1024)
                        _spawnerPoolee.Clear();
                    _spawnerPoolee[ptr] = pooleePtr;
                }

                if (pooleePtr != IntPtr.Zero)
                    return !_hiddenPoolees.Contains(pooleePtr);

                return !NearRecentHit(__instance.transform.position, 3.5f, 0.80f);
            }
            catch (Exception ex)
            {
                LogOnce(ex);
                return true;
            }
        }
    }

    private static void LogOnce(Exception ex)
    {
        if (_loggedError)
            return;
        _loggedError = true;
        MelonLogger.Warning($"[RPR] VanillaBlood suppression note: {ex.Message}");
    }
}
