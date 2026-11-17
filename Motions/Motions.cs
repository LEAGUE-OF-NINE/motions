using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using Il2CppSystem.IO;
using Lethe.EnumInjections;
using Lethe.Patches;
using Lethe.EnumInjections;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Timeline;
using CustomBuffs = Lethe.Patches.CustomBuffs;

namespace Motions;

/// <summary>
/// Harmony patches that orchestrate the custom motion system.
/// All business logic is delegated to <see cref="MotionData"/>,
/// <see cref="CueExtractor"/>, and <see cref="MotionInjector"/>.
/// </summary>
public class Motions
{
    public static void Setup(Harmony harmony)
    {
        ClassInjector.RegisterTypeInIl2Cpp<SidecarSyncBehavior>();
        ClassInjector.RegisterTypeInIl2Cpp<MoveEnemyMarker>();
        ClassInjector.RegisterTypeInIl2Cpp<PropRig>();
        ClassInjector.RegisterTypeInIl2Cpp<PropWorldDriver>();
        harmony.PatchAll(typeof(Motions));
    }

    // ---- Bundle loading / unloading ---------------------------------------

    /// <summary>
    /// Loads one bundle, or logs why it could not be loaded. Unity identifies a loaded bundle by
    /// the serialized-file id baked in at build time (CAB-&lt;hash of the AssetBundle NAME&gt;), not by
    /// file path - so two mods that both built a bundle named "motione" collide and the second
    /// LoadFromFile silently returns null. Nothing at runtime can rename a CAB; the only fix is a
    /// unique AssetBundle name at build time, so this at least says so instead of NREing.
    /// </summary>
    static AssetBundle LoadBundle(string bundlePath)
    {
        var bundle = AssetBundle.LoadFromFile(bundlePath, 0);
        if (bundle == null)
            Logger.LogError(
                $"Could not load '{bundlePath}'. Another loaded mod almost certainly ships an " +
                "AssetBundle built under the same name. Open that mod's Unity project, give the " +
                "bundle a unique name (prefix it with the mod, e.g. 'yourmod_ishmael'), and " +
                "rebuild - renaming the .bundle FILE does not help, the id comes from the name " +
                "set in the Unity inspector.");
        return bundle;
    }

    [HarmonyPatch(typeof(GlobalGameManager), nameof(GlobalGameManager.LoadScene))]
    [HarmonyPrefix]
    public static void LoadScene(SCENE_STATE state, DelegateEvent onLoadScene)
    {
        if (state != SCENE_STATE.Battle)
        {
            MotionData.UnloadAll();
            return;
        }

        foreach (var modDir in Directory.GetDirectories(Plugin.modsPath.FullPath))
        {
            string modName = Path.GetFileName(modDir);
            if (modName.StartsWith("DISABLED_") || modName.StartsWith("FULLDISABLED_"))
            {
                Logger.LogInfo($"Skipping {modDir} due to it being disabled.");
                continue;
            }

            LoadMod(modDir);
        }
    }

    /// <summary>Everything one enabled mod folder contributes: its brand-new appearances, then its
    /// overrides of existing ones.</summary>
    static void LoadMod(string modDir)
    {
        // Registered BEFORE custom_motions: a mod may define only motion_appearances/, and
        // returning early on a missing custom_motions/ would skip it - which surfaces much later
        // and far away as "No registered base".
        RegisterNewAppearances(Path.Combine(modDir, "motion_appearances"));

        var motionsRoot = Path.Combine(modDir, "custom_motions");
        if (!Directory.Exists(motionsRoot)) return;

        foreach (var charDir in Directory.GetDirectories(motionsRoot))
        {
            // The three reserved names hold bundles for the dashboard, the screen border and buff
            // effects rather than a character. The editor mirrors this list as RESERVED in fs.ts.
            if (LoadReservedFolder(charDir)) continue;

            RegisterCharacterFolder(charDir, Path.GetFileName(charDir));
        }
    }

