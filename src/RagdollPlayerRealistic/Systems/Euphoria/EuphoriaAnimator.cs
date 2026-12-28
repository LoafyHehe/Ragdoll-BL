using Il2CppSLZ.Marrow;
using UnityEngine;

namespace RagdollPlayerRealistic;

public enum EuphoriaAnimClip
{
    None,
    StaggerBack,
    StaggerTrip,
    FlinchChest,
    FlinchHead,
    ShockSpasm,
    CatchFallBrace,
    HighFallFlail,
    BodyWrithe
}

/// <summary>
/// Unity AnimationCurve keyframe evaluator implementing ported Euphoria behavior animations
/// directly over BONELAB's Unity AnimationRig + Animator pipeline and ArtRig bones.
/// Zero external AssetBundles required; zero axial bone twist; weapon/reload-safe.
/// </summary>
public static class EuphoriaAnimator
{
    private struct ClipCurves
    {
        public AnimationCurve SpinePitch;
        public AnimationCurve SpineTwist;
        public AnimationCurve ChestRoll;
        public AnimationCurve NeckPitch;
        public AnimationCurve ArmRaise;
        public AnimationCurve ElbowBend;
        public float Duration;
        public bool Loop;
    }

    private static readonly ClipCurves[] _clips = new ClipCurves[9];
    private static EuphoriaAnimClip _activeClip = EuphoriaAnimClip.None;
    private static float _clipTime;
    private static float _blendWeight;
    private static float _targetWeight;
    private static float _sideSign = 1f;
    private static float _intensity = 1f;

    public static EuphoriaAnimClip ActiveClip => _activeClip;
    public static bool IsPlaying => _activeClip != EuphoriaAnimClip.None && _blendWeight > 0.005f;

    static EuphoriaAnimator()
    {
        BuildAllClips();
    }

    public static void Reset()
    {
        _activeClip = EuphoriaAnimClip.None;
        _clipTime = 0f;
        _blendWeight = 0f;
        _targetWeight = 0f;
        _sideSign = 1f;
        _intensity = 1f;
    }

    public static void Play(EuphoriaAnimClip clip, float sideSign = 1f, float intensity = 1f)
    {
        if (clip == EuphoriaAnimClip.None || !ModConfig.EuphoriaAnimatorClips)
            return;

        if (_activeClip != clip)
        {
            _activeClip = clip;
            _clipTime = 0f;
        }
        _sideSign = sideSign >= 0f ? 1f : -1f;
        _intensity = Mathf.Clamp(intensity, 0.35f, 1.5f);
        _targetWeight = 1f;
        _blendWeight = Mathf.Max(_blendWeight, 0.25f);
    }

    public static void Stop(bool immediate = false)
    {
        _targetWeight = 0f;
        if (immediate)
        {
            _blendWeight = 0f;
            _activeClip = EuphoriaAnimClip.None;
            _clipTime = 0f;
        }
    }

    public static void Advance(float dt)
    {
        if (!ModConfig.EuphoriaEnabled || !ModConfig.EuphoriaAnimatorClips || _activeClip == EuphoriaAnimClip.None)
        {
            _blendWeight = Mathf.MoveTowards(_blendWeight, 0f, dt * 8f);
            if (_blendWeight <= 0.003f)
                _activeClip = EuphoriaAnimClip.None;
            return;
        }

        _blendWeight = Mathf.MoveTowards(_blendWeight, _targetWeight, dt * (_targetWeight > _blendWeight ? 10f : 6f));
        if (_blendWeight <= 0.003f && _targetWeight <= 0f)
        {
            _activeClip = EuphoriaAnimClip.None;
            _clipTime = 0f;
            return;
        }

        ClipCurves c = _clips[(int)_activeClip];
        _clipTime += dt;
        if (c.Loop && c.Duration > 0.01f)
        {
            if (_clipTime >= c.Duration)
                _clipTime %= c.Duration;
        }
        else if (_clipTime >= c.Duration)
        {
            _clipTime = c.Duration;
            _targetWeight = 0f;
        }
    }

