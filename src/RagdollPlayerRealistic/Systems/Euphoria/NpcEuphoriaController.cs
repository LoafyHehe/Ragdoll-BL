using System;
using System.Collections.Generic;
using BoneLib;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow.PuppetMasta;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Manages active NPC Euphoria brains on Quest standalone with strict per-frame NPC budgets
/// (max 6 closest/most-recently-hit NPCs simulated per physics tick) so combat stays 72-90 FPS.
/// </summary>
public static class NpcEuphoriaController
{
    private const int MaxTrackedNpcs = 24;
    private const int MaxActiveSimPerTick = 6;

    private static readonly Dictionary<IntPtr, NpcEuphoriaBrain> _byPuppet = new(32);
    private static readonly Dictionary<IntPtr, NpcEuphoriaBrain> _byHealth = new(32);
    private static readonly List<NpcEuphoriaBrain> _list = new(32);
    private static readonly List<IntPtr> _failedBindPointers = new(16);

    private static float _nextPruneTime;
    private static float _lastFrameUpdated = -1f;
    private static int _simsThisStep;

    public static void ClearAll()
    {
        for (int i = 0; i < _list.Count; i++)
        {
            try { _list[i].ReleaseAllOverrides(alive: true); } catch { }
        }

        _byPuppet.Clear();
        _byHealth.Clear();
        _list.Clear();
        _failedBindPointers.Clear();
        _simsThisStep = 0;
        _lastFrameUpdated = -1f;
    }

    public static void OnPuppetFixedUpdate(PuppetMaster puppet)
    {
        if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || puppet == null)
            return;

        if (!puppet.initiated || !puppet.isActiveAndEnabled)
            return;

        float now = Time.time;
        if (!Mathf.Approximately(now, _lastFrameUpdated))
        {
            _lastFrameUpdated = now;
            _simsThisStep = 0;
            if (now >= _nextPruneTime)
            {
                _nextPruneTime = now + 2.0f;
                PruneInvalid();
            }
        }

        if (_simsThisStep >= MaxActiveSimPerTick)
            return;

        IntPtr ptr = ((Il2CppObjectBase)puppet).Pointer;
        if (!_byPuppet.TryGetValue(ptr, out NpcEuphoriaBrain brain))
        {
            if (_byPuppet.Count >= MaxTrackedNpcs || _failedBindPointers.Contains(ptr))
                return;

            brain = NpcEuphoriaBrain.TryCreate(puppet);
            if (brain == null)
            {
                if (_failedBindPointers.Count >= 64)
                    _failedBindPointers.RemoveAt(0);
                _failedBindPointers.Add(ptr);
                return;
            }

            Register(brain);
        }

        if (!brain.IsStillValid())
        {
            Unregister(brain);
            return;
        }

        // Priority distance check on Quest: prioritize NPCs within 24m or recently shot/hit
        Vector3 playerPos = Player.PhysicsRig != null && Player.PhysicsRig.m_pelvis != null
            ? Player.PhysicsRig.m_pelvis.position
            : Vector3.zero;
        if (playerPos != Vector3.zero)
        {
            float distSq = (brain.AnchorPos - playerPos).sqrMagnitude;
            if (distSq > 24f * 24f && (now - brain.LastHitTime) > 3.0f)
                return;
        }

        _simsThisStep++;
        brain.Step(Time.fixedDeltaTime);
    }

    public static bool TryGetHealthScore(SubBehaviourHealth h, out float score)
    {
        score = 0f;
        if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || h == null)
            return false;

        IntPtr hPtr = ((Il2CppObjectBase)h).Pointer;
        if (!_byHealth.ContainsKey(hPtr))
            return false;

        score = h.cur_hp + 0.5f * (h.cur_arm_lf + h.cur_arm_rt + h.cur_leg_lf + h.cur_leg_rt);
        return true;
    }

    public static void OnNpcDamaged(SubBehaviourHealth h, int muscleIndex, Attack attack, float damageDelta)
    {
        if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || h == null)
            return;

        IntPtr hPtr = ((Il2CppObjectBase)h).Pointer;
        if (_byHealth.TryGetValue(hPtr, out NpcEuphoriaBrain brain))
        {
            brain.OnDamaged(muscleIndex, attack, damageDelta);
        }
    }

    public static void OnNpcCollision(PuppetMaster puppet, int muscleIndex, Vector3 relVel, float speed)
    {
        if (!ModConfig.IsEnabled || !ModConfig.NpcEuphoriaEnabled || puppet == null)
            return;

        IntPtr ptr = ((Il2CppObjectBase)puppet).Pointer;
        if (_byPuppet.TryGetValue(ptr, out NpcEuphoriaBrain brain))
        {
            brain.OnPhysicalCollision(muscleIndex, relVel, speed);
        }
    }

    private static void Register(NpcEuphoriaBrain brain)
    {
        _byPuppet[brain.PuppetPtr] = brain;
        if (brain.HealthPtr != IntPtr.Zero)
            _byHealth[brain.HealthPtr] = brain;
        _list.Add(brain);
    }

    private static void Unregister(NpcEuphoriaBrain brain)
    {
        try { brain.ReleaseAllOverrides(alive: false); } catch { }
        _byPuppet.Remove(brain.PuppetPtr);
        if (brain.HealthPtr != IntPtr.Zero)
            _byHealth.Remove(brain.HealthPtr);
        _list.Remove(brain);
    }

    private static void PruneInvalid()
    {
        for (int i = _list.Count - 1; i >= 0; i--)
        {
            if (!_list[i].IsStillValid())
                Unregister(_list[i]);
        }
    }
}
