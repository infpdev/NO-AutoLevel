// ============================================================================
// LandingAssistGate.cs
// ----------------------------------------------------------------------------
// Heuristic detector for "aircraft is on a landing approach". Shared logic
// for both fixed-wing and VTOL aircraft. No Harmony patches, no game-state
// reads - just a per-frame check on gear, altitude, proximity to an airbase,
// and distance to the nearest landing runway.
//
// Why not use the game's own landing flag:
//   AirbaseOverlay.landing requires the aircraft to stay inside the approach
//   cone (aligned within ~37 deg of runway heading, within 2500 m of a
//   runway endpoint, heading toward midpoint) while above 10 m. Players who
//   don't fly a straight-in glideslope trip "Aborted Landing" and the flag
//   clears. VTOL aircraft never set it at all (the game skips them via the
//   !verticalLanding gate). A lenient heuristic works for both, at the cost
//   of firing whenever gear is down near a runway.
//
// Exposes IsLandingApproach(aircraft) to the plane controller.
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   Aircraft
//     - gearDeployed                  <- public bool field
//     - radarAlt                      <- public float field
//     - speed                         <- public float field (log only)
//     - transform                     <- Unity Transform
//     - NetworkHQ                     <- field, network HQ for the aircraft
//
//   Airbase
//     - runways                       <- public Runway[] field
//
//   Airbase.Runway
//     - Landing                       <- public bool field (runway supports
//                                        landing)
//     - GetNearestPoint(Transform, bool) <- public method, distance check
//
//   NetworkHQ (on aircraft.NetworkHQ)
//     - AnyNearAirbase(Vector3, out Airbase) <- public method
//
// ----------------------------------------------------------------------------
// WHY THESE DEPENDENCIES EXIST (what breaks if a field is renamed):
//
//   gearDeployed         -> compile error if renamed.
//   radarAlt             -> compile error if renamed.
//   NetworkHQ            -> compile error if renamed.
//   AnyNearAirbase       -> compile error if renamed.
//   runways              -> compile error if renamed.
//   Landing              -> compile error if renamed.
//   GetNearestPoint      -> compile error if renamed.
//
// ----------------------------------------------------------------------------
// CONDITIONS (all must pass):
//
//   gearDeployed                     gear is down
//   radarAlt in [0.25, 150] m         low enough to be on final, high enough
//                                    to allow the whole descent
//   NetworkHQ.AnyNearAirbase         near some airbase
//   nearest landing runway           airbase has at least one runway with
//                                    Landing = true
//   distance to that runway <= 2500  m  within the same range the game uses
//
// ----------------------------------------------------------------------------
// NOTE:
//
//   The gate is deliberately permissive: gear down near a runway at low
//   altitude counts as "landing". Flying a low pass over an airbase with
//   gear down will trigger landing mode even if you're not actually
//   landing. That's the trade - reliable detection for both aircraft types,
//   at the cost of false positives during low passes. If you don't want
//   that, raise gear first.
//
//   VTOL aircraft slow below MinSpeed during hover, which will disengage
//   the plane controller entirely. If you want the assist to stay engaged
//   during VTOL hover, lower MinSpeed in PlaneLevelOutPatch or exempt VTOL
//   from that gate.
//
// ============================================================================

using AutoLevel;
using UnityEngine;

public static class LandingAssistGate
{
    // Landing approach tuning
    private const float RadarAltMin = 0.25f;
    private const float RadarAltMax = 150f;
    private const float RunwayRange = 2500f;

    // Logging state
    private static float lastLog;

    public static bool IsLandingApproach(Aircraft aircraft)
    {
        if (aircraft == null)
            return false;

        if (!aircraft.gearDeployed)
        {
            LogIfSlow("gear not deployed", aircraft);
            return false;
        }

        if (aircraft.radarAlt < RadarAltMin || aircraft.radarAlt > RadarAltMax)
        {
            LogIfSlow("radarAlt out of range", aircraft);
            return false;
        }

        if (aircraft.NetworkHQ == null)
        {
            LogIfSlow("NetworkHQ null", aircraft);
            return false;
        }

        if (
            !aircraft.NetworkHQ.AnyNearAirbase(aircraft.transform.position, out Airbase airbase)
            || airbase == null
        )
        {
            LogIfSlow("not near airbase", aircraft);
            return false;
        }

        float nearestDist = float.MaxValue;
        foreach (var runway in airbase.runways)
        {
            if (runway == null || !runway.Landing)
                continue;
            Vector3 nearest = runway.GetNearestPoint(aircraft.transform, extend: true);
            float d = Vector3.Distance(nearest, aircraft.transform.position);
            if (d < nearestDist)
                nearestDist = d;
        }

        if (nearestDist == float.MaxValue)
        {
            LogIfSlow("no landing runway at airbase", aircraft);
            return false;
        }

        if (nearestDist > RunwayRange)
        {
            LogIfSlow($"too far from runway ({nearestDist:F0} m > {RunwayRange} m)", aircraft);
            return false;
        }

        if (Time.time - lastLog > 2f)
        {
            Dbg.Info(
                $"[LandingAssistGate] landing approach: {aircraft.name}, "
                    + $"radarAlt={aircraft.radarAlt:F1}, "
                    + $"distToRunway={nearestDist:F0} m"
            );
            lastLog = Time.time;
        }
        return true;
    }

    private static void LogIfSlow(string reason, Aircraft aircraft)
    {
        if (Time.time - lastLog > 2f)
        {
            Dbg.Info(
                $"[LandingAssistGate] landing rejected: {reason} "
                    + $"(aircraft={aircraft.name}, speed={aircraft.speed:F1}, radarAlt={aircraft.radarAlt:F1})"
            );
            lastLog = Time.time;
        }
    }
}