    /// <summary>
    /// Evaluates active Unity AnimationCurve keyframes onto BONELAB's AnimationRig spine/neck
    /// targets and pushes them into PhysTorso servos (restoring AnimationRig cleanly afterwards).
    /// </summary>
    public static void ApplyToPhysicsRig(RigManager rig, PhysicsRig physRig, float fdt)
    {
        if (!IsPlaying || rig == null || physRig == null || physRig.torso == null || physRig.torso.shutdown)
            return;

        AnimationRig anim = rig.animationRig;
        if (anim == null || anim.m_spine == null || anim.m_chest == null)
            return;

        // Sync animation speed factor gently if Unity Animator is present on AnimInputRig
        Animator unityAnim = rig.GetComponentInChildren<AnimInputRig>()?.avatarAnim;
        float speedScale = unityAnim != null && unityAnim.enabled ? Mathf.Clamp(unityAnim.speed, 0.5f, 1.5f) : 1f;
        float evalT = Mathf.Clamp(_clipTime * speedScale, 0f, _clips[(int)_activeClip].Duration);

        SamplePose(evalT, out float pitch, out float twist, out float roll, out float neckPitch, out _, out _);

        Vector3 fwd = physRig.m_pelvis != null ? Vector3.ProjectOnPlane(physRig.m_pelvis.forward, Vector3.up) : Vector3.forward;
        if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
        else fwd.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

        Quaternion svSpine = anim.m_spine.rotation;
        Quaternion svChest = anim.m_chest.rotation;
        Quaternion svNeck = anim.m_neck != null ? anim.m_neck.rotation : Quaternion.identity;

        try
        {
            Quaternion spineDelta =
                Quaternion.AngleAxis(pitch * 0.55f, right) *
                Quaternion.AngleAxis(twist * 0.65f, Vector3.up) *
                Quaternion.AngleAxis(roll * 0.45f, fwd);

            Quaternion chestDelta =
                Quaternion.AngleAxis(pitch * 0.45f, right) *
                Quaternion.AngleAxis(twist * 0.35f, Vector3.up) *
                Quaternion.AngleAxis(roll * 0.55f, fwd);

            anim.m_spine.rotation = spineDelta * svSpine;
            anim.m_chest.rotation = chestDelta * svChest;
            if (anim.m_neck != null)
                anim.m_neck.rotation = Quaternion.AngleAxis(neckPitch, right) * svNeck;

            physRig.torso.UpdateSpineTargets(anim, fdt);
        }
        finally
        {
            anim.m_spine.rotation = svSpine;
            anim.m_chest.rotation = svChest;
            if (anim.m_neck != null)
                anim.m_neck.rotation = svNeck;
        }
    }

