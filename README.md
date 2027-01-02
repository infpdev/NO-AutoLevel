<p align="center">
  <img src="AutoLevel.png" alt="AutoLevel Icon" width="256" height="256">
</p>
<h1 align="center">AutoLevel</h1>

<p align="start">
  <a href="https://github.com/infpdev/NO-AutoLevel/releases">
    <img src="https://img.shields.io/github/v/release/infpdev/NO-AutoLevel?style=for-the-badge" alt="GitHub release">
  </a>
  <a href="https://github.com/infpdev/NO-AutoLevel/releases">
    <img src="https://img.shields.io/github/downloads/infpdev/NO-AutoLevel/total?style=for-the-badge" alt="GitHub downloads">
  </a>
</p>

A BepInEx plugin for **Nuclear Option** that automatically levels your aircraft (fixed-wing and helicopter) by gently correcting pitch and roll while you fly, and assists with landing.

I know there are better autopilot mods out there, but I wanted something simpler for one specific job: flying low while attacking ships. I didn't need waypoints, altitude hold, or course following. I just wanted a wing-leveler I could toggle on while lining up on a target, so I can focus on the attack instead of constantly trimming the nose back to level. So I made this. It started as a wing-leveler, and now it can help you land too.

---

<p align="center"><b>Video Tutorial</b></p>

<p align="center">
  <a href="https://youtu.be/D-GPxhzyMX4">
    <img src="https://img.youtube.com/vi/D-GPxhzyMX4/maxresdefault.jpg" width="70%" style="max-width: 800px;" alt="AutoLevel Video Tutorial">
  </a>
</p>

## What it does

When you engage AutoLevel, it levels your aircraft (flight path and wings) and holds it there while you fly.

- **Fixed-wing**: levels the plane quickly and smoothly. With the gear down and lined up with a runway or carrier, it glides you in to land.
- **Helicopter**: levels the flight path above 150 km/h, and the nose below that.

It doesn't engage when on the ground (below 0.25 m radar altitude).

## Installation

### Method 1: NOMM (Nuclear Option Mod Manager)

1. Open **NOMM**.
2. Search for **Auto Level** and click **Install**.
3. NOMM handles placement and updates automatically.

Recommended for easy installation and automatic updates.

### Method 2: BepInEx (manual)

1. Install **BepInEx 5** for Nuclear Option.
2. Download `AutoLevel.dll` from the [latest release](https://github.com/infpdev/NO-AutoLevel/releases/latest/download/AutoLevel.dll).
3. Drop it into: `<Nuclear Option>\BepInEx\plugins\`
4. Launch the game.

## Usage

AutoLevel adds two rebindable actions to the game's native controls menu:

| Action | Default key | Behaviour |
|---|---|---|
| **AutoLevel Hold** | `2` | Hold to engage while pressed |
| **AutoLevel Toggle** | `Alt + 2` | Press to latch on/off |

Both appear in **Settings → Control Bindings → Flight Controls** and can be rebound like any other game action.

### Engaging

- **Hold mode**: hold `2` and the assist runs as long as you hold it. Release to disengage.
- **Toggle mode**: press `Alt + 2` to latch on. Press again to latch off.

While active, an **AUTOPILOT** label appears on your HUD.

### Auto-disengage

The assist disengages and clears the latch when any of these happen:

- Speed drops below **150 km/h** (planes) or **10 km/h** (helicopters)
- Radar altitude drops below **0.25 m** (planes)

## Helicopter modes

Helicopters automatically switch between two leveling modes based on airspeed:

| Speed | Mode | What it levels |
|---|---|---|
| **> 150 km/h** | **PATH** | Flight-path angle |
| **< 150 km/h** | **NOSE** | Nose pitch angle |

This makes the assist feel natural across the whole speed range - path leveling at cruise, nose leveling when hovering or transitioning.

## Landing assist (fixed-wing)

Engage AutoLevel on approach and it takes over your descent and keeps the wings level. **You still steer**, so line up first. This will also control your throttle to maintain a gentle glide slope.
While active, a **LANDING** label appears on your HUD, above the **AUTOPILOT** label.

**It starts when:**

- Landing gear is down
- You're within 500 m above the runway
- You're lined up with the runway or deck

**On runways** it glides straight in, eases off from 10 m, and touches down at about 1 m/s.

**On carriers** it glides straight onto the deck with no flare, since the arresting wires will stop you.

## Troubleshooting

**Assist doesn't engage**<br>
Make sure your speed is above the minimum (150 km/h fixed-wing, 10 km/h heli).

**Landing mode doesn't trigger**<br>
Make sure gear is down, you're below 500 m radar altitude, and you're within 2500 m of a runway. Check the log for `[LandingAssistGate] landing approach: ...` or `[LandingAssistGate] landing rejected: <reason>` to see which condition is failing.

**Landing assist doesn't start**<br>
Check that your gear is down and you're lined up, then try starting farther out and lower. With debug logging on, look for `[LandingAssistGate]` lines in the log: they show why an approach was rejected.

**Debug logging**<br>
Press **F10** to toggle debug logging on/off. Useful when reporting an issue - include the `[AutoLevel]` lines from `BepInEx\LogOutput.log`.


## Architecture

```text
AutoLevel/
│
├── AutoLevel.csproj                  # Project file, references game DLLs + BepInEx, copies built DLL to plugins/
├── AutoLevel.png                     # Mod icon (used by NOMM)
├── infpdev.autolevel.json            # NOMNOM manifest (mod id, description, artifact hashes)
├── buildAutoLevel.ps1                # Runs dotnet build then prints the DLL's SHA-256
├── README.md                         # This file
│
├── Plugin.cs                         # BepInEx entry point, Harmony bootstrap, key handling, F10 debug toggle
├── KeyActionPatch.cs                 # Registers AutoLevel Hold/Toggle as Rewired actions in the native controls menu
├── FlightAssistOrchestrator.cs       # Harmony patch on Aircraft.FilterInputs; routes to plane or heli controller
├── PlaneFlightAssist.cs              # Fixed-wing pitch + roll controller (with landing mode)
├── HeloFlightAssist.cs               # Helicopter pitch + roll controller (PATH above 150 km/h, NOSE below)
├── LandingAssistGate.cs              # Detects "aircraft on landing approach" (gear down, low alt, near a runway)
├── AutoThrottle.cs                   # Adjusts throttle to maintain a gentle glide slope during landing
├── HudText.cs                        # On-screen AUTOPILOT label, cloned from the game's Bearing readout
└── Debug.cs                          # Debug log toggle + Info/Warn/Error wrappers
```

## Contributing

Game updates can break mods. Each main source file starts with a short header listing the game classes and members it depends on.

If something breaks:

1. Open the file that's misbehaving and read the "Check these" list in its header.
2. Decompile `Assembly-CSharp.dll` (with ILSpy or similar) and see whether those members still exist.
3. Patch the code, update the header and rebuild.

## Credits

### AH-16N Little Owl - Rewired action registration pattern

The approach for registering custom Rewired actions in `KeyActionPatch.cs` (reflecting on `InputAction` private fields, using `AddAction` and a pre-init `ActionElementMap` with `elementIdentifierId = -1`) was adapted from the **AH-16N Little Owl** mod by the Talon One Fighter Squadron.

- **Repository:** https://github.com/Talon-One-Fighter-Squadron/AH-16N-Little-Owl
- **License:** No explicit license file was found in the repository at the time of writing. This credit is given as a courtesy and to avoid any ambiguity about the origin of the pattern.
- **What was used:** Only the Rewired action registration logic. No assets, models, or other code from AH-16N Little Owl are included in AutoLevel.