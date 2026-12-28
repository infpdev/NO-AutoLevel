// ============================================================================
// LandingAssistGate.cs
// Decides when auto-landing can engage and what sink rate to fly. Called by
// PlaneFlightAssist, which does the actual flying.
//
// Extra features:
//   - Land runways: straight glide to the aim point, eases off from 10 m, then
//     holds the touchdown sink rate. Lands from either end.
//   - Carriers: straight glide to the deck with no flare, corrected for the
//     ship's movement.
//   - Engages only with gear down, lined up, and on a 2-6 degree slope. Looser
//     limits once engaged, so it doesn't flicker.
//   - CarrierSink holds the sink rate for BOTH runway types (null = no landing).
//   - Logs why an approach was accepted or rejected, once a second.
//
// Check these if a game update breaks something:
//   Aircraft: gearDeployed, NetworkHQ, CockpitRB(), transform,
//             definition.spawnOffset, speed, radarAlt
//   FactionHQ: GetAirbases()
//   Airbase: runways, AttachedAirbase (true for carriers)
//   Airbase.Runway: airbase, Landing, Start, End
//   Ours: Dbg
// ============================================================================

using System.Collections.Generic;
using AutoLevel;
using UnityEngine;

public static class LandingAssistGate
{
    private const float RelHeightMin = 0.25f;
    private const float RelHeightMax = 200f;

    private const float RunwayRangeMax = 5000f; // to the aim point

    // Land approach
    private const float LandAimPastStart = 0f; // touchdown, metres past the threshold
    private const float LandMaxSide = 60f;
    private const float FlareStartHeight = 10f;
    private const float FlareEndHeight = 5f;
    private const float TouchdownSink = -1f;

    // Carrier approach: a straight glide slope to a fixed point on the deck
    private const float CarrierAimPastStart = 0f; // touchdown, metres past the deck start
    private const float CarrierMinSlopeDeg = 2f; // engage window
    private const float CarrierMaxSlopeDeg = 6f;
    private const float CarrierHoldMaxSlopeDeg = 12f;
    private const float CarrierMaxSide = 20f;
    private const float CarrierFreezeDist = 80f; // keep the last sink rate this close in

    // Sink rate to fly (m/s, negative) on any approach, otherwise null
    public static float? CarrierSink { get; private set; }
    private static float lastCarrierSink;

