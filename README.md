# Ragdoll Player Realistic (BONELAB)

Upgraded `net6.0` MelonLoader 0.6.4 + BoneLib 3.1.0 mod built cleanly from the base `RagdollPlayer` controls and footstep patch.

## What Was Added
- **2-Second Backward Stumble (Normal Ragdoll)**: Keeps locomotion active while leaning back and pulsing Bonelab's procedural walking legs (`rbFeet`, `rbKnee`, pelvis/chest torque) for ~2 seconds before falling over. You can still steer during the stumble or press ragdoll again to cancel and recover.
- **High-Detail Procedural Blood (Quest Standalone Friendly)**:
  - **1-draw-call batched decal mesh** (`140` max on Quest Standalone, `320` on PCVR High) using a fast `256x256` (Quest) / `512x512` (PCVR) 2x2 organic procedural blood atlas (zero asset bundles, zero load freeze)
  - **Stretched liquid droplet jets** (`ParticleSystemRenderMode.Stretch`) with a crisp `48x48` organic droplet texture instead of low-poly spheres
  - **Multi-quad splatter clusters** (1 raycast stamps 3–5 layered impact/smear quads in the same draw call)
  - Arterial vs. venous blood oxygenation colors with round-robin wet-to-dried oxidation over time
  - **Wall gravity drip runs** (meandering streaks with a plump tear bead crawling down vertical walls)
  - **Exit wounds** with directional spray fans projected onto walls/floors behind you
- **Locational Gunshot Reactions**:
  - **Arm shot**: High-pressure **brachial arterial spurting** pulsing bright crimson jets for ~9.5s as the arm moves
  - **Gut/pelvis shot**: **Massive visceral spray** (wide cone of dark venous + bright arterial mist), heavy pouring drips, and layered exit splatter fans
  - **1 leg shot**: Persistent limp, speed reduction, stride wobble, and blood drops on footsteps
  - **Both legs shot**: Severe limp, heavy speed drag, and periodic stumble-overs while walking
  - **Chest shot**: Directional pushback + **5-second arm clutch** locking both hands over the wound with pulsing spurt
  - **Head shot**: Realistic straight-down drop (not cartoon fly-back), **curling arms**, **stiffened body posture**, and crimson aerosol mist

## Fast Build via GitHub Actions
The workflow at `.github/workflows/build-mod.yml` runs on `ubuntu-latest` with zero setup or secrets required:
1. Restores `Bonelab.GameLibs.Steam` `6.0.0` from NuGet (includes `LavaGang.MelonLoader 0.6.4`, `Il2CppInterop.Runtime 1.4.5`, `HarmonyX 2.13.0`, and Patch 6 stripped game assemblies).
2. Downloads and caches `BoneLib.dll` `v3.2.2` from the official `yowchap/BoneLib` release.
3. Compiles and uploads `RagdollPlayerRealistic.dll` under **Actions → Build Bonelab Mod DLL (Fast) → Artifacts**.
