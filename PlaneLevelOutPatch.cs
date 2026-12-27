// ============================================================================
// PlaneLevelOutPatch.cs
// ----------------------------------------------------------------------------
// Fixed-wing auto-leveling controller. Handles pitch (flight-path angle -> 0)
// and roll (wing-level) for non-helicopter aircraft. Overwrites pitch and
// roll inputs directly once engaged.
//
// During a landing approach (when the game has cleared this aircraft for
// landing and it is in the approach window), the pitch target shifts from
// level flight (gamma = 0) to a gentle descent (-1 m/s vertical speed), so
// the aircraft settles into a nose-up flare attitude instead of nose-level.
//
// Entry point:
//   public static void Prefix(Aircraft __instance)
//   Called by PlayerFlightAssistPatch.Prefix when the aircraft is NOT a heli.
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   Aircraft
//     - Aircraft.FilterInputs()        <- Harmony patch target (orchestrator)
//     - Aircraft.controlsFilter        <- private field, AccessTools
//     - Aircraft.controlInputs         <- private field, AccessTools
//     - Aircraft.CockpitRB()           <- public method, returns Rigidbody
//     - Aircraft.speed                 <- public field
//     - Aircraft.radarAlt              <- public field (disengage gate)
//     - Aircraft.airDensity            <- public field (FBW scale calc)
//     - Aircraft.transform             <- Unity Transform
//
//   ControlsFilter
//     - ControlsFilter.GetFlyByWire()  <- public method
//     - ControlsFilter.FlyByWire       <- nested class (public)
//         .GetGLimit()                 <- public method (main loop gRate)
//         .GetTargetPitchAngVel()      <- public method (log only)
//         .GetPitchAngVel()            <- public method (log only)
//         .maxPitchAngularVel          <- private field (reflection)
//         .cornerSpeed                 <- private field (reflection)
//         .pFactorFast                 <- private field (reflection, DEAD CACHE)
//         .limitFactorSmoothed         <- private field (reflection)
//
//   GameManager
//     - GameManager.IsLocalAircraft(Aircraft) <- public static method
//
//   ControlInputs  (class, reference type)
//     - .pitch                       <- float field, overwritten each frame
//     - .roll                        <- float field, added to each frame
//
//   FlightAssistPatch (our class)
//     - FlightAssistHeld()           <- latch OR manual-hold check
//     - IsStalling(Aircraft)         <- stall gate (reflection on
//                                       PhysicalAoADisplay.isStalling)
//
//   LandingAssistGate (our class)
//     - IsLandingApproach            <- bool static. True when the game's
//                                       AirbaseOverlay.landing flag is set
//                                       for the local aircraft. Updated by
//                                       a Harmony Postfix on
//                                       AirbaseOverlay.UpdateNearestAirbase.
//                                       Shifts the pitch target from level
//                                       flight to a -1 m/s descent.
//
//   Plugin (our class)
//     - Latched                      <- bool latch state, cleared on disengage
//
//   HudTextFeedback (our class)
//     - SetActive(bool)              <- on-screen indicator toggle
//
//   Dbg (our class)
//     - Info(string)                 <- log helper
//
// ----------------------------------------------------------------------------
// WHY THESE DEPENDENCIES EXIST (what breaks if a field is renamed):
//
//   controlsFilter             -> null ref if removed; EnsureCached() bails
//   controlInputs              -> null ref if removed; all writes become no-ops
//   FlyByWire.cornerSpeed      -> null -> fallback 170f (used in gRate + q)
//   FlyByWire.maxPitchAngularVel -> null -> fallback 1f (guard + Lerp)
//   FlyByWire.pFactorFast      -> null -> fallback 10f (cached, never read)
//   FlyByWire.limitFactorSmoothed -> null -> LimitField.GetValue throws,
//                                     NOT caught, wrap in try/catch if removed
//   GetFlyByWire()             -> null -> EnsureCached() bails, assist disabled
//   GetGLimit()                -> called every frame in main loop; if it
//                                 throws, Prefix throws (Harmony catches, so
//                                 the patch is no-op that frame)
//   PhysicalAoADisplay.isStalling -> null field -> IsStalling() returns false
//                                     (stall gate degrades to a no-op)
//   Aircraft.radarAlt          -> field removed -> compile error (must re-patch)
//   Aircraft.airDensity        -> field removed -> compile error (must re-patch)
//
// DEAD CACHE: pFactorFast is read from the FBW in EnsureCached and stored to
// the static, but never read anywhere else. Safe to remove the field read
// and the static, currently does nothing.
//
// If any of these fail, the assist gracefully degrades (falls back to defaults
// or disables itself). No hard crashes expected unless a method signature
// changes incompatibly.
//
// ----------------------------------------------------------------------------
// ENGAGE / DISENGAGE:
//
//   Disengaged when any of:
//     - FlightAssistHeld() is false
//     - aircraft.speed < MinSpeed (41.67 m/s ~ 150 km/h)
//     - FlightAssistPatch.IsStalling(aircraft) is true
//     - aircraft.radarAlt < 0.25 (metres)
//
//   On disengage:
//     - scaleSmoothed = 1f   (re-arm the brake so next engage starts full)
//     - HudTextFeedback.SetActive(false)
//     - Plugin.Latched = false
//
//   Note: the latch is cleared on ANY disengage reason, including low speed
//   and manual toggle-off. If you want stall-only unlatch, move the
//   `Plugin.Latched = false` into the IsStalling branch.
//
//   Note: the radarAlt < 0.25 disengage fires before landing mode ever gets
//   a chance to run near touchdown. LandingAssistGate.IsLandingApproach is
//   true for radarAlt 0.2 to 20 m, so there is only a 0.05 m sliver where
//   landing mode is active. In practice, landing mode helps during approach
//   (from 20 m down to 0.25 m), then disengages and the plane flies
//   manually for the last few feet. If you want nose-leveling all the way
//   to touchdown, you would need to exempt the radarAlt gate when landing.
//
// ----------------------------------------------------------------------------
// LANDING MODE (descent target):
//
//   When LandingAssistGate.IsLandingApproach is true, the pitch target
//   shifts from level flight (gamma = 0) to a -1 m/s descent:
//
//     targetGamma = asin(-1 / speed)      (radians, nose-UP positive)
//     gamma      -= targetGamma           (gamma becomes error from target)
//
//   Downstream (gammaRate, predictedGamma, overshoot, scale, wantedRate,
//   stuck override) operates on the error rather than the angle. gamma = 0
//   means "at target", gamma > 0 means "above target" (need to pitch down),
//   gamma < 0 means "below target" (need to pitch up).
//
//   Why: during a landing approach at 150-250 km/h, gamma and nose pitch
//   diverge. Leveling gamma to 0 (which is what normal mode does) would
//   keep the flight path level, nose up by AoA. Leveling nose pitch to 0
//   (which the previous version did) keeps the nose level but lets the
//   flight path descend at -AoA - a steep descent. Targeting -1 m/s VS
//   instead gives a gentle descent, and the nose naturally sits up by AoA.
//
//   transition (wasLanding):
//     When IsLandingApproach flips (landing starts or ends), the target
//     gamma jumps by targetGamma (~1° at approach speed). That jump would
//     appear as a ~5°/s spike in gammaRate (smoothed), which the overshoot
//     predictor misreads. On transition, prevGamma is reset to the current
//     error and smoothGammaRate / scaleSmoothed to 0 / 1, so the next frame
//     sees no rate spike. Without this, the assist would twitch the stick
//     briefly at each mode switch.
//
// ----------------------------------------------------------------------------
// CONTROL LAW (as implemented, pitch only, roll is separate):
//
//   gamma       = asin(velocity.y / speed)             flight path angle
//                 [minus targetGamma if landing]
//   actualRate  = -angularVelocity.x                   nose-up positive
//   gammaRate   = Lerp(smoothGammaRate,
//                      (gamma - prevGamma)/dt, dt/(0.15+dt))
//                                                      smoothed diff
//   predictedGamma = gamma + gammaRate * CoastTime     linear extrapolation
//   overshoot   = -sign(gamma) * predictedGamma        if sign flips
//                 else 0
//   brakeFactor = clamp01(overshoot / CoastThreshold)
//   targetScale = 1 - brakeFactor
//   scale       = Lerp(scaleSmoothed, targetScale,
//                      dt / (ScaleSmoothTau + dt))
//   wantedRate  = clamp(-gamma / Tau, +/-MaxPitchRate) * scale
//   targetRate  = -wantedRate                          stick convention
//
//   FBW scale:
//     gRate     = GetGLimit() * 9.81 / max(airspeed, cornerSpeed*0.75)
//     q         = airspeed^2 * airDensity
//                 / (cornerSpeed^2 * 1.225)
//     if q < 1: gRate *= clamp(q, 0.3, 1)
//     limit     = limitFactorSmoothed (reflection)
//     fbwScale  = max(Lerp(maxPitchAngVel, gRate, limit), 0.05)
//
//   stickCmd = clamp(targetRate / fbwScale, -1, 1)
//   [stuck override, see below]
//   inputs.pitch = stickCmd
//
//   Roll (additive):
//     levelUp        = ProjectOnPlane(worldUp, plane.forward).normalized
//     rollAngle      = SignedAngle(plane.up, levelUp, plane.forward)
//     rollCorrection = -rollAngle*RollGain + angularVelocity.z*RollDamping
//     inputs.roll    = clamp(inputs.roll + clamp(rollCorrection, -1, 1),
//                            -1, 1)
//
//   NOTE: pitch is OVERWRITTEN, roll is ADDITIVE. Pitch uses the FBW scale
//   to command a rate directly; roll nudges the existing stick.
//
//   SIGN CONVENTION (critical, do not flip):
//     actualRate > 0  means nose-UP
//     inputs.pitch > 0 means nose-DOWN (game convention)
//     wantedRate is nose-UP positive, targetRate = -wantedRate puts it in
//     stick convention, then divided by fbwScale
//     gamma is nose-UP positive, both as flight-path angle and as error
//
// ----------------------------------------------------------------------------
// COASTING (proportional anti-overshoot brake):
//
//   If the linear prediction says gamma will flip sign within CoastTime,
//   overshoot ramps from 0 to CoastThreshold and brakeFactor ramps from
//   0 to 1. scale = 1 - brakeFactor scales wantedRate down accordingly.
//   Continuous, no boolean gate, no stick chatter.
//
//   Why the scale is smoothed (ScaleSmoothTau):
//     The raw formula is very sensitive to gammaRate noise. A 0.5 deg/s
//     change in gammaRate moves predictedGamma by CoastTime * 0.5 = 1 deg,
//     which is the entire CoastThreshold. So finite-difference jitter in
//     gammaRate (the 0.15s smoothing isn't enough at high FBW gains) can
//     drive the raw scale 0 <-> 1 at ~5 Hz, which bangs the stick, which
//     drives the FBW rate, which bangs gammaRate more. Scale smoothing
//     breaks that limit cycle.
//
// ----------------------------------------------------------------------------
// STUCK OVERRIDE:
//
//   At high speed the FBW filters small stick commands. With stick ~0.004
//   (base proportional near gamma ~ 0.02 deg) the FBW responds at ~0.04 deg/s,
//   so gamma sits at 0.02 deg forever and VS sits at ~0.07 m/s (visually
//   level but never actually zero). Stick 0.03 gets the FBW's attention,
//   gamma moves, rate gate kills the boost.
//
//   Gate (all three must hold):
//     |gamma| < StuckGammaMax      (near target, not a big maneuver)
//     |gamma| > StuckGammaMin      (not already at the residual)
//     |gammaRate| < StuckRateMax   (plane is actually stuck, not closing)
//
//   Action: if |stickCmd| < MinStuckStick, raise it to MinStuckStick in
//   sign(gamma) direction (the direction that reduces |gamma|).
//
//   In landing mode, gamma is error from descent target, so the gate and
//   the boost direction track the error instead of the raw angle. Same
//   logic, same sign convention, same behaviour - it just nudges the
//   plane toward the descent target instead of toward level.
//
//   NO LATCH, NO MEMORY. The boost is dropped the moment any of the three
//   gates fails. Specifically:
//     - gamma reaches StuckGammaMin      -> boost off ("at target")
//     - gamma drifts past StuckGammaMax  -> boost off ("left the zone")
//     - plane starts moving              -> boost off (rate gate)
//   Not carried over to gamma=0; not carried over past 3 deg. It's a
//   per-frame nudge, not a state.
//
// ----------------------------------------------------------------------------
// TUNING CONSTANTS (actual values in code):
//
//   Tau            = 0.45f         proportional time constant
//   CoastTime      = 2f            prediction horizon (seconds)
//   CoastThreshold = 0.0175f       ~1 deg predicted overshoot = full brake
//   MaxPitchRate   = 0.7f          rad/s rate clamp
//
//   StuckGammaMax  = 3 deg         stuck zone upper bound
//   StuckGammaMin  = 0.005 deg      stuck zone lower bound
//   StuckRateMax   = 0.3 deg/s     stuck rate gate
//   MinStuckStick  = 0.02f         stick floor to break FBW deadzone
//
//   ScaleSmoothTau = 0.25s         scale smoothing tau
//
//   RollGain       = 0.025f
//   RollDamping    = 0.25f
//
//   MinSpeed       = 41.67f m/s    (150 km/h)
//
// If flutter returns during convergence: raise ScaleSmoothTau (0.25 -> 0.4)
// or lower CoastThreshold (0.0175 -> 0.01).
// If sluggish convergence: lower Tau (0.45 -> 0.35) or lower ScaleSmoothTau.
// If gamma still sits at the residual after landing: raise MinStuckStick
// (0.03 -> 0.05) or lower StuckGammaMin (0.05 -> 0.02 deg).
// If the stuck override fires too eagerly: lower StuckGammaMax (3 -> 1 deg).
//
// Landing descent target (-1 m/s) is hardcoded in the landing block. If
// 1 m/s feels too slow (20 s from 20 m), try -2 or -3 m/s for a quicker
// flare. At approach speed (~70 m/s) -1 m/s is a ~0.8 deg descent, -3 m/s
// is ~2.5 deg. The nose attitude rises by roughly AoA on top of whatever
// descent angle you pick.
//
// ============================================================================

