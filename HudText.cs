// ============================================================================
// HudText.cs
// Shows "AUTOPILOT" on the HUD while the assist is active, with a warning
// above it during a steep descent. The text is a clone of the Bearing readout,
// so it keeps the game's HUD font and colour.
//
// Notes:
//   - EnsureInit is called every frame by FlightAssistPatch and retries
//     until the HUD is ready. The text is rebuilt when you change aircraft.
//   - SetActive shows or hides it (plane and helicopter assists).
//   - SetCorrecting adds or removes the "G/S CAPTURE" warning, called by
//     LandingAssistGate.
//   - Bottom alignment keeps "AUTOPILOT" still while the warning grows upward.
//
// Check these if a game update breaks something:
//   SceneSingleton<HUDAppManager>.i, HUDApp
//   Bearing: bearing (private TextMeshProUGUI)
//   TextMeshProUGUI: canvas, rectTransform, fontSize
//   Ours: Dbg
// ============================================================================

using AutoLevel;
using HarmonyLib;
using TMPro;
using UnityEngine;

public static class HudTextFeedback
{
    // --- State ---------------------------------------------------------------
    private static TextMeshProUGUI autopilotText;
    private static Aircraft lastAircraft;
    private static bool initialized;
    private static float lastFailureLog;

    // --- Warnings ------------------------------------------------------------
    private static bool correcting;
    private static bool landing;

    public static void EnsureInit(Aircraft aircraft)
    {
        if (aircraft == null)
            return;

        if (lastAircraft != aircraft)
        {
            DestroyClone();
            lastAircraft = aircraft;
        }

        if (initialized)
            return;

        bool canLog = Time.time - lastFailureLog > 1f;

        var manager = SceneSingleton<HUDAppManager>.i;
        if (manager == null)
        {
            if (canLog)
            {
                lastFailureLog = Time.time;
                Dbg.Info("[HudTextFeedback] HUDAppManager not found yet");
            }
            return;
        }

        Bearing bearing = null;
        Bearing inactiveBearing = null;
        var apps = manager.GetComponentsInChildren<HUDApp>(true);
        foreach (var app in apps)
        {
            if (app is Bearing b)
            {
                if (b.gameObject.activeInHierarchy)
                {
                    bearing = b;
                    break;
                }
                else if (inactiveBearing == null)
                    inactiveBearing = b;
            }
        }

        // Physical3D HUD mode has no active Bearing; fall back to inactive one.
        if (bearing == null)
        {
            if (inactiveBearing != null)
            {
                if (canLog)
                {
                    lastFailureLog = Time.time;
                    Dbg.Warn(
                        "[HudTextFeedback] Only INACTIVE Bearing found "
                            + "(likely Physical3D HUD mode). Using it anyway."
                    );
                }
                bearing = inactiveBearing;
            }
            else
            {
                if (canLog)
                {
                    lastFailureLog = Time.time;
                    Dbg.Warn($"[HudTextFeedback] Bearing not found. Total HUDApps: {apps.Length}");
                }
                return;
            }
        }

        var field = AccessTools.Field(typeof(Bearing), "bearing");
        var sourceText = field?.GetValue(bearing) as TextMeshProUGUI;
        if (sourceText == null)
        {
            if (canLog)
            {
                lastFailureLog = Time.time;
                Dbg.Warn("[HudTextFeedback] Bearing.bearing is null");
            }
            return;
        }

        Dbg.Info(
            $"[HudTextFeedback] Source: bearingActiveHierarchy={bearing.gameObject.activeInHierarchy} "
                + $"bearingActiveSelf={bearing.gameObject.activeSelf} "
                + $"tmpActiveHierarchy={sourceText.gameObject.activeInHierarchy} "
                + $"tmpActiveSelf={sourceText.gameObject.activeSelf} "
                + $"tmpEnabled={sourceText.enabled}"
        );

        var anc = sourceText.transform;
        int depth = 0;
        while (anc != null && depth < 10)
        {
            Dbg.Info(
                $"[HudTextFeedback] Anc[{depth}]: name={anc.name} "
                    + $"activeSelf={anc.gameObject.activeSelf} "
                    + $"activeInHierarchy={anc.gameObject.activeInHierarchy}"
            );
            anc = anc.parent;
            depth++;
        }

        var canvas = sourceText.canvas;
        if (canvas != null)
        {
            Dbg.Info(
                $"[HudTextFeedback] Canvas: name={canvas.name} "
                    + $"enabled={canvas.enabled} renderMode={canvas.renderMode} "
                    + $"sortingOrder={canvas.sortingOrder} "
                    + $"canvasActive={canvas.gameObject.activeInHierarchy}"
            );
        }

        var clone = Object.Instantiate(sourceText.gameObject, sourceText.transform.parent);
        clone.name = "AutoLevel_AutopilotText";

        autopilotText = clone.GetComponent<TextMeshProUGUI>();
        if (autopilotText == null)
        {
            Dbg.Warn("[HudTextFeedback] Clone missing TextMeshProUGUI");
            Object.Destroy(clone);
            return;
        }

        autopilotText.text = "AUTOPILOT";
        autopilotText.enabled = false;
        autopilotText.enableAutoSizing = false;
        autopilotText.fontSize = sourceText.fontSize * 0.65f;

        // "AUTOPILOT" is ~2x longer prevent wrapping.
        autopilotText.overflowMode = TextOverflowModes.Overflow;
        autopilotText.alignment = TextAlignmentOptions.Bottom;

        // Same parent and position on every aircraft
        var rect = clone.GetComponent<RectTransform>();
        clone.transform.SetParent(canvas.transform, false);

        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(
            Mathf.Max(sourceText.rectTransform.sizeDelta.x * 2f, 150f),
            sourceText.rectTransform.sizeDelta.y
        );
        rect.anchoredPosition = new Vector2(0f, 100f); // above screen center
        rect.localScale = Vector3.one;
        rect.localRotation = Quaternion.identity;

        Dbg.Info(
            $"[HudTextFeedback] worldPos={rect.position} alpha={autopilotText.color.a} "
                + $"fontSize={autopilotText.fontSize}"
        );

        initialized = true;
        Dbg.Info(
            $"[HudTextFeedback] Initialized. parent={clone.transform.parent?.name} "
                + $"pos={rect?.localPosition} activeInHierarchy={clone.gameObject.activeInHierarchy}"
        );
    }

