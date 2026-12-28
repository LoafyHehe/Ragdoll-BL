using System;
using System.Collections.Generic;
using Il2CppSLZ.Marrow;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Drives temporary physical knee-buckle dips on BONELAB's PhysicsRig during active stumbles
/// and impact jolts WITHOUT touching RemapRig crouch input or locking native crouching.
/// When idle, zero writes are performed to joints or RemapRig so thumbstick &amp; physical
/// HMD crouching work 100% natively.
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

    private const float MaxCrouchMeters = 0.56f;

    private static PhysicsRig _cachedRig;
    private static readonly List<SuspensionJoint> _joints = new(8);
    private static float _currentCrouch;
    private static float _targetCrouch;
    private static float _pulseCrouch;
    private static bool _jointsActive;
    private static bool _firstCrouchLogged;

    public static float CurrentCrouch => _currentCrouch;

    public static void SetBaseTarget(float meters)
    {
        _targetCrouch = Mathf.Clamp(meters, 0f, MaxCrouchMeters);
    }

    /// <summary>
    /// Adds a temporary dip (e.g. hurt-leg stride step or knee buckle) that smoothly decays back to 0.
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
        if (_jointsActive)
        {
            RestoreAllJoints();
            _jointsActive = false;
        }
    }

    public static void Reset()
    {
        ClearImmediate();
        _cachedRig = null;
        _joints.Clear();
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
    }

    public static void FixedUpdate(float fdt, RigManager rig, PhysicsRig physRig)
    {
        if (physRig == null)
            return;

        EnsureCached(rig, physRig);

        // Decay temporary step/impact dip quickly back to 0
        if (_pulseCrouch > 0f)
        {
            _pulseCrouch = Mathf.Max(0f, _pulseCrouch - fdt * 1.45f);
        }

        bool isRagdolled = physRig.torso != null && physRig.torso.shutdown;
        float desired = (isRagdolled || InjuryController.IsHeadshotDown)
            ? 0f
            : Mathf.Clamp(_targetCrouch + _pulseCrouch, 0f, MaxCrouchMeters);

        // Fast exit when completely idle — NEVER touch joints or RemapRig so native crouch works freely
        if (desired <= 0.002f && _currentCrouch <= 0.002f)
        {
            _currentCrouch = 0f;
            if (_jointsActive)
            {
                RestoreAllJoints();
                _jointsActive = false;
            }
            return;
        }

        float speed = desired > _currentCrouch ? 6.0f : 4.2f;
        _currentCrouch = Mathf.MoveTowards(_currentCrouch, desired, speed * fdt);

        if (_currentCrouch <= 0.002f)
        {
            _currentCrouch = 0f;
            if (_jointsActive)
            {
                RestoreAllJoints();
                _jointsActive = false;
            }
            return;
        }

        if (!_jointsActive)
        {
            // Snapshot the player's current stance anchors (e.g. if they were already crouched!)
            // right before applying an additive stumble/impact buckle.
            RefreshOriginals();
            _jointsActive = true;
        }

        if (!_firstCrouchLogged && _currentCrouch > 0.04f)
        {
            _firstCrouchLogged = true;
            MelonLogger.Msg($"[RPR] Stumble/impact crouch dip active: {_currentCrouch:F3}m ({_joints.Count} joints).");
        }

        try
        {
            ApplyJointCrouch(_currentCrouch);
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] RigCrouch update error: {ex.Message}");
            _joints.Clear();
            _jointsActive = false;
        }
    }

    private static int GetBodyRank(Rigidbody rb, Rigidbody feetRb, Rigidbody kneeRb, Rigidbody pelvisRb)
    {
        if (rb == feetRb) return 0;
        if (rb == kneeRb) return 1;
        if (rb == pelvisRb) return 2;
        return -1;
    }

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

        int ownerRank = GetBodyRank(owner, feetRb, kneeRb, pelvisRb);

        for (int i = 0; i < joints.Length; i++)
        {
            ConfigurableJoint j = joints[i];
            if (j == null || j.connectedBody == null)
                continue;

            Rigidbody other = j.connectedBody;
            int otherRank = GetBodyRank(other, feetRb, kneeRb, pelvisRb);
            if (ownerRank < 0 || otherRank < 0 || ownerRank == otherRank)
                continue;

            // Only modify the upper suspension joint directly connected to Pelvis so we never push Feet into the floor
            bool involvesPelvis = owner == pelvisRb || other == pelvisRb;
            if (!involvesPelvis)
                continue;

            bool shiftSelf = ownerRank > otherRank;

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

    private static void RefreshOriginals()
    {
        for (int i = 0; i < _joints.Count; i++)
        {
            SuspensionJoint s = _joints[i];
            if (s.Joint == null || s.Overridden)
                continue;

            s.OriginalAnchor = s.Joint.anchor;
            s.OriginalConnectedAnchor = s.Joint.connectedAnchor;
            s.OriginalAutoConfigure = s.Joint.autoConfigureConnectedAnchor;
            _joints[i] = s;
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
                Vector3 upLocal = s.Joint.transform.InverseTransformDirection(Vector3.up);
                Vector3 target = s.OriginalAnchor + upLocal * crouchMeters;
                if (IsFinite(target))
                    s.Joint.anchor = target;
            }
            else
            {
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
}
