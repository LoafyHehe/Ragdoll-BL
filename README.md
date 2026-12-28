# Ragdoll Player Realistic (BONELAB)

Upgraded `net6.0` MelonLoader 0.6.4 + BoneLib 3.1.0 mod built cleanly from the base `RagdollPlayer` controls and footstep patch.

## What Was Added
- **2-Second Backward Stumble (Normal Ragdoll)**: Keeps locomotion active while leaning back and pulsing Bonelab's procedural walking legs (`rbFeet`, `rbKnee`, pelvis/chest torque) for ~2 seconds before falling over. You can still steer during the stumble or press ragdoll again to cancel and recover.
- **Ultra-Optimized Procedural Blood (Quest Standalone Friendly)**:
  - **1-draw-call batched decal mesh** (`96` max on Quest Standalone, `220` on PCVR High) using a `128x128` 2x2 procedural blood atlas generated once in `~1ms` (zero asset bundles)
  - Arterial vs. venous blood oxygenation colors with round-robin wet-to-dried oxidation over time
  - **Rhythmic arterial heartbeat spurts** on chest/head/exit wounds before calming into steady gravity drips
  - **Wall gravity drip runs** (stretching streaks with a dark rounded bead crawling down vertical walls)
  - **Exit wounds** with true cone spray bursts and directional smears projected onto walls/floors behind you
- **Locational Gunshot Reactions**:
  - **1 leg shot**: Persistent limp, speed reduction, stride wobble, and occasional blood drops on footsteps
  - **Both legs shot**: Severe limp, heavy speed drag, and periodic stumble-overs while walking
  - **Chest shot**: Directional pushback + **5-second arm clutch** locking both hands over the exact wound position
  - **Head shot**: Realistic straight-down drop (not cartoon fly-back), **curling arms**, and **stiffened body posture**

## Fast Build via GitHub Actions
The workflow at `.github/workflows/build-mod.yml` runs on `ubuntu-latest` with NuGet & reference caching.

Because copyrighted BONELAB assemblies cannot be redistributed publicly, supply your own flat `refs/` folder (or a private zip URL in the `BONELAB_REFS_URL` repository secret, optionally with `BONELAB_REFS_TOKEN`) containing:
- From `MelonLoader/net6/`: `0Harmony.dll`, `Il2CppInterop.Runtime.dll`, `MelonLoader.dll`
- From `Mods/`: `BoneLib.dll`
- From `MelonLoader/Il2CppAssemblies/`: `Assembly-CSharp.dll`, `Il2Cppmscorlib.dll`, `Il2CppSLZ.Marrow.dll`, `Il2CppSystem.dll`, `Il2CppSystem.Core.dll`, `UnityEngine.CoreModule.dll`, `UnityEngine.ParticleSystemModule.dll`, `UnityEngine.PhysicsModule.dll`

Then run **Actions → Build Bonelab Mod DLL (Fast)** and download `RagdollPlayerRealistic-dll`.
