using HarmonyLib;
using Il2CppSLZ.Marrow.Audio;

namespace RagdollPlayerRealistic;

[HarmonyPatch(typeof(FootstepSFX))]
public static class FootstepSFXPatches
{
    [HarmonyPrefix]
    [HarmonyPatch(nameof(FootstepSFX.PlayStep))]
    public static bool PlayStep(FootstepSFX __instance)
    {
        if (RagdollPlayerMod.DisableFootstep(__instance))
            return false;

        // Forward active player footsteps to injury limp cadence / bloody footprint drops
        RagdollPlayerMod.OnPlayerFootstep(__instance);
        return true;
    }
}
