using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace RagdollPlayerRealistic;

/// <summary>
/// Single-draw-call dynamic batched blood decal pool for Meta Quest standalone.
/// - Renders ALL blood decals (splatter bursts, glossy pools, directional spray fans, wall drips)
///   inside ONE MeshFilter + MeshRenderer draw call sharing a single 1024px mipmapped atlas!
/// - Smoothly interpolates arterial -> venous -> dried oxidation + scene light-probe tinting directly
///   in vertex colors (zero material switches, zero per-frame allocations).
/// - Automatically falls back to pooled PrimitiveType.Quad clones if dynamic mesh upload throws.
/// </summary>
public sealed class BloodDecalBatch
{
    private struct Slot
    {
        public bool Active;
        public int Version;
        public Vector3 Center;
        public Vector3 Normal;
        public Vector3 Right;
        public Vector3 Up;
        public float HalfW;
        public float HalfH;
        public float MaxScale;
        public float BornTime;
        public float Light;
        public int CellIndex;
        public Color WetColor;
        public float Alpha;
        public bool CanMerge;

        // Legacy fallback fields (only populated if batched mesh upload ever fails)
        public GameObject Go;
        public Transform Tr;
        public MeshRenderer Renderer;
        public int InitialStage;
        public int CurrentStage;
    }

    private const float DryDurationSeconds = 48f;
    private const float UploadInterval = 0.06f; // ~16 Hz max GPU mesh re-upload even under heavy spray
    private const MeshUpdateFlags FastMeshFlags =
        MeshUpdateFlags.DontValidateIndices |
        MeshUpdateFlags.DontResetBoneBounds |
        MeshUpdateFlags.DontNotifyMeshUsers |
        MeshUpdateFlags.DontRecalculateBounds;

    private readonly int _capacity;
    private readonly Slot[] _slots;
    private readonly GameObject _root;

    // Single-draw-call batched mesh state
    private GameObject _batchGo;
    private Mesh _batchMesh;
    private MeshRenderer _batchRenderer;
    private Il2CppStructArray<Vector3> _verts;
    private Il2CppStructArray<Vector3> _normals;
    private Il2CppStructArray<Vector2> _uvs;
    private Il2CppStructArray<Color> _colors;
    private Il2CppStructArray<int> _tris;
    private bool _meshMode = true;
    private bool _meshDirty;
    private float _nextUploadTime;

    // Fallback quad prototype (unused unless _meshMode fails at runtime)
    private GameObject _protoQuad;

    private int _cursor;
    private int _activeCount;
    private int _ageCursor;
    private int _versionCounter;
    private bool _disposed;

    public BloodDecalBatch(Transform parent, int capacity)
    {
        _capacity = capacity > 0 ? capacity : 96;
        _slots = new Slot[_capacity];

        _root = new GameObject("RPR_BloodDecalPool");
        if (parent != null)
            _root.transform.SetParent(parent, false);

        TryInitBatchedMesh();
    }

    private void TryInitBatchedMesh()
    {
        try
        {
            _batchGo = new GameObject("RPR_BloodDecalBatchMesh")
            {
                layer = 2 // Ignore Raycast
            };
            _batchGo.transform.SetParent(_root.transform, false);
            _batchGo.transform.position = Vector3.zero;
            _batchGo.transform.rotation = Quaternion.identity;
            _batchGo.transform.localScale = Vector3.one;

            _batchMesh = new Mesh { name = "RPR_BloodDecalBatch_Mesh" };
            _batchMesh.MarkDynamic();

            _batchGo.AddComponent<MeshFilter>().sharedMesh = _batchMesh;
            _batchRenderer = _batchGo.AddComponent<MeshRenderer>();
            _batchRenderer.sharedMaterial = ProceduralBloodAssets.DecalMaterial;
            _batchRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _batchRenderer.receiveShadows = false;
            _batchRenderer.allowOcclusionWhenDynamic = false;
            _batchRenderer.enabled = false;

            int vCap = _capacity * 4;
            int tCap = _capacity * 6;
            _verts = new Il2CppStructArray<Vector3>(vCap);
            _normals = new Il2CppStructArray<Vector3>(vCap);
            _uvs = new Il2CppStructArray<Vector2>(vCap);
            _colors = new Il2CppStructArray<Color>(vCap);
            _tris = new Il2CppStructArray<int>(tCap);

            _meshMode = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[RPR] Batched decal mesh init failed ({ex.Message}); enabling Quad pool fallback.");
            SwitchToQuadFallback();
        }
    }