    /// <summary>Brand-new appearances, rather than overrides of existing ones: each folder under
    /// motion_appearances/ registers as <c>!motions_&lt;folder&gt;</c>, cloning the donor its
    /// appearance.json names.</summary>
    static void RegisterNewAppearances(string appearancesRoot)
    {
        if (!Directory.Exists(appearancesRoot)) return;

        foreach (var appDir in Directory.GetDirectories(appearancesRoot))
        {
            string folderName = Path.GetFileName(appDir);

            // Lethe truncates any ID containing "Appearance" (Lethe/Patches/Skin.cs), so such a
            // name would silently resolve to the wrong appearance later.
            if (folderName.Contains("Appearance"))
            {
                Logger.LogError($"[Appearance] Folder '{folderName}' cannot contain " +
                                "\"Appearance\" in its name. Rename it.");
                continue;
            }

            // ReadBase never returns null - a folder of PNGs and nothing else is a valid mod, and
            // it falls back to a default donor rather than failing.
            string donor = AppearanceRegistry.ReadBase(appDir);
            string customID = AppearanceRegistry.Prefix + folderName;
            MotionData.CustomAppearanceBases[customID] = donor;
            RegisterCharacterFolder(appDir, customID);

            Logger.LogWarning($"[Appearance] Registered '{customID}' cloning '{donor}'.");
        }
    }

    /// <summary>Handles the three folders under custom_motions/ that hold bundles rather than a
    /// character. Returns true when <paramref name="charDir"/> was one of them and has been dealt
    /// with, so the caller knows not to register it as a character.</summary>
    static bool LoadReservedFolder(string charDir)
    {
        if (charDir.Contains("DASHBOARD"))
        {
            LoadNamedBundles(charDir, MotionData.DashboardAssets, "dashboard", trimExtension: false);
            return true;
        }

        if (charDir.Contains("CUSTOMSCREEN"))
        {
            LoadNamedBundles(charDir, MotionData.ScreenBorderAssets, "screeneffect", trimExtension: true);
            return true;
        }

        if (charDir.Contains("PRODUCE"))
        {
            LoadNamedBundles(charDir, MotionData.produceAssets, "produce", trimExtension: true);
            return true;
        }

        if (charDir.Contains("MOTIONBUFF_"))
        {
            LoadBuffBundles(charDir);
            return true;
        }

        return false;
    }

    /// <summary>Loads every bundle under <paramref name="charDir"/> into a name-keyed store, one
    /// bundle per name. A same-named bundle dropped in without unloading it leaks past UnloadAll,
    /// and the next battle then rejects the file as already loaded - so the loser is unloaded here.
    /// <paramref name="trimExtension"/> is the one thing the two stores disagree on.</summary>
    static void LoadNamedBundles(string charDir, Dictionary<string, AssetBundle> into, string label,
                                 bool trimExtension)
    {
        foreach (var bundlePath in Directory.GetFiles(charDir, "*.bundle", SearchOption.AllDirectories))
        {
            var bundle = LoadBundle(bundlePath);
            if (bundle == null) continue;

            string assetName = trimExtension ? bundle.GetName().GetBefore(".bundle") : bundle.GetName();

            if (into.ContainsKey(assetName))
            {
                Logger.LogError($"Two {label} bundles are named '{assetName}'. " +
                                $"Ignoring {bundlePath} - rename one and rebuild.");
                bundle.Unload(false);
                continue;
            }

            into.Add(assetName, bundle);
            Logger.LogWarning($"Loaded bundle {bundle.name} for {label}");
        }
    }

