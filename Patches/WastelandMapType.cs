using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Adds a Wasteland button to New Settlement's map-type list.
    ///
    /// Wasteland is a complete base-game theme (Terrain2Theme_Wasteland, theme 5, no DLC) with its own
    /// map-type entry in MapTypeData, but the start menu has no button for it: players only meet it as
    /// a rare Random pick after their first tier-3 Town Center, or by typing a seed. This clones an
    /// existing map-type button, points it at <c>MapType.Wasteland</c>, and hooks it to the same
    /// selection handler, so picking it runs the game's own reroll with Wasteland's ranges.
    ///
    /// Riverlands is NOT added: it needs Crate's paid DLC_002 and the game's ownership check stands.
    /// Reflection only; skipped on builds whose MapType enum has no Wasteland.
    /// </summary>
    internal static class WastelandMapType
    {
        private const string Label = "Wasteland";

        private static Type? _tMenu, _tButton, _tMapType;
        private static object? _wasteland;
        private static FieldInfo? _fButtons, _fButtonMapType, _fMapType, _fMapTypeText;

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                _tMenu = AccessTools.TypeByName("UIStartMenu_NewSettlement");
                _tButton = AccessTools.TypeByName("UIStartMenu_MapTypeButton");
                _tMapType = AccessTools.TypeByName("SettingsManager+MapType");
                if (_tMenu == null || _tButton == null || _tMapType == null || !Enum.IsDefined(_tMapType, "Wasteland"))
                {
                    Log("This build has no Wasteland map type — button not added.");
                    return;
                }
                _wasteland = Enum.Parse(_tMapType, "Wasteland");
                _fButtons = AccessTools.Field(_tMenu, "mapTypeButtons");
                _fButtonMapType = AccessTools.Field(_tButton, "mapType");
                _fMapType = AccessTools.Field(_tMenu, "mapType");
                _fMapTypeText = AccessTools.Field(_tMenu, "mapTypeText");

                var awake = AccessTools.Method(_tMenu, "Awake");
                var display = AccessTools.Method(_tMenu, "UpdateMapTypeDisplay");
                if (awake == null || _fButtons == null || _fButtonMapType == null)
                {
                    Log("Start-menu members not found — button not added.");
                    return;
                }
                harmony.Patch(awake, postfix: new HarmonyMethod(typeof(WastelandMapType), nameof(AwakePostfix)));
                if (display != null)
                    harmony.Patch(display, postfix: new HarmonyMethod(typeof(WastelandMapType), nameof(DisplayPostfix)));
                Log("Hooked New Settlement — Wasteland map-type button will be added.");
            }
            catch (Exception ex)
            {
                Log($"Apply failed: {ex.Message}");
            }
        }

        private static void AwakePostfix(object __instance)
        {
            try
            {
                if (!(RiversRestoredMod.ShowWastelandMapType?.Value ?? true)) return;
                if (!(_fButtons!.GetValue(__instance) is IList buttons) || buttons.Count == 0) return;

                // Copy a VISIBLE button. The list also holds the hidden, DLC-only Riverlands
                // button; copying that one made the Wasteland button hidden too. Arid Highlands
                // is the preferred template (closest look); Random stays the last button.
                Component? template = null, fallback = null, random = null;
                foreach (var b in buttons)
                {
                    if (!(b is Component c) || c == null) continue;
                    var mt = _fButtonMapType!.GetValue(c)?.ToString();
                    if (mt == "Wasteland") return;   // already there
                    if (!c.gameObject.activeSelf) continue;
                    if (mt == "Random") { random = c; continue; }
                    if (mt == "AridHighlands") template = c;
                    fallback = c;
                }
                template ??= fallback;
                if (template == null) { Log("No visible map-type button to copy — button not added."); return; }

                var go = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false);
                go.name = "MapTypeButton_Wasteland";
                go.SetActive(true);
                int index = random != null && random.transform.parent == go.transform.parent
                    ? random.transform.GetSiblingIndex()
                    : template.transform.parent.childCount - 1;
                go.transform.SetSiblingIndex(index);
                LogLayout(go.transform.parent);
                var clone = go.GetComponent(_tButton!);
                _fButtonMapType!.SetValue(clone, _wasteland);

                // The label comes from the template: drop its localization driver, then relabel.
                foreach (var comp in go.GetComponentsInChildren<Component>(true))
                {
                    if (comp == null) continue;
                    if (comp.GetType().FullName == "I2.Loc.Localize") UnityEngine.Object.Destroy(comp);
                }
                SetLabels(go);
                SetResourcesUnknown(clone);
                SetTooltip(go);

                // Same handler the vanilla buttons use.
                var handler = AccessTools.Method(_tMenu, "OnMapTypeSelected");
                var ev = _tButton!.GetEvent("onSelected");
                if (handler != null && ev != null)
                    ev.AddEventHandler(clone, Delegate.CreateDelegate(ev.EventHandlerType, __instance, handler));
                buttons.Add(clone);

                Log($"Added the Wasteland map-type button after '{template.gameObject.name}'.");
            }
            catch (Exception ex)
            {
                Log($"Adding the button failed: {ex.Message}");
            }
        }

        /// <summary>The game has no translated name for Wasteland, so it would show the raw key.</summary>
        private static void DisplayPostfix(object __instance)
        {
            try
            {
                if (_fMapType == null || !Equals(_fMapType.GetValue(__instance), _wasteland)) return;
                SetText(_fMapTypeText?.GetValue(__instance) as Component, Label);
            }
            catch
            {
                // Leave the vanilla text.
            }
        }

        private const string Description =
            "Harsh, barren land. In the base game it appears only as a rare Random pick after a tier 3 Town Center.";

        /// <summary>The copied button carries Arid's resource ratings; show them as unknown.</summary>
        private static void SetResourcesUnknown(Component? button)
        {
            if (button == null) return;
            foreach (var f in _tButton!.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!f.FieldType.IsEnum || f.FieldType.Name != "ResourceLevel") continue;
                try { f.SetValue(button, Enum.Parse(f.FieldType, "Unknown")); } catch { }
            }
        }

        /// <summary>Replace the copied tooltip text (Arid's description) with Wasteland's.</summary>
        private static void SetTooltip(GameObject go)
        {
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                for (var t = comp.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (!f.Name.ToLowerInvariant().Contains("tooltiprowkeynames")) continue;
                        if (f.GetValue(comp) is System.Collections.Generic.List<string> list)
                        {
                            var copy = new System.Collections.Generic.List<string>(list);
                            if (copy.Count == 0) copy.Add(Description); else copy[0] = Description;
                            f.SetValue(comp, copy);
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>One-time diagnostics: how the map-type grid lays out its buttons.</summary>
        private static void LogLayout(Transform? parent)
        {
            if (parent == null) return;
            try
            {
                var names = new System.Collections.Generic.List<string>();
                foreach (Transform ch in parent) names.Add((ch.gameObject.activeSelf ? "" : "(hidden) ") + ch.name);
                string layout = "";
                foreach (var comp in parent.GetComponents<Component>())
                    if (comp != null && comp.GetType().Name.Contains("Layout")) layout += comp.GetType().Name + " ";
                Log($"Grid '{parent.name}' layout=[{layout.Trim()}] children: {string.Join(", ", names.ToArray())}");
            }
            catch { }
        }

        private static void SetLabels(GameObject go)
        {
            foreach (var comp in go.GetComponentsInChildren<Component>(true))
                if (comp != null && comp.GetType().Name == "TextMeshProUGUI") SetText(comp, Label);
        }

        private static void SetText(Component? tmp, string text)
        {
            if (tmp == null) return;
            var p = tmp.GetType().GetProperty("text");
            p?.SetValue(tmp, text, null);
        }

        private static void Log(string msg) => RiversRestoredMod.Log.Msg($"[RR][Wasteland] {msg}");
    }
}
