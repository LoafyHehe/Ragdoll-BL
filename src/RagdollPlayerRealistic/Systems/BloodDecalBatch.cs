using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace RagdollPlayerRealistic;

/// <summary>
/// Crash-proof Quest IL2CPP blood decal pool.
/// Replaces custom runtime Mesh/Il2CppStructArray vertex buffers (which can SIGSEGV on LemonLoader/Android)
/// with lazily instantiated Unity PrimitiveType.Quad clones sharing 4 embedded 256x256 textures
/// and 12 oxidation-stage Materials (Arterial -> Venous -> Dried). Zero startup spike and zero GC pressure.
/// </summary>
public sealed class BloodDecalBatch
{
    private struct Slot
    {
        public bool Active;
        public int Version;
        public GameObject Go;
        public Transform Tr;
        public MeshRenderer Renderer;
        public Vector3 Center;
        public Vector3 Normal;
        public Vector3 Up;
        public float HalfW;
        public float HalfH;
        public float MaxScale;
        public float BornTime;
        public int CellIndex;
        public int InitialStage;
        public int CurrentStage;
        public bool CanMerge;
    }

    private const float DryDurationSeconds = 48f;

    private readonly int _capacity;
    private readonly Slot[] _slots;
    private readonly GameObject _root;
    private readonly GameObject _protoQuad;

    private int _cursor;
    private int _activeCount;
    private int _ageCursor;
    private int _versionCounter;
    private bool _disposed;

    public BloodDecalBatch(Transform parent, int capacity)
    {
        _capacity = capacity > 0 ? capacity : 64;
        _slots = new Slot[_capacity];

        _root = new GameObject("RPR_BloodDecalPool");
        if (parent != null)
            _root.transform.SetParent(parent, false);

        // Build ONE disabled quad prototype from Unity's native Quad primitive.
        // Zero new Mesh(), zero MarkDynamic(), zero Il2CppStructArray<Vector3/Color32/int>!
        _protoQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        if (_protoQuad != null)
        {
            _protoQuad.name = "RPR_QuadProto";
            _protoQuad.layer = 2; // Ignore Raycast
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
                mr.sharedMaterial = ProceduralBloodAssets.DecalMaterial;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.allowOcclusionWhenDynamic = false;
            }

            _protoQuad.SetActive(false);
        }
        else
        {
            MelonLogger.Warning("[RPR] PrimitiveType.Quad returned null; decals disabled.");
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
    /// Expands a nearby floor pool decal instead of spawning a new quad, saving fill-rate on Quest.
    /// </summary>
    public bool TryMergeNearby(Vector3 targetPos, Vector3 normal, float growAmount, float maxRadius, float now)
    {
        if (_disposed || _protoQuad == null)
            return false;

        const float mergeDistSq = 0.24f * 0.24f;
        for (int i = 0; i < _capacity; i++)
        {
            ref Slot s = ref _slots[i];
            if (!s.Active || !s.CanMerge || s.Tr == null)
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
            s.Tr.localScale = new Vector3(newHalf * 2f, newHalf * 2f, 1f);

            if (s.CurrentStage != s.InitialStage && s.Renderer != null)
            {
                s.CurrentStage = s.InitialStage;
                s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(s.CellIndex, s.CurrentStage);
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
        if (_disposed || _protoQuad == null || _root == null)
        {
            version = 0;
            return -1;
        }

        int idx = _cursor;
        _cursor = (_cursor + 1) % _capacity;

        ref Slot s = ref _slots[idx];
        if (!EnsureSlotQuad(ref s, idx))
        {
            version = 0;
            return -1;
        }

        if (!s.Active)
            _activeCount++;

        int cIdx = cellIndex & 3;
        int initStage = ProceduralBloodAssets.PickInitialAgeStage(wetColor);

        s.Active = true;
        s.Version = ++_versionCounter;
        s.Center = center;
        s.Normal = normal.sqrMagnitude > 0.0001f ? normal.normalized : Vector3.up;
        s.Up = up.sqrMagnitude > 0.0001f ? up.normalized : Vector3.forward;
        s.HalfW = halfW;
        s.HalfH = halfH;
        s.MaxScale = maxScale;
        s.BornTime = now;
        s.CellIndex = cIdx;
        s.InitialStage = initStage;
        s.CurrentStage = initStage;
        s.CanMerge = canMerge;

        // Unity PrimitiveType.Quad faces -Z in local space; LookRotation(-normal, up) points -Z outward (+normal) and +Y along up!
        s.Tr.SetPositionAndRotation(center, Quaternion.LookRotation(-s.Normal, s.Up));
        s.Tr.localScale = new Vector3(halfW * 2f, halfH * 2f, 1f);

        if (s.Renderer != null)
        {
            s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(cIdx, initStage);
        }

        if (!s.Go.activeSelf)
            s.Go.SetActive(true);

        version = s.Version;
        return idx;
    }

    public void UpdateTransform(int slotIndex, int version, Vector3 center, float halfW, float halfH)
    {
        if (!IsValid(slotIndex, version))
            return;

        ref Slot s = ref _slots[slotIndex];
        if (s.Tr == null)
            return;

        s.Center = center;
        s.HalfW = halfW;
        s.HalfH = halfH;
        s.Tr.position = center;
        s.Tr.localScale = new Vector3(halfW * 2f, halfH * 2f, 1f);
    }

    /// <summary>
    /// Advances blood drying oxidation round-robin across a small slice per frame (zero GPU vertex uploads).
    /// </summary>
    public void Tick(float now)
    {
        if (_disposed || _activeCount <= 0)
            return;

        const int budget = 4;
        for (int k = 0; k < budget; k++)
        {
            _ageCursor = (_ageCursor + 1) % _capacity;
            ref Slot s = ref _slots[_ageCursor];
            if (!s.Active || s.Renderer == null)
                continue;

            float age01 = Mathf.Clamp01((now - s.BornTime) / DryDurationSeconds);
            int targetStage = ProceduralBloodAssets.EvaluateAgeStage(s.InitialStage, age01);
            if (targetStage != s.CurrentStage)
            {
                s.CurrentStage = targetStage;
                s.Renderer.sharedMaterial = ProceduralBloodAssets.GetDecalMaterial(s.CellIndex, targetStage);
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
        catch (System.Exception ex)
        {
            MelonLogger.Error($"[RPR] EnsureSlotQuad failed: {ex.Message}");
            return false;
        }
    }
}
