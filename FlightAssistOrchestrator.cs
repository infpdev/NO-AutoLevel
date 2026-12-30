// ============================================================================
// FlightAssistOrchestrator.cs  (class FlightAssistPatch)
// Entry point: patches Aircraft.FilterInputs and sends your aircraft to the
// plane or helicopter controller.
//
// Notes:
//   - FlightAssistHeld(): true when latched or the key is held.
//   - IsStalling(): lets the plane controller disengage in a stall.
//   - Sets up the HUD text before either controller runs.
//
// Check these if a game update breaks something:
//   Aircraft: FilterInputs() (patch target), GetControlsFilter()
//   HeloControlsFilter: used to tell helicopters from planes
//   PhysicalAoADisplay: isStalling (private; if renamed, stall check is off)
//   GameManager.IsLocalAircraft()
//   Rewired: ReInput, button "AutoLevelToggle"
//   Ours: PlaneFlightAssist, HeloFlightAssist, Plugin.Latched, HudTextFeedback
// ============================================================================

using System.Reflection;
using AutoLevel;
using HarmonyLib;
using NuclearOption.PhysicalHUD;
using Rewired;

[HarmonyPatch(typeof(Aircraft), nameof(Aircraft.FilterInputs))]
public static class FlightAssistPatch
{
    // --- Reflection ----------------------------------------------------------
    private static readonly FieldInfo IsStallingField = AccessTools.Field(
        typeof(PhysicalAoADisplay),
        "isStalling"
    );

    // True when latched or the key is held
    public static bool FlightAssistHeld()
    {
        if (!ReInput.isReady)
            return false;

        var player = ReInput.players.GetPlayer(0);
        return Plugin.Latched || (player != null && player.GetButton("AutoLevelToggle"));
    }

    // Lets the plane controller disengage in a stall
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
