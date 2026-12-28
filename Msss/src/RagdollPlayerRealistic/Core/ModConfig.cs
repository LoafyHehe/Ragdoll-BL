using System;
using BoneLib.BoneMenu;
using MelonLoader;
using UnityEngine;
using Page = BoneLib.BoneMenu.Page;

namespace RagdollPlayerRealistic;

public static class ModConfig
{
    private const string CategoryName = "Ragdoll Player Realistic";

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

    // Procedural blood prefs
    public static MelonPreferences_Entry<bool> PrefBloodEnabled { get; private set; }
    public static MelonPreferences_Entry<bool> PrefArterialPulses { get; private set; }
    public static MelonPreferences_Entry<bool> PrefExitWounds { get; private set; }
    public static MelonPreferences_Entry<bool> PrefBloodDrips { get; private set; }
    public static MelonPreferences_Entry<bool> PrefWallDripRuns { get; private set; }
    public static MelonPreferences_Entry<PerformancePreset> PrefPerfPreset { get; private set; }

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
    public static PerformancePreset PerfPreset { get; private set; } = PerformancePreset.QUEST_STANDALONE;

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
    private static EnumElement _perfEl;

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
        PrefPerfPreset = Category.CreateEntry("PerformancePreset", PerformancePreset.QUEST_STANDALONE);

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

        Page stumblePage = root.CreatePage("Stumble & Injuries", new Color(1f, 0.55f, 0.2f));
        _stumbleEl = stumblePage.CreateBool("2s Backward Stumble", Color.yellow, RealisticStumble, v => Save(PrefRealisticStumble, v, x => RealisticStumble = x));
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
        _perfEl = bloodPage.CreateEnum("Perf Preset", Color.cyan, PerfPreset, v =>
        {
            SaveEnum(PrefPerfPreset, v, x => PerfPreset = x);
            BloodSystem.ApplyPerformancePreset(PerfPreset);
        });
        bloodPage.CreateFunction("Clear Blood Pools", Color.yellow, BloodSystem.ClearAll);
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
        if (_perfEl != null) _perfEl.Value = PerfPreset;

        BloodSystem.ApplyPerformancePreset(PerfPreset);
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
        PerfPreset = PrefPerfPreset.Value;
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
