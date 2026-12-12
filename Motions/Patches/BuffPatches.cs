using HarmonyLib;
using UnityEngine;

namespace Motions
{
    public class BuffPatches
    {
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

        [HarmonyPatch(typeof(BattleUnitView), nameof(BattleUnitView.ViewAbilityTypo))]
        [HarmonyPostfix]
        public static void TriggerBuffVFX(BattleUnitView __instance, AbilityTriggeredData triggerdData)
        {
            BuffTypo typo = null;
            triggerdData.GetBuffData(out typo);
            if (typo == null) return;

            PlayBuffVFX(__instance, typo.GetBuffKeyword());
        }

        [HarmonyPatch(typeof(BattleUnitView), nameof(BattleUnitView.OnRoundStart))]
        [HarmonyPostfix]
        public static void TriggerBuffVFXRS(BattleUnitView __instance)
        {
            PlayAllBuffVFX(__instance);
        }

        public static void PlayAllBuffVFX(BattleUnitView view)
        {
            if (view == null) return;
            foreach (var info in view.unitModel.GetBuffInfos(0))
                PlayBuffVFX(view, info.GetKeyword());
        }
    }
}