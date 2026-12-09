using HarmonyLib;
using Il2CppInterop.Runtime;
using SD;
using System;
using System.Collections.Generic;
using View;

namespace Motions
{
    public static class CustomBattleSkillView_er
    {
        public static Dictionary<string, string> skillIds_duelViewers = new();
        public static Dictionary<string, string> skillIds_loseMotionIndex = new();
        public static Dictionary<string, string> skillIds_parryingMotions = new();
        // for resolving duel viewer types, I don't want to decomp and recreate it
        public static Il2CppSystem.Type lastResolvedDuelType = null;
        public static Il2CppSystem.Type ResolvedType = null;
        public static System.Collections.Generic.Dictionary<string, System.Type> CustomBattleSkillTypes { get; } = new System.Collections.Generic.Dictionary<string, System.Type>();
        [HarmonyPatch(typeof(BattleUnitView), nameof(BattleUnitView.InitializeViewAsync))]
        [HarmonyPostfix]
        public static void Init_SkillViewer_POSTFIX(BattleUnitView __instance)
        {
            List<string> keysFromDict = [.. __instance._battleSkillViewers.Keys];
            foreach (var skillIdString in keysFromDict.ToArray())
            {
                Int32.TryParse(skillIdString, out int skillIdInt);
                var skillModel = __instance._battleSkillViewers[skillIdString].GetSkillModel();
                foreach (var abilityData in StaticDataManager.Instance._skillList.GetData(skillIdInt).GetAbilityScript(skillModel.GetGaksungLevel()))
                {
                    // ONLY FOR SKILLS, NOT COINS
                    if (abilityData.scriptName.StartsWith("CustomBattleSkillView:"))
                    {
                        // "scriptName": "CustomBattleSkillView:BattleSkillViewer_10110:BattleSkillView_10110:BattleDuelViewer_150604"
                        var splitName = abilityData.scriptName.Split(':');
                        var battleSkillViewerTypeName = splitName[1];
                        var battleSkillViewTypeName = splitName[2];
                        var battleDuelViewerTypeName = splitName[3];
                        skillIds_duelViewers.TryAdd(skillIdString, battleDuelViewerTypeName);

                        var collectedTypeViewer = Il2CppSystem.Activator.CreateInstance(Util.GetTypeFromClassName($"{battleSkillViewerTypeName}"), [__instance, skillIdString, skillModel, null, skillModel.GetSkillActionScript()]);
                        
                        var collectedTypeView = Activator.CreateInstance("Assembly-CSharp", $"{battleSkillViewTypeName}");
                        BattleSkillViewBase saved = new();
                        saved = __instance._battleSkillViewers[skillIdString]._skillViewBase;
                        saved = collectedTypeView.Unwrap() as BattleSkillViewBase;


                        saved.SetViewType(collectedTypeViewer.TryCast<BattleSkillViewer>());
                        __instance._battleSkillViewers[skillIdString] = collectedTypeViewer.TryCast<BattleSkillViewer>();


                        __instance._battleSkillViewers[skillIdString]._skillViewBase = saved;
                    }
                    if (abilityData.scriptName.StartsWith("CustomDuelLoseMotion:"))
                    {
                        // "scriptName": "CustomDuelLoseMotion:Duel_Lose:0"
                        skillIds_loseMotionIndex.TryAdd(skillIdString, abilityData.scriptName.Substring("CustomDuelLoseMotion:".Length));
                    }
                    if (abilityData.scriptName.StartsWith("CustomParryingMotion:"))
                    {
                        // "scriptName": "CustomParryingMotion:S1:0:0"
                        skillIds_parryingMotions.TryAdd(skillIdString, abilityData.scriptName.Substring("CustomParryingMotion:".Length));
                    }
                }
            }
        }


