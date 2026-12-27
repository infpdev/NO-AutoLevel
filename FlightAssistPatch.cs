// ============================================================================
// PlayerFlightAssistPatch.cs
// ----------------------------------------------------------------------------
// Harmony entry point. Routes the FilterInputs patch to the correct
// controller based on aircraft type, and exposes shared assist-state
// helpers (latch + stall detection) used by both controllers.
//
// Entry point:
//   [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.FilterInputs))]
//   static void Prefix(Aircraft __instance)
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   Aircraft
//     - Aircraft.FilterInputs()        <- Harmony patch target
//     - Aircraft.GetControlsFilter()   <- public method (type check for heli)
//       If GetControlsFilter() is removed, replace with:
//       AccessTools.Field(typeof(Aircraft), "controlsFilter").GetValue(...)
//     - Aircraft.GetComponentInChildren<PhysicalAoADisplay>() <- stall state
//
//   HeloControlsFilter                 <- type check for heli vs plane
//
//   PhysicalAoADisplay                 <- stall detection source
//     - isStalling                    <- private field, read via reflection
//       If the field is renamed/removed, IsStalling() returns false and the
//       stall gate silently disables itself (assist keeps running).
//
//   GameManager
//     - GameManager.IsLocalAircraft(Aircraft) <- guard against remote aircraft
//
//   Rewired
//     - ReInput.isReady               <- guard before reading players
//     - player.GetButton("AutoLevelToggle") <- manual hold-to-assist input
//
// ----------------------------------------------------------------------------
// ROUTING LOGIC:
//
//   if (__instance == null || !GameManager.IsLocalAircraft(__instance))
//       return;   // ignore remote aircraft
//
//   if (__instance.GetControlsFilter() is HeloControlsFilter)
//       HeloFlightAssist.Prefix(__instance);
//   else
//       PlaneFlightAssist.Prefix(__instance);
//
// ----------------------------------------------------------------------------
// ASSIST STATE:
//
//   FlightAssistHeld()
//     true if Plugin.Latched is set, OR the player is holding the
//     "AutoLevelToggle" button. Controllers call this every frame to decide
//     whether to run their control law.
//
//   IsStalling(aircraft)
//     Reads PhysicalAoADisplay.isStalling via reflection. Controllers use this
//     to gate/disable the assist while the aircraft is stalled. If the
//     reflection lookup fails (field renamed or type not found), returns
//     false - the stall gate degrades to a no-op rather than throwing.
//
// ----------------------------------------------------------------------------
// WHY BRANCHING IS HERE (not inside either controller):
//
//   Keeps both controllers unaware of each other. Plane code never touches
//   helicopter types; heli code never touches FlyByWire fields. If a new
//   aircraft type is added (e.g. tiltrotor with its own controls filter),
//   add a branch here and write a new controller class.
// ============================================================================

using System.Reflection;
using AutoLevel;
using HarmonyLib;
using NuclearOption.PhysicalHUD;
using Rewired;

[HarmonyPatch(typeof(Aircraft), nameof(Aircraft.FilterInputs))]
public static class FlightAssistPatch
{
    private static readonly FieldInfo IsStallingField = AccessTools.Field(
        typeof(PhysicalAoADisplay),
        "isStalling"
    );

    public static bool FlightAssistHeld()
    {
        if (!ReInput.isReady)
            return false;

        var player = ReInput.players.GetPlayer(0);
        return Plugin.Latched || (player != null && player.GetButton("AutoLevelToggle"));
    }

    public static bool IsStalling(Aircraft aircraft)
    {
        if (IsStallingField == null)
            return false;
        var display = aircraft.GetComponentInChildren<PhysicalAoADisplay>();
        if (display == null)
            return false;
        return (bool)IsStallingField.GetValue(display);
    }

    static void Prefix(Aircraft __instance)
    {
        if (__instance == null || !GameManager.IsLocalAircraft(__instance))
            return;

        HudTextFeedback.EnsureInit(__instance);

        if (__instance.GetControlsFilter() is HeloControlsFilter)
            HeloFlightAssist.Prefix(__instance);
        else
            PlaneFlightAssist.Prefix(__instance);
    }
}