    private void SwitchToQuadFallback()
    {
        _meshMode = false;
        if (_batchGo != null)
        {
            Object.Destroy(_batchGo);
            _batchGo = null;
            _batchMesh = null;
            _batchRenderer = null;
        }

        ProceduralBloodAssets.EnsureLegacyQuadFallbackReady();

        if (_protoQuad != null || _root == null)
            return;

        _protoQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        if (_protoQuad != null)
        {
            _protoQuad.name = "RPR_QuadProto";
            _protoQuad.layer = 2;
            _protoQuad.transform.SetParent(_root.transform, false);

            Collider col = _protoQuad.GetComponent<Collider>();
            if (col != null)
            {
                col.enabled = false;
                Object.Destroy(col);
            }

            MeshRenderer mr = _protoQuad.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(0, 0);
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.allowOcclusionWhenDynamic = false;
            }

            _protoQuad.SetActive(false);
        }
    }

    public void RefreshMaterial()
    {
        if (_disposed)
            return;

        if (_meshMode && _batchRenderer != null && ProceduralBloodAssets.DecalMaterial != null)
        {
            _batchRenderer.sharedMaterial = ProceduralBloodAssets.DecalMaterial;
        }
    }

    public void Clear()
    {
        for (int i = 0; i < _capacity; i++)
        {
            _slots[i].Active = false;
            _slots[i].Version++;
            if (_slots[i].Go != null)
                _slots[i].Go.SetActive(false);
        }

        _activeCount = 0;
        _cursor = 0;
        _ageCursor = 0;
        _meshDirty = false;

        if (_batchMesh != null)
            _batchMesh.Clear(true);
        if (_batchRenderer != null)
            _batchRenderer.enabled = false;
    }

    public void Dispose()
    {
        _disposed = true;
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Active = false;
            _slots[i].Go = null;
            _slots[i].Tr = null;
            _slots[i].Renderer = null;
        }

        if (_batchMesh != null)
        {
            Object.Destroy(_batchMesh);
            _batchMesh = null;
        }

        if (_root != null)
        {
            Object.Destroy(_root);
        }
    }

    public bool IsValid(int slotIndex, int version)
    {
        return !_disposed
            && slotIndex >= 0
            && slotIndex < _capacity
            && _slots[slotIndex].Active
            && _slots[slotIndex].Version == version;
    }

    /// <summary>
    /// Expands a nearby floor pool decal or skips tiny overlapping specks, saving Quest fill-rate.
    /// </summary>
    public bool TryMergeNearby(Vector3 targetPos, Vector3 normal, float growAmount, float maxRadius, float now)
    {
        if (_disposed)
            return false;

        const float mergeDistSq = 0.24f * 0.24f;
        for (int i = 0; i < _capacity; i++)
        {
            ref Slot s = ref _slots[i];
            if (!s.Active || !s.CanMerge)
                continue;

            if ((s.Center - targetPos).sqrMagnitude > mergeDistSq)
                continue;

            if (Vector3.Dot(s.Normal, normal) < 0.72f)
                continue;

            float newHalf = Mathf.Min(s.HalfW + growAmount, Mathf.Max(s.MaxScale, maxRadius));
            s.HalfW = newHalf;
            s.HalfH = newHalf;
            s.BornTime = now;
            s.MaxScale = Mathf.Max(s.MaxScale, maxRadius);

            if (_meshMode)
            {
                WriteSlotQuadVertices(i, ref s);
                _meshDirty = true;
            }
            else if (s.Tr != null)
            {
                s.Tr.localScale = new Vector3(newHalf * 2f, newHalf * 2f, 1f);
                if (s.CurrentStage != s.InitialStage && s.Renderer != null)
                {
                    s.CurrentStage = s.InitialStage;
                    s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(s.CellIndex, s.CurrentStage);
                }
            }

            return true;
        }

        return false;
    }

    public int Put(
        Vector3 center,
        Vector3 normal,
        Vector3 right,
        Vector3 up,
        float halfW,
        float halfH,
        float maxScale,
        int cellIndex,
        Color wetColor,
        float alpha,
        bool canMerge,
        float now,
        out int version)
    {
        if (_disposed || _root == null)
        {
            version = 0;
            return -1;
        }

        int idx = _cursor;
        _cursor = (_cursor + 1) % _capacity;

        ref Slot s = ref _slots[idx];
        bool wasActive = s.Active;

        int cIdx = cellIndex & 3;
        Vector3 n = normal.sqrMagnitude > 0.0001f ? normal.normalized : Vector3.up;
        Vector3 u = up.sqrMagnitude > 0.0001f ? up.normalized : Vector3.forward;
        Vector3 r = right.sqrMagnitude > 0.0001f ? right.normalized : Vector3.Cross(n, u).normalized;
        float light = BloodLightSampler.Sample(center, n, ProceduralBloodAssets.DecalIsLit);

        if (!_meshMode)
        {
            if (_protoQuad == null || !EnsureSlotQuad(ref s, idx))
            {
                version = 0;
                return -1;
            }
        }

        if (!wasActive)
            _activeCount++;

        s.Active = true;
        s.Version = ++_versionCounter;
        s.Center = center;
        s.Normal = n;
        s.Right = r;
        s.Up = u;
        s.HalfW = halfW;
        s.HalfH = halfH;
        s.MaxScale = maxScale;
        s.BornTime = now;
        s.Light = light;
        s.CellIndex = cIdx;
        s.WetColor = wetColor;
        s.Alpha = alpha;
        s.CanMerge = canMerge;

        if (_meshMode)
        {
            WriteSlotQuadVertices(idx, ref s);
            _meshDirty = true;
        }
        else
        {
            int initStage = ProceduralBloodAssets.PickInitialAgeStage(wetColor);
            s.InitialStage = initStage;
            s.CurrentStage = initStage;
            s.Tr.SetPositionAndRotation(center, Quaternion.LookRotation(-n, u));
            s.Tr.localScale = new Vector3(halfW * 2f, halfH * 2f, 1f);
            if (s.Renderer != null)
                s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(cIdx, initStage);
            if (!s.Go.activeSelf)
                s.Go.SetActive(true);
        }

        version = s.Version;
        return idx;
    }

    public void UpdateTransform(int slotIndex, int version, Vector3 center, float halfW, float halfH)
    {
        if (!IsValid(slotIndex, version))
            return;

        ref Slot s = ref _slots[slotIndex];
        s.Center = center;
        s.HalfW = halfW;
        s.HalfH = halfH;

        if (_meshMode)
        {
            WriteSlotQuadVertices(slotIndex, ref s);
            _meshDirty = true;
        }
        else if (s.Tr != null)
        {
            s.Tr.position = center;
            s.Tr.localScale = new Vector3(halfW * 2f, halfH * 2f, 1f);
        }
    }

    /// <summary>
    /// Advances smooth vertex-color blood oxidation round-robin across a small slice per frame
    /// and uploads the single batched decal mesh at most ~16 times/sec when dirty.
    /// </summary>
    public void Tick(float now)
    {
        if (_disposed || _activeCount <= 0)
            return;

        const int budget = 5;
        for (int k = 0; k < budget; k++)
        {
            _ageCursor = (_ageCursor + 1) % _capacity;
            ref Slot s = ref _slots[_ageCursor];
            if (!s.Active)
                continue;

            float age01 = Mathf.Clamp01((now - s.BornTime) / DryDurationSeconds);

            if (_meshMode)
            {
                Color c = ComputeVertexColor(ref s, age01);
                int vBase = _ageCursor * 4;
                Color cur = _colors[vBase];
                if (Mathf.Abs(cur.r - c.r) > 0.015f || Mathf.Abs(cur.a - c.a) > 0.02f)
                {
                    _colors[vBase] = c;
                    _colors[vBase + 1] = c;
                    _colors[vBase + 2] = c;
                    _colors[vBase + 3] = c;
                    _meshDirty = true;
                }
            }
            else if (s.Renderer != null)
            {
                int targetStage = ProceduralBloodAssets.EvaluateAgeStage(s.InitialStage, age01);
                if (targetStage != s.CurrentStage)
                {
                    s.CurrentStage = targetStage;
                    s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(s.CellIndex, targetStage);
                }
            }
        }

        if (_meshMode && _meshDirty && now >= _nextUploadTime)
        {
            _nextUploadTime = now + UploadInterval;
            UploadBatchedMesh();
        }
    }

    private void WriteSlotQuadVertices(int slotIndex, ref Slot s)
    {
        int vBase = slotIndex * 4;
        Vector3 dx = s.Right * s.HalfW;
        Vector3 dy = s.Up * s.HalfH;
        Vector3 c = s.Center;

        _verts[vBase] = c - dx - dy;
        _verts[vBase + 1] = c + dx - dy;
        _verts[vBase + 2] = c - dx + dy;
        _verts[vBase + 3] = c + dx + dy;

        _normals[vBase] = s.Normal;
        _normals[vBase + 1] = s.Normal;
        _normals[vBase + 2] = s.Normal;
        _normals[vBase + 3] = s.Normal;

        Rect uv = ProceduralBloodAssets.GetCellUvRect(s.CellIndex);
        _uvs[vBase] = new Vector2(uv.xMin, uv.yMin);
        _uvs[vBase + 1] = new Vector2(uv.xMax, uv.yMin);
        _uvs[vBase + 2] = new Vector2(uv.xMin, uv.yMax);
        _uvs[vBase + 3] = new Vector2(uv.xMax, uv.yMax);

        float age01 = Mathf.Clamp01((Time.time - s.BornTime) / DryDurationSeconds);
        Color col = ComputeVertexColor(ref s, age01);
        _colors[vBase] = col;
        _colors[vBase + 1] = col;
        _colors[vBase + 2] = col;
        _colors[vBase + 3] = col;

        // Front-facing when viewed from +normal: Cross(v1-v0, v2-v0) aligns with Cross(Right, Up) = +Normal
        // Ensure double-sided safety via Cull Off on shader too
        int tBase = slotIndex * 6;
        _tris[tBase] = vBase;
        _tris[tBase + 1] = vBase + 2;
        _tris[tBase + 2] = vBase + 3;
        _tris[tBase + 3] = vBase;
        _tris[tBase + 4] = vBase + 3;
        _tris[tBase + 5] = vBase + 1;
    }

    private static Color ComputeVertexColor(ref Slot s, float age01)
    {
        Color c = ProceduralBloodAssets.EvaluateAgedColor(s.WetColor, age01);
        float light = s.Light > 0f ? s.Light : 1f;
        return new Color(c.r * light, c.g * light, c.b * light, Mathf.Clamp01(c.a * s.Alpha));
    }

    private void UploadBatchedMesh()
    {
        _meshDirty = false;
        if (_batchMesh == null || _batchRenderer == null)
            return;

        int usedSlots = _activeCount < _capacity ? _activeCount : _capacity;
        if (usedSlots <= 0)
        {
            _batchMesh.Clear(true);
            _batchRenderer.enabled = false;
            return;
        }

        try
        {
            int vertCount = usedSlots * 4;
            int idxCount = usedSlots * 6;

            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            for (int i = 0; i < vertCount; i++)
            {
                Vector3 p = _verts[i];
                if (p.x < min.x) min.x = p.x;
                if (p.y < min.y) min.y = p.y;
                if (p.z < min.z) min.z = p.z;
                if (p.x > max.x) max.x = p.x;
                if (p.y > max.y) max.y = p.y;
                if (p.z > max.z) max.z = p.z;
            }

            _batchMesh.Clear(true);
            _batchMesh.SetVertices(_verts, 0, vertCount, FastMeshFlags);
            _batchMesh.SetNormals(_normals, 0, vertCount, FastMeshFlags);
            _batchMesh.SetUVs(0, _uvs, 0, vertCount, FastMeshFlags);
            _batchMesh.SetColors(_colors, 0, vertCount, FastMeshFlags);
            _batchMesh.SetTriangles(_tris, 0, idxCount, 0, false, 0);

            Vector3 pad = new Vector3(0.08f, 0.08f, 0.08f);
            Bounds b = default;
            b.SetMinMax(min - pad, max + pad);
            _batchMesh.bounds = b;
            _batchRenderer.enabled = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[RPR] Batched mesh upload fallback triggered: {ex.Message}");
            SwitchToQuadFallback();
            // Re-stamp currently active slots into quad fallback
            for (int i = 0; i < _capacity; i++)
            {
                if (!_slots[i].Active) continue;
                ref Slot s = ref _slots[i];
                if (EnsureSlotQuad(ref s, i))
                {
                    s.InitialStage = ProceduralBloodAssets.PickInitialAgeStage(s.WetColor);
                    s.CurrentStage = s.InitialStage;
                    s.Tr.SetPositionAndRotation(s.Center, Quaternion.LookRotation(-s.Normal, s.Up));
                    s.Tr.localScale = new Vector3(s.HalfW * 2f, s.HalfH * 2f, 1f);
                    s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(s.CellIndex, s.CurrentStage);
                    s.Go.SetActive(true);
                }
            }
        }
    }

    private bool EnsureSlotQuad(ref Slot s, int index)
    {
        if (s.Go != null && s.Tr != null && s.Renderer != null)
            return true;

        try
        {
            GameObject go = Object.Instantiate(_protoQuad, _root.transform, false);
            if (go == null)
                return false;

            go.name = $"RPR_Decal_{index}";
            go.layer = 2;

            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                col.enabled = false;
                Object.Destroy(col);
            }

            s.Go = go;
            s.Tr = go.transform;
            s.Renderer = go.GetComponent<MeshRenderer>();
            return s.Renderer != null;
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] EnsureSlotQuad failed: {ex.Message}");
            return false;
        }
    }
}