        // i tried to sort patches in the executed order AddDuelAction > FinDuelViewer > AddDuelViewerOfTypeOrDefault
        [HarmonyPatch(typeof(BattleActionViewManager), nameof(BattleActionViewManager.AddDuelAction))]
        [HarmonyPrefix]
        public static void AddDuelAction_Prefix(BattleActionViewManager __instance, BattleActionLog log, int actorInstanceID)
        {
            // checking for null in case our duel viewer is RAW and doesnt have any data
            var systemLog = log?._systemLog?.TryCast<BattleLog_Duel>();
            if (systemLog == null) return;

            // check both sides
            var actorBehaviour = systemLog.GetBehaviourByInstanceID_Before(actorInstanceID);
            var oppBehaviour = systemLog.GetOpponentBehaviour_Before(actorInstanceID);

            // getting both skill ids in the duel
            string actorSkillId = actorBehaviour._skillID.ToString();
            string oppSkillId = oppBehaviour._skillID.ToString();

            // checking our prioritized dictionary for these skills
            string key = null;
            if (skillIds_duelViewers.ContainsKey(actorSkillId))
                key = actorSkillId;
            else if (skillIds_duelViewers.ContainsKey(oppSkillId))
                key = oppSkillId;

            // returning only type that we have declared in the scriptName
            if (key != null)
                ResolvedType = Il2CppType.From(AccessTools.TypeByName(skillIds_duelViewers[key]));
        }

        // nulling type after assigning it, so our next duel viewer (even default one) wont inherit it
        [HarmonyPatch(typeof(BattleActionViewManager), nameof(BattleActionViewManager.AddDuelAction))]
        [HarmonyPostfix]
        public static void AddDuelAction_Postfix()
        {
            ResolvedType = null;
        }

        // replacing __resulted type from this function but thats not enough, so we're using lastResolvedType
        [HarmonyPatch(typeof(BattleActionViewManager), nameof(BattleActionViewManager.FindDuelViewerType))]
        [HarmonyPrefix]
        public static bool FindDuelViewerType_TryToChangeType(string suffix, ref Il2CppSystem.Type __result)
        {
            if (skillIds_duelViewers.TryGetValue(suffix, out string typeName))
            {
                __result = Il2CppType.From(AccessTools.TypeByName(typeName));
                lastResolvedDuelType = __result;
                return false;
            }
            return true;
        }
        [HarmonyPatch(typeof(BattleActionViewManager), nameof(BattleActionViewManager.AddDuelViewerOfTypeOrDefault))]
        [HarmonyPrefix]
        public static void AddDuelViewerOfTypeOrDefault_Fix(ref Il2CppSystem.Type preferredType)
        {
            // from FindDuelViewerType match, our character is winning and designated type is staying
            if (preferredType == null && lastResolvedDuelType != null)
                preferredType = lastResolvedDuelType;

            // from AddDuelAction prefix, our character is losing and designated type is staying
            if (preferredType == null && ResolvedType != null)
                preferredType = ResolvedType;

            lastResolvedDuelType = null;
        }

        // custom clash lose script, yay
        [HarmonyPatch(typeof(BattleDuelViewer), nameof(BattleDuelViewer.SetDuelAction_Win))]
        [HarmonyPostfix]
        public static void SetDuelAction_Win_Postfix(BattleDuelViewer __instance, BattleUnitView winnerView, BattleUnitView loserView)
        {
            if (!__instance.IsLastDuel())
                return;

            // getting our lose motion detail
            if (!skillIds_loseMotionIndex.TryGetValue(loserView.GetCurrentSkillViewer().curSkillID.ToString(), out string loseMotiondetail))
                return;

            var splitName = loseMotiondetail.Split(':');
            Enum.TryParse<MOTION_DETAIL>(splitName[0], out MOTION_DETAIL finalMotionEnum);
            Int32.TryParse(splitName[1], out int finalMotionIndex);

            // forcing the clash lose motion that (I hope) is customized now
            var loserAppearance = loserView._curAppearance;
            loserAppearance.ChangeMotion(finalMotionEnum, true, finalMotionIndex, false, null, false);

            // fixing the duration, otherwise shit will be too short
            var motion = loserAppearance.GetMotion(finalMotionEnum, false);
            __instance._showEndResultTime = (float)motion.timelineAssets[finalMotionIndex].duration;
        }

