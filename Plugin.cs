using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace AutoLevel
{
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static bool Latched;

        private void Awake()
        {
            Log = Logger;

            var harmony = new Harmony("infpdev.autolevel");
            harmony.PatchAll();

            Log.LogInfo($"Plugin {PluginInfo.PLUGIN_GUID} is loaded!");
        }

        private bool usedToggle;

        private void Update()
        {
            // Debug toggle (F10) - Rewired keyboard directly, NOT an action, so it
            // doesn't show up in the game's rebind menu. F10 because it's a debug key,
            // not a flight control.
            if (
                ReInput.isReady
                && ReInput.controllers.Keyboard != null
                && ReInput.controllers.Keyboard.GetKeyDown(KeyCode.F10)
            )
            {
                Dbg.DebugEnabled = !Dbg.DebugEnabled;
                Log.LogInfo("Debug logging: " + (Dbg.DebugEnabled ? "ON" : "OFF"));
            }

            int toggleId = KeyActionPatch.ToggleId;
            int holdId = KeyActionPatch.ActionId;
            if (toggleId < 0 || holdId < 0 || !ReInput.isReady)
                return;

            var player = ReInput.players.GetPlayer(0);

            if (player.GetButtonDown(toggleId))
            {
                Latched = !Latched;
                usedToggle = true;
                Log.LogInfo("AutoLevel toggle: " + (Latched ? "ON" : "OFF"));
            }
            else if (Latched && !usedToggle && player.GetButtonDown(holdId))
            {
                Latched = false;
                Log.LogInfo("AutoLevel toggle: OFF (hold key)");
            }

            // Wait until both are released, so letting go of Alt before 2
            // doesn't count as a fresh press of 2
            if (!player.GetButton(toggleId) && !player.GetButton(holdId))
                usedToggle = false;
        }
    }
}
