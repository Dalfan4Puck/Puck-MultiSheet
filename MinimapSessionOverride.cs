using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Minimap show/hide (default key M on the Keybinds panel). Preference is stored in
    /// multisheet_client.json and re-applied when joining a MultiSheet server.
    /// </summary>
    internal static class MinimapSessionOverride
    {
        private static bool suppressed;
        private static bool restoreVisible;

        internal static bool Suppressed => suppressed;

        internal static void ApplyPersistedPreference()
        {
            SetSuppressed(MultiSheetClientSettings.MinimapHidden, persist: false);
        }

        /// <summary>Re-hide after level/UI init if Show ran before the minimap existed.</summary>
        internal static void Tick()
        {
            if (!suppressed || ModRuntimeContext.IsDedicatedGameServer)
                return;

            UIMinimap minimap = FindMinimap();
            if (minimap == null)
                return;

            if (IsMinimapVisible(minimap))
                SetDisplayed(minimap, false);
        }

        internal static void ResetJoinSession()
        {
            // Keep persisted MinimapHidden; only clear the in-memory restore latch so
            // the next ApplyPersistedPreference() can hide again after disconnect showed it.
            restoreVisible = false;
        }

        internal static void SetSuppressed(bool hide, bool persist = true)
        {
            if (persist)
            {
                MultiSheetClientSettings.MinimapHidden = hide;
                MultiSheetClientSettings.Save();
            }

            if (suppressed == hide)
            {
                ApplyToMinimap(forceShowWhenVisible: !hide);
                return;
            }

            suppressed = hide;
            ApplyToMinimap(forceShowWhenVisible: !hide);
        }

        /// <summary>Restore vanilla visibility when leaving a practice server.</summary>
        internal static void RestoreOnDisconnect()
        {
            if (!suppressed)
                return;

            suppressed = false;
            ApplyToMinimap(forceShowWhenVisible: false);
        }

        private static void ApplyToMinimap(bool forceShowWhenVisible = false)
        {
            if (ModRuntimeContext.IsDedicatedGameServer)
                return;

            UIMinimap minimap = FindMinimap();
            if (minimap == null)
                return;

            if (suppressed)
            {
                if (IsMinimapVisible(minimap))
                    restoreVisible = true;
                SetDisplayed(minimap, false);
                return;
            }

            if (forceShowWhenVisible || restoreVisible)
                SetDisplayed(minimap, true);

            restoreVisible = false;
        }

        private static UIMinimap FindMinimap()
        {
            UIManager ui = PuckSingletons.Get<UIManager>();
            if (ui == null)
                return null;
            return ui.GetComponentInChildren<UIMinimap>(true);
        }

        private static void SetDisplayed(UIMinimap minimap, bool visible)
        {
            VisualElement view = minimap?.View;
            if (view == null)
                return;
            view.style.display = visible ? StyleKeyword.Null : DisplayStyle.None;
        }

        private static bool IsMinimapVisible(UIMinimap minimap)
        {
            VisualElement view = minimap?.View;
            if (view == null)
                return false;

            IResolvedStyle resolved = view.resolvedStyle;
            return resolved.display != DisplayStyle.None && resolved.visibility != Visibility.Hidden;
        }

        [HarmonyPatch(typeof(UIMinimap), "get_ShouldBeVisible")]
        internal static class BlockShowWhileSuppressedPatch
        {
            private static void Postfix(ref bool __result)
            {
                if (suppressed)
                    __result = false;
            }
        }
    }
}
