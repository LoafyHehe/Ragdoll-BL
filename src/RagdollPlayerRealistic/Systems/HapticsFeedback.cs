using System;
using System.Reflection;
using BoneLib;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Directional VR controller haptics inspired by QuestRagdoll.
/// Uses one-time cached reflection against BoneLib.Player controllers so it remains
/// compatible across BONELAB Patch 6 / BoneLib v3.x builds without compile-time fragility.
/// </summary>
public static class HapticsFeedback
{
    private static bool _resolved;
    private static MethodInfo _hapticMethod;
    private static int _paramCount;
    private static bool _failed;

    public static void PulseHit(HitZone zone, float strength)
    {
        if (!ModConfig.IsEnabled || !ModConfig.ControllerHaptics)
            return;

        float amp = Mathf.Clamp01(0.32f + strength * 0.42f);
        float dur = Mathf.Clamp(0.06f + strength * 0.09f, 0.06f, 0.22f);

        switch (zone)
        {
            case HitZone.LeftArm:
            case HitZone.LeftLeg:
                PulseLeft(amp, dur);
                PulseRight(amp * 0.35f, dur * 0.7f);
                break;

            case HitZone.RightArm:
            case HitZone.RightLeg:
                PulseRight(amp, dur);
                PulseLeft(amp * 0.35f, dur * 0.7f);
                break;

            case HitZone.Head:
                PulseBoth(Mathf.Clamp01(amp * 1.15f), Mathf.Clamp(dur * 1.35f, 0.12f, 0.30f));
                break;

            default:
                PulseBoth(amp, dur);
                break;
        }
    }

    public static void PulseImpact(float impactSeverity01)
    {
        if (!ModConfig.IsEnabled || !ModConfig.ControllerHaptics)
            return;

        float amp = Mathf.Clamp01(0.22f + impactSeverity01 * 0.72f);
        float dur = Mathf.Lerp(0.06f, 0.19f, impactSeverity01);
        PulseBoth(amp, dur);
    }

    public static void PulseHeartbeat(float intensity01)
    {
        if (!ModConfig.IsEnabled || !ModConfig.ControllerHaptics)
            return;

        float amp = Mathf.Clamp01(0.12f + intensity01 * 0.32f);
        PulseBoth(amp, 0.055f);
    }

    public static void PulseLeft(float amplitude, float duration)
    {
        Send(Player.LeftController, amplitude, duration);
    }

    public static void PulseRight(float amplitude, float duration)
    {
        Send(Player.RightController, amplitude, duration);
    }

    public static void PulseBoth(float amplitude, float duration)
    {
        Send(Player.LeftController, amplitude, duration);
        Send(Player.RightController, amplitude, duration);
    }

    private static void Send(object controller, float amplitude, float duration)
    {
        if (_failed || controller == null)
            return;

        if (!_resolved)
            Resolve(controller);

        if (_hapticMethod == null)
            return;

        try
        {
            float amp = Mathf.Clamp01(amplitude);
            float dur = Mathf.Clamp(duration, 0.01f, 0.5f);

            switch (_paramCount)
            {
                case 4:
                    // HapticAction(delay, duration, frequency, amplitude)
                    _hapticMethod.Invoke(controller, new object[] { 0f, dur, 0.5f, amp });
                    break;
                case 3:
                    // HapticAction / SendHapticImpulse(duration, frequency, amplitude) or (channel, amp, dur)
                    _hapticMethod.Invoke(controller, new object[] { 0f, amp, dur });
                    break;
                case 2:
                    // SendHapticImpulse(amplitude, duration)
                    _hapticMethod.Invoke(controller, new object[] { amp, dur });
                    break;
            }
        }
        catch
        {
            _failed = true;
        }
    }

    private static void Resolve(object controller)
    {
        _resolved = true;
        try
        {
            Type t = controller.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string[] names = { "HapticAction", "hapticAction", "SendHapticImpulse", "SetHaptic" };

            for (int i = 0; i < names.Length; i++)
            {
                MethodInfo[] methods = t.GetMethods(flags);
                for (int m = 0; m < methods.Length; m++)
                {
                    MethodInfo mi = methods[m];
                    if (mi.Name != names[i])
                        continue;

                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length is < 2 or > 4)
                        continue;

                    bool allFloat = true;
                    for (int p = 0; p < ps.Length; p++)
                    {
                        if (ps[p].ParameterType != typeof(float))
                        {
                            allFloat = false;
                            break;
                        }
                    }

                    if (allFloat)
                    {
                        _hapticMethod = mi;
                        _paramCount = ps.Length;
                        MelonLogger.Msg($"[RPR] Haptics linked: {mi.Name} ({ps.Length} args)");
                        return;
                    }
                }
            }
        }
        catch
        {
            _failed = true;
        }
    }
}
