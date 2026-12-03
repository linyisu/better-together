using System;
using TMPro;
using TeamCherry.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    internal static class NativeTextHelper
    {
        public static bool IsChineseLanguage()
        {
            try
            {
                LanguageCode lang = Language.CurrentLanguage();
                return lang == LanguageCode.ZH || lang == LanguageCode.ZH_TW;
            }
            catch
            {
                return true;
            }
        }

        public static string T(string zh, string en) => IsChineseLanguage() ? zh : en;

        /// <summary>
        /// Strips localization overwrite scripts and sets pure-white native text on a cloned MenuButton or Title.
        /// </summary>
        public static void SetLabel(GameObject root, string text)
        {
            if (root == null) return;
            StripLocalizationScripts(root);

            var legacy = root.GetComponentInChildren<Text>(true);
            if (legacy != null)
            {
                legacy.horizontalOverflow = HorizontalWrapMode.Overflow;
                legacy.verticalOverflow = VerticalWrapMode.Overflow;
                legacy.text = text;
                return;
            }

            var tmp = root.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.textWrappingMode = TextWrappingModes.NoWrap;
                tmp.overflowMode = TextOverflowModes.Overflow;
                tmp.text = text;
            }
        }

        /// <summary>
        /// Configures a cloned Silksong `MenuOptionHorizontal` (`左标题    < 右选项 >`):
        /// strips localization overwriters, sets the left title label, and configures the option list.
        /// </summary>
        public static void ConfigureHorizontalOption(
            MenuOptionHorizontal opt,
            string leftTitle,
            string[] options,
            int selectedIndex)
        {
            if (opt == null) return;
            StripLocalizationScripts(opt.gameObject);

            opt.localizeText = false;
            opt.menuSetting = null;
            opt.applyButton = null;
            opt.refreshListOnChange = null;
            opt.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;

            // Update left-side title Text (any child Text that is NOT opt.optionText)
            var texts = opt.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                var t = texts[i];
                if (t == null || t == opt.optionText) continue;
                t.horizontalOverflow = HorizontalWrapMode.Overflow;
                t.verticalOverflow = VerticalWrapMode.Overflow;
                t.text = leftTitle;
                break;
            }

            if (opt.optionText != null)
            {
                opt.optionText.horizontalOverflow = HorizontalWrapMode.Overflow;
                opt.optionText.verticalOverflow = VerticalWrapMode.Overflow;
            }

            opt.SetOptionList(options);
            int clamped = Mathf.Clamp(selectedIndex, 0, Math.Max(0, options.Length - 1));
            opt.SetOptionTo(clamped);
        }

        public static void StripLocalizationScripts(GameObject root)
        {
            if (root == null) return;
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    tn == "SetTextMeshProGameText" ||
                    tn == "FixVerticalAlign")
                {
                    UnityEngine.Object.DestroyImmediate(mb);
                }
            }
        }
    }
}
