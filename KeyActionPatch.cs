// ============================================================================
// KeyActionPatch.cs
// Adds two keys to the game's controls settings, both rebindable:
//
//   AutoLevelToggle   "AutoLevel Assist (Hold)"     default: 2
//   AutoLevelLatch    "AutoLevel Assist (Toggle)"   default: Alt+2
//
// Notes:
//   - "AutoLevelToggle" is the HOLD key despite its name. Renaming either
//     action would lose players' saved bindings.
//   - Action ids can differ between installs depending on other mods, so use
//     the names, or ActionId / ToggleId (-1 = not registered).
//   - Runs last, so other mods can add their actions first.
//   - A player's own binding is kept; defaults are only added where none
//     exists. An empty saved binding would leave the key blank in settings.
//   - If registration fails, it logs a warning and the game carries on.
//
// Check these if a game update breaks something:
//   Rewired InputManager_Base: Awake() (patch target), userData
//   UserData: GetAction(), GetActionIds(), GetActionById(), AddAction(),
//             GetMapCategoryIds(), GetKeyboardLayoutIds(),
//             HasKeyboardMapInCategory(), GetKeyboardMap()
//   InputAction (private): _name, _descriptiveName, _type, _behaviorId,
//             _userAssignable, _categoryId
//   The game's "Night Vis" action, used as the template
//   Ours: Plugin.Log
// ============================================================================

using System;
using System.Linq;
using HarmonyLib;
using Rewired;

namespace AutoLevel
{
    [HarmonyPatch(typeof(InputManager_Base), "Awake")]
    public static class KeyActionPatch
    {
        internal static int ActionId = -1; // hold
        internal static int ToggleId = -1; // on/off

        [HarmonyPriority(Priority.Last)]
        static void Prefix(InputManager_Base __instance)
        {
            var u = __instance.userData;
            if (u == null)
                return;

            try
            {
                ActionId = Register(
                    u,
                    "AutoLevelToggle",
                    "AutoLevel Assist (Hold)",
                    ModifierKey.None
                );
                ToggleId = Register(
                    u,
                    "AutoLevelLatch",
                    "AutoLevel Assist (Toggle)",
                    ModifierKey.Alt
                );
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Cannot register actions: " + ex);
            }
        }

        static int Register(
            Rewired.Data.UserData u,
            string name,
            string label,
            ModifierKey modifier
        )
        {
            var template = u.GetAction("Night Vis");
            if (template == null)
                return -1;

            var act = u.GetActionIds()
                .Select(id => u.GetActionById(id))
                .FirstOrDefault(a => a != null && a.name == name);

            if (act == null)
            {
                string[] fields =
                {
                    "_name",
                    "_descriptiveName",
                    "_type",
                    "_behaviorId",
                    "_userAssignable",
                    "_categoryId",
                };
                var attrs = fields.Select(n => AccessTools.Field(typeof(InputAction), n)).ToArray();
                if (attrs.Any(f => f == null))
                {
                    Plugin.Log.LogWarning("Incompatible Rewired input database. Skipped.");
                    return -1;
                }

                var oldIds = u.GetActionIds().ToArray();
                u.AddAction(template.categoryId);
                act = u.GetActionById(u.GetActionIds().Except(oldIds).Single());

                var values = new object[]
                {
                    name,
                    label,
                    InputActionType.Button,
                    template.behaviorId,
                    true,
                    template.categoryId,
                };
                for (int i = 0; i < attrs.Length; i++)
                    attrs[i].SetValue(act, values[i]);
            }

            foreach (int category in u.GetMapCategoryIds())
            foreach (int layout in u.GetKeyboardLayoutIds())
            {
                if (!u.HasKeyboardMapInCategory(category))
                    continue;

                var map = u.GetKeyboardMap(category, layout);
                if (map == null || !map.actionElementMaps.Any(m => m.actionId == template.id))
                    continue;

                if (map.actionElementMaps.Any(m => m.actionId == act.id))
                    continue;

                var mapping = new ActionElementMap(act.id, ControllerElementType.Button, -1);
                mapping.keyboardKeyCode = KeyboardKeyCode.Alpha2;
                mapping.modifierKey1 = modifier;
                map.actionElementMaps.Add(mapping);
            }

            Plugin.Log.LogInfo($"Registered {label} as action {act.id}");
            return act.id;
        }
    }
}