    /// <summary>Buff VFX bundles, keyed by the keyword the folder name encodes
    /// (<c>MOTIONBUFF_&lt;keyword&gt;</c>). Several bundles may share one keyword, so these stack in
    /// a list rather than colliding the way the dashboard and screen stores do.</summary>
    static void LoadBuffBundles(string charDir)
    {
        string buffID = Path.GetFileName(charDir).Remove(0, "MOTIONBUFF_".Length);
        Logger.LogWarning($"Discovered directory for Buff: [{buffID}] at path: {charDir}");

        BUFF_UNIQUE_KEYWORD keyword = CustomBuffs.ParseBuffUniqueKeyword(buffID);
        Logger.LogInfo($"Resolved '{buffID}' -> {(int)keyword}");

        foreach (var bundlePath in Directory.GetFiles(charDir, "*.bundle", SearchOption.AllDirectories))
        {
            Logger.LogInfo($"Loading bundle for {buffID}: {bundlePath}");

            var bundle = LoadBundle(bundlePath);
            if (bundle == null) continue;

            if (!MotionData.LoadedBuffAssets.ContainsKey(keyword))
                MotionData.LoadedBuffAssets.Add(keyword, new List<AssetBundle>());

            MotionData.LoadedBuffAssets[keyword].Add(bundle);

            Logger.LogWarning($"Loaded motion bundle {bundle.name} for keyword {(int)keyword} ({buffID})");
        }
    }

    /// <summary>
    /// Registers one character folder: its CharacterVFX JSON, bundles, sprite motions and motion
    /// definitions. Shared by custom_motions/&lt;appearanceID&gt;/ and motion_appearances/&lt;Name&gt;/,
    /// which are structurally identical and differ only in the ID they register under.
    /// </summary>
    public static void RegisterCharacterFolder(string charDir, string appearanceID)
    {
        Logger.LogWarning($"Discovered directory for ID: [{appearanceID}] at path: {charDir}");

        // Discover CharacterVFX JSON definitions
        foreach (string characterVFXPath in Directory.GetFiles(charDir, "CharacterVFX*.json", SearchOption.AllDirectories))
        {
            Logger.LogWarning($"Discovered CharacterVFX JSON: {characterVFXPath}");

            if (!MotionData.CustomAppearanceVFX.ContainsKey(appearanceID))
                MotionData.CustomAppearanceVFX.Add(appearanceID, characterVFXPath);
        }

        // Load bundles for this character
        foreach (var bundlePath in Directory.GetFiles(charDir, "*.bundle", SearchOption.AllDirectories))
        {
            Logger.LogInfo($"Loading bundle for {appearanceID}: {bundlePath}");
            var bundle = LoadBundle(bundlePath);
            if (bundle != null)
            {
                if (!MotionData.LoadedAssets.ContainsKey(appearanceID))
                    MotionData.LoadedAssets.Add(appearanceID, new List<AssetBundle>());

                MotionData.LoadedAssets[appearanceID].Add(bundle);
                Logger.LogWarning($"Loaded motion bundle {bundle.name} for {appearanceID}!");
            }
        }

        // Bundle-free sprite motions from motions/<Motion>/
        SpriteMotionLoader.LoadCharacterFolder(charDir, appearanceID);

        // Props, from the props array in the CharacterVFX JSON discovered above.
        PropLoader.LoadCharacterProps(charDir, appearanceID);

        // Discover JSON definitions
        foreach (var detailObj in Enum.GetValues(typeof(MOTION_DETAIL)))
        {
            MOTION_DETAIL detail = (MOTION_DETAIL)detailObj;
            string skillName = detail.ToString();
            var jsonPath = Path.Combine(charDir, $"{skillName}.json");
            if (File.Exists(jsonPath))
            {
                if (!MotionData.CustomMotionDefinitions.ContainsKey(appearanceID))
                    MotionData.CustomMotionDefinitions.Add(appearanceID, new Dictionary<MOTION_DETAIL, string>());

                if (!MotionData.CustomMotionDefinitions[appearanceID].ContainsKey(detail))
                {
                    MotionData.CustomMotionDefinitions[appearanceID].Add(detail, jsonPath);
                    Logger.LogInfo($"Discovered motion definition: {appearanceID} -> {skillName} -> {jsonPath}");
                }
            }
        }
    }

    [HarmonyPatch(typeof(StageController), nameof(StageController.EndStage))]
    [HarmonyPrefix]
    public static void UnloadBundlesOnStageEnd()
    {
        MotionData.UnloadAll();
    }