using AutoLevel;
using HarmonyLib;
using UnityEngine;

public static class PlaneFlightAssist
{
    private static float nextLogTime;

    private static bool cached;
    private static float maxPitchAngVel;
    private static float cornerSpeed;
    private static float pFactorFast;
    private static Aircraft cachedFor;

    private const float Tau = 0.45f;
    private const float CoastTime = 2f;
    private const float CoastThreshold = 0.0175f; // ~1° predicted overshoot
    private const float MaxPitchRate = 0.7f;

    private const float StuckGammaMax = 3f * Mathf.Deg2Rad;
    private const float StuckGammaMin = 0.005f * Mathf.Deg2Rad;
    private const float StuckRateMax = 0.3f * Mathf.Deg2Rad;
    private const float MinStuckStick = 0.02f;

    private const float ScaleSmoothTau = 0.25f; // rate-limits scale, breaks flutter loop

    private const float RollGain = 0.025f;
    private const float RollDamping = 0.25f;

    private const float MinSpeed = 41.67f; // 150 km/h
    private const float LandingDescentTarget = -1f; // m/s VS target during landing

    private static float prevTime;
    private static float prevGamma;
    private static float smoothGammaRate;
    private static float scaleSmoothed = 1f;
    private static bool wasLanding;

    private static ControlsFilter.FlyByWire cachedFbw;
    private static readonly System.Reflection.FieldInfo LimitField = AccessTools.Field(
        typeof(ControlsFilter.FlyByWire),
        "limitFactorSmoothed"
    );

