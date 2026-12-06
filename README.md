# ❄️ WinterIsComing v2.0 (Windows Desktop Edition)

An interactive, lightweight **Win32 + C# .NET 8** desktop weather simulator & 4K smart-wallpaper companion for Windows 10 / 11.

Drop live snow, translucent aqua rainwater, thunderstorms, lightning, aurora borealis, autumn leaves, cherry blossoms, bubbles, fireflies, confetti, and fireworks directly onto your open app windows, fullscreen windows, and taskbar — complete with **aerodynamic mouse physics, mixable weathers, snow vehicles, living companions, procedural cozy sound, and a 25-minute Focus timer**.

> 🎬 **Watch the Full Tutorial Video:** [`docs/WinterIsComing_Tutorial.mp4`](docs/WinterIsComing_Tutorial.mp4)  
> *(Covers installation, SmartScreen bypass, all 5 tray menu tabs, mouse physics, fullscreen window accumulation, saving settings, and sharing.)*

<video src="https://raw.githubusercontent.com/coderKuldeep09/winteriscoming/main/docs/WinterIsComing_Tutorial.mp4" controls width="100%"></video>

---

## 📋 Table of Contents

1. [Installation Guide (3 Ways)](#-installation-guide-3-ways)
2. [First Launch & System Tray Access](#-first-launch--system-tray-access)
3. [Complete Control Menu Guide (All 5 Tabs)](#-complete-control-menu-guide-all-5-tabs)
   - [Tab 1: Scene (13 Weathers, Mix Mode & 4K Wallpapers)](#1-scene-tab)
   - [Tab 2: Effects (Mouse Physics, Trails, Depth & Splash)](#2-effects-tab)
   - [Tab 3: Vehicles (9 Snow-Clearing Vehicles)](#3-vehicles-tab)
   - [Tab 4: Buddies (10 Weather-Styled Companions)](#4-buddies-tab)
   - [Tab 5: Focus (Density, Sound, Hotkeys, Timer & Persistence)](#5-focus-tab)
4. [Interactive Mouse & Window Physics](#-interactive-mouse--window-physics)
5. [How to Manage Settings Permanently](#-how-to-manage-settings-permanently)
6. [How to Share With Friends](#-how-to-share-with-friends)
7. [Build From Source (Windows / macOS / Linux)](#-build-from-source)
8. [Troubleshooting & FAQ](#-troubleshooting--faq)

---

## 🚀 Installation Guide (3 Ways)

### Option 1: Direct Run From Repository Root
1. Clone or download this repository.
2. Keep the root **`WinterIsComing.exe`** (`~403 KB`) alongside the root **`wallpapers/`** folder.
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
3. **Open Controls:** Left-click or right-click the Snowflake tray icon to open the 5-tab dark floating menu.
4. **First-Run Welcome Pop-up:** On first launch, a brief **Welcome to WinterIsComing ❄** quick-tips window appears (~0.3s after launch).
5. **Global Pause Shortcut:** Press **`Ctrl + Shift + W`** anytime to pause or resume all weather effects.

> **Tip:** You can use your **mouse scroll wheel** over any slider (`Custom Depth`, `Mouse Radius`, `Density Slider`) for smooth fine adjustments, or scroll over the top tab bar to switch tabs quickly.

---

## 🎛️ Complete Control Menu Guide (All 5 Tabs)

### 1. `Scene` Tab
Manage weather themes, multi-weather mixing, window decorations, and 4K wallpapers:

| Control | Details |
|---|---|
| **15 Scene Cards** | `Off`, `Snow`, `Auto` *(rotates every 22s across 7 scenes)*, `Rain`, `Storm` *(with lightning bolts & screen flash)*, `Wind`, `Sun` *(warm glow + golden motes)*, `Stars` *(twinkling sky + shooting stars)*, `Leaves`, `Blossom` *(cherry petals)*, `Bubbles`, `Firefly`, `Firework`, `Aurora` *(animated northern lights)*, `Confetti` |
| **Mix Weathers** | Turn **ON** to combine **multiple active weathers at once**! Built-in physics synergies activate automatically (e.g., **Snow + Storm** creates a dense howling blizzard, **Snow + Rain** forms wet slush puddles, **Rain + Wind** drives angled gale rain, **Sun + Rain** produces golden sunshowers, **Fireworks + Confetti** intensifies celebrations). |
| **Fairy Lights** | Hangs animated glowing colorful string bulbs along the top of every visible window with realistic wire sag. |
| **Sky Effects** | Toggles atmospheric sky layers (sunbeams, aurora curtains, starry glow, etc.). |
| **Golden Hour Tint** | Adds a warm ambient screen tint tailored to the active weather. |
| **Wallpaper Switcher (`<`, `Wallpaper X / 20`, `>`, `4K WP`)** | Automatically switches your Windows desktop background using up to **20 high-resolution wallpapers per weather** inside `wallpapers/<scene>/`. In **Mix Mode**, automatically selects the dominant mood wallpaper (`Aurora > Fireworks > Storm > Snow > Stars > Fireflies > Sun > Blossoms > Leaves > Rain > Confetti > Wind > Bubbles`). Toggle **`4K WP`** off (or **Quit**) to immediately restore your original wallpaper. |
| **Window Look (`6 Styles`)** | Apply frame aesthetics to open app windows: `None`, `Rainbow`, `Flashlight` *(cursor spotlight in dim mode)*, `Glow frame`, `Icicles`, `Frost`. |
| **Launch Celebration Fireworks Burst** | Fires a festive burst of multi-colored rockets & sparks across your desktop. |

---

### 2. `Effects` Tab
Fine-tune particle physics, mouse interaction radius, layer depth, and surface splashes:

| Control | Details |
|---|---|
| **Mouse Sweep** | Turns cursor air-vortex wake & surface sweeping on/off. Move through falling snow/petals to swirl them, deflect raindrops, or brush water/snow off surfaces. |
| **Snowballs** | Slide your cursor sideways over snow piles (no click needed) to roll snowballs, push them into each other, drag & drop them, and **stack 3 to build a Snowman** with carrot nose & red scarf. |
| **Window Shake** | Dragging any open window flings its accumulated snow/water/leaves cascading onto windows below. |
| **Click Burst** | Left-clicking an empty desktop area or puddle spawns sparkle bursts and water ripples. |
| **Cozy Campfire** | Renders a glowing flickering campfire resting gently along your taskbar/ground during cozy scenes. |
| **Footprints & Drips** | Companions leave footprints in snow; rain-soaked restored windows drip water drops from corners; Umbrella Buddies shed droplets in Rain/Storm. |
| **Mouse Trail Effect** | Choose cursor motion trails: `None`, `Snowdust`, `Sparkles` *(golden dust)*, or `Bubbles`. |
| **Snow & Water Layer Depth** | Choose presets (`Thin` `0.55x`, `Normal` `1.00x`, `Thick` `1.75x`, `Deep` `2.60x`) **or** scrub continuously from **`0.30x` to `3.20x`** using the **`Custom Depth`** slider. |
| **Splash Intensity** | Adjust surface & hover water splash intensity: `Off`, `Low`, `Normal`, `High`. |
| **Mouse Radius** | Adjusts cursor hover / vortex force-field radius continuously from **`20px` to `140px`** (default: **`56px`**). |
| **Clear All Weather Piles** | Instantly clears all accumulated snow, water puddles, leaves, petals, ambient drifts, and snowballs. |

---

### 3. `Vehicles` Tab
Add autonomous miniature snow-clearing vehicles patrolling your windows & taskbar:

- **Toggles:** `Snow Vehicle` (on/off) and `Snow Ramp Jump` (vehicles launch off snow ramps at window edges!).
- **9 Selectable Vehicles:** `Bulldozer`, `Sports Car`, `4x4 Truck`, `Tractor`, `Monster` *(Monster Truck)*, `Police Car`, `Fire Truck`, `Cybertruck`, `F1 Racer`.
- **Interactive Controls:** Click & drag any vehicle on screen and drop it onto any app window, or click **`Re-drop Vehicle on Top Window`**.

---

### 4. `Buddies` Tab
Add living, weather-reactive companions to walk, hop, play games, and splash on your desktop:

- **Weather Companions Toggle:** Enable/disable all desktop buddies.
- **Mode:** `Auto (Weather)` picks companions suited to your active weather (e.g., Penguins & Snow Kids in winter, Ducks in rain, Butterflies in blossoms), or `Manual Select` lets you multi-select any mix.
- **Count (`0 – 10`):** Adjust anytime using `-`, `+`, `0`, `2`, `5`, `10`.
- **10 Companions:** `Person`, `Cat`, `Dog`, `Bird` *(flies & perches)*, `Penguin`, `Rabbit`, `Fox`, `Duck` *(splashes puddles)*, `Butterfly` *(flutters)*, `Snow Kid`.
- **Companion Extras:**
  - `Weather Play (Games)` — snowball fights, firework launches, leap-in-puddles, gazing up at stars/aurora.
  - `Emotes` — floating heart, music note, star, and spark reaction bubbles.
  - `Toy Ball` — bouncy beach ball chased by Dogs & Cats and splash-tested in taskbar puddles (you can grab & throw it too!).
  - `Festive Hats` — cute winter hats on companions.

---

### 5. `Focus` Tab
Manage particle performance, audio ambiance, global shortcuts, Pomodoro timer, and saved configuration:

| Control | Details |
|---|---|
| **Weather Intensity & Density Slider** | Pick `Light` (`220`), `Medium` (`460`), `Heavy` (`850`) or slide continuously between **`120` and `1200`** active particles. |
| **Screen Dimmer** | Soft ambient dark glaze (`Soft 20%`, `Medium 35%`, `Deep 55%`) to reduce eye strain at night. |
| **Live Weather** | Fetches your local real-world weather periodically from `https://wttr.in/?format=j1` and switches the active scene automatically. |
| **Cozy Sound** | Pure built-in `winmm.dll` procedural sound synthesizer matching Rain, Storm rumble, Wind gusts, Snow breeze, and Night cricket glints (requires zero external MP3/WAV files). |
| **FS Auto-Pause** | Defaults **Off** so fullscreen/maximized apps accumulate particles along their top edge. Toggle **On** if you want the overlay to auto-pause during fullscreen games. |
| **Ctrl+Shift+W** | Enables/disables the global pause/resume keyboard shortcut. |
| **4K Wallpapers** | Master switch for weather-synced desktop wallpaper updates. |
| **Multi-Monitor** | Expands the transparent overlay across your entire virtual multi-monitor workspace. |
| **Focus 25:00 Timer** | Built-in **25-minute Pomodoro timer** — celebrates completion with a fireworks burst! |
| **144 Hz Smooth** | Enables high-precision `1ms` Windows waitable timer spacing for ultra-smooth animation on 120Hz/144Hz+ displays. |
| **Pause All Effects** | Temporarily hides weather effects without quitting. |
| **Save Permanent / Best Default** | **`Save Permanent`** writes every slider, toggle, mix combination, buddy, and wallpaper choice immediately. **`Best Default`** restores the curated default experience (`Snow`, `Frost`, `Fairy Lights`, `4x4 Truck`, `5 Auto Buddies`, `Normal` splash/depth, `56px` radius). |
| **Clear Snow / How to Play / Quit** | Clears piles, opens the quick-tips dialog, or exits cleanly while restoring your original wallpaper. |

---

## 🧲 Interactive Mouse & Window Physics

- **Translucent Sky-Blue Water Physics:** Rain and storm droplets accumulate into a translucent pale sky-blue water layer so your desktop wallpaper and window chrome show cleanly beneath realistic surface caustics, wind shear ripples, and shallow-water edge leveling (balanced corner-to-corner without thin edge pinching).
- **Fullscreen & Maximized Window Piling (`HangDown` Mode):** Open maximized or fullscreen (`F11`) apps still accumulate falling snow, translucent water, leaves, blossoms, and ambient weather neatly along the visible top bezel — **without dripping down window sides** while maximized.
- **Minimize & Resize Cascade Drops:** Whenever you **minimize**, **restore**, **snap**, or **resize** (width or height) any open window — especially a fullscreen window — all remaining accumulated snow, water droplets, leaves, and ambient particles visibly cascade downward onto lower windows and the taskbar!
- **Hover Aerodynamics:** Moving your mouse near falling snowflakes, petals, confetti, or leaves creates a velocity-scaled bow wave and vortex curl within your configured **Mouse Radius (`20–140px`)**, while gently deflecting or micro-splashing raindrops according to your **Splash Intensity** setting.

---

## ⚙️ How to Manage Settings Permanently

All user preferences are automatically stored in a clean `key=value` configuration file at:

```text
%AppData%\WinterIsComing\settings.txt
```

- Any toggle or segmented preset updates settings automatically.
- Sliders (`sl_layer`, `sl_mrad`, `sl_amt`) flush cleanly to disk on mouse release or scroll wheel stop.
- Click **`Save Permanent`** inside the **Focus** tab anytime to snapshot your entire current setup (active scene, Mix mode weathers, sliders, vehicle, buddies, hotkey, sound, wallpaper preference, and dimmer).
- Click **`Best Default`** inside the **Focus** tab (or delete `%AppData%\WinterIsComing\settings.txt`) to cleanly reset to factory defaults.
- **Original Wallpaper Safety:** Your pre-launch wallpaper path is saved under `origWallpaper` inside `settings.txt` and automatically restored when clicking **`Quit`** or turning off **`4K WP`**.

---

## 📤 How to Share With Friends

Want to share WinterIsComing so someone else can run it with zero setup?
1. Publish the self-contained single-file EXE using Option 2 above (`dotnet publish ... --self-contained true -p:PublishSingleFile=true`).
2. Put that built **`WinterIsComing.exe`** and the root **`wallpapers/`** folder (`13` weather folders) together in a folder and compress it into a `.zip`.
3. Tell them: **Extract the ZIP and double-click `WinterIsComing.exe`** — no `.NET` install or admin rights needed!

*(Or if their PC already has .NET 8 Desktop Runtime, simply zip root `WinterIsComing.exe` + `wallpapers/` directly.)*

---

## 🛠️ Build From Source

### Windows (Primary v2.0 App)
Requires **.NET 8 SDK**:

```powershell
# Run in Release mode
cd WINTER_IS_COMING-main/windows
dotnet run -c Release

# Build lightweight EXE (~403 KB, uses installed .NET 8 Desktop Runtime)
dotnet publish WinterIsComing.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o bin/pub_thin

# Build self-contained portable EXE (~35 MB, runs anywhere without .NET installed)
dotnet publish WinterIsComing.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o bin/pub_portable
```

### macOS & Linux (Original Upstream Ports in `WINTER_IS_COMING-main/`)
- **macOS:** `cd WINTER_IS_COMING-main && zsh build.sh` (or `zsh make_app.sh 1.0`, needs `swiftc`)
- **Linux (X11):** `cd WINTER_IS_COMING-main && python3 linux/winter_snow/main.py --snow medium` (see [`WINTER_IS_COMING-main/README.md`](WINTER_IS_COMING-main/README.md) for package dependencies)

---

## 🔧 Troubleshooting & FAQ

| Issue | Solution |
|---|---|
| **Can't find the Snowflake icon in Tray** | Click the **`^`** ("Show hidden icons") arrow near the Windows clock in the bottom-right taskbar. |
| **SmartScreen warning on first run** | Click **`More info`** → **`Run anyway`**. All source code is open in [`WINTER_IS_COMING-main/windows/Program.cs`](WINTER_IS_COMING-main/windows/Program.cs). |
| **Wallpapers don't change when switching scenes** | Make sure **`4K WP`** is toggled ON in the **Scene** or **Focus** tab, and that the **`wallpapers/`** folder sits directly beside `WinterIsComing.exe`. |
| **Snow/water disappears on fullscreen window** | Make sure **`FS Auto-Pause`** is **OFF** in the **Focus** tab (default is Off) so fullscreen/maximized apps continue accumulating along the top bezel. |
| **Weather feels too heavy or cursor field too wide/narrow** | Adjust **`Density Slider` (`120–1200`)** in **Focus**, **`Custom Depth` (`0.30x–3.20x`)**, **`Splash Intensity`**, and **`Mouse Radius` (`20–140px`)** in **Effects**. |
| **Want to reset everything to recommended settings** | Open **Focus** tab → click **`Best Default`**. |

---

## 📄 License

See [`WINTER_IS_COMING-main/LICENSE`](WINTER_IS_COMING-main/LICENSE) (MIT License).