    private struct DeckTrack
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public float Time;
        public bool Valid;
    }

    private static readonly Dictionary<Airbase.Runway, DeckTrack> decks =
        new Dictionary<Airbase.Runway, DeckTrack>();

    private static float nextLog;
    private static Aircraft engagedAircraft;
    private static Airbase.Runway engagedRunway;

    public static bool IsLandingApproach(Aircraft aircraft, out float relHeight)
    {
        relHeight = 0f;
        CarrierSink = null;
        if (aircraft == null)
            return false;

        if (!aircraft.gearDeployed)
            return Reject("gear not deployed", aircraft);

        if (aircraft.NetworkHQ == null)
            return Reject("NetworkHQ null", aircraft);

        var rb = aircraft.CockpitRB();
        if (rb == null)
            return Reject("no rigidbody", aircraft);

        Vector3 position = aircraft.transform.position;
        Vector3 flatVelocity = Vector3.ProjectOnPlane(rb.linearVelocity, Vector3.up);
        float groundSpeed = flatVelocity.magnitude;
        if (groundSpeed < 1f)
            return Reject("not moving", aircraft);

        bool wasEngaged = engagedAircraft == aircraft && engagedRunway != null;

        // Details of the closest candidate, for the log
        float bestMiss = float.MaxValue;
        string bestInfo = "no landing runway in range";

        foreach (Airbase airbase in aircraft.NetworkHQ.GetAirbases())
        {
            if (airbase == null || airbase.runways == null)
                continue;

            foreach (var runway in airbase.runways)
            {
                if (runway == null || !runway.Landing || runway.Start == null || runway.End == null)
                    continue;

                bool carrier = runway.airbase != null && runway.airbase.AttachedAirbase;
                bool held = wasEngaged && runway == engagedRunway;
                if (
                    TryGlide(
                        aircraft,
                        runway,
                        rb.linearVelocity,
                        carrier,
                        held,
                        out float height,
                        out float sink,
                        out float miss,
                        out string info
                    )
                )
                {
                    engagedAircraft = aircraft;
                    engagedRunway = runway;
                    relHeight = height;
                    CarrierSink = sink;
                    Log($"{(carrier ? "carrier" : "landing")} approach: {info}", aircraft);
                    return true;
                }

                if (miss < bestMiss)
                {
                    bestMiss = miss;
                    bestInfo = info;
                }
            }
        }

        return Reject(bestInfo, aircraft);
    }

    private static bool TryGlide(
        Aircraft aircraft,
        Airbase.Runway runway,
        Vector3 velocity,
        bool carrier,
        bool held,
        out float height,
        out float sink,
        out float miss,
        out string info
    )
    {
        height = 0f;
        sink = 0f;
        miss = float.MaxValue;
        info = "no landing runway in range";

        Vector3 start = runway.Start.position;
        Vector3 end = runway.End.position;

        // Measure how fast the ship is moving
        Vector3 shipVelocity = Vector3.zero;
        if (carrier)
        {
            float now = Time.fixedTime;
            decks.TryGetValue(runway, out DeckTrack deck);
            float dt = now - deck.Time;
            if (dt > 0f)
            {
                Vector3 v = (start - deck.Position) / dt;
                // A gap or a jump means the old sample is useless
                bool usable = dt < 0.5f && v.magnitude < 40f;
                if (usable)
                {
                    deck.Velocity = deck.Valid ? Vector3.Lerp(deck.Velocity, v, 0.1f) : v;
                    deck.Valid = true;
                }
                else if (dt >= 0.5f)
                    deck.Valid = false; // old data; a single jump is just ignored
                deck.Position = start;
                deck.Time = now;
                decks[runway] = deck;
            }

            if (!deck.Valid)
                return false;
            shipVelocity = deck.Velocity;
        }
        else if (Vector3.Dot(velocity, end - start) < 0f)
        {
            // Land from whichever end we are flying away from
            (start, end) = (end, start);
        }

        Vector3 strip = Vector3.ProjectOnPlane(end - start, Vector3.up);
        float length = strip.magnitude;
        if (length < 1f)
            return false;
        Vector3 dir = strip / length;

        float aimOffset = carrier
            ? CarrierAimPastStart
            : Mathf.Min(LandAimPastStart, length * 0.4f);
        Vector3 aim = start + (end - start).normalized * aimOffset;
        Vector3 position = aircraft.transform.position;
        Vector3 toAim = Vector3.ProjectOnPlane(aim - position, Vector3.up);
        float dist = Vector3.Dot(toAim, dir); // positive = still ahead
        if (dist > RunwayRangeMax || dist < (carrier ? -20f : -300f))
            return false;

        Vector3 relative = Vector3.ProjectOnPlane(velocity - shipVelocity, Vector3.up);
        float closing = Vector3.Dot(relative, dir);
        if (closing < 10f)
            return false;

        height = position.y - aircraft.definition.spawnOffset.y - aim.y;
        if (height < RelHeightMin || height > RelHeightMax)
            return false;

        // Where we cross the aim point sideways if we keep this track
        Vector3 atAim = relative * (Mathf.Max(dist, 1f) / closing) - toAim;
        float side = Vector3.ProjectOnPlane(atAim, dir).magnitude;

        // On land the glide ends at the flare, short of the aim point
        float glideHeight = height;
        float glideDist = dist;

        float slope = Mathf.Atan2(glideHeight, Mathf.Max(glideDist, 1f)) * Mathf.Rad2Deg;
        bool flaring = held && !carrier && height <= FlareStartHeight;
        bool closeIn = held && glideDist < CarrierFreezeDist;

        miss = 0f;
        if (!flaring && !closeIn)
        {
            float minSlope = held ? 0f : CarrierMinSlopeDeg;
            float maxSlope = held ? CarrierHoldMaxSlopeDeg : CarrierMaxSlopeDeg;
            float maxSide = carrier ? CarrierMaxSide : LandMaxSide;
            if (held)
                maxSide *= 3f;
            // Degrees are weighted so they compare with metres
            miss =
                Mathf.Max(minSlope - slope, 0f) * 100f
                + Mathf.Max(slope - maxSlope, 0f) * 100f
                + Mathf.Max(side - maxSide, 0f);
        }

        if (flaring)
        {
            // Ease from the glide's sink rate to the touchdown rate
            sink = FlareSink(height, lastCarrierSink);
        }
        else
        {
            sink = closeIn ? lastCarrierSink : -closing * glideHeight / Mathf.Max(glideDist, 1f);
        }

        info =
            $"dist={dist:F0} m, slope={slope:F1} deg, side={side:F0} m, "
            + $"sink={sink:F1} m/s, closing={closing:F0} m/s, "
            + $"shipSpeed={shipVelocity.magnitude:F0} m/s, relHeight={height:F1} m, "
            + $"flaring={flaring}, held={held}";

        if (miss > 0f)
            return false;

        // Keep the glide's sink rate while flaring
        if (!flaring)
            lastCarrierSink = sink;
        return true;
    }

    private static float FlareSink(float height, float glideSink)
    {
        float from = Mathf.Min(glideSink, TouchdownSink);
        float t = Mathf.InverseLerp(FlareEndHeight, FlareStartHeight, height);
        return Mathf.Lerp(TouchdownSink, from, t);
    }

    private static bool Reject(string reason, Aircraft aircraft)
    {
        engagedRunway = null;
        Log($"landing rejected: {reason}", aircraft);
        return false;
    }

    private static void Log(string message, Aircraft aircraft)
    {
        if (Time.time < nextLog)
            return;
        nextLog = Time.time + 1f;
        Dbg.Info(
            $"[LandingAssistGate] {message} "
                + $"(aircraft={aircraft.name}, speed={aircraft.speed:F1}, radarAlt={aircraft.radarAlt:F1})"
        );
    }
}
