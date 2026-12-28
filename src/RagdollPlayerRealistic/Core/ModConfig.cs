using System;
using BoneLib.BoneMenu;
using MelonLoader;
using UnityEngine;
using Page = BoneLib.BoneMenu.Page;

namespace RagdollPlayerRealistic;

public static class ModConfig
{
    private const string CategoryName = "Ragdoll BL";

    public static MelonPreferences_Category Category { get; private set; }
    private static bool _setupComplete;

    // Core ragdoll prefs (preserved from original base mod)
    public static MelonPreferences_Entry<bool> PrefEnabled { get; private set; }
    public static MelonPreferences_Entry<RagdollBinding> PrefBinding { get; private set; }
    public static MelonPreferences_Entry<RagdollHand> PrefHand { get; private set; }
    public static MelonPreferences_Entry<RagdollMode> PrefMode { get; private set; }

    // Realistic stumble & injury prefs
    public static MelonPreferences_Entry<bool> PrefRealisticStumble { get; private set; }
    public static MelonPreferences_Entry<float> PrefStumbleDuration { get; private set; }
    public static MelonPreferences_Entry<bool> PrefLocationalInjuries { get; private set; }
    public static MelonPreferences_Entry<float> PrefChestHoldDuration { get; private set; }
    public static MelonPreferences_Entry<bool> PrefDetachHandsOnChestShot { get; private set; }
    public static MelonPreferences_Entry<bool> PrefHeadshotStiffening { get; private set; }

    // Procedural blood prefs (tuned exclusively for Quest standalone)
    public static MelonPreferences_Entry<bool> PrefBloodEnabled { get; private set; }
    public static MelonPreferences_Entry<bool> PrefArterialPulses { get; private set; }
    public static MelonPreferences_Entry<bool> PrefExitWounds { get; private set; }
    public static MelonPreferences_Entry<bool> PrefBloodDrips { get; private set; }
    public static MelonPreferences_Entry<bool> PrefWallDripRuns { get; private set; }
    public static MelonPreferences_Entry<bool> PrefBloodDragTrails { get; private set; }

    // Trauma, haptics & active ragdoll prefs (inspired by ImpactBlackout & QuestRagdoll)
    public static MelonPreferences_Entry<bool> PrefScreenBloodOverlay { get; private set; }
    public static MelonPreferences_Entry<bool> PrefBleedOutSystem { get; private set; }
    public static MelonPreferences_Entry<bool> PrefControllerHaptics { get; private set; }
    public static MelonPreferences_Entry<bool> PrefImpactBlackout { get; private set; }
    public static MelonPreferences_Entry<bool> PrefDirectionalDive { get; private set; }
    public static MelonPreferences_Entry<bool> PrefDoublePressStandUp { get; private set; }