        // fixing duelIndex for redirected duelViewers
        [HarmonyPatch(typeof(BattleDuelViewer), nameof(BattleDuelViewer.Init))]
        [HarmonyPostfix]
        public static void BattleDuelViewer_InitFixDuelIndex(BattleDuelViewer __instance)
        {
            // get the fuck out of here if you have correct duel timeline. most of the time redirected duel viewers doesnt have _duelTimelineindex
            if (__instance._duelTimelineindex >= 0) return;

            // getting duel result ig, since duel timeline index is important only for the winner
            var log = __instance._actionLog?._systemLog?.TryCast<BattleLog_Duel>();
            var result = log.GetFinalDuelResult(__instance._duelView1.instanceID);

            // by defaul winner is opponent but otherwise its actor
            int winnerSkillID = __instance._duelView2.SkillID;
            if (result == PARRYING_RESULT.WIN)
                winnerSkillID = __instance._duelView1.SkillID;

            // finally setting the duel timeline index
            __instance._duelTimelineindex = StaticDataManager.Instance.SkillList.GetData(winnerSkillID).GetSpecialDuelIndex();
        }

        // different parry animations per skill, wont allow you to use long skills (60 frames or something, so keep it low)
        [HarmonyPatch(typeof(CharacterAppearance), nameof(CharacterAppearance.ChangeMotion_ParryingOnly))]
        [HarmonyPrefix]
        public static bool ChangeMotion_ParryingOnly_UniqueParryMotionPerSkill(CharacterAppearance __instance)
        {
            int skillId = __instance._battleUnitView.GetCurrentSkillViewer().curSkillID;
            if (skillIds_parryingMotions.TryGetValue(skillId.ToString(), out string motionDetail))
            {
                var splitName = motionDetail.Split(':');
                Enum.TryParse<MOTION_DETAIL>(splitName[0], out MOTION_DETAIL finalMotionEnum);
                Int32.TryParse(splitName[1], out int rangeMotionInt1);
                Int32.TryParse(splitName[2], out int rangeMotionInt2);
                int finalRandomIndex = UnityEngine.Random.RandomRangeInt(rangeMotionInt1, rangeMotionInt2);
                __instance.ChangeMotion(finalMotionEnum, true, finalRandomIndex, false, null, false);
                return false;
            }
            return true;
        }

        // updates the skill uis position, do not use scale/rotation on height transform
        [HarmonyPatch(typeof(CharacterAppearance), nameof(CharacterAppearance.OnAnimEvent))]
        [HarmonyPrefix]
        public static void OnAnimEvent_Postfix(CharacterAppearance __instance, int i)
        {
            switch (i)
            {
                case 6001:
                    __instance._battleUnitView._uiManager.SetUISize(-1);
                    return;
            }
        }

        // for some reason requires patching NOTHING for custom EGO
        [HarmonyPatch(typeof(BattleCutScene_EGO), nameof(BattleCutScene_EGO.SetCutSceneMaterial), new Type[] { typeof(BattleSkillViewer), typeof(EgoStaticData), typeof(BattleCutSceneStaticData) })]
        [HarmonyPostfix]
        private static void BattleCutScene_EGO_PostFix(BattleSkillViewBase __instance, BattleSkillViewer viewer, EgoStaticData egoData, BattleCutSceneStaticData cutsceneData) { }

        [HarmonyPatch(typeof(BattleCutScene_EGO), nameof(BattleCutScene_EGO.SetCutSceneMaterial), new Type[] { typeof(BattleSkillViewer), typeof(EgoStaticData), typeof(BattleCutSceneStaticData) })]
        [HarmonyPrefix]
        private static void BattleCutScene_EGO_PreFix(BattleSkillViewBase __instance, BattleSkillViewer viewer, EgoStaticData egoData, BattleCutSceneStaticData cutsceneData) { }

    }
}
