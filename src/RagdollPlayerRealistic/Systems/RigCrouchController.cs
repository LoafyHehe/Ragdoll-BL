using System;
using System.Collections.Generic;
using System.Reflection;
using BoneLib;
using Il2CppSLZ.Marrow;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives real, firm crouching on BONELAB's PhysicsRig without turning the legs into floppy ragdolls.
/// 1. Finds the vertical suspension ConfigurableJoints connecting pelvis/knee/feet once per rig
///    and shifts the upper body's joint anchor upward to lower the player's actual stance &amp; knees.
/// 2. Optionally mirrors the crouch fraction into RemapRig via one-time cached reflection if exposed
///    in the installed game patch (gracefully skipped if renamed/stripped).
/// All offsets are computed relative to cached originals so crouch never drifts and always restores 100%.
/// </summary>
public static class RigCrouchController
{
    private struct SuspensionJoint
    {
        public ConfigurableJoint Joint;
        public Rigidbody ConnectedBody;
        public bool ShiftSelfAnchor;
        public Vector3 OriginalAnchor;
        public Vector3 OriginalConnectedAnchor;
        public bool OriginalAutoConfigure;
        public bool Overridden;
    }

    private const float MaxCrouchMeters = 0.62f;

    private static PhysicsRig _cachedRig;
    private static readonly List<SuspensionJoint> _joints = new(8);
    private static float _currentCrouch;
    private static float _targetCrouch;
    private static float _pulseCrouch;

    // One-time cached optional RemapRig crouch field/property (never queried per frame)
    private static object _remapTarget;
    private static FieldInfo _remapCrouchField;
    private static PropertyInfo _remapCrouchProp;
    private static bool _remapLogged;

    public static float CurrentCrouch => _currentCrouch;

    public static void SetBaseTarget(float meters)
    {
        _targetCrouch = Mathf.Clamp(meters, 0f, MaxCrouchMeters);
    }

    /// <summary>
    /// Adds a temporary dip (e.g. hurt-leg stride step or knee buckle) that smoothly decays back to base crouch.
    /// </summary>
    public static void TriggerDip(float extraMeters)
    {
        _pulseCrouch = Mathf.Max(_pulseCrouch, Mathf.Clamp(extraMeters, 0f, 0.36f));
    }

    public static void ClearImmediate()
    {
        _targetCrouch = 0f;
        _pulseCrouch = 0f;
        _currentCrouch = 0f;
        RestoreAllJoints();
        WriteRemapCrouch(0f);
    }

    public static void Reset()
    {
        ClearImmediate();
        _cachedRig = null;
        _joints.Clear();
        _remapTarget = null;
        _remapCrouchField = null;
        _remapCrouchProp = null;
        _firstCrouchLogged = false;
    }

