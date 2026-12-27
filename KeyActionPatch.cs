// ============================================================================
// KeyActionPatch.cs
// ----------------------------------------------------------------------------
// Injects two custom Rewired Actions into the game's input database at
// startup, so they appear in Settings → Controls → Flight Controls and can
// be rebound by the player:
//
//   AutoLevelToggle  "AutoLevel Assist (Hold)"    - no modifier, default key 2
//   AutoLevelLatch   "AutoLevel Assist (Toggle)"  - Alt modifier, default key 2
//
// Entry point:
//   [HarmonyPatch(typeof(InputManager_Base), "Awake")]
//   static void Prefix(InputManager_Base __instance)
//   Runs with [HarmonyPriority(Priority.Last)] so other mods that touch
//   Rewired's input database get to run first.
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   Rewired.InputManager_Base          <- Harmony patch target
//     - userData                       <- public field (UserData)
//
//   Rewired.Data.UserData
//     - GetAction(string)              <- lookup template action ("Night Vis")
//     - GetActionIds()                 <- enumerate action ids
//     - GetActionById(int)             <- resolve InputAction by id
//     - AddAction(int categoryId)      <- append a new action
//     - GetMapCategoryIds()            <- enumerate map categories
//     - GetKeyboardLayoutIds()         <- enumerate keyboard layouts
//     - HasKeyboardMapInCategory(int)  <- check map presence
//     - GetKeyboardMap(int, int)       <- resolve KeyboardMap
//
//   Rewired.InputAction
//     - _name, _descriptiveName, _type, _behaviorId, _userAssignable,
//       _categoryId                    <- private fields, set via reflection
//
//   Rewired.ActionElementMap
//     - new ActionElementMap(actionId, ControllerElementType.Button, -1)
//       (pre-init keyboard mapping: elementId -1, key set separately)
//     - keyboardKeyCode                <- public setter
//     - modifierKey1                   <- public setter
//
//   Rewired.KeyboardKeyCode / ModifierKey / InputActionType / ControllerElementType
//
//   Plugin (our class)
//     - Log.LogInfo / Log.LogWarning   <- BepInEx logger
//
// ----------------------------------------------------------------------------
// WHY THIS EXISTS:
//
//   The game's Rewired database has no "flight assist" action. To let players
//   bind a key in the native controls menu (instead of an F1 overlay), we
//   append two actions to the database before Rewired finalizes player maps
//   and merges saved bindings. This must happen in InputManager_Base.Awake
//   - the database exists there, but player maps haven't been built yet.
//
// ----------------------------------------------------------------------------
// REGISTRATION LOGIC (per action):
//
//   1. Look up a template action ("Night Vis") to borrow categoryId and
//      behaviorId from. If missing -> return -1 (assist silently disabled).
//
//   2. Search existing actions by name. If found -> reuse its id and skip
//      creation (idempotent across launches).
//
//   3. Otherwise:
//        a. Reflect the six private fields on InputAction. If any field is
//           null (game update renamed them) -> warn and return -1.
//        b. Record existing ids, AddAction(template.categoryId), then find
//           the newly added id via set difference.
//        c. Set the six private fields: name, label, Button, template's
//           behaviorId, userAssignable=true, template's categoryId.
//
//   4. For every keyboard map that already contains the template action:
//        - Skip if the map already has a mapping for our action (so a
//          user's saved rebinding is not clobbered).
//        - Otherwise append a new ActionElementMap with keyboardKeyCode
//          Alpha2 and the given modifier (None for hold, Alt for toggle).
//
//   5. Log "Registered <label> as action <id>".
//
// ----------------------------------------------------------------------------
// ACTION IDS:
//
//   internal static int ActionId  - hold action id (or -1 if registration failed)
//   internal static int ToggleId  - toggle action id (or -1 if registration failed)
//
//   FlightAssistPatch reads these via the action *names* ("AutoLevelToggle",
//   "AutoLevelLatch") using player.GetButton(name), so the ids are only
//   needed for diagnostics / future uses. If registration fails, the ids
//   stay -1 and the corresponding GetButton call returns false.
//
// ----------------------------------------------------------------------------
// DEFAULT KEYBINDS:
//
//   Both actions default to Alpha2 ("2"); Toggle additionally has
//   ModifierKey.Alt. The "Hold" action has ModifierKey.None.
//
//   These defaults are only applied when the map has no existing mapping
//   for the action. Once the player rebinds in Settings → Controls, the
//   saved binding wins and this code skips it (the Any(actionId) check).
//
//   KNOWN CAVEAT: on first launch the game may persist an empty binding
//   for the new action before our loop runs (Rewired saves after Awake),
//   which can make the default key appear blank in the UI. If that
//   happens, either clear the registry key or handle the empty-binding
//   case (keyboardKeyCode == None && elementIdentifierId == -1) by
//   overwriting it in place.
//
// ----------------------------------------------------------------------------
// WHY elementIdentifierId = -1:
//
//   A keyboard mapping in the pre-init database uses -1 as the element
//   identifier; the actual key is resolved later by the input system via
//   keyboardKeyCode. This matches how the game's own keyboard maps are
//   constructed before Rewired builds player maps.
//
// ----------------------------------------------------------------------------
// WHY [HarmonyPriority(Priority.Last)]:
//
//   Other mods may also add actions to Rewired's database during Awake.
//   Running last means our registration sees the final database state
//   (including any actions other mods added), and reduces the chance of
//   id collisions.
//
// ----------------------------------------------------------------------------
// FAILURE MODES (all graceful):
//
//   - userData null                  -> return immediately
//   - template "Night Vis" missing   -> return -1, action not registered
//   - InputAction private fields
//     renamed by game update         -> warn, return -1
//   - Exception anywhere             -> caught, logged as warning; remaining
//                                       action still attempted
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