    /// <summary>
    /// Evaluates active Unity AnimationCurve keyframes onto BONELAB's ArtRig skeleton in LateUpdate,
    /// keeping VR arms completely untouched whenever holding a gun or reloading!
    /// </summary>
    public static void ApplyToArtRig(ArtRig art, PhysicsRig physRig, bool isRagdolled)
    {
        if (!IsPlaying || art == null || physRig == null || InjuryController.IsHeadshotDown)
            return;

        SamplePose(_clipTime, out float pitch, out float twist, out float roll, out float neckPitch, out float armRaise, out float elbowBend);

        Vector3 fwd = physRig.m_pelvis != null ? Vector3.ProjectOnPlane(physRig.m_pelvis.forward, Vector3.up) : Vector3.forward;
        if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
        else fwd.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

        // Subtle thoracic/cervical animation curves when upright/stumbling (skip when fully ragdolled so PhysX owns spine)
        if (!isRagdolled && !StumbleController.IsStumbling)
        {
            if (art.artSpine != null)
                art.artSpine.rotation = Quaternion.AngleAxis(pitch * 0.40f, right) * Quaternion.AngleAxis(twist * 0.45f, Vector3.up) * art.artSpine.rotation;
            if (art.artChest != null)
                art.artChest.rotation = Quaternion.AngleAxis(pitch * 0.35f, right) * Quaternion.AngleAxis(roll * 0.45f, fwd) * art.artChest.rotation;
            if (art.artNeck != null)
                art.artNeck.rotation = Quaternion.AngleAxis(neckPitch * 0.55f, right) * art.artNeck.rotation;
        }

        // Only animate FREE arms when NOT holding a weapon or trying to reload while ragdolled!
        if (InjuryController.IsChestClutchActive || RagdollPhysicsEnhancer.IsReloadingPose)
            return;

        if (Mathf.Abs(armRaise) > 2f || Mathf.Abs(elbowBend) > 2f)
        {
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.leftHand) && art.artUpperArmLf != null && art.artLowerArmLf != null)
            {
                art.artUpperArmLf.rotation = Quaternion.AngleAxis(-armRaise * 0.45f, right) * art.artUpperArmLf.rotation;
                art.artLowerArmLf.rotation = Quaternion.AngleAxis(-elbowBend * 0.45f, right) * art.artLowerArmLf.rotation;
            }
            if (EuphoriaReactionBehaviors.IsHandFree(physRig.rightHand) && art.artUpperArmRt != null && art.artLowerArmRt != null)
            {
                art.artUpperArmRt.rotation = Quaternion.AngleAxis(-armRaise * 0.45f, right) * art.artUpperArmRt.rotation;
                art.artLowerArmRt.rotation = Quaternion.AngleAxis(-elbowBend * 0.45f, right) * art.artLowerArmRt.rotation;
            }
        }
    }

    private static void SamplePose(
        float t,
        out float pitch,
        out float twist,
        out float roll,
        out float neckPitch,
        out float armRaise,
        out float elbowBend)
    {
        ClipCurves c = _clips[(int)_activeClip];
        float w = _blendWeight * _intensity;
        pitch = c.SpinePitch.Evaluate(t) * w;
        twist = c.SpineTwist.Evaluate(t) * _sideSign * w;
        roll = c.ChestRoll.Evaluate(t) * _sideSign * w;
        neckPitch = c.NeckPitch.Evaluate(t) * w;
        armRaise = c.ArmRaise.Evaluate(t) * w;
        elbowBend = c.ElbowBend.Evaluate(t) * w;
    }

    private static void BuildAllClips()
    {
        _clips[(int)EuphoriaAnimClip.StaggerBack] = new ClipCurves
        {
            Duration = 2.0f,
            Loop = true,
            SpinePitch = Curve((0f, 8f), (0.35f, 22f), (0.85f, 16f), (1.35f, 28f), (2.0f, 20f)),
            SpineTwist = Curve((0f, 0f), (0.4f, 14f), (0.95f, -16f), (1.5f, 12f), (2.0f, 0f)),
            ChestRoll = Curve((0f, 0f), (0.45f, 11f), (1.0f, -13f), (1.6f, 9f), (2.0f, 0f)),
            NeckPitch = Curve((0f, -4f), (0.5f, -12f), (1.4f, -16f), (2.0f, -8f)),
            ArmRaise = Curve((0f, 12f), (0.5f, 44f), (1.0f, 26f), (1.5f, 48f), (2.0f, 18f)),
            ElbowBend = Curve((0f, 22f), (0.6f, 42f), (1.3f, 28f), (2.0f, 32f))
        };

        _clips[(int)EuphoriaAnimClip.StaggerTrip] = new ClipCurves
        {
            Duration = 1.2f,
            Loop = false,
            SpinePitch = Curve((0f, -14f), (0.28f, -24f), (0.75f, 12f), (1.2f, 4f)),
            SpineTwist = Curve((0f, 6f), (0.4f, -18f), (0.9f, 8f), (1.2f, 0f)),
            ChestRoll = Curve((0f, 8f), (0.35f, -12f), (1.2f, 0f)),
            NeckPitch = Curve((0f, 10f), (0.35f, 14f), (1.2f, 0f)),
            ArmRaise = Curve((0f, 25f), (0.3f, 58f), (0.8f, 24f), (1.2f, 0f)),
            ElbowBend = Curve((0f, 25f), (0.3f, 45f), (1.2f, 10f))
        };

        _clips[(int)EuphoriaAnimClip.FlinchChest] = new ClipCurves
        {
            Duration = 0.42f,
            Loop = false,
            SpinePitch = Curve((0f, 0f), (0.09f, 22f), (0.22f, 12f), (0.42f, 0f)),
            SpineTwist = Curve((0f, 0f), (0.10f, 18f), (0.42f, 0f)),
            ChestRoll = Curve((0f, 0f), (0.10f, 10f), (0.42f, 0f)),
            NeckPitch = Curve((0f, 0f), (0.10f, -14f), (0.42f, 0f)),
            ArmRaise = Curve((0f, 0f), (0.10f, 42f), (0.26f, 28f), (0.42f, 0f)),
            ElbowBend = Curve((0f, 0f), (0.10f, 68f), (0.28f, 45f), (0.42f, 0f))
        };

        _clips[(int)EuphoriaAnimClip.FlinchHead] = new ClipCurves
        {
            Duration = 0.44f,
            Loop = false,
            SpinePitch = Curve((0f, 0f), (0.08f, 24f), (0.25f, 10f), (0.44f, 0f)),
            SpineTwist = Curve((0f, 0f), (0.09f, 22f), (0.44f, 0f)),
            ChestRoll = Curve((0f, 0f), (0.10f, 14f), (0.44f, 0f)),
            NeckPitch = Curve((0f, 0f), (0.08f, 26f), (0.26f, 8f), (0.44f, 0f)),
            ArmRaise = Curve((0f, 0f), (0.09f, 68f), (0.26f, 48f), (0.44f, 0f)),
            ElbowBend = Curve((0f, 0f), (0.09f, 85f), (0.28f, 55f), (0.44f, 0f))
        };

        _clips[(int)EuphoriaAnimClip.ShockSpasm] = new ClipCurves
        {
            Duration = 0.32f,
            Loop = true,
            SpinePitch = Curve((0f, 14f), (0.08f, 24f), (0.16f, 12f), (0.24f, 26f), (0.32f, 14f)),
            SpineTwist = Curve((0f, -12f), (0.08f, 14f), (0.16f, -14f), (0.24f, 12f), (0.32f, -12f)),
            ChestRoll = Curve((0f, 10f), (0.16f, -10f), (0.32f, 10f)),
            NeckPitch = Curve((0f, 14f), (0.16f, 22f), (0.32f, 14f)),
            ArmRaise = Curve((0f, 34f), (0.16f, 48f), (0.32f, 34f)),
            ElbowBend = Curve((0f, 52f), (0.08f, 75f), (0.16f, 48f), (0.24f, 78f), (0.32f, 52f))
        };

        _clips[(int)EuphoriaAnimClip.CatchFallBrace] = new ClipCurves
        {
            Duration = 0.65f,
            Loop = false,
            SpinePitch = Curve((0f, 0f), (0.2f, -16f), (0.65f, -12f)),
            SpineTwist = Curve((0f, 0f), (0.3f, 8f), (0.65f, 4f)),
            ChestRoll = Curve((0f, 0f), (0.65f, 0f)),
            NeckPitch = Curve((0f, 0f), (0.18f, -22f), (0.65f, -18f)), // chin-tuck protective reflex
            ArmRaise = Curve((0f, 20f), (0.2f, 72f), (0.65f, 65f)),
            ElbowBend = Curve((0f, 20f), (0.2f, 42f), (0.65f, 36f))
        };

        _clips[(int)EuphoriaAnimClip.HighFallFlail] = new ClipCurves
        {
            Duration = 0.72f,
            Loop = true,
            SpinePitch = Curve((0f, -8f), (0.36f, 12f), (0.72f, -8f)),
            SpineTwist = Curve((0f, -16f), (0.36f, 16f), (0.72f, -16f)),
            ChestRoll = Curve((0f, -12f), (0.36f, 12f), (0.72f, -12f)),
            NeckPitch = Curve((0f, -10f), (0.36f, 6f), (0.72f, -10f)),
            ArmRaise = Curve((0f, 42f), (0.36f, 84f), (0.72f, 42f)),
            ElbowBend = Curve((0f, 28f), (0.36f, 52f), (0.72f, 28f))
        };

        _clips[(int)EuphoriaAnimClip.BodyWrithe] = new ClipCurves
        {
            Duration = 1.8f,
            Loop = true,
            SpinePitch = Curve((0f, -8f), (0.65f, -22f), (1.25f, -6f), (1.8f, -8f)),
            SpineTwist = Curve((0f, -16f), (0.90f, 18f), (1.8f, -16f)),
            ChestRoll = Curve((0f, -10f), (0.90f, 12f), (1.8f, -10f)),
            NeckPitch = Curve((0f, -14f), (0.90f, 8f), (1.8f, -14f)),
            ArmRaise = Curve((0f, 22f), (0.85f, 42f), (1.8f, 22f)),
            ElbowBend = Curve((0f, 45f), (0.85f, 82f), (1.8f, 45f))
        };
    }

    private static AnimationCurve Curve(params (float t, float v)[] keys)
    {
        Keyframe[] kfs = new Keyframe[keys.Length];
        for (int i = 0; i < keys.Length; i++)
            kfs[i] = new Keyframe(keys[i].t, keys[i].v);
        return new AnimationCurve(kfs);
    }
}