    // Delirium-inspired Euphoria & Upgraded Ragdoll prefs
    public static MelonPreferences_Entry<bool> PrefEuphoriaEnabled { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaFlinch { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaCatchFall { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaHighFall { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaWrithe { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaRecovery { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaShock { get; private set; }
    public static MelonPreferences_Entry<bool> PrefEuphoriaAnimatorClips { get; private set; }
    public static MelonPreferences_Entry<bool> PrefKeepHandsActiveInRagdoll { get; private set; }
    public static MelonPreferences_Entry<bool> PrefRagdollReloadAssist { get; private set; }
    public static MelonPreferences_Entry<bool> PrefRagdollMoveControl { get; private set; }
    public static MelonPreferences_Entry<bool> PrefImprovedRagdollPhysics { get; private set; }

    // NPC Euphoria & Optimized Blood prefs
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaEnabled { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaStumble { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaFlinch { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaCatchFall { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaWrithe { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcEuphoriaShock { get; private set; }
    public static MelonPreferences_Entry<bool> PrefNpcBloodEnabled { get; private set; }
    public static MelonPreferences_Entry<bool> PrefHideVanillaBlood { get; private set; }

    // Fast cached runtime values (avoids dictionary lookups per frame)
    public static bool IsEnabled { get; private set; } = true;
    public static RagdollBinding Binding { get; private set; } = RagdollBinding.THUMBSTICK_PRESS;
    public static RagdollHand Hand { get; private set; } = RagdollHand.RIGHT_HAND;
    public static RagdollMode Mode { get; private set; } = RagdollMode.LIMP;

    public static bool RealisticStumble { get; private set; } = true;
    public static float StumbleDuration { get; private set; } = 2.0f;
    public static bool LocationalInjuries { get; private set; } = true;
    public static float ChestHoldDuration { get; private set; } = 5.0f;
    public static bool DetachHandsOnChestShot { get; private set; } = true;
    public static bool HeadshotStiffening { get; private set; } = true;

    public static bool BloodEnabled { get; private set; } = true;
    public static bool ArterialPulses { get; private set; } = true;
    public static bool ExitWounds { get; private set; } = true;
    public static bool BloodDrips { get; private set; } = true;
    public static bool WallDripRuns { get; private set; } = true;
    public static bool BloodDragTrails { get; private set; } = true;

    public static bool ScreenBloodOverlay { get; private set; } = true;
    public static bool BleedOutSystem { get; private set; } = true;
    public static bool ControllerHaptics { get; private set; } = true;
    public static bool ImpactBlackout { get; private set; } = true;
    public static bool DirectionalDive { get; private set; } = true;
    public static bool DoublePressStandUp { get; private set; }

    public static bool EuphoriaEnabled { get; private set; } = true;
    public static bool EuphoriaFlinch { get; private set; } = true;
    public static bool EuphoriaCatchFall { get; private set; } = true;
    public static bool EuphoriaHighFall { get; private set; } = true;
    public static bool EuphoriaWrithe { get; private set; } = true;
    public static bool EuphoriaRecovery { get; private set; } = true;
    public static bool EuphoriaShock { get; private set; } = true;
    public static bool EuphoriaAnimatorClips { get; private set; } = true;
    public static bool KeepHandsActiveInRagdoll { get; private set; } = true;
    public static bool RagdollReloadAssist { get; private set; } = true;
    public static bool RagdollMoveControl { get; private set; } = true;
    public static bool ImprovedRagdollPhysics { get; private set; } = true;

    public static bool NpcEuphoriaEnabled { get; private set; } = true;
    public static bool NpcEuphoriaStumble { get; private set; } = true;
    public static bool NpcEuphoriaFlinch { get; private set; } = true;
    public static bool NpcEuphoriaCatchFall { get; private set; } = true;
    public static bool NpcEuphoriaWrithe { get; private set; } = true;
    public static bool NpcEuphoriaShock { get; private set; } = true;
    public static bool NpcBloodEnabled { get; private set; } = true;
    public static bool HideVanillaBlood { get; private set; }

    // BoneMenu handles for sync on PreferencesLoaded
    private static BoolElement _enabledEl;
    private static EnumElement _bindingEl;
    private static EnumElement _handEl;
    private static EnumElement _modeEl;
    private static BoolElement _stumbleEl;
    private static FloatElement _stumbleDurEl;
    private static BoolElement _injuriesEl;
    private static FloatElement _chestHoldEl;
    private static BoolElement _detachHandsEl;
    private static BoolElement _headStiffEl;
    private static BoolElement _bloodEl;
    private static BoolElement _arterialEl;
    private static BoolElement _exitWoundsEl;
    private static BoolElement _dripsEl;
    private static BoolElement _wallRunsEl;
    private static BoolElement _dragTrailsEl;
    private static BoolElement _screenBloodEl;
    private static BoolElement _bleedOutEl;
    private static BoolElement _hapticsEl;
    private static BoolElement _blackoutEl;
    private static BoolElement _diveEl;
    private static BoolElement _doubleStandEl;
    private static BoolElement _euphoriaEl;
    private static BoolElement _euphoriaFlinchEl;
    private static BoolElement _euphoriaCatchEl;
    private static BoolElement _euphoriaHighFallEl;
    private static BoolElement _euphoriaWritheEl;
    private static BoolElement _euphoriaRecoveryEl;
    private static BoolElement _euphoriaShockEl;
    private static BoolElement _euphoriaAnimEl;
    private static BoolElement _handsActiveEl;
    private static BoolElement _reloadAssistEl;
    private static BoolElement _ragdollMoveEl;
    private static BoolElement _improvedRagdollEl;
    private static BoolElement _npcEuphoriaEl;
    private static BoolElement _npcStumbleEl;
    private static BoolElement _npcFlinchEl;
    private static BoolElement _npcCatchFallEl;
    private static BoolElement _npcWritheEl;
    private static BoolElement _npcShockEl;
    private static BoolElement _npcBloodEl;
    private static BoolElement _hideVanillaBloodEl;

    public static void SetupPreferences()
    {
        Category = MelonPreferences.CreateCategory(CategoryName);

        PrefEnabled = Category.CreateEntry("IsEnabled", true);
        PrefBinding = Category.CreateEntry("Binding", RagdollBinding.THUMBSTICK_PRESS);
        PrefHand = Category.CreateEntry("Hand", RagdollHand.RIGHT_HAND);
        PrefMode = Category.CreateEntry("Mode", RagdollMode.LIMP);

        PrefRealisticStumble = Category.CreateEntry("RealisticStumble", true);
        PrefStumbleDuration = Category.CreateEntry("StumbleDurationSeconds", 2.0f);
        PrefLocationalInjuries = Category.CreateEntry("LocationalInjuries", true);
        PrefChestHoldDuration = Category.CreateEntry("ChestHoldDurationSeconds", 5.0f);
        PrefDetachHandsOnChestShot = Category.CreateEntry("DetachHandsOnChestShot", true);
        PrefHeadshotStiffening = Category.CreateEntry("HeadshotStiffening", true);

        PrefBloodEnabled = Category.CreateEntry("BloodEnabled", true);
        PrefArterialPulses = Category.CreateEntry("ArterialPulses", true);
        PrefExitWounds = Category.CreateEntry("ExitWounds", true);
        PrefBloodDrips = Category.CreateEntry("BloodDrips", true);
        PrefWallDripRuns = Category.CreateEntry("WallDripRuns", true);
        PrefBloodDragTrails = Category.CreateEntry("BloodDragTrails", true);

        PrefScreenBloodOverlay = Category.CreateEntry("ScreenBloodOverlay", true);
        PrefBleedOutSystem = Category.CreateEntry("BleedOutSystem", true);
        PrefControllerHaptics = Category.CreateEntry("ControllerHaptics", true);
        PrefImpactBlackout = Category.CreateEntry("ImpactBlackout", true);
        PrefDirectionalDive = Category.CreateEntry("DirectionalDive", true);
        PrefDoublePressStandUp = Category.CreateEntry("DoublePressStandUp", false);

        PrefEuphoriaEnabled = Category.CreateEntry("EuphoriaEnabled", true);
        PrefEuphoriaFlinch = Category.CreateEntry("EuphoriaFlinch", true);
        PrefEuphoriaCatchFall = Category.CreateEntry("EuphoriaCatchFall", true);
        PrefEuphoriaHighFall = Category.CreateEntry("EuphoriaHighFall", true);
        PrefEuphoriaWrithe = Category.CreateEntry("EuphoriaWrithe", true);
        PrefEuphoriaRecovery = Category.CreateEntry("EuphoriaRecovery", true);
        PrefEuphoriaShock = Category.CreateEntry("EuphoriaShock", true);
        PrefEuphoriaAnimatorClips = Category.CreateEntry("EuphoriaAnimatorClips", true);
        PrefKeepHandsActiveInRagdoll = Category.CreateEntry("KeepHandsActiveInRagdoll", true);
        PrefRagdollReloadAssist = Category.CreateEntry("RagdollReloadAssist", true);
        PrefRagdollMoveControl = Category.CreateEntry("RagdollMoveControl", true);
        PrefImprovedRagdollPhysics = Category.CreateEntry("ImprovedRagdollPhysics", true);

        PrefNpcEuphoriaEnabled = Category.CreateEntry("NpcEuphoriaEnabled", true);
        PrefNpcEuphoriaStumble = Category.CreateEntry("NpcEuphoriaStumble", true);
        PrefNpcEuphoriaFlinch = Category.CreateEntry("NpcEuphoriaFlinch", true);
        PrefNpcEuphoriaCatchFall = Category.CreateEntry("NpcEuphoriaCatchFall", true);
        PrefNpcEuphoriaWrithe = Category.CreateEntry("NpcEuphoriaWrithe", true);
        PrefNpcEuphoriaShock = Category.CreateEntry("NpcEuphoriaShock", true);
        PrefNpcBloodEnabled = Category.CreateEntry("NpcBloodEnabled", true);
        PrefHideVanillaBlood = Category.CreateEntry("HideVanillaBlood", false);

        SyncFromPreferences();
        _setupComplete = true;
    }

    public static void SetupBoneMenu()
    {
        Page root = Page.Root.CreatePage(CategoryName, Color.red);

        _enabledEl = root.CreateBool("Enabled", Color.yellow, IsEnabled, v => Save(PrefEnabled, v, x => IsEnabled = x));
        _bindingEl = root.CreateEnum("Binding", Color.white, Binding, v => SaveEnum(PrefBinding, v, x => Binding = x));
        _handEl = root.CreateEnum("Hand", Color.green, Hand, v => SaveEnum(PrefHand, v, x => Hand = x));
        _modeEl = root.CreateEnum("Fall Mode", Color.cyan, Mode, v => SaveEnum(PrefMode, v, x => Mode = x));
        _handsActiveEl = root.CreateBool("Keep Hands Free (Limp)", Color.green, KeepHandsActiveInRagdoll, v => Save(PrefKeepHandsActiveInRagdoll, v, x => KeepHandsActiveInRagdoll = x));
        _reloadAssistEl = root.CreateBool("Reload While Ragdolled", Color.cyan, RagdollReloadAssist, v => Save(PrefRagdollReloadAssist, v, x => RagdollReloadAssist = x));
        _ragdollMoveEl = root.CreateBool("Stick Steer Stumble/Crawl", Color.white, RagdollMoveControl, v => Save(PrefRagdollMoveControl, v, x => RagdollMoveControl = x));
        _improvedRagdollEl = root.CreateBool("Enhanced Ragdoll Weight", Color.yellow, ImprovedRagdollPhysics, v => Save(PrefImprovedRagdollPhysics, v, x => ImprovedRagdollPhysics = x));

        Page euphoriaPage = root.CreatePage("Euphoria Physics", new Color(0.35f, 0.85f, 1.0f));
        _euphoriaEl = euphoriaPage.CreateBool("Euphoria Enabled", Color.yellow, EuphoriaEnabled, v => Save(PrefEuphoriaEnabled, v, x => EuphoriaEnabled = x));
        _euphoriaAnimEl = euphoriaPage.CreateBool("Unity Animator Clips", Color.green, EuphoriaAnimatorClips, v => Save(PrefEuphoriaAnimatorClips, v, x => EuphoriaAnimatorClips = x));
        _euphoriaFlinchEl = euphoriaPage.CreateBool("Directional Flinch", Color.white, EuphoriaFlinch, v => Save(PrefEuphoriaFlinch, v, x => EuphoriaFlinch = x));
        _euphoriaRecoveryEl = euphoriaPage.CreateBool("Stagger Auto-Recovery", new Color(0.55f, 1f, 0.55f), EuphoriaRecovery, v => Save(PrefEuphoriaRecovery, v, x => EuphoriaRecovery = x));
        _euphoriaCatchEl = euphoriaPage.CreateBool("Catch Fall & Brace", Color.cyan, EuphoriaCatchFall, v => Save(PrefEuphoriaCatchFall, v, x => EuphoriaCatchFall = x));
        _euphoriaHighFallEl = euphoriaPage.CreateBool("High Fall & Ledge Reach", new Color(0.65f, 0.85f, 1f), EuphoriaHighFall, v => Save(PrefEuphoriaHighFall, v, x => EuphoriaHighFall = x));
        _euphoriaWritheEl = euphoriaPage.CreateBool("Downed Body Writhe", new Color(1f, 0.55f, 0.35f), EuphoriaWrithe, v => Save(PrefEuphoriaWrithe, v, x => EuphoriaWrithe = x));
        _euphoriaShockEl = euphoriaPage.CreateBool("Shock / Taser Spasm", new Color(0.45f, 0.85f, 1f), EuphoriaShock, v => Save(PrefEuphoriaShock, v, x => EuphoriaShock = x));
        euphoriaPage.CreateFunction("Test Shock Spasm", new Color(0.4f, 0.9f, 1f), RagdollPlayerMod.TriggerTestShock);

        Page npcPage = root.CreatePage("NPC Euphoria", new Color(1.0f, 0.65f, 0.25f));
        _npcEuphoriaEl = npcPage.CreateBool("NPC Euphoria Enabled", Color.yellow, NpcEuphoriaEnabled, v => Save(PrefNpcEuphoriaEnabled, v, x => NpcEuphoriaEnabled = x));
        _npcStumbleEl = npcPage.CreateBool("NPC Balance & Stumble", Color.green, NpcEuphoriaStumble, v => Save(PrefNpcEuphoriaStumble, v, x => NpcEuphoriaStumble = x));
        _npcFlinchEl = npcPage.CreateBool("NPC Hit Flinch & Clutch", Color.white, NpcEuphoriaFlinch, v => Save(PrefNpcEuphoriaFlinch, v, x => NpcEuphoriaFlinch = x));
        _npcCatchFallEl = npcPage.CreateBool("NPC Catch Fall & Brace", Color.cyan, NpcEuphoriaCatchFall, v => Save(PrefNpcEuphoriaCatchFall, v, x => NpcEuphoriaCatchFall = x));
        _npcWritheEl = npcPage.CreateBool("NPC Downed Body Writhe", new Color(1f, 0.55f, 0.35f), NpcEuphoriaWrithe, v => Save(PrefNpcEuphoriaWrithe, v, x => NpcEuphoriaWrithe = x));
        _npcShockEl = npcPage.CreateBool("NPC Shock Spasm", new Color(0.45f, 0.85f, 1f), NpcEuphoriaShock, v => Save(PrefNpcEuphoriaShock, v, x => NpcEuphoriaShock = x));
        _npcBloodEl = npcPage.CreateBool("NPC Optimized Blood", Color.red, NpcBloodEnabled, v => Save(PrefNpcBloodEnabled, v, x => NpcBloodEnabled = x));

        Page stumblePage = root.CreatePage("Stumble & Injuries", new Color(1f, 0.55f, 0.2f));
        _stumbleEl = stumblePage.CreateBool("Procedural IK Stumble", Color.yellow, RealisticStumble, v => Save(PrefRealisticStumble, v, x => RealisticStumble = x));
        _stumbleDurEl = stumblePage.CreateFloat("Stumble Time (s)", Color.white, StumbleDuration, 0.25f, 0.5f, 4.0f, v => Save(PrefStumbleDuration, v, x => StumbleDuration = x));
        _injuriesEl = stumblePage.CreateBool("Locational Injuries", Color.yellow, LocationalInjuries, v => Save(PrefLocationalInjuries, v, x => LocationalInjuries = x));
        _chestHoldEl = stumblePage.CreateFloat("Chest Clutch Time (s)", Color.white, ChestHoldDuration, 0.5f, 1.0f, 10.0f, v => Save(PrefChestHoldDuration, v, x => ChestHoldDuration = x));
        _detachHandsEl = stumblePage.CreateBool("Drop Items on Chest Shot", Color.white, DetachHandsOnChestShot, v => Save(PrefDetachHandsOnChestShot, v, x => DetachHandsOnChestShot = x));
        _headStiffEl = stumblePage.CreateBool("Headshot Curl & Stiffen", Color.red, HeadshotStiffening, v => Save(PrefHeadshotStiffening, v, x => HeadshotStiffening = x));
        stumblePage.CreateFunction("Heal All Injuries", Color.green, RagdollPlayerMod.HealPlayerInjuries);

        Page bloodPage = root.CreatePage("Procedural Blood", new Color(0.85f, 0.1f, 0.12f));
        _bloodEl = bloodPage.CreateBool("Blood Enabled", Color.red, BloodEnabled, v => Save(PrefBloodEnabled, v, x => BloodEnabled = x));
        _arterialEl = bloodPage.CreateBool("Arterial Pulses", new Color(1f, 0.15f, 0.15f), ArterialPulses, v => Save(PrefArterialPulses, v, x => ArterialPulses = x));
        _exitWoundsEl = bloodPage.CreateBool("Exit Wounds", new Color(0.95f, 0.25f, 0.2f), ExitWounds, v => Save(PrefExitWounds, v, x => ExitWounds = x));
        _dripsEl = bloodPage.CreateBool("Dripping Wounds", new Color(0.9f, 0.35f, 0.3f), BloodDrips, v => Save(PrefBloodDrips, v, x => BloodDrips = x));
        _wallRunsEl = bloodPage.CreateBool("Wall Drip Runs", new Color(0.8f, 0.22f, 0.22f), WallDripRuns, v => Save(PrefWallDripRuns, v, x => WallDripRuns = x));
        _dragTrailsEl = bloodPage.CreateBool("Blood Drag Trails", new Color(0.75f, 0.14f, 0.14f), BloodDragTrails, v => Save(PrefBloodDragTrails, v, x => BloodDragTrails = x));
        _hideVanillaBloodEl = bloodPage.CreateBool("Hide Stock BONELAB Blood", Color.white, HideVanillaBlood, v => Save(PrefHideVanillaBlood, v, x => HideVanillaBlood = x));
        bloodPage.CreateFunction("Clear Blood Pools", Color.yellow, BloodSystem.ClearAll);

        Page traumaPage = root.CreatePage("Trauma & VR FX", new Color(0.95f, 0.25f, 0.45f));
        _screenBloodEl = traumaPage.CreateBool("Screen Blood Overlay", Color.red, ScreenBloodOverlay, v => Save(PrefScreenBloodOverlay, v, x => ScreenBloodOverlay = x));
        _bleedOutEl = traumaPage.CreateBool("Bleed-Out System", new Color(0.9f, 0.2f, 0.2f), BleedOutSystem, v => Save(PrefBleedOutSystem, v, x => BleedOutSystem = x));
        _blackoutEl = traumaPage.CreateBool("Impact Blackout Flash", Color.white, ImpactBlackout, v => Save(PrefImpactBlackout, v, x => ImpactBlackout = x));
        _hapticsEl = traumaPage.CreateBool("Controller Haptics", Color.cyan, ControllerHaptics, v => Save(PrefControllerHaptics, v, x => ControllerHaptics = x));
        _diveEl = traumaPage.CreateBool("Directional Dive Fall", new Color(1f, 0.7f, 0.2f), DirectionalDive, v => Save(PrefDirectionalDive, v, x => DirectionalDive = x));
        _doubleStandEl = traumaPage.CreateBool("Double-Press Stand Up", Color.yellow, DoublePressStandUp, v => Save(PrefDoublePressStandUp, v, x => DoublePressStandUp = x));
        traumaPage.CreateFunction("Heal & Stop Bleeding", Color.green, RagdollPlayerMod.HealPlayerInjuries);
    }

    public static void OnPreferencesLoaded()
    {
        if (!_setupComplete)
            return;

        SyncFromPreferences();

        if (_enabledEl != null) _enabledEl.Value = IsEnabled;
        if (_bindingEl != null) _bindingEl.Value = Binding;
        if (_handEl != null) _handEl.Value = Hand;
        if (_modeEl != null) _modeEl.Value = Mode;
        if (_stumbleEl != null) _stumbleEl.Value = RealisticStumble;
        if (_stumbleDurEl != null) _stumbleDurEl.Value = StumbleDuration;
        if (_injuriesEl != null) _injuriesEl.Value = LocationalInjuries;
        if (_chestHoldEl != null) _chestHoldEl.Value = ChestHoldDuration;
        if (_detachHandsEl != null) _detachHandsEl.Value = DetachHandsOnChestShot;
        if (_headStiffEl != null) _headStiffEl.Value = HeadshotStiffening;
        if (_bloodEl != null) _bloodEl.Value = BloodEnabled;
        if (_arterialEl != null) _arterialEl.Value = ArterialPulses;
        if (_exitWoundsEl != null) _exitWoundsEl.Value = ExitWounds;
        if (_dripsEl != null) _dripsEl.Value = BloodDrips;
        if (_wallRunsEl != null) _wallRunsEl.Value = WallDripRuns;
        if (_dragTrailsEl != null) _dragTrailsEl.Value = BloodDragTrails;
        if (_screenBloodEl != null) _screenBloodEl.Value = ScreenBloodOverlay;
        if (_bleedOutEl != null) _bleedOutEl.Value = BleedOutSystem;
        if (_hapticsEl != null) _hapticsEl.Value = ControllerHaptics;
        if (_blackoutEl != null) _blackoutEl.Value = ImpactBlackout;
        if (_diveEl != null) _diveEl.Value = DirectionalDive;
        if (_doubleStandEl != null) _doubleStandEl.Value = DoublePressStandUp;
        if (_euphoriaEl != null) _euphoriaEl.Value = EuphoriaEnabled;
        if (_euphoriaFlinchEl != null) _euphoriaFlinchEl.Value = EuphoriaFlinch;
        if (_euphoriaCatchEl != null) _euphoriaCatchEl.Value = EuphoriaCatchFall;
        if (_euphoriaHighFallEl != null) _euphoriaHighFallEl.Value = EuphoriaHighFall;
        if (_euphoriaWritheEl != null) _euphoriaWritheEl.Value = EuphoriaWrithe;
        if (_euphoriaRecoveryEl != null) _euphoriaRecoveryEl.Value = EuphoriaRecovery;
        if (_euphoriaShockEl != null) _euphoriaShockEl.Value = EuphoriaShock;
        if (_euphoriaAnimEl != null) _euphoriaAnimEl.Value = EuphoriaAnimatorClips;
        if (_handsActiveEl != null) _handsActiveEl.Value = KeepHandsActiveInRagdoll;
        if (_reloadAssistEl != null) _reloadAssistEl.Value = RagdollReloadAssist;
        if (_ragdollMoveEl != null) _ragdollMoveEl.Value = RagdollMoveControl;
        if (_improvedRagdollEl != null) _improvedRagdollEl.Value = ImprovedRagdollPhysics;
        if (_npcEuphoriaEl != null) _npcEuphoriaEl.Value = NpcEuphoriaEnabled;
        if (_npcStumbleEl != null) _npcStumbleEl.Value = NpcEuphoriaStumble;
        if (_npcFlinchEl != null) _npcFlinchEl.Value = NpcEuphoriaFlinch;
        if (_npcCatchFallEl != null) _npcCatchFallEl.Value = NpcEuphoriaCatchFall;
        if (_npcWritheEl != null) _npcWritheEl.Value = NpcEuphoriaWrithe;
        if (_npcShockEl != null) _npcShockEl.Value = NpcEuphoriaShock;
        if (_npcBloodEl != null) _npcBloodEl.Value = NpcBloodEnabled;
        if (_hideVanillaBloodEl != null) _hideVanillaBloodEl.Value = HideVanillaBlood;
    }

    private static void SyncFromPreferences()
    {
        IsEnabled = PrefEnabled.Value;
        Binding = PrefBinding.Value;
        Hand = PrefHand.Value;
        Mode = PrefMode.Value;

        RealisticStumble = PrefRealisticStumble.Value;
        StumbleDuration = Mathf.Clamp(PrefStumbleDuration.Value, 0.5f, 4.0f);
        LocationalInjuries = PrefLocationalInjuries.Value;
        ChestHoldDuration = Mathf.Clamp(PrefChestHoldDuration.Value, 1.0f, 10.0f);
        DetachHandsOnChestShot = PrefDetachHandsOnChestShot.Value;
        HeadshotStiffening = PrefHeadshotStiffening.Value;

        BloodEnabled = PrefBloodEnabled.Value;
        ArterialPulses = PrefArterialPulses.Value;
        ExitWounds = PrefExitWounds.Value;
        BloodDrips = PrefBloodDrips.Value;
        WallDripRuns = PrefWallDripRuns.Value;
        BloodDragTrails = PrefBloodDragTrails.Value;

        ScreenBloodOverlay = PrefScreenBloodOverlay.Value;
        BleedOutSystem = PrefBleedOutSystem.Value;
        ControllerHaptics = PrefControllerHaptics.Value;
        ImpactBlackout = PrefImpactBlackout.Value;
        DirectionalDive = PrefDirectionalDive.Value;
        DoublePressStandUp = PrefDoublePressStandUp.Value;

        EuphoriaEnabled = PrefEuphoriaEnabled.Value;
        EuphoriaFlinch = PrefEuphoriaFlinch.Value;
        EuphoriaCatchFall = PrefEuphoriaCatchFall.Value;
        EuphoriaHighFall = PrefEuphoriaHighFall.Value;
        EuphoriaWrithe = PrefEuphoriaWrithe.Value;
        EuphoriaRecovery = PrefEuphoriaRecovery.Value;
        EuphoriaShock = PrefEuphoriaShock.Value;
        EuphoriaAnimatorClips = PrefEuphoriaAnimatorClips.Value;
        KeepHandsActiveInRagdoll = PrefKeepHandsActiveInRagdoll.Value;
        RagdollReloadAssist = PrefRagdollReloadAssist.Value;
        RagdollMoveControl = PrefRagdollMoveControl.Value;
        ImprovedRagdollPhysics = PrefImprovedRagdollPhysics.Value;

        NpcEuphoriaEnabled = PrefNpcEuphoriaEnabled.Value;
        NpcEuphoriaStumble = PrefNpcEuphoriaStumble.Value;
        NpcEuphoriaFlinch = PrefNpcEuphoriaFlinch.Value;
        NpcEuphoriaCatchFall = PrefNpcEuphoriaCatchFall.Value;
        NpcEuphoriaWrithe = PrefNpcEuphoriaWrithe.Value;
        NpcEuphoriaShock = PrefNpcEuphoriaShock.Value;
        NpcBloodEnabled = PrefNpcBloodEnabled.Value;
        HideVanillaBlood = PrefHideVanillaBlood.Value;
    }

    private static void Save<T>(MelonPreferences_Entry<T> entry, T value, Action<T> setter)
    {
        setter(value);
        entry.Value = value;
        Category.SaveToFile(false);
    }

    private static void SaveEnum<TEnum>(MelonPreferences_Entry<TEnum> entry, Enum value, Action<TEnum> setter)
        where TEnum : struct, Enum
    {
        TEnum typed = (TEnum)value;
        setter(typed);
        entry.Value = typed;
        Category.SaveToFile(false);
    }
}