    public static void EnsureCached(RigManager rig, PhysicsRig physRig)
    {
        if (physRig == null)
            return;

        if (_cachedRig == physRig)
            return;

        ClearImmediate();
        _cachedRig = physRig;
        _joints.Clear();

        try
        {
            CacheSuspensionJoints(physRig);
            MelonLogger.Msg($"[RPR] RigCrouch linked {_joints.Count} suspension joint(s).");
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] RigCrouch cache error: {ex.Message}");
            _joints.Clear();
        }
        CacheRemapCrouchMember(rig);
    }

    public static void FixedUpdate(float fdt, RigManager rig, PhysicsRig physRig)
    {
        if (physRig == null)
            return;

        EnsureCached(rig, physRig);

        // Decay temporary step dip smoothly
        if (_pulseCrouch > 0f)
        {
            _pulseCrouch = Mathf.Max(0f, _pulseCrouch - fdt * 0.95f);
        }

        // Disable joint crouch immediately if the player is fully ragdolled or headshot-down
        bool isRagdolled = physRig.torso != null && physRig.torso.shutdown;
        float desired = (isRagdolled || InjuryController.IsHeadshotDown)
            ? 0f
            : Mathf.Clamp(_targetCrouch + _pulseCrouch, 0f, MaxCrouchMeters);

        float speed = desired > _currentCrouch ? 5.5f : 3.2f;
        _currentCrouch = Mathf.MoveTowards(_currentCrouch, desired, speed * fdt);

        if (_currentCrouch <= 0.002f)
        {
            _currentCrouch = 0f;
            RestoreAllJoints();
            WriteRemapCrouch(0f);
            return;
        }

        if (!_firstCrouchLogged && _currentCrouch > 0.04f)
        {
            _firstCrouchLogged = true;
            MelonLogger.Msg($"[RPR] First crouch applied: {_currentCrouch:F3}m ({_joints.Count} joints).");
        }

        try
        {
            ApplyJointCrouch(_currentCrouch);
            WriteRemapCrouch(Mathf.Clamp01(_currentCrouch / MaxCrouchMeters));
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] RigCrouch update error: {ex.Message}");
            _joints.Clear();
        }
    }

    private static bool _firstCrouchLogged;

    private static void CacheSuspensionJoints(PhysicsRig physRig)
    {
        Rigidbody pelvisRb = physRig.m_pelvis != null ? physRig.m_pelvis.GetComponent<Rigidbody>() : null;
        Rigidbody kneeRb = physRig.rbKnee;
        Rigidbody feetRb = physRig.rbFeet;

        if (pelvisRb == null && kneeRb == null && feetRb == null)
            return;

        TryCollectFrom(pelvisRb, pelvisRb, kneeRb, feetRb);
        TryCollectFrom(kneeRb, pelvisRb, kneeRb, feetRb);
        TryCollectFrom(feetRb, pelvisRb, kneeRb, feetRb);
    }

    private static void TryCollectFrom(Rigidbody owner, Rigidbody pelvisRb, Rigidbody kneeRb, Rigidbody feetRb)
    {
        if (owner == null)
            return;

        var joints = owner.GetComponents<ConfigurableJoint>();
        if (joints == null)
            return;

        for (int i = 0; i < joints.Length; i++)
        {
            ConfigurableJoint j = joints[i];
            if (j == null || j.connectedBody == null)
                continue;

            Rigidbody other = j.connectedBody;
            bool isLowerPair =
                (owner == pelvisRb && (other == kneeRb || other == feetRb)) ||
                (owner == kneeRb && (other == pelvisRb || other == feetRb)) ||
                (owner == feetRb && (other == pelvisRb || other == kneeRb));

            if (!isLowerPair)
                continue;

            float dy = owner.position.y - other.position.y;
            bool shiftSelf = dy >= 0f;

            _joints.Add(new SuspensionJoint
            {
                Joint = j,
                ConnectedBody = other,
                ShiftSelfAnchor = shiftSelf,
                OriginalAnchor = j.anchor,
                OriginalConnectedAnchor = j.connectedAnchor,
                OriginalAutoConfigure = j.autoConfigureConnectedAnchor,
                Overridden = false
            });
            MelonLogger.Msg($"[RPR] RigCrouch joint: {owner.name} -> {other.name} (shiftSelf={shiftSelf})");
        }
    }

    private static void ApplyJointCrouch(float crouchMeters)
    {
        if (!float.IsFinite(crouchMeters))
            return;

        for (int i = 0; i < _joints.Count; i++)
        {
            SuspensionJoint s = _joints[i];
            if (s.Joint == null || s.ConnectedBody == null || s.Joint.connectedBody != s.ConnectedBody)
                continue;

            if (s.ShiftSelfAnchor)
            {
                // Joint sits on the upper body: shifting anchor UP pulls upper body DOWN into a crouch
                Vector3 upLocal = s.Joint.transform.InverseTransformDirection(Vector3.up);
                Vector3 target = s.OriginalAnchor + upLocal * crouchMeters;
                if (IsFinite(target))
                    s.Joint.anchor = target;
            }
            else
            {
                // Joint sits on feet/knee connected up to pelvis: shifting connectedAnchor UP pulls pelvis DOWN
                if (!s.Overridden)
                    s.Joint.autoConfigureConnectedAnchor = false;
                Vector3 upLocal = s.ConnectedBody.transform.InverseTransformDirection(Vector3.up);
                Vector3 target = s.OriginalConnectedAnchor + upLocal * crouchMeters;
                if (IsFinite(target))
                    s.Joint.connectedAnchor = target;
            }

            s.Overridden = true;
            _joints[i] = s;
        }
    }

    private static void RestoreAllJoints()
    {
        for (int i = 0; i < _joints.Count; i++)
        {
            SuspensionJoint s = _joints[i];
            if (!s.Overridden)
                continue;

            try
            {
                if (s.Joint != null)
                {
                    if (s.ShiftSelfAnchor)
                    {
                        s.Joint.anchor = s.OriginalAnchor;
                    }
                    else
                    {
                        s.Joint.connectedAnchor = s.OriginalConnectedAnchor;
                        s.Joint.autoConfigureConnectedAnchor = s.OriginalAutoConfigure;
                    }
                }
            }
            catch
            {
                // Ignore destroyed joints on avatar/scene swap
            }

            s.Overridden = false;
            _joints[i] = s;
        }
    }

    private static bool IsFinite(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }

    private static void CacheRemapCrouchMember(RigManager rig)
    {
        _remapTarget = null;
        _remapCrouchField = null;
        _remapCrouchProp = null;

        try
        {
            object remap = rig != null ? Player.RemapRig : null;
            if (remap == null)
                return;

            Type t = remap.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string[] candidates = { "_crouch", "crouch", "_crouchTarget", "crouchTarget", "_virtualCrouch", "virtualCrouch" };

            for (int i = 0; i < candidates.Length; i++)
            {
                PropertyInfo prop = t.GetProperty(candidates[i], flags);
                if (prop != null && prop.PropertyType == typeof(float) && prop.CanWrite)
                {
                    _remapTarget = remap;
                    _remapCrouchProp = prop;
                    if (!_remapLogged)
                    {
                        _remapLogged = true;
                        MelonLogger.Msg($"[RagdollPlayerRealistic] Linked RemapRig crouch property: {prop.Name}");
                    }
                    return;
                }

                FieldInfo field = t.GetField(candidates[i], flags);
                if (field != null && field.FieldType == typeof(float))
                {
                    _remapTarget = remap;
                    _remapCrouchField = field;
                    if (!_remapLogged)
                    {
                        _remapLogged = true;
                        MelonLogger.Msg($"[RagdollPlayerRealistic] Linked RemapRig crouch field: {field.Name}");
                    }
                    return;
                }
            }
        }
        catch
        {
            // Joint suspension crouch continues working even if RemapRig hides internal fields
        }
    }

    private static void WriteRemapCrouch(float crouch01)
    {
        if (_remapTarget == null)
            return;

        try
        {
            if (_remapCrouchProp != null)
                _remapCrouchProp.SetValue(_remapTarget, crouch01);
            else if (_remapCrouchField != null)
                _remapCrouchField.SetValue(_remapTarget, crouch01);
        }
        catch
        {
            _remapTarget = null;
        }
    }
}
