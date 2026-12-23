using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Motions
{
    public class BuffPatches
    {
        private static HashSet<BUFF_UNIQUE_KEYWORD> GetActiveKeywords(BattleUnitView view)
        {
            var active = new HashSet<BUFF_UNIQUE_KEYWORD>();
            foreach (var info in view.unitModel.GetBuffInfos(0))
                active.Add(info.GetKeyword());
            return active;
        }

        public static bool PlayBuffVFX(BattleUnitView view, BUFF_UNIQUE_KEYWORD keyword)
        {
            if (view == null) return false;
            if (!MotionData.CreatedAbilityEffects.TryGetValue(keyword, out var cached))
                return false;

            Effect_Label existing = view.GetEffect_Ability(keyword);

            if (existing != null)
            {
                if (BattleUnitView.IsEffectDestroyed(existing) || existing.effectObj == null)
                {
                    Logger.LogWarning($"Effect {(int)keyword} was destroyed, recreating.");
                    view.UnregisterEffect(existing);
                }
                else if (existing.effectObj.activeSelf)
                {
                    return false;
                }
                else
                {
                    existing.effectObj.SetActive(true);
                    foreach (var ps in existing.effectObj.GetComponentsInChildren<ParticleSystem>())
                    {
                        ps.Clear();
                        ps.Play();
                    }
                    return true;
                }
            }

            GameObject instance = Object.Instantiate(cached.effectObj);

            var label = new Effect_Label
            {
                effectObj = instance,
                IsSetOverrideDie = cached.IsSetOverrideDie
            };

            instance.transform.SetParent(
                cached.effectObj.name.EndsWith("_Front")
                    ? view.viewEffectRootDirection
                    : view.viewEffectRootBack, true);

            instance.transform.localPosition = Vector3.zero;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale =
                Vector3.one * view.Appearance.charInfo.transform_Height.localPosition.y * 0.25f;

            view.RegisterEffect(label);
            view.RegisterEffectAbility(keyword, label);

            instance.SetActive(false);
            instance.SetActive(true);
            return true;
        }

        public static void StopBuffVFX(BattleUnitView view, BUFF_UNIQUE_KEYWORD keyword)
        {
            Effect_Label existing = view.GetEffect_Ability(keyword);
            if (existing == null || BattleUnitView.IsEffectDestroyed(existing)) return;
            if (existing.effectObj == null || !existing.effectObj.activeSelf) return;

            existing.effectObj.SetActive(false);
        }

        public static void RemoveStaleBuffVFX(BattleUnitView view)
        {
            if (view == null || view.unitModel == null) return;

            var active = GetActiveKeywords(view);
            foreach (var keyword in MotionData.CreatedAbilityEffects.Keys)
            {
                if (!active.Contains(keyword))
                    StopBuffVFX(view, keyword);
            }
        }

        [HarmonyPatch(typeof(BattleUnitView), nameof(BattleUnitView.ViewAbilityTypo))]
        [HarmonyPostfix]
        public static void TriggerBuffVFX(BattleUnitView __instance, AbilityTriggeredData triggerdData)
        {
            if (__instance == null || __instance.unitModel == null) return;

            // Recheck on every typo, including ones that aren't for a buff
            RemoveStaleBuffVFX(__instance);

            BuffTypo typo = null;
            triggerdData.GetBuffData(out typo);
            if (typo == null) return;

            // Don't turn the VFX back on if this typo was for the buff being used up
            var keyword = typo.GetBuffKeyword();
            if (GetActiveKeywords(__instance).Contains(keyword))
                PlayBuffVFX(__instance, keyword);
        }

        [HarmonyPatch(typeof(BattleUnitView), nameof(BattleUnitView.OnRoundStart))]
        [HarmonyPostfix]
        public static void TriggerBuffVFXRS(BattleUnitView __instance)
        {
            RemoveStaleBuffVFX(__instance);
            PlayAllBuffVFX(__instance);
        }

        public static void PlayAllBuffVFX(BattleUnitView view)
        {
            if (view == null || view.unitModel == null) return;
            foreach (var keyword in GetActiveKeywords(view))
                PlayBuffVFX(view, keyword);
        }
    }
}