    // ---- Custom appearance creation ---------------------------------------

    /// <summary>
    /// Prefixes Lethe's own resolver rather than SDCharacterSkinUtil.CreateSkin, which Lethe already
    /// prefixes - two plugins on one method is an ordering problem waiting to happen. A "!motions_" ID
    /// would otherwise fall through to three failed Addressables lookups and return null.
    /// </summary>
    [HarmonyPatch(typeof(Lethe.Patches.Skin), nameof(Lethe.Patches.Skin.CreateSkinForModel))]
    [HarmonyPrefix]
    public static bool CreateSkinForModel(BattleUnitView view, string appearanceID, Transform parent,
                                          ref SD.CharacterAppearance __result)
    {
        if (string.IsNullOrEmpty(appearanceID) || !appearanceID.StartsWith(AppearanceRegistry.Prefix))
            return true;   // not ours - let Lethe handle it

        __result = AppearanceFactory.Create(view, appearanceID, parent);
        return false;
    }

    // ---- OnNotify hook (MoveEnemy workaround) -----------------------------

    [HarmonyPatch(typeof(CharacterApperacneResiver), nameof(CharacterApperacneResiver.OnNotify))]
    [HarmonyPrefix]
    private static void OnNotify(CharacterApperacneResiver __instance, Playable origin, INotification noti, Il2CppSystem.Object obj)
    {
        try
        {
            if (noti == null) return;

            var tweenRel = noti.TryCast<SkillGiveTiming_TweenMove_Relative>();
            if (tweenRel != null && tweenRel.moveInfo != null)
            {
                if (tweenRel.name == "MoveEnemy")
                {
                    var targets = __instance._appearance.GetView().GetCurrentSkillViewer().GetCurrentTargets();
                    foreach (var target in targets)
                    {
                        target.transform.position = tweenRel.moveInfo.movePos;
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Error in OnNotify hook: {ex}");
        }
    }

    // ---- Motion injection -------------------------------------------------

    [HarmonyPatch(typeof(SD.CharacterAppearance), nameof(SD.CharacterAppearance.Initialize))]
    [HarmonyPostfix]
    private static void Initialize(SD.CharacterAppearance __instance, BattleUnitView unitView)
    {
        string appearanceID = unitView?._unitModel?.GetAppearanceID() ?? __instance.charInfo.appearanceID;
        Logger.LogInfo($"CharacterAppearance.Initialize called for: {appearanceID} (Source: {(unitView != null ? "Model" : "CharInfo")})");
        CueExtractor.EagerCacheBuffEffects();
        CueExtractor.EagerCacheDashboardEffects();
        bool hasCustomJSON = MotionData.HasDefinition(appearanceID);
        bool hasCustomBundle = MotionData.HasBundle(appearanceID);
        bool hasSpriteMotion = MotionData.HasSpriteMotion(appearanceID);
        bool hasProps = MotionData.HasProps(appearanceID);

        if (hasCustomJSON || hasCustomBundle || hasSpriteMotion || hasProps)
        {
            if (hasCustomBundle || hasSpriteMotion || hasProps)
            {
                Logger.LogInfo($"Custom motion source registered for {appearanceID}, attaching sidecar on init.");
                MotionInjector.AttachSidecar(__instance, appearanceID);

                // Only bundles have timelines to pre-clone; sprite motions are already built.
                if (hasCustomBundle)
                    CueExtractor.EagerCacheMotions(appearanceID);
            }

            // Collect all original VFX tracks across all motions for cross-motion referencing
            var allVfxTracks = new List<TrackAsset>();
            foreach (var detailObj in Enum.GetValues(typeof(MOTION_DETAIL)))
            {
                MOTION_DETAIL detail = (MOTION_DETAIL)detailObj;
                var motion = __instance.GetMotion(detail);
                if (motion?.timelineAssets != null)
                    foreach (var timeline in motion.timelineAssets)
                        foreach (var track in timeline.flattenedTracks)
                            foreach (var clip in track.clips)
                                if (clip.asset != null && clip.asset.GetIl2CppType().Name.Contains("EffectActivate"))
                                { allVfxTracks.Add(track); break; }
            }

            Logger.LogInfo($"[VFX Tracks] {appearanceID} - {allVfxTracks.Count} tracks:");
            for (int i = 0; i < allVfxTracks.Count; i++)
            {
                var track = allVfxTracks[i];
                var clipNames = new List<string>();
                foreach (var clip in track.clips)
                    clipNames.Add($"{clip.displayName}@{clip.start:F2}s");
                Logger.LogInfo($"  {i + 1}: {track.name} [{string.Join(", ", clipNames)}]");
            }

            foreach (var detailObj in Enum.GetValues(typeof(MOTION_DETAIL)))
            {
                MOTION_DETAIL detail = (MOTION_DETAIL)detailObj;
                string motionName = detail.ToString();

                string jsonPath = MotionData.GetDefinitionPath(appearanceID, detail);
                bool hasJSON = jsonPath != null;
                bool isSkill = motionName.StartsWith("S");

                // A motion the character has no timeline for is never dispatched by the game, so a
                // bundle timeline alone is enough reason to inject: it registers the motion slot.
                bool hasBundleTimeline = MotionData.FindTimelineForAppearance(appearanceID, detail) != null;

                if (hasJSON || isSkill || hasBundleTimeline)
                    MotionInjector.InjectCustomMotion(__instance, detail, jsonPath, appearanceID, allVfxTracks);
            }
        }
    }

    // ---- ChangeMotion hooks -----------------------------------------------

    /// <summary>Everywhere else in this project a MOTION_DETAIL parameter is called <c>detail</c>.
    /// Not here, and not in any other patch method: Harmony binds an original method's arguments by
    /// parameter NAME, so these have to keep the game's spelling - typos and casing included
    /// (<c>motiondetail</c>, <c>triggerdData</c>, <c>stageinfo</c>). Renaming one silently stops the
    /// argument being injected.</summary>
    [HarmonyPatch(typeof(SD.CharacterAppearance), nameof(SD.CharacterAppearance.ChangeMotion))]
    [HarmonyPostfix]
    private static void PostChangeMotion(SD.CharacterAppearance __instance, MOTION_DETAIL motiondetail, int index)
    {
        try
        {
            string appearanceID = __instance.charInfo.appearanceID;
            // Sprite-only characters need the spine renderer off too, or it keeps drawing underneath
            // the sidecar. OriginalRenderer.enabled = false in PlayCustomMotion covers the plain
            // SpriteRenderer, not the spine one - they are separate.
            if (MotionData.HasDefinition(appearanceID) || MotionData.HasBundle(appearanceID) ||
                MotionData.HasSpriteMotion(appearanceID))
            {
                __instance.SetDisableSpine(true);
            }

            var motion = __instance.GetMotion(motiondetail);
            if (motion == null || motion.timelineAssets == null) return;

            // Skills index the motion's timelines by coin, so the game's index already says which bundle
            // asset to play. Other motions come in with -1 and the game chooses; the choice is readable
            // from the name of the timeline it just assigned to the master.
            int resolved = index;
            if (!motiondetail.ToString().StartsWith("S"))
            {
                int variant = TimelineBuilder.GetVariantIndex(__instance._playableDirector?.playableAsset?.name);
                if (variant > 0)
                    resolved = variant;
            }

            MotionInjector.PlayCustomMotion(__instance, motiondetail, resolved);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Error in PostChangeMotion hook: {ex}");
        }
    }
}

/// <summary>
/// Marker type registered so Il2Cpp knows about it. Used by the OnNotify hook
/// to intercept MoveEnemy markers and apply enemy positions directly.
/// </summary>
public class MoveEnemyMarker : Il2CppSystem.Object
{
    public MoveEnemyMarker(IntPtr ptr) : base(ptr) { }
}