    private static void EnsureCached(Aircraft aircraft)
    {
        if (cached && cachedFor == aircraft)
            return;
        cached = false;
        cachedFor = aircraft;
        maxPitchAngVel = 0f;
        scaleSmoothed = 1f;

        var filter = (ControlsFilter)
            AccessTools.Field(typeof(Aircraft), "controlsFilter").GetValue(aircraft);
        if (filter == null)
            return;
        var fbw = filter.GetFlyByWire();
        if (fbw == null)
            return;

        var maxField = AccessTools.Field(typeof(ControlsFilter.FlyByWire), "maxPitchAngularVel");
        var cornerField = AccessTools.Field(typeof(ControlsFilter.FlyByWire), "cornerSpeed");
        maxPitchAngVel = maxField != null ? (float)maxField.GetValue(fbw) : 1f;
        cornerSpeed = cornerField != null ? (float)cornerField.GetValue(fbw) : 170f;

        var pField = AccessTools.Field(typeof(ControlsFilter.FlyByWire), "pFactorFast");
        pFactorFast = pField != null ? (float)pField.GetValue(fbw) : 10f;
        if (pFactorFast <= 0.1f)
            pFactorFast = 10f;

        cachedFbw = fbw;
        cached = true;
    }

    public static void Prefix(Aircraft __instance)
    {
        if (__instance == null || !GameManager.IsLocalAircraft(__instance))
            return;

        if (
            !FlightAssistPatch.FlightAssistHeld()
            || __instance.speed < MinSpeed
            || FlightAssistPatch.IsStalling(__instance)
            || __instance.radarAlt < 0.25f
        )
        {
            HudTextFeedback.SetActive(false);
            Plugin.Latched = false;
            scaleSmoothed = 1f;
            wasLanding = false;
            return;
        }

        var rb = __instance.CockpitRB();
        if (rb == null)
            return;

        EnsureCached(__instance);
        if (maxPitchAngVel <= 0f)
            return;

        HudTextFeedback.SetActive(true);

        var inputs = (ControlInputs)
            AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(__instance);
        Transform plane = __instance.transform;

        Vector3 velocity = rb.linearVelocity;
        Vector3 angularVelocity = plane.InverseTransformDirection(rb.angularVelocity);
        float speed = Mathf.Max(velocity.magnitude, 1f);

        float gamma = Mathf.Asin(Mathf.Clamp(velocity.y / speed, -1f, 1f));
        float actualRate = -angularVelocity.x;

        // Landing: target a gentle descent instead of level flight. gamma
        // becomes error-from-target; downstream logic targets gamma = 0
        // which now means "at descent target". Nose stays slightly up
        // because of natural AoA at the descent attitude.
        bool isLanding = LandingAssistGate.IsLandingApproach(__instance);
        if (isLanding)
        {
            float targetGamma = Mathf.Asin(Mathf.Clamp(LandingDescentTarget / speed, -1f, 1f));
            gamma -= targetGamma;
        }

        // Reset state on target change, otherwise the jump in gamma shows
        // up as a gammaRate spike and the brake misreads it.
        if (isLanding != wasLanding)
        {
            prevGamma = gamma;
            smoothGammaRate = 0f;
            scaleSmoothed = 1f;
        }
        wasLanding = isLanding;

        bool fresh = Time.fixedTime - prevTime < 0.1f;
        float rawGammaRate = fresh ? (gamma - prevGamma) / Time.fixedDeltaTime : 0f;
        smoothGammaRate = fresh
            ? Mathf.Lerp(
                smoothGammaRate,
                rawGammaRate,
                Time.fixedDeltaTime / (0.15f + Time.fixedDeltaTime)
            )
            : 0f;
        float gammaRate = smoothGammaRate;

        prevTime = Time.fixedTime;
        prevGamma = gamma;

        float predictedGamma = gamma + gammaRate * CoastTime;

        float overshoot = gamma * predictedGamma < 0f ? -Mathf.Sign(gamma) * predictedGamma : 0f;
        float brakeFactor = Mathf.Clamp01(overshoot / CoastThreshold);

        // Rate-limit the scale. The raw coasting formula is very sensitive to
        // gammaRate noise (a 0.5°/s change → 1° prediction change → full
        // 0↔1 scale swing), which causes stick→FBW→gammaRate→scale limit
        // cycle during convergence. Smoothing the scale breaks the loop.
        float targetScale = 1f - brakeFactor;
        scaleSmoothed = Mathf.Lerp(
            scaleSmoothed,
            targetScale,
            Time.fixedDeltaTime / (ScaleSmoothTau + Time.fixedDeltaTime)
        );
        float scale = scaleSmoothed;

        float wantedRate = Mathf.Clamp(-gamma / Tau, -MaxPitchRate, MaxPitchRate) * scale;

        float targetRate = -wantedRate;

        float airspeed = __instance.speed;
        float gRate = cachedFbw.GetGLimit() * 9.81f / Mathf.Max(airspeed, cornerSpeed * 0.75f);
        float q =
            airspeed * airspeed * __instance.airDensity / (cornerSpeed * cornerSpeed * 1.225f);
        if (q < 1f)
            gRate *= Mathf.Clamp(q, 0.3f, 1f);

        float limit = (float)LimitField.GetValue(cachedFbw);
        float fbwScale = Mathf.Max(Mathf.Lerp(maxPitchAngVel, gRate, limit), 0.05f);

        float stickCmd = Mathf.Clamp(targetRate / fbwScale, -1f, 1f);

        bool nearZero = Mathf.Abs(gamma) < StuckGammaMax;
        bool notAtZero = Mathf.Abs(gamma) > StuckGammaMin;
        bool notClosing = Mathf.Abs(gammaRate) < StuckRateMax;
        if (nearZero && notAtZero && notClosing)
        {
            float correctDir = Mathf.Sign(gamma);
            if (Mathf.Abs(stickCmd) < MinStuckStick)
                stickCmd = correctDir * MinStuckStick;
        }

        inputs.pitch = stickCmd;

        Vector3 levelUp = Vector3.ProjectOnPlane(Vector3.up, plane.forward).normalized;
        float rollAngle = Vector3.SignedAngle(plane.up, levelUp, plane.forward);
        float rollCorrection = -rollAngle * RollGain + angularVelocity.z * RollDamping;
        inputs.roll = Mathf.Clamp(inputs.roll + Mathf.Clamp(rollCorrection, -1f, 1f), -1f, 1f);

        if (Time.time >= nextLogTime)
        {
            nextLogTime = Time.time + 0.05f;
            var filter = (ControlsFilter)
                AccessTools.Field(typeof(Aircraft), "controlsFilter").GetValue(__instance);
            var fbw = filter?.GetFlyByWire();
            float fbwTarget = fbw?.GetTargetPitchAngVel() ?? 0f;
            float fbwActual = fbw?.GetPitchAngVel() ?? 0f;
            Dbg.Info(
                $"[AutoLevel] t={Time.time:F2} {__instance.name} | PathRate={gammaRate * Mathf.Rad2Deg:F2} "
                    + $"γ={gamma * Mathf.Rad2Deg:F2}° | "
                    + $"Rate={actualRate * Mathf.Rad2Deg:F2}°/s | Want={wantedRate * Mathf.Rad2Deg:F2}°/s | "
                    + $"Scale={scale:F2} | "
                    + $"FBW[t={fbwTarget * Mathf.Rad2Deg:F2}, a={fbwActual * Mathf.Rad2Deg:F2}] | "
                    + $"Stick P={inputs.pitch:F3}"
            );
        }
    }
}
