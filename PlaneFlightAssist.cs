// ============================================================================
// PlaneFlightAssist.cs
// Fixed-wing auto-level: holds level flight (pitch) and wings level (roll).
// Called from FlightAssistPatch.Prefix for non-helicopter aircraft.
//
// Extra features:
//   - Landing: when LandingAssistGate publishes a sink rate (gear down on a
//     runway or carrier approach), pitch flies that instead of level flight.
//   - Disengages (and unlatches) when released, too slow, stalling or on the
//     ground.
//
// Check these if a game update breaks something:
//   Aircraft: controlsFilter, controlInputs (private), CockpitRB(), speed,
//             radarAlt, airDensity
//   ControlsFilter: GetFlyByWire()
//   ControlsFilter.FlyByWire: GetGLimit(), GetTargetPitchAngVel(),
//             GetPitchAngVel(), maxPitchAngularVel, cornerSpeed,
//             limitFactorSmoothed (private); the stick scaling copies Filter()
//   GameManager.IsLocalAircraft()
//   Ours: FlightAssistPatch, LandingAssistGate, Plugin.Latched,
//         HudTextFeedback, Dbg
//
// Signs: nose-up rate and flight path are positive; inputs.pitch > 0 is
// nose-DOWN.
// ============================================================================

using System.Reflection;
using AutoLevel;
using HarmonyLib;
using UnityEngine;

public static class PlaneFlightAssist
{
    // --- Tuning --------------------------------------------------------------
    private const float Tau = 0.45f; // s to close the flight-path error, lower = sharper
    private const float CoastTime = 2f; // s ahead overshoot is predicted
    private const float CoastThreshold = 0.0175f; // rad overshoot that releases the stick fully
    private const float FlareLead = 1f; // s, raise if it still balloons
    private const float MaxPitchRate = 0.7f; // rad/s
    private const float ScaleSmoothTau = 0.25f; // s, release smoothing
    private const float TrimGain = 1.2f; // how fast it removes the last bit of error
    private const float MaxTrimRate = 0.035f; // rad/s (2°/s), limit on that correction
    private const float StuckGammaMin = 0.005f * Mathf.Deg2Rad; // close enough to level
    private const float StuckRateMax = 0.1f * Mathf.Deg2Rad; // slower than this counts as stuck
    private const float StuckDelay = 0.25f; // s stuck before the correction starts
    private const float StuckGammaMax = 3f * Mathf.Deg2Rad; // unstick nudge only works below this error
    private const float RollGain = 0.025f; // how hard it rolls back to wings level
    private const float RollDamping = 0.25f; // resists roll speed
    private const float MinSpeed = 41.67f; // disengages below (150 km/h)
    private const float MaxClimbForLandingDeg = 5f; // landing ignored while climbing steeper
    private const float NoseDownStick = 1f; // 1 = full nose-down
    private const float NoseDownTime = 2f; // s

    // --- State ---------------------------------------------------------------
    private static float nextLogTime;
    private static float noseDownUntil;
    private static Aircraft noseDownAircraft;
    private static float prevTime;
    private static float prevGamma;
    private static float trimRate;
    private static float stuckTime;
    private static float smoothGammaRate;
    private static float scaleSmoothed = 1f;
    private static bool wasLanding;

    // --- Read from the plane (do not tune) -----------------------------------
    private static bool cached;
    private static Aircraft lastAircraft;
    private static Aircraft cachedFor;
    private static float maxPitchAngVel;
    private static float cornerSpeed;
    private static ControlsFilter.FlyByWire cachedFbw;

    // --- Reflection ----------------------------------------------------------
    private static readonly FieldInfo LimitField = AccessTools.Field(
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
        trimRate = 0f;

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

        cachedFbw = fbw;
        cached = true;
    }

