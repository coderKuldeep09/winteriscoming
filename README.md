# ❄️ WinterIsComing (Windows Desktop Edition)

An interactive, GPU-accelerated **Win32 + C# .NET 8 (Direct2D & DirectComposition)** desktop weather simulator, physics playground & 4K smart-wallpaper companion for Windows 10 / 11 (with automatic GDI software fallback on systems without GPU support).

Drop live Bezier snowdrifts, translucent aqua rainwater, thunderstorms, lightning, aurora borealis, autumn leaves, cherry blossoms, bubbles, fireflies, confetti, and fireworks directly onto your open app windows, rounded window corners, fullscreen windows, and taskbar — complete with **interactive mouse physics, Gulail (slingshot), snowballs & snowmen, auto weather-matched cars & pirate boats, living desktop pets, procedural cozy sound, a 25-minute Focus timer, and automatic Battery Saver**.

> 🎬 **Watch the Tutorial Video:** [`docs/WinterIsComing_Tutorial.mp4`](docs/WinterIsComing_Tutorial.mp4)

<video src="https://raw.githubusercontent.com/coderKuldeep09/winteriscoming/main/docs/WinterIsComing_Tutorial.mp4" controls width="100%"></video>

---

## 📋 Table of Contents

1. [What's New](#-whats-new)
2. [Installation Guide (3 Ways)](#-installation-guide-3-ways)
3. [First Launch & System Tray Access](#-first-launch--system-tray-access)
4. [Complete Tray Menu Guide (All 7 Tabs)](#-complete-tray-menu-guide-all-7-tabs)
   - [Tab 1: Weather](#1-weather-tab)
   - [Tab 2: Fun & Toys](#2-fun--toys-tab)
   - [Tab 3: Effects](#3-effects-tab)
   - [Tab 4: Cars & Boats](#4-cars--boats-tab)
   - [Tab 5: Pets](#5-pets-tab)
   - [Tab 6: Focus](#6-focus-tab)
   - [Tab 7: Battery](#7-battery-tab)
5. [Interactive Mouse, Snowball & Window Physics](#-interactive-mouse-snowball--window-physics)
6. [How to Manage Settings Permanently](#-how-to-manage-settings-permanently)
7. [How to Share With Friends](#-how-to-share-with-friends)
8. [Build From Source (Windows / macOS / Linux)](#-build-from-source)
9. [Troubleshooting & FAQ](#-troubleshooting--faq)

---

## ✨ What's New

- **Direct2D + DirectComposition GPU Rendering:** Smooth VBlank-paced GPU rendering for crisp Bezier curves and low CPU load, with automatic software fallback if no GPU is available.
- **Beginner-Friendly 7-Tab Control Menu:** Clean, enlarged floating tray menu (`Weather`, `Fun & Toys`, `Effects`, `Cars & Boats`, `Pets`, `Focus`, `Battery`) with smooth fast-drag sliders and mouse-wheel support.
- **Auto Weather Vehicles & Boats:** In Auto mode, **Rain & Storm** spawn **Boats ONLY** (`1–10` ships across `Sail`, `Paper`, `Cruise`, `Speed`, and `Pirate` styles with optional naval battles and smooth shrink-out when water dries up), while **Snow** runs **Snow Cars ONLY** (`9` selectable vehicles).
- **Gulail (Slingshot), Snowballs & Snowman:** Pull back the slingshot pouch to launch pebbles at snowmen, festive gifts, bells, cars, and pets (drag the slingshot base to reposition it). Roll snowballs across snow, stack 3 high to build a snowman, resize snowmen (`0.35x – 1.80x`, auto front/behind windows), or **quick-tap / double-click** any snowball to burst it back into soft snow.
- **Full-Screen Snow & Layer Brush:** Fill your entire screen with pure white snow while the auto car clears it layer-by-layer, or toggle `Layer Brush` to peel snow layers interactively.
- **20 4K Wallpapers per Weather (13 Folders):** Includes refreshed dark-matte night fireworks wallpapers (`wallpapers/fireworks/`).
- **Smart Battery Saver:** Automatically throttles to `24 FPS` & `28%` particles (and turns off glow & audio) when laptop battery drops below your configured threshold (default `30%`).

---

## 🚀 Installation Guide (3 Ways)

### Option 1: Direct Run From Repository Root
1. Clone or download this repository.
2. Keep the root **`WinterIsComing.exe`** (`~3.0 MB`) alongside the root **`wallpapers/`** folder.
3. Make sure **.NET 8 Desktop Runtime (x64)** is installed on Windows.
4. Double-click **`WinterIsComing.exe`**.

### Option 2: Build a Zero-Install Portable Single-File EXE
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download) once on your build PC — the resulting EXE runs on any Windows 10/11 PC with **zero `.NET` installation**:

```powershell
cd WINTER_IS_COMING-main/windows
dotnet publish WinterIsComing.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o bin/pub_portable
```

Copy **`bin/pub_portable/WinterIsComing.exe`** together with the root **`wallpapers/`** folder into any folder or ZIP.

### Option 3: Build & Run Directly From Source
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/coderKuldeep09/winteriscoming.git
cd winteriscoming/WINTER_IS_COMING-main/windows
dotnet run -c Release
```

---

## 🧭 First Launch & System Tray Access

1. **Windows SmartScreen (first run only):** Because the executable is self-published without a paid code-signing certificate, Windows may show *"Windows protected your PC"*. Click **`More info`** → **`Run anyway`**.
2. **Find the Tray Icon:** Look in the bottom-right **Windows System Tray** near the clock (click the **`^`** arrow if hidden) for the **blue & white Snowflake (`WinterIsComing ❄`)** icon.
3. **Open Controls:** Left-click or right-click the Snowflake tray icon to open the 7-tab floating dark glass menu.
4. **First-Run Welcome Pop-up:** On first launch, a brief **Welcome to WinterIsComing ❄** quick-tips window appears (~1s after launch).
5. **Global Pause Shortcut:** Press **`Ctrl + Shift + W`** anytime to pause or resume all weather effects.

> **Tip:** Scroll your **mouse wheel** over any slider for smooth fine adjustments, or scroll over the top tab bar to switch tabs quickly.

---

## 🎛️ Complete Tray Menu Guide (All 7 Tabs)

### 1. `Weather` Tab
Manage active weather scenes, multi-weather mixing, window decorations, and 4K wallpapers:

| Control | Details |
|---|---|
| **15 Scene Cards** | `Off`, `Snow`, `Auto` *(rotates every 22s across 7 scenes)*, `Rain`, `Storm` *(with lightning bolts & screen flash)*, `Wind`, `Sun` *(warm glow + golden motes)*, `Stars` *(twinkling sky + shooting stars)*, `Leaves`, `Blossom` *(cherry petals)*, `Bubbles`, `Firefly`, `Firework`, `Aurora` *(animated northern lights)*, `Confetti` |
| **Mix Mode** | Turn **ON** to combine **multiple active weathers at once**! Built-in physics synergies activate automatically (e.g., **Snow + Storm** creates a dense howling blizzard, **Snow + Rain** forms wet slush, **Rain + Wind** drives angled gale rain, **Sun + Rain** produces golden sunshowers, **Fireworks + Confetti** intensifies celebrations). |
| **Fairy Lights / Sky Effects / Golden Tint** | Hang animated colorful string bulbs along window tops, toggle sky atmospheric layers, or add a subtle warm golden tint. |
| **Wallpaper Switcher (`<`, `Wallpaper X / 20`, `>`, `4K WP`)** | Automatically updates your Windows desktop background using **20 wallpapers per weather** inside `wallpapers/<scene>/` (13 weather folders). Toggle **`4K WP`** off (or **Quit**) to restore your original wallpaper. |
| **Window Look (`6 Styles`)** | Apply frame aesthetics to open app windows: `None`, `Rainbow`, `Flashlight` *(cursor spotlight in dim mode)*, `Glow frame`, `Icicles`, `Frost`. |
| **Launch Celebration Fireworks Burst** | Fires a festive burst of multi-colored rockets & sparks across your desktop. |

---

### 2. `Fun & Toys` Tab
Interactive desktop toys, festive props, and quick snow actions:

| Control | Details |
|---|---|
| **Gulail (Slingshot)** | Spawns an interactive wooden slingshot behind windows — pull the pouch back and release to shoot snowmen, festive gifts, bells, vehicles, and pets, or drag the slingshot base to move its position. |
| **Snowballs & Snowman** | Slide your cursor sideways over snow piles (no click needed) to roll snowballs, drag & drop to stack **3 high into a Snowman**, or **quick-tap / double-click** a snowball to burst it back into soft snow. |
| **Festive Gifts & Bells** | Spawns decorated festive trees, Santa sleigh drops, and interactive swinging jingle bells. |
| **Cozy Campfire** | Renders a glowing crackling campfire along the taskbar with rising sparks. |
| **Full-Screen Snow** | Uncaps snow depth to fill the entire screen smoothly, then automatically dispatches a snow-clearing car layer-by-layer. |
| **Layer Brush** | Turns your brush into a layer peeler to remove snow gently layer-by-layer (pauses accidental snowball rolling). |
| **Quick Actions** | `Spawn Snowman`, `Launch Gift Sleigh`, `-1 Snow Layer`, and `Clear All Snow`. |
| **Snowball & Snowman Size (`0.15x – 1.80x`)** | Adjust snowball and snowman scale continuously (default `0.30x`); displays `(Front)` when tiny enough for foreground or `(Behind)` when larger snowmen tuck behind open windows. |

---

### 3. `Effects` Tab
Fine-tune cursor interaction physics, trails, splash strength, and snow/water thickness:

| Control | Details |
|---|---|
| **Mouse Sweep** | Turns cursor air-vortex wake & surface brushing/carving on or off (brushed full-screen snow settles gradually with realistic slump physics). |
| **Window Shake** | Moving or shaking any open window spills soft snow droplets & water cascades onto windows below. |
| **Click Burst** | Clicking the desktop spawns sparkle bursts and water ripples. |
| **Footprints & Drips** | Pets leave footprints in snow; rain-soaked windows drip droplets cleanly from corners. |
| **Cursor Trail** | Choose cursor motion trails: `None`, `Snowdust`, `Sparkles`, or `Bubbles`. |
| **Splash Strength & Brush Size** | Set splash reaction (`Off`, `Low`, `Normal`, `High`) and cursor force/brush radius (`20px – 140px`, default `23px`). |
| **Snow & Water Thickness** | Pick `Thin`, `Normal`, `Thick`, `Deep` presets or slide smoothly from **`0.30x` to `5.00x`** (default `0.70x`; paused automatically while `Full-Screen Snow` is active). |

---

### 4. `Cars & Boats` Tab
Manage autonomous vehicles on snow and ship fleets on rainwater:

- **Top Toggles:** `Snow Car`, `Water Boats`, `Show Pets`, and `Jump Ramp` (cars launch off snow ramps!).
- **Weather Mode (`Auto (Rain=Boats, Snow=Car)` vs `Always Show Car`):**
  - In **Auto**, **Rain / Storm** automatically hides cars and spawns **Water Boats only** once water fills, shrinking boats away smoothly if water evaporates; **Snow** spawns **Snow Car only** (never ships).
- **Boats (`0 – 10` & 5 Ship Styles):** Pick `All Ships`, `Sail`, `Paper`, `Cruise`, `Speed`, or `Pirate`, set fleet size (`-`, `+`, `1`, `3`, `5`, `8`, `10`), and toggle **`Pirate War`** for playful naval cannon battles! Boats react to wind direction and cruise back and forth naturally.
- **9 Selectable Snow Cars:** `Bulldozer`, `Sports Car`, `4x4 Truck`, `Tractor`, `Monster`, `Police Car`, `Fire Truck`, `Cybertruck`, `F1 Racer` — plus drag-and-drop onto any window or click **`Re-drop Vehicle & Refresh Fleet`**.
- **Window Depth:** Switch between `Behind Windows (Default)` and `In Front of Windows` for cars, boats, and pets.

---

### 5. `Pets` Tab
Add living, weather-reactive companions to walk, fly, play games, and react on your desktop:

- **Desktop Pets Toggle & Count (`0 – 10`):** Pick `Auto (Weather)` or `Manual Select` across **`10` companions**: `Person`, `Cat`, `Dog`, `Bird` *(flies & perches)*, `Penguin`, `Rabbit`, `Fox`, `Duck` *(splashes puddles)*, `Butterfly` *(flutters)*, `Snow Kid`.
- **Extras & Window Depth:** Toggle `Weather Play (Games)`, `Emotes`, `Toy Ball`, `Festive Hats`, and `Behind Windows (Default)` / `In Front of Windows`. (Pick up & drag any buddy onto any open window!)

---

### 6. `Focus` Tab
Control particle density, screen dimmer, ambient audio, multi-monitor span, and focus timer:

- **Weather Intensity & Particle Density (`120 – 1200`):** Choose `Light` (`220`), `Medium` (`460`), `Heavy` (`850`), or use the continuous density slider.
- **Screen Dimmer:** Darkens desktop subtly (`Soft 20%`, `Medium 35%`, `Deep 55%`) to ease eye strain.
- **Audio & Display Toggles:** `Live Weather` (`wttr.in`), `Weather Sound` (built-in procedural `winmm.dll` synthesizer), `4K Wallpapers`, `Multi-Monitor`, `Fullscreen Pause`, and `Smooth High-FPS` (144Hz support).
- **Focus 25:00 Timer & Shortcut:** Built-in 25-minute Pomodoro timer with fireworks on completion + `Shortcut Ctrl+Shift+W` toggle.

---

### 7. `Battery` Tab
Keep laptop battery healthy while keeping effects smooth:

- **Live Power Status Card:** Shows real-time battery percentage, plugged-in / on-battery state, and active mode (`SAVING` vs `NORMAL`).
- **Low Battery Mode (`24 FPS`) & Auto-Save Battery (`<= 10% – 80%`):** Caps framerate to `24 FPS`, lowers particle density to `28%`, turns off glow & audio, and slows window polling automatically when on battery below your trigger percentage (default `30%`), resuming smoothly when plugged in.
- **Settings & App Controls:** `Save Permanent`, `Best Default`, `Clear Snow`, `How to Play`, and `Quit App` (gracefully restores original wallpaper).

---

## 🧲 Interactive Mouse, Snowball & Window Physics

- **Smooth Bezier Snow & Curved Window Corners:** Accumulated snow on top of windows renders as smooth organic Bezier curves wrapping cleanly around rounded window corners, without boxy edges or spikes.
- **Translucent Sky-Blue Water Layer:** Rain and storm droplets accumulate into a translucent water layer with surface ripples and corner rounding so window headers and desktop backgrounds remain visible underneath.
- **Fullscreen & Minimize/Resize Cascade Drops:** Maximized or fullscreen (`F11`) apps collect snow and water along the top bezel; minimizing, snapping, resizing, or shaking a window drops accumulated snow droplets and water cascades smoothly onto lower windows and the taskbar.
- **Hover Aerodynamics:** Cursor motion pushes a smooth vortex wake through falling snow, petals, confetti, and leaves while triggering micro-splashes or clearing channels in accumulated surfaces.

---

## ⚙️ How to Manage Settings Permanently

All preferences are saved automatically as clean `key=value` entries in:

```text
%AppData%\WinterIsComing\settings.txt
```

- Click **`Save Permanent`** in the **Battery** tab anytime to flush all current settings immediately.
- Click **`Best Default`** in the **Battery** tab (or delete `%AppData%\WinterIsComing\settings.txt`) to reset to factory defaults.
- **Original Wallpaper Safety:** Your pre-launch wallpaper path is preserved in `settings.txt` and restored automatically when clicking **`Quit App`** or toggling off **`4K WP`**.

---

## 📤 How to Share With Friends

1. Publish the self-contained single-file EXE (`Option 2` above: `dotnet publish ... --self-contained true -p:PublishSingleFile=true`).
2. Put **`WinterIsComing.exe`** together with the root **`wallpapers/`** folder into a ZIP archive.
3. Extract and double-click **`WinterIsComing.exe`** — no `.NET` install or admin rights needed!

---

## 🛠️ Build From Source

### Windows (v2.x GPU + Software App)
Requires **.NET 8 SDK**:

```powershell
# Run in Release mode
cd WINTER_IS_COMING-main/windows
dotnet run -c Release

# Build lightweight single-file EXE (~3.0 MB, uses installed .NET 8 Desktop Runtime)
dotnet publish WinterIsComing.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o bin/pub_thin

# Build self-contained portable EXE (runs anywhere without .NET installed)
dotnet publish WinterIsComing.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o bin/pub_portable
```

### macOS & Linux (Original Upstream Ports in `WINTER_IS_COMING-main/`)
- **macOS:** `cd WINTER_IS_COMING-main && zsh build.sh` (or `zsh make_app.sh 1.0`, needs `swiftc`)
- **Linux (X11):** `cd WINTER_IS_COMING-main && python3 linux/winter_snow/main.py --snow medium` (see [`WINTER_IS_COMING-main/README.md`](WINTER_IS_COMING-main/README.md) for package dependencies)

---

## 🔧 Troubleshooting & FAQ

| Issue | Solution |
|---|---|
| **Can't find the Snowflake icon in Tray** | Click the **`^`** (*Show hidden icons*) arrow near the Windows clock in the bottom-right taskbar. |
| **SmartScreen warning on first run** | Click **`More info`** → **`Run anyway`**. All source code is open in [`WINTER_IS_COMING-main/windows/`](WINTER_IS_COMING-main/windows/). |
| **Wallpapers don't change when switching scenes** | Make sure **`4K WP`** is ON in the **Weather** or **Focus** tab, and the **`wallpapers/`** folder sits directly beside `WinterIsComing.exe`. |
| **Snowball doesn't burst when clicked** | Quick-tap (`< 0.25s`, minimal movement) or double-click any snowball to pop it back into soft snow; hold and drag longer to carry & stack it. |
| **Boats don't show up in Snow or sunny scenes** | In **`Auto (Rain=Boats, Snow=Car)`** mode, Boats spawn strictly on **Rain / Storm** water layers and shrink away as water dries up. Turn on **Rain** or **Storm** to launch the fleet. |
| **Want to reset everything to recommended settings** | Open the **Battery** tab → click **`Best Default`**. |

---

## 📄 License

See [`WINTER_IS_COMING-main/LICENSE`](WINTER_IS_COMING-main/LICENSE) (MIT License).
