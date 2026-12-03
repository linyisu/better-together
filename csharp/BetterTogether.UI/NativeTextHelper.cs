using System;
using TMPro;
using TeamCherry.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    /// <summary>
    /// Resolves Silksong's built-in localized TMP_FontAsset (zero system font scanning, zero IMGUI)
    /// and ensures cloned MenuButton / MenuScreen labels render crisp Chinese/English without tofu (□□).
    /// </summary>
    internal static class NativeTextHelper
    {
        private static TMP_FontAsset? _cachedTmpFont;
        private static Material? _cachedTmpMat;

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

        public static (TMP_FontAsset? font, Material? mat) ResolveGameTmpFont()
        {
            if (_cachedTmpFont != null)
                return (_cachedTmpFont, _cachedTmpMat);

            try
            {
                bool wantCjk = IsChineseLanguage();
                var texts = Resources.FindObjectsOfTypeAll<TMP_Text>();
                for (int i = 0; i < texts.Length; i++)
                {
                    var t = texts[i];
                    if (t == null || t.font == null) continue;
                    string fn = t.font.name ?? string.Empty;
                    if (wantCjk && IsCjkAssetName(fn))
                    {
                        _cachedTmpFont = t.font;
                        _cachedTmpMat = t.fontSharedMaterial;
                        return (_cachedTmpFont, _cachedTmpMat);
                    }
                }

                var assets = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                for (int i = 0; i < assets.Length; i++)
                {
                    var a = assets[i];
                    if (a == null) continue;
                    if (wantCjk && IsCjkAssetName(a.name ?? string.Empty))
                    {
                        _cachedTmpFont = a;
                        _cachedTmpMat = a.material;
                        return (_cachedTmpFont, _cachedTmpMat);
                    }
                }

                // Fallback to any active Silksong TMP_Text font (e.g. English mode or fallback chain)
                for (int i = 0; i < texts.Length; i++)
                {
                    var t = texts[i];
                    if (t != null && t.font != null)
                    {
                        _cachedTmpFont = t.font;
                        _cachedTmpMat = t.fontSharedMaterial;
                        return (_cachedTmpFont, _cachedTmpMat);
                    }
                }
            }
            catch { }

            return (_cachedTmpFont, _cachedTmpMat);
        }

        /// <summary>
        /// Strips Silksong localization components so custom menu text is never overwritten,
        /// and upgrades a legacy Text component lacking real CJK glyphs to Silksong's built-in TMP_FontAsset.
        /// </summary>
        public static void SetNativeButtonLabel(GameObject root, string text, int? overrideFontSize = null)
        {
            if (root == null) return;

            // Remove localization overwriters first
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    tn == "SetTextMeshProGameText" ||
                    tn == "FixVerticalAlign")
                {
                    UnityEngine.Object.Destroy(mb);
                }
            }

            // If this button already uses TextMeshProUGUI, set directly
            var tmp = root.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                var (gameFont, gameMat) = ResolveGameTmpFont();
                if (IsChineseLanguage() && gameFont != null && !IsCjkAssetName(tmp.font != null ? tmp.font.name : string.Empty))
                {
                    tmp.font = gameFont;
                    if (gameMat != null) tmp.fontSharedMaterial = gameMat;
                }
                if (overrideFontSize.HasValue) tmp.fontSize = overrideFontSize.Value;
                tmp.text = text;
                return;
            }

            // Otherwise check legacy UnityEngine.UI.Text
            var legacy = root.GetComponentInChildren<Text>(true);
            if (legacy == null) return;

            bool needsCjkUpgrade = ContainsCjk(text) && !LegacyFontHasRealCjk(legacy.font);
            if (needsCjkUpgrade)
            {
                var (gameFont, gameMat) = ResolveGameTmpFont();
                if (gameFont != null)
                {
                    GameObject labelGo = legacy.gameObject;
                    int size = overrideFontSize ?? legacy.fontSize;
                    Color color = legacy.color;
                    TextAnchor align = legacy.alignment;
                    UnityEngine.Object.DestroyImmediate(legacy);

                    var newTmp = labelGo.AddComponent<TextMeshProUGUI>();
                    newTmp.font = gameFont;
                    if (gameMat != null) newTmp.fontSharedMaterial = gameMat;
                    newTmp.fontSize = size > 0 ? size : 36;
                    newTmp.color = color;
                    newTmp.alignment = MapAlignment(align);
                    newTmp.textWrappingMode = TextWrappingModes.NoWrap;
                    newTmp.overflowMode = TextOverflowModes.Overflow;
                    newTmp.raycastTarget = false;
                    newTmp.text = text;
                    return;
                }
            }

            if (overrideFontSize.HasValue) legacy.fontSize = overrideFontSize.Value;
            legacy.text = text;
        }

        private static bool LegacyFontHasRealCjk(Font? font)
        {
            if (font == null) return false;
            try
            {
                const int sz = 28;
                font.RequestCharactersInTexture("联房一\uFFFE", sz, FontStyle.Normal);
                if (!font.GetCharacterInfo('联', out CharacterInfo c1, sz, FontStyle.Normal) ||
                    !font.GetCharacterInfo('房', out CharacterInfo c2, sz, FontStyle.Normal) ||
                    !font.GetCharacterInfo('一', out CharacterInfo cYi, sz, FontStyle.Normal))
                    return false;

                if (c1.glyphWidth <= 0 || c1.glyphHeight <= 0 || cYi.glyphWidth <= 0 || cYi.glyphHeight <= 0)
                    return false;

                bool sameUv = Mathf.Abs(c1.uvBottomLeft.x - c2.uvBottomLeft.x) < 0.00001f &&
                              Mathf.Abs(c1.uvBottomLeft.y - c2.uvBottomLeft.y) < 0.00001f;
                if (sameUv) return false;

                // Geometric tofu check: '一' is flat in real CJK fonts, tall/square in tofu boxes
                return cYi.glyphHeight <= cYi.glyphWidth * 0.62f;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsCjkAssetName(string name)
        {
            return name.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("SC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("ZH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("CN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("SourceHan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Song", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ContainsCjk(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] >= 0x4E00 && s[i] <= 0x9FFF) return true;
            }
            return false;
        }

        private static TextAlignmentOptions MapAlignment(TextAnchor a) => a switch
        {
            TextAnchor.UpperLeft => TextAlignmentOptions.TopLeft,
            TextAnchor.UpperCenter => TextAlignmentOptions.Top,
            TextAnchor.UpperRight => TextAlignmentOptions.TopRight,
            TextAnchor.MiddleLeft => TextAlignmentOptions.Left,
            TextAnchor.MiddleCenter => TextAlignmentOptions.Center,
            TextAnchor.MiddleRight => TextAlignmentOptions.Right,
            TextAnchor.LowerLeft => TextAlignmentOptions.BottomLeft,
            TextAnchor.LowerCenter => TextAlignmentOptions.Bottom,
            TextAnchor.LowerRight => TextAlignmentOptions.BottomRight,
            _ => TextAlignmentOptions.Center,
        };
    }
}