    public static void Prefix(Aircraft __instance)
    {
        if (__instance == null || !GameManager.IsLocalAircraft(__instance))
            return;

        // New aircraft (respawn, eject or new session): start with the assist off
        if (__instance != lastAircraft)
        {
            lastAircraft = __instance;
            Plugin.Latched = false;
            LandingAssistGate.Reset();
            AutoThrottle.Reset();
        }

        AutoThrottle.Enforce(
            (ControlInputs)AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(__instance)
        );

        if (Time.time < noseDownUntil && __instance == noseDownAircraft)
        {
            var held = (ControlInputs)
                AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(__instance);
            held.pitch = NoseDownStick;
            return;
        }

        if (
            !FlightAssistPatch.FlightAssistHeld()
            || __instance.speed < MinSpeed
            || FlightAssistPatch.IsStalling(__instance)
            || __instance.radarAlt < 0.25f
        )
        {
            HudTextFeedback.SetActive(false);
            HudTextFeedback.SetLanding(false);
            HudTextFeedback.SetCorrecting(false);
            Plugin.Latched = false;
            scaleSmoothed = 1f;
            trimRate = 0f;

            // Touched down while auto-landing (runway or carrier): close the throttle
            if (wasLanding && __instance.radarAlt < 2f)
            {
                var controls = (ControlInputs)
                    AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(__instance);
                AutoThrottle.SetThrottle(controls, 0f);
                Dbg.Info("[AutoThrottle] touchdown, throttle set to 0");
            }

            if (wasLanding && LandingAssistGate.ShortStrip && __instance.radarAlt < 0.5f)
            {
                noseDownUntil = Time.time + NoseDownTime;
                noseDownAircraft = __instance;
            }

            LandingAssistGate.Reset();
            AutoThrottle.Reset();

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

        float rawGamma = Mathf.Asin(Mathf.Clamp(velocity.y / speed, -1f, 1f));
        float gamma = rawGamma;
        float actualRate = -angularVelocity.x;

        // The gate sets CarrierSink (the sink rate to fly) for any approach
        bool approach = LandingAssistGate.IsLandingApproach(__instance, out float relHeight);
        float? sink = LandingAssistGate.CarrierSink;
        bool isLanding =
            approach && sink.HasValue && rawGamma <= MaxClimbForLandingDeg * Mathf.Deg2Rad;

        HudTextFeedback.SetLanding(isLanding);

        // In landing mode, gamma becomes the error from the wanted descent angle
        if (isLanding)
            gamma -= Mathf.Asin(Mathf.Clamp(sink.Value / speed, -1f, 1f));

        // Reset state on target change, otherwise the jump in gamma shows
        // up as a gammaRate spike and the brake misreads it.
        if (isLanding != wasLanding)
        {
            prevGamma = gamma;
            smoothGammaRate = 0f;
            scaleSmoothed = 1f;
            trimRate = 0f;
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

        bool flare = isLanding && LandingAssistGate.Flaring;

        float predictedGamma = gamma + gammaRate * CoastTime;

        float overshoot = gamma * predictedGamma < 0f ? -Mathf.Sign(gamma) * predictedGamma : 0f;
        float brakeFactor = Mathf.Clamp01(overshoot / CoastThreshold);

        float targetScale = 1f - brakeFactor;
        scaleSmoothed = Mathf.Lerp(
            scaleSmoothed,
            targetScale,
            Time.fixedDeltaTime / (ScaleSmoothTau + Time.fixedDeltaTime)
        );
        // The flare does its own damping, so the release brake is off there
        float scale = flare ? 1f : scaleSmoothed;

        // In the flare, steer on where the flight path is heading
        float error = flare ? gamma + gammaRate * FlareLead : gamma;
        float maxRate = isLanding && !flare ? 0.07f : MaxPitchRate; // about 4°/s
        float wantedRate = Mathf.Clamp(-error / Tau, -maxRate, maxRate) * scale;

        float targetRate = -wantedRate;

        float airspeed = __instance.speed;
        float gRate = cachedFbw.GetGLimit() * 9.81f / Mathf.Max(airspeed, cornerSpeed * 0.75f);
        float q =
            airspeed * airspeed * __instance.airDensity / (cornerSpeed * cornerSpeed * 1.225f);
        if (q < 1f)
            gRate *= Mathf.Clamp(q, 0.3f, 1f);

        float limit = (float)LimitField.GetValue(cachedFbw);
        float fbwScale = Mathf.Max(Mathf.Lerp(maxPitchAngVel, gRate, limit), 0.05f);

        if (
            flare
            || Mathf.Abs(gamma) > StuckGammaMax
            || Mathf.Abs(gammaRate) > StuckRateMax
            || gamma * trimRate < 0f
        )
        {
            trimRate = 0f;
            stuckTime = 0f;
        }
        else if (Mathf.Abs(gamma) > StuckGammaMin)
        {
            stuckTime += Time.fixedDeltaTime;
            if (stuckTime > StuckDelay)
                trimRate = Mathf.Clamp(
                    trimRate + gamma * TrimGain * Time.fixedDeltaTime,
                    -MaxTrimRate,
                    MaxTrimRate
                );
        }

        float stickCmd = Mathf.Clamp((targetRate + trimRate) / fbwScale, -1f, 1f);

        inputs.pitch = stickCmd;

        if (isLanding)
            AutoThrottle.Update(__instance, inputs, flare);
        else
            AutoThrottle.Reset();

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
            string landingInfo =
                isLanding ? $"LAND relH={relHeight:F1}m tgt={sink.Value:F1}m/s | "
                : approach ? "LAND skipped (climb) | "
                : "";
            Dbg.Info(
                $"[AutoLevel] t={Time.time:F2} {__instance.name} | "
                    + landingInfo
                    + $"PathRate={gammaRate * Mathf.Rad2Deg:F2} "
                    + $"γ={gamma * Mathf.Rad2Deg:F2}° | "
                    + $"Rate={actualRate * Mathf.Rad2Deg:F2}°/s | Want={wantedRate * Mathf.Rad2Deg:F2}°/s | "
                    + $"Scale={scale:F2} | "
                    + $"FBW[t={fbwTarget * Mathf.Rad2Deg:F2}, a={fbwActual * Mathf.Rad2Deg:F2}] | "
                    + $"Stick P={inputs.pitch:F3}"
            );
        }
    }
}