    private static void DestroyClone()
    {
        if (autopilotText != null)
        {
            Object.Destroy(autopilotText.gameObject);
            autopilotText = null;
        }
        initialized = false;
    }

    public static void SetCorrecting(bool on)
    {
        correcting = on;
        UpdateText();
    }

    public static void SetLanding(bool on)
    {
        landing = on;
        UpdateText();
    }

    private static void UpdateText()
    {
        if (autopilotText == null)
            return;

        string text = "AUTOPILOT";
        if (correcting)
            text =
                "<size=80%><nobr>G/S CAPTURE</nobr></size>\n<size=70%><color=red><nobr>CORRECTING ALT</nobr></color></size>\n\nAUTOPILOT";
        else if (landing)
            text = "<size=80%><nobr>LANDING</nobr></size>\n\nAUTOPILOT";

        if (autopilotText.text != text)
            autopilotText.text = text;
    }

    public static void SetActive(bool on)
    {
        if (!initialized || autopilotText == null)
            return;
        if (autopilotText.enabled == on)
        {
            return;
        }
        autopilotText.enabled = on;
        Dbg.Info(
            $"[HudTextFeedback] SetActive: {on} "
                + $"enabled={autopilotText.enabled} "
                + $"activeInHierarchy={autopilotText.gameObject.activeInHierarchy} "
                + $"activeSelf={autopilotText.gameObject.activeSelf}"
        );
    }
}
