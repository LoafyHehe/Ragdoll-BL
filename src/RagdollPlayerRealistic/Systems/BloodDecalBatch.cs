using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace RagdollPlayerRealistic;

/// <summary>
/// Single-draw-call dynamic decal batcher inspired by Blood Redux.
/// Renders ALL floor puddles, wall splatters, directional smears, and vertical drip runs
/// in ONE GameObject, ONE Mesh, and ONE Material with zero per-frame allocations.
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
        public float Alpha;
        public Color WetColor;
        public bool CanMerge;
    }

    private const float DryDurationSeconds = 48f;
    private static readonly Vector3 HiddenVertex = new Vector3(0f, -10000f, 0f);

    private readonly int _capacity;
    private readonly Slot[] _slots;
    private readonly Il2CppStructArray<Vector3> _verts;
    private readonly Il2CppStructArray<Vector2> _uvs;
    private readonly Il2CppStructArray<Color32> _cols;
    private readonly Il2CppStructArray<int> _tris;

    private GameObject _go;
    private Mesh _mesh;
    private MeshRenderer _renderer;

    private int _cursor;
    private int _activeCount;
    private int _ageCursor;
    private int _versionCounter;
    private bool _vertsDirty;
    private bool _uvsDirty;
    private bool _colsDirty;
    private float _nextVertFlush;
    private float _nextColFlush;

    public BloodDecalBatch(Transform parent, int capacity)
    {
        _capacity = capacity;
        _slots = new Slot[capacity];
        _verts = new Il2CppStructArray<Vector3>(capacity * 4);
        _uvs = new Il2CppStructArray<Vector2>(capacity * 4);
        _cols = new Il2CppStructArray<Color32>(capacity * 4);
        _tris = new Il2CppStructArray<int>(capacity * 6);

        var clearCol = new Color32(0, 0, 0, 0);
        for (int i = 0; i < capacity; i++)
        {
            int v = i * 4;
            int t = i * 6;
            _verts[v] = HiddenVertex;
            _verts[v + 1] = HiddenVertex;
            _verts[v + 2] = HiddenVertex;
            _verts[v + 3] = HiddenVertex;
            _cols[v] = clearCol;
            _cols[v + 1] = clearCol;
            _cols[v + 2] = clearCol;
            _cols[v + 3] = clearCol;

            _tris[t] = v;
            _tris[t + 1] = v + 2;
            _tris[t + 2] = v + 1;
            _tris[t + 3] = v + 1;
            _tris[t + 4] = v + 2;
            _tris[t + 5] = v + 3;
        }

        _mesh = new Mesh { name = "RPR_BloodDecalBatch_Mesh" };
        _mesh.MarkDynamic();
        _mesh.vertices = _verts;
        _mesh.uv = _uvs;
        _mesh.colors32 = _cols;
        _mesh.triangles = _tris;
        _mesh.bounds = new Bounds(Vector3.zero, new Vector3(1000f, 1000f, 1000f));

        _go = new GameObject("RPR_BloodDecalBatch");
        if (parent != null)
            _go.transform.SetParent(parent, false);

        var mf = _go.AddComponent<MeshFilter>();
        mf.sharedMesh = _mesh;

        _renderer = _go.AddComponent<MeshRenderer>();
        _renderer.sharedMaterial = ProceduralBloodAssets.DecalMaterial;
        _renderer.shadowCastingMode = ShadowCastingMode.Off;
        _renderer.receiveShadows = false;
        _renderer.allowOcclusionWhenDynamic = false;
        _renderer.enabled = false;
    }

    public void Clear()
    {
        var clearCol = new Color32(0, 0, 0, 0);
        for (int i = 0; i < _capacity; i++)
        {
            _slots[i].Active = false;
            _slots[i].Version++;
            int v = i * 4;
            _verts[v] = HiddenVertex;
            _verts[v + 1] = HiddenVertex;
            _verts[v + 2] = HiddenVertex;
            _verts[v + 3] = HiddenVertex;
            _cols[v] = clearCol;
            _cols[v + 1] = clearCol;
            _cols[v + 2] = clearCol;
            _cols[v + 3] = clearCol;
        }

        _activeCount = 0;
        _cursor = 0;
        _ageCursor = 0;
        _vertsDirty = true;
        _colsDirty = true;
        FlushNow();
    }

    public void Dispose()
    {
        if (_go != null) { Object.Destroy(_go); _go = null; }
        if (_mesh != null) { Object.Destroy(_mesh); _mesh = null; }
        _renderer = null;
    }

    public bool IsValid(int slotIndex, int version)
    {
        return slotIndex >= 0 && slotIndex < _capacity && _slots[slotIndex].Active && _slots[slotIndex].Version == version;
    }

    /// <summary>
    /// Tries to expand a nearby pool decal instead of spending a new quad, saving fill-rate on Quest.
    /// </summary>
    public bool TryMergeNearby(Vector3 targetPos, Vector3 normal, float growAmount, float maxRadius, float now)
    {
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
            s.MaxScale = Mathf.Max(s.MaxScale, maxRadius);
            // Refresh wetness slightly when fresh blood pours into an existing pool
            s.BornTime = now;
            WriteQuadVerts(i, s.Center, s.Right, s.Up, s.HalfW, s.HalfH);
            WriteQuadColor(i, ProceduralBloodAssets.EvaluateAgedColor(s.WetColor, s.Alpha, 0f));
            _vertsDirty = true;
            _colsDirty = true;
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
        int idx = _cursor;
        _cursor = (_cursor + 1) % _capacity;

        ref Slot s = ref _slots[idx];
        if (!s.Active)
            _activeCount++;

        s.Active = true;
        s.Version = ++_versionCounter;
        s.Center = center;
        s.Normal = normal;
        s.Right = right;
        s.Up = up;
        s.HalfW = halfW;
        s.HalfH = halfH;
        s.MaxScale = maxScale;
        s.BornTime = now;
        s.Alpha = alpha;
        s.WetColor = wetColor;
        s.CanMerge = canMerge;

        WriteQuadVerts(idx, center, right, up, halfW, halfH);
        WriteQuadUvs(idx, cellIndex);
        WriteQuadColor(idx, ProceduralBloodAssets.EvaluateAgedColor(wetColor, alpha, 0f));

        _vertsDirty = true;
        _uvsDirty = true;
        _colsDirty = true;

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
        WriteQuadVerts(slotIndex, center, s.Right, s.Up, halfW, halfH);
        _vertsDirty = true;
    }

    /// <summary>
    /// Updates blood aging/drying round-robin on a tiny slice of slots per frame and flushes GPU buffers throttled.
    /// </summary>
    public void Tick(float now)
    {
        if (_activeCount > 0)
        {
            // Age up to 4 slots per frame (amortized O(1) cost!)
            const int budget = 4;
            for (int k = 0; k < budget; k++)
            {
                _ageCursor = (_ageCursor + 1) % _capacity;
                ref Slot s = ref _slots[_ageCursor];
                if (!s.Active)
                    continue;

                float age01 = Mathf.Clamp01((now - s.BornTime) / DryDurationSeconds);
                if (age01 > 0.01f && age01 < 0.999f)
                {
                    WriteQuadColor(_ageCursor, ProceduralBloodAssets.EvaluateAgedColor(s.WetColor, s.Alpha, age01));
                    _colsDirty = true;
                }
            }
        }

        if (_mesh == null || _renderer == null)
            return;

        if (_vertsDirty && now >= _nextVertFlush)
        {
            _mesh.vertices = _verts;
            _vertsDirty = false;
            _nextVertFlush = now + 0.04f; // ~25 Hz max upload
        }

        if (_uvsDirty)
        {
            _mesh.uv = _uvs;
            _uvsDirty = false;
        }

        if (_colsDirty && now >= _nextColFlush)
        {
            _mesh.colors32 = _cols;
            _colsDirty = false;
            _nextColFlush = now + 0.12f; // ~8 Hz color aging upload
        }

        _renderer.enabled = _activeCount > 0;
    }

    private void FlushNow()
    {
        if (_mesh == null || _renderer == null)
            return;

        if (_vertsDirty) { _mesh.vertices = _verts; _vertsDirty = false; }
        if (_uvsDirty) { _mesh.uv = _uvs; _uvsDirty = false; }
        if (_colsDirty) { _mesh.colors32 = _cols; _colsDirty = false; }
        _renderer.enabled = _activeCount > 0;
    }

    private void WriteQuadVerts(int idx, Vector3 c, Vector3 right, Vector3 up, float hw, float hh)
    {
        int v = idx * 4;
        Vector3 rx = right * hw;
        Vector3 uy = up * hh;
        _verts[v] = c - rx - uy;
        _verts[v + 1] = c + rx - uy;
        _verts[v + 2] = c - rx + uy;
        _verts[v + 3] = c + rx + uy;
    }

    private void WriteQuadUvs(int idx, int cellIndex)
    {
        Vector4 r = ProceduralBloodAssets.GetCellUvRect(cellIndex);
        int v = idx * 4;
        _uvs[v] = new Vector2(r.x, r.y);
        _uvs[v + 1] = new Vector2(r.z, r.y);
        _uvs[v + 2] = new Vector2(r.x, r.w);
        _uvs[v + 3] = new Vector2(r.z, r.w);
    }

    private void WriteQuadColor(int idx, Color32 col)
    {
        int v = idx * 4;
        _cols[v] = col;
        _cols[v + 1] = col;
        _cols[v + 2] = col;
        _cols[v + 3] = col;
    }
}
