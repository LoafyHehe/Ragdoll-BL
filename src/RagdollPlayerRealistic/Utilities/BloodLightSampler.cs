using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace RagdollPlayerRealistic;

/// <summary>
/// Fast cached SphericalHarmonicsL2 light-probe sampler for Meta Quest standalone.
/// Darkens unlit blood decals and droplets accurately in dim interiors without dynamic lights
/// and allocates zero managed/IL2CPP buffers per sample after warm-up.
/// </summary>
public static class BloodLightSampler
{
    private struct CacheEntry
    {
        public long Key;
        public float Value;
        public float Time;
    }

    private const int CacheSlots = 64;
    private const float CacheTtlSeconds = 1.0f;
    private const float MinLuminance = 0.24f;

    private static readonly CacheEntry[] _cache = new CacheEntry[CacheSlots];
    private static Il2CppStructArray<Vector3> _dirs;
    private static Il2CppStructArray<Color> _results;
    private static bool _probeApiDisabled;

    public static void Clear()
    {
        Array.Clear(_cache, 0, _cache.Length);
    }

    public static float Sample(Vector3 worldPos, Vector3 normal, bool materialIsLit)
    {
        if (materialIsLit || _probeApiDisabled)
            return 1f;

        if (!float.IsFinite(worldPos.x) || !float.IsFinite(worldPos.y) || !float.IsFinite(worldPos.z))
            return 1f;

        long key = ComputeKey(worldPos, normal);
        int slot = (int)(((ulong)key * 11400714819323198485UL) >> 58) & (CacheSlots - 1);
        float now = Time.time;

        ref CacheEntry entry = ref _cache[slot];
        if (entry.Key == key && (now - entry.Time) < CacheTtlSeconds && entry.Value > 0f)
            return entry.Value;

        float val = SampleImmediate(worldPos, normal);
        entry.Key = key;
        entry.Value = val;
        entry.Time = now;
        return val;
    }

    private static long ComputeKey(Vector3 p, Vector3 n)
    {
        long qx = Mathf.FloorToInt(p.x * 2f) & 0xFFFF;
        long qy = Mathf.FloorToInt(p.y * 2f) & 0xFFFF;
        long qz = Mathf.FloorToInt(p.z * 2f) & 0xFFFF;

        float ax = Mathf.Abs(n.x);
        float ay = Mathf.Abs(n.y);
        float az = Mathf.Abs(n.z);

        long face;
        if (ay >= ax && ay >= az)
            face = n.y >= 0f ? 1L : 2L;
        else if (ax >= az)
            face = n.x >= 0f ? 3L : 4L;
        else
            face = n.z >= 0f ? 5L : 6L;

        return (qx << 40) | (qy << 24) | (qz << 8) | face;
    }

    private static float SampleImmediate(Vector3 pos, Vector3 normal)
    {
        try
        {
            if (_dirs == null)
                _dirs = new Il2CppStructArray<Vector3>(1);
            if (_results == null)
                _results = new Il2CppStructArray<Color>(1);

            SphericalHarmonicsL2 sh = default;
            LightProbes.GetInterpolatedProbe(pos, null, ref sh);

            // Empty / unbaked probe returns near-zero SH DC coefficients -> keep full brightness
            float dc = Mathf.Abs(sh[0, 0]) + Mathf.Abs(sh[1, 0]) + Mathf.Abs(sh[2, 0]);
            if (dc < 1e-5f)
                return 1f;

            Vector3 dir = normal.sqrMagnitude > 0.01f ? normal.normalized : Vector3.up;
            _dirs[0] = dir;
            sh.Evaluate(_dirs, _results);

            Color col = _results[0];
            float lum = (col.r * 0.30f + col.g * 0.59f + col.b * 0.11f) * 1.42f;
            return Mathf.Clamp(lum, MinLuminance, 1f);
        }
        catch
        {
            _probeApiDisabled = true;
            return 1f;
        }
    }
}
