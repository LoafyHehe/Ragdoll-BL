# Ragdoll BL (BONELAB Quest Standalone)

Standalone Meta Quest `.NET 8.0` code mod targeting **LemonLoader / MelonLoader** and the latest **BoneLib**, built cleanly from the base `RagdollPlayer` controls and footstep patch.

## What Was Added
- **2-Second Crouched Backward Stumble (Normal Ragdoll)**: Keeps `KinematicLegs()` and ball locomotion active while smoothly dropping your stance into a deep crouched stagger (`RigCrouchController`) with backward stepping impulses and lean-back torque—no floppy spaghetti legs! You can still steer during the stumble before falling into ragdoll, or press ragdoll again to recover.
- **High-Detail Procedural Blood (Quest Standalone Tuned)**:
  - **1-draw-call batched decal mesh** (`140` max) using a fast `256x256` 2x2 organic procedural blood atlas built in a managed array with bounding-box droplet stamping (zero load-screen freeze, zero asset bundles)
  - **Stretched liquid droplet jets** (`ParticleSystemRenderMode.Stretch`) with a crisp `48x48` organic droplet texture
  - **Multi-quad splatter clusters** (1 raycast stamps 3–5 layered impact/smear quads in the same draw call)
  - **Blood drag trails** when sliding or crawling down while bleeding
  - Arterial vs. venous blood oxygenation colors with round-robin wet-to-dried oxidation over time
  - **Wall gravity drip runs** (meandering streaks with a plump tear bead crawling down vertical walls)
  - **Exit wounds** with directional spray fans projected onto walls/floors behind you
- **Trauma, Haptics & Active Ragdoll (BoneMenu → Trauma & VR FX)**:
  - **VR screen blood splatter & impact blackout overlay** (stereo-safe, zero GPU cost when uninjured)
  - **Bleed-out system** with clotting, heartbeat pulses, and critical collapse
  - **Directional VR controller haptics** on hits, ground slams, and heartbeat
  - **Momentum-based directional dive fall** and optional **double-press stand-up** guard
- **Locational Gunshot Reactions**:
  - **Arm shot**: High-pressure **brachial arterial spurting** pulsing bright crimson jets for ~9.5s as the arm moves + subtle hand recoil tremor
  - **Gut/pelvis shot**: **Massive visceral spray** (wide cone of dark venous + bright arterial mist), heavy pouring drips, and layered exit splatter fans
  - **1 leg shot**: Persistent crouched limp (`~0.16m` dipping to `~0.29m` per stride), reduced speed, asymmetric wobble, and blood drops on footsteps—firm knees, zero flopping
  - **Both legs shot**: Deep crouched hobble (`~0.34m` dipping to `~0.53m`), heavy speed drag, and periodic crouched knee-buckle stumbles
  - **Chest shot**: Hunched stagger + directional pushback + **5-second arm clutch** locking both hands over the wound with pulsing spurt
  - **Head shot**: Realistic straight-down drop (not cartoon fly-back), **curling arms**, **stiffened body posture**, and crimson aerosol mist

## Fast Build via GitHub Actions (.NET 8 Standalone)
The workflow at `.github/workflows/build-mod.yml` runs on `ubuntu-latest` with zero setup or secrets required:
1. Builds for **`net8.0`** using the **.NET 8 SDK**.
2. Restores `Bonelab.GameLibs.Steam` `6.0.1` strictly at compile time (`PrivateAssets="all" ExcludeAssets="runtime"`) for the shared `SLZ.Marrow` / MelonLoader `0.7.0` API stubs (no public Quest-only NuGet package exists, and nothing from the package is bundled into the output DLL).
3. Automatically resolves and downloads the latest **`yowchap/BoneLib`** release (falling back to `v3.2.2`).
4. Compiles and uploads `RagdollBL.dll` under **Actions → Build Bonelab Standalone Mod DLL (.NET 8) → Artifacts**.
