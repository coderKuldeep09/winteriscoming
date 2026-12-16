// WinterIsComing for Windows — snow on your desktop.
// Snow piles up on top of windows and on the taskbar, and flies off when you drag a window.
// Roll snowballs by sliding the mouse over the snow, push them, carry them, stack three into a snowman,
// and hang fairy lights on your windows.
// Pure Win32 + a tiny software renderer: no WinForms, no extra packages.
//
// Run:     dotnet run -c Release
// Build:   dotnet publish -c Release -r win-x64   (or win-arm64) --self-contained -p:PublishSingleFile=true
// A ❄ icon appears in the system tray (bottom right): pause / snow amount / fairy lights / clear / how to play / quit.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinterIsComing;

// MARK: - Settings (feel free to tweak)

static class Cfg
{
    public static int TargetFlakes = 460;          // number of flakes falling at the same time
    public const float ColW = 3;                   // width of one column of the snow height map
    public const float WindowPileMax = 16;         // max snow height on top of a window
    public const float GroundPileMax = 52;         // max snow height at the bottom of the screen
    public const float TaskbarPileMax = 32;        // max snow height on the taskbar
    public const float TaskbarGain = 2.0f;         // snow on the taskbar builds up this much faster
    public const float Gravity = 900;              // gravity for snow sliding off
    public const float PollInterval = 1f / 60f;    // smooth 60Hz window position tracking
    public const int MaxClumps = 2200;             // max number of falling clumps/drops at once
    public const float FallSpeed = 1.5f;           // falling speed multiplier
    public const bool FlakesInFront = false;       // keep weather particles behind/outside open app windows
    public const float InFrontFraction = 0.4f;     // share of the smallest layer that falls in front
    public const int FrameMs = 16;                 // timer interval (~60 fps)
    public const float BallStartRadius = 3;        // a new snowball starts this small
    public const float BallMaxRadius = 44;         // and stops growing at this size (big snowmen!)
    public const int MaxBalls = 20;                // oldest resting snowballs are removed beyond this
    public const float LightSpacing = 22;          // distance between fairy light bulbs
    public const float LightSpan = 120;            // distance between the points where the wire is "hooked"
    public const float LightSag = 9;               // how far the wire droops between hooks
    public const float LightInset = 14;            // keep clear of the window's rounded corners
    public const float BulbGlow = 19;              // size of a bulb's soft glow
    public const float BulbCore = 5.5f;            // size of a bulb's bright center
    public const float CraneSpeed = 70;            // crane driving speed along window tops (logical px/s)
    public const float CraneTransferSpeed = 240;   // crane hoist transfer speed between windows
    public const float CraneMinSnow = 1.0f;        // minimum snow column height worth scooping
}

// Three depth layers: far = small, faint, slow; near = big, bright, fast
readonly record struct Layer(float SizeMin, float SizeMax, float SpeedMin, float SpeedMax,
                             float AlphaMin, float AlphaMax, float SwayMin, float SwayMax, float Wind);

static class Rnd
{
    static readonly Random R = new();
    public static float F(float a, float b) => a + (float)R.NextDouble() * (b - a);
}

// MARK: - Flake / Weather Particle

enum SceneKind
{
    Off = 0, Snow = 1, Auto = 2, Rain = 3,
    Storm = 4, Wind = 5, Sun = 6, Stars = 7,
    Leaves = 8, Blossoms = 9, Bubbles = 10, Fireflies = 11,
    Fireworks = 12, Aurora = 13, Confetti = 14
}

enum WindowLook { None = 0, Rainbow = 1, Flashlight = 2, GlowFrame = 3, Icicles = 4, Frost = 5 }

sealed class Flake
{
    public float X, Y, Vx, Vy, ImpVx, ImpVy;
    public float Size = 4, Alpha = 1;
    public float SwayAmp, SwayFreq = 1, Phase, WindFactor = 1;
    public int Layer;                // 0 far, 1 middle, 2 near
    public bool Clump;               // sliding off a surface (affected by gravity)
    public bool InFront;             // falls in front of windows
    public long IgnoreId = -1;       // don't land right back on the surface it came from
    public float IgnoreUntil;
    public SceneKind Kind = SceneKind.Snow;
    public float R = 1, G = 1, B = 1;
    public float Angle, Spin;
    public bool IsTrail, IsSplash, Resting, IsRocket, IsSpark, IsCascade;
    public float Life, MaxLife;
    public long RestSurfaceId = -1;
}

struct SplashRipple
{
    public float X, Y, Age, MaxAge, MaxR, R, G, B;
}

struct Footprint
{
    public float X, Y, Age, MaxAge;
    public int Dir;
}

struct EmoteBubble
{
    public float X, Y, Vy, Age, MaxAge;
    public int Kind; // 0=heart, 1=note, 2=star, 3=spark
    public float R, G, B;
}

sealed class ToyBall
{
    public float X, Y, Vx, Vy, Rot, R = 9f;
    public bool Dragging;
}

struct BuddyShot
{
    public float X, Y, Vx, Vy, Age, MaxAge, Size, R, G, B;
    public int Kind; // 0=snowball, 1=confetti/spark
}

sealed class SlingProjectile
{
    public float X, Y, Vx, Vy, R = 9.5f, Age, MaxAge = 4.5f;
    public readonly List<(float x, float y)> Trail = new(14);
}

sealed class ParachuteGift
{
    public float X, Y, Vx, Vy, SwayPhase, Age, LandTimer;
    public bool Landed;
    public int ColorKind;
}

// MARK: - Snow pile (a height map drawn as a smooth white mound). y grows downwards.

sealed class Pile
{
    public float MinX, TopY;                  // TopY = the edge the snow/water sits on
    public readonly float Width, BaseMaxH;
    public float MaxH, WaterMaxH, AmbMaxH;
    public readonly float[] H, Caps;          // current snow height / max snow height per column
    public readonly float[] W, Wv, WaterCaps; // current water puddle height / edge flow / max water height
    public readonly float[] L, LeafCaps;      // current autumn leaf / blossom petal drift height
    public readonly float[] A, AmbCaps;       // current themed weather surface deposit height
    public readonly bool[] Occ;               // column hidden behind a window in front
    public bool Dirty, WaterDirty, LeafDirty, LeafIsPink, AmbDirty, HangDown, IsTaskbar, IsGround, Uncapped;
    public float FullScreenMaxH;
    public SceneKind AmbKind = SceneKind.Off;
    public float VisualAnchorY => HangDown ? MathF.Max(0f, TopY) : TopY;

    public Pile(float minX, float topY, float width, float maxH, float layerScale = 1f)
    {
        MinX = minX; TopY = topY; Width = width; BaseMaxH = maxH;
        HangDown = topY < 16f;
        int n = Math.Max(1, (int)MathF.Ceiling(width / Cfg.ColW));
        H = new float[n]; Caps = new float[n];
        W = new float[n]; Wv = new float[n]; WaterCaps = new float[n];
        L = new float[n]; LeafCaps = new float[n];
        A = new float[n]; AmbCaps = new float[n];
        Occ = new bool[n];
        ApplyLayerScale(layerScale);
    }

    public void ApplyLayerScale(float layerScale)
    {
        float sc = Math.Clamp(layerScale, 0.30f, 5.00f);
        MaxH = Uncapped ? MathF.Max(140f, FullScreenMaxH) : BaseMaxH * sc;
        WaterMaxH = MathF.Min(BaseMaxH * 0.44f, 7.2f) * sc;
        float leafMaxH = MathF.Min(BaseMaxH * 0.65f, 11.5f) * sc;
        AmbMaxH = MathF.Min(BaseMaxH * 0.54f, 8.8f) * sc;
        int n = H.Length;
        float waterEdgeSpan = MathF.Max(6f, MathF.Min(12f, WaterMaxH * 1.2f));
        float taperSpan = MaxH * 2.2f;
        for (int i = 0; i < n; i++)
        {
            if (IsGround)
            {
                Caps[i] = MaxH;
                WaterCaps[i] = WaterMaxH;
                LeafCaps[i] = leafMaxH;
                AmbCaps[i] = AmbMaxH;
            }
            else
            {
                float edgeDist = MathF.Min(i + 0.5f, n - i - 0.5f) * Cfg.ColW;
                float t = MathF.Min(1, edgeDist / taperSpan);
                Caps[i] = MaxH * MathF.Sqrt(t);   // taper at both ends so it looks rounded
                float wt = MathF.Min(1f, edgeDist / waterEdgeSpan);
                WaterCaps[i] = WaterMaxH * (0.78f + 0.22f * MathF.Sqrt(wt));
                float lt = MathF.Min(1, edgeDist / (leafMaxH * 2.5f));
                LeafCaps[i] = leafMaxH * MathF.Sqrt(lt);
                float at = MathF.Min(1, edgeDist / (AmbMaxH * 2.4f));
                AmbCaps[i] = AmbMaxH * MathF.Sqrt(at);
            }
            if (H[i] > Caps[i]) { H[i] = Caps[i]; Dirty = true; }
            if (W[i] > WaterCaps[i]) { W[i] = WaterCaps[i]; WaterDirty = true; }
            if (L[i] > LeafCaps[i]) { L[i] = LeafCaps[i]; LeafDirty = true; }
            if (A[i] > AmbCaps[i]) { A[i] = AmbCaps[i]; AmbDirty = true; }
        }
    }

    public int Count => H.Length;
    public float Total { get { float s = 0; foreach (var h in H) s += h; return s; } }
    public float WaterTotal { get { float s = 0; foreach (var w in W) s += w; return s; } }
    public float LeafTotal { get { float s = 0; foreach (var l in L) s += l; return s; } }
    public float AmbTotal { get { float s = 0; foreach (var a in A) s += a; return s; } }
    public int Col(float x) { int c = (int)MathF.Floor((x - MinX) / Cfg.ColW); return c >= 0 && c < Count ? c : -1; }
    public float ColX(int c) => MinX + (c + 0.5f) * Cfg.ColW;
    public float Surface(int c)
    {
        float depth = MathF.Max(MathF.Max(H[c], W[c]), MathF.Max(L[c], A[c]));
        return HangDown ? VisualAnchorY + MathF.Max(2f, depth) : TopY - depth;
    }

    static readonly (int, float)[] Spread = { (0, 1), (-1, .75f), (1, .75f), (-2, .45f), (2, .45f), (-3, .2f), (3, .2f) };
    static readonly (int, float)[] WaterSpread = { (0, .45f), (-1, .38f), (1, .38f), (-2, .28f), (2, .28f), (-3, .18f), (3, .18f), (-4, .1f), (4, .1f) };

    public void Add(int c, float amount)
    {
        if (Uncapped)
        {
            for (int o = -10; o <= 10; o++)
            {
                int i = c + o;
                if (i < 0 || i >= Count || Occ[i]) continue;
                float u = o / 11f;
                float w = MathF.Exp(-3.2f * u * u) * 0.45f;
                H[i] = MathF.Min(Caps[i], H[i] + amount * w);
            }
        }
        else
        {
            for (int o = -5; o <= 5; o++)
            {
                int i = c + o;
                if (i < 0 || i >= Count || Occ[i]) continue;
                float u = o / 5.5f;
                float w = MathF.Exp(-3.0f * u * u) * 0.42f;
                H[i] = MathF.Min(Caps[i], H[i] + amount * w);
            }
        }
        Dirty = true;
    }

    public void AddWater(int c, float amount)
    {
        foreach (var (o, weight) in WaterSpread)
        {
            int i = c + o;
            if (i < 0 || i >= Count || Occ[i]) continue;
            if (H[i] > 0.2f)
            {
                float melt = MathF.Min(H[i], amount * weight * 0.6f);
                H[i] -= melt;
                Dirty = true;
            }
            W[i] = MathF.Min(WaterCaps[i], W[i] + amount * weight);
        }
        WaterDirty = true;
    }

    // Let snow slump sideways where the slope is too steep
    public void Relax()
    {
        if (!Dirty) return;
        bool moved = false;
        int passes = Uncapped ? 3 : 2;
        float thresh = 0.08f;
        float rate = 0.36f;
        for (int pass = 0; pass < passes; pass++)
        {
            bool fwd = (pass & 1) == 0;
            for (int k = 0; k < Count - 1; k++)
            {
                int i = fwd ? k : (Count - 2 - k);
                if (Occ[i] || Occ[i + 1]) continue;
                float d = H[i] - H[i + 1];
                if (MathF.Abs(d) > thresh)
                {
                    float m = (MathF.Abs(d) - thresh) * rate * MathF.Sign(d);
                    H[i] = Math.Clamp(H[i] - m, 0, Caps[i]);
                    H[i + 1] = Math.Clamp(H[i + 1] + m, 0, Caps[i + 1]);
                    if (MathF.Abs(m) > 0.015f) moved = true;
                }
            }
        }
        Dirty = moved;
    }

    // Water dynamically flows into emptied gaps, surges with wind shear, and levels out smoothly
    public void RelaxWater(float dt, float windForce = 0f)
    {
        if (!WaterDirty || Count < 2) { WaterDirty = false; return; }
        int steps = Math.Clamp((int)MathF.Round(dt * 360f), 2, 12);
        bool moved = false;
        int last = Count - 2;
        float windBias = Math.Clamp(windForce * 0.0028f, -0.025f, 0.025f);
        for (int s = 0; s < steps; s++)
        {
            bool fwd = (s & 1) == 0;
            bool stepActive = false;
            for (int k = 0; k <= last; k++)
            {
                int i = fwd ? k : last - k;
                if (Occ[i] || Occ[i + 1]) { Wv[i] = 0f; continue; }
                float avgW = (W[i] + W[i + 1]) * 0.5f;
                float shear = avgW > 0.15f ? windBias * MathF.Min(1f, avgW * 0.6f) : 0f;
                float d = (W[i] - W[i + 1]) + shear;
                float v = Wv[i] * 0.80f + d * 0.28f;
                float m = v * 0.44f + d * 0.24f;
                if (m > 0f)
                {
                    float room = MathF.Max(0f, WaterCaps[i + 1] - W[i + 1]);
                    float maxM = MathF.Min(W[i], room);
                    if (m > maxM) { m = maxM; v *= 0.38f; }
                }
                else if (m < 0f)
                {
                    float room = MathF.Max(0f, WaterCaps[i] - W[i]);
                    float maxM = MathF.Min(W[i + 1], room);
                    if (-m > maxM) { m = -maxM; v *= 0.38f; }
                }
                Wv[i] = v;
                if (MathF.Abs(m) > 0.0005f)
                {
                    W[i] = MathF.Max(0f, W[i] - m);
                    W[i + 1] = MathF.Max(0f, W[i + 1] + m);
                    stepActive = true;
                }
                else if (MathF.Abs(d - shear) > 0.004f || MathF.Abs(v) > 0.002f)
                {
                    stepActive = true;
                }
                else
                {
                    Wv[i] = 0f;
                }
            }
            if (stepActive) moved = true;
            else break;
        }
        WaterDirty = moved;
    }

    public void WaveImpulse(int c, float strength)
    {
        if (Count < 3) return;
        for (int o = -6; o <= 6; o++)
        {
            if (o == 0) continue;
            int idx = c + o;
            if (idx < 0 || idx >= Count - 1 || Occ[idx]) continue;
            float fall = 1f - MathF.Abs(o) / 7f;
            Wv[idx] += MathF.Sign(o) * strength * fall;
        }
        WaterDirty = true;
    }

    public void EvaporateWater(float amount)
    {
        if (amount <= 0) return;
        bool any = false;
        for (int i = 0; i < Count; i++)
        {
            if (W[i] <= 0) continue;
            W[i] = MathF.Max(0, W[i] - amount);
            if (W[i] > 0) any = true;
        }
        if (any) WaterDirty = true;
    }

    public void AddLeaf(int c, float amount, bool pink)
    {
        LeafIsPink = pink;
        foreach (var (o, w) in Spread)
        {
            int i = c + o;
            if (i < 0 || i >= Count || Occ[i]) continue;
            L[i] = MathF.Min(LeafCaps[i], L[i] + amount * w);
        }
        LeafDirty = true;
    }

    public void RelaxLeaves()
    {
        if (!LeafDirty) return;
        bool moved = false;
        for (int i = 0; i < Count - 1; i++)
        {
            if (Occ[i] || Occ[i + 1]) continue;
            float d = L[i] - L[i + 1];
            if (MathF.Abs(d) > 0.7f)
            {
                float m = (MathF.Abs(d) - 0.7f) * 0.25f * MathF.Sign(d);
                L[i] = Math.Clamp(L[i] - m, 0, LeafCaps[i]);
                L[i + 1] = Math.Clamp(L[i + 1] + m, 0, LeafCaps[i + 1]);
                if (MathF.Abs(m) > 0.015f) moved = true;
            }
        }
        LeafDirty = moved;
    }

    public void FadeLeaves(float amount)
    {
        if (amount <= 0) return;
        for (int i = 0; i < Count; i++) if (L[i] > 0) L[i] = MathF.Max(0, L[i] - amount);
    }

    public void AddAmbient(int c, float amount, SceneKind kind)
    {
        if (AmbKind != kind && AmbTotal <= 0.1f) AmbKind = kind;
        AmbKind = kind;
        foreach (var (o, w) in Spread)
        {
            int i = c + o;
            if (i < 0 || i >= Count || Occ[i]) continue;
            A[i] = MathF.Min(AmbCaps[i], A[i] + amount * w);
        }
        AmbDirty = true;
    }

    public void RelaxAmbient()
    {
        if (!AmbDirty) return;
        bool moved = false;
        for (int i = 0; i < Count - 1; i++)
        {
            if (Occ[i] || Occ[i + 1]) continue;
            float d = A[i] - A[i + 1];
            if (MathF.Abs(d) > 0.65f)
            {
                float m = (MathF.Abs(d) - 0.65f) * 0.25f * MathF.Sign(d);
                A[i] = Math.Clamp(A[i] - m, 0, AmbCaps[i]);
                A[i + 1] = Math.Clamp(A[i + 1] + m, 0, AmbCaps[i + 1]);
                if (MathF.Abs(m) > 0.015f) moved = true;
            }
        }
        AmbDirty = moved;
    }

    public void FadeAmbient(float amount)
    {
        if (amount <= 0) return;
        bool any = false;
        for (int i = 0; i < Count; i++)
        {
            if (A[i] <= 0) continue;
            A[i] = MathF.Max(0, A[i] - amount);
            if (A[i] > 0) any = true;
        }
        if (!any) AmbKind = SceneKind.Off;
    }

    public void Clear() { Array.Clear(H); Array.Clear(W); Array.Clear(Wv); Array.Clear(L); Array.Clear(A); AmbKind = SceneKind.Off; Dirty = true; WaterDirty = true; LeafDirty = true; AmbDirty = true; }
}

record struct Win(long Id, float L, float T, float R, float B)
{
    public float Width => R - L;
    public bool Contains(float x, float y) => x >= L && x < R && y >= T && y < B;
}

// MARK: - Snowball

// A little grey-blue speck on the ball's surface; specks turn with the ball so you can see it roll
readonly record struct Speck(float Ang, float Dist, float Size, float Alpha);

sealed class Snowball
{
    public float X, Y, R = Cfg.BallStartRadius;   // center (y down) and radius
    public float Vx, Vy, Rot;
    public float WobbleAmp, WobblePhase, PopScale = 1f;
    public bool KeepDecorWhileFalling;
    public Pile Pile;              // the surface it rests on (null while falling, dragged or stacked)
    public Snowball Below;         // the ball it is stacked on (snowman), if any
    public bool Falling, Dragging, Hidden;
    public int Decor;              // 0 = plain, 1 = snowman head, 2 = snowman body
    public readonly Speck[] Specks;

    public Snowball()
    {
        Rot = Rnd.F(0, 6.28f);
        var list = new List<Speck>();
        while (list.Count < 18)
        {
            float d = MathF.Sqrt(Rnd.F(0, 1)) * 0.86f, size = Rnd.F(0.025f, 0.06f);
            if (d + size < 0.9f) list.Add(new Speck(Rnd.F(0, 6.28f), d, size, Rnd.F(0.25f, 0.55f)));
        }
        Specks = list.ToArray();
    }

    public void Drop(float vx, float vy)
    {
        Falling = true;
        Dragging = false;
        Pile = null;
        Below = null;
        Vx = vx; Vy = vy;
    }
}

// MARK: - Fairy lights

sealed class Bulb
{
    public readonly float Phase = Rnd.F(0, 6.28f), Speed = Rnd.F(1.2f, 3.0f);
    public int Color;
    public float X, Y;
    public bool Hidden;
}

/// A string of fairy lights hanging just below the top edge of one window
sealed class LightString
{
    public static readonly (float r, float g, float b)[] Colors =
    {
        (1.00f, 0.10f, 0.12f),   // red
        (1.00f, 0.62f, 0.00f),   // amber
        (0.05f, 0.95f, 0.20f),   // green
        (0.10f, 0.42f, 1.00f),   // blue
        (1.00f, 0.15f, 0.62f),   // pink
    };
    public const float SwingTime = 1.4f;

    public Win Rect;
    public float HungAt;         // when this string was hung up
    public float Swing, Sway;    // extra droop while it bounces / sideways swing of the bulbs
    public readonly List<Bulb> Bulbs = new();
    public readonly List<(float x, float y, bool hidden)> Wire = new();

    public bool Animating(float t) => t - HungAt < SwingTime;

    /// Just after being hung, the string bounces and the bulbs swing, then settle down (a damped wobble)
    public void UpdateSwing(float t)
    {
        float tau = t - HungAt;
        if (tau >= SwingTime) { Swing = 0; Sway = 0; return; }
        float e = MathF.Exp(-4.0f * tau);
        Swing = 0.9f * e * MathF.Sin(13 * tau);
        Sway = 3.5f * e * MathF.Sin(9.5f * tau);
    }

    /// Bulbs light up one after another from left to right as the string is hung
    public float Reveal(int i, float t) => Math.Clamp((t - HungAt - i * 0.015f) / 0.08f, 0, 1);

    /// Height of the wire at x: it droops between hooks like a real string of lights
    public float WireY(float x)
    {
        float x0 = Rect.L + Cfg.LightInset;
        float w = MathF.Max(1, Rect.Width - 2 * Cfg.LightInset);
        float span = w / MathF.Max(1, MathF.Round(w / Cfg.LightSpan, MidpointRounding.AwayFromZero));
        float f = Math.Clamp(((x - x0) / span) % 1, 0, 1);
        return Rect.T + 3 + Cfg.LightSag * (1 + Swing) * MathF.Sin(MathF.PI * f);
    }

    /// Follow the window; new bulbs are only made when its width changes
    public void Place(Win r, Func<float, float, bool> hidden)
    {
        Rect = r;
        float w = MathF.Max(0, r.Width - 2 * Cfg.LightInset);
        int count = Math.Max(2, (int)(w / Cfg.LightSpacing));
        if (Bulbs.Count != count)
        {
            Bulbs.Clear();
            for (int i = 0; i < count; i++) Bulbs.Add(new Bulb { Color = i % Colors.Length });
        }
        for (int i = 0; i < count; i++)
        {
            var b = Bulbs[i];
            float x = r.L + Cfg.LightInset + (i + 0.5f) * w / count;
            float dx = Sway * (0.6f + 0.4f * MathF.Sin(b.Phase));   // each bulb swings a little differently
            b.X = x + dx;
            b.Y = WireY(x) + 4;                                      // bulbs hang just under the wire
            b.Hidden = hidden(b.X, b.Y);
        }
        Wire.Clear();
        for (float x = r.L + Cfg.LightInset * 0.5f; x <= r.R - Cfg.LightInset * 0.5f; x += 4)
        {
            float y = WireY(x);
            Wire.Add((x, y, hidden(x, y)));
        }
    }
}

// MARK: - Snow-clearing push vehicles

enum CraneState { Patrol, Dragging, Falling }
enum VehicleKind
{
    Bulldozer = 0, SportsCar = 1, PickupTruck = 2, Tractor = 3, MonsterTruck = 4,
    PoliceCar = 5, FireTruck = 6, CyberTruck = 7, FormulaCar = 8
}

sealed class SnowCrane
{
    public VehicleKind Kind = VehicleKind.Bulldozer;
    public float X, Y, Vx, Vy;
    public int Dir = 1;
    public long SurfaceId = -1;
    public int SurfaceOrderIndex = -1;
    public CraneState State = CraneState.Patrol;
    public float WheelPhase, BladeSnow, EdgePause;
    public float BladeDrop = 1f;   // 1 = blade down pushing, 0 = blade slightly raised when lifted

    public float SpeedMultiplier => Kind switch
    {
        VehicleKind.FormulaCar => 1.85f,
        VehicleKind.PoliceCar => 1.60f,
        VehicleKind.SportsCar => 1.55f,
        VehicleKind.CyberTruck => 1.45f,
        VehicleKind.PickupTruck => 1.25f,
        VehicleKind.MonsterTruck => 1.20f,
        VehicleKind.FireTruck => 1.15f,
        VehicleKind.Tractor => 0.95f,
        _ => 1.05f,
    };

    public void ResetTo(float x, float y, long surfaceId, CraneState state = CraneState.Patrol)
    {
        X = x; Y = y; Vx = 0; Vy = 0; SurfaceId = surfaceId;
        State = state;
        BladeSnow = 0; EdgePause = 0; BladeDrop = 1f;
    }
}

// MARK: - Weather-reactive living companions

enum CompanionKind
{
    Person = 0, Cat = 1, Dog = 2, Bird = 3, Penguin = 4,
    Rabbit = 5, Fox = 6, Duck = 7, Butterfly = 8, SnowBuddy = 9
}

sealed class Companion
{
    public CompanionKind Kind;
    public float X, Y, Vx, Vy, Phase, WaitTimer, Speed, SlideTimer, EmoteCooldown, StepCooldown, DripCooldown, LookUpTimer, ActionTimer, ActionCooldown, JumpY, JumpVy;
    public int Dir = 1, Variant, PlayRole;
    public long SurfaceId = -2;
    public int SurfaceOrderIndex = -1;
    public CraneState State = CraneState.Patrol;
    public float R, G, B, AccentR, AccentG, AccentB;
    public float RippleCooldown, BreathCooldown;
    public bool IsFlying => Kind is CompanionKind.Bird or CompanionKind.Butterfly;
    public string DisplayName => Kind switch
    {
        CompanionKind.Person => Variant % 2 == 0 ? "Alex" : "Sam",
        CompanionKind.Cat => Variant % 2 == 0 ? "Milo" : "Luna",
        CompanionKind.Dog => "Buddy",
        CompanionKind.Bird => "Pip",
        CompanionKind.Penguin => "Pingu",
        CompanionKind.Rabbit => "Coco",
        CompanionKind.Fox => "Rusty",
        CompanionKind.Duck => "Quack",
        CompanionKind.Butterfly => "Flutter",
        _ => "Frosty",
    };
}

// MARK: - The snow world (all coordinates in logical pixels, y down)

sealed class SnowWorld
{
    static readonly Layer[] Layers =
    {
        new(1.8f, 3.0f, 22, 38,  0.30f, 0.50f, 5, 10,  0.5f),
        new(3.0f, 4.8f, 40, 65,  0.60f, 0.80f, 9, 16,  0.8f),
        new(4.8f, 7.5f, 70, 105, 0.85f, 1.00f, 14, 24, 1.1f),
    };

    public float W, H;
    public readonly List<Flake> Flakes = new();
    readonly Stack<Flake> pool = new();
    public readonly Dictionary<long, Pile> Piles = new();
    readonly Dictionary<long, Win> lastRect = new();
    public List<Win> Order = new();              // windows from front to back
    public readonly List<Pile> Grounds = new();
    public Pile Ground => Grounds.Count > 0 ? Grounds[0] : null;
    public bool GroundIsTaskbar => Ground?.IsTaskbar ?? false;
    public readonly record struct GroundSpan(float MinX, float Width, float TopY, bool IsTaskbar);
    float pollAcc, t;
    const long GroundId = -2, BurstId = -3;

    public readonly List<Snowball> Balls = new();
    public readonly Dictionary<long, LightString> Lights = new();
    public readonly List<SplashRipple> Ripples = new();
    public readonly List<Footprint> Footprints = new();
    public readonly List<EmoteBubble> Emotes = new();
    public readonly List<BuddyShot> Shots = new();
    public readonly ToyBall Ball = new();
    public readonly List<Companion> Buddies = new();
    public bool BuddiesOn = true;
    public bool BuddiesAuto = true;
    public int BuddyCount = 5;       // 0..10 buddies in both Auto and Manual modes
    public int ManualMask = 1;       // bitmask of selected CompanionKind (bits 0..9)
    public bool BuddyPlayOn = true;
    public bool SkyEffectsOn = true;
    public bool DayTintOn = false;
    public bool ClickBurstOn = true;
    public bool CampfireOn = true;
    public bool FootprintsOn = true;
    public bool RampJumpOn = true;
    public bool BuddyEmotesOn = true;
    public bool ToyBallOn = true;
    public bool BuddyHatsOn = false;
    public bool SlingshotOn = true;
    public bool FestivePropsOn = true;
    public bool FullScreenSnowOn = true;
    public bool LayerBrushOn = false;
    public bool FullSnowAutoClearing, CraneWaitingForFullSnow;
    public float SlingX = 172f;
    public bool SlingDragging;
    public float SlingPullX, SlingPullY, SlingBandVib, SlingBandTime, SlingTilt, SlingReload = 1f;
    public readonly List<SlingProjectile> SlingShots = new();
    public readonly List<ParachuteGift> Gifts = new();
    public float NextGiftAt = 7f;
    public float BellAngle, BellVel, BellSparkCooldown;
    public float TreeWobble, TreeWobblePhase;
    public float CampfireX = 96f;
    bool initialSnowmanPending = true;
    public float CelebrationTimer;
    public float SleighX = -120f, NextSleighAt = 4f;
    public float CometTimer = 14f, CometX, CometY, CometVx, CometVy, CometLife;
    SceneKind lastBuddyScene = (SceneKind)(-1);
    bool lastBuddyAuto, lastBuddyMix;
    int lastBuddyCount = -1, lastManualMask = -1, lastBuddyMixMask = -1;
    Companion dragBuddy;
    bool draggingToyBall;
    float buddyDragOx, buddyDragOy, buddyDragVx, buddyDragVy;
    public int ActiveSoundMask => MixMode ? MixMask : (EffectiveScene != SceneKind.Off ? (1 << (int)EffectiveScene) : 0);
    public bool MixMode;
    public int MixMask;              // bitmask of active SceneKind bits (1 << (int)kind) when MixMode is ON
    public SceneKind PrimaryMixScene = SceneKind.Snow;
    public static readonly SceneKind[] MixableScenes =
    {
        SceneKind.Snow, SceneKind.Rain, SceneKind.Storm, SceneKind.Wind,
        SceneKind.Sun, SceneKind.Stars, SceneKind.Leaves, SceneKind.Blossoms,
        SceneKind.Bubbles, SceneKind.Fireflies, SceneKind.Fireworks, SceneKind.Aurora, SceneKind.Confetti,
    };
    public const int AllMixBits = (1 << 1) | (1 << 3) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7) | (1 << 8) | (1 << 9) | (1 << 10) | (1 << 11) | (1 << 12) | (1 << 13) | (1 << 14);
    int lastMixMask = -1;
    bool lastMixMode;

    public bool LightsOn;
    public SceneKind Scene = SceneKind.Snow;
    public WindowLook WinLook = WindowLook.None;
    public bool SnowballsOn = true;
    public bool WindowShakeOn = true;
    public bool MouseSweepOn = true;
    public float MouseRadius = 56f;  // continuous cursor sweep/hover radius (20..140 logical px)
    public int MouseTrailMode = 2;   // 0=None, 1=Snowdust, 2=Sparkles (gold dust), 3=Bubbles
    public int LayerLevel = 1;       // 0=Thin, 1=Normal, 2=Thick, 3=Deep
    public int SplashLevel = 2;      // 0=Off, 1=Low, 2=Normal, 3=High
    static readonly (int wBursts, int wDrops, float wProb, int sMax, float sProb, int lMax)[] SplashPresets =
    {
        (0, 0, 0.00f, 0, 0.00f, 0),  // 0: Off
        (1, 2, 0.26f, 1, 0.20f, 1),  // 1: Low (gentle subtle hover splash)
        (2, 2, 0.42f, 2, 0.36f, 1),  // 2: Normal (balanced hover splash)
        (3, 3, 0.62f, 2, 0.52f, 2),  // 3: High (lively hover splash without heavy spray)
    };
    public float CustomLayerScale = 1.0f; // continuous depth multiplier (0.30x..3.20x)
    public float LayerScale => CustomLayerScale;
    public bool DimmerOn = false;
    public float DimmerStrength = 0.35f;
    public float StormFlash;
    public float StormBoltX = 0.52f;
    public int StormBoltSeed = 1;
    public float MouseX, MouseY;
    float nextFlashAt = 1.8f, stormBurstUntil, lastTrailX = float.NaN, lastTrailY = float.NaN, prevSweepX = float.NaN, prevSweepY = float.NaN;
    bool inStormBurst;
    public bool CraneOn = true;
    public bool VehicleAuto = true;
    public VehicleKind ManualVehicleKind = VehicleKind.Bulldozer;
    public readonly SnowCrane Crane = new();

    public VehicleKind? AutoVehicleKindForWeather()
    {
        if (HasWeather(SceneKind.Storm)) return VehicleKind.FireTruck;
        if (HasWeather(SceneKind.Snow)) return VehicleKind.Bulldozer;
        if (HasWeather(SceneKind.Leaves)) return VehicleKind.Tractor;
        if (HasWeather(SceneKind.Rain)) return VehicleKind.PoliceCar;
        if (HasWeather(SceneKind.Confetti)) return VehicleKind.SportsCar;
        return null;
    }

    public bool PowerSaving = false;
    public bool EffectiveLightsOn => LightsOn && !PowerSaving;
    public bool EffectiveSkyEffectsOn => SkyEffectsOn && !PowerSaving;
    public bool EffectiveDayTintOn => DayTintOn && !PowerSaving;
    public bool EffectiveBuddiesOn => BuddiesOn && !PowerSaving;
    public bool EffectiveCampfireOn => CampfireOn && !PowerSaving;
    public bool EffectiveToyBallOn => ToyBallOn && !PowerSaving;
    public bool EffectiveSlingshotOn => SlingshotOn;
    public bool EffectiveFestivePropsOn => FestivePropsOn && !PowerSaving;
    public WindowLook EffectiveWinLook => PowerSaving ? WindowLook.None : WinLook;
    public int EffectiveSplashLevel => PowerSaving ? 0 : SplashLevel;
    public int EffectiveTrailMode => PowerSaving ? 0 : MouseTrailMode;
    public bool EffectiveCraneOn => CraneOn && !PowerSaving && (!VehicleAuto || AutoVehicleKindForWeather().HasValue || (FullScreenSnowOn && FullSnowAutoClearing));
    public bool CraneDragging;
    float craneDragOx, craneDragOy, craneDragVx, craneDragVy;
    Snowball activeBall, dragBall;
    float dragTx, dragTy, dragOx, dragOy, dragVx, dragVy;
    float lastMx = float.NaN;

    public SnowWorld(float w, float h)
    {
        W = w; H = h;
        ResetGround(h, false);
        for (int i = 0; i < Cfg.TargetFlakes; i++) SpawnFlake(Rnd.F(0, H));
    }

    public void Resize(float w, float h)
    {
        W = w; H = h;
        ResetGround(h, false);
        pollAcc = Cfg.PollInterval;
    }

    public Pile GroundFor(float x, float y = float.MaxValue)
    {
        if (Grounds.Count == 0) return null;
        if (Grounds.Count == 1) return Grounds[0];
        Pile best = null;
        float bestTop = float.MaxValue;
        for (int i = 0; i < Grounds.Count; i++)
        {
            var g = Grounds[i];
            if (x >= g.MinX && x < g.MinX + g.Width)
            {
                if (g.TopY >= y - 16f && g.TopY < bestTop) { best = g; bestTop = g.TopY; }
            }
        }
        if (best != null) return best;
        Pile fallback = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < Grounds.Count; i++)
        {
            var g = Grounds[i];
            float d = x < g.MinX ? g.MinX - x : (x >= g.MinX + g.Width ? x - (g.MinX + g.Width) : 0f);
            if (d < bestDist) { bestDist = d; fallback = g; }
        }
        return fallback ?? Grounds[0];
    }

    public Pile GroundForX(float x) => GroundFor(x);

    void ResetGround(float top, bool taskbar)
    {
        ResetGrounds(new List<GroundSpan> { new(0f, W, top, taskbar) });
    }

    void ResetGrounds(List<GroundSpan> spans)
    {
        if (spans == null || spans.Count == 0) spans = new List<GroundSpan> { new(0f, W, H, false) };
        foreach (var b in Balls)
        {
            if (b.Pile != null && Grounds.Contains(b.Pile)) b.Drop(0, 0);
        }
        for (int i = 0; i < Grounds.Count; i++) Release(Grounds[i], 0, 0, GroundId);
        Grounds.Clear();
        for (int i = 0; i < spans.Count; i++)
        {
            var sp = spans[i];
            Grounds.Add(new Pile(sp.MinX, sp.TopY, sp.Width, sp.IsTaskbar ? Cfg.TaskbarPileMax : Cfg.GroundPileMax, LayerScale)
            {
                IsTaskbar = sp.IsTaskbar,
                IsGround = true,
                Uncapped = FullScreenSnowOn,
                FullScreenMaxH = H * 0.45f
            });
            Grounds[^1].ApplyLayerScale(LayerScale);
        }
    }

    public void SetLayerLevel(int level)
    {
        LayerLevel = Math.Clamp(level, 0, 3);
        CustomLayerScale = LayerLevel switch { 0 => 0.55f, 2 => 1.75f, 3 => 2.60f, _ => 1.00f };
        ApplyCurrentLayerScale();
    }

    public void SetCustomLayerScale(float scaleVal)
    {
        CustomLayerScale = Math.Clamp(scaleVal, 0.30f, 5.00f);
        LayerLevel = CustomLayerScale < 0.78f ? 0 : (CustomLayerScale < 1.38f ? 1 : (CustomLayerScale < 2.18f ? 2 : 3));
        ApplyCurrentLayerScale();
    }

    public void RemoveSnowLayer(float fraction = 0.25f)
    {
        float step = MathF.Max(2.5f, CustomLayerScale * 5.0f);
        void ShavePile(Pile p, long sid)
        {
            if (p == null) return;
            bool changed = false;
            int spawn = 0;
            for (int c = 0; c < p.Count; c++)
            {
                if (p.H[c] > 0.05f)
                {
                    float take = MathF.Min(p.H[c], MathF.Max(step, p.H[c] * fraction));
                    p.H[c] -= take;
                    changed = true;
                    if (spawn < 12 && (c % 8 == 0) && Flakes.Count < ParticleCap)
                    {
                        float py = p.HangDown ? p.VisualAnchorY + p.H[c] : p.TopY - p.H[c];
                        SpawnClump(p.ColX(c), py, Rnd.F(-40f, 40f), -Rnd.F(30f, 95f), sid, 0.45f, cascade: p.HangDown);
                        spawn++;
                    }
                }
                if (p.A[c] > 0.05f) { p.A[c] = MathF.Max(0f, p.A[c] - p.A[c] * fraction); p.AmbDirty = true; }
                if (p.L[c] > 0.05f) { p.L[c] = MathF.Max(0f, p.L[c] - p.L[c] * fraction); p.LeafDirty = true; }
            }
            if (changed) p.Dirty = true;
        }
        foreach (var kv in Piles) ShavePile(kv.Value, kv.Key);
        for (int gi = 0; gi < Grounds.Count; gi++) ShavePile(Grounds[gi], GroundId);
    }

    public void SetFullScreenSnow(bool on)
    {
        FullScreenSnowOn = on;
        FullSnowAutoClearing = false;
        CraneWaitingForFullSnow = false;
        ApplyCurrentLayerScale();
        if (on)
        {
            foreach (var kv in Piles)
            {
                if (kv.Value.HangDown)
                {
                    Array.Clear(kv.Value.H);
                    kv.Value.Dirty = true;
                }
            }
            VehicleAuto = true;
            SetCraneEnabled(true);
            Crane.SurfaceId = GroundId;
            Crane.SurfaceOrderIndex = -1;
            Crane.BladeSnow = 0f;
        }
    }

    public float GroundSnowAt(float x)
    {
        var g = GroundForX(x);
        if (g == null) return 0f;
        int c = g.Col(x);
        return c >= 0 ? g.H[c] : 0f;
    }

    public float AvgGroundSnowAt(float x, float halfSpan = 20f)
    {
        var g = GroundForX(x);
        if (g == null) return 0f;
        int c0 = g.Col(MathF.Max(g.MinX, x - halfSpan));
        int c1 = g.Col(MathF.Min(g.MinX + g.Width - 0.1f, x + halfSpan));
        if (c0 < 0 || c1 < 0) return GroundSnowAt(x);
        float sum = 0f; int cnt = 0;
        for (int c = c0; c <= c1; c++) { sum += g.H[c]; cnt++; }
        return cnt > 0 ? sum / cnt : 0f;
    }

    void ApplyCurrentLayerScale()
    {
        for (int i = 0; i < Grounds.Count; i++)
        {
            Grounds[i].IsGround = true;
            Grounds[i].Uncapped = FullScreenSnowOn;
            Grounds[i].FullScreenMaxH = H * 0.45f;
            Grounds[i].ApplyLayerScale(CustomLayerScale);
        }
        foreach (var p in Piles.Values) p.ApplyLayerScale(CustomLayerScale);
    }

    public void ClearAll()
    {
        foreach (var p in Piles.Values) p.Clear();
        for (int i = 0; i < Grounds.Count; i++) Grounds[i].Clear();
        Balls.Clear();
        Ripples.Clear();
        Footprints.Clear();
        Emotes.Clear();
        Shots.Clear();
        SlingShots.Clear();
        Gifts.Clear();
        for (int i = Flakes.Count - 1; i >= 0; i--) if (Flakes[i].Resting) Recycle(i);
        activeBall = dragBall = null;
        SlingDragging = false;
        SlingPullX = SlingPullY = 0f;
    }

    // MARK: Flake pool

    Flake Obtain()
    {
        var f = pool.Count > 0 ? pool.Pop() : new Flake();
        f.ImpVx = 0f;
        f.ImpVy = 0f;
        f.IsCascade = false;
        Flakes.Add(f);
        return f;
    }

    void Recycle(int i)
    {
        pool.Push(Flakes[i]);
        Flakes[i] = Flakes[^1];
        Flakes.RemoveAt(Flakes.Count - 1);
    }

    public static bool IsMixable(SceneKind k) => k != SceneKind.Off && k != SceneKind.Auto;

    public bool HasWeather(SceneKind k) => IsMixable(k) && (MixMode ? ((MixMask & (1 << (int)k)) != 0) : EffectiveScene == k);

    public int MixCount
    {
        get
        {
            if (!MixMode) return EffectiveScene == SceneKind.Off ? 0 : 1;
            int n = 0;
            foreach (var k in MixableScenes) if ((MixMask & (1 << (int)k)) != 0) n++;
            return n;
        }
    }

    public string MixSummary
    {
        get
        {
            if (!MixMode) return EffectiveScene == SceneKind.Off ? "Off" : EffectiveScene.ToString();
            var parts = new List<string>();
            foreach (var k in MixableScenes) if ((MixMask & (1 << (int)k)) != 0) parts.Add(k.ToString());
            if (parts.Count == 0) return "Mix: Pick 2+ weathers";
            if (parts.Count <= 3) return $"Mix ({parts.Count}): " + string.Join(" + ", parts);
            return $"Mix ({parts.Count}): {parts[0]} + {parts[1]} +{parts.Count - 2}";
        }
    }

    public SceneKind EffectiveScene
    {
        get
        {
            if (MixMode)
            {
                if (IsMixable(PrimaryMixScene) && (MixMask & (1 << (int)PrimaryMixScene)) != 0) return PrimaryMixScene;
                foreach (var k in MixableScenes) if ((MixMask & (1 << (int)k)) != 0) return k;
                return SceneKind.Off;
            }
            if (Scene != SceneKind.Auto) return Scene;
            int idx = (int)(t / 22f) % 7;
            return idx switch
            {
                0 => SceneKind.Snow,
                1 => SceneKind.Rain,
                2 => SceneKind.Blossoms,
                3 => SceneKind.Sun,
                4 => SceneKind.Leaves,
                5 => SceneKind.Fireflies,
                _ => SceneKind.Stars,
            };
        }
    }

    static int MixWallpaperRank(SceneKind k) => k switch
    {
        SceneKind.Aurora    => 98,
        SceneKind.Fireworks => 96,
        SceneKind.Storm     => 94,
        SceneKind.Snow      => 92,
        SceneKind.Stars     => 90,
        SceneKind.Fireflies => 84,
        SceneKind.Sun       => 78,
        SceneKind.Blossoms  => 76,
        SceneKind.Leaves    => 75,
        SceneKind.Rain      => 72,
        SceneKind.Confetti  => 60,
        SceneKind.Wind      => 55,
        SceneKind.Bubbles   => 50,
        _                   => 0,
    };

    /// Selects the dominant mood wallpaper when mixing weathers (e.g. Storm+Wind -> dark Storm, Snow+Rain -> Snow)
    public SceneKind WallpaperScene
    {
        get
        {
            if (!MixMode) return EffectiveScene;
            SceneKind best = SceneKind.Off;
            int bestRank = -1;
            foreach (var k in MixableScenes)
            {
                if ((MixMask & (1 << (int)k)) == 0) continue;
                int rank = MixWallpaperRank(k);
                if (rank > bestRank) { bestRank = rank; best = k; }
            }
            return best;
        }
    }

    SceneKind lastEffScene = (SceneKind)(-1);

    public int IntensityTier => Cfg.TargetFlakes < 340 ? 0 : (Cfg.TargetFlakes >= 660 ? 2 : 1);

    public float CurrentWind
    {
        get
        {
            float w = 14f * MathF.Sin(t * 0.11f) + 9f * MathF.Sin(t * 0.37f + 1.3f) + 6f * MathF.Sin(t * 0.9f + 0.4f);
            float mult = IntensityTier == 2 ? 1.25f : (IntensityTier == 0 ? 0.78f : 1.0f);
            if (HasWeather(SceneKind.Wind)) w += (155f + 68f * MathF.Sin(t * 0.55f)) * mult;
            if (HasWeather(SceneKind.Storm)) w += (92f + 46f * MathF.Sin(t * 0.85f + 0.7f)) * mult;
            return w;
        }
    }

    public bool StrongWindActive => HasWeather(SceneKind.Wind) || HasWeather(SceneKind.Storm);

    int SceneTarget(SceneKind eff)
    {
        float densityMul = Math.Clamp(Cfg.TargetFlakes / 460f, 0.28f, 2.60f) * (PowerSaving ? 0.28f : 1.0f);
        int baseMid = eff switch
        {
            SceneKind.Snow      => 960,
            SceneKind.Rain      => 560,
            SceneKind.Storm     => 760,
            SceneKind.Wind      => 380,
            SceneKind.Sun       => 200,
            SceneKind.Stars     => 245,
            SceneKind.Aurora    => 210,
            SceneKind.Fireflies => 115,
            SceneKind.Bubbles   => 88,
            SceneKind.Fireworks => 36,
            SceneKind.Confetti  => 340,
            SceneKind.Leaves or SceneKind.Blossoms => 245,
            _ => 460,
        };
        int minFloor = PowerSaving
            ? (eff == SceneKind.Fireworks ? 5 : (eff == SceneKind.Bubbles ? 8 : 14))
            : (eff == SceneKind.Fireworks ? 12 : (eff == SceneKind.Bubbles ? 22 : 35));
        int res = Math.Max(minFloor, (int)MathF.Round(baseMid * densityMul));
        return PowerSaving ? Math.Min(res, 150) : res;
    }

    // Dynamic cross-weather synergy multipliers when combining multiple scenes!
    int EffectiveTargetFor(SceneKind sc, int activeCount)
    {
        int baseT = SceneTarget(sc);
        float boost = 1.0f;
        bool hasWind = HasWeather(SceneKind.Wind);
        bool hasStorm = HasWeather(SceneKind.Storm);
        bool hasRain = HasWeather(SceneKind.Rain);
        bool hasSnow = HasWeather(SceneKind.Snow);
        bool hasSun = HasWeather(SceneKind.Sun);

        if (MixMode && activeCount > 1)
        {
            if (sc == SceneKind.Snow)
            {
                if (hasStorm) boost *= 1.58f;   // Snow + Storm => dense howling blizzard!
                if (hasWind)  boost *= 1.36f;   // Snow + Wind  => intense swirling whiteout
                if (hasRain)  boost *= 1.24f;   // Snow + Rain  => heavy sleet flurry
            }
            else if (sc == SceneKind.Rain)
            {
                if (hasWind)  boost *= 1.35f;   // Rain + Wind  => driving gale rain
                if (hasStorm) boost *= 1.18f;
            }
            else if (sc == SceneKind.Storm)
            {
                if (hasWind)  boost *= 1.30f;   // Wind + Storm => cyclone downpour
                if (hasSnow)  boost *= 1.05f;
            }
            else if (sc is SceneKind.Leaves or SceneKind.Blossoms or SceneKind.Confetti)
            {
                if (hasWind)  boost *= 1.45f;   // Whirlwind leaves / blossom storm / confetti gale
                if (hasStorm) boost *= 1.32f;
                if (sc == SceneKind.Confetti && HasWeather(SceneKind.Fireworks)) boost *= 1.30f;
            }
            else if (sc == SceneKind.Bubbles)
            {
                if (hasWind || hasSun) boost *= 1.25f;
            }
            else if (sc == SceneKind.Fireworks)
            {
                if (HasWeather(SceneKind.Confetti)) boost *= 1.22f;
            }
            else if (sc == SceneKind.Fireflies && (HasWeather(SceneKind.Stars) || HasWeather(SceneKind.Aurora) || HasWeather(SceneKind.Leaves) || HasWeather(SceneKind.Blossoms)))
            {
                boost *= 1.25f;
            }
            else if (sc == SceneKind.Sun && (hasRain || hasSnow || HasWeather(SceneKind.Bubbles)))
            {
                boost *= 1.20f;
            }

            if (activeCount >= 3)
            {
                float crowd = Math.Clamp(2.35f / activeCount, 0.38f, 1.0f);
                // Keep boosted blizzard / storm combos prominent while preventing extreme CPU saturation at 5+ scenes
                if (sc == SceneKind.Snow && (hasStorm || hasWind)) crowd = MathF.Max(crowd, 0.70f);
                boost *= crowd;
            }
        }
        int res = Math.Max(sc == SceneKind.Fireworks ? 8 : 16, (int)(baseT * boost));
        return res;
    }

    int ParticleCap => PowerSaving ? 180 : (Cfg.MaxClumps + Math.Max(Cfg.TargetFlakes, MixMode ? 1900 : SceneTarget(EffectiveScene)) + 850);

    public void ToggleMixMode()
    {
        MixMode = !MixMode;
        if (MixMode)
        {
            if ((MixMask & AllMixBits) == 0)
            {
                var cur = IsMixable(EffectiveScene) ? EffectiveScene : SceneKind.Snow;
                MixMask = 1 << (int)cur;
                PrimaryMixScene = cur;
            }
            else
            {
                if (!IsMixable(PrimaryMixScene) || (MixMask & (1 << (int)PrimaryMixScene)) == 0)
                {
                    foreach (var k in MixableScenes) if ((MixMask & (1 << (int)k)) != 0) { PrimaryMixScene = k; break; }
                }
            }
            Scene = PrimaryMixScene;
        }
        else
        {
            var cur = EffectiveScene;
            Scene = cur != SceneKind.Off ? cur : SceneKind.Snow;
            for (int i = Flakes.Count - 1; i >= 0; i--)
                if (!Flakes[i].Clump && !Flakes[i].IsTrail && !Flakes[i].IsSplash && Flakes[i].Kind != Scene) Recycle(i);
        }
        lastEffScene = (SceneKind)(-1);
        lastMixMask = -1;
    }

    public void ToggleMixWeather(SceneKind s)
    {
        if (!IsMixable(s))
        {
            MixMode = false;
            SetScene(s);
            return;
        }
        int bit = 1 << (int)s;
        bool wasOn = (MixMask & bit) != 0;
        if (wasOn) MixMask &= ~bit;
        else
        {
            MixMask |= bit;
            PrimaryMixScene = s;
            Scene = s;
            if (s == SceneKind.Storm) nextFlashAt = MathF.Min(nextFlashAt, t + 1.5f);
        }

        if ((MixMask & AllMixBits) == 0)
        {
            // Toggling off the last remaining weather sets MixMask to 0 cleanly
            PrimaryMixScene = SceneKind.Off;
            StormFlash = 0;
            inStormBurst = false;
        }
        else if (wasOn && PrimaryMixScene == s)
        {
            foreach (var k in MixableScenes) if ((MixMask & (1 << (int)k)) != 0) { PrimaryMixScene = k; Scene = k; break; }
        }

        for (int i = Flakes.Count - 1; i >= 0; i--)
            if (!Flakes[i].Clump && !Flakes[i].IsTrail && !Flakes[i].IsSplash && !HasWeather(Flakes[i].Kind)) Recycle(i);
        if (!HasWeather(SceneKind.Storm)) { StormFlash = 0; inStormBurst = false; }
        lastEffScene = (SceneKind)(-1);
        lastMixMask = -1;
    }

    public void SetScene(SceneKind s)
    {
        if (MixMode && s != SceneKind.Off && s != SceneKind.Auto) { ToggleMixWeather(s); return; }
        if (s is SceneKind.Off or SceneKind.Auto) MixMode = false;
        if (Scene == s && !MixMode) return;
        Scene = s;
        if (IsMixable(s)) PrimaryMixScene = s;
        StormFlash = 0;
        inStormBurst = false;
        stormBurstUntil = 0;
        nextFlashAt = t + (s is SceneKind.Storm or SceneKind.Auto ? 1.8f : 4.5f);
        Ripples.Clear();
        for (int i = Flakes.Count - 1; i >= 0; i--)
            if (s == SceneKind.Off || (!Flakes[i].Clump && !Flakes[i].IsTrail)) Recycle(i);
        lastEffScene = (SceneKind)(-1);
        lastMixMask = -1;
    }

    void SpawnFlake(float? y = null, SceneKind? explicitKind = null)
    {
        var eff = explicitKind ?? EffectiveScene;
        if (eff == SceneKind.Off || eff == SceneKind.Auto) return;
        bool hasWind = HasWeather(SceneKind.Wind);
        bool hasStorm = HasWeather(SceneKind.Storm);
        bool hasRain = HasWeather(SceneKind.Rain);
        bool hasSun = HasWeather(SceneKind.Sun);
        var f = Obtain();
        float r = Rnd.F(0, 1);
        int li = r < 0.40f ? 0 : (r < 0.68f ? 1 : 2);   // 40% far, 28% middle, 32% near
        var L = Layers[li];
        f.Layer = li;
        f.Clump = false;
        f.IsTrail = false;
        f.IsSplash = false;
        f.IsRocket = false;
        f.IsSpark = false;
        f.Resting = false;
        f.RestSurfaceId = -1;
        f.Kind = eff;
        f.InFront = Cfg.FlakesInFront && li == 0 && Rnd.F(0, 1) < Cfg.InFrontFraction;
        f.IgnoreId = -1;
        f.SwayAmp = Rnd.F(L.SwayMin, L.SwayMax) * (hasWind ? 1.75f : (hasStorm ? 1.35f : 1.0f));
        f.SwayFreq = Rnd.F(0.6f, 1.6f) * (hasWind ? 1.4f : 1.0f);
        f.Phase = Rnd.F(0, 6.28f);
        f.WindFactor = L.Wind * (hasWind || hasStorm ? 1.55f : 1.0f);
        f.Angle = Rnd.F(0, 6.28f);
        f.Spin = Rnd.F(-2.4f, 2.4f) * (hasWind ? 2.2f : (hasStorm ? 1.6f : 1.0f));
        f.R = 1; f.G = 1; f.B = 1;
        f.X = (hasWind || hasStorm) ? Rnd.F(-160, W + 40) : Rnd.F(-40, W + 40);
        f.Y = y ?? -Rnd.F(2, 30);

        switch (eff)
        {
            case SceneKind.Rain:
            case SceneKind.Storm:
                bool storm = eff == SceneKind.Storm || hasStorm;
                f.InFront = false;
                f.X = (storm || hasWind) ? Rnd.F(-220, W + 40) : Rnd.F(-70, W + 40);
                f.Y = y ?? -Rnd.F(2, storm ? 140f : 100f);
                f.Size = Rnd.F(storm ? 11f : 9f, storm ? 23f : 18f);
                f.Vx = Rnd.F(storm ? 95f : 22f, storm ? 245f : 82f) + (hasWind ? Rnd.F(120f, 230f) : 0f);
                f.Vy = Rnd.F(storm ? 480f : 380f, storm ? 900f : 720f) * (hasWind ? 1.22f : 1.0f);
                f.Alpha = Rnd.F(0.32f, storm ? 0.68f : 0.56f) + (hasSun ? 0.06f : 0f);
                if (hasSun) { f.R = 0.96f; f.G = 0.95f; f.B = 0.90f; } // Sunshower warm clear glint
                else { f.R = 0.91f; f.G = 0.94f; f.B = 0.98f; }        // Translucent natural rainwater
                f.SwayAmp = 0;
                break;
            case SceneKind.Wind:
                f.X = y.HasValue ? Rnd.F(0, W) : -Rnd.F(10, 60);
                f.Y = Rnd.F(10, H * 0.92f);
                f.Size = Rnd.F(16f, 40f);
                f.Vx = Rnd.F(340f, 580f) * (hasStorm ? 1.28f : 1.0f);
                f.Vy = Rnd.F(14f, 70f);
                f.Alpha = Rnd.F(0.24f, 0.58f);
                f.R = 0.86f; f.G = 0.94f; f.B = 1.0f;
                f.SwayAmp = Rnd.F(10f, 28f);
                break;
            case SceneKind.Sun:
                f.Y = y ?? Rnd.F(0, H * 0.9f);
                f.Size = Rnd.F(2.4f, 5.2f);
                f.Vx = Rnd.F(-14f, 14f) + (hasWind ? Rnd.F(40f, 95f) : 0f);
                f.Vy = Rnd.F(10f, 26f);
                f.Alpha = Rnd.F(0.34f, 0.82f);
                f.R = 1.0f; f.G = Rnd.F(0.84f, 0.96f); f.B = Rnd.F(0.40f, 0.70f);
                break;
            case SceneKind.Stars:
            case SceneKind.Aurora:
                bool shooting = eff == SceneKind.Stars && Rnd.F(0, 1) < 0.055f;
                if (shooting)
                {
                    f.X = Rnd.F(W * 0.35f, W + 20);
                    f.Y = Rnd.F(10, H * 0.35f);
                    f.Vx = -Rnd.F(360f, 520f);
                    f.Vy = Rnd.F(140f, 240f);
                    f.Size = Rnd.F(18f, 28f);
                    f.Alpha = 0.92f;
                    f.InFront = false;
                }
                else
                {
                    f.Y = Rnd.F(10, H * 0.72f);
                    f.Vx = 0; f.Vy = 0;
                    f.Size = Rnd.F(2.0f, 4.4f);
                    f.Alpha = Rnd.F(0.45f, 0.95f);
                    f.SwayFreq = Rnd.F(1.6f, 4.2f);
                }
                f.R = 0.96f; f.G = 0.96f; f.B = 1.0f;
                break;
            case SceneKind.Fireworks:
            {
                float rx = Rnd.F(W * 0.08f, W * 0.92f);
                InitRocket(f, rx, (GroundForX(rx)?.TopY ?? H) - 4f);
                if (hasWind || hasStorm) f.Vx += (hasWind ? 70f : 38f);
                break;
            }
            case SceneKind.Confetti:
            {
                f.InFront = false;
                f.Size = Rnd.F(3.8f, 6.2f);
                f.Vx = Rnd.F(-28f, 28f) + (hasWind ? Rnd.F(90f, 200f) : 0f) + (hasStorm ? Rnd.F(45f, 110f) : 0f);
                f.Vy = Rnd.F(42f, 92f) * (hasStorm ? 1.38f : (hasWind ? 1.18f : 1.0f));
                f.Alpha = 0.94f;
                f.Spin = Rnd.F(-6f, 6f) * (hasWind ? 1.8f : 1.0f);
                int cc = (int)Rnd.F(0, 6);
                (f.R, f.G, f.B) = cc switch
                {
                    0 => (1.0f, 0.28f, 0.42f),
                    1 => (0.24f, 0.78f, 1.0f),
                    2 => (1.0f, 0.84f, 0.16f),
                    3 => (0.32f, 0.92f, 0.56f),
                    4 => (0.78f, 0.42f, 1.0f),
                    _ => (1.0f, 0.56f, 0.20f),
                };
                break;
            }
            case SceneKind.Leaves:
                f.Size = Rnd.F(4.5f, 7.8f);
                f.Vx = Rnd.F(10f, 35f) + (hasWind ? Rnd.F(110f, 240f) : 0f) + (hasStorm ? Rnd.F(55f, 130f) : 0f);
                f.Vy = Rnd.F(35f, 72f) * (hasStorm ? 1.35f : (hasWind ? 1.15f : 1.0f));
                f.Alpha = Rnd.F(0.75f, 0.96f);
                int lc = (int)Rnd.F(0, 4);
                (f.R, f.G, f.B) = lc switch
                {
                    0 => (0.94f, 0.44f, 0.12f),
                    1 => (0.86f, 0.22f, 0.16f),
                    2 => (0.96f, 0.72f, 0.14f),
                    _ => (0.76f, 0.36f, 0.14f),
                };
                break;
            case SceneKind.Blossoms:
                f.Size = Rnd.F(3.6f, 6.2f);
                f.Vx = Rnd.F(14f, 40f) + (hasWind ? Rnd.F(105f, 220f) : 0f) + (hasStorm ? Rnd.F(50f, 120f) : 0f);
                f.Vy = Rnd.F(24f, 52f) * (hasStorm ? 1.40f : (hasWind ? 1.18f : 1.0f));
                f.Alpha = Rnd.F(0.70f, 0.95f);
                f.R = 1.0f; f.G = Rnd.F(0.68f, 0.84f); f.B = Rnd.F(0.80f, 0.92f);
                break;
            case SceneKind.Bubbles:
                f.Y = y ?? H + Rnd.F(8, 40);
                f.Size = Rnd.F(8.5f, 17.5f);
                f.Vx = Rnd.F(-16f, 16f) + (hasWind ? Rnd.F(75f, 165f) : 0f) + (hasStorm ? Rnd.F(35f, 85f) : 0f);
                f.Vy = -Rnd.F(36f, 76f) * (hasWind ? 1.18f : 1.0f);
                f.Alpha = MathF.Min(0.96f, Rnd.F(0.62f, 0.88f) + (hasSun ? 0.08f : 0f));
                f.InFront = false;
                int bc = (int)Rnd.F(0, 5);
                (f.R, f.G, f.B) = bc switch
                {
                    0 => (0.45f, 0.92f, 1.00f),   // cyan
                    1 => (1.00f, 0.56f, 0.88f),   // pink/magenta
                    2 => (0.62f, 1.00f, 0.78f),   // mint
                    3 => (1.00f, 0.84f, 0.45f),   // gold
                    _ => (0.74f, 0.64f, 1.00f),   // violet
                };
                break;
            case SceneKind.Fireflies:
                f.Y = y ?? Rnd.F(30, H - 50);
                f.Size = Rnd.F(2.8f, 4.6f);
                f.Vx = Rnd.F(-24f, 24f) + (hasWind ? Rnd.F(25f, 65f) : 0f);
                f.Vy = Rnd.F(-16f, 16f);
                f.Alpha = Rnd.F(0.55f, 0.95f);
                f.InFront = false;
                f.SwayFreq = Rnd.F(1.5f, 3.6f);
                f.R = 0.85f; f.G = 1.0f; f.B = 0.32f;
                break;
            default: // Snow (rich snowfall scaled cleanly across Low, Mid, and High, with blizzard surge on Storm/Wind)
                int sTier = IntensityTier;
                float sTierSpd = sTier == 2 ? 1.16f : (sTier == 0 ? 0.96f : 1.06f);
                float sTierSz  = sTier == 2 ? 1.08f : (sTier == 0 ? 1.00f : 1.04f);
                f.Size = Rnd.F(L.SizeMin, L.SizeMax) * sTierSz * (hasStorm ? 1.12f : 1.0f);
                f.Vx = (hasWind ? Rnd.F(125f, 240f) : 0f) + (hasStorm ? Rnd.F(75f, 165f) : 0f);
                f.Vy = Rnd.F(L.SpeedMin, L.SpeedMax) * Cfg.FallSpeed * sTierSpd * (hasStorm ? 1.68f : 1.0f) * (hasWind ? 1.24f : 1.0f) * (hasRain ? 1.15f : 1.0f);
                f.Alpha = MathF.Min(1.0f, Rnd.F(L.AlphaMin, L.AlphaMax) + 0.08f + (hasSun || hasStorm || sTier == 2 ? 0.08f : 0f));
                if (hasSun && Rnd.F(0, 1) < 0.28f) { f.R = 1.0f; f.G = 0.96f; f.B = 0.84f; }
                break;
        }
    }

    void SpawnClump(float x, float y, float vx, float vy, long sourceId, float ignoreDur = 0.45f, bool cascade = false)
    {
        var f = Obtain();
        f.Clump = true;
        f.IsCascade = cascade;
        f.IsTrail = false;
        f.IsSplash = false;
        f.IsRocket = false;
        f.IsSpark = false;
        f.Resting = false;
        f.RestSurfaceId = -1;
        f.Kind = SceneKind.Snow;
        f.InFront = false;
        f.Layer = 2;
        f.Size = Rnd.F(2.5f, 5);
        f.Alpha = 0.95f;
        f.R = 1; f.G = 1; f.B = 1;
        f.Vx = vx; f.Vy = vy;
        f.IgnoreId = sourceId;
        f.IgnoreUntil = t + ignoreDur;
        f.X = x; f.Y = y;
    }

    void SpawnSplash(float x, float y, float r, float g, float b, int drops, float maxRippleR, bool addRipple = true, bool waterSplash = false)
    {
        int lvl = Math.Clamp(EffectiveSplashLevel, 0, 3);
        if (lvl == 0) return;
        // High (3) is right slightly above the old Low (0.50x/0.68x/0.76x), with Low and Normal scaled down smoothly below it
        float cntMul = lvl == 1 ? 0.44f : (lvl == 3 ? 0.86f : 0.64f);
        float spdMul = lvl == 1 ? 0.62f : (lvl == 3 ? 0.94f : 0.78f);
        float szMul  = lvl == 1 ? 0.75f : (lvl == 3 ? 0.96f : 0.85f);
        float ripMul = lvl == 1 ? 0.64f : (lvl == 3 ? 0.96f : 0.80f);

        if (waterSplash && drops >= 4) CozySound.TriggerSplash();
        if (waterSplash && r < 0.88f) { r = 0.92f; g = 0.96f; b = 0.99f; }
        if (addRipple && Ripples.Count < 240)
            Ripples.Add(new SplashRipple { X = x, Y = y, Age = 0, MaxAge = waterSplash ? 0.36f : 0.26f, MaxR = maxRippleR * ripMul, R = r, G = g, B = b });
        if (Flakes.Count >= ParticleCap) return;
        int scaledDrops = Math.Max(1, (int)MathF.Round(drops * cntMul));
        for (int k = 0; k < scaledDrops; k++)
        {
            var f = Obtain();
            f.Clump = false;
            f.IsTrail = false;
            f.IsSplash = true;
            f.IsRocket = false;
            f.IsSpark = false;
            f.Resting = false;
            f.RestSurfaceId = -1;
            f.InFront = true;
            f.Layer = 2;
            f.Kind = waterSplash ? SceneKind.Rain : SceneKind.Snow;
            f.Spin = waterSplash ? 1.0f : 0f;
            f.Size = (waterSplash ? Rnd.F(1.7f, 2.9f) : Rnd.F(1.3f, 2.3f)) * szMul;
            f.Alpha = waterSplash ? 0.64f : 0.86f;
            f.R = r; f.G = g; f.B = b;
            f.X = x + Rnd.F(-2.5f, 2.5f);
            f.Y = y - 1.5f;
            f.Vx = (waterSplash ? Rnd.F(-85f, 85f) : Rnd.F(-60f, 60f)) * spdMul;
            f.Vy = -(waterSplash ? Rnd.F(65f, 145f) : Rnd.F(40f, 105f)) * spdMul;
            f.Life = (waterSplash ? Rnd.F(0.30f, 0.56f) : Rnd.F(0.20f, 0.36f)) * (lvl == 1 ? 0.80f : (lvl == 3 ? 1.05f : 0.92f));
            f.MaxLife = f.Life;
        }
    }

    void SpawnWaterDrop(float x, float y, float vx, float vy, float size, long ignoreId, float ignoreDur = 0.45f, bool cascade = false)
    {
        if (Flakes.Count >= ParticleCap) return;
        var f = Obtain();
        f.Clump = false;
        f.IsTrail = false;
        f.IsSplash = true;
        f.IsCascade = cascade;
        f.IsRocket = false;
        f.IsSpark = false;
        f.Resting = false;
        f.RestSurfaceId = -1;
        f.InFront = true;
        f.Layer = 2;
        f.Kind = SceneKind.Rain;
        f.Spin = 2.0f;   // full gravity water drop that splashes & fills lower windows/taskbar on impact
        f.Size = size;
        f.Alpha = 0.68f;
        f.R = Rnd.F(0.90f, 0.96f); f.G = Rnd.F(0.94f, 0.98f); f.B = 0.99f;
        f.X = x; f.Y = y;
        f.Vx = vx; f.Vy = vy;
        f.IgnoreId = ignoreId;
        f.IgnoreUntil = t + ignoreDur;
        f.Life = 3.2f;
        f.MaxLife = f.Life;
    }

    void SpawnWaterSwipe(float x, float y, float swipeVx, float swipeVy, int drops, bool addRipple = false, long sourceId = -1)
    {
        int lvl = Math.Clamp(SplashLevel, 0, 3);
        if (lvl == 0) return;
        float spdMul = lvl == 1 ? 0.56f : (lvl == 3 ? 0.84f : 0.70f);
        float szMul  = lvl == 1 ? 0.72f : (lvl == 3 ? 0.92f : 0.82f);
        float ripR   = lvl == 1 ? 9f    : (lvl == 3 ? 15f   : 12f);

        if (addRipple && Ripples.Count < 240)
            Ripples.Add(new SplashRipple { X = x, Y = y, Age = 0, MaxAge = 0.34f, MaxR = ripR, R = 0.92f, G = 0.96f, B = 0.99f });
        if (Flakes.Count >= ParticleCap) return;
        int total = Math.Max(1, drops);
        for (int k = 0; k < total; k++)
        {
            var f = Obtain();
            f.Clump = false;
            f.IsTrail = false;
            f.IsSplash = true;
            f.IsRocket = false;
            f.IsSpark = false;
            f.Resting = false;
            f.RestSurfaceId = -1;
            f.InFront = true;
            f.Layer = 2;
            f.Kind = SceneKind.Rain;
            f.Spin = (k % 2 == 0) ? 2.0f : 1.0f; // half cascade back down onto taskbar/lower windows!
            f.Size = Rnd.F(1.8f, 2.9f) * szMul;
            f.Alpha = 0.64f;
            f.R = Rnd.F(0.90f, 0.96f); f.G = Rnd.F(0.94f, 0.98f); f.B = 0.99f;
            f.X = x + Rnd.F(-3f, 3f);
            f.Y = y - 1.5f;
            f.Vx = (swipeVx * Rnd.F(0.36f, 0.82f) + Rnd.F(-40f, 40f)) * spdMul;
            f.Vy = (-Rnd.F(38f, 108f) + Math.Clamp(swipeVy * 0.25f, -65f, 40f)) * spdMul;
            f.IgnoreId = sourceId;
            f.IgnoreUntil = t + 0.35f;
            f.Life = Rnd.F(0.85f, 1.65f);
            f.MaxLife = f.Life;
        }
    }

    void SpawnCascadeAmbient(float x, float y, float vx, float vy, SceneKind kind, long sourceId, bool cascade = false)
    {
        if (Flakes.Count >= ParticleCap) return;
        var f = Obtain();
        f.Clump = true;
        f.IsCascade = cascade;
        f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = false;
        f.Resting = false; f.RestSurfaceId = -1;
        f.InFront = false; f.Layer = 2;
        f.Kind = kind;
        f.X = x; f.Y = y;
        f.Vx = vx; f.Vy = vy;
        f.IgnoreId = sourceId;
        f.IgnoreUntil = t + (sourceId == GroundId ? 2.0f : 0.45f);
        f.SwayAmp = Rnd.F(8f, 18f); f.SwayFreq = Rnd.F(1.5f, 3.5f); f.Phase = Rnd.F(0, 6.28f); f.WindFactor = 0.4f;
        f.Angle = Rnd.F(0, 6.28f); f.Spin = Rnd.F(-5f, 5f);
        f.Alpha = 0.92f;
        switch (kind)
        {
            case SceneKind.Confetti:
                f.Size = Rnd.F(3.6f, 5.8f);
                int cc = (int)Rnd.F(0, 6);
                (f.R, f.G, f.B) = cc switch { 0 => (1f, 0.28f, 0.42f), 1 => (0.24f, 0.78f, 1f), 2 => (1f, 0.84f, 0.16f), 3 => (0.32f, 0.92f, 0.56f), 4 => (0.78f, 0.42f, 1f), _ => (1f, 0.56f, 0.20f) };
                break;
            case SceneKind.Bubbles:
                f.Size = Rnd.F(5.5f, 11.5f);
                f.Vx += Rnd.F(-35f, 35f);
                f.Vy = Rnd.F(25f, 85f);
                f.R = Rnd.F(0.45f, 1.0f); f.G = Rnd.F(0.75f, 1.0f); f.B = 1.0f;
                break;
            case SceneKind.Fireworks:
                f.Size = Rnd.F(2.0f, 3.6f);
                (f.R, f.G, f.B) = Rnd.F(0, 1) < 0.5f ? (1.0f, 0.74f, 0.22f) : (1.0f, 0.36f, 0.52f);
                break;
            case SceneKind.Aurora:
                f.Size = Rnd.F(2.8f, 4.6f);
                (f.R, f.G, f.B) = Rnd.F(0, 1) < 0.6f ? (0.22f, 0.98f, 0.72f) : (0.68f, 0.46f, 1.0f);
                break;
            case SceneKind.Stars:
                f.Size = Rnd.F(2.2f, 4.0f);
                f.R = 0.88f; f.G = 0.94f; f.B = 1.0f;
                break;
            case SceneKind.Fireflies:
                f.Size = Rnd.F(2.6f, 4.2f);
                f.R = 0.84f; f.G = 1.0f; f.B = 0.32f;
                break;
            case SceneKind.Sun:
                f.Size = Rnd.F(2.4f, 4.4f);
                f.R = 1.0f; f.G = 0.86f; f.B = 0.34f;
                break;
            default: // Wind frost/mist wisps
                f.Size = Rnd.F(3.2f, 5.5f);
                f.Vx += Rnd.F(35f, 110f);
                f.R = 0.84f; f.G = 0.93f; f.B = 1.0f;
                break;
        }
    }

    void SpawnBubbleBlast(float x, float y, float size, float r, float g, float b)
    {
        if (Ripples.Count < 140)
            Ripples.Add(new SplashRipple { X = x, Y = y, Age = 0, MaxAge = 0.25f, MaxR = size * 1.95f, R = r, G = g, B = b });
        if (Flakes.Count >= Cfg.MaxClumps + Cfg.TargetFlakes) return;
        int n = 8;
        for (int k = 0; k < n; k++)
        {
            float ang = k * (2f * MathF.PI / n) + Rnd.F(-0.22f, 0.22f);
            float spd = Rnd.F(48f, 105f);
            var f = Obtain();
            f.Clump = false;
            f.IsTrail = false;
            f.IsSplash = true;
            f.Resting = false;
            f.RestSurfaceId = -1;
            f.InFront = true;
            f.Layer = 2;
            f.Kind = SceneKind.Snow;
            f.Spin = 0;
            f.Size = Rnd.F(1.3f, 2.2f);
            f.Alpha = 0.92f;
            f.R = r; f.G = g; f.B = b;
            f.X = x + MathF.Cos(ang) * size * 0.65f;
            f.Y = y + MathF.Sin(ang) * size * 0.65f;
            f.Vx = MathF.Cos(ang) * spd;
            f.Vy = MathF.Sin(ang) * spd;
            f.Life = Rnd.F(0.22f, 0.36f);
        }
    }

    void SpawnTrail(float x, float y, int mode)
    {
        var f = Obtain();
        f.Clump = false;
        f.IsTrail = true;
        f.IsSplash = false;
        f.Resting = false;
        f.RestSurfaceId = -1;
        f.InFront = false;
        f.Layer = 2;
        f.IgnoreId = -1;
        f.Life = mode == 3 ? 1.0f : 0.65f;
        f.X = x + Rnd.F(-3, 3);
        f.Y = y + Rnd.F(-3, 3);
        f.SwayAmp = 6; f.SwayFreq = 4; f.Phase = Rnd.F(0, 6.28f); f.WindFactor = 0.15f;
        if (mode == 2) // Golden stardust sparkles
        {
            f.Kind = SceneKind.Fireflies;
            f.Size = Rnd.F(1.6f, 2.8f);
            f.Vx = Rnd.F(-16, 16); f.Vy = Rnd.F(6, 28);
            f.Alpha = 0.96f;
            f.R = 1.0f; f.G = Rnd.F(0.76f, 0.94f); f.B = Rnd.F(0.30f, 0.65f);
        }
        else if (mode == 3) // Bubbles
        {
            f.Kind = SceneKind.Bubbles;
            f.Size = Rnd.F(4.5f, 9.0f);
            f.Vx = Rnd.F(-16, 16); f.Vy = -Rnd.F(25, 55);
            f.Alpha = 0.72f;
            f.R = 0.72f; f.G = 0.88f; f.B = 1.0f;
        }
        else // Snowdust
        {
            f.Kind = SceneKind.Snow;
            f.Size = Rnd.F(2.2f, 4.2f);
            f.Vx = Rnd.F(-22, 22); f.Vy = Rnd.F(12, 38);
            f.Alpha = 0.85f;
            f.R = 1; f.G = 1; f.B = 1;
        }
    }

    void SpawnSweptLeaf(float x, float y, float vx, float vy, bool pink, long sourceId, bool cascade = false)
    {
        if (Flakes.Count >= Cfg.MaxClumps + Cfg.TargetFlakes) return;
        var f = Obtain();
        f.Clump = false; f.IsCascade = cascade; f.IsTrail = false; f.IsSplash = false; f.Resting = false; f.RestSurfaceId = -1;
        f.InFront = false; f.Layer = 2;
        f.Kind = pink ? SceneKind.Blossoms : SceneKind.Leaves;
        f.Size = Rnd.F(4f, 6.5f); f.Alpha = 0.90f;
        f.R = pink ? 1.0f : 0.94f; f.G = pink ? 0.74f : 0.46f; f.B = pink ? 0.85f : 0.14f;
        f.X = x; f.Y = y;
        f.Vx = vx; f.Vy = vy;
        f.SwayAmp = 14; f.SwayFreq = 2f; f.Phase = Rnd.F(0, 6.28f); f.WindFactor = 0.5f;
        f.Angle = Rnd.F(0, 6.28f); f.Spin = Rnd.F(-5, 5);
        f.IgnoreId = sourceId; f.IgnoreUntil = t + (sourceId == GroundId ? 2.5f : 0.45f);
    }

    void SweepSurface(Pile p, long surfaceId, float mx, float my, float mdx, float mdy, float dt)
    {
        float topReach = MathF.Max(26f, p.MaxH + 12f);
        float anchorY = p.VisualAnchorY;
        bool inRange = p.HangDown
            ? (my >= anchorY - 6f && my <= anchorY + topReach)
            : (my <= p.TopY + 10f && my >= p.TopY - topReach);
        if (!inRange) return;
        float reachX = Math.Clamp(MouseRadius * 0.26f, 7f, 24f);
        float lo = MathF.Min(mx, mx - mdx) - reachX, hi = MathF.Max(mx, mx - mdx) + reachX;
        int c0 = p.Col(MathF.Max(p.MinX, lo)), c1 = p.Col(MathF.Min(p.MinX + p.Width - 0.1f, hi));
        if (c0 < 0 || c1 < 0) return;

        float invDt = 1f / MathF.Max(dt, 0.003f);
        float vmx = mdx * invDt, vmy = mdy * invDt;
        bool autoLayerSwipe = activeBall == null && (MathF.Abs(vmy) > 75f || MathF.Abs(vmx) > 160f);
        bool canBrushSnow = LayerBrushOn || !SnowballsOn || autoLayerSwipe;
        float vx = Math.Clamp(vmx * 0.25f, -320, 320);
        float vy = p.HangDown ? MathF.Max(20f, vmy * 0.15f + 24f) : Math.Clamp(vmy * 0.15f - 30f, -220, 90);
        float clumpIgnore = surfaceId == GroundId ? 2.5f : 0.45f;
        var sp = SplashPresets[Math.Clamp(SplashLevel, 0, 3)];
        int waterSplashed = 0, leafSpawned = 0, snowSpawned = 0;

        for (int c = c0; c <= c1; c++)
        {
            if (p.Occ[c]) continue;
            if (p.W[c] > 0.04f)
            {
                if (waterSplashed < sp.wBursts && Rnd.F(0, 1) < sp.wProb)
                {
                    float wy = p.HangDown ? anchorY + p.W[c] : p.TopY - p.W[c];
                    SpawnWaterSwipe(p.ColX(c), wy, vx, vy, sp.wDrops, addRipple: waterSplashed == 0, sourceId: surfaceId);
                    waterSplashed++;
                }
                p.W[c] = 0f;
                p.Wv[c] = 0f;
                if (c > 0) p.Wv[c - 1] = 0f;
                p.WaterDirty = true;
            }
            if (p.L[c] > 0.20f)
            {
                p.L[c] = MathF.Max(0, p.L[c] - 1.8f);
                p.LeafDirty = true;
                if (leafSpawned < sp.lMax)
                {
                    float ly = p.HangDown ? anchorY + p.L[c] + 2f : p.TopY - p.L[c] - 2f;
                    SpawnSweptLeaf(p.ColX(c), ly, vx * 0.6f + Rnd.F(-30, 30), vy * 0.7f, p.LeafIsPink, surfaceId, cascade: p.HangDown);
                    leafSpawned++;
                }
            }
            if (p.A[c] > 0.16f)
            {
                p.A[c] = MathF.Max(0, p.A[c] - 1.4f);
                p.AmbDirty = true;
                if (snowSpawned < sp.sMax && p.AmbKind != SceneKind.Off)
                {
                    float ay = p.HangDown ? anchorY + p.A[c] + 2f : p.TopY - p.A[c] - 2f;
                    float avy = p.HangDown ? vy + Rnd.F(10, 35) : vy * 0.7f - Rnd.F(15, 45);
                    SpawnCascadeAmbient(p.ColX(c), ay, vx * 0.6f + Rnd.F(-35, 35), avy, p.AmbKind, surfaceId, cascade: p.HangDown);
                    snowSpawned++;
                }
            }
            bool upperLayer = !p.HangDown && p.H[c] > 6f && my < p.TopY - MathF.Min(8f, p.H[c] * 0.42f);
            if ((canBrushSnow || upperLayer) && p.H[c] > 0.2f)
            {
                float layerStep = LayerBrushOn ? MathF.Max(1.2f, p.MaxH * 0.16f) : 2.5f;
                float take = MathF.Min(p.H[c], layerStep);
                p.H[c] -= take;
                p.Dirty = true;
                if (snowSpawned < sp.sMax && take > 0.3f && Rnd.F(0, 1) < sp.sProb && Flakes.Count < ParticleCap)
                {
                    float hy = p.HangDown ? anchorY + p.H[c] : p.TopY - p.H[c];
                    float hvy = p.HangDown ? vy + Rnd.F(10, 35) : vy - Rnd.F(-15, 35);
                    SpawnClump(p.ColX(c), hy, vx + Rnd.F(-40, 40), hvy, surfaceId, clumpIgnore, cascade: p.HangDown);
                    snowSpawned++;
                }
            }
        }
    }

    void SweepWithMouse(float mx, float my, float dt)
    {
        if (float.IsNaN(prevSweepX)) { prevSweepX = mx; prevSweepY = my; }
        float mdx = mx - prevSweepX, mdy = my - prevSweepY;
        float dist2 = mdx * mdx + mdy * mdy;
        float invDt = 1f / MathF.Max(dt, 0.004f);
        float vmx = Math.Clamp(mdx * invDt, -1100f, 1100f);
        float vmy = Math.Clamp(mdy * invDt, -1100f, 1100f);
        float moveSpd = MathF.Sqrt(vmx * vmx + vmy * vmy);

        // 1. Real aerodynamic hover shield + vortex wake scaled cleanly by MouseRadius and SplashLevel
        float maxR = Math.Clamp(MouseRadius, 20f, 140f);
        float r2 = maxR * maxR;
        float hoverR = maxR * 0.68f, coreR = maxR * 0.32f;
        float rainDefR = MathF.Max(22f, maxR * 0.62f), rainSplashR = MathF.Max(13f, maxR * 0.32f);
        float hoverMul = SplashLevel == 0 ? 0.82f : (SplashLevel == 1 ? 0.90f : (SplashLevel >= 3 ? 1.08f : 1.00f));
        for (int i = Flakes.Count - 1; i >= 0; i--)
        {
            var f = Flakes[i];
            if (f.IsTrail || f.IsRocket) continue;
            if ((f.Kind == SceneKind.Stars || f.Kind == SceneKind.Aurora) && f.Vx == 0f && !f.Clump) continue;
            float dx = f.X - mx, dy = f.Y - my;
            float d2 = dx * dx + dy * dy;
            if (d2 >= r2) continue;

            float dist = MathF.Max(4f, MathF.Sqrt(d2));
            float inv = 1f / dist;
            float nx = dx * inv, ny = dy * inv;
            float tx = -ny, ty = nx;
            float k = 1f - dist / maxR;

            if (f.Resting)
            {
                if (dist2 >= 0.08f)
                {
                    f.Resting = false;
                    f.IgnoreId = f.RestSurfaceId; f.IgnoreUntil = t + 0.45f;
                    f.RestSurfaceId = -1;
                    f.Vx = Math.Clamp(vmx * 0.28f * hoverMul, -280f, 280f) + Rnd.F(-35f, 35f);
                    f.Vy = -Rnd.F(42f, 95f) * hoverMul + Math.Clamp(vmy * 0.12f, -80f, 40f);
                    f.Spin = Rnd.F(-7f, 7f);
                }
            }
            else if ((f.Kind == SceneKind.Rain || f.Kind == SceneKind.Storm) && !f.IsSplash)
            {
                if (dist < rainSplashR && moveSpd > 42f)
                {
                    float sProb = SplashLevel == 0 ? 0f : (SplashLevel == 1 ? 0.18f : (SplashLevel >= 3 ? 0.48f : 0.32f));
                    if (Rnd.F(0, 1) < sProb) SpawnSplash(f.X, f.Y, 0.92f, 0.96f, 0.99f, 3, 11f, addRipple: false, waterSplash: true);
                    Recycle(i);
                }
                else if (dist < rainDefR)
                {
                    // Gentle umbrella bow-wave around cursor deflecting rain/storm streaks sideways
                    float kr = (1f - dist / rainDefR) * hoverMul;
                    f.ImpVx = Math.Clamp(f.ImpVx + (nx * 1120f + vmx * 0.36f) * kr * dt, -420f, 420f);
                    f.ImpVy = Math.Clamp(f.ImpVy - (130f - ny * 300f) * kr * dt, -260f, 200f);
                }
            }
            else
            {
                if (dist < hoverR)
                {
                    float kh = (1f - dist / hoverR) * hoverMul;
                    float swirlSign = ((int)(f.Phase * 10f) & 1) == 0 ? 1f : -1f;
                    f.ImpVx = Math.Clamp(f.ImpVx + (nx * 1040f + tx * swirlSign * 330f) * kh * dt, -620f, 620f);
                    f.ImpVy = Math.Clamp(f.ImpVy + (ny * 760f + ty * swirlSign * 330f - 85f) * kh * dt, -560f, 560f);
                    f.Spin = Math.Clamp(f.Spin + swirlSign * kh * 6.0f * dt, -14f, 14f);
                    if (dist < coreR)
                    {
                        // Smooth inner shield push so falling snow gently parts around pointer tip
                        float kc = (1f - dist / coreR) * hoverMul;
                        f.X += nx * (140f * kc * dt);
                        f.Y += ny * (88f * kc * dt);
                    }
                }
                if (moveSpd > 18f)
                {
                    float k2 = k * k * hoverMul;
                    float wakeGain = MathF.Min(1f, dt * 34f);
                    float cross = nx * vmy - ny * vmx;
                    f.ImpVx = Math.Clamp(f.ImpVx + (vmx * 1.05f * k * hoverMul + nx * 690f * k2) * wakeGain, -680f, 680f);
                    f.ImpVy = Math.Clamp(f.ImpVy + (vmy * 0.85f * k * hoverMul + ny * 540f * k2 - 98f * k * hoverMul) * wakeGain, -600f, 600f);
                    f.Spin = Math.Clamp(f.Spin + cross * 0.018f * k, -16f, 16f);
                    f.X += mdx * 0.25f * k2;
                    f.Y += mdy * 0.18f * k2;
                }
            }
        }

        if (dist2 < 0.25f) return;

        // 2. Sweep accumulated snow, water puddles, and leaf piles on taskbar & visible window tops
        var hg = GroundFor(mx, my);
        if (hg != null && hg.IsTaskbar)
        {
            float gReach = MathF.Max(26f, hg.MaxH + 12f);
            if (my <= hg.TopY + 10 && my >= hg.TopY - gReach)
            {
                SweepSurface(hg, GroundId, mx, my, mdx, mdy, dt);
                return;
            }
        }
        foreach (var w in Order)
        {
            if (Piles.TryGetValue(w.Id, out var p))
            {
                float pReach = MathF.Max(26f, p.MaxH + 12f);
                bool hitY = p.HangDown
                    ? (my >= p.VisualAnchorY - 6f && my <= p.VisualAnchorY + pReach)
                    : (my <= p.TopY + 10f && my >= p.TopY - pReach);
                if (hitY && mx >= p.MinX && mx <= p.MinX + p.Width)
                {
                    SweepSurface(p, w.Id, mx, my, mdx, mdy, dt);
                    return;
                }
            }
            if (w.Contains(mx, my)) return;
        }
        if (hg != null && !hg.IsTaskbar) SweepSurface(hg, GroundId, mx, my, mdx, mdy, dt);
    }

    // Turn any accumulated weather surface (snow, pooled rainwater, leaves, blossoms, aurora/stars/confetti/etc.) into falling cascades into lower windows & taskbar
    void Release(Pile p, float vx, float vy, long id)
    {
        float fx = Math.Clamp(vx * 0.5f, -900, 900);
        float fy = Math.Clamp(vy * 0.4f, -500, 300);
        bool dropDown = p.HangDown || (MathF.Abs(vx) < 0.01f && MathF.Abs(vy) < 0.01f);
        float anchorY = p.VisualAnchorY;
        float ignoreDur = id == GroundId ? 2.5f : 0.22f;
        // Snowballs sitting on this surface get flung off too
        foreach (var b in Balls) if (b.Pile == p) b.Drop(fx + Rnd.F(-30, 30), fy - Rnd.F(20, 80));
        // Any resting leaves or blossoms on this surface wake up and fly off too
        foreach (var f in Flakes)
        {
            if (f.Resting && f.RestSurfaceId == id)
            {
                f.Resting = false; f.RestSurfaceId = -1;
                f.IsCascade = true;
                f.IgnoreId = id; f.IgnoreUntil = t + ignoreDur;
                f.Vx = fx * 0.4f + Rnd.F(-45, 45);
                f.Vy = dropDown ? Rnd.F(20, 85) : fy * 0.3f - Rnd.F(20, 75);
                f.Spin = Rnd.F(-3f, 3f);
            }
        }
        float total = p.Total;
        // Shaking a snowy window dislodges 2-3 glowing cool-blue snowballs cascading down (like the reel)
        if (id != GroundId && !p.HangDown && total > 18f && Balls.Count < Cfg.MaxBalls + 4)
        {
            int burstBalls = total > 65f ? 3 : 2;
            for (int bi = 0; bi < burstBalls; bi++)
            {
                float bx = p.MinX + p.Width * ((bi + 0.5f) / burstBalls + Rnd.F(-0.12f, 0.12f));
                var sb = new Snowball { X = Math.Clamp(bx, p.MinX + 12f, p.MinX + p.Width - 12f), Y = p.TopY - 8f, R = Rnd.F(9f, 13.5f) };
                sb.Drop(fx * 0.45f + Rnd.F(-110f, 110f), MathF.Min(fy * 0.35f, -40f) - Rnd.F(85f, 175f));
                Balls.Add(sb);
            }
        }
        if (total > 0.5f)
        {
            float budget = Math.Max(0, ParticleCap - Flakes.Count);
            float k = MathF.Min(1, budget / MathF.Max(1, total / 3.5f));
            for (int c = 0; c < p.Count; c++)
            {
                if (p.H[c] <= 0.6f) continue;
                float amount = p.H[c] / 3.5f * k;
                while (amount > 0)
                {
                    if (amount < 1 && Rnd.F(0, 1) > amount) break;
                    float sy = p.HangDown ? anchorY + Rnd.F(1f, MathF.Min(16f, p.H[c])) : p.TopY - Rnd.F(0, p.H[c]);
                    float svy = dropDown ? Rnd.F(24f, 92f) : fy - Rnd.F(10, 80);
                    SpawnClump(p.ColX(c) + Rnd.F(-1.5f, 1.5f), sy,
                               fx + Rnd.F(-40, 40), svy, id, ignoreDur, cascade: true);
                    amount -= 1;
                }
            }
        }
        float wTotal = p.WaterTotal;
        if (wTotal > 0.25f)
        {
            int capDrops = Math.Clamp((int)(wTotal * 0.35f), 14, 180);
            float prob = MathF.Min(1f, capDrops / MathF.Max(1f, wTotal / 1.5f));
            int step = Math.Max(1, p.Count / 140);
            for (int c = 0; c < p.Count; c += step)
            {
                if (p.W[c] <= 0.18f || Flakes.Count >= ParticleCap) continue;
                float drops = MathF.Min(3.5f, p.W[c] * 0.85f) * prob;
                while (drops > 0)
                {
                    if (drops < 1f && Rnd.F(0, 1) > drops) break;
                    float wy = p.HangDown ? anchorY + Rnd.F(1f, MathF.Min(14f, p.W[c])) : p.TopY - Rnd.F(0, p.W[c]);
                    float wvy = dropDown ? Rnd.F(35f, 120f) : fy * 0.35f + Rnd.F(15f, 95f);
                    SpawnWaterDrop(p.ColX(c) + Rnd.F(-2f, 2f), wy,
                                   fx * 0.45f + Rnd.F(-48f, 48f), wvy,
                                   Rnd.F(2.2f, 4.3f), id, ignoreDur, cascade: true);
                    drops -= 1f;
                }
            }
            int splashStep = Math.Max(4, p.Count / 16);
            for (int c = 0; c < p.Count; c += splashStep)
                if (p.W[c] > 0.35f) SpawnSplash(p.ColX(c), p.HangDown ? anchorY + 3f : p.TopY, 0.92f, 0.96f, 0.99f, 3, 12f, addRipple: false, waterSplash: true);
        }
        float lTotal = p.LeafTotal;
        if (lTotal > 0.25f)
        {
            int maxLeaves = Math.Clamp((int)(lTotal * 0.22f), 10, 120);
            int step = Math.Max(1, p.Count / maxLeaves);
            for (int c = 0; c < p.Count; c += step)
            {
                if (p.L[c] <= 0.20f || Flakes.Count >= ParticleCap) continue;
                float ly = p.HangDown ? anchorY + Rnd.F(1f, MathF.Min(14f, p.L[c])) : p.TopY - Rnd.F(0, p.L[c]);
                float lvy = dropDown ? Rnd.F(20f, 80f) : fy * 0.3f - Rnd.F(10, 65);
                SpawnSweptLeaf(p.ColX(c) + Rnd.F(-2, 2), ly,
                               fx * 0.4f + Rnd.F(-55, 55), lvy, p.LeafIsPink, id, cascade: true);
            }
        }
        float aTotal = p.AmbTotal;
        if (aTotal > 0.25f && p.AmbKind != SceneKind.Off)
        {
            int maxAmb = Math.Clamp((int)(aTotal * 0.24f), 12, 130);
            int step = Math.Max(1, p.Count / maxAmb);
            for (int c = 0; c < p.Count; c += step)
            {
                if (p.A[c] <= 0.20f || Flakes.Count >= ParticleCap) continue;
                float ay = p.HangDown ? anchorY + Rnd.F(1f, MathF.Min(14f, p.A[c])) : p.TopY - Rnd.F(0, p.A[c]);
                float avy = dropDown ? Rnd.F(20f, 85f) : fy * 0.3f - Rnd.F(5, 55);
                SpawnCascadeAmbient(p.ColX(c) + Rnd.F(-2, 2), ay,
                                    fx * 0.4f + Rnd.F(-45, 45), avy, p.AmbKind, id, cascade: true);
            }
        }
        p.Clear();
    }

    // MARK: Per-frame update

    public float Time => t;

    /// (mx, my) = mouse position in logical pixels
    public void TriggerClickBurst(float mx, float my)
    {
        if (!ClickBurstOn || IsPointInWindow(mx, my)) return;
        // Interactive puddle splash wave if clicking right over a water puddle on ground or window edge
        var cg = GroundFor(mx, my);
        if (HasWeather(SceneKind.Bubbles)) CozySound.TriggerBubblePop();
        if (cg != null && MathF.Abs(cg.TopY - my) < 22f)
        {
            int gc = cg.Col(mx);
            if (gc >= 0 && !cg.Occ[gc] && cg.W[gc] > 0.18f)
            {
                cg.WaveImpulse(gc, 0.90f);
                SpawnSplash(mx, cg.TopY - cg.W[gc], 0.92f, 0.96f, 0.99f, 8, 22f, addRipple: true, waterSplash: true);
            }
        }
        foreach (var kv in Piles)
        {
            var wp = kv.Value;
            float ay = wp.HangDown ? wp.VisualAnchorY : wp.TopY;
            if (MathF.Abs(ay - my) < 22f && mx >= wp.MinX && mx <= wp.MinX + wp.Width)
            {
                int wc = wp.Col(mx);
                if (wc >= 0 && !wp.Occ[wc] && wp.W[wc] > 0.18f)
                {
                    wp.WaveImpulse(wc, 0.85f);
                    SpawnSplash(mx, wp.HangDown ? ay + wp.W[wc] : wp.TopY - wp.W[wc], 0.92f, 0.96f, 0.99f, 7, 20f, addRipple: true, waterSplash: true);
                }
            }
        }

        if (Ripples.Count < 140)
            Ripples.Add(new SplashRipple { X = mx, Y = my, Age = 0, MaxAge = 0.42f, MaxR = 26f, R = 0.78f, G = 0.92f, B = 1.0f });
        int n = 10;
        for (int k = 0; k < n && Flakes.Count < ParticleCap; k++)
        {
            float ang = k * (2f * MathF.PI / n) + Rnd.F(-0.25f, 0.25f);
            float spd = Rnd.F(55f, 130f);
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.6f, 2.8f);
            f.Alpha = 0.96f;
            if (HasWeather(SceneKind.Blossoms) && (k % 2 == 0 || !HasWeather(SceneKind.Snow)))
                (f.R, f.G, f.B) = (1.0f, Rnd.F(0.62f, 0.82f), Rnd.F(0.76f, 0.92f));
            else if (HasWeather(SceneKind.Confetti) && k % 2 == 1)
                (f.R, f.G, f.B) = (Rnd.F(0.30f, 1.0f), Rnd.F(0.32f, 1.0f), Rnd.F(0.35f, 1.0f));
            else if (HasWeather(SceneKind.Bubbles) && k % 3 == 0)
                (f.R, f.G, f.B) = (0.64f, 0.94f, 1.0f);
            else
                (f.R, f.G, f.B) = (HasWeather(SceneKind.Snow) && (!HasWeather(SceneKind.Fireworks) || k % 2 == 0) && !HasWeather(SceneKind.Sun))
                    ? (0.94f, 0.98f, 1.0f) : (1.0f, Rnd.F(0.76f, 0.95f), Rnd.F(0.42f, 0.85f));
            f.X = mx; f.Y = my;
            f.Vx = MathF.Cos(ang) * spd; f.Vy = MathF.Sin(ang) * spd - 20f;
            f.Life = Rnd.F(0.35f, 0.62f); f.MaxLife = f.Life;
        }
        // Also pet any nearby companion!
        if (BuddyEmotesOn)
        {
            foreach (var b in Buddies)
            {
                float dx = b.X - mx, dy = (b.Y - 12f) - my;
                if (dx * dx + dy * dy <= 28f * 28f && b.EmoteCooldown <= 0f)
                {
                    SpawnEmote(b.X, b.Y - (b.IsFlying ? 14f : 28f), 0, 1.0f, 0.38f, 0.56f);
                    b.EmoteCooldown = 1.4f;
                }
            }
        }
    }

    public void TriggerCelebration()
    {
        CelebrationTimer = 6.0f;
        for (int k = 0; k < 4; k++)
            SpawnFireworkBurst(W * (0.18f + 0.21f * k), H * Rnd.F(0.10f, 0.46f), Rnd.F(0.4f, 1.0f), Rnd.F(0.4f, 1.0f), Rnd.F(0.4f, 1.0f));
        if (BuddyEmotesOn)
            foreach (var b in Buddies)
                SpawnEmote(b.X, b.Y - (b.IsFlying ? 14f : 28f), 2, 1.0f, 0.88f, 0.28f);
    }

    void SpawnFireworkBurst(float x, float y, float r, float g, float b)
    {
        if (Ripples.Count < 140)
            Ripples.Add(new SplashRipple { X = x, Y = y, Age = 0, MaxAge = 0.52f, MaxR = 40f, R = r, G = g, B = b });
        int n = 28;
        int sparkCap = ParticleCap + 900;
        for (int k = 0; k < n && Flakes.Count < sparkCap; k++)
        {
            float ang = k * (2f * MathF.PI / n) + Rnd.F(-0.12f, 0.12f);
            float spd = Rnd.F(95f, 235f);
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.8f, 3.2f); f.Alpha = 1.0f;
            f.R = r; f.G = g; f.B = b;
            f.X = x; f.Y = y;
            f.Vx = MathF.Cos(ang) * spd; f.Vy = MathF.Sin(ang) * spd;
            f.Life = Rnd.F(0.70f, 1.25f); f.MaxLife = f.Life;
        }
        int inner = 12;
        for (int k = 0; k < inner && Flakes.Count < sparkCap; k++)
        {
            float ang = k * (2f * MathF.PI / inner) + Rnd.F(-0.20f, 0.20f);
            float spd = Rnd.F(35f, 88f);
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.4f, 2.3f); f.Alpha = 0.96f;
            f.R = 1.0f; f.G = 0.94f; f.B = 0.68f;
            f.X = x; f.Y = y;
            f.Vx = MathF.Cos(ang) * spd; f.Vy = MathF.Sin(ang) * spd;
            f.Life = Rnd.F(0.55f, 0.95f); f.MaxLife = f.Life;
        }
        if (HasWeather(SceneKind.Confetti))
        {
            for (int k = 0; k < 10 && Flakes.Count < ParticleCap; k++)
            {
                float ang = Rnd.F(0, 6.28f), spd = Rnd.F(45f, 145f);
                SpawnCascadeAmbient(x, y, MathF.Cos(ang) * spd, MathF.Sin(ang) * spd - 35f, SceneKind.Confetti, BurstId);
            }
        }
    }

    void InitRocket(Flake f, float x, float launchY)
    {
        float targetY = Rnd.F(0, 1) < 0.62f ? Rnd.F(H * 0.06f, H * 0.28f) : Rnd.F(H * 0.28f, H * 0.54f);
        float dist = MathF.Max(80f, launchY - targetY);
        float gRocket = Cfg.Gravity * 0.22f;
        float v0 = MathF.Sqrt(2f * gRocket * dist);
        f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.Resting = false; f.RestSurfaceId = -1;
        f.IsRocket = true; f.IsSpark = false; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
        f.X = x; f.Y = launchY;
        f.Vx = Rnd.F(-65f, 65f);
        f.Vy = -v0 * Rnd.F(1.02f, 1.14f);
        f.Size = Rnd.F(2.5f, 3.8f);
        f.Alpha = 1.0f;
        CozySound.TriggerFireworkLaunch();
        f.Life = (v0 / gRocket) * Rnd.F(0.84f, 0.99f);
        f.MaxLife = f.Life;
        int fc = (int)Rnd.F(0, 5);
        (f.R, f.G, f.B) = fc switch
        {
            0 => (1.0f, 0.36f, 0.42f),
            1 => (0.34f, 0.88f, 1.0f),
            2 => (1.0f, 0.86f, 0.28f),
            3 => (0.78f, 0.48f, 1.0f),
            _ => (0.38f, 1.0f, 0.62f),
        };
    }

    void LaunchBuddyFirework(float x, float y)
    {
        if (Flakes.Count >= ParticleCap + 900) return;
        var f = Obtain();
        InitRocket(f, x, y);
        f.Vx = Rnd.F(-35f, 35f);
    }

    void SpawnEmote(float x, float y, int kind, float r, float g, float b)
    {
        if (!BuddyEmotesOn || Emotes.Count >= 40) return;
        Emotes.Add(new EmoteBubble { X = x + Rnd.F(-4f, 4f), Y = y, Vy = -Rnd.F(18f, 28f), Age = 0, MaxAge = 1.35f, Kind = kind, R = r, G = g, B = b });
    }

    public void Update(float dt, Func<List<Win>> readWindows, Func<List<GroundSpan>> readGrounds, float mx, float my)
    {
        t += dt;
        MouseX = mx; MouseY = my;
        if (StormFlash > 0) StormFlash = MathF.Max(0, StormFlash - dt * 2.6f);
        if (CelebrationTimer > 0) CelebrationTimer = MathF.Max(0, CelebrationTimer - dt);

        // Sky easter eggs: Santa sleigh in Snow (or when FestivePropsOn in night/snow scenes), glowing Comet in Stars/Aurora
        bool showSleigh = (EffectiveSkyEffectsOn || EffectiveFestivePropsOn)
            && (HasWeather(SceneKind.Snow) || (EffectiveFestivePropsOn && (HasWeather(SceneKind.Stars) || HasWeather(SceneKind.Aurora))));
        if (showSleigh)
        {
            NextSleighAt -= dt;
            if (NextSleighAt <= 0 && SleighX < -100f) { SleighX = -80f; }
            if (SleighX >= -100f)
            {
                float prevSleighX = SleighX;
                SleighX += 96f * dt;
                // Golden stardust behind sleigh
                if (!PowerSaving && Rnd.F(0, 1) < 0.38f && Flakes.Count < ParticleCap)
                {
                    var f = Obtain();
                    f.Clump = false; f.IsTrail = true; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
                    f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
                    f.Size = Rnd.F(1.3f, 2.3f); f.Alpha = 0.88f;
                    f.R = 1.0f; f.G = Rnd.F(0.78f, 0.94f); f.B = Rnd.F(0.24f, 0.48f);
                    f.X = SleighX - 18f + Rnd.F(-8f, 8f);
                    f.Y = 88f + 12f * MathF.Sin(t * 2.1f) + Rnd.F(-5f, 5f);
                    f.Vx = Rnd.F(-18f, 8f); f.Vy = Rnd.F(6f, 22f);
                    f.Life = Rnd.F(0.45f, 0.85f); f.MaxLife = f.Life;
                }
                if (EffectiveFestivePropsOn && Gifts.Count < 4)
                {
                    if (prevSleighX < W * 0.50f && SleighX >= W * 0.50f)
                        SpawnParachuteGift(SleighX - 4f, 96f + 12f * MathF.Sin(t * 2.1f));
                    else if (prevSleighX < W * 0.25f && SleighX >= W * 0.25f && Rnd.F(0, 1) < 0.55f)
                        SpawnParachuteGift(SleighX - 4f, 96f + 12f * MathF.Sin(t * 2.1f));
                }
                if (SleighX > W + 140f) { SleighX = -120f; NextSleighAt = EffectiveFestivePropsOn ? Rnd.F(16f, 28f) : Rnd.F(24f, 42f); }
            }
        }
        else SleighX = -120f;

        if (EffectiveSkyEffectsOn && (HasWeather(SceneKind.Stars) || HasWeather(SceneKind.Aurora)))
        {
            if (CometLife > 0) { CometLife -= dt; CometX += CometVx * dt; CometY += CometVy * dt; }
            else
            {
                CometTimer -= dt;
                if (CometTimer <= 0)
                {
                    CometTimer = Rnd.F(9f, 18f);
                    CometX = Rnd.F(W * 0.25f, W * 0.95f);
                    CometY = Rnd.F(16f, H * 0.28f);
                    CometVx = -Rnd.F(260f, 380f);
                    CometVy = Rnd.F(85f, 155f);
                    CometLife = Rnd.F(0.85f, 1.35f);
                }
            }
        }
        else CometLife = 0f;

        // Campfire sparks
        var fireGround = GroundForX(CampfireX);
        if (EffectiveCampfireOn && fireGround != null && (HasWeather(SceneKind.Snow) || HasWeather(SceneKind.Stars) || HasWeather(SceneKind.Aurora) || HasWeather(SceneKind.Fireflies) || HasWeather(SceneKind.Leaves)))
        {
            CampfireX = Math.Clamp(CampfireX, 72f, MathF.Max(72f, W - 72f));
            if (Rnd.F(0, 1) < 0.22f && Flakes.Count < ParticleCap)
            {
                var f = Obtain();
                f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
                f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireflies;
                f.Size = Rnd.F(1.2f, 2.2f); f.Alpha = 0.92f;
                f.R = 1.0f; f.G = Rnd.F(0.45f, 0.85f); f.B = 0.14f;
                f.X = CampfireX + Rnd.F(-8f, 8f); f.Y = fireGround.TopY - (FullScreenSnowOn ? GroundSnowAt(CampfireX) : 0f) - 6f;
                f.Vx = Rnd.F(-16f, 16f); f.Vy = -Rnd.F(28f, 60f);
                f.Life = Rnd.F(0.45f, 0.95f); f.MaxLife = f.Life;
            }
        }
        if (EffectiveTrailMode > 0 && MixCount > 0 && !float.IsNaN(lastTrailX))
        {
            if (FullScreenSnowOn || !IsPointInWindow(mx, my))
            {
                float ddx = mx - lastTrailX, ddy = my - lastTrailY;
                float dist = MathF.Sqrt(ddx * ddx + ddy * ddy);
                if (dist >= 7f)
                {
                    int steps = Math.Min(5, (int)(dist / 8f));
                    for (int s = 1; s <= steps; s++)
                    {
                        float u = s / (float)steps;
                        SpawnTrail(lastTrailX + ddx * u, lastTrailY + ddy * u, EffectiveTrailMode);
                    }
                    lastTrailX = mx; lastTrailY = my;
                }
            }
            else { lastTrailX = mx; lastTrailY = my; }
        }
        else { lastTrailX = mx; lastTrailY = my; }

        pollAcc += dt;
        float pollInt = PowerSaving ? 0.65f : Cfg.PollInterval;
        if (pollAcc >= pollInt)
        {
            PollWindows(pollAcc, readWindows(), readGrounds());
            pollAcc = 0;
            if (initialSnowmanPending && Grounds.Count > 0)
            {
                initialSnowmanPending = false;
                if (SlingshotOn && SnowballsOn && !HasSnowman()) SpawnBigSnowman();
            }
        }
        StepFlakes(dt);
        float wNormFlow = StrongWindActive ? CurrentWind / 170f : CurrentWind / 450f;
        int overflowBudget = 3;
        foreach (var kv in Piles)
        {
            var p = kv.Value;
            p.RelaxWater(dt, wNormFlow);
            if (!PowerSaving && !p.HangDown && overflowBudget > 0 && p.Count >= 4 && Flakes.Count < ParticleCap)
            {
                int[] edgeCols = { 0, 1, p.Count - 2, p.Count - 1 };
                foreach (int ec in edgeCols)
                {
                    if (overflowBudget <= 0) break;
                    if (!p.Occ[ec] && p.WaterCaps[ec] > 0.35f && p.W[ec] >= p.WaterCaps[ec] * 0.94f && Rnd.F(0, 1) < 0.20f)
                    {
                        float drain = MathF.Min(p.W[ec], 0.42f);
                        p.W[ec] -= drain;
                        p.WaterDirty = true;
                        float outDir = ec < p.Count / 2 ? -1f : 1f;
                        SpawnWaterDrop(p.ColX(ec), p.TopY - p.W[ec], CurrentWind * 0.22f + outDir * Rnd.F(8f, 22f), 18f, Rnd.F(1.8f, 2.7f), kv.Key, 0.28f);
                        overflowBudget--;
                    }
                }
            }
        }
        for (int gi = 0; gi < Grounds.Count; gi++) Grounds[gi].RelaxWater(dt, wNormFlow);
        if (dragBall != null) StepDrag(dragBall, dt, mx, my);
        else if (SlingDragging) StepSlingshotDrag(dt, mx, my);
        else if (!CraneDragging)
        {
            if (SnowballsOn && !LayerBrushOn) UpdateRolling(mx, my);
            else activeBall = null;
            if (MouseSweepOn) SweepWithMouse(mx, my, dt);
        }
        prevSweepX = mx; prevSweepY = my;
        StepSlingshotIdle(dt);
        StepSlingShots(dt);
        StepFestiveProps(dt, mx, my);
        StepBalls(dt);
        if (EffectiveToyBallOn) StepToyBall(dt, mx, my);
        else draggingToyBall = Ball.Dragging = false;
        if (CraneDragging) StepCraneDrag(dt, mx, my);
        else
        {
            if (VehicleAuto)
            {
                var autoK = AutoVehicleKindForWeather();
                if (autoK.HasValue) Crane.Kind = autoK.Value;
                else { Crane.SurfaceId = -1; Crane.State = CraneState.Patrol; Crane.BladeSnow = 0f; }
            }
            else Crane.Kind = ManualVehicleKind;
            if (EffectiveCraneOn) StepCrane(dt);
        }
        if (dragBuddy != null) StepBuddyDrag(dt, mx, my);
        StepBuddies(dt);
        StepEmotesAndFootprints(dt);
        UpdateLights();
    }

    void StepEmotesAndFootprints(float dt)
    {
        float wind = CurrentWind;
        bool windActive = StrongWindActive;
        for (int i = Emotes.Count - 1; i >= 0; i--)
        {
            var e = Emotes[i];
            e.Age += dt;
            if (windActive) e.X += wind * 0.10f * dt;
            e.Y += e.Vy * dt;
            if (e.Age >= e.MaxAge) { Emotes[i] = Emotes[^1]; Emotes.RemoveAt(Emotes.Count - 1); }
            else Emotes[i] = e;
        }
        for (int i = Footprints.Count - 1; i >= 0; i--)
        {
            var fp = Footprints[i];
            fp.Age += dt;
            if (fp.Age >= fp.MaxAge) { Footprints[i] = Footprints[^1]; Footprints.RemoveAt(Footprints.Count - 1); }
            else Footprints[i] = fp;
        }
        for (int i = Shots.Count - 1; i >= 0; i--)
        {
            var sh = Shots[i];
            sh.Age += dt;
            sh.Vy += Cfg.Gravity * (sh.Kind == 1 ? 0.16f : 0.45f) * dt;
            if (windActive) sh.Vx = Math.Clamp(sh.Vx + wind * (sh.Kind == 1 ? 0.45f : 0.25f) * dt, -340f, 340f);
            sh.X += sh.Vx * dt;
            sh.Y += sh.Vy * dt;
            bool hit = sh.Age >= sh.MaxAge;
            if (!hit && sh.Kind == 0 && sh.Age > 0.12f)
            {
                foreach (var b in Buddies)
                {
                    if (b.IsFlying) continue;
                    float dx = sh.X - b.X, dy = sh.Y - (b.Y - 12f);
                    if (dx * dx + dy * dy < 16f * 16f)
                    {
                        hit = true;
                        if (BuddyEmotesOn && b.EmoteCooldown <= 0f)
                        {
                            SpawnEmote(b.X, b.Y - 28f, 2, 0.72f, 0.92f, 1.0f);
                            b.EmoteCooldown = 2.0f;
                        }
                        break;
                    }
                }
            }
            if (hit)
            {
                if (sh.Kind == 0) SpawnSplash(sh.X, sh.Y, 0.95f, 0.98f, 1.0f, 2, 9f, addRipple: false);
                Shots[i] = Shots[^1];
                Shots.RemoveAt(Shots.Count - 1);
            }
            else Shots[i] = sh;
        }
    }

    // MARK: - Gulail (Slingshot), Big Snowman & Festive Props

    public bool SlingAnchor(out float ax, out float ay, out float baseY)
    {
        SlingX = Math.Clamp(172f, 140f, MathF.Max(140f, W - 140f));
        var g = GroundForX(SlingX);
        if (g == null) { ax = ay = baseY = 0f; return false; }
        ax = SlingX;
        baseY = g.TopY - (FullScreenSnowOn ? GroundSnowAt(SlingX) : 0f);
        ay = baseY - 52f;
        return FullScreenSnowOn || g.IsTaskbar || !IsPointInWindow(ax, ay + 12f, 6f);
    }

    bool HitSlingshot(float mx, float my)
    {
        if (!SlingAnchor(out float ax, out float ay, out float baseY)) return false;
        float px = ax + SlingPullX, py = ay + SlingPullY;
        float dPouch = (mx - px) * (mx - px) + (my - py) * (my - py);
        float dFrame = (mx - ax) * (mx - ax) + (my - (baseY - 32f)) * (my - (baseY - 32f));
        return dPouch <= 42f * 42f || dFrame <= 40f * 40f;
    }

    void StepSlingshotDrag(float dt, float mx, float my)
    {
        if (!SlingAnchor(out float ax, out float ay, out _)) { SlingDragging = false; SlingPullX = SlingPullY = 0f; return; }
        float dx = mx - ax, dy = my - ay;
        float d = MathF.Sqrt(dx * dx + dy * dy);
        const float maxPull = 112f;
        if (d > maxPull && d > 0.001f) { float k = maxPull / d; dx *= k; dy *= k; }
        SlingPullX = dx;
        SlingPullY = dy;
        float targetTilt = Math.Clamp(-dx * 0.0022f, -0.25f, 0.25f);
        SlingTilt += (targetTilt - SlingTilt) * MathF.Min(1f, dt * 16f);
    }

    void StepSlingshotIdle(float dt)
    {
        if (!SlingDragging)
        {
            SlingTilt += (0f - SlingTilt) * MathF.Min(1f, dt * 12f);
        }
        if (SlingBandVib > 0.002f)
        {
            SlingBandTime += dt * 44f;
            SlingBandVib *= MathF.Exp(-7.5f * dt);
            if (SlingBandVib < 0.005f) SlingBandVib = 0f;
        }
        if (SlingReload < 1f)
            SlingReload = MathF.Min(1f, SlingReload + dt * 3.4f);
    }

    void LaunchSlingshot()
    {
        if (!SlingAnchor(out float ax, out float ay, out _)) { SlingPullX = SlingPullY = 0f; return; }
        float len = MathF.Sqrt(SlingPullX * SlingPullX + SlingPullY * SlingPullY);
        if (len >= 14f && SlingShots.Count < 18)
        {
            float power = Math.Clamp(len / 112f, 0.15f, 1f);
            SlingShots.Add(new SlingProjectile
            {
                X = ax + SlingPullX,
                Y = ay + SlingPullY,
                Vx = -SlingPullX * 11.4f,
                Vy = -SlingPullY * 11.4f,
                R = 8.0f + power * 3.8f,
            });
            SlingBandVib = Math.Clamp(power * 1.15f, 0.35f, 1.15f);
            SlingBandTime = 0f;
            SlingReload = 0f;
            SpawnSplash(ax, ay, 0.92f, 0.97f, 1.0f, 3, 12f, addRipple: false);
        }
        SlingPullX = SlingPullY = 0f;
    }

    void StepSlingShots(float dt)
    {
        for (int i = SlingShots.Count - 1; i >= 0; i--)
        {
            var sh = SlingShots[i];
            sh.Age += dt;
            sh.Trail.Add((sh.X, sh.Y));
            if (sh.Trail.Count > 12) sh.Trail.RemoveAt(0);
            bool hit = sh.Age >= sh.MaxAge || sh.X < -60f || sh.X > W + 60f || sh.Y > H + 60f;
            float hdt = dt * 0.5f;
            for (int sub = 0; sub < 2 && !hit; sub++)
            {
                float prevY = sh.Y;
                sh.Vy += Cfg.Gravity * 0.68f * hdt;
                if (StrongWindActive) sh.Vx = Math.Clamp(sh.Vx + CurrentWind * 0.22f * hdt, -1450f, 1450f);
                sh.X += sh.Vx * hdt;
                sh.Y += sh.Vy * hdt;

                // 1. Hit Snowballs / Snowmen (knock down snowmen!)
                Snowball hitBall = null;
                for (int bi = Balls.Count - 1; bi >= 0; bi--)
                {
                    var b = Balls[bi];
                    if (b.Hidden || (b.Falling && b.KeepDecorWhileFalling)) continue;
                    float dx = sh.X - b.X, dy = sh.Y - b.Y;
                    float rad = sh.R + b.R + 5f;
                    if (dx * dx + dy * dy <= rad * rad) { hitBall = b; break; }
                }
                if (hitBall != null)
                {
                    KnockDownSnowball(hitBall, sh.Vx, sh.Vy);
                    hit = true;
                    break;
                }

                // 2. Hit Parachute Gifts
                if (EffectiveFestivePropsOn)
                {
                    for (int gi = Gifts.Count - 1; gi >= 0; gi--)
                    {
                        var g = Gifts[gi];
                        float dx = sh.X - g.X, dy = sh.Y - g.Y;
                        if (dx * dx + dy * dy <= (sh.R + 20f) * (sh.R + 20f))
                        {
                            BurstParachuteGift(g);
                            hit = true;
                            break;
                        }
                    }
                    if (hit) break;
                }

                // 3. Hit Hanging Jingle Bells
                if (EffectiveFestivePropsOn && HitHangingBells(sh.X, sh.Y, sh.R + 14f))
                {
                    BellVel += Math.Clamp(sh.Vx * 0.018f, -12f, 12f);
                    SpawnBellSparkles(12);
                    hit = true;
                    break;
                }

                // 4. Hit Christmas Tree
                if (EffectiveFestivePropsOn && HitChristmasTree(sh.X, sh.Y, sh.R + 8f))
                {
                    TreeWobble = 1.25f;
                    SpawnTreeSparkles(14);
                    hit = true;
                    break;
                }

                // 5. Hit Toy Ball
                if (EffectiveToyBallOn)
                {
                    float dx = sh.X - Ball.X, dy = sh.Y - Ball.Y;
                    if (dx * dx + dy * dy <= (sh.R + Ball.R + 6f) * (sh.R + Ball.R + 6f))
                    {
                        Ball.Vx = Math.Clamp(Ball.Vx + sh.Vx * 0.45f, -540f, 540f);
                        Ball.Vy = -Rnd.F(180f, 300f);
                        SpawnSplash(sh.X, sh.Y, 1.0f, 0.92f, 0.45f, 4, 14f, addRipple: false);
                        hit = true;
                        break;
                    }
                }

                // 6. Hit Snow Vehicle
                if (EffectiveCraneOn && Crane.SurfaceId != -1
                    && MathF.Abs(sh.X - Crane.X) <= 26f && sh.Y >= Crane.Y - 26f && sh.Y <= Crane.Y + 4f)
                {
                    Crane.SurfaceId = -1;
                    Crane.SurfaceOrderIndex = -1;
                    Crane.State = CraneState.Falling;
                    Crane.Vy = -145f;
                    Crane.Vx = Math.Clamp(sh.Vx * 0.25f, -130f, 130f);
                    SpawnSplash(sh.X, sh.Y, 0.95f, 0.98f, 1.0f, 5, 16f, addRipple: false);
                    hit = true;
                    break;
                }

                // 7. Hit Companions (playful hop + emote)
                if (EffectiveBuddiesOn)
                {
                    foreach (var b in Buddies)
                    {
                        if (b.IsFlying) continue;
                        float dx = sh.X - b.X, dy = sh.Y - (b.Y - 14f);
                        if (dx * dx + dy * dy <= (sh.R + 16f) * (sh.R + 16f))
                        {
                            b.SurfaceId = -1;
                            b.State = CraneState.Falling;
                            b.Vy = -150f;
                            b.Vx = Math.Clamp(sh.Vx * 0.22f, -110f, 110f);
                            if (BuddyEmotesOn) SpawnEmote(b.X, b.Y - 30f, 2, 1.0f, 0.88f, 0.30f);
                            hit = true;
                            break;
                        }
                    }
                    if (hit) break;
                }

                // 8. Hit ground / window top snowbank
                if (sh.Age > 0.08f && sh.Vy > 0)
                {
                    var p = LandingSurface(sh.X, prevY + sh.R, sh.Y + sh.R);
                    if (p != null)
                    {
                        int col = p.Col(sh.X);
                        if (col >= 0 && p.H[col] > 1.5f)
                        {
                            p.H[col] = MathF.Max(0f, p.H[col] - 2.5f);
                            p.Dirty = true;
                        }
                        SpawnSplash(sh.X, sh.Y, 0.94f, 0.98f, 1.0f, 6, 16f, addRipple: true);
                        for (int k = 0; k < 6 && Flakes.Count < ParticleCap; k++)
                            SpawnClump(sh.X + Rnd.F(-6f, 6f), sh.Y - 2f, sh.Vx * 0.15f + Rnd.F(-85f, 85f), -Rnd.F(45f, 135f), BurstId);
                        hit = true;
                        break;
                    }
                }
            }

            if (hit)
            {
                if (sh.X >= 0 && sh.X <= W && sh.Y >= 0 && sh.Y <= H)
                    SpawnSplash(sh.X, sh.Y, 0.94f, 0.98f, 1.0f, 4, 14f, addRipple: false);
                SlingShots[i] = SlingShots[^1];
                SlingShots.RemoveAt(SlingShots.Count - 1);
            }
        }
    }

    void KnockDownSnowball(Snowball hitBall, float vx, float vy)
    {
        var st = Stack(BaseOf(hitBall));
        if (st.Count >= 2)
        {
            for (int k = 0; k < st.Count; k++)
            {
                var sb = st[k];
                sb.KeepDecorWhileFalling = true;
                float kickX, kickY;
                if (sb == hitBall)
                {
                    kickX = vx * 0.46f + Rnd.F(-45f, 45f);
                    kickY = MathF.Min(vy * 0.25f, -35f) - Rnd.F(95f, 170f);
                }
                else if (k > st.IndexOf(hitBall))
                {
                    kickX = vx * 0.28f + Rnd.F(-165f, 165f);
                    kickY = -Rnd.F(165f, 275f);
                }
                else
                {
                    kickX = vx * 0.20f + Rnd.F(-95f, 95f);
                    kickY = -Rnd.F(65f, 135f);
                }
                sb.Drop(Math.Clamp(kickX, -620f, 620f), Math.Clamp(kickY, -420f, 120f));
            }
            SpawnSplash(hitBall.X, hitBall.Y, 0.94f, 0.98f, 1.0f, 12, 34f, addRipple: true);
            int burstCount = Math.Min(24, Math.Max(14, ParticleCap - Flakes.Count));
            for (int k = 0; k < burstCount; k++)
                SpawnClump(hitBall.X + Rnd.F(-16f, 16f), hitBall.Y + Rnd.F(-14f, 14f),
                           vx * 0.22f + Rnd.F(-165f, 165f), -Rnd.F(70f, 230f), BurstId);
        }
        else
        {
            hitBall.KeepDecorWhileFalling = false;
            hitBall.Drop(Math.Clamp(vx * 0.52f + Rnd.F(-40f, 40f), -620f, 620f),
                         Math.Clamp(MathF.Min(vy * 0.28f, -55f) - Rnd.F(60f, 140f), -420f, 120f));
            SpawnSplash(hitBall.X, hitBall.Y, 0.94f, 0.98f, 1.0f, 8, 22f, addRipple: true);
            for (int k = 0; k < 10 && Flakes.Count < ParticleCap; k++)
                SpawnClump(hitBall.X + Rnd.F(-8f, 8f), hitBall.Y + Rnd.F(-8f, 8f),
                           vx * 0.2f + Rnd.F(-110f, 110f), -Rnd.F(50f, 165f), BurstId);
        }
    }

    public bool HasSnowman()
    {
        foreach (var b in Balls)
            if (b.Decor == 1 && !b.Falling && !b.Dragging && !b.Hidden) return true;
        return false;
    }

    public void SpawnBigSnowman()
    {
        float x = Math.Clamp(W * 0.72f, 260f, MathF.Max(260f, W - 180f));
        // Avoid overlapping existing snowman at same X
        for (int attempt = 0; attempt < 5; attempt++)
        {
            bool clash = false;
            foreach (var ex in Balls)
                if (!ex.Falling && MathF.Abs(ex.X - x) < 75f) { clash = true; break; }
            if (!clash) break;
            x = Math.Clamp(W * Rnd.F(0.35f, 0.80f), 250f, MathF.Max(250f, W - 170f));
        }
        var g = GroundForX(x) ?? Ground;
        if (g == null) return;

        var baseBall = new Snowball { X = x, R = 40f, Pile = g, PopScale = 0.55f, WobbleAmp = 2.5f };
        baseBall.Y = g.TopY - baseBall.R + 1.5f;
        var midBall = new Snowball { X = x, R = 31f, Below = baseBall, Decor = 2, PopScale = 0.55f, WobbleAmp = 3.6f };
        midBall.Y = baseBall.Y - baseBall.R * 0.86f - midBall.R * 0.80f;
        var headBall = new Snowball { X = x, R = 23f, Below = midBall, Decor = 1, PopScale = 0.55f, WobbleAmp = 4.8f };
        headBall.Y = midBall.Y - midBall.R * 0.86f - headBall.R * 0.80f;

        Balls.Add(baseBall);
        Balls.Add(midBall);
        Balls.Add(headBall);

        // Also place a cute tiny companion snowman near the bottom-right corner if fewer than 2 snowmen exist
        int snowmanCount = 0;
        foreach (var ex in Balls) if (ex.Decor == 1 && !ex.Falling && !ex.Hidden) snowmanCount++;
        if (snowmanCount < 2 && W > 680f)
        {
            float mx = Math.Clamp(W - 228f, x + 95f, W - 210f);
            if (MathF.Abs(mx - x) < 75f) mx = Math.Clamp(x - 95f, 245f, W - 210f);
            var mg = GroundForX(mx) ?? g;
            if (mg != null && MathF.Abs(mx - x) >= 68f)
            {
                var mb = new Snowball { X = mx, R = 19f, Pile = mg, PopScale = 0.55f, WobbleAmp = 2.0f };
                mb.Y = mg.TopY - mb.R + 1.5f;
                var mm = new Snowball { X = mx, R = 14.5f, Below = mb, Decor = 2, PopScale = 0.55f, WobbleAmp = 2.8f };
                mm.Y = mb.Y - mb.R * 0.86f - mm.R * 0.80f;
                var mh = new Snowball { X = mx, R = 11f, Below = mm, Decor = 1, PopScale = 0.55f, WobbleAmp = 3.5f };
                mh.Y = mm.Y - mm.R * 0.86f - mh.R * 0.80f;
                Balls.Add(mb);
                Balls.Add(mm);
                Balls.Add(mh);
            }
        }
        TrimBalls(headBall);
        SpawnSplash(x, g.TopY - 40f, 0.94f, 0.98f, 1.0f, 10, 28f, addRipple: false);
    }

    public Snowball DraggedSnowmanSnapTarget()
    {
        if (dragBall == null) return null;
        var tgt = StackTarget(dragBall);
        if (tgt == null) return null;
        return Stack(BaseOf(tgt)).Count == 2 ? tgt : null;
    }

    public void SetSlingshotEnabled(bool on)
    {
        if (SlingshotOn == on) return;
        SlingshotOn = on;
        SlingDragging = false;
        SlingPullX = SlingPullY = 0f;
        if (on && !HasSnowman()) SpawnBigSnowman();
    }

    public void LaunchGiftSleigh()
    {
        FestivePropsOn = true;
        if (SleighX < -100f) { SleighX = -80f; NextSleighAt = 0f; }
        SpawnParachuteGift(Rnd.F(W * 0.25f, W * 0.75f), -24f);
    }

    public (float x, float y) BellAnchorPos() => (W * 0.5f, 2f);

    bool HitHangingBells(float mx, float my, float pad = 0f)
    {
        var (bx, by) = BellAnchorPos();
        if (!FullScreenSnowOn && IsPointInWindow(bx, by + 22f, 6f)) return false;
        float dx = mx - (bx + MathF.Sin(BellAngle) * 18f), dy = my - (by + 20f);
        float r = 28f + pad;
        return dx * dx + dy * dy <= r * r;
    }

    public (float x, float y) TreeBasePos()
    {
        float tx = Math.Clamp(W - 114f, 260f, MathF.Max(260f, W - 90f));
        var g = GroundForX(tx);
        return (tx, (g?.TopY ?? H) - (FullScreenSnowOn ? GroundSnowAt(tx) : 0f));
    }

    public (float x, float y) SecondTreeBasePos()
    {
        float tx = Math.Clamp(W - 166f, 230f, MathF.Max(230f, W - 140f));
        var g = GroundForX(tx);
        return (tx, (g?.TopY ?? H) - (FullScreenSnowOn ? GroundSnowAt(tx) : 0f));
    }

    bool HitChristmasTree(float mx, float my, float pad = 0f)
    {
        var (tx, ty) = TreeBasePos();
        var g = GroundForX(tx);
        bool hitMain = g != null && (g.IsTaskbar || !IsPointInWindow(tx, ty - 40f, 8f))
            && MathF.Abs(mx - tx) <= 28f + pad && my >= ty - 86f - pad && my <= ty + 6f + pad;
        if (hitMain) return true;
        var (tx2, ty2) = SecondTreeBasePos();
        var g2 = GroundForX(tx2);
        return g2 != null && (g2.IsTaskbar || !IsPointInWindow(tx2, ty2 - 30f, 8f))
            && MathF.Abs(mx - tx2) <= 22f + pad && my >= ty2 - 64f - pad && my <= ty2 + 6f + pad;
    }

    ParachuteGift GiftAt(float mx, float my)
    {
        for (int i = Gifts.Count - 1; i >= 0; i--)
        {
            var g = Gifts[i];
            float dx = mx - g.X, dy = my - g.Y;
            if (dx * dx + dy * dy <= 24f * 24f) return g;
        }
        return null;
    }

    void SpawnParachuteGift(float x, float y)
    {
        if (Gifts.Count >= 4) return;
        Gifts.Add(new ParachuteGift
        {
            X = Math.Clamp(x, 60f, MathF.Max(60f, W - 60f)),
            Y = y,
            Vx = Rnd.F(-14f, 14f),
            Vy = Rnd.F(38f, 52f),
            SwayPhase = Rnd.F(0f, 6.28f),
            ColorKind = (int)Rnd.F(0f, 3f),
        });
    }

    void BurstParachuteGift(ParachuteGift g)
    {
        Gifts.Remove(g);
        float r = g.ColorKind == 0 ? 1.0f : (g.ColorKind == 1 ? 0.24f : 0.98f);
        float gr = g.ColorKind == 0 ? 0.28f : (g.ColorKind == 1 ? 0.88f : 0.80f);
        float bl = g.ColorKind == 0 ? 0.36f : (g.ColorKind == 1 ? 0.46f : 0.24f);
        SpawnSplash(g.X, g.Y, r, gr, bl, 10, 32f, addRipple: true);
        int n = Math.Min(18, Math.Max(10, ParticleCap - Flakes.Count));
        for (int k = 0; k < n; k++)
        {
            float ang = k * (2f * MathF.PI / n) + Rnd.F(-0.15f, 0.15f);
            float spd = Rnd.F(65f, 175f);
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.8f, 3.2f); f.Alpha = 1f;
            int c = k % 3;
            (f.R, f.G, f.B) = c == 0 ? (1f, 0.28f, 0.34f) : (c == 1 ? (0.28f, 0.94f, 0.48f) : (1f, 0.86f, 0.26f));
            f.X = g.X; f.Y = g.Y;
            f.Vx = MathF.Cos(ang) * spd; f.Vy = MathF.Sin(ang) * spd - 30f;
            f.Life = Rnd.F(0.6f, 1.05f); f.MaxLife = f.Life;
        }
    }

    void SpawnBellSparkles(int count)
    {
        var (bx, by) = BellAnchorPos();
        for (int k = 0; k < count && Flakes.Count < ParticleCap; k++)
        {
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.5f, 2.6f); f.Alpha = 0.98f;
            f.R = 1.0f; f.G = Rnd.F(0.80f, 0.94f); f.B = 0.28f;
            f.X = bx + Rnd.F(-18f, 18f); f.Y = by + Rnd.F(14f, 32f);
            f.Vx = Rnd.F(-65f, 65f); f.Vy = Rnd.F(15f, 75f);
            f.Life = Rnd.F(0.45f, 0.85f); f.MaxLife = f.Life;
        }
    }

    void SpawnTreeSparkles(int count)
    {
        var (tx, ty) = TreeBasePos();
        for (int k = 0; k < count && Flakes.Count < ParticleCap; k++)
        {
            var f = Obtain();
            f.Clump = false; f.IsTrail = false; f.IsSplash = false; f.IsRocket = false; f.IsSpark = true;
            f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = SceneKind.Fireworks;
            f.Size = Rnd.F(1.5f, 2.6f); f.Alpha = 0.95f;
            (f.R, f.G, f.B) = (k % 2 == 0) ? (0.94f, 0.98f, 1.0f) : (1.0f, 0.86f, 0.30f);
            f.X = tx + Rnd.F(-22f, 22f); f.Y = ty - Rnd.F(18f, 76f);
            f.Vx = Rnd.F(-55f, 55f); f.Vy = -Rnd.F(15f, 75f);
            f.Life = Rnd.F(0.50f, 0.95f); f.MaxLife = f.Life;
        }
    }

    void StepFestiveProps(float dt, float mx, float my)
    {
        if (!EffectiveFestivePropsOn)
        {
            Gifts.Clear();
            return;
        }

        // 1. Hanging Jingle Bells pendulum physics
        float springK = 26f;
        BellVel += (-springK * BellAngle - 2.6f * BellVel) * dt;
        BellAngle = Math.Clamp(BellAngle + BellVel * dt, -0.85f, 0.85f);
        if (BellSparkCooldown > 0f) BellSparkCooldown -= dt;
        if (HitHangingBells(mx, my) && BellSparkCooldown <= 0f)
        {
            float mdx = float.IsNaN(prevSweepX) ? 0f : mx - prevSweepX;
            if (MathF.Abs(mdx) > 1.5f)
            {
                BellVel += Math.Clamp(mdx * 0.16f, -5.5f, 5.5f);
                SpawnBellSparkles(4);
                BellSparkCooldown = 0.22f;
            }
        }

        // 2. Christmas Tree gentle wobble
        if (TreeWobble > 0.002f)
        {
            TreeWobblePhase += dt * 16f;
            TreeWobble *= MathF.Exp(-4.5f * dt);
            if (TreeWobble < 0.01f) TreeWobble = 0f;
        }

        // 3. Parachute Gifts drifting down
        NextGiftAt -= dt;
        if (NextGiftAt <= 0f && Gifts.Count < 2 && HasWeather(SceneKind.Snow))
        {
            NextGiftAt = Rnd.F(22f, 36f);
            if (SleighX < -100f) SpawnParachuteGift(Rnd.F(W * 0.22f, W * 0.78f), -24f);
        }

        for (int i = Gifts.Count - 1; i >= 0; i--)
        {
            var g = Gifts[i];
            g.Age += dt;
            if (!g.Landed)
            {
                g.SwayPhase += dt * 2.6f;
                float prevBottom = g.Y + 11f;
                float windPush = StrongWindActive ? CurrentWind * 0.14f : 0f;
                g.X = Math.Clamp(g.X + (MathF.Cos(g.SwayPhase) * 28f + windPush) * dt, 30f, W - 30f);
                g.Y += g.Vy * dt;
                var p = LandingSurface(g.X, prevBottom, g.Y + 11f);
                if (p != null)
                {
                    g.Y = p.TopY - 11f;
                    g.Landed = true;
                    g.LandTimer = 0f;
                }
                else if (g.Y > H + 30f) Gifts.RemoveAt(i);
            }
            else
            {
                g.LandTimer += dt;
                if (g.LandTimer >= 9.0f) BurstParachuteGift(g);
            }
        }
    }

    void StepToyBall(float dt, float mx, float my)
    {
        var tg = GroundFor(Ball.X > 0f ? Ball.X : W * 0.62f, Ball.Y);
        if (!ToyBallOn || tg == null) { draggingToyBall = Ball.Dragging = false; return; }
        if (Ball.X <= 0f) { Ball.X = Math.Clamp(W * 0.62f, 40f, W - 40f); tg = GroundForX(Ball.X) ?? tg; Ball.Y = tg.TopY - Ball.R; }
        if (Ball.Dragging)
        {
            float tx = Math.Clamp(mx, 18f, W - 18f);
            float ty = Math.Clamp(my, 18f, H - 6f);
            if (dt > 0)
            {
                Ball.Vx = Ball.Vx * 0.6f + (tx - Ball.X) / dt * 0.4f;
                Ball.Vy = Ball.Vy * 0.6f + (ty - Ball.Y) / dt * 0.4f;
            }
            Ball.Rot += (tx - Ball.X) / Ball.R;
            Ball.X = tx; Ball.Y = ty;
            return;
        }
        float floorY = tg.TopY - (FullScreenSnowOn ? GroundSnowAt(Ball.X) : 0f) - Ball.R;
        if (StrongWindActive)
        {
            float windPush = CurrentWind * (Ball.Y < floorY - 2f ? 0.65f : 0.36f);
            Ball.Vx = Math.Clamp(Ball.Vx + windPush * dt, -260f, 260f);
        }
        Ball.Vy += Cfg.Gravity * 0.85f * dt;
        Ball.X += Ball.Vx * dt;
        Ball.Y += Ball.Vy * dt;
        Ball.Rot += Ball.Vx * dt / Ball.R;
        if (Ball.X < Ball.R + 14f) { Ball.X = Ball.R + 14f; Ball.Vx = MathF.Abs(Ball.Vx) * 0.78f; }
        else if (Ball.X > W - Ball.R - 14f) { Ball.X = W - Ball.R - 14f; Ball.Vx = -MathF.Abs(Ball.Vx) * 0.78f; }
        if (Ball.Y >= floorY)
        {
            bool bounceSplash = MathF.Abs(Ball.Vy) > 55f;
            Ball.Y = floorY;
            if (bounceSplash)
            {
                Ball.Vy = -MathF.Abs(Ball.Vy) * 0.58f;
                int tcol = tg.Col(Ball.X);
                if (tcol >= 0 && !tg.Occ[tcol] && tg.W[tcol] > 0.25f)
                {
                    tg.WaveImpulse(tcol, Math.Clamp(MathF.Abs(Ball.Vy) * 0.0045f, 0.30f, 1.25f));
                    SpawnSplash(Ball.X, tg.TopY - tg.W[tcol], 0.92f, 0.96f, 0.99f, 6, 20f, addRipple: true, waterSplash: true);
                }
            }
            else Ball.Vy = 0f;
            Ball.Vx *= MathF.Max(0f, 1f - 1.35f * dt);
            if (MathF.Abs(Ball.Vx) < 3f) Ball.Vx = 0f;
        }
    }

    void PollWindows(float dt, List<Win> wins, List<GroundSpan> spans)
    {
        // Per-monitor taskbar / screen-bottom ledges
        if (spans == null || spans.Count == 0) spans = new List<GroundSpan> { new(0f, W, H, false) };
        bool groundsChanged = spans.Count != Grounds.Count;
        if (!groundsChanged)
        {
            for (int i = 0; i < spans.Count; i++)
            {
                var sp = spans[i]; var g = Grounds[i];
                if (MathF.Abs(sp.MinX - g.MinX) > 1f || MathF.Abs(sp.Width - g.Width) > 1f ||
                    MathF.Abs(sp.TopY - g.TopY) > 1f || sp.IsTaskbar != g.IsTaskbar)
                {
                    groundsChanged = true;
                    break;
                }
            }
        }
        if (groundsChanged) ResetGrounds(spans);

        // Closed / minimized windows: their snow just falls
        var alive = new HashSet<long>();
        foreach (var w in wins) alive.Add(w.Id);
        var gone = new List<long>();
        foreach (var kv in Piles) if (!alive.Contains(kv.Key)) gone.Add(kv.Key);
        foreach (var id in gone)
        {
            Release(Piles[id], 0, 0, id);
            Piles.Remove(id);
            lastRect.Remove(id);
            if (Crane.SurfaceId == id)
            {
                Crane.SurfaceId = -1;
                if (Crane.State == CraneState.Patrol) { Crane.State = CraneState.Falling; Crane.Vx = 0; Crane.Vy = 0; }
            }
            foreach (var b in Buddies)
            {
                if (b.SurfaceId == id && b.State == CraneState.Patrol)
                {
                    b.SurfaceId = -1; b.SurfaceOrderIndex = -1;
                    b.State = CraneState.Falling; b.Vx = 0; b.Vy = 0;
                }
            }
        }

        foreach (var r in wins)
        {
            if (Piles.TryGetValue(r.Id, out var pile) && lastRect.TryGetValue(r.Id, out var old))
            {
                bool widthChanged = MathF.Abs(old.Width - r.Width) > 1.5f;
                bool heightChanged = MathF.Abs((old.B - old.T) - (r.B - r.T)) > 2.5f;
                bool wasTopFlush = old.T < 16f, isTopFlush = r.T < 16f;
                if (widthChanged || heightChanged || (wasTopFlush != isTopFlush))
                {
                    // Any resize or fullscreen/restore transition drops accumulated particles and rebuilds the ledge cleanly
                    Release(pile, 0, 0, r.Id);
                    Piles[r.Id] = new Pile(r.L, r.T, r.Width, Cfg.WindowPileMax, LayerScale);
                    if (Crane.SurfaceId == r.Id && Crane.State == CraneState.Patrol)
                    {
                        if (isTopFlush) { Crane.SurfaceId = -1; Crane.State = CraneState.Falling; Crane.Vx = Crane.Vy = 0; }
                        else { Crane.X = Math.Clamp(Crane.X, r.L + 20, MathF.Max(r.L + 20, r.R - 20)); Crane.Y = r.T; }
                    }
                    foreach (var b in Buddies)
                    {
                        if (b.SurfaceId == r.Id && b.State == CraneState.Patrol)
                        {
                            if (isTopFlush) { b.SurfaceId = -1; b.SurfaceOrderIndex = -1; b.State = CraneState.Falling; b.Vx = b.Vy = 0; }
                            else { b.X = Math.Clamp(b.X, r.L + 16, MathF.Max(r.L + 16, r.R - 16)); b.Y = r.T; }
                        }
                    }
                }
                else if (MathF.Abs(old.L - r.L) > 0.3f || MathF.Abs(old.T - r.T) > 0.3f)
                {
                    // Window dragged: fling the snow off (if enabled) or move piles with the window
                    float dx = r.L - old.L, dy = r.T - old.T;
                    pile.MinX = r.L;
                    pile.TopY = r.T;
                    pile.HangDown = isTopFlush;
                    if (WindowShakeOn || MathF.Abs(dy) > 12f) Release(pile, dx / dt, dy / dt, r.Id);
                    if (Crane.SurfaceId == r.Id && Crane.State == CraneState.Patrol)
                    {
                        Crane.X = Math.Clamp(Crane.X + dx, r.L + 20, MathF.Max(r.L + 20, r.R - 20));
                        Crane.Y = r.T;
                    }
                    foreach (var b in Buddies)
                    {
                        if (b.SurfaceId == r.Id && b.State == CraneState.Patrol)
                        {
                            b.X = Math.Clamp(b.X + dx, r.L + 16, MathF.Max(r.L + 16, r.R - 16));
                            b.Y = r.T;
                        }
                    }
                }
            }
            else
            {
                Piles[r.Id] = new Pile(r.L, r.T, r.Width, Cfg.WindowPileMax, LayerScale);
            }
            lastRect[r.Id] = r;
        }
        Order = wins;

        ComputeOcclusion();
        foreach (var p in Piles.Values) { p.Relax(); p.RelaxLeaves(); p.RelaxAmbient(); }
        for (int gi = 0; gi < Grounds.Count; gi++)
        {
            Grounds[gi].Relax();
            Grounds[gi].RelaxLeaves();
            Grounds[gi].RelaxAmbient();
        }
    }

    // Parts of a window top hidden behind a front window get no accumulation and aren't drawn
    void ComputeOcclusion()
    {
        for (int i = 0; i < Order.Count; i++)
        {
            if (!Piles.TryGetValue(Order[i].Id, out var p)) continue;
            for (int c = 0; c < p.Count; c++)
            {
                float x = p.ColX(c);
                float y = p.HangDown ? p.VisualAnchorY + 2f : p.TopY - 1f;
                bool o = x < 0 || x > W || (!p.HangDown && y < 0);
                if (!o) for (int j = 0; j < i; j++) if (Order[j].Contains(x, y)) { o = true; break; }
                if (o != p.Occ[c]) { p.Occ[c] = o; if (o) { p.H[c] = 0; p.W[c] = 0; p.L[c] = 0; p.A[c] = 0; } p.Dirty = true; p.WaterDirty = true; p.LeafDirty = true; p.AmbDirty = true; }
            }
        }
        // The taskbar is always in front of windows; the plain screen bottom is not
        for (int gi = 0; gi < Grounds.Count; gi++)
        {
            var g = Grounds[gi];
            for (int c = 0; c < g.Count; c++)
            {
                bool o = false;
                if (!g.IsTaskbar)
                {
                    float x = g.ColX(c), y = g.TopY - 1;
                    foreach (var w in Order) if (w.Contains(x, y)) { o = true; break; }
                }
                if (o != g.Occ[c]) { g.Occ[c] = o; if (o) { g.H[c] = 0; g.W[c] = 0; g.L[c] = 0; g.A[c] = 0; } g.Dirty = true; g.WaterDirty = true; g.LeafDirty = true; g.AmbDirty = true; }
            }
        }
    }

    void StepFlakes(float dt)
    {
        for (int i = Ripples.Count - 1; i >= 0; i--)
        {
            var rp = Ripples[i];
            rp.Age += dt;
            if (rp.Age >= rp.MaxAge) { Ripples[i] = Ripples[^1]; Ripples.RemoveAt(Ripples.Count - 1); }
            else Ripples[i] = rp;
        }

        var eff = EffectiveScene;
        int tier = IntensityTier;
        bool hasSnow = HasWeather(SceneKind.Snow), hasRain = HasWeather(SceneKind.Rain), hasStorm = HasWeather(SceneKind.Storm),
             hasWind = HasWeather(SceneKind.Wind), hasSun = HasWeather(SceneKind.Sun), hasLeaves = HasWeather(SceneKind.Leaves),
             hasBlossoms = HasWeather(SceneKind.Blossoms);
        bool anyRain = hasRain || hasStorm;

        if (!anyRain)
        {
            float evap = (hasSun ? 0.32f : 0.10f) * dt;
            foreach (var p in Piles.Values) p.EvaporateWater(evap);
            for (int gi = 0; gi < Grounds.Count; gi++) Grounds[gi].EvaporateWater(evap);
        }
        else if (hasSun)
        {
            // Sunshower evaporation gently vaporizes excess puddles
            foreach (var p in Piles.Values) p.EvaporateWater(0.06f * dt);
            for (int gi = 0; gi < Grounds.Count; gi++) Grounds[gi].EvaporateWater(0.06f * dt);
        }
        if (!hasLeaves && !hasBlossoms)
        {
            float fade = 0.42f * dt;
            foreach (var p in Piles.Values) p.FadeLeaves(fade);
            Ground.FadeLeaves(fade);
        }

        Span<SceneKind> ambActive = stackalloc SceneKind[8];
        int ambCount = 0;
        foreach (var k in MixableScenes)
        {
            if (HasWeather(k) && k is SceneKind.Wind or SceneKind.Sun or SceneKind.Stars or SceneKind.Aurora or SceneKind.Fireflies or SceneKind.Bubbles or SceneKind.Confetti or SceneKind.Fireworks)
                ambActive[ambCount++] = k;
        }
        if (ambCount > 0)
        {
            SceneKind chosenAmb = ambActive[((int)(t * 3.0f)) % ambCount];
            float tierMul = tier == 0 ? 0.65f : (tier == 2 ? 1.55f : 1.0f);
            float baseRate = (chosenAmb is SceneKind.Stars or SceneKind.Aurora or SceneKind.Fireflies or SceneKind.Bubbles or SceneKind.Fireworks)
                ? 0.28f * tierMul * MathF.Max(0.85f, MathF.Sqrt(LayerScale))
                : 0.14f * tierMul * MathF.Max(0.85f, MathF.Sqrt(LayerScale));
            int colSamples = tier == 2 ? 4 : 2;
            foreach (var p in Piles.Values)
            {
                if (p.AmbKind != SceneKind.Off && !HasWeather(p.AmbKind)) p.FadeAmbient(0.65f * dt);
                if (p.Count > 0)
                {
                    for (int s = 0; s < colSamples; s++)
                    {
                        int rc = (int)Rnd.F(0, p.Count);
                        if (rc >= 0 && rc < p.Count && !p.Occ[rc]) p.AddAmbient(rc, baseRate * dt * 14f, chosenAmb);
                    }
                }
            }
            if (Ground.AmbKind != SceneKind.Off && !HasWeather(Ground.AmbKind)) Ground.FadeAmbient(0.65f * dt);
            if (Ground.Count > 0)
            {
                float gGain = GroundIsTaskbar ? Cfg.TaskbarGain : 1f;
                for (int s = 0; s < colSamples + 2; s++)
                {
                    int rc = (int)Rnd.F(0, Ground.Count);
                    if (rc >= 0 && rc < Ground.Count && !Ground.Occ[rc]) Ground.AddAmbient(rc, baseRate * dt * 14f * gGain, chosenAmb);
                }
            }
        }
        else
        {
            float fadeA = 0.55f * dt;
            foreach (var p in Piles.Values) p.FadeAmbient(fadeA);
            Ground.FadeAmbient(fadeA);
        }

        // Edge drips from rain-filled windows onto lower windows & taskbar
        if (anyRain && FootprintsOn)
        {
            float dripProb = (hasStorm ? 0.44f : 0.25f) * (hasWind ? 1.30f : 1.0f) * (tier == 2 ? 1.4f : (tier == 0 ? 0.65f : 1f));
            foreach (var w in Order)
            {
                if (!Piles.TryGetValue(w.Id, out var wp) || wp.HangDown || wp.Count < 8 || wp.WaterTotal < 1.8f) continue;
                if (Rnd.F(0, 1) > dripProb) continue;
                bool right = Rnd.F(0, 1) < 0.5f;
                int cEdge = right ? Math.Max(0, wp.Count - (int)Rnd.F(1, 5)) : Math.Min(wp.Count - 1, (int)Rnd.F(1, 5));
                if (wp.W[cEdge] < 0.35f) cEdge = (int)Rnd.F(0, wp.Count);
                if (cEdge < 0 || cEdge >= wp.Count || wp.Occ[cEdge] || wp.W[cEdge] < 0.35f) continue;
                float dx = wp.ColX(cEdge);
                bool corner = cEdge < 4 || cEdge > wp.Count - 5;
                if (!corner && wp.W[cEdge] < wp.WaterMaxH * 0.55f) continue;
                float edgeX = corner ? (dx < w.L + 16 ? w.L - 1.5f : w.R + 1.5f) : dx;
                float dripY = wp.HangDown ? wp.VisualAnchorY + wp.W[cEdge] : w.T + 1f;
                wp.W[cEdge] = MathF.Max(0f, wp.W[cEdge] - 0.14f);
                wp.WaterDirty = true;
                SpawnWaterDrop(edgeX, dripY, Rnd.F(-8f, 8f) + (hasWind ? 28f : 0f), Rnd.F(15f, 45f), Rnd.F(2.0f, 3.2f), w.Id, 0.35f, cascade: wp.HangDown);
            }
        }

        if (hasStorm && t >= nextFlashAt)
        {
            StormFlash = Rnd.F(0.88f, 1.0f);
            CozySound.TriggerThunder();
            StormBoltX = Rnd.F(0.16f, 0.84f);
            StormBoltSeed++;
            float windPace = hasWind ? 0.80f : 1.0f;
            float minGap = (tier == 2 ? 5.0f : (tier == 1 ? 7.2f : 9.5f)) * windPace;
            float maxGap = (tier == 2 ? 8.0f : (tier == 1 ? 10.5f : 13.0f)) * windPace;
            float burstProb = tier == 2 ? 0.55f : 0.40f;
            if (inStormBurst)
            {
                if (t < stormBurstUntil)
                {
                    nextFlashAt = t + Rnd.F(0.10f, 0.24f);
                }
                else
                {
                    inStormBurst = false;
                    nextFlashAt = t + Rnd.F(minGap, maxGap);
                }
            }
            else if (Rnd.F(0, 1) < burstProb)
            {
                inStormBurst = true;
                stormBurstUntil = t + Rnd.F(1.8f, 2.5f);
                nextFlashAt = t + Rnd.F(0.11f, 0.24f);
            }
            else
            {
                nextFlashAt = t + Rnd.F(minGap, maxGap);
            }
        }

        // Combined wind gusts from CurrentWind (Wind / Storm / combined scenes)
        float wind = CurrentWind;
        float airDrag = MathF.Exp(-1.35f * dt);

        Span<int> countsByKind = stackalloc int[16];
        for (int i = Flakes.Count - 1; i >= 0; i--)
        {
            var f = Flakes[i];
            float prevY = f.Y;
            if (f.IsTrail)
            {
                f.Life -= dt;
                f.X += (f.Vx + (StrongWindActive ? wind * 0.25f : 0f)) * dt;
                f.Y += f.Vy * dt;
                f.Alpha = MathF.Min(f.Alpha, MathF.Max(0, f.Life * 1.6f));
                if (f.Life <= 0) { Recycle(i); continue; }
            }
            else if (f.IsRocket)
            {
                f.Life -= dt;
                f.Vy += Cfg.Gravity * 0.22f * dt;
                f.X += (f.Vx + wind * 0.18f) * dt;
                f.Y += f.Vy * dt;
                if (f.Life <= 0 || f.Y <= H * 0.055f || f.Vy >= 10f)
                {
                    if (!IsPointInWindow(f.X, f.Y))
                    {
                        SpawnFireworkBurst(f.X, f.Y, f.R, f.G, f.B);
                        CozySound.TriggerFireworkBurst();
                    }
                    Recycle(i);
                    continue;
                }
                countsByKind[(int)f.Kind]++;
                continue;
            }
            else if (f.IsSpark)
            {
                f.Life -= dt;
                f.Vy += Cfg.Gravity * (f.Kind == SceneKind.Fireflies ? -0.05f : 0.28f) * dt;
                f.Vx = f.Vx * MathF.Max(0, 1 - 1.6f * dt) + wind * 0.28f * dt;
                f.X += (f.Vx + (StrongWindActive ? wind * 0.25f : 0f)) * dt;
                f.Y += f.Vy * dt;
                f.Alpha = Math.Clamp(f.Life / MathF.Max(0.1f, f.MaxLife), 0, 1);
                if (f.Kind == SceneKind.Fireworks && f.Vy > 0 && Ground != null)
                {
                    int gc = Ground.Col(f.X);
                    if (gc >= 0 && !Ground.Occ[gc] && f.Y >= Ground.Surface(gc))
                    {
                        Ground.AddAmbient(gc, 0.36f * (GroundIsTaskbar ? Cfg.TaskbarGain : 1f), SceneKind.Fireworks);
                        Recycle(i); continue;
                    }
                }
                if (f.Life <= 0 || f.Y > H + 12) { Recycle(i); continue; }
                continue;
            }
            else if (f.IsSplash)
            {
                f.Life -= dt;
                if (f.Spin >= 1.5f)
                {
                    f.Vy += Cfg.Gravity * 0.92f * dt;
                    f.Vx *= MathF.Max(0, 1 - 0.55f * dt);
                }
                else if (f.Spin > 0.5f)
                {
                    f.Vy += Cfg.Gravity * 0.78f * dt;
                    f.Vx *= MathF.Max(0, 1 - 1.0f * dt);
                }
                else
                {
                    f.Vy += Cfg.Gravity * 0.40f * dt;
                    f.Vx *= MathF.Max(0, 1 - 2.6f * dt);
                }
                f.X += (f.Vx + f.ImpVx * 0.45f + (StrongWindActive ? wind * 0.25f : 0f)) * dt;
                f.Y += (f.Vy + f.ImpVy * 0.45f) * dt;
                f.ImpVx *= airDrag;
                f.ImpVy *= airDrag;
                if (f.Spin >= 1.5f)
                    f.Alpha = MathF.Min(0.95f, MathF.Max(0.45f, f.Life * 1.4f));
                else
                    f.Alpha = MathF.Min(0.95f, MathF.Max(0, f.Life * (f.Spin > 0.5f ? 2.0f : 2.8f)));
                if (f.Life <= 0 || f.Y > H + 12) { Recycle(i); continue; }
            }
            else if (f.Resting)
            {
                // Wind gusts scoop resting leaves/blossoms/confetti back up into flight!
                if ((hasWind || hasStorm) && Rnd.F(0, 1) < (hasWind ? 0.012f : 0.005f))
                {
                    f.Resting = false;
                    f.IgnoreId = f.RestSurfaceId; f.IgnoreUntil = t + 0.45f;
                    f.RestSurfaceId = -1;
                    f.Vx = wind * 0.50f + Rnd.F(-25f, 45f);
                    f.Vy = -Rnd.F(42f, 95f);
                    f.Spin = Rnd.F(-6f, 6f);
                    f.Life = 0f;
                    countsByKind[(int)f.Kind]++;
                    continue;
                }
                f.Life -= dt;
                if (f.Life <= 0 || !TryGetSurface(f.RestSurfaceId, out var rp, out _)) { Recycle(i); continue; }
                int rc = rp.Col(f.X);
                if (rc < 0 || rp.Occ[rc]) { Recycle(i); continue; }
                f.Y = rp.Surface(rc) - 1.5f;
                if (f.Life < 0.8f) f.Alpha = MathF.Min(f.Alpha, f.Life);
                countsByKind[(int)f.Kind]++;
                continue;
            }
            else if (f.Clump)
            {
                float gMul = f.Kind switch
                {
                    SceneKind.Leaves or SceneKind.Blossoms or SceneKind.Confetti => 0.58f,
                    SceneKind.Bubbles => -0.08f,
                    SceneKind.Stars or SceneKind.Aurora or SceneKind.Fireflies or SceneKind.Sun or SceneKind.Wind => 0.45f,
                    _ => 1.0f,
                };
                if (f.Kind == SceneKind.Bubbles) f.Vy = Math.Clamp(f.Vy + Cfg.Gravity * gMul * dt, -65f, 80f);
                else f.Vy += Cfg.Gravity * gMul * dt;
                f.Vx *= MathF.Max(0, 1 - 1.2f * dt);
                float sway = f.SwayAmp > 0 ? MathF.Sin(t * f.SwayFreq + f.Phase) * f.SwayAmp * 0.5f : 0f;
                f.X += (f.Vx + sway + f.ImpVx) * dt;
                f.Y += (f.Vy + f.ImpVy) * dt;
                f.ImpVx *= airDrag;
                f.ImpVy *= airDrag;
                f.Angle += f.Spin * dt;
            }
            else if (f.Kind == SceneKind.Fireflies)
            {
                // Curious fireflies gently orbit / gravitate toward a nearby cursor
                float mdx = MouseX - f.X, mdy = MouseY - f.Y;
                float md2 = mdx * mdx + mdy * mdy;
                if (MouseX > 0 && MouseY > 0 && md2 < 115f * 115f && md2 > 22f * 22f)
                {
                    float dist = MathF.Sqrt(md2);
                    float pull = 28f * (1f - dist / 115f) * dt;
                    f.Vx = Math.Clamp(f.Vx + (mdx / dist) * pull, -42f, 42f);
                    f.Vy = Math.Clamp(f.Vy + (mdy / dist) * pull, -42f, 42f);
                }
                f.X += (f.Vx + wind * 0.12f + f.ImpVx + MathF.Sin(t * 1.4f + f.Phase) * 26f) * dt;
                f.Y += (f.Vy + f.ImpVy + MathF.Cos(t * 1.1f + f.Phase) * 18f) * dt;
                f.ImpVx *= airDrag;
                f.ImpVy *= airDrag;
                if (f.X < 10) f.Vx = MathF.Abs(f.Vx); else if (f.X > W - 10) f.Vx = -MathF.Abs(f.Vx);
                if (f.Y < 20) f.Vy = MathF.Abs(f.Vy); else if (f.Y > H - 40) f.Vy = -MathF.Abs(f.Vy);
            }
            else if (f.Kind == SceneKind.Stars || f.Kind == SceneKind.Aurora)
            {
                f.X += f.Vx * dt;
                f.Y += f.Vy * dt;
                if (f.Vx != 0 && (f.X < -40 || f.Y > H)) { Recycle(i); continue; }
            }
            else
            {
                float sway = f.SwayAmp > 0 ? MathF.Sin(t * f.SwayFreq + f.Phase) * f.SwayAmp : 0;
                f.X += (f.Vx + wind * f.WindFactor + sway + f.ImpVx) * dt;
                f.Y += (f.Vy + f.ImpVy) * dt;
                f.ImpVx *= airDrag;
                f.ImpVy *= airDrag;
                f.Angle += f.Spin * dt;
                if (f.Kind == SceneKind.Wind)
                {
                    if (f.X > W + 50) f.X = -50;
                }
                else
                {
                    if (f.X < -40) f.X += W + 80; else if (f.X > W + 40) f.X -= W + 80;
                }
            }

            bool gone = false;
            // Pop bubbles on mouse touch, bumping a window, or raindrops hitting them during Rain+Bubbles / Storm+Bubbles
            if (f.Kind == SceneKind.Bubbles && !f.IsTrail && !f.IsSplash)
            {
                float bdx = f.X - MouseX, bdy = f.Y - MouseY;
                bool hit = bdx * bdx + bdy * bdy <= (f.Size + 8) * (f.Size + 8);
                if (!hit) foreach (var w in Order) if (w.Contains(f.X, f.Y) && MathF.Abs(f.Y - w.B) < 12) { hit = true; break; }
                if (!hit && anyRain && f.Y > 40f && Rnd.F(0, 1) < (hasStorm ? 0.0045f : 0.0022f)) hit = true;
                if (hit)
                {
                    SpawnBubbleBlast(f.X, f.Y, f.Size, f.R, f.G, f.B);
                    gone = true;
                }
            }

            bool isWaterDrop = f.IsSplash && f.Spin >= 1.5f && f.Kind == SceneKind.Rain;
            bool canHitSurface = !f.IsTrail && !f.Resting &&
                ((!f.IsSplash && (f.Clump || f.Kind is SceneKind.Snow or SceneKind.Rain or SceneKind.Storm or SceneKind.Leaves or SceneKind.Blossoms or SceneKind.Wind or SceneKind.Sun or SceneKind.Confetti))
                 || isWaterDrop);

            if (!gone && f.Y > prevY && canHitSurface)
            {
                bool pilesSnow = f.Kind == SceneKind.Snow;
                bool isRain = isWaterDrop || f.Kind == SceneKind.Rain || f.Kind == SceneKind.Storm;
                bool isLeaf = f.Kind == SceneKind.Leaves || f.Kind == SceneKind.Blossoms;
                bool isAmb = f.Kind is SceneKind.Wind or SceneKind.Sun or SceneKind.Stars or SceneKind.Aurora or SceneKind.Fireflies or SceneKind.Bubbles or SceneKind.Confetti or SceneKind.Fireworks;
                long hitSurfaceId = -1;
                float hitY = f.Y;
                float hitWaterDepth = 0f;

                // Window tops, front to back (skip top-flush/maximized HangDown windows so titlebars stay clean)
                foreach (var w in Order)
                {
                    if (!Piles.TryGetValue(w.Id, out var pile) || pile.HangDown) continue;
                    if (f.InFront && !isWaterDrop) continue;
                    if ((f.Clump || isLeaf || isWaterDrop) && w.Id == f.IgnoreId && t < f.IgnoreUntil) continue;
                    int c = pile.Col(f.X);
                    if (c < 0 || pile.Occ[c]) continue;
                    float s = pile.Surface(c);
                    if (prevY <= s && f.Y > s)
                    {
                        hitWaterDepth = pile.W[c];
                        if (pilesSnow) pile.Add(c, f.Clump ? 1.6f : f.Size * 0.16f);
                        else if (isRain) pile.AddWater(c, (isWaterDrop ? 0.68f : (f.Kind == SceneKind.Storm ? 0.56f : 0.36f)) * MathF.Max(1f, MathF.Sqrt(LayerScale)));
                        else if (isLeaf) pile.AddLeaf(c, f.Clump ? 1.15f : 0.72f, f.Kind == SceneKind.Blossoms);
                        else if (isAmb) pile.AddAmbient(c, f.Clump ? 0.95f : (f.Kind == SceneKind.Confetti ? 0.56f : 0.42f), f.Kind);
                        hitSurfaceId = w.Id;
                        hitY = s;
                        gone = true;
                        break;
                    }
                }
                // Then the taskbar / bottom of the screen
                if (!gone && !((f.Clump || isLeaf || isWaterDrop) && f.IgnoreId == GroundId && t < f.IgnoreUntil))
                {
                    var fg = GroundFor(f.X, f.Y);
                    int c = fg != null ? fg.Col(f.X) : -1;
                    if (fg != null && c >= 0 && f.Y > fg.Surface(c))
                    {
                        if (!fg.Occ[c])
                        {
                            hitWaterDepth = fg.W[c];
                            float fullMul = FullScreenSnowOn ? (FullSnowAutoClearing ? 0.25f : 3.4f) : 1f;
                            float gain = (fg.IsTaskbar ? Cfg.TaskbarGain : 1f) * fullMul;
                            if (pilesSnow) fg.Add(c, (f.Clump ? 1.6f : f.Size * 0.12f) * gain);
                            else if (isRain) fg.AddWater(c, (isWaterDrop ? 0.72f : (f.Kind == SceneKind.Storm ? 0.52f : 0.34f)) * gain * MathF.Max(1f, MathF.Sqrt(LayerScale)));
                            else if (isLeaf) fg.AddLeaf(c, (f.Clump ? 1.15f : 0.68f) * gain, f.Kind == SceneKind.Blossoms);
                            else if (isAmb) fg.AddAmbient(c, (f.Clump ? 0.95f : (f.Kind == SceneKind.Confetti ? 0.54f : 0.40f)) * gain, f.Kind);
                            hitSurfaceId = GroundId;
                            hitY = fg.Surface(c);
                        }
                        gone = true;
                    }
                }

                if (gone && hitSurfaceId != -1)
                {
                    if (isRain)
                    {
                        int spLvl = EffectiveSplashLevel;
                        float hitProb = spLvl == 0 ? 0f : (spLvl == 1 ? 0.26f : (spLvl >= 3 ? 0.68f : 0.46f));
                        if ((isWaterDrop && spLvl > 0) || Rnd.F(0, 1) < hitProb)
                        {
                            bool deep = hitWaterDepth > 0.30f;
                            int drops = isWaterDrop ? 4 : (f.Kind == SceneKind.Storm ? (deep ? 5 : 3) : (deep ? 4 : 2));
                            float ripR = isWaterDrop ? 17f : (f.Kind == SceneKind.Storm ? (deep ? 19f : 14f) : (deep ? 15f : 11f));
                            SpawnSplash(f.X, hitY, 0.92f, 0.96f, 0.99f, drops, ripR, addRipple: true, waterSplash: true);
                        }
                    }
                    else if (f.Clump && f.Kind == SceneKind.Snow)
                    {
                        if (Rnd.F(0, 1) < 0.45f) SpawnSplash(f.X, hitY, 0.96f, 0.98f, 1.0f, 2, 8f, addRipple: false);
                    }
                    else if (isLeaf || (f.Kind == SceneKind.Confetti && f.Clump))
                    {
                        if (Rnd.F(0, 1) < 0.35f)
                        {
                            // Keep some distinct resting leaves/blossoms/confetti perched on top of the drift
                            f.Resting = true;
                            f.Clump = false;
                            f.RestSurfaceId = hitSurfaceId;
                            f.Y = hitY - 1.5f;
                            f.Vx = 0; f.Vy = 0; f.Spin = 0;
                            f.Life = Rnd.F(3.0f, 5.5f);
                            gone = false;
                        }
                    }
                    else if (f.Kind == SceneKind.Wind)
                    {
                        SpawnSplash(f.X, hitY, 0.88f, 0.94f, 1.0f, 2, 8f, addRipple: false);
                    }
                    else if (f.Kind == SceneKind.Sun)
                    {
                        if (f.Clump) SpawnSplash(f.X, hitY, 1.0f, 0.88f, 0.36f, 2, 9f, addRipple: true);
                        else
                        {
                            f.Vy = -MathF.Abs(f.Vy) - 6f;
                            f.Y = hitY - 2f;
                            gone = false;
                        }
                    }
                    else if (f.Clump)
                    {
                        SpawnSplash(f.X, hitY, f.R, f.G, f.B, 2, 9f, addRipple: true);
                    }
                }
            }

            if (!gone && !f.IsTrail && !f.IsSplash && !f.Resting)
            {
                // Particles that fall "behind" a window disappear (stars/fireflies/bubbles and released minimize/resize cascade drops stay visible)
                if (!f.InFront && !f.IsCascade && f.Kind != SceneKind.Stars && f.Kind != SceneKind.Aurora && f.Kind != SceneKind.Fireflies && f.Kind != SceneKind.Bubbles)
                    foreach (var w in Order) if (w.Contains(f.X, f.Y)) { gone = true; break; }
                if (f.Kind == SceneKind.Bubbles && f.Y < -10)
                {
                    SpawnBubbleBlast(f.X, 10f, f.Size, f.R, f.G, f.B);
                    gone = true;
                }
                else if (f.Y > H + 20) gone = true;
                if (f.Clump && (f.X < -80 || f.X > W + 80)) gone = true;
            }

            if (gone) Recycle(i);
            else if (!f.Clump && !f.IsTrail && !f.IsSplash && !f.IsSpark) countsByKind[(int)f.Kind]++;
        }

        if (MixCount == 0) { lastEffScene = SceneKind.Off; lastMixMask = MixMask; lastMixMode = MixMode; return; }

        Span<SceneKind> active = stackalloc SceneKind[14];
        int activeCount = 0;
        foreach (var sc in MixableScenes) if (HasWeather(sc)) active[activeCount++] = sc;

        bool sceneChanged = MixMode != lastMixMode || (MixMode ? MixMask != lastMixMask : eff != lastEffScene);
        lastEffScene = eff;
        lastMixMask = MixMask;
        lastMixMode = MixMode;

        for (int sIdx = 0; sIdx < activeCount; sIdx++)
        {
            var sc = active[sIdx];
            int targetSc = EffectiveTargetFor(sc, activeCount);
            if (PowerSaving && countsByKind[(int)sc] > targetSc)
            {
                int excess = countsByKind[(int)sc] - targetSc;
                for (int i = Flakes.Count - 1; i >= 0 && excess > 0; i--)
                {
                    var fl = Flakes[i];
                    if (!fl.Clump && !fl.IsTrail && !fl.IsSplash && !fl.IsSpark && !fl.IsCascade && fl.Kind == sc)
                    {
                        Recycle(i);
                        excess--;
                    }
                }
            }
            bool scatterSc = sc is SceneKind.Stars or SceneKind.Aurora or SceneKind.Fireflies or SceneKind.Sun;
            int need = Math.Max(0, targetSc - countsByKind[(int)sc]);
            if (sceneChanged)
            {
                for (int k = 0; k < need; k++)
                    SpawnFlake(sc == SceneKind.Fireworks ? null : Rnd.F(-20f, MathF.Max(40f, H * 0.92f)), sc);
            }
            else
            {
                int maxPerFrame = sc == SceneKind.Fireworks ? (tier == 2 ? 5 : (tier == 1 ? 3 : 2)) : Math.Max(22, targetSc / 7);
                int deficit = Math.Min(maxPerFrame, need);
                for (int k = 0; k < deficit; k++) SpawnFlake(scatterSc ? Rnd.F(10, H - 30) : null, sc);
            }
        }
    }

    // MARK: Fairy lights

    /// Hang a string of lights on every window, following it when it moves
    void UpdateLights()
    {
        if (!EffectiveLightsOn) { Lights.Clear(); return; }
        var alive = new HashSet<long>();
        for (int i = 0; i < Order.Count; i++)
        {
            var w = Order[i];
            alive.Add(w.Id);
            if (!Lights.TryGetValue(w.Id, out var s))
            {
                s = new LightString { HungAt = t };
                Lights[w.Id] = s;
            }
            s.UpdateSwing(t);
            int front = i;
            s.Place(w, (x, y) =>
            {
                if (y < 0) return true;
                for (int j = 0; j < front; j++) if (Order[j].Contains(x, y)) return true;
                return false;
            });
        }
        var dead = new List<long>();
        foreach (var id in Lights.Keys) if (!alive.Contains(id)) dead.Add(id);
        foreach (var id in dead) Lights.Remove(id);
    }

    // MARK: Grabbing & snowmen

    /// The overlay normally lets every click through. Only while the mouse is over a snowball (or dragging one)
    /// does it catch clicks, so you can grab the ball without clicking the window underneath.
    public bool WantsMouse(float mx, float my)
    {
        if (SlingDragging || dragBall != null || draggingToyBall || dragBuddy != null || CraneDragging) return true;
        if (IsPointInWindow(mx, my)) return false;
        return (EffectiveSlingshotOn && HitSlingshot(mx, my))
            || (EffectiveFestivePropsOn && (GiftAt(mx, my) != null || HitHangingBells(mx, my) || HitChristmasTree(mx, my)))
            || (EffectiveToyBallOn && HitToyBall(mx, my))
            || (EffectiveBuddiesOn && BuddyAt(mx, my) != null)
            || (EffectiveCraneOn && HitCrane(mx, my))
            || BallAt(mx, my) != null;
    }

    bool HitToyBall(float mx, float my)
    {
        if (!ToyBallOn || Ground == null) return false;
        float dx = mx - Ball.X, dy = my - Ball.Y;
        return dx * dx + dy * dy <= (Ball.R + 5f) * (Ball.R + 5f);
    }

    bool HitBuddy(Companion b, float mx, float my)
    {
        if (b.State == CraneState.Falling && b.IsFlying == false) return MathF.Abs(mx - b.X) <= 20 && my >= b.Y - 34 && my <= b.Y + 6;
        if (b.IsFlying) return MathF.Abs(mx - b.X) <= 18 && MathF.Abs(my - b.Y) <= 16 && !IsPointInWindow(mx, my);
        if (mx < b.X - 18 || mx > b.X + 18 || my < b.Y - 34 || my > b.Y + 6) return false;
        if (b.SurfaceOrderIndex > 0 && IsPointOccluded(mx, my, b.SurfaceOrderIndex)) return false;
        return true;
    }

    Companion BuddyAt(float mx, float my)
    {
        if (!BuddiesOn) return null;
        for (int i = Buddies.Count - 1; i >= 0; i--)
            if (HitBuddy(Buddies[i], mx, my)) return Buddies[i];
        return null;
    }

    bool HitCrane(float mx, float my)
    {
        if (!EffectiveCraneOn || (Crane.SurfaceId == -1 && Crane.State == CraneState.Patrol)) return false;
        if (mx < Crane.X - 28 || mx > Crane.X + 28 || my < Crane.Y - 32 || my > Crane.Y + 4) return false;
        if (Crane.SurfaceOrderIndex > 0 && IsPointOccluded(mx, my, Crane.SurfaceOrderIndex)) return false;
        return true;
    }

    public void SetCraneEnabled(bool on)
    {
        if (CraneOn == on) return;
        CraneOn = on;
        CraneDragging = false;
        if (on) { Crane.SurfaceId = -1; Crane.State = CraneState.Patrol; }
    }

    /// The visible, resting snowball under a point (top of a stack first)
    Snowball BallAt(float mx, float my)
    {
        Snowball best = null;
        foreach (var b in Balls)
        {
            if (b.Falling || b.Hidden) continue;
            float dx = mx - b.X, dy = my - b.Y;
            if (dx * dx + dy * dy <= (b.R + 2) * (b.R + 2) && (best == null || b.Y < best.Y)) best = b;
        }
        return best;
    }

    Snowball Above(Snowball b) { foreach (var x in Balls) if (x.Below == b) return x; return null; }

    static Snowball BaseOf(Snowball b) { while (b.Below != null) b = b.Below; return b; }

    /// Balls in a stack from the bottom up
    List<Snowball> Stack(Snowball bottom)
    {
        var list = new List<Snowball> { bottom };
        for (var a = Above(bottom); a != null && list.Count < 10; a = Above(a)) list.Add(a);
        return list;
    }

    public bool MouseDown(float mx, float my)
    {
        if (EffectiveSlingshotOn && HitSlingshot(mx, my))
        {
            SlingDragging = true;
            StepSlingshotDrag(0.016f, mx, my);
            return true;
        }
        if (EffectiveFestivePropsOn)
        {
            var g = GiftAt(mx, my);
            if (g != null) { BurstParachuteGift(g); return true; }
            if (HitHangingBells(mx, my))
            {
                BellVel += (mx < W * 0.5f ? 1f : -1f) * 6.5f;
                SpawnBellSparkles(8);
                return true;
            }
            if (HitChristmasTree(mx, my))
            {
                TreeWobble = 1.0f;
                SpawnTreeSparkles(10);
                return true;
            }
        }
        if (HitToyBall(mx, my))
        {
            draggingToyBall = Ball.Dragging = true;
            return true;
        }
        var bud = BuddyAt(mx, my);
        if (bud != null)
        {
            dragBuddy = bud;
            bud.State = CraneState.Dragging;
            bud.SurfaceId = -1;
            bud.SurfaceOrderIndex = -1;
            bud.SlideTimer = 0f;
            buddyDragOx = bud.X - mx; buddyDragOy = bud.Y - my;
            buddyDragVx = buddyDragVy = 0;
            if (BuddyEmotesOn && bud.EmoteCooldown <= 0f)
            {
                SpawnEmote(bud.X, bud.Y - (bud.IsFlying ? 14f : 28f), 0, 1.0f, 0.38f, 0.56f);
                bud.EmoteCooldown = 1.2f;
            }
            return true;
        }
        if (HitCrane(mx, my))
        {
            CraneDragging = true;
            Crane.State = CraneState.Dragging;
            Crane.SurfaceId = -1;
            Crane.SurfaceOrderIndex = -1;
            craneDragOx = Crane.X - mx; craneDragOy = Crane.Y - my;
            craneDragVx = craneDragVy = 0;
            return true;
        }
        var b = BallAt(mx, my);
        if (b == null) return false;
        // Anything stacked on top of the grabbed ball tumbles off
        for (var a = Above(b); a != null;)
        {
            var next = Above(a);
            a.Drop(Rnd.F(-50, 50), -Rnd.F(40, 100));
            a = next;
        }
        foreach (var x in Stack(BaseOf(b))) x.Decor = 0;
        b.Pile = null;
        b.Below = null;
        b.Dragging = true;
        dragBall = b;
        activeBall = null;
        dragOx = b.X - mx; dragOy = b.Y - my;
        dragTx = mx; dragTy = my;
        dragVx = dragVy = 0;
        return true;
    }

    public void MouseUp()
    {
        if (SlingDragging)
        {
            SlingDragging = false;
            LaunchSlingshot();
            return;
        }
        if (draggingToyBall)
        {
            draggingToyBall = Ball.Dragging = false;
            Ball.Vx = Math.Clamp(Ball.Vx * 0.65f, -520f, 520f);
            Ball.Vy = Math.Clamp(Ball.Vy * 0.65f, -420f, 320f);
            return;
        }
        if (dragBuddy != null)
        {
            DropBuddy();
            return;
        }
        if (CraneDragging)
        {
            DropCrane();
            return;
        }
        var b = dragBall;
        if (b == null) return;
        dragBall = null;
        b.Dragging = false;
        var target = StackTarget(b);
        if (target != null)
        {
            b.Below = target;
            b.Vx = b.Vy = 0;
            b.KeepDecorWhileFalling = false;
            b.WobbleAmp = 3.2f;
            b.WobblePhase = 0f;
            b.PopScale = 1.14f;
            target.PopScale = 0.90f;
            var st = Stack(BaseOf(b));
            if (st.Count == 3)
            {
                st[1].Decor = 2; st[2].Decor = 1;   // three stacked balls become a snowman
                st[1].PopScale = 1.08f; st[2].PopScale = 1.14f;
                st[1].WobbleAmp = 2.6f; st[2].WobbleAmp = 4.0f;
            }
        }
        else
        {
            // Let go: it falls (with a bit of the throw) and lands on whatever is below
            b.Drop(Math.Clamp(dragVx * 0.5f, -600, 600), Math.Clamp(dragVy * 0.5f, -400, 400));
        }
    }

    void StepDrag(Snowball b, float dt, float mx, float my)
    {
        dragTx = mx; dragTy = my;
        float tx = dragTx + dragOx, ty = dragTy + dragOy;
        if (dt > 0)
        {
            dragVx = dragVx * 0.7f + (tx - b.X) / dt * 0.3f;
            dragVy = dragVy * 0.7f + (ty - b.Y) / dt * 0.3f;
        }
        b.Rot += (tx - b.X) / b.R;
        b.X = tx; b.Y = ty;
        lastMx = mx;
    }

    /// A ball dropped just above another ball (that isn't already a full snowman) gets stacked on it
    Snowball StackTarget(Snowball b)
    {
        Snowball best = null;
        float bestDist = float.MaxValue;
        foreach (var c in Balls)
        {
            if (c == b || c.Falling || c.Dragging || c.Hidden) continue;
            if (Above(c) != null || Stack(BaseOf(c)).Count >= 3) continue;
            float dx = MathF.Abs(b.X - c.X), dy = c.Y - b.Y;      // dy > 0: b is above c
            if (dx < c.R * 0.9f + b.R * 0.3f && dy > 0 && dy < c.R + b.R + 30 && dx < bestDist) { best = c; bestDist = dx; }
        }
        return best;
    }

    // MARK: Rolling snowballs

    /// Is the mouse inside the snow band of this pile (a bit below the edge up to a bit above the snow)?
    static bool MouseOver(Pile p, float mx, float my)
    {
        int c = p.Col(mx);
        if (c < 0 || p.Occ[c]) return false;
        return my <= p.TopY + 8 && my >= p.TopY - MathF.Max(p.H[c], 2f) - 18;
    }

    /// Which snow surface is the mouse hovering over? Taskbar first, then windows front to back, then the ground.
    Pile SurfaceUnderMouse(float mx, float my)
    {
        // Hovering over a snowball counts as hovering over the snow it sits on, so pushing a big ball stays smooth
        foreach (var b in Balls)
        {
            if (b.Falling || b.Dragging || b.Hidden || b.Below != null || b.Pile == null) continue;
            var p = b.Pile;
            if (MathF.Abs(mx - b.X) < b.R + 18 && my <= p.TopY + 10 && my >= p.TopY - 2 * b.R - 14) return p;
        }
        var mg = GroundFor(mx, my);
        if (mg != null && mg.IsTaskbar)
        {
            if (MouseOver(mg, mx, my)) return mg;
            if (my >= mg.TopY) return null;              // over the taskbar itself
        }
        foreach (var w in Order)
        {
            if (Piles.TryGetValue(w.Id, out var p) && MouseOver(p, mx, my)) return p;
            if (w.Contains(mx, my)) return null;             // over a window's content
        }
        if (mg != null && !mg.IsTaskbar && MouseOver(mg, mx, my)) return mg;
        return null;
    }

    void UpdateRolling(float mx, float my)
    {
        float dx = float.IsNaN(lastMx) ? 0 : mx - lastMx;
        lastMx = mx;
        var p = SurfaceUnderMouse(mx, my);
        if (p == null) { activeBall = null; return; }
        if (MathF.Abs(dx) <= 0.05f) return;

        // Keep rolling the current ball, pick up a resting one under the mouse, or start a new one
        Snowball b = null;
        if (activeBall != null && activeBall.Pile == p && Above(activeBall) == null &&
            MathF.Abs(activeBall.X - (mx - dx)) < activeBall.R + 60)
        {
            b = activeBall;
        }
        else
        {
            Snowball resting = null;
            foreach (var x in Balls) if (!x.Falling && x.Pile == p && MathF.Abs(x.X - mx) < x.R + 12) { resting = x; break; }
            if (resting != null)
            {
                if (Above(resting) != null) { activeBall = null; return; }   // don't roll the bottom of a snowman
                b = resting;
            }
            else
            {
                int c = p.Col(mx);
                float maxH = 0;
                if (c >= 0)
                {
                    int c0 = Math.Max(0, c - 2), c1 = Math.Min(p.Count - 1, c + 2);
                    for (int k = c0; k <= c1; k++) if (!p.Occ[k] && p.H[k] > maxH) maxH = p.H[k];
                }
                if (c < 0 || maxH <= 0.7f) { activeBall = null; return; }
                b = new Snowball { X = mx, Pile = p };
                b.Y = p.TopY - b.R + 1.5f;
                Balls.Add(b);
                TrimBalls(b);
            }
        }
        activeBall = b;

        // Move the ball with the mouse; on window tops, rolling past either edge tips it off so it falls down
        float lo = p.MinX + b.R, hi = p.MinX + p.Width - b.R;
        float newX = lo < hi ? Math.Clamp(mx, lo, hi) : b.X;
        float moved = newX - b.X;
        float oldX = b.X;
        if (MathF.Abs(moved) > 0.01f)
        {
            Roll(b, p, newX);
            Push(b, oldX, moved > 0 ? 1 : -1, p);
        }
        if (p != Ground && (lo >= hi || (b.X <= lo + 2f && mx < lo - 3f) || (b.X >= hi - 2f && mx > hi + 3f) || mx < p.MinX - 1f || mx > p.MinX + p.Width + 1f))
        {
            int dir = mx < (p.MinX + p.Width * 0.5f) ? -1 : 1;
            Push(b, b.X, dir, p);
            b.X = dir < 0 ? p.MinX - b.R * 0.35f : p.MinX + p.Width + b.R * 0.35f;
            b.Drop(dir * 120f, -35f);
            activeBall = null;
        }
    }

    /// Roll a ball to newX: it picks up snow from the columns it passes over and grows
    void Roll(Snowball b, Pile p, float newX)
    {
        float moved = newX - b.X;
        if (MathF.Abs(moved) <= 0.01f) return;
        if (b.R < Cfg.BallMaxRadius)
        {
            float collected = 0;
            float from = MathF.Min(b.X, newX) - b.R * 0.8f;
            float to = MathF.Max(b.X, newX) + b.R * 0.8f;
            float frac = MathF.Min(0.6f, 0.6f * MathF.Abs(moved) / (1.6f * b.R));
            int c0 = p.Col(MathF.Max(from, p.MinX)), c1 = p.Col(MathF.Min(to, p.MinX + p.Width - 0.1f));
            if (c0 >= 0 && c1 >= 0)
            {
                for (int c = c0; c <= c1; c++)
                {
                    if (p.Occ[c]) continue;
                    float take = p.H[c] * frac;
                    p.H[c] -= take;
                    collected += take;
                }
                p.Dirty = true;
            }
            // Ball area grows by the snow area it picked up (smoothly builds big snowmen)
            float area = MathF.PI * b.R * b.R + collected * Cfg.ColW * 1.45f;
            b.R = MathF.Min(Cfg.BallMaxRadius, MathF.Sqrt(area / MathF.PI));
        }
        b.X = newX;
        b.Rot += moved / b.R;
    }

    /// The moving ball pushes any ball it touches in front of it; that ball can push the next one, and so on.
    /// A ball pushed past the end of a surface falls off.
    void Push(Snowball b, float oldX, float dir, Pile p)
    {
        var ahead = new List<Snowball>();
        foreach (var o in Balls)
            if (o != b && !o.Falling && !o.Dragging && o.Pile == p && (o.X - oldX) * dir > 0) ahead.Add(o);
        ahead.Sort((a, c) => MathF.Abs(a.X - oldX).CompareTo(MathF.Abs(c.X - oldX)));
        var pusher = b;
        foreach (var o in ahead)
        {
            float need = pusher.X + dir * (pusher.R + o.R);   // where o must be to just touch the pusher
            if ((need - o.X) * dir <= 0) break;              // not touching: the chain stops here
            float lo = p.MinX + o.R, hi = p.MinX + p.Width - o.R;
            if (need < lo || need > hi)
            {
                o.X = need;
                o.Drop(dir * 140, -40);                      // pushed off the edge
            }
            else Roll(o, p, need);
            pusher = o;
        }
    }

    void TrimBalls(Snowball keep)
    {
        while (Balls.Count > Cfg.MaxBalls)
        {
            int i = Balls.FindIndex(x => !x.Falling && !x.Dragging && x.Decor == 0 && x != keep && x != activeBall);
            if (i < 0) break;
            Balls.RemoveAt(i);
        }
    }

    void StepBalls(float dt)
    {
        float wobbleDecay = MathF.Exp(-5.2f * dt);
        float popBlend = 1f - MathF.Exp(-14f * dt);
        for (int i = Balls.Count - 1; i >= 0; i--)
        {
            var b = Balls[i];
            b.WobblePhase += dt * 15f;
            b.WobbleAmp *= wobbleDecay;
            if (b.WobbleAmp < 0.03f) b.WobbleAmp = 0f;
            b.PopScale += (1f - b.PopScale) * popBlend;
            bool gone = false;
            if (b.Falling)
            {
                if (!b.KeepDecorWhileFalling) b.Decor = 0;
                b.Hidden = false;
                float prevBottom = b.Y + b.R;
                b.Vy += Cfg.Gravity * dt;
                if (StrongWindActive) b.Vx = Math.Clamp(b.Vx + CurrentWind * 0.36f * dt, -280f, 280f);
                b.X += b.Vx * dt;
                b.Y += b.Vy * dt;
                b.Rot += b.Vx * dt / MathF.Max(6f, b.R);
                var p = b.Vy > 0 ? LandingSurface(b.X, prevBottom, b.Y + b.R) : null;
                if (p != null) { Splat(b, p); gone = true; }   // falling snowballs burst into a heap of snow
                else if (b.Y > H + b.R * 2 || b.X < -100 || b.X > W + 100) gone = true;
            }
            else if (b.Dragging)
            {
                // position is set by StepDrag
            }
            else if (b.Below != null)
            {
                var u = b.Below;
                if (u.Falling || u.Dragging || !Balls.Contains(u))
                    b.Drop(u.Vx + Rnd.F(-40, 40), MathF.Min(u.Vy, 0) - Rnd.F(30, 80));
                else
                {
                    float sway = MathF.Sin(b.WobblePhase) * b.WobbleAmp + MathF.Sin(t * 1.9f + u.X * 0.02f) * 0.5f;
                    b.X = u.X + sway;
                    b.Y = u.Y - u.R * 0.86f - b.R * 0.80f;   // sits snugly on the ball below
                    b.Hidden = u.Hidden;
                }
            }
            else if (b.Pile != null)
            {
                if (StrongWindActive && b.Below == null && b.R < 22f && Above(b) == null && MathF.Abs(CurrentWind) > 95f)
                {
                    float lo = b.Pile.MinX + b.R, hi = b.Pile.MinX + b.Pile.Width - b.R;
                    if (lo < hi)
                    {
                        float pushDx = CurrentWind * (0.042f * (22f / MathF.Max(8f, b.R))) * dt;
                        float oldX = b.X, nx = Math.Clamp(oldX + pushDx, lo, hi);
                        if (MathF.Abs(nx - oldX) > 0.01f)
                        {
                            Roll(b, b.Pile, nx);
                            Push(b, oldX, pushDx >= 0 ? 1 : -1, b.Pile);
                        }
                    }
                }
                int c = b.Pile.Col(b.X);
                b.Hidden = c < 0 || b.Pile.Occ[c];   // hidden behind a window in front
                float hAt = (FullScreenSnowOn && b.Pile.Uncapped && c >= 0) ? b.Pile.H[c] : 0f;
                b.Y = b.Pile.TopY - hAt - b.R + 1.5f;      // sits slightly sunk into the snow
            }
            else b.Drop(0, 0);                       // lost its support

            if (gone)
            {
                if (b == activeBall) activeBall = null;
                Balls.RemoveAt(i);
            }
        }
    }

    /// First surface a falling ball hits between two heights (y down): window tops front to back,
    /// then the taskbar / bottom of the screen, which catches everything.
    Pile LandingSurface(float x, float top, float bottom)
    {
        foreach (var w in Order)
        {
            if (!Piles.TryGetValue(w.Id, out var p) || p.HangDown) continue;
            int c = p.Col(x);
            if (c < 0 || p.Occ[c]) continue;
            float s = p.Surface(c);
            if (top <= s && bottom > s) return p;
        }
        var ag = GroundFor(x, bottom);
        int g = ag != null ? ag.Col(x) : -1;
        if (ag != null && g >= 0 && bottom > ag.Surface(g)) return ag;
        return null;
    }

    /// A falling ball bursts where it lands: its snow becomes a mound on that surface, plus a puff of powder
    void Splat(Snowball b, Pile p)
    {
        int c0 = p.Col(b.X);
        if (c0 >= 0)
        {
            if (p.W[c0] > 0.25f)
            {
                p.WaveImpulse(c0, Math.Clamp(b.R * 0.048f, 0.35f, 1.35f));
                SpawnSplash(b.X, p.TopY - p.W[c0], 0.92f, 0.96f, 0.99f, 4, 15f, addRipple: true, waterSplash: true);
            }
            float snow = MathF.PI * b.R * b.R * 0.7f / Cfg.ColW;   // ball area -> total column height
            int half = Math.Max(2, (int)(b.R * 1.4f / Cfg.ColW));
            float sum = 0;
            for (int o = -half; o <= half; o++) sum += 1 - MathF.Abs(o) / (half + 1f);
            for (int o = -half; o <= half; o++)
            {
                int i = c0 + o;
                if (i < 0 || i >= p.Count || p.Occ[i]) continue;
                float w = (1 - MathF.Abs(o) / (half + 1f)) / sum;
                p.H[i] = MathF.Min(p.Caps[i], p.H[i] + snow * w);
            }
            p.Dirty = true;
        }
        int n = Math.Min(14, (int)(b.R * 0.6f) + 2);
        for (int k = 0; k < n; k++)
            SpawnClump(b.X + Rnd.F(-b.R, b.R), b.Y + b.R * 0.5f - Rnd.F(0, b.R * 0.5f),
                       b.Vx * 0.2f + Rnd.F(-90, 90), -Rnd.F(60, 180), BurstId);
    }

    // MARK: Snow-clearing crane

    static float SmoothStep(float u) { u = Math.Clamp(u, 0, 1); return u * u * (3 - 2 * u); }
    static float Lerp(float a, float b, float u) => a + (b - a) * u;

    public bool IsPointInWindow(float x, float y, float pad = 0f)
    {
        for (int i = 0; i < Order.Count; i++)
        {
            var r = Order[i];
            if (x >= r.L + pad && x < r.R - pad && y >= r.T + pad && y < r.B - pad) return true;
        }
        return false;
    }

    bool IsPointOccluded(float x, float y, int orderIndex)
    {
        if (x < 0 || x > W || y < 0) return true;
        int limit = orderIndex < 0 ? Order.Count : orderIndex;
        for (int j = 0; j < limit; j++) if (Order[j].Contains(x, y)) return true;
        return false;
    }

    void GetGroundBounds(float pad, out float minX, out float maxX)
    {
        if (Grounds.Count == 0) { minX = pad; maxX = MathF.Max(pad, W - pad); return; }
        float gMin = float.MaxValue, gMax = float.MinValue;
        for (int i = 0; i < Grounds.Count; i++)
        {
            gMin = MathF.Min(gMin, Grounds[i].MinX);
            gMax = MathF.Max(gMax, Grounds[i].MinX + Grounds[i].Width);
        }
        minX = gMin + pad;
        maxX = gMax - pad;
        if (minX > maxX) minX = maxX = (gMin + gMax) * 0.5f;
    }

    bool TryGetSurface(long id, out Pile pile, out int orderIndex, float x = float.NaN)
    {
        if (id == GroundId)
        {
            pile = float.IsNaN(x) ? Ground : GroundForX(x);
            orderIndex = -1;
            return pile != null;
        }
        for (int i = 0; i < Order.Count; i++)
        {
            if (Order[i].Id == id && Piles.TryGetValue(id, out pile))
            {
                orderIndex = i;
                return true;
            }
        }
        pile = null;
        orderIndex = -1;
        return false;
    }

    bool FindSnowiestColumn(Pile p, float fromX, float minHeight, out float colX)
    {
        int bestC = -1;
        float bestScore = float.MinValue;
        for (int c = 0; c < p.Count; c++)
        {
            if (p.Occ[c] || p.H[c] < minHeight) continue;
            float cx = p.ColX(c);
            float dist = MathF.Abs(cx - fromX);
            float score = p.H[c] * 25f - dist;   // prefer nearby substantial snow
            if (score > bestScore) { bestScore = score; bestC = c; }
        }
        if (bestC >= 0) { colX = p.ColX(bestC); return true; }
        colX = 0;
        return false;
    }

    bool PickCraneTarget(out long targetId, out float targetX, out float targetY, bool requireSnow)
    {
        // Prefer frontmost visible windows with snow, then taskbar/ground
        for (int i = 0; i < Order.Count; i++)
        {
            var w = Order[i];
            if (w.Width < 110 || !Piles.TryGetValue(w.Id, out var p)) continue;
            if (FindSnowiestColumn(p, Crane.X, requireSnow ? 1.8f : Cfg.CraneMinSnow, out float sx))
            {
                float clampedX = Math.Clamp(sx, p.MinX + 22, p.MinX + p.Width - 22);
                if (!IsPointOccluded(clampedX, p.TopY - 12, i))
                {
                    targetId = w.Id; targetX = clampedX; targetY = p.TopY;
                    return true;
                }
            }
        }
        for (int gi = 0; gi < Grounds.Count; gi++)
        {
            var g = Grounds[gi];
            if (FindSnowiestColumn(g, Crane.X, requireSnow ? 1.8f : Cfg.CraneMinSnow, out float gx))
            {
                float clampedX = Math.Clamp(gx, g.MinX + 24, MathF.Max(g.MinX + 24, g.MinX + g.Width - 24));
                targetId = GroundId; targetX = clampedX; targetY = g.TopY;
                return true;
            }
        }
        if (!requireSnow)
        {
            for (int i = 0; i < Order.Count; i++)
            {
                var w = Order[i];
                if (w.Width < 110) continue;
                float cx = Math.Clamp(w.L + w.Width * 0.5f, w.L + 22, w.R - 22);
                if (!IsPointOccluded(cx, w.T - 12, i))
                {
                    targetId = w.Id; targetX = cx; targetY = w.T;
                    return true;
                }
            }
            var dg = GroundForX(Crane.X);
            if (dg != null)
            {
                targetId = GroundId; targetX = Math.Clamp(dg.MinX + dg.Width * 0.5f, dg.MinX + 24, MathF.Max(dg.MinX + 24, dg.MinX + dg.Width - 24)); targetY = dg.TopY;
                return true;
            }
        }
        targetId = -1; targetX = 0; targetY = 0;
        return false;
    }

    bool HasSnowAhead(Pile p, float x, int dir, float minHeight)
    {
        for (int c = 0; c < p.Count; c++)
        {
            if (p.Occ[c] || p.H[c] < minHeight) continue;
            float cx = p.ColX(c);
            if ((cx - x) * dir > 4f) return true;
        }
        return false;
    }

    void StepCraneDrag(float dt, float mx, float my)
    {
        float tx = Math.Clamp(mx + craneDragOx, 22, W - 22);
        float ty = Math.Clamp(my + craneDragOy, 28, H - 4);
        if (dt > 0)
        {
            craneDragVx = craneDragVx * 0.7f + (tx - Crane.X) / dt * 0.3f;
            craneDragVy = craneDragVy * 0.7f + (ty - Crane.Y) / dt * 0.3f;
        }
        if (MathF.Abs(tx - Crane.X) > 1.5f) Crane.Dir = tx > Crane.X ? 1 : -1;
        Crane.X = tx;
        Crane.Y = ty;
        Crane.BladeDrop = Lerp(Crane.BladeDrop, 0f, MathF.Min(1, dt * 10));
        if (Crane.BladeSnow > 0.2f && Rnd.F(0, 1) < 0.25f)
        {
            Crane.BladeSnow = MathF.Max(0, Crane.BladeSnow - 0.6f);
            SpawnClump(Crane.X + Crane.Dir * 22f, Crane.Y - 4f, Rnd.F(-30, 30), Rnd.F(10, 40), BurstId);
        }
    }

    void DropCrane()
    {
        CraneDragging = false;
        // Snap onto a window top if dropped directly on its titlebar area
        for (int i = 0; i < Order.Count; i++)
        {
            var w = Order[i];
            if (w.Width < 90 || Crane.X < w.L + 12 || Crane.X > w.R - 12) continue;
            if (Crane.Y >= w.T - 12 && Crane.Y <= w.T + 26 && !IsPointOccluded(Crane.X, w.T - 10, i))
            {
                Crane.X = Math.Clamp(Crane.X, w.L + 20, w.R - 20);
                Crane.Y = w.T;
                Crane.Vx = Crane.Vy = 0;
                Crane.SurfaceId = w.Id;
                Crane.SurfaceOrderIndex = i;
                Crane.State = CraneState.Patrol;
                Crane.BladeDrop = 1f;
                return;
            }
        }
        var dropG = GroundFor(Crane.X, Crane.Y);
        if (dropG != null && Crane.Y >= dropG.TopY - 12)
        {
            Crane.Y = dropG.TopY;
            Crane.Vx = Crane.Vy = 0;
            Crane.SurfaceId = GroundId;
            Crane.SurfaceOrderIndex = -1;
            Crane.State = CraneState.Patrol;
            Crane.BladeDrop = 1f;
            return;
        }
        Crane.State = CraneState.Falling;
        Crane.SurfaceId = -1;
        Crane.SurfaceOrderIndex = -1;
        Crane.Vx = Math.Clamp(craneDragVx * 0.35f, -320, 320);
        Crane.Vy = Math.Clamp(craneDragVy * 0.35f, -180, 220);
    }

    void SpillBladeSnow(Pile p, long surfaceId)
    {
        if (Crane.BladeSnow <= 0.05f) { Crane.BladeSnow = 0; return; }
        int lvl = Math.Clamp(SplashLevel, 0, 3);
        if (lvl == 0) { Crane.BladeSnow = 0; return; }
        float spillX = Crane.Dir > 0 ? p.MinX + p.Width + 6f : p.MinX - 6f;
        float spillY = p.TopY - 4f;
        float ignoreDur = surfaceId == GroundId ? 2.5f : 0.45f;
        float scaleCnt = lvl == 1 ? 0.35f : (lvl == 2 ? 0.65f : 1.0f);
        int maxCnt = lvl == 1 ? 6 : (lvl == 2 ? 12 : 22);
        int cnt = Math.Clamp((int)((2 + Crane.BladeSnow * 0.55f) * scaleCnt), 2, maxCnt);
        for (int k = 0; k < cnt; k++)
            SpawnClump(spillX + Rnd.F(-4, 4), spillY - Rnd.F(0, 10),
                       Crane.Dir * Rnd.F(35, 95), Rnd.F(-10, 35), surfaceId, ignoreDur);
        Crane.BladeSnow = 0;
    }

    void PushSnowWithBlade(Pile p, float oldX, float newX, long surfaceId)
    {
        float oldBlade = oldX + Crane.Dir * 21f, newBlade = newX + Crane.Dir * 21f;
        float lo = MathF.Min(oldBlade, newBlade) - 4f, hi = MathF.Max(oldBlade, newBlade) + 4f;
        // Also keep tracks clear behind the blade
        float tLo = MathF.Min(lo, newX - 16f), tHi = MathF.Max(hi, newX + 16f);
        int c0 = p.Col(MathF.Max(p.MinX, tLo)), c1 = p.Col(MathF.Min(p.MinX + p.Width - 0.1f, tHi));
        if (c0 >= 0 && c1 >= 0)
        {
            bool dirty = false;
            float clumpIgnore = surfaceId == GroundId ? 2.5f : 0.45f;
            var sp = SplashPresets[Math.Clamp(SplashLevel, 0, 3)];
            int maxW = Math.Min(sp.wBursts, 2), maxS = Math.Min(sp.sMax, 2);
            int waterSplashed = 0, leafSpawned = 0, snowSpawned = 0;
            for (int c = c0; c <= c1; c++)
            {
                if (p.Occ[c]) continue;
                if (p.W[c] > 0.06f)
                {
                    if (p.W[c] > 0.08f && waterSplashed < maxW && Rnd.F(0, 1) < sp.wProb)
                    {
                        SpawnWaterSwipe(newBlade + Crane.Dir * 2f, p.TopY - p.W[c], Crane.Dir * 115f, -35f, sp.wDrops, addRipple: waterSplashed == 0, sourceId: surfaceId);
                        waterSplashed++;
                    }
                    p.W[c] = 0f;
                    p.Wv[c] = 0f;
                    if (c > 0) p.Wv[c - 1] = 0f;
                    p.WaterDirty = true;
                }
                if (p.L[c] > 0.1f)
                {
                    p.L[c] = 0;
                    p.LeafDirty = true;
                    if (leafSpawned < sp.lMax)
                    {
                        SpawnSweptLeaf(newBlade + Crane.Dir * 2f, p.TopY - 3f, Crane.Dir * Rnd.F(55, 115), -Rnd.F(25, 65), p.LeafIsPink, surfaceId);
                        leafSpawned++;
                    }
                }
                if (p.A[c] > 0.1f)
                {
                    p.A[c] = 0;
                    p.AmbDirty = true;
                    // Avoid spawning dense bubble clusters ahead of the vehicle blade; dissolve foam cleanly instead
                    if (p.AmbKind != SceneKind.Bubbles && snowSpawned < maxS && p.AmbKind != SceneKind.Off)
                    {
                        SpawnCascadeAmbient(newBlade + Crane.Dir * 2f, p.TopY - 3f, Crane.Dir * Rnd.F(45, 100), -Rnd.F(20, 55), p.AmbKind, surfaceId);
                        snowSpawned++;
                    }
                }
                if (p.H[c] <= 0.05f) continue;
                float taken;
                if (FullScreenSnowOn && surfaceId == GroundId)
                {
                    float colX = p.ColX(c);
                    bool inBladeStep = Crane.Dir > 0 ? (colX >= oldBlade && colX < newBlade) : (colX > newBlade && colX <= oldBlade);
                    if (!inBladeStep) continue; // shave strictly once per blade pass (layer-by-layer)
                    float layerSlice = MathF.Max(14f, H * 0.065f);
                    taken = MathF.Min(p.H[c], layerSlice);
                    p.H[c] -= taken;
                    Crane.BladeSnow += taken * 0.25f;
                    dirty = true;
                    if (snowSpawned < maxS && taken > 0.35f && Rnd.F(0, 1) < sp.sProb && Flakes.Count < ParticleCap)
                    {
                        SpawnClump(newBlade + Crane.Dir * 3f, p.TopY - p.H[c] - 3f, Crane.Dir * Rnd.F(35, 105), Rnd.F(-55, 20), surfaceId, clumpIgnore);
                        snowSpawned++;
                    }
                    continue;
                }
                taken = p.H[c];
                p.H[c] = 0;
                Crane.BladeSnow += taken;
                dirty = true;
                if (snowSpawned < maxS && taken > 0.35f && Rnd.F(0, 1) < sp.sProb && Flakes.Count < ParticleCap)
                {
                    SpawnClump(newBlade + Crane.Dir * 3f, p.TopY - 3f, Crane.Dir * Rnd.F(35, 105), Rnd.F(-45, 35), surfaceId, clumpIgnore);
                    snowSpawned++;
                }
            }
            if (dirty) p.Dirty = true;
            if (dirty && Crane.BladeSnow > 1.5f && snowSpawned == 0 && sp.sMax > 0 && Rnd.F(0, 1) < sp.sProb * 0.7f && Flakes.Count < ParticleCap)
                SpawnClump(newBlade + Crane.Dir * 3f, p.TopY - 4f, Crane.Dir * Rnd.F(30, 85), Rnd.F(-40, 30), surfaceId, clumpIgnore);
        }

        // Also wake & fling any resting leaves/petals along the plow path
        foreach (var f in Flakes)
        {
            if (f.Resting && f.RestSurfaceId == surfaceId && f.X >= tLo && f.X <= tHi)
            {
                f.Resting = false; f.RestSurfaceId = -1;
                f.IgnoreId = surfaceId; f.IgnoreUntil = t + 0.45f;
                f.Vx = Crane.Dir * Rnd.F(55, 115);
                f.Vy = -Rnd.F(25, 65);
                f.Spin = Rnd.F(-3.5f, 3.5f);
            }
        }

        // Push any loose resting snowballs ahead of the blade; snowmen gently wobble and turn the vehicle
        foreach (var b in Balls)
        {
            if (b.Falling || b.Dragging || b.Pile != p || b.Below != null) continue;
            if (MathF.Abs(b.X - newBlade) < b.R + 5f && (b.X - newX) * Crane.Dir > -4f)
            {
                if (Above(b) != null)
                {
                    foreach (var sball in Stack(b)) sball.WobbleAmp = MathF.Max(sball.WobbleAmp, 3.2f);
                    if (!FullScreenSnowOn)
                    {
                        Crane.Dir = -Crane.Dir;
                        Crane.EdgePause = 0.25f;
                    }
                    break;
                }
                float targetX = newBlade + Crane.Dir * (b.R + 5f);
                if (targetX < p.MinX + b.R * 0.4f || targetX > p.MinX + p.Width - b.R * 0.4f)
                    b.Drop(Crane.Dir * 95f, -30f);
                else
                    Roll(b, p, targetX);
            }
        }
    }

    void StepCrane(float dt)
    {
        if (FullScreenSnowOn && HasWeather(SceneKind.Snow))
        {
            if (Crane.SurfaceId != GroundId && Crane.State == CraneState.Patrol)
            {
                Crane.SurfaceId = GroundId;
                Crane.SurfaceOrderIndex = -1;
            }
            float sumH = 0f; int cntH = 0;
            for (int gi = 0; gi < Grounds.Count; gi++)
            {
                var g = Grounds[gi];
                for (int ci = 0; ci < g.Count; ci++) if (!g.Occ[ci]) { sumH += g.H[ci]; cntH++; }
            }
            float avgH = cntH > 0 ? sumH / cntH : 0f;
            float triggerH = MathF.Max(110f, H * 0.28f);
            if (!FullSnowAutoClearing)
            {
                if (avgH >= triggerH)
                {
                    FullSnowAutoClearing = true;
                    CraneWaitingForFullSnow = false;
                    Crane.SurfaceId = GroundId;
                    Crane.SurfaceOrderIndex = -1;
                    Crane.State = CraneState.Patrol;
                    Crane.X = 28f;
                    Crane.Dir = 1;
                    Crane.Y = (GroundForX(Crane.X)?.TopY ?? H) - AvgGroundSnowAt(Crane.X, 18f);
                }
                else
                {
                    CraneWaitingForFullSnow = true;
                    return;
                }
            }
            else if (avgH <= 3.5f)
            {
                FullSnowAutoClearing = false;
                CraneWaitingForFullSnow = true;
                Crane.BladeSnow = 0f;
                return;
            }
            CraneWaitingForFullSnow = false;
        }
        else
        {
            FullSnowAutoClearing = false;
            CraneWaitingForFullSnow = false;
        }

        // Initial spawn: drop gently onto the frontmost visible snowy window (or taskbar)
        if (Crane.SurfaceId == -1 && Crane.State == CraneState.Patrol)
        {
            long tid; float tx, ty;
            if (PickCraneTarget(out tid, out tx, out ty, requireSnow: true) ||
                PickCraneTarget(out tid, out tx, out ty, requireSnow: false))
            {
                Crane.ResetTo(tx, MathF.Max(0, ty - 55), -1, CraneState.Falling);
            }
            return;
        }

        if (Crane.State == CraneState.Falling)
        {
            float prevY = Crane.Y;
            Crane.Vy += Cfg.Gravity * dt;
            Crane.Vx *= MathF.Max(0, 1 - 1.5f * dt);
            Crane.X = Math.Clamp(Crane.X + Crane.Vx * dt, 22, W - 22);
            Crane.Y += Crane.Vy * dt;
            Crane.BladeDrop = Lerp(Crane.BladeDrop, 0.35f, MathF.Min(1, dt * 8));

            if (Crane.Vy > 0)
            {
                for (int i = 0; i < Order.Count; i++)
                {
                    var w = Order[i];
                    if (w.Width < 90 || Crane.X < w.L + 12 || Crane.X > w.R - 12) continue;
                    if (prevY <= w.T && Crane.Y >= w.T && !IsPointOccluded(Crane.X, w.T - 10, i))
                    {
                        Crane.X = Math.Clamp(Crane.X, w.L + 20, w.R - 20);
                        Crane.Y = w.T;
                        Crane.Vx = Crane.Vy = 0;
                        Crane.SurfaceId = w.Id;
                        Crane.SurfaceOrderIndex = i;
                        Crane.State = CraneState.Patrol;
                        Crane.BladeDrop = 1f;
                        return;
                    }
                }
                var fallG = GroundFor(Crane.X, Crane.Y);
                float fallSurf = fallG != null ? (fallG.TopY - (FullScreenSnowOn ? AvgGroundSnowAt(Crane.X, 14f) : 0f)) : H;
                if (fallG != null && Crane.Y >= fallSurf)
                {
                    Crane.Y = fallSurf;
                    Crane.Vx = Crane.Vy = 0;
                    Crane.SurfaceId = GroundId;
                    Crane.SurfaceOrderIndex = -1;
                    Crane.State = CraneState.Patrol;
                    Crane.BladeDrop = 1f;
                    return;
                }
            }
            if (Crane.Y > H - 4)
            {
                Crane.Y = GroundForX(Crane.X)?.TopY ?? H;
                Crane.Vx = Crane.Vy = 0;
                Crane.SurfaceId = GroundId;
                Crane.State = CraneState.Patrol;
            }
            return;
        }

        if (!TryGetSurface(Crane.SurfaceId, out var p, out int orderIdx, Crane.X))
        {
            Crane.SurfaceId = -1;
            Crane.State = CraneState.Falling;
            Crane.Vx = Crane.Vy = 0;
            return;
        }
        Crane.SurfaceOrderIndex = orderIdx;
        float smoothSurf = (FullScreenSnowOn && Crane.SurfaceId == GroundId)
            ? AvgGroundSnowAt(Crane.X, 18f)
            : (p.Col(Crane.X) is int cu && cu >= 0 ? MathF.Min(5.5f, p.H[cu] * 0.28f) : 0f);
        Crane.Y = Lerp(Crane.Y, p.TopY - smoothSurf, MathF.Min(1f, dt * 10f));
        Crane.BladeDrop = Lerp(Crane.BladeDrop, 1f, MathF.Min(1, dt * 10));

        if (Crane.EdgePause > 0) { Crane.EdgePause -= dt; return; }

        float minX, maxX;
        if (Crane.SurfaceId == GroundId) GetGroundBounds(20f, out minX, out maxX);
        else
        {
            minX = p.MinX + 20; maxX = p.MinX + p.Width - 20;
            if (minX > maxX) minX = maxX = p.MinX + p.Width * 0.5f;
        }

        // Keep pushing in Dir if carrying snow or if snow lies ahead; otherwise turn around if snow is behind
        bool snowAhead = HasSnowAhead(p, Crane.X, Crane.Dir, Cfg.CraneMinSnow);
        bool snowBehind = HasSnowAhead(p, Crane.X, -Crane.Dir, Cfg.CraneMinSnow);
        bool anyGroundSnow = false;
        if (Crane.SurfaceId == GroundId && Grounds.Count > 1)
        {
            for (int gi = 0; gi < Grounds.Count; gi++)
            {
                var g = Grounds[gi];
                if (g == p) continue;
                bool isAhead = (g.MinX + g.Width * 0.5f - Crane.X) * Crane.Dir > 0;
                if (FindSnowiestColumn(g, Crane.X, Cfg.CraneMinSnow, out _))
                {
                    anyGroundSnow = true;
                    if (isAhead) snowAhead = true; else snowBehind = true;
                }
            }
        }
        if (Crane.BladeSnow <= 0.1f && !snowAhead && snowBehind)
        {
            Crane.Dir = -Crane.Dir;
        }

        float targetEdge = Crane.Dir > 0 ? maxX : minX;
        bool hasAnySnow = Crane.BladeSnow > 0.1f || anyGroundSnow || FindSnowiestColumn(p, Crane.X, Cfg.CraneMinSnow, out _);
        float speed = (hasAnySnow ? Cfg.CraneSpeed * 1.15f : Cfg.CraneSpeed * 0.6f) * Crane.SpeedMultiplier;

        float oldX = Crane.X;
        float step = speed * dt;
        float dx = targetEdge - Crane.X;
        if (MathF.Abs(dx) > 1.5f)
        {
            float move = MathF.Abs(dx) <= step ? dx : MathF.Sign(dx) * step;
            Crane.X += move;
            Crane.WheelPhase += move / 5.5f;
            PushSnowWithBlade(p, oldX, Crane.X, Crane.SurfaceId);
            // Smooth exhaust smoke puffs behind moving vehicle (just like the snowplow in the reel)
            if (!PowerSaving && Rnd.F(0, 1) < 0.24f && Flakes.Count < ParticleCap)
            {
                var sm = Obtain();
                sm.Clump = false; sm.IsTrail = true; sm.IsSplash = false; sm.IsRocket = false; sm.IsSpark = true;
                sm.Resting = false; sm.RestSurfaceId = -1; sm.InFront = false; sm.Layer = 2; sm.Kind = SceneKind.Snow;
                sm.Size = Rnd.F(2.2f, 4.0f); sm.Alpha = 0.42f;
                sm.R = 0.90f; sm.G = 0.94f; sm.B = 1.0f;
                sm.X = Crane.X - Crane.Dir * 18f + Rnd.F(-2f, 2f);
                sm.Y = Crane.Y - 13f;
                sm.Vx = -Crane.Dir * Rnd.F(12f, 26f);
                sm.Vy = -Rnd.F(18f, 34f);
                sm.Life = Rnd.F(0.42f, 0.72f); sm.MaxLife = sm.Life;
            }
            // Mini jump ramp at center of taskbar (only in normal mode so full-screen snowplow glides cleanly)
            if (!FullScreenSnowOn && RampJumpOn && Crane.SurfaceId == GroundId && p.Width > 320 && MathF.Abs(Crane.X - W * 0.5f) < 8f && Rnd.F(0, 1) < 0.08f)
            {
                Crane.SurfaceId = -1;
                Crane.SurfaceOrderIndex = -1;
                Crane.State = CraneState.Falling;
                Crane.Vx = Crane.Dir * speed * 1.4f;
                Crane.Vy = -165f;
            }
        }
        else
        {
            Crane.X = targetEdge;
            PushSnowWithBlade(p, oldX, Crane.X, Crane.SurfaceId);
            SpillBladeSnow(p, Crane.SurfaceId);
            Crane.Dir = -Crane.Dir;
            Crane.EdgePause = 0.25f;
        }
    }

    // MARK: Weather Companions (10 living buddies reacting automatically to each weather scene)

    static (CompanionKind kind, int variant)[] CastForScene(SceneKind eff) => eff switch
    {
        SceneKind.Storm => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Person, 1), (CompanionKind.Duck, 0), (CompanionKind.Cat, 0),
            (CompanionKind.Person, 2), (CompanionKind.Dog, 0), (CompanionKind.Duck, 1), (CompanionKind.Fox, 0),
            (CompanionKind.Cat, 1), (CompanionKind.Person, 3)
        },
        SceneKind.Rain => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Person, 1), (CompanionKind.Duck, 0), (CompanionKind.Cat, 1),
            (CompanionKind.Duck, 1), (CompanionKind.Person, 2), (CompanionKind.Dog, 0), (CompanionKind.Rabbit, 0),
            (CompanionKind.Cat, 0), (CompanionKind.Person, 3)
        },
        SceneKind.Snow => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Person, 1), (CompanionKind.Penguin, 0), (CompanionKind.SnowBuddy, 0),
            (CompanionKind.Dog, 0), (CompanionKind.Penguin, 1), (CompanionKind.Fox, 0), (CompanionKind.Rabbit, 0),
            (CompanionKind.Cat, 0), (CompanionKind.Person, 2)
        },
        SceneKind.Sun => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Dog, 0), (CompanionKind.Bird, 0), (CompanionKind.Butterfly, 0),
            (CompanionKind.Bird, 1), (CompanionKind.Rabbit, 0), (CompanionKind.Butterfly, 1), (CompanionKind.Cat, 0),
            (CompanionKind.Duck, 0), (CompanionKind.Person, 1)
        },
        SceneKind.Wind => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Fox, 0), (CompanionKind.Bird, 0), (CompanionKind.Bird, 1),
            (CompanionKind.Cat, 0), (CompanionKind.Dog, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Rabbit, 0),
            (CompanionKind.Person, 1), (CompanionKind.Duck, 0)
        },
        SceneKind.Stars => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Bird, 0), (CompanionKind.Cat, 1), (CompanionKind.Fox, 0),
            (CompanionKind.Person, 1), (CompanionKind.Bird, 1), (CompanionKind.Rabbit, 0), (CompanionKind.Cat, 0),
            (CompanionKind.Dog, 0), (CompanionKind.Butterfly, 0)
        },
        SceneKind.Leaves => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Fox, 0), (CompanionKind.Rabbit, 0), (CompanionKind.Bird, 0),
            (CompanionKind.Dog, 0), (CompanionKind.Cat, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Fox, 1),
            (CompanionKind.Bird, 1), (CompanionKind.Person, 1)
        },
        SceneKind.Blossoms => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Rabbit, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Bird, 0),
            (CompanionKind.Butterfly, 1), (CompanionKind.Cat, 0), (CompanionKind.Dog, 0), (CompanionKind.Duck, 0),
            (CompanionKind.Bird, 1), (CompanionKind.Person, 1)
        },
        SceneKind.Bubbles => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Dog, 0), (CompanionKind.Cat, 0), (CompanionKind.Butterfly, 0),
            (CompanionKind.Duck, 0), (CompanionKind.Rabbit, 0), (CompanionKind.Butterfly, 1), (CompanionKind.Bird, 0),
            (CompanionKind.Penguin, 0), (CompanionKind.Person, 1)
        },
        SceneKind.Fireflies => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Fox, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Bird, 0),
            (CompanionKind.Cat, 1), (CompanionKind.Rabbit, 0), (CompanionKind.Person, 1), (CompanionKind.Butterfly, 1),
            (CompanionKind.Dog, 0), (CompanionKind.Fox, 1)
        },
        SceneKind.Fireworks => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Person, 1), (CompanionKind.Dog, 0), (CompanionKind.Cat, 0),
            (CompanionKind.Person, 2), (CompanionKind.Rabbit, 0), (CompanionKind.Fox, 0), (CompanionKind.Person, 3),
            (CompanionKind.Bird, 0), (CompanionKind.Cat, 1)
        },
        SceneKind.Aurora => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Fox, 0), (CompanionKind.Rabbit, 0), (CompanionKind.Penguin, 0),
            (CompanionKind.Bird, 0), (CompanionKind.Person, 1), (CompanionKind.Cat, 1), (CompanionKind.SnowBuddy, 0),
            (CompanionKind.Dog, 0), (CompanionKind.Bird, 1)
        },
        SceneKind.Confetti => new[]
        {
            (CompanionKind.Person, 0), (CompanionKind.Dog, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Person, 1),
            (CompanionKind.Cat, 0), (CompanionKind.Rabbit, 0), (CompanionKind.Bird, 0), (CompanionKind.Person, 2),
            (CompanionKind.Butterfly, 1), (CompanionKind.Fox, 0)
        },
        _ => new[]
        {
            (CompanionKind.Cat, 0), (CompanionKind.Dog, 0), (CompanionKind.Bird, 0), (CompanionKind.Person, 0),
            (CompanionKind.Rabbit, 0), (CompanionKind.Butterfly, 0), (CompanionKind.Fox, 0), (CompanionKind.Duck, 0),
            (CompanionKind.Penguin, 0), (CompanionKind.SnowBuddy, 0)
        },
    };

    public string BuddyAutoSummary => BuddyCount == 0
        ? "Auto: Count is 0 (increase count to show buddies)"
        : MixMode
            ? (MixCount == 0 ? $"Auto ({BuddyCount}): Pick weathers to mix" : $"Auto ({BuddyCount}): Mixed {MixSummary} crew")
            : EffectiveScene switch
        {
            SceneKind.Storm => $"Auto ({BuddyCount}): Umbrella Walkers, Ducks & Cats",
            SceneKind.Rain => $"Auto ({BuddyCount}): Umbrella Walkers, Ducks & Cats",
            SceneKind.Snow => $"Auto ({BuddyCount}): Jacket Walkers, Penguin, Snow Kid & Dog",
            SceneKind.Sun => $"Auto ({BuddyCount}): Shades Walker, Dog, Birds & Butterfly",
            SceneKind.Wind => $"Auto ({BuddyCount}): Scarf Walker, Fox & Birds",
            SceneKind.Stars => $"Auto ({BuddyCount}): Lantern Walker, Night Owls, Cat & Fox",
            SceneKind.Aurora => $"Auto ({BuddyCount}): Lantern Gazer, Snow Fox, Penguin & Owls",
            SceneKind.Fireworks => $"Auto ({BuddyCount}): Skyshot Lighters, Sky-Gazers & Pets",
            SceneKind.Confetti => $"Auto ({BuddyCount}): Party Poppers, Dancers & Butterflies",
            SceneKind.Leaves => $"Auto ({BuddyCount}): Sweater Walker, Fox, Rabbit & Bird",
            SceneKind.Blossoms => $"Auto ({BuddyCount}): Walker, Rabbit, Butterflies & Bird",
            SceneKind.Bubbles => $"Auto ({BuddyCount}): Walker, Dog, Cat & Butterfly",
            SceneKind.Fireflies => $"Auto ({BuddyCount}): Lantern Walker, Fox & Butterfly",
            _ => $"Auto ({BuddyCount}): Calm desktop buddies",
        };

    static Companion CreateCompanion(CompanionKind kind, int variant, float x, float y)
    {
        var c = new Companion
        {
            Kind = kind,
            Variant = variant,
            X = x,
            Y = y,
            Dir = Rnd.F(0, 1) < 0.5f ? 1 : -1,
            Phase = Rnd.F(0, 6.28f),
            PlayRole = (int)Rnd.F(0, 3),
            ActionCooldown = Rnd.F(0.25f, 3.6f),
        };
        switch (kind)
        {
            case CompanionKind.Person:
                c.Speed = Rnd.F(30f, 44f);
                (c.R, c.G, c.B) = (variant % 4) switch
                {
                    0 => (0.90f, 0.24f, 0.26f),
                    1 => (0.18f, 0.56f, 0.94f),
                    2 => (0.62f, 0.28f, 0.88f),
                    _ => (0.14f, 0.72f, 0.48f),
                };
                (c.AccentR, c.AccentG, c.AccentB) = (variant % 4) switch
                {
                    0 => (0.98f, 0.78f, 0.16f),
                    1 => (0.16f, 0.80f, 0.72f),
                    2 => (0.96f, 0.52f, 0.24f),
                    _ => (0.94f, 0.86f, 0.30f),
                };
                break;
            case CompanionKind.Cat:
                c.Speed = Rnd.F(34f, 48f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.95f, 0.62f, 0.22f) : (0.34f, 0.36f, 0.44f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.92f, 0.86f);
                break;
            case CompanionKind.Dog:
                c.Speed = Rnd.F(42f, 58f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.76f, 0.50f, 0.26f) : (0.88f, 0.74f, 0.52f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.92f, 0.22f, 0.24f);
                break;
            case CompanionKind.Bird:
                c.Speed = Rnd.F(68f, 96f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.28f, 0.68f, 0.96f) : (0.94f, 0.44f, 0.26f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.82f, 0.24f);
                break;
            case CompanionKind.Penguin:
                c.Speed = Rnd.F(26f, 36f);
                (c.R, c.G, c.B) = (0.16f, 0.19f, 0.26f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.58f, 0.12f);
                break;
            case CompanionKind.Rabbit:
                c.Speed = Rnd.F(40f, 54f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.94f, 0.93f, 0.96f) : (0.78f, 0.68f, 0.62f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.62f, 0.72f);
                break;
            case CompanionKind.Fox:
                c.Speed = Rnd.F(46f, 62f);
                (c.R, c.G, c.B) = (0.92f, 0.40f, 0.14f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.96f, 0.92f);
                break;
            case CompanionKind.Duck:
                c.Speed = Rnd.F(28f, 40f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.98f, 0.80f, 0.18f) : (0.22f, 0.62f, 0.38f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.96f, 0.48f, 0.12f);
                break;
            case CompanionKind.Butterfly:
                c.Speed = Rnd.F(36f, 54f);
                (c.R, c.G, c.B) = (variant % 2 == 0) ? (0.98f, 0.52f, 0.86f) : (0.38f, 0.86f, 0.98f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.98f, 0.90f, 0.34f);
                break;
            default: // SnowBuddy
                c.Speed = Rnd.F(26f, 36f);
                (c.R, c.G, c.B) = (0.96f, 0.98f, 1.0f);
                (c.AccentR, c.AccentG, c.AccentB) = (0.90f, 0.22f, 0.26f);
                break;
        }
        return c;
    }

    (CompanionKind kind, int variant)[] BuildManualCast(int count)
    {
        if (count <= 0) return Array.Empty<(CompanionKind, int)>();
        var selected = new List<CompanionKind>();
        for (int k = 0; k < 10; k++) if ((ManualMask & (1 << k)) != 0) selected.Add((CompanionKind)k);
        if (selected.Count == 0) selected.Add(CompanionKind.Person);
        var res = new (CompanionKind, int)[count];
        var counts = new Dictionary<CompanionKind, int>();
        for (int i = 0; i < count; i++)
        {
            var kind = selected[i % selected.Count];
            counts.TryGetValue(kind, out int v);
            counts[kind] = v + 1;
            res[i] = (kind, v);
        }
        return res;
    }

    void SyncBuddies()
    {
        var eff = EffectiveScene;
        int count = Math.Clamp(BuddyCount, 0, 10);
        if (eff == lastBuddyScene && MixMode == lastBuddyMix && MixMask == lastBuddyMixMask && BuddiesAuto == lastBuddyAuto && count == lastBuddyCount && ManualMask == lastManualMask) return;
        lastBuddyScene = eff;
        lastBuddyMix = MixMode;
        lastBuddyMixMask = MixMask;
        lastBuddyAuto = BuddiesAuto;
        lastBuddyCount = count;
        lastManualMask = ManualMask;

        (CompanionKind kind, int variant)[] desired;
        if (count == 0) desired = Array.Empty<(CompanionKind, int)>();
        else if (BuddiesAuto)
        {
            if (MixMode && MixCount > 1)
            {
                var lists = new List<(CompanionKind kind, int variant)[]>(MixCount);
                foreach (var sk in MixableScenes)
                    if (HasWeather(sk)) lists.Add(CastForScene(sk));
                var mixed = new List<(CompanionKind kind, int variant)>(count);
                for (int round = 0; mixed.Count < count && round < 10; round++)
                {
                    for (int li = 0; li < lists.Count && mixed.Count < count; li++)
                    {
                        var arr = lists[li];
                        if (round >= arr.Length) continue;
                        var cand = arr[round];
                        if (!mixed.Contains(cand)) mixed.Add(cand);
                    }
                }
                desired = mixed.ToArray();
            }
            else
            {
                var full = CastForScene(eff);
                int take = Math.Min(count, full.Length);
                desired = new (CompanionKind, int)[take];
                Array.Copy(full, desired, take);
            }
        }
        else desired = BuildManualCast(count);

        float groundY = Ground?.TopY ?? H;
        var next = new List<Companion>(desired.Length);
        var used = new bool[Buddies.Count];

        for (int i = 0; i < desired.Length; i++)
        {
            var (dk, dv) = desired[i];
            int match = -1;
            for (int j = 0; j < Buddies.Count; j++)
            {
                if (!used[j] && Buddies[j].Kind == dk && Buddies[j].Variant == dv) { match = j; break; }
            }
            if (match >= 0)
            {
                used[match] = true;
                next.Add(Buddies[match]);
            }
            else
            {
                float sx = W * (0.12f + 0.76f * ((i + 0.5f) / Math.Max(1, desired.Length))) + Rnd.F(-35f, 35f);
                sx = Math.Clamp(sx, 40f, MathF.Max(40f, W - 40f));
                float sy = dk is CompanionKind.Bird or CompanionKind.Butterfly
                    ? Rnd.F(55f, MathF.Max(80f, groundY - 60f))
                    : groundY;
                next.Add(CreateCompanion(dk, dv, sx, sy));
            }
        }
        if (dragBuddy != null && !next.Contains(dragBuddy)) dragBuddy = null;
        Buddies.Clear();
        Buddies.AddRange(next);
    }

    void StepBuddyDrag(float dt, float mx, float my)
    {
        var b = dragBuddy;
        if (b == null) return;
        float tx = Math.Clamp(mx + buddyDragOx, 18f, W - 18f);
        float ty = Math.Clamp(my + buddyDragOy, 24f, H - 4f);
        if (dt > 0)
        {
            buddyDragVx = buddyDragVx * 0.7f + (tx - b.X) / dt * 0.3f;
            buddyDragVy = buddyDragVy * 0.7f + (ty - b.Y) / dt * 0.3f;
        }
        if (MathF.Abs(tx - b.X) > 1.5f) b.Dir = tx > b.X ? 1 : -1;
        b.X = tx;
        b.Y = ty;
        b.Phase += dt * 13f;
    }

    void DropBuddy()
    {
        var b = dragBuddy;
        dragBuddy = null;
        if (b == null) return;
        if (b.IsFlying)
        {
            b.State = CraneState.Patrol;
            b.SurfaceId = -1;
            b.SurfaceOrderIndex = -1;
            b.WaitTimer = 0f;
            return;
        }
        for (int i = 0; i < Order.Count; i++)
        {
            var w = Order[i];
            if (w.Width < 70 || b.X < w.L + 10 || b.X > w.R - 10) continue;
            if (b.Y >= w.T - 14 && b.Y <= w.T + 28 && !IsPointOccluded(b.X, w.T - 10, i))
            {
                b.X = Math.Clamp(b.X, w.L + 16, w.R - 16);
                b.Y = w.T;
                b.Vx = b.Vy = 0;
                b.SurfaceId = w.Id;
                b.SurfaceOrderIndex = i;
                b.State = CraneState.Patrol;
                return;
            }
        }
        var bg = GroundFor(b.X, b.Y);
        if (bg != null && b.Y >= bg.TopY - 12)
        {
            b.Y = bg.TopY;
            b.Vx = b.Vy = 0;
            b.SurfaceId = GroundId;
            b.SurfaceOrderIndex = -1;
            b.State = CraneState.Patrol;
            return;
        }
        b.State = CraneState.Falling;
        b.SurfaceId = -1;
        b.SurfaceOrderIndex = -1;
        b.Vx = Math.Clamp(buddyDragVx * 0.35f, -320f, 320f);
        b.Vy = Math.Clamp(buddyDragVy * 0.35f, -180f, 220f);
    }

    void StepBuddies(float dt)
    {
        if (!EffectiveBuddiesOn) { dragBuddy = null; Buddies.Clear(); lastBuddyScene = (SceneKind)(-1); lastBuddyMixMask = -1; return; }
        SyncBuddies();

        float groundY = Ground?.TopY ?? H;
        float screenMinX = 30f, screenMaxX = MathF.Max(screenMinX, W - 30f);
        Span<int> acts = stackalloc int[7];

        for (int i = 0; i < Buddies.Count; i++)
        {
            var b = Buddies[i];
            if (b.State == CraneState.Dragging) continue;
            if (b.RippleCooldown > 0) b.RippleCooldown -= dt;
            if (b.SlideTimer > 0) b.SlideTimer -= dt;
            if (b.EmoteCooldown > 0) b.EmoteCooldown -= dt;
            if (b.StepCooldown > 0) b.StepCooldown -= dt;
            if (b.DripCooldown > 0) b.DripCooldown -= dt;
            if (b.LookUpTimer > 0) b.LookUpTimer = MathF.Max(0f, b.LookUpTimer - dt);
            if (b.ActionTimer > 0) b.ActionTimer = MathF.Max(0f, b.ActionTimer - dt);
            if (b.ActionCooldown > 0) b.ActionCooldown -= dt;
            if (b.JumpY > 0 || b.JumpVy != 0f)
            {
                b.JumpVy -= Cfg.Gravity * 0.55f * dt;
                b.JumpY += b.JumpVy * dt;
                if (b.JumpY <= 0f) { b.JumpY = 0f; b.JumpVy = 0f; }
            }
            if (!BuddyPlayOn) { b.LookUpTimer = 0f; b.ActionTimer = 0f; b.JumpY = 0f; b.JumpVy = 0f; }

            // Umbrella drips in Rain/Storm
            if (FootprintsOn && b.Kind == CompanionKind.Person && (HasWeather(SceneKind.Rain) || HasWeather(SceneKind.Storm)) && b.DripCooldown <= 0 && Flakes.Count < ParticleCap)
            {
                b.DripCooldown = Rnd.F(0.22f, 0.48f);
                var f = Obtain();
                f.Clump = false; f.IsTrail = false; f.IsSplash = true; f.IsRocket = false; f.IsSpark = false;
                f.Resting = false; f.RestSurfaceId = -1; f.InFront = false; f.Layer = 2; f.Kind = HasWeather(SceneKind.Storm) ? SceneKind.Storm : SceneKind.Rain; f.Spin = 1f;
                f.Size = 1.4f; f.Alpha = 0.65f; f.R = 0.92f; f.G = 0.96f; f.B = 0.99f;
                f.X = b.X + b.Dir * 3.6f + (Rnd.F(0, 1) < 0.5f ? -11f : 11f);
                f.Y = b.Y - 26f;
                f.Vx = b.Dir * 10f; f.Vy = 25f; f.Life = 0.45f;
            }

            // Cozy winter cold breath puffs on chilly Snow / Aurora scenes
            if (b.BreathCooldown > 0) b.BreathCooldown -= dt;
            if (b.Kind == CompanionKind.Person && (HasWeather(SceneKind.Snow) || HasWeather(SceneKind.Aurora)) && b.BreathCooldown <= 0 && Flakes.Count < ParticleCap)
            {
                b.BreathCooldown = Rnd.F(2.2f, 3.8f);
                var br = Obtain();
                br.Clump = false; br.IsTrail = true; br.IsSplash = false; br.IsRocket = false; br.IsSpark = false;
                br.Resting = false; br.RestSurfaceId = -1; br.InFront = true; br.Layer = 2; br.Kind = SceneKind.Snow; br.Spin = 0f;
                br.Size = Rnd.F(1.6f, 2.3f); br.Alpha = 0.40f; br.R = 0.94f; br.G = 0.98f; br.B = 1.0f;
                br.X = b.X + b.Dir * 3.5f; br.Y = b.Y - 21f - b.JumpY;
                br.Vx = b.Dir * 14f + CurrentWind * 0.22f; br.Vy = -Rnd.F(14f, 22f); br.Life = 0.55f; br.MaxLife = 0.55f;
            }

            if (b.IsFlying)
            {
                if (b.WaitTimer > 0)
                {
                    b.WaitTimer -= dt;
                    // Perched birds gently hop/look around before flying again
                    if (b.SurfaceId != -1 && TryGetSurface(b.SurfaceId, out var pp, out int pOrd))
                    {
                        b.Y = pp.TopY;
                        b.SurfaceOrderIndex = pOrd;
                    }
                    else { b.WaitTimer = 0f; b.SurfaceId = -1; }
                    continue;
                }
                b.SurfaceId = -1; b.SurfaceOrderIndex = -1;
                float wind = CurrentWind;
                bool windyForce = StrongWindActive;
                float speedScale = HasWeather(SceneKind.Wind) && HasWeather(SceneKind.Storm) ? 1.55f
                    : (windyForce ? 1.3f : 1.0f);
                b.Phase += dt * (b.Kind == CompanionKind.Butterfly ? (windyForce ? 12.2f : 9.5f) : (windyForce ? 10.2f : 7.8f));
                float gust = windyForce ? wind * (b.Kind == CompanionKind.Butterfly ? 0.34f : 0.22f) : 0f;
                b.X += (b.Dir * b.Speed * speedScale + gust) * dt;
                b.Y += MathF.Sin(b.Phase * 0.35f + i) * (windyForce ? 40f : 30f) * dt;
                float maxFlyY = MathF.Max(70f, groundY - 40f);
                if (b.Y < 45f) b.Y = 45f;
                if (b.Y > maxFlyY) b.Y = maxFlyY;
                if (b.X <= screenMinX) { b.X = screenMinX; b.Dir = 1; }
                else if (b.X >= screenMaxX) { b.X = screenMaxX; b.Dir = -1; }
                if (IsPointInWindow(b.X + b.Dir * 24f, b.Y))
                {
                    if (!IsPointInWindow(b.X - b.Dir * 24f, b.Y)) b.Dir = -b.Dir;
                    else b.Y = MathF.Max(45f, b.Y - 50f * dt);
                }
                // Birds occasionally perch briefly on a window top or taskbar
                if (b.Kind == CompanionKind.Bird && Rnd.F(0, 1) < 0.0025f)
                {
                    for (int wi = 0; wi < Order.Count; wi++)
                    {
                        var w = Order[wi];
                        if (b.X >= w.L + 16 && b.X <= w.R - 16 && MathF.Abs(b.Y - w.T) < 28f && !IsPointOccluded(b.X, w.T - 8, wi))
                        {
                            b.Y = w.T; b.SurfaceId = w.Id; b.SurfaceOrderIndex = wi;
                            b.WaitTimer = Rnd.F(1.2f, 2.8f);
                            break;
                        }
                    }
                }
                continue;
            }

            if (b.State == CraneState.Falling)
            {
                float prevY = b.Y;
                b.Vy += Cfg.Gravity * dt;
                b.Vx *= MathF.Max(0, 1 - 1.5f * dt);
                b.X = Math.Clamp(b.X + b.Vx * dt, 18f, W - 18f);
                b.Y += b.Vy * dt;
                b.Phase += dt * 10f;
                if (b.Vy > 0)
                {
                    for (int wi = 0; wi < Order.Count; wi++)
                    {
                        var w = Order[wi];
                        if (w.Width < 70 || b.X < w.L + 12 || b.X > w.R - 12) continue;
                        if (prevY <= w.T && b.Y >= w.T && !IsPointOccluded(b.X, w.T - 10, wi))
                        {
                            b.X = Math.Clamp(b.X, w.L + 16, w.R - 16);
                            b.Y = w.T; b.Vx = b.Vy = 0;
                            b.SurfaceId = w.Id; b.SurfaceOrderIndex = wi;
                            b.State = CraneState.Patrol;
                            break;
                        }
                    }
                    var bfg = GroundFor(b.X, b.Y);
                    if (b.State == CraneState.Falling && bfg != null && b.Y >= bfg.TopY)
                    {
                        b.Y = bfg.TopY; b.Vx = b.Vy = 0;
                        b.SurfaceId = GroundId; b.SurfaceOrderIndex = -1;
                        b.State = CraneState.Patrol;
                    }
                }
                if (b.Y > H - 4f)
                {
                    b.Y = GroundForX(b.X)?.TopY ?? groundY; b.Vx = b.Vy = 0;
                    b.SurfaceId = GroundId; b.SurfaceOrderIndex = -1;
                    b.State = CraneState.Patrol;
                }
                continue;
            }

            if (!TryGetSurface(b.SurfaceId, out var surf, out int surfIdx, b.X))
            {
                b.SurfaceId = GroundId; surf = GroundForX(b.X); surfIdx = -1;
                if (surf == null) continue;
            }
            b.SurfaceOrderIndex = surfIdx;
            int bCol = surf.Col(b.X);
            float bSnow = (FullScreenSnowOn && surf.Uncapped && bCol >= 0) ? surf.H[bCol] : 0f;
            b.Y = surf.TopY - bSnow;
            float minX, maxX;
            if (b.SurfaceId == GroundId) GetGroundBounds(18f, out minX, out maxX);
            else
            {
                minX = surf.MinX + 18f; maxX = surf.MinX + surf.Width - 18f;
                if (minX > maxX) minX = maxX = surf.MinX + surf.Width * 0.5f;
            }

            // React playfully when mouse passes very close
            float mdx = b.X - MouseX, mdy = (b.Y - 12f) - MouseY;
            bool mouseNear = mdx * mdx + mdy * mdy < 34f * 34f;
            if (mouseNear && b.WaitTimer > 0) b.WaitTimer = 0f;

            if (b.WaitTimer > 0)
            {
                b.WaitTimer -= dt;
                if (b.WaitTimer <= 0 && Rnd.F(0, 1) < 0.45f) b.Dir = -b.Dir;
                continue;
            }

            // Penguin occasional belly slide on snow (even brisker when Storm/Wind join Snow)
            if (b.Kind == CompanionKind.Penguin && HasWeather(SceneKind.Snow) && b.SlideTimer <= 0 && Rnd.F(0, 1) < (StrongWindActive ? 0.007f : 0.004f))
                b.SlideTimer = Rnd.F(1.0f, 1.8f);

            // Real wind/storm air force pushes downwind faster & braces upwind slightly slower
            float windNorm = StrongWindActive ? Math.Clamp(CurrentWind / 170f, -1.2f, 1.4f) : 0f;
            float windDirFactor = windNorm == 0f ? 1.0f
                : (b.Dir * windNorm > 0f ? 1f + MathF.Abs(windNorm) * 0.22f : MathF.Max(0.68f, 1f - MathF.Abs(windNorm) * 0.16f));
            b.Phase += dt * (b.Kind == CompanionKind.Rabbit ? 8.5f : 6.5f) * (windDirFactor > 1.05f ? 1.12f : 1.0f);
            float spd = b.Speed
                * (HasWeather(SceneKind.Storm) && b.Kind == CompanionKind.Cat ? 1.35f : 1.0f)
                * (b.SlideTimer > 0 ? 1.85f : 1.0f)
                * (mouseNear ? 1.35f : 1.0f)
                * windDirFactor;
            b.X += b.Dir * spd * dt;
            if (b.X <= minX) { b.X = minX; b.Dir = 1; b.WaitTimer = Rnd.F(0.4f, 1.4f); b.SlideTimer = 0f; }
            else if (b.X >= maxX) { b.X = maxX; b.Dir = -1; b.WaitTimer = Rnd.F(0.4f, 1.4f); b.SlideTimer = 0f; }
            else if (b.SlideTimer <= 0 && Rnd.F(0, 1) < 0.0045f) b.WaitTimer = Rnd.F(0.6f, 2.0f);

            // Lightning startle or strong wind gust brace jump
            if (HasWeather(SceneKind.Storm) && StormFlash > 0.72f && b.JumpY <= 0f && b.ActionCooldown <= 0.7f && Rnd.F(0, 1) < 0.10f)
            {
                b.JumpVy = Rnd.F(85f, 125f);
                b.ActionTimer = 0.65f;
                b.WaitTimer = 0f;
                if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 26f, 2, 0.85f, 0.94f, 1.0f); b.EmoteCooldown = 2.6f; }
            }
            else if (StrongWindActive && MathF.Abs(CurrentWind) > 155f && b.JumpY <= 0f && b.ActionCooldown <= 0.4f && Rnd.F(0, 1) < 0.004f)
            {
                b.JumpVy = Rnd.F(55f, 85f);
                b.ActionTimer = 0.55f;
            }

            // Dynamic puddle ripples, snow footprints, ToyBall chase, and companion meetups
            int col = surf.Col(b.X);
            if (col >= 0 && !surf.Occ[col])
            {
                if (FootprintsOn && surf.H[col] > 1.2f && b.StepCooldown <= 0 && Footprints.Count < 120)
                {
                    Footprints.Add(new Footprint { X = b.X, Y = surf.TopY - MathF.Min(surf.H[col], 2.5f), Age = 0, MaxAge = 4.5f, Dir = b.Dir });
                    b.StepCooldown = 0.32f;
                }
                if (b.RippleCooldown <= 0 && surf.W[col] > 0.18f && (b.Kind == CompanionKind.Duck || mouseNear || Rnd.F(0, 1) < 0.45f))
                {
                    SpawnSplash(b.X, surf.TopY - surf.W[col], 0.92f, 0.96f, 0.99f, b.Kind == CompanionKind.Duck ? 4 : 2, b.Kind == CompanionKind.Duck ? 15f : 11f, addRipple: true, waterSplash: true);
                    b.RippleCooldown = b.Kind == CompanionKind.Duck ? 0.28f : 0.55f;
                }
            }

            // Dog & Cat chase Toy Ball on taskbar
            if (ToyBallOn && b.SurfaceId == GroundId && (b.Kind == CompanionKind.Dog || b.Kind == CompanionKind.Cat))
            {
                float bdx = Ball.X - b.X;
                if (MathF.Abs(bdx) < 220f && MathF.Abs(bdx) > 14f) b.Dir = bdx > 0 ? 1 : -1;
                else if (MathF.Abs(bdx) <= 14f && MathF.Abs(Ball.Y - (b.Y - Ball.R)) < 16f)
                {
                    Ball.Vx = b.Dir * Rnd.F(120f, 220f);
                    Ball.Vy = -Rnd.F(130f, 210f);
                    if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 22f, 1, 1.0f, 0.85f, 0.30f); b.EmoteCooldown = 2.0f; }
                }
            }

            // Dog & playful winter buddies chase or nudge loose snowballs on the same surface
            if (SnowballsOn && (b.Kind == CompanionKind.Dog || b.Kind == CompanionKind.Person || b.Kind == CompanionKind.SnowBuddy))
            {
                foreach (var sb in Balls)
                {
                    if (sb.Falling || sb.Dragging || sb.Pile != surf) continue;
                    float sdx = sb.X - b.X;
                    if (b.Kind == CompanionKind.Dog && MathF.Abs(sdx) < 120f && MathF.Abs(sdx) > sb.R + 14f)
                    {
                        b.Dir = sdx > 0 ? 1 : -1;
                        break;
                    }
                    if (sb.Below == null && sb.R < 20f && Above(sb) == null && MathF.Abs(sdx) < sb.R + 6f && b.ActionCooldown <= 0.5f)
                    {
                        float lo = surf.MinX + sb.R, hi = surf.MinX + surf.Width - sb.R;
                        if (lo < hi)
                        {
                            float oldBx = sb.X, nx = Math.Clamp(oldBx + b.Dir * 10f, lo, hi);
                            Roll(sb, surf, nx);
                            Push(sb, oldBx, b.Dir, surf);
                            b.ActionTimer = 0.38f;
                        }
                        break;
                    }
                }
            }

            // Jumping/playing buddies pop nearby floating bubbles in Bubbles mode
            if (BuddyPlayOn && HasWeather(SceneKind.Bubbles) && (b.JumpY > 4f || b.ActionTimer > 0.15f))
            {
                for (int fi = Flakes.Count - 1; fi >= 0; fi--)
                {
                    var fl = Flakes[fi];
                    if (fl.Kind != SceneKind.Bubbles || fl.IsTrail || fl.IsSplash) continue;
                    float dx = fl.X - b.X, dy = fl.Y - (b.Y - b.JumpY - 12f);
                    if (dx * dx + dy * dy < 19f * 19f)
                    {
                        SpawnSplash(fl.X, fl.Y, 0.72f, 0.94f, 1.0f, 3, 12f, addRipple: false);
                        Recycle(fi);
                        break;
                    }
                }
            }

            // Pause briefly by Campfire to warm up
            if (CampfireOn && b.SurfaceId == GroundId && MathF.Abs(b.X - CampfireX) < 22f && Rnd.F(0, 1) < 0.02f)
            {
                b.WaitTimer = Rnd.F(1.2f, 2.4f);
                if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 26f, 0, 1.0f, 0.52f, 0.28f); b.EmoteCooldown = 4.0f; }
            }

            // Weather-unique playful companion interactions (toggled via Buddy Play; in Mix Mode chooses randomly among all active weather games!)
            if (BuddyPlayOn && b.ActionCooldown <= 0f)
            {
                b.ActionCooldown = Rnd.F(1.3f, 3.8f);
                // Relaxed walkers (~36% play chance) join in alongside active players so scenes feel lively & unscripted
                bool willAct = b.PlayRole != 2 || Rnd.F(0, 1) < 0.36f;
                if (willAct)
                {
                    int actN = 0;
                    if (HasWeather(SceneKind.Fireworks)) acts[actN++] = 0;
                    if (HasWeather(SceneKind.Snow) && Shots.Count < 32 && b.Kind != CompanionKind.Penguin) acts[actN++] = 1;
                    if (HasWeather(SceneKind.Rain) || HasWeather(SceneKind.Storm)) acts[actN++] = 2;
                    if (HasWeather(SceneKind.Stars) || HasWeather(SceneKind.Aurora) || HasWeather(SceneKind.Fireflies)) acts[actN++] = 3;
                    if (HasWeather(SceneKind.Leaves) || HasWeather(SceneKind.Wind) || HasWeather(SceneKind.Blossoms)) acts[actN++] = 4;
                    if (HasWeather(SceneKind.Bubbles)) acts[actN++] = 5;
                    if ((HasWeather(SceneKind.Confetti) || HasWeather(SceneKind.Sun)) && Shots.Count < 36) acts[actN++] = 6;

                    int chosen = actN > 0 ? acts[(int)Rnd.F(0, actN)] : -1;
                    if (chosen == 0)
                    {
                        bool launcher = b.Kind == CompanionKind.Person && (b.PlayRole == 0 || (b.PlayRole == 1 && Rnd.F(0, 1) < 0.35f));
                        if (launcher)
                        {
                            b.WaitTimer = Rnd.F(1.3f, 2.1f);
                            b.ActionTimer = 1.0f;
                            b.LookUpTimer = Rnd.F(2.2f, 3.6f);
                            LaunchBuddyFirework(b.X + b.Dir * 6f, b.Y - 12f);
                            if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 28f, 2, 1.0f, 0.86f, 0.30f); b.EmoteCooldown = 2.5f; }
                            for (int j = 0; j < Buddies.Count; j++)
                            {
                                var o = Buddies[j];
                                if (o != b && !o.IsFlying && o.PlayRole != 2 && o.LookUpTimer <= 0f && Rnd.F(0, 1) < 0.72f)
                                {
                                    o.Dir = b.X > o.X ? 1 : -1;
                                    o.LookUpTimer = Rnd.F(2.4f, 4.2f);
                                    o.WaitTimer = MathF.Max(o.WaitTimer, o.LookUpTimer);
                                    if (BuddyEmotesOn && o.EmoteCooldown <= 0f) { SpawnEmote(o.X, o.Y - 26f, 0, 1.0f, 0.44f, 0.62f); o.EmoteCooldown = 3.0f; }
                                }
                            }
                        }
                        else
                        {
                            b.LookUpTimer = Rnd.F(2.4f, 4.2f);
                            b.WaitTimer = MathF.Max(b.WaitTimer, b.LookUpTimer);
                            if (BuddyEmotesOn && b.EmoteCooldown <= 0f && Rnd.F(0, 1) < 0.65f) { SpawnEmote(b.X, b.Y - 26f, 2, 1.0f, 0.86f, 0.30f); b.EmoteCooldown = 3.2f; }
                        }
                    }
                    else if (chosen == 1)
                    {
                        Companion partner = null;
                        float bestD = 320f;
                        for (int j = 0; j < Buddies.Count; j++)
                        {
                            var o = Buddies[j];
                            if (o == b || o.IsFlying || o.SurfaceId != b.SurfaceId) continue;
                            float dAbs = MathF.Abs(o.X - b.X);
                            if (dAbs >= 28f && dAbs < bestD) { bestD = dAbs; partner = o; }
                        }
                        if (partner != null)
                        {
                            int dir = partner.X > b.X ? 1 : -1;
                            b.Dir = dir; b.WaitTimer = 0.70f; b.ActionTimer = 0.55f; b.JumpVy = 75f;
                            float flight = Math.Clamp(bestD / 165f, 0.42f, 1.05f);
                            float vx = (partner.X - b.X) / flight;
                            float vy = -0.5f * Cfg.Gravity * 0.45f * flight - 16f;
                            Shots.Add(new BuddyShot { X = b.X + dir * 6f, Y = b.Y - 14f, Vx = vx, Vy = vy, Age = 0, MaxAge = flight + 0.12f, Size = 4.5f, R = 0.97f, G = 0.99f, B = 1.0f, Kind = 0 });
                        }
                        else if (Rnd.F(0, 1) < 0.30f && Flakes.Count < ParticleCap)
                        {
                            // Playful snow-flurry leap kicking up powder clumps into the air
                            b.ActionTimer = 0.55f; b.JumpVy = Rnd.F(105f, 140f);
                            for (int k = 0; k < 3; k++) SpawnClump(b.X + b.Dir * 4f, b.Y - 6f, b.Dir * Rnd.F(30f, 80f), -Rnd.F(65f, 115f), b.SurfaceId);
                        }
                        else
                        {
                            // Even without a nearby partner on that window, playfully scoop & toss a snowball forward
                            b.WaitTimer = 0.55f; b.ActionTimer = 0.50f; b.JumpVy = 85f;
                            Shots.Add(new BuddyShot { X = b.X + b.Dir * 6f, Y = b.Y - 14f, Vx = b.Dir * Rnd.F(125f, 210f), Vy = -Rnd.F(105f, 145f), Age = 0, MaxAge = 0.85f, Size = 4.4f, R = 0.97f, G = 0.99f, B = 1.0f, Kind = 0 });
                        }
                    }
                    else if (chosen == 2)
                    {
                        b.JumpVy = Rnd.F(110f, 145f);
                        b.ActionTimer = 0.55f;
                        SpawnSplash(b.X, surf.TopY - (col >= 0 ? surf.W[col] : 0f), 0.92f, 0.96f, 0.99f, 8, 22f, addRipple: true, waterSplash: true);
                        if (BuddyEmotesOn && b.EmoteCooldown <= 0f && Rnd.F(0, 1) < 0.5f) { SpawnEmote(b.X, b.Y - 26f, 1, 0.56f, 0.88f, 1.0f); b.EmoteCooldown = 3.2f; }
                    }
                    else if (chosen == 3)
                    {
                        if (b.PlayRole == 1 && HasWeather(SceneKind.Fireflies))
                        {
                            b.JumpVy = Rnd.F(100f, 135f);
                            b.ActionTimer = 0.55f;
                            if (Shots.Count < 32)
                                for (int k = 0; k < 3; k++)
                                    Shots.Add(new BuddyShot { X = b.X + Rnd.F(-8, 8), Y = b.Y - 16f, Vx = Rnd.F(-28f, 28f), Vy = -Rnd.F(35f, 75f), Age = 0, MaxAge = Rnd.F(0.6f, 1.1f), Size = 2.6f, R = 0.72f, G = 1.0f, B = 0.36f, Kind = 1 });
                        }
                        else
                        {
                            b.LookUpTimer = Rnd.F(2.4f, 4.0f);
                            b.WaitTimer = MathF.Max(b.WaitTimer, b.LookUpTimer);
                            if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 26f, 2, 0.62f, 0.94f, 1.0f); b.EmoteCooldown = 3.5f; }
                        }
                    }
                    else if (chosen == 4)
                    {
                        b.JumpVy = Rnd.F(105f, 140f);
                        b.ActionTimer = 0.55f;
                        if (HasWeather(SceneKind.Leaves) || HasWeather(SceneKind.Blossoms))
                        {
                            bool pink = HasWeather(SceneKind.Blossoms) && (!HasWeather(SceneKind.Leaves) || Rnd.F(0, 1) < 0.5f);
                            if (col >= 0 && !surf.Occ[col] && surf.L[col] > 0.3f) surf.L[col] = MathF.Max(0, surf.L[col] - 0.35f);
                            for (int k = 0; k < 5 && Flakes.Count < ParticleCap; k++)
                                SpawnSweptLeaf(b.X + b.Dir * 5f, b.Y - 6f, b.Dir * Rnd.F(35f, 80f) + CurrentWind * 0.25f, -Rnd.F(65f, 125f), pink, b.SurfaceId);
                        }
                        else
                        {
                            for (int k = 0; k < 4 && Flakes.Count < ParticleCap; k++)
                                SpawnCascadeAmbient(b.X + b.Dir * 6f, b.Y - 10f, CurrentWind * 0.45f + b.Dir * Rnd.F(30f, 70f), -Rnd.F(45f, 95f), SceneKind.Wind, b.SurfaceId);
                        }
                    }
                    else if (chosen == 5)
                    {
                        b.JumpVy = Rnd.F(130f, 165f);
                        b.ActionTimer = 0.65f;
                        SpawnBubbleBlast(b.X + b.Dir * 6f, b.Y - 24f, 12f, Rnd.F(0.55f, 1f), Rnd.F(0.75f, 1f), 1.0f);
                    }
                    else if (chosen == 6)
                    {
                        bool confetti = HasWeather(SceneKind.Confetti);
                        b.JumpVy = Rnd.F(105f, 138f);
                        b.WaitTimer = 0.55f; b.ActionTimer = 0.65f;
                        for (int k = 0; k < 5; k++)
                        {
                            float cr = !confetti ? 1.0f : Rnd.F(0.28f, 1.0f);
                            float cg = !confetti ? Rnd.F(0.75f, 0.95f) : Rnd.F(0.28f, 1.0f);
                            float cb = !confetti ? 0.25f : Rnd.F(0.28f, 1.0f);
                            Shots.Add(new BuddyShot { X = b.X, Y = b.Y - 16f, Vx = Rnd.F(-58f, 58f), Vy = -Rnd.F(85f, 155f), Age = 0, MaxAge = Rnd.F(0.60f, 1.05f), Size = 3.2f, R = cr, G = cg, B = cb, Kind = 1 });
                        }
                        if (BuddyEmotesOn && b.EmoteCooldown <= 0f) { SpawnEmote(b.X, b.Y - 26f, !confetti ? 1 : 2, 1.0f, 0.86f, 0.32f); b.EmoteCooldown = 3.0f; }
                    }
                }
            }

            // Companion meetup emote when passing another buddy
            if (BuddyEmotesOn && b.EmoteCooldown <= 0f)
            {
                for (int j = i + 1; j < Buddies.Count; j++)
                {
                    var o = Buddies[j];
                    if (o.EmoteCooldown <= 0f && MathF.Abs(o.X - b.X) < 16f && MathF.Abs(o.Y - b.Y) < 16f)
                    {
                        int ek = (b.Kind == CompanionKind.Person && o.Kind == CompanionKind.Person) ? 0 : (int)Rnd.F(0, 3);
                        SpawnEmote((b.X + o.X) * 0.5f, b.Y - 28f, ek, 1.0f, ek == 0 ? 0.42f : 0.86f, ek == 0 ? 0.62f : 0.36f);
                        b.EmoteCooldown = o.EmoteCooldown = 4.5f;
                        break;
                    }
                }
            }
        }
    }
}

// MARK: - Software renderer into a premultiplied BGRA buffer

unsafe static class Render
{
    static uint* clipBuf;
    static int clipBw, clipCount;
    static float clipScale;
    static List<Win> clipWins;

    static void Blend(uint* p, float a, float r, float g, float b)
    {
        if (a <= 0.003f) return;
        if (clipCount > 0)
        {
            long idx = p - clipBuf;
            int py = (int)(idx / clipBw);
            int px = (int)(idx - (long)py * clipBw);
            float lx = (px + 0.5f) / clipScale, ly = (py + 0.5f) / clipScale;
            for (int i = 0; i < clipCount; i++) if (clipWins[i].Contains(lx, ly)) return;
        }
        if (a > 1) a = 1;
        uint d = *p;
        float inv = 1 - a;
        uint nb = (uint)MathF.Min(255, b * a * 255 + (d & 0xFF) * inv + 0.5f);
        uint ng = (uint)MathF.Min(255, g * a * 255 + ((d >> 8) & 0xFF) * inv + 0.5f);
        uint nr = (uint)MathF.Min(255, r * a * 255 + ((d >> 16) & 0xFF) * inv + 0.5f);
        uint na = (uint)MathF.Min(255, a * 255 + (d >> 24) * inv + 0.5f);
        *p = (na << 24) | (nr << 16) | (ng << 8) | nb;
    }

    // Soft round flake: solid center, fading edge
    public static void Disc(uint* buf, int bw, int bh, float cx, float cy, float radius, float alpha)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(cx - radius)), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + radius));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - radius)), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + radius));
        float inv = 1 / radius;
        for (int y = y0; y <= y1; y++)
        {
            float dy = (y + 0.5f - cy) * inv;
            uint* row = buf + (long)y * bw;
            for (int x = x0; x <= x1; x++)
            {
                float dx = (x + 0.5f - cx) * inv;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d >= 1) continue;
                float a = d < 0.45f ? 1 - 0.4f * (d / 0.45f) : 0.6f * (1 - (d - 0.45f) / 0.55f);
                Blend(row + x, a * alpha, 1, 1, 1);
            }
        }
    }

    static void FillBandRange(float anchorY, float th, bool hang, int bh, float maxHang, out float yMinF, out float yMaxF, out int y0, out int y1)
    {
        float h = hang ? MathF.Min(th, maxHang) : th;
        yMinF = hang ? anchorY : anchorY - h;
        yMaxF = hang ? anchorY + h : anchorY;
        y0 = Math.Max(0, (int)MathF.Floor(yMinF));
        y1 = Math.Min(bh - 1, (int)MathF.Ceiling(yMaxF) - 1);
    }

    // A pile: 3D-shaded snow mound, crystal-clear water film, autumn leaf/blossom drift, and themed ambient weather surfaces (supports fullscreen top ledges too)
    public static void Pile(uint* buf, int bw, int bh, Pile p, float t, float s, float stormFlash = 0f, bool warmSun = false)
    {
        int px0 = Math.Max(0, (int)MathF.Floor(p.MinX * s)), px1 = Math.Min(bw - 1, (int)MathF.Ceiling((p.MinX + p.Width) * s));
        bool hang = p.HangDown;
        float anchorY = hang ? MathF.Max(0f, p.VisualAnchorY * s) : p.TopY * s;
        float maxHang = 15f * s;
        for (int px = px0; px <= px1; px++)
        {
            // Interpolate the height between column centres for a smooth outline
            float u = ((px + 0.5f) / s - p.MinX) / Cfg.ColW - 0.5f;
            int c0 = (int)MathF.Floor(u);
            float fr = u - c0;
            int ca = Math.Clamp(c0, 0, p.Count - 1), cb = Math.Clamp(c0 + 1, 0, p.Count - 1);
            if (p.Occ[fr < 0.5f ? ca : cb]) continue;
            float h = (p.H[ca] * (1 - fr) + p.H[cb] * fr) * s;
            float wh = (p.W[ca] * (1 - fr) + p.W[cb] * fr) * s;
            float lh = (p.L[ca] * (1 - fr) + p.L[cb] * fr) * s;
            float ah = (p.A[ca] * (1 - fr) + p.A[cb] * fr) * s;
            if (hang)
            {
                h = MathF.Min(h, maxHang);
                wh = MathF.Min(wh, maxHang);
                lh = MathF.Min(lh, maxHang);
                ah = MathF.Min(ah, maxHang);
            }

            float ar = 0f, ag = 0f, ab = 0f, aa = 0f;
            bool hasAmb = ah >= 0.28f * s && p.AmbKind != SceneKind.Off;
            if (hasAmb)
            {
                aa = 0.82f;
                switch (p.AmbKind)
                {
                    case SceneKind.Aurora:
                    {
                        float huePhase = (px * 0.008f - t * 0.55f);
                        float wave = 0.5f + 0.5f * MathF.Sin(huePhase);
                        ar = 0.16f + 0.56f * wave; ag = 0.94f - 0.42f * wave; ab = 0.62f + 0.36f * wave;
                        aa = 0.72f + 0.18f * (0.5f + 0.5f * MathF.Sin(px * 0.06f + t * 3.5f));
                        break;
                    }
                    case SceneKind.Stars:
                    {
                        float gl = 0.5f + 0.5f * MathF.Sin(px * 0.53f + t * 4.2f);
                        bool glint = gl > 0.94f;
                        ar = glint ? 0.96f : 0.22f; ag = glint ? 0.98f : 0.34f; ab = glint ? 1.0f : 0.68f;
                        aa = glint ? 0.95f : 0.72f;
                        break;
                    }
                    case SceneKind.Fireworks:
                    {
                        float em = 0.5f + 0.5f * MathF.Sin(px * 0.37f - t * 6.5f);
                        bool ember = em > 0.84f;
                        ar = ember ? 1.0f : 0.26f; ag = ember ? (0.45f + 0.45f * em) : 0.18f; ab = ember ? 0.20f : 0.24f;
                        aa = ember ? 0.94f : 0.78f;
                        break;
                    }
                    case SceneKind.Sun:
                    {
                        float gl = 0.5f + 0.5f * MathF.Sin(px * 0.11f - t * 2.8f);
                        ar = 1.0f; ag = 0.78f + 0.18f * gl; ab = 0.26f + 0.28f * gl;
                        aa = 0.66f + 0.20f * gl;
                        break;
                    }
                    case SceneKind.Wind:
                    {
                        float wv = 0.5f + 0.5f * MathF.Sin(px * 0.06f - t * 9.0f);
                        ar = 0.76f + 0.18f * wv; ag = 0.88f + 0.10f * wv; ab = 1.0f;
                        aa = 0.48f + 0.24f * wv;
                        break;
                    }
                    case SceneKind.Confetti:
                    {
                        int cell = ((int)(px / MathF.Max(1f, 3.5f * s))) % 6;
                        (ar, ag, ab) = cell switch { 0 => (1f, 0.28f, 0.44f), 1 => (0.24f, 0.82f, 1f), 2 => (1f, 0.86f, 0.20f), 3 => (0.34f, 0.94f, 0.58f), 4 => (0.80f, 0.46f, 1f), _ => (1f, 0.58f, 0.22f) };
                        aa = 0.92f;
                        break;
                    }
                    case SceneKind.Fireflies:
                    {
                        float gl = 0.5f + 0.5f * MathF.Sin(px * 0.29f + t * 3.8f);
                        bool glowDot = gl > 0.86f;
                        ar = glowDot ? 0.90f : 0.14f; ag = glowDot ? 1.0f : 0.34f; ab = glowDot ? 0.32f : 0.18f;
                        aa = glowDot ? 0.95f : 0.76f;
                        break;
                    }
                    default: // Bubbles translucent iridescent foam
                    {
                        float sh = 0.5f + 0.5f * MathF.Sin(px * 0.14f + t * 3.0f);
                        ar = 0.56f + 0.36f * sh; ag = 0.86f + 0.10f * sh; ab = 1.0f;
                        aa = 0.62f + 0.22f * sh;
                        break;
                    }
                }
            }

            if (hasAmb && ah > h && (wh < 0.12f * s || ah > wh * 1.25f))
            {
                FillBandRange(anchorY, ah, hang, bh, maxHang, out float yMinF, out float yMaxF, out int y0, out int y1);
                for (int y = y0; y <= y1; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - yMinF, yMaxF - y), 0f, 1f);
                    bool crest = hang ? (y >= y1 - (int)MathF.Ceiling(1.0f * s)) : (y <= y0 + (int)MathF.Ceiling(1.0f * s));
                    float boost = crest ? 1.15f : 0.88f;
                    Blend(buf + (long)y * bw + px, aa * cov, MathF.Min(1f, ar * boost), MathF.Min(1f, ag * boost), MathF.Min(1f, ab * boost));
                }
            }

            if (lh >= 0.25f * s && lh > h)
            {
                FillBandRange(anchorY, lh, hang, bh, maxHang, out float yMinF, out float yMaxF, out int y0, out int y1);
                float tone = 0.5f + 0.5f * MathF.Sin(px * 0.19f + 0.8f * MathF.Cos(px * 0.07f));
                float lr = p.LeafIsPink ? (0.94f + 0.06f * tone) : (0.82f + 0.14f * tone);
                float lg = p.LeafIsPink ? (0.58f + 0.18f * tone) : (0.28f + 0.32f * tone);
                float lb = p.LeafIsPink ? (0.74f + 0.14f * tone) : (0.08f + 0.08f * tone);
                for (int y = y0; y <= y1; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - yMinF, yMaxF - y), 0f, 1f);
                    float depth = (hang ? (yMaxF - (y + 0.5f)) : (y + 0.5f - yMinF)) / MathF.Max(1f, lh);
                    float shade = 1.0f - Math.Clamp(depth, 0f, 1f) * 0.28f;
                    Blend(buf + (long)y * bw + px, 0.92f * cov, MathF.Min(1f, lr * shade), MathF.Min(1f, lg * shade), MathF.Min(1f, lb * shade));
                }
            }

            if (wh >= 0.09f * s && wh > h)
            {
                // Translucent light-blue water film so underlying wallpaper / windows show cleanly through
                float ampScale = Math.Clamp((wh - 0.30f * s) / (3.0f * s), 0f, 1f);
                float waveRipple = (MathF.Sin(px * 0.055f - t * 4.5f) * 0.42f + MathF.Sin(px * 0.13f + t * 6.8f) * 0.20f) * s;
                float effWh = MathF.Max(0.14f * s, wh + (hang ? -waveRipple : waveRipple) * ampScale);
                FillBandRange(anchorY, effWh, hang, bh, maxHang, out float wMinF, out float wMaxF, out int wy0, out int wy1);
                float shimmer = 0.5f + 0.5f * MathF.Sin(px * 0.09f + t * 5.6f);
                float shStart = hang ? wMaxF : anchorY;
                float shEnd = shStart + 1.1f * s;
                for (int y = Math.Max(0, (int)MathF.Floor(shStart)); y < Math.Min(bh, (int)MathF.Ceiling(shEnd)); y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - shStart, shEnd - y), 0f, 1f);
                    Blend(buf + (long)y * bw + px, 0.22f * cov, 0.14f, 0.24f, 0.38f);
                }
                float crestSpan = MathF.Min(1.20f * s, MathF.Max(0.42f * s, effWh * 0.30f));
                float depthAlpha = Math.Clamp(0.18f + wh / (22f * s), 0.18f, 0.36f);
                for (int y = wy0; y <= wy1; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - wMinF, wMaxF - y), 0f, 1f);
                    float dFrac = Math.Clamp((hang ? (wMaxF - (y + 0.5f)) : (y + 0.5f - wMinF)) / MathF.Max(0.5f, wMaxF - wMinF), 0f, 1f);
                    bool isCrest = hang ? (y + 0.5f >= wMaxF - crestSpan) : (y + 0.5f <= wMinF + crestSpan);
                    if (isCrest)
                    {
                        float wcr = MathF.Min(1f, (warmSun ? 0.96f : 0.84f) + stormFlash * 0.12f);
                        float wcg = MathF.Min(1f, (warmSun ? 0.95f : 0.94f) + stormFlash * 0.05f);
                        float wcb = warmSun ? 0.90f : 1.0f;
                        Blend(buf + (long)y * bw + px, (0.44f + 0.18f * shimmer) * cov, wcr, wcg, wcb);
                    }
                    else
                    {
                        float caustic = 0.5f + 0.5f * MathF.Sin(px * 0.11f - t * 6.0f + dFrac * 2.4f);
                        float lum = 0.72f - 0.14f * dFrac + caustic * 0.10f + stormFlash * 0.10f;
                        float wr = Math.Clamp(warmSun ? lum - 0.10f : lum - 0.24f, 0f, 1f);
                        float wg = Math.Clamp(lum + 0.04f, 0f, 1f);
                        float wb = Math.Clamp(lum + 0.22f, 0f, 1f);
                        Blend(buf + (long)y * bw + px, depthAlpha * cov, wr, wg, wb);
                    }
                }
            }

            if (h < 0.3f * s) continue;

            FillBandRange(anchorY, h, hang, bh, maxHang, out float sMinF, out float sMaxF, out int yTop, out int yBot);
            bool mixedSlush = wh >= 0.18f * s;
            float slushHeight = mixedSlush ? MathF.Min(h * 0.78f, wh) : 0f;
            float shBandStart = hang ? sMaxF : anchorY;
            float shBandEnd = shBandStart + 1.5f * s;
            for (int y = Math.Max(0, (int)MathF.Floor(shBandStart)); y < Math.Min(bh, (int)MathF.Ceiling(shBandEnd)); y++)
            {
                float cov = Math.Clamp(MathF.Min(y + 1f - shBandStart, shBandEnd - y), 0f, 1f);
                Blend(buf + (long)y * bw + px, mixedSlush ? 0.36f * cov : 0.85f * cov, mixedSlush ? 0.65f : 0.72f, mixedSlush ? 0.70f : 0.79f, mixedSlush ? 0.76f : 0.90f);
            }
            for (int y = yTop; y <= yBot; y++)
            {
                float cov = Math.Clamp(MathF.Min(y + 1f - sMinF, sMaxF - y), 0f, 1f);
                bool inSlush = mixedSlush && (hang ? (y <= sMinF + slushHeight) : (y >= anchorY - slushHeight));
                if (inSlush)
                    Blend(buf + (long)y * bw + px, 0.76f * cov, 0.94f, 0.96f, 0.98f);
                else
                    Blend(buf + (long)y * bw + px, 0.98f * cov, 1, 1, 1);
            }

            // Visible translucent wet sheen along snow+rain/storm slush zone
            if (mixedSlush && wh <= h && slushHeight >= 0.28f * s)
            {
                float waveRipple = MathF.Sin(px * 0.08f - t * 5.2f) * 0.32f * s;
                float slEff = MathF.Max(0.14f * s, slushHeight + (hang ? -waveRipple : waveRipple) * Math.Clamp(slushHeight / (3f * s), 0f, 1f));
                FillBandRange(anchorY, slEff, hang, bh, maxHang, out float slMinF, out float slMaxF, out int ySTop, out int ySBot);
                float shimmer = 0.5f + 0.5f * MathF.Sin(px * 0.11f + t * 5.8f);
                for (int y = ySTop; y <= ySBot; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - slMinF, slMaxF - y), 0f, 1f);
                    bool crest = hang ? (y >= ySBot - (int)MathF.Ceiling(1.0f * s)) : (y <= ySTop + (int)MathF.Ceiling(1.0f * s));
                    if (crest) Blend(buf + (long)y * bw + px, (0.44f + 0.18f * shimmer) * cov, 0.82f, 0.93f, 1.0f);
                    else Blend(buf + (long)y * bw + px, 0.24f * cov, 0.54f, 0.80f, 0.96f);
                }
            }

            // Leaves / petals resting atop snowbank in Snow + Leaves / Blossoms
            if (lh >= 0.28f * s && lh <= h && MathF.Sin(px * 0.43f + 1.1f * MathF.Cos(px * 0.15f)) > 0.12f)
            {
                float tone = 0.5f + 0.5f * MathF.Sin(px * 0.19f + 0.8f * MathF.Cos(px * 0.07f));
                float lr = p.LeafIsPink ? (0.94f + 0.06f * tone) : (0.82f + 0.14f * tone);
                float lg = p.LeafIsPink ? (0.58f + 0.18f * tone) : (0.28f + 0.32f * tone);
                float lb = p.LeafIsPink ? (0.74f + 0.14f * tone) : (0.08f + 0.08f * tone);
                int rimStart = hang ? Math.Max(yTop, yBot - (int)MathF.Ceiling(1.6f * s)) : yTop;
                int rimEnd = hang ? yBot : Math.Min(yBot, yTop + (int)MathF.Ceiling(1.8f * s));
                for (int y = rimStart; y <= rimEnd; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - sMinF, sMaxF - y), 0f, 1f);
                    Blend(buf + (long)y * bw + px, 0.82f * cov, lr, lg, lb);
                }
            }

            // Ambient tint/glint atop snowbank when Snow is mixed with Aurora, Sun, Confetti, Fireworks, etc.
            if (hasAmb && !(ah > h && ah >= wh * 0.8f))
            {
                float crestAlpha = p.AmbKind == SceneKind.Confetti ? 0.75f : 0.46f;
                int rimStart = hang ? Math.Max(yTop, yBot - (int)MathF.Ceiling(1.6f * s)) : yTop;
                int rimEnd = hang ? yBot : Math.Min(yBot, yTop + (int)MathF.Ceiling(1.8f * s));
                for (int y = rimStart; y <= rimEnd; y++)
                {
                    float cov = Math.Clamp(MathF.Min(y + 1f - sMinF, sMaxF - y), 0f, 1f);
                    Blend(buf + (long)y * bw + px, aa * crestAlpha * cov, MathF.Min(1f, ar * 1.1f), MathF.Min(1f, ag * 1.1f), MathF.Min(1f, ab * 1.1f));
                }
            }
        }

        // Draw delicate bubble beads atop bubble-foam ledges (or snow+water slush) so Bubbles visibly sit on windows & taskbar
        if (p.AmbKind == SceneKind.Bubbles && p.AmbTotal > 2.5f)
        {
            int bStep = Math.Max(4, p.Count / 28);
            for (int c = 2; c < p.Count - 2; c += bStep)
            {
                if (p.Occ[c] || p.A[c] < 0.8f) continue;
                float bx = p.ColX(c) * s;
                float br = Math.Clamp(2.2f + p.A[c] * 0.48f, 2.2f, 5.2f) * s;
                float bob = MathF.Sin(t * 2.6f + c * 0.7f) * 1.1f * s;
                float crestH = MathF.Max(p.A[c], MathF.Max(p.H[c], p.W[c]));
                if (hang) crestH = MathF.Min(crestH, 15f);
                float by = hang ? (p.VisualAnchorY + crestH) * s + br * 0.65f + bob : (p.TopY - crestH) * s - br * 0.65f + bob;
                if (by > 2 && by < bh - 2 && bx > 2 && bx < bw - 2)
                {
                    Circle(buf, bw, bh, bx, by, br, 0.68f, 0.94f, 1.0f, 0.58f);
                    Circle(buf, bw, bh, bx - br * 0.35f, by - br * 0.35f, MathF.Max(0.8f, br * 0.26f), 1f, 1f, 1f, 0.86f);
                }
            }
        }
    }


    // Soft round glow in any color (same profile as a flake)
    public static void Glow(uint* buf, int bw, int bh, float cx, float cy, float radius, float alpha, float r, float g, float b)
    {
        if (alpha <= 0.003f || radius <= 0) return;
        int x0 = Math.Max(0, (int)MathF.Floor(cx - radius)), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + radius));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - radius)), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + radius));
        if (x0 > x1 || y0 > y1) return;
        float inv = 1 / radius;
        if (radius > 140 && clipCount == 0)
        {
            IntPtr bufPtr = (IntPtr)buf;
            System.Threading.Tasks.Parallel.For(y0, y1 + 1, y =>
            {
                uint* bptr = (uint*)bufPtr;
                float dy = (y + 0.5f - cy) * inv;
                float dy2 = dy * dy;
                if (dy2 >= 1f) return;
                float maxDx = MathF.Sqrt(1f - dy2) * radius;
                int rx0 = Math.Max(x0, (int)MathF.Floor(cx - maxDx));
                int rx1 = Math.Min(x1, (int)MathF.Ceiling(cx + maxDx));
                uint* row = bptr + (long)y * bw;
                for (int x = rx0; x <= rx1; x++)
                {
                    float dx = (x + 0.5f - cx) * inv;
                    float d2 = dx * dx + dy2;
                    if (d2 >= 1f) continue;
                    float d = MathF.Sqrt(d2);
                    float fa = (d < 0.45f ? 1f - 0.4f * (d / 0.45f) : 0.6f * (1f - (d - 0.45f) / 0.55f)) * alpha;
                    if (fa <= 0.003f) continue;
                    if (fa > 1f) fa = 1f;
                    uint dst = row[x];
                    float invA = 1f - fa;
                    uint da = dst >> 24, dr = (dst >> 16) & 255, dg = (dst >> 8) & 255, db = dst & 255;
                    uint oa = Math.Min(255u, (uint)(fa * 255f + da * invA));
                    uint or_ = Math.Min(255u, (uint)(r * fa * 255f + dr * invA));
                    uint og = Math.Min(255u, (uint)(g * fa * 255f + dg * invA));
                    uint ob = Math.Min(255u, (uint)(b * fa * 255f + db * invA));
                    row[x] = (oa << 24) | (or_ << 16) | (og << 8) | ob;
                }
            });
            return;
        }
        for (int y = y0; y <= y1; y++)
        {
            float dy = (y + 0.5f - cy) * inv;
            float dy2 = dy * dy;
            if (dy2 >= 1f) continue;
            float maxDx = MathF.Sqrt(1f - dy2) * radius;
            int rx0 = Math.Max(x0, (int)MathF.Floor(cx - maxDx));
            int rx1 = Math.Min(x1, (int)MathF.Ceiling(cx + maxDx));
            uint* row = buf + (long)y * bw;
            for (int x = rx0; x <= rx1; x++)
            {
                float dx = (x + 0.5f - cx) * inv;
                float d2 = dx * dx + dy2;
                if (d2 >= 1) continue;
                float d = MathF.Sqrt(d2);
                float a = d < 0.45f ? 1 - 0.4f * (d / 0.45f) : 0.6f * (1 - (d - 0.45f) / 0.55f);
                Blend(row + x, a * alpha, r, g, b);
            }
        }
    }

    public static void Circle(uint* buf, int bw, int bh, float cx, float cy, float rad, float r, float g, float b, float alpha = 1)
    {
        if (alpha <= 0.003f || rad <= 0) return;
        int ix0 = Math.Max(0, (int)MathF.Floor(cx - rad) - 1), ix1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + rad) + 1);
        int iy0 = Math.Max(0, (int)MathF.Floor(cy - rad) - 1), iy1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + rad) + 1);
        float outer2 = (rad + 0.6f) * (rad + 0.6f);
        float inner2 = rad > 1.2f ? (rad - 0.6f) * (rad - 0.6f) : 0f;
        for (int y = iy0; y <= iy1; y++)
        {
            float dy = y + 0.5f - cy, dy2 = dy * dy;
            uint* row = buf + (long)y * bw;
            for (int x = ix0; x <= ix1; x++)
            {
                float dx = x + 0.5f - cx, d2 = dx * dx + dy2;
                if (d2 >= outer2) continue;
                float cov = d2 <= inner2 ? 1f : Math.Clamp(0.5f - (MathF.Sqrt(d2) - rad), 0, 1);
                if (cov > 0) Blend(row + x, cov * alpha, r, g, b);
            }
        }
    }

    // A thick line with round ends (allocation-free fast path)
    public static void Line(uint* buf, int bw, int bh, float ax, float ay, float bx, float by, float width,
                            float r, float g, float b, float alpha = 1)
    {
        if (alpha <= 0.003f) return;
        float hw = width * 0.5f, vx = bx - ax, vy = by - ay, invLen2 = 1f / MathF.Max(1e-4f, vx * vx + vy * vy);
        float pad = hw + 1f;
        int ix0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, bx) - pad));
        int ix1 = Math.Min(bw - 1, (int)MathF.Ceiling(MathF.Max(ax, bx) + pad));
        int iy0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, by) - pad));
        int iy1 = Math.Min(bh - 1, (int)MathF.Ceiling(MathF.Max(ay, by) + pad));
        float outer2 = (hw + 0.6f) * (hw + 0.6f);
        for (int y = iy0; y <= iy1; y++)
        {
            float py = y + 0.5f;
            uint* row = buf + (long)y * bw;
            for (int x = ix0; x <= ix1; x++)
            {
                float px = x + 0.5f;
                float tt = Math.Clamp(((px - ax) * vx + (py - ay) * vy) * invLen2, 0, 1);
                float qx = px - ax - vx * tt, qy = py - ay - vy * tt;
                float d2 = qx * qx + qy * qy;
                if (d2 >= outer2) continue;
                float cov = Math.Clamp(0.5f - (MathF.Sqrt(d2) - hw), 0, 1);
                if (cov > 0) Blend(row + x, cov * alpha, r, g, b);
            }
        }
    }

    // A rounded rectangle centered on (cx, cy), turned by angle (radians, clockwise on screen) around (ox, oy)
    public static void RoundRect(uint* buf, int bw, int bh, float cx, float cy, float hw, float hh, float radius,
                                 float angle, float ox, float oy, float r, float g, float b, float alpha = 1)
    {
        if (alpha <= 0.003f) return;
        float cs = MathF.Cos(angle), sn = MathF.Sin(angle);
        float rcx = ox + (cx - ox) * cs - (cy - oy) * sn, rcy = oy + (cx - ox) * sn + (cy - oy) * cs;
        float ext = MathF.Sqrt(hw * hw + hh * hh) + 1f;
        int ix0 = Math.Max(0, (int)MathF.Floor(rcx - ext)), ix1 = Math.Min(bw - 1, (int)MathF.Ceiling(rcx + ext));
        int iy0 = Math.Max(0, (int)MathF.Floor(rcy - ext)), iy1 = Math.Min(bh - 1, (int)MathF.Ceiling(rcy + ext));
        float rx = hw - radius, ry = hh - radius;
        for (int y = iy0; y <= iy1; y++)
        {
            float py = y + 0.5f - rcy;
            uint* row = buf + (long)y * bw;
            for (int x = ix0; x <= ix1; x++)
            {
                float px = x + 0.5f - rcx;
                float lx = px * cs + py * sn, ly = -px * sn + py * cs;
                float qx = MathF.Abs(lx) - rx, qy = MathF.Abs(ly) - ry;
                float ox2 = MathF.Max(qx, 0), oy2 = MathF.Max(qy, 0);
                float sdf = MathF.Sqrt(ox2 * ox2 + oy2 * oy2) + MathF.Min(MathF.Max(qx, qy), 0) - radius;
                float cov = Math.Clamp(0.5f - sdf, 0, 1);
                if (cov > 0) Blend(row + x, cov * alpha, r, g, b);
            }
        }
    }

    // A filled triangle (signed distance to its edges, allocation-free)
    static void Triangle(uint* buf, int bw, int bh, float ax, float ay, float bx, float by, float cx, float cy,
                         float r, float g, float b, float alpha = 1)
    {
        if ((bx - ax) * (cy - ay) - (by - ay) * (cx - ax) < 0) { (bx, cx) = (cx, bx); (by, cy) = (cy, by); }
        float e1x = bx - ax, e1y = by - ay, inv1 = 1f / MathF.Max(1e-4f, MathF.Sqrt(e1x * e1x + e1y * e1y));
        float e2x = cx - bx, e2y = cy - by, inv2 = 1f / MathF.Max(1e-4f, MathF.Sqrt(e2x * e2x + e2y * e2y));
        float e3x = ax - cx, e3y = ay - cy, inv3 = 1f / MathF.Max(1e-4f, MathF.Sqrt(e3x * e3x + e3y * e3y));
        int ix0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx))) - 1);
        int ix1 = Math.Min(bw - 1, (int)MathF.Ceiling(MathF.Max(ax, MathF.Max(bx, cx))) + 1);
        int iy0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, MathF.Min(by, cy))) - 1);
        int iy1 = Math.Min(bh - 1, (int)MathF.Ceiling(MathF.Max(ay, MathF.Max(by, cy))) + 1);
        for (int y = iy0; y <= iy1; y++)
        {
            float py = y + 0.5f;
            uint* row = buf + (long)y * bw;
            for (int x = ix0; x <= ix1; x++)
            {
                float px = x + 0.5f;
                float d1 = ((px - ax) * e1y - (py - ay) * e1x) * inv1;
                float d2 = ((px - bx) * e2y - (py - by) * e2x) * inv2;
                float d3 = ((px - cx) * e3y - (py - cy) * e3x) * inv3;
                float cov = Math.Clamp(0.5f - MathF.Max(d1, MathF.Max(d2, d3)), 0, 1);
                if (cov > 0) Blend(row + x, cov * alpha, r, g, b);
            }
        }
    }

    // A snowball: white with a soft blue-grey shade toward the lower right, a highlight top-left,
    // and little specks that turn as it rolls
    public static void Ball(uint* buf, int bw, int bh, Snowball ball, float s, bool lowPower = false, bool previewEyes = false)
    {
        float cx = ball.X * s, cy = ball.Y * s, R = ball.R * ball.PopScale * s;
        if (!lowPower && ball.Falling && !ball.KeepDecorWhileFalling)
            Glow(buf, bw, bh, cx, cy, R * 1.95f, 0.34f, 0.60f, 0.88f, 1.0f);
        if (ball.Below == null && !ball.Falling && !ball.Dragging && R > 4f * s)
            RoundRect(buf, bw, bh, cx, cy + R * 0.90f, R * 0.85f, R * 0.14f, R * 0.14f, 0, cx, cy, 0.10f, 0.18f, 0.30f, 0.22f);
        float hx = cx - 0.12f * R * 2, hy = cy - 0.14f * R * 2;     // highlight, up and to the left
        int x0 = Math.Max(0, (int)MathF.Floor(cx - R) - 1), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + R) + 1);
        int y0 = Math.Max(0, (int)MathF.Floor(cy - R) - 1), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + R) + 1);
        for (int y = y0; y <= y1; y++)
        {
            uint* row = buf + (long)y * bw;
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                float d = MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
                float cov = Math.Clamp(R - d + 0.5f, 0, 1);
                if (cov <= 0) continue;
                float u = MathF.Sqrt((px - hx) * (px - hx) + (py - hy) * (py - hy)) / (R * 1.1f);
                float rr, gg, bb;
                if (u < 0.55f) { float k = u / 0.55f; rr = 1 - 0.05f * k; gg = 1 - 0.03f * k; bb = 1; }
                else { float k = Math.Clamp((u - 0.55f) / 0.45f, 0, 1); rr = 0.95f - 0.25f * k; gg = 0.97f - 0.19f * k; bb = 1 - 0.10f * k; }
                Blend(row + x, cov, rr, gg, bb);
            }
        }
        foreach (var sp in ball.Specks)
        {
            float a = sp.Ang + ball.Rot;
            float sx = cx + MathF.Cos(a) * sp.Dist * R, sy = cy + MathF.Sin(a) * sp.Dist * R;
            Circle(buf, bw, bh, sx, sy, MathF.Max(0.6f, sp.Size * R), 0.66f, 0.73f, 0.87f, sp.Alpha);
        }
        if (ball.Decor == 1) Head(buf, bw, bh, cx, cy, R, s);
        else if (ball.Decor == 2) Body(buf, bw, bh, cx, cy, R, s);
        else if (previewEyes)
        {
            for (int sx = -1; sx <= 1; sx += 2)
                Circle(buf, bw, bh, cx + sx * R * 0.30f, cy - R * 0.16f, MathF.Max(1.2f * s, R * 0.10f), 0.08f, 0.09f, 0.12f);
        }
    }

    // Snowman head: coal eyes with glints, carrot nose, smile, red-and-white striped scarf, Santa hat
    static void Head(uint* buf, int bw, int bh, float cx, float cy, float R, float s)
    {
        for (int sx = -1; sx <= 1; sx += 2)
        {
            float ex = cx + sx * R * 0.30f, ey = cy - R * 0.16f;
            float er = MathF.Max(1.2f * s, R * 0.10f);
            Circle(buf, bw, bh, ex, ey, er, 0.08f, 0.09f, 0.12f);
            Circle(buf, bw, bh, ex - er * 0.28f, ey - er * 0.28f, MathF.Max(0.5f * s, er * 0.34f), 1f, 1f, 1f, 0.92f);
        }
        // 3D-shaded carrot nose
        Triangle(buf, bw, bh, cx + R * 0.02f, cy - R * 0.02f, cx + R * 0.80f, cy + R * 0.08f, cx + R * 0.02f, cy + R * 0.16f,
                 0.98f, 0.50f, 0.12f);
        Line(buf, bw, bh, cx + R * 0.08f, cy + R * 0.02f, cx + R * 0.58f, cy + R * 0.06f, MathF.Max(0.8f * s, R * 0.04f), 1f, 0.76f, 0.38f, 0.75f);
        for (int k = 0; k < 5; k++)
        {
            float a = MathF.PI * (1.2f + 0.15f * k);
            Circle(buf, bw, bh, cx + MathF.Cos(a) * R * 0.40f, cy - MathF.Sin(a) * R * 0.40f + R * 0.10f,
                   MathF.Max(0.75f * s, R * 0.055f), 0.1f, 0.1f, 0.12f);
        }
        // Red-and-white striped scarf (matching the reel)
        RoundRect(buf, bw, bh, cx, cy + R * 0.82f, R * 0.86f, R * 0.17f, R * 0.13f, 0, cx, cy, 0.86f, 0.16f, 0.20f);
        for (int st = -2; st <= 2; st++)
            RoundRect(buf, bw, bh, cx + st * R * 0.30f, cy + R * 0.82f, R * 0.075f, R * 0.16f, R * 0.04f, 0.14f, cx + st * R * 0.30f, cy + R * 0.82f, 0.98f, 0.98f, 1.0f, 0.92f);
        RoundRect(buf, bw, bh, cx + R * 0.46f, cy + R * 1.24f, R * 0.16f, R * 0.38f, R * 0.09f, 0.14f, cx, cy, 0.86f, 0.16f, 0.20f);
        RoundRect(buf, bw, bh, cx + R * 0.49f, cy + R * 1.18f, R * 0.15f, R * 0.06f, R * 0.03f, 0.14f, cx, cy, 0.98f, 0.98f, 1.0f, 0.92f);
        RoundRect(buf, bw, bh, cx + R * 0.45f, cy + R * 1.40f, R * 0.15f, R * 0.06f, R * 0.03f, 0.14f, cx, cy, 0.98f, 0.98f, 1.0f, 0.92f);

        // Red Santa hat with white fuzzy trim & white pom-pom
        Triangle(buf, bw, bh, cx - R * 0.72f, cy - R * 0.62f, cx + R * 0.72f, cy - R * 0.62f, cx + R * 0.18f, cy - R * 1.46f,
                 0.88f, 0.14f, 0.18f);
        RoundRect(buf, bw, bh, cx, cy - R * 0.64f, R * 0.78f, R * 0.15f, R * 0.13f, 0, cx, cy, 0.97f, 0.98f, 1.0f);
        Circle(buf, bw, bh, cx + R * 0.20f, cy - R * 1.48f, MathF.Max(2.0f * s, R * 0.19f), 0.98f, 0.99f, 1.0f);
    }

    // Snowman body: three buttons and two stick arms
    static void Body(uint* buf, int bw, int bh, float cx, float cy, float B, float s)
    {
        for (int k = 0; k < 3; k++)
            Circle(buf, bw, bh, cx, cy - B * (0.35f - 0.33f * k), MathF.Max(1.0f * s, B * 0.075f), 0.08f, 0.09f, 0.12f);
        float lw = MathF.Max(1.4f * s, B * 0.085f);
        for (int sx = -1; sx <= 1; sx += 2)
        {
            Line(buf, bw, bh, cx + sx * B * 0.85f, cy - B * 0.15f, cx + sx * B * 1.75f, cy - B * 0.65f, lw, 0.44f, 0.29f, 0.16f);
            Line(buf, bw, bh, cx + sx * B * 1.4f, cy - B * 0.45f, cx + sx * B * 1.55f, cy - B * 0.85f, lw * 0.82f, 0.44f, 0.29f, 0.16f);
        }
    }

    // A string of fairy lights: a thin dark wire with colorful twinkling bulbs hanging from it
    public static void Lights(uint* buf, int bw, int bh, LightString ls, float t, float s)
    {
        for (int i = 1; i < ls.Wire.Count; i++)
        {
            var a = ls.Wire[i - 1]; var b = ls.Wire[i];
            if (a.hidden || b.hidden) continue;
            Line(buf, bw, bh, a.x * s, a.y * s, b.x * s, b.y * s, 1.2f * s, 0.12f, 0.12f, 0.12f, 0.85f);
        }
        for (int i = 0; i < ls.Bulbs.Count; i++)
        {
            var b = ls.Bulbs[i];
            if (b.Hidden) continue;
            float reveal = ls.Reveal(i, t);
            if (reveal <= 0) continue;
            float k = 0.75f + 0.25f * MathF.Sin(t * b.Speed + b.Phase);
            var (r, g, bl) = LightString.Colors[b.Color];
            Glow(buf, bw, bh, b.X * s, b.Y * s, Cfg.BulbGlow / 2 * s, 0.8f * k * reveal, r, g, bl);
            // keep the center colorful: only 20% toward white
            Glow(buf, bw, bh, b.X * s, b.Y * s, Cfg.BulbCore / 2 * s * 1.3f, (0.85f + 0.15f * k) * reveal,
                 r + (1 - r) * 0.2f, g + (1 - g) * 0.2f, bl + (1 - bl) * 0.2f);
        }
    }

    static readonly List<Snowball> drawOrder = new();

    static void HsvToRgb(float h, out float r, out float g, out float b)
    {
        h = (h % 1f + 1f) % 1f * 6f;
        int i = (int)h;
        float f = h - i;
        (r, g, b) = i switch
        {
            0 => (1f, f, 0f),
            1 => (1f - f, 1f, 0f),
            2 => (0f, 1f, f),
            3 => (0f, 1f - f, 1f),
            4 => (f, 0f, 1f),
            _ => (1f, 0f, 1f - f),
        };
    }

    static uint DimPacked(float alpha, float cr = 0.02f, float cg = 0.02f, float cb = 0.05f)
    {
        uint a = (uint)Math.Clamp(alpha * 255f, 0, 255);
        uint r = (uint)(cr * a), g = (uint)(cg * a), b = (uint)(cb * a);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    static void FillDim(uint* buf, int bw, int bh, float alpha, float cr = 0.02f, float cg = 0.02f, float cb = 0.05f)
    {
        new Span<uint>(buf, bw * bh).Fill(DimPacked(alpha, cr, cg, cb));
    }

    static uint FlashlightPixel(int x, int y, float mx, float my, float rad, float baseAlpha)
    {
        float inv = 1f / MathF.Max(1f, rad);
        float dx = (x + 0.5f - mx) * inv;
        float dy = (y + 0.5f - my) * inv;
        float d = MathF.Sqrt(dx * dx + dy * dy);
        if (d >= 1f) return ((uint)Math.Clamp(baseAlpha * 255f, 0, 255)) << 24;
        float u = d < 0.35f ? 0f : (d - 0.35f) / 0.65f;
        float a = baseAlpha * u * u * (3 - 2 * u);
        return ((uint)(a * 255f)) << 24;
    }

    static void DrawFlashlight(uint* buf, int bw, int bh, float mx, float my, float rad, float baseAlpha)
    {
        uint baseA = (uint)Math.Clamp(baseAlpha * 255f, 0, 255);
        uint dark = baseA << 24;
        new Span<uint>(buf, bw * bh).Fill(dark);
        int x0 = Math.Max(0, (int)MathF.Floor(mx - rad)), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(mx + rad));
        int y0 = Math.Max(0, (int)MathF.Floor(my - rad)), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(my + rad));
        for (int y = y0; y <= y1; y++)
        {
            uint* row = buf + (long)y * bw;
            for (int x = x0; x <= x1; x++)
                row[x] = FlashlightPixel(x, y, mx, my, rad, baseAlpha);
        }
    }

    // Clear weather animations inside open app window frames so effects only appear outside apps
    static void MaskOpenWindows(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        if (w.Order.Count == 0) return;
        bool flashlight = w.EffectiveWinLook == WindowLook.Flashlight;
        float flBase = w.DimmerOn ? MathF.Max(0.65f, w.DimmerStrength + 0.25f) : 0.62f;
        float flMx = w.MouseX * s, flMy = w.MouseY * s, flRad = 145f * s;
        uint dim = w.DimmerOn ? DimPacked(w.DimmerStrength) : 0u;

        for (int i = 0; i < w.Order.Count; i++)
        {
            var r = w.Order[i];
            int x0 = Math.Max(0, (int)MathF.Floor(r.L * s));
            int x1 = Math.Min(bw - 1, (int)MathF.Ceiling(r.R * s) - 1);
            int y0 = Math.Max(0, (int)MathF.Floor(r.T * s));
            int y1 = Math.Min(bh - 1, (int)MathF.Ceiling(r.B * s) - 1);
            if (x0 > x1 || y0 > y1) continue;
            int len = x1 - x0 + 1;
            for (int y = y0; y <= y1; y++)
            {
                uint* row = buf + (long)y * bw;
                if (flashlight)
                {
                    for (int x = x0; x <= x1; x++)
                        row[x] = FlashlightPixel(x, y, flMx, flMy, flRad, flBase);
                }
                else if (w.DimmerOn)
                {
                    new Span<uint>(row + x0, len).Fill(dim);
                }
                else
                {
                    new Span<uint>(row + x0, len).Clear();
                }
            }
        }
    }

    static void PlotBorderPx(uint* buf, int bw, int px, int py, List<Win> order, int idx, float t, bool rainbow, float s)
    {
        float lx = (px + 0.5f) / s, ly = (py + 0.5f) / s;
        for (int j = 0; j < idx; j++) if (order[j].Contains(lx, ly)) return;
        float cr, cg, cb;
        if (rainbow) HsvToRgb((lx + ly) * 0.0022f - t * 0.35f, out cr, out cg, out cb);
        else { cr = 0.48f; cg = 0.42f; cb = 0.98f; }
        Blend(buf + (long)py * bw + px, 0.78f, cr, cg, cb);
    }

    static void DrawWindowBorders(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var look = w.EffectiveWinLook;
        if (look == WindowLook.None || look == WindowLook.Flashlight) return;
        int limit = Math.Min(w.Order.Count, 8);

        if (look == WindowLook.Icicles)
        {
            for (int idx = 0; idx < limit; idx++)
            {
                var r = w.Order[idx];
                float l = r.L * s, rr = r.R * s, top = r.T * s, bot = r.B * s;
                Line(buf, bw, bh, l, top, rr, top, 2.6f * s, 0.86f, 0.94f, 1.0f, 0.72f);
                Line(buf, bw, bh, l, bot, rr, bot, 2.0f * s, 0.78f, 0.90f, 1.0f, 0.50f);
                float span = rr - l;
                if (span < 28f * s) continue;
                int count = Math.Min(36, Math.Max(4, (int)(span / (24f * s))));
                float step = span / count;
                for (int k = 0; k < count; k++)
                {
                    float ix = l + (k + 0.5f) * step;
                    if (w.IsPointInWindow(ix / s, (top - 2f) / s, 1f)) continue;
                    float h0 = MathF.Sin((idx * 97 + k * 31) * 12.9898f) * 43758.5453f;
                    float frac = h0 - MathF.Floor(h0);
                    float len = (6f + frac * 11f) * s;
                    float hw = (1.6f + frac * 1.4f) * s;
                    Triangle(buf, bw, bh, ix - hw, top, ix + hw, top, ix, top - len, 0.82f, 0.93f, 1.0f, 0.75f);
                    Line(buf, bw, bh, ix - hw * 0.25f, top, ix, top - len * 0.85f, 0.8f * s, 1.0f, 1.0f, 1.0f, 0.65f);
                }
            }
            return;
        }

        if (look == WindowLook.Frost)
        {
            for (int idx = 0; idx < limit; idx++)
            {
                var r = w.Order[idx];
                float l = r.L * s, rr = r.R * s, top = r.T * s, bot = r.B * s;
                float shimmer = 0.68f + 0.20f * MathF.Sin(w.Time * 1.8f + idx);
                Line(buf, bw, bh, l, top, rr, top, 2.4f * s, 0.84f, 0.94f, 1.0f, shimmer * 0.75f);
                Line(buf, bw, bh, l, bot, rr, bot, 2.4f * s, 0.78f, 0.90f, 1.0f, shimmer * 0.65f);
                Line(buf, bw, bh, l, top, l, bot, 2.4f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.65f);
                Line(buf, bw, bh, rr, top, rr, bot, 2.4f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.65f);
                // Frosted crystalline corner blooms outside the window frame
                Glow(buf, bw, bh, l, top, 12f * s, 0.24f * shimmer, 0.86f, 0.96f, 1.0f);
                Glow(buf, bw, bh, rr, top, 12f * s, 0.24f * shimmer, 0.86f, 0.96f, 1.0f);
                Glow(buf, bw, bh, l, bot, 12f * s, 0.22f * shimmer, 0.82f, 0.94f, 1.0f);
                Glow(buf, bw, bh, rr, bot, 12f * s, 0.22f * shimmer, 0.82f, 0.94f, 1.0f);
            }
            return;
        }

        bool rainbow = look == WindowLook.Rainbow;
        float thick = 3.2f * s;
        for (int idx = 0; idx < limit; idx++)
        {
            var r = w.Order[idx];
            int x0 = Math.Max(0, (int)MathF.Floor(r.L * s - thick));
            int x1 = Math.Min(bw - 1, (int)MathF.Ceiling(r.R * s + thick));
            int y0 = Math.Max(0, (int)MathF.Floor(r.T * s - thick));
            int y1 = Math.Min(bh - 1, (int)MathF.Ceiling(r.B * s + thick));
            int lIn = (int)MathF.Floor(r.L * s), rIn = (int)MathF.Ceiling(r.R * s);
            int tIn = (int)MathF.Floor(r.T * s), bIn = (int)MathF.Ceiling(r.B * s);

            for (int py = y0; py <= tIn; py++) for (int px = x0; px <= x1; px++) PlotBorderPx(buf, bw, px, py, w.Order, idx, w.Time, rainbow, s);
            for (int py = bIn; py <= y1; py++) for (int px = x0; px <= x1; px++) PlotBorderPx(buf, bw, px, py, w.Order, idx, w.Time, rainbow, s);
            for (int py = tIn + 1; py < bIn; py++)
            {
                for (int px = x0; px <= lIn; px++) PlotBorderPx(buf, bw, px, py, w.Order, idx, w.Time, rainbow, s);
                for (int px = rIn; px <= x1; px++) PlotBorderPx(buf, bw, px, py, w.Order, idx, w.Time, rainbow, s);
            }
        }
    }

    static void DrawRipple(uint* buf, int bw, int bh, SplashRipple rp, float s)
    {
        float u = Math.Clamp(rp.Age / rp.MaxAge, 0, 1);
        float rx = (2.5f + (rp.MaxR - 2.5f) * (1f - (1f - u) * (1f - u))) * s;
        float ry = MathF.Max(1.2f * s, rx * 0.34f);
        float cx = rp.X * s, cy = rp.Y * s;
        float alpha = (1f - u) * 0.62f;
        int x0 = Math.Max(0, (int)MathF.Floor(cx - rx - 1)), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + rx + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - ry - 1)), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + ry + 1));
        float invX = 1f / MathF.Max(1f, rx), invY = 1f / MathF.Max(1f, ry);
        for (int py = y0; py <= y1; py++)
        {
            float dy = (py + 0.5f - cy) * invY;
            uint* row = buf + (long)py * bw;
            for (int px = x0; px <= x1; px++)
            {
                float dx = (px + 0.5f - cx) * invX;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                float cov = Math.Clamp(1.3f - MathF.Abs(d - 1f) * MathF.Min(rx, ry), 0, 1);
                if (cov > 0) Blend(row + px, cov * alpha, rp.R, rp.G, rp.B);
            }
        }
    }

    static void DrawParticle(uint* buf, int bw, int bh, Flake f, float t, float s, bool lowPower = false)
    {
        float x = f.X * s, y = f.Y * s;
        if (f.IsRocket)
        {
            float tx = x - f.Vx * 0.045f * s, ty = y - f.Vy * 0.045f * s;
            Line(buf, bw, bh, x, y, tx, ty, f.Size * 0.9f * s, f.R, f.G, f.B, 0.85f);
            if (!lowPower) Glow(buf, bw, bh, x, y, f.Size * 2.8f * s, 0.72f, 1.0f, 0.95f, 0.82f);
            Circle(buf, bw, bh, x, y, f.Size * 0.75f * s, 1.0f, 1.0f, 0.96f, 0.95f);
            return;
        }
        if (f.IsSpark)
        {
            float lifeFrac = f.MaxLife > 0 ? Math.Clamp(f.Life / f.MaxLife, 0f, 1f) : 1f;
            float a = f.Alpha * lifeFrac;
            float tx = x - f.Vx * 0.025f * s, ty = y - f.Vy * 0.025f * s;
            Line(buf, bw, bh, x, y, tx, ty, f.Size * 0.85f * s, f.R, f.G, f.B, a * 0.72f);
            if (!lowPower) Glow(buf, bw, bh, x, y, f.Size * 2.2f * s, a * 0.55f, f.R, f.G, f.B);
            Circle(buf, bw, bh, x, y, f.Size * 0.65f * s, 1.0f, 0.98f, 0.92f, a);
            return;
        }
        if (f.IsSplash)
        {
            if (f.Spin >= 1.5f)
            {
                float tx = x - f.Vx * 0.032f * s, ty = y - Math.Clamp(f.Vy, 20f, 900f) * 0.032f * s;
                Line(buf, bw, bh, x, y, tx, ty, f.Size * 0.90f * s, f.R, f.G, f.B, f.Alpha * 0.72f);
                Circle(buf, bw, bh, x, y, f.Size * 0.80f * s, 0.96f, 0.98f, 1.0f, f.Alpha);
            }
            else if (f.Spin > 0.5f)
            {
                float tx = x - f.Vx * 0.025f * s, ty = y - f.Vy * 0.025f * s;
                Line(buf, bw, bh, x, y, tx, ty, f.Size * 1.05f * s, f.R, f.G, f.B, f.Alpha * 0.70f);
                Circle(buf, bw, bh, x, y, f.Size * 0.92f * s, 0.96f, 0.98f, 1.0f, f.Alpha);
            }
            else
            {
                Circle(buf, bw, bh, x, y, f.Size * s, f.R, f.G, f.B, f.Alpha);
            }
            return;
        }
        if (f.Kind == SceneKind.Snow)
        {
            if (MathF.Abs(f.ImpVx) + MathF.Abs(f.ImpVy) > 65f)
            {
                float tx = x - f.ImpVx * 0.024f * s, ty = y - f.ImpVy * 0.024f * s;
                Line(buf, bw, bh, x, y, tx, ty, f.Size * 0.9f * s, 1f, 1f, 1f, f.Alpha * 0.48f);
            }
            Disc(buf, bw, bh, x, y, f.Size * 1.1f * s, f.Alpha);
            return;
        }
        if (f.Clump && f.Kind is SceneKind.Fireworks or SceneKind.Sun or SceneKind.Aurora or SceneKind.Stars)
        {
            if (f.Kind is SceneKind.Aurora or SceneKind.Stars)
            {
                float tx = x - f.Vx * 0.032f * s, ty = y - f.Vy * 0.032f * s;
                Line(buf, bw, bh, x, y, tx, ty, f.Size * 0.85f * s, f.R, f.G, f.B, f.Alpha * 0.72f);
            }
            if (!lowPower) Glow(buf, bw, bh, x, y, f.Size * 2.1f * s, f.Alpha * 0.65f, f.R, f.G, f.B);
            Circle(buf, bw, bh, x, y, f.Size * 0.72f * s, 1f, 0.96f, 0.85f, f.Alpha);
            return;
        }
        switch (f.Kind)
        {
            case SceneKind.Rain:
            case SceneKind.Storm:
            {
                float len = f.Size * s;
                float dx = (f.Vx + f.ImpVx) / MathF.Max(20f, f.Vy + f.ImpVy) * len;
                Line(buf, bw, bh, x, y, x - dx, y - len, 1.2f * s, f.R, f.G, f.B, f.Alpha * 0.55f);
                Line(buf, bw, bh, x, y, x - dx * 0.32f, y - len * 0.32f, 1.45f * s, 0.92f, 0.97f, 1.0f, f.Alpha);
                break;
            }
            case SceneKind.Wind:
                Line(buf, bw, bh, x, y, x - f.Size * s, y - f.Size * 0.08f * s, 1.4f * s, f.R, f.G, f.B, f.Alpha);
                break;
            case SceneKind.Stars:
            case SceneKind.Aurora:
                if (f.Vx != 0)
                {
                    Line(buf, bw, bh, x, y, x - f.Vx * 0.065f * s, y - f.Vy * 0.065f * s, 2.0f * s, 1f, 0.98f, 0.88f, f.Alpha * 0.75f);
                    Glow(buf, bw, bh, x, y, 5.2f * s, f.Alpha, 1f, 0.98f, 0.85f);
                }
                else
                {
                    float tw = 0.40f + 0.60f * (0.5f + 0.5f * MathF.Sin(t * f.SwayFreq + f.Phase));
                    float rr = f.Size * s;
                    if (!lowPower) Glow(buf, bw, bh, x, y, rr * 2.0f, f.Alpha * tw * 0.55f, 0.88f, 0.92f, 1f);
                    Line(buf, bw, bh, x - rr, y, x + rr, y, 1.0f * s, 1f, 1f, 1f, f.Alpha * tw);
                    Line(buf, bw, bh, x, y - rr, x, y + rr, 1.0f * s, 1f, 1f, 1f, f.Alpha * tw);
                }
                break;
            case SceneKind.Confetti:
            {
                float sz = f.Size * s;
                float flip = 0.30f + 0.70f * MathF.Abs(MathF.Cos(f.Angle + f.Phase));
                RoundRect(buf, bw, bh, x, y, sz * 0.85f, sz * 0.38f * flip, 0.8f * s, f.Angle, x, y, f.R, f.G, f.B, f.Alpha);
                break;
            }
            case SceneKind.Leaves:
            {
                float sz = f.Size * s;
                float flutter = 0.42f + 0.58f * MathF.Abs(MathF.Cos(f.Angle * 0.75f + f.Phase));
                RoundRect(buf, bw, bh, x, y, sz * 0.92f, sz * 0.44f * flutter, sz * 0.40f * flutter, f.Angle, x, y, f.R, f.G, f.B, f.Alpha);
                float vx = MathF.Cos(f.Angle) * sz * 0.85f, vy = MathF.Sin(f.Angle) * sz * 0.85f;
                Line(buf, bw, bh, x - vx, y - vy, x + vx, y + vy, 0.9f * s, f.R * 0.55f, f.G * 0.50f, f.B * 0.45f, f.Alpha * 0.75f);
                break;
            }
            case SceneKind.Blossoms:
            {
                float flutter = 0.72f + 0.28f * MathF.Abs(MathF.Cos(f.Phase + t * 2.2f));
                float r5 = f.Size * 0.50f * flutter * s, dist = f.Size * 0.55f * s;
                for (int k = 0; k < 5; k++)
                {
                    float a = f.Angle + k * 1.256637f;
                    Circle(buf, bw, bh, x + MathF.Cos(a) * dist, y + MathF.Sin(a) * dist, r5, f.R, f.G, f.B, f.Alpha);
                }
                Circle(buf, bw, bh, x, y, MathF.Max(1.0f, f.Size * 0.24f * s), 1.0f, 0.86f, 0.36f, f.Alpha);
                break;
            }
            case SceneKind.Bubbles:
            {
                float wobble = 1.0f + 0.04f * MathF.Sin(t * 4.5f + f.Phase);
                float rad = f.Size * wobble * s;
                int x0 = Math.Max(0, (int)MathF.Floor(x - rad - 1)), x1 = Math.Min(bw - 1, (int)MathF.Ceiling(x + rad + 1));
                int y0 = Math.Max(0, (int)MathF.Floor(y - rad - 1)), y1 = Math.Min(bh - 1, (int)MathF.Ceiling(y + rad + 1));
                float rOut2 = (rad + 1.5f * s) * (rad + 1.5f * s);
                for (int py = y0; py <= y1; py++)
                {
                    float dy = py + 0.5f - y, dy2 = dy * dy;
                    uint* row = buf + (long)py * bw;
                    for (int px = x0; px <= x1; px++)
                    {
                        float dx = px + 0.5f - x, d2 = dx * dx + dy2;
                        if (d2 >= rOut2) continue;
                        float d = MathF.Sqrt(d2);
                        float rim = Math.Clamp(1.6f * s - MathF.Abs(d - rad), 0, 1);
                        if (rim > 0)
                        {
                            float irid = 0.5f + 0.5f * (dx + dy) / MathF.Max(1f, rad);
                            float cr = Math.Clamp(f.R * (1f - 0.35f * irid) + 0.35f * irid, 0, 1);
                            float cg = Math.Clamp(f.G * (0.85f + 0.15f * irid), 0, 1);
                            float cb = Math.Clamp(f.B * (1f - 0.25f * (1f - irid)), 0, 1);
                            Blend(row + px, rim * f.Alpha * 0.94f, cr, cg, cb);
                        }
                        else if (d < rad) Blend(row + px, f.Alpha * 0.07f, f.R, f.G, f.B);
                    }
                }
                Circle(buf, bw, bh, x - rad * 0.36f, y - rad * 0.36f, MathF.Max(1.2f, rad * 0.17f), 1f, 1f, 1f, f.Alpha * 0.88f);
                Circle(buf, bw, bh, x - rad * 0.15f, y - rad * 0.52f, MathF.Max(0.8f, rad * 0.09f), 1f, 1f, 1f, f.Alpha * 0.72f);
                break;
            }
            case SceneKind.Fireflies:
            {
                float pulse = 0.35f + 0.65f * (0.5f + 0.5f * MathF.Sin(t * f.SwayFreq + f.Phase));
                if (!lowPower) Glow(buf, bw, bh, x, y, f.Size * 2.8f * s, f.Alpha * pulse * 0.65f, f.R, f.G, f.B);
                Circle(buf, bw, bh, x, y, f.Size * 0.65f * s, f.R, f.G, 0.62f, f.Alpha * pulse);
                break;
            }
            default: // Sun motes
                if (lowPower) Circle(buf, bw, bh, x, y, f.Size * 0.85f * s, f.R, f.G, f.B, f.Alpha * 0.65f);
                else Glow(buf, bw, bh, x, y, f.Size * 1.6f * s, f.Alpha * 0.75f, f.R, f.G, f.B);
                break;
        }
    }

    static void DrawParticles(uint* buf, int bw, int bh, SnowWorld w, float s, bool foreground)
    {
        foreach (var f in w.Flakes)
        {
            if (f.IsSplash || f.IsCascade) continue; // drawn cleanly in front after MaskOpenWindows & Pile
            bool isFg = f.Clump || f.Layer == 2;
            if (isFg != foreground) continue;
            float pad = f.Kind is SceneKind.Stars or SceneKind.Fireflies ? f.Size * 3f : f.Size * 1.5f;
            if (w.FullScreenSnowOn || !w.IsPointInWindow(f.X, f.Y, pad)) DrawParticle(buf, bw, bh, f, w.Time, s, w.PowerSaving);
        }
    }

    static void DrawSplashes(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        foreach (var f in w.Flakes)
        {
            if (!f.IsSplash && !f.IsCascade) continue;
            var fg = w.GroundFor(f.X, f.Y);
            bool gTb = fg != null && fg.IsTaskbar;
            float tbPlume = gTb ? fg.TopY - MathF.Max(18f, fg.WaterMaxH + 8f) : float.MaxValue;
            bool onTaskbarLip = gTb && (f.Spin < 1.5f ? f.Y >= tbPlume : f.Y >= fg.TopY - 8f);
            if (f.IsCascade || onTaskbarLip || !w.IsPointInWindow(f.X, f.Y, 0.5f))
                DrawParticle(buf, bw, bh, f, w.Time, s, w.PowerSaving);
        }
    }

    public static void World(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        if (w.EffectiveWinLook == WindowLook.Flashlight)
            DrawFlashlight(buf, bw, bh, w.MouseX * s, w.MouseY * s, 145f * s, w.DimmerOn ? MathF.Max(0.65f, w.DimmerStrength + 0.25f) : 0.62f);
        else if (w.DimmerOn)
            FillDim(buf, bw, bh, w.DimmerStrength);
        else
            new Span<uint>(buf, bw * bh).Clear();

        var eff = w.EffectiveScene;
        bool hasAnyWeather = w.MixMode ? w.MixCount > 0 : eff != SceneKind.Off;
        if (w.EffectiveDayTintOn && hasAnyWeather)
        {
            bool warmTint = w.HasWeather(SceneKind.Sun) || w.HasWeather(SceneKind.Leaves);
            bool nightTint = w.HasWeather(SceneKind.Stars) || w.HasWeather(SceneKind.Aurora);
            float dr = warmTint ? 1.0f : 0.96f;
            float dg = warmTint ? 0.62f : 0.54f;
            float db = warmTint ? 0.22f : 0.36f;
            float da = (nightTint && !warmTint) ? 0.045f : 0.085f;
            for (int i = 0; i < bw * bh; i++) Blend(buf + i, da, dr, dg, db);
        }
        if (w.EffectiveSkyEffectsOn && hasAnyWeather) DrawSkyEffects(buf, bw, bh, w, s, eff);
        if (w.EffectiveSkyEffectsOn && w.HasWeather(SceneKind.Sun))
        {
            float sx = bw * 0.90f;
            bool cloudySun = w.HasWeather(SceneKind.Storm) || w.HasWeather(SceneKind.Rain);
            float sunMul = cloudySun ? 0.72f : 1.0f;
            float rayPulse = (0.85f + 0.15f * MathF.Sin(w.Time * 0.8f)) * sunMul;
            Line(buf, bw, bh, sx, 0, sx - 280f * s, 260f * s, 44f * s, 1.0f, 0.90f, 0.55f, 0.055f * rayPulse);
            Line(buf, bw, bh, sx, 0, sx - 170f * s, 310f * s, 32f * s, 1.0f, 0.92f, 0.62f, 0.065f * rayPulse);
            Line(buf, bw, bh, sx, 0, sx - 55f * s, 290f * s, 26f * s, 1.0f, 0.92f, 0.62f, 0.050f * rayPulse);
            Glow(buf, bw, bh, sx, 0, 175f * s, 0.30f * sunMul, 1.0f, 0.86f, 0.42f);
            Glow(buf, bw, bh, sx, 0, 80f * s, 0.42f * sunMul, 1.0f, 0.94f, 0.68f);
        }
        if (w.StormFlash > 0.01f)
        {
            float lx = bw * w.StormBoltX;
            Glow(buf, bw, bh, lx, bh * 0.06f, bw * 0.95f, w.StormFlash * 0.38f, 0.82f, 0.90f, 1.0f);
            Glow(buf, bw, bh, lx, bh * 0.12f, 280f * s, w.StormFlash * 0.42f, 0.88f, 0.94f, 1.0f);
            if (w.StormFlash > 0.38f)
            {
                float a = MathF.Min(1f, (w.StormFlash - 0.38f) * 1.7f);
                int seed = w.StormBoltSeed * 7919;
                float cx = lx, cy = 0f;
                for (int seg = 0; seg < 6; seg++)
                {
                    float h0 = MathF.Sin((seed + seg * 37) * 12.9898f) * 43758.5453f;
                    float jx = (h0 - MathF.Floor(h0) - 0.5f) * 115f * s;
                    float ny = cy + (58f + (seg % 2) * 18f) * s;
                    float nx = Math.Clamp(cx + jx, 20f * s, bw - 20f * s);
                    float th = (3.2f - seg * 0.35f) * s;
                    Line(buf, bw, bh, cx, cy, nx, ny, th * 2.8f, 0.68f, 0.82f, 1.0f, a * 0.30f);
                    Line(buf, bw, bh, cx, cy, nx, ny, th, 0.94f, 0.98f, 1.0f, a);
                    if (seg is 1 or 2 or 3)
                    {
                        float dir = (seg % 2 == 0) ? 1f : -1f;
                        float bx1 = nx + dir * (48f + seg * 12f) * s, by1 = ny + 68f * s;
                        float bx2 = bx1 + dir * 38f * s, by2 = by1 + 64f * s;
                        Line(buf, bw, bh, nx, ny, bx1, by1, th * 1.6f, 0.72f, 0.86f, 1.0f, a * 0.25f);
                        Line(buf, bw, bh, nx, ny, bx1, by1, th * 0.58f, 0.90f, 0.96f, 1.0f, a * 0.75f);
                        Line(buf, bw, bh, bx1, by1, bx2, by2, th * 0.38f, 0.88f, 0.94f, 1.0f, a * 0.50f);
                    }
                    cx = nx; cy = ny;
                }
            }
        }

        if (!w.FullScreenSnowOn)
        {
            DrawParticles(buf, bw, bh, w, s, foreground: false);
            DrawParticles(buf, bw, bh, w, s, foreground: true);
        }
        if (w.EffectiveBuddiesOn) DrawBuddies(buf, bw, bh, w, s, flying: true);

        // Desktop layer (snowbank, snowmen, trees, gulail, campfire, gifts, bells) sits cleanly behind open windows
        bool warmSun = w.HasWeather(SceneKind.Sun);
        for (int gi = 0; gi < w.Grounds.Count; gi++) Pile(buf, bw, bh, w.Grounds[gi], w.Time, s, w.StormFlash, warmSun);
        if (w.EffectiveCampfireOn && (w.HasWeather(SceneKind.Snow) || w.HasWeather(SceneKind.Stars) || w.HasWeather(SceneKind.Aurora) || w.HasWeather(SceneKind.Fireflies) || w.HasWeather(SceneKind.Leaves)))
            DrawCampfire(buf, bw, bh, w, s);
        if (w.EffectiveFestivePropsOn) DrawChristmasTree(buf, bw, bh, w, s);
        var snapTgt = w.DraggedSnowmanSnapTarget();
        if (snapTgt != null)
        {
            float sx = snapTgt.X * s, sy = (snapTgt.Y - snapTgt.R * 1.15f) * s;
            Glow(buf, bw, bh, sx, sy, snapTgt.R * 1.3f * s, 0.45f, 0.62f, 0.88f, 1.0f);
        }
        drawOrder.Clear();
        foreach (var b in w.Balls) if (!b.Hidden && !b.Dragging) drawOrder.Add(b);
        drawOrder.Sort((a, b) => b.Y.CompareTo(a.Y));
        foreach (var b in drawOrder) Ball(buf, bw, bh, b, s, w.PowerSaving, false);
        if (w.EffectiveFestivePropsOn) { DrawParachuteGifts(buf, bw, bh, w, s); DrawHangingBells(buf, bw, bh, w, s); }
        if (w.EffectiveSlingshotOn) DrawSlingshot(buf, bw, bh, w, s);
        DrawSlingShots(buf, bw, bh, w, s);
        if (w.EffectiveToyBallOn) DrawToyBall(buf, bw, bh, w, s);

        MaskOpenWindows(buf, bw, bh, w, s);

        if (w.FullScreenSnowOn)
        {
            DrawParticles(buf, bw, bh, w, s, foreground: false);
            DrawParticles(buf, bw, bh, w, s, foreground: true);
        }
        DrawWindowBorders(buf, bw, bh, w, s);
        foreach (var p in w.Piles.Values) if (!p.HangDown) Pile(buf, bw, bh, p, w.Time, s, w.StormFlash, warmSun);
        if (!w.PowerSaving) DrawSplashes(buf, bw, bh, w, s);
        if (!w.PowerSaving && w.FootprintsOn) DrawFootprints(buf, bw, bh, w, s);
        if (w.EffectiveFestivePropsOn && (w.HasWeather(SceneKind.Snow) || w.HasWeather(SceneKind.Storm) || w.HasWeather(SceneKind.Aurora)))
            DrawScreenFrost(buf, bw, bh, w, s);
        if (!w.PowerSaving) foreach (var rp in w.Ripples) DrawRipple(buf, bw, bh, rp, s);
        if (w.EffectiveLightsOn) foreach (var ls in w.Lights.Values) Lights(buf, bw, bh, ls, w.Time, s);
        foreach (var b in w.Balls) if (b.Dragging) Ball(buf, bw, bh, b, s, w.PowerSaving, b.Decor == 0 && snapTgt != null);
        if (w.EffectiveCraneOn) Crane(buf, bw, bh, w, s);
        if (w.EffectiveBuddiesOn) DrawBuddies(buf, bw, bh, w, s, flying: false);
        if (!w.PowerSaving) DrawShots(buf, bw, bh, w, s);
        if (!w.PowerSaving && w.BuddyEmotesOn) DrawEmotes(buf, bw, bh, w, s);
    }

    static void DrawShots(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        for (int i = 0; i < w.Shots.Count; i++)
        {
            var sh = w.Shots[i];
            float a = Math.Clamp(1f - (sh.Age / MathF.Max(0.1f, sh.MaxAge)) * 0.40f, 0f, 1f);
            float sx = sh.X * s, sy = sh.Y * s, sr = sh.Size * s;
            if (sh.Kind == 0)
            {
                Circle(buf, bw, bh, sx, sy, sr + 1.1f * s, 0.65f, 0.85f, 1.0f, a * 0.72f);
                Circle(buf, bw, bh, sx, sy, sr, sh.R, sh.G, sh.B, a);
            }
            else
            {
                Glow(buf, bw, bh, sx, sy, sr * 2.2f, a * 0.55f, sh.R, sh.G, sh.B);
                RoundRect(buf, bw, bh, sx, sy, sr * 0.9f, sr * 0.48f, 0.6f * s, sh.Age * 7f, sx, sy, sh.R, sh.G, sh.B, a);
            }
        }
    }

    static void DrawAuroraCurtain(uint* buf, int bw, int bh, SnowWorld w, float s,
                                  float baseYRatio, float curtHeightLog, float speed, float phaseOff, float strength)
    {
        int xStep = Math.Max(1, (int)MathF.Round(2f * s));
        float t = w.Time * speed + phaseOff;
        float baseY = bh * baseYRatio;
        float hMax = curtHeightLog * s;
        for (int px = 0; px < bw; px += xStep)
        {
            float lx = (px + 0.5f) / s;
            float spine = baseY
                + (MathF.Sin(lx * 0.0042f + t * 0.55f) * 34f
                + MathF.Sin(lx * 0.0105f - t * 0.82f) * 18f
                + MathF.Cos(lx * 0.0021f + t * 0.30f) * 24f) * s;
            float fold = MathF.Sin(lx * 0.019f + MathF.Sin(lx * 0.004f + t * 0.45f) * 2.6f - t * 0.72f);
            float rayFine = MathF.Pow(0.5f + 0.5f * MathF.Sin(lx * 0.068f + fold * 1.9f - t * 1.25f), 2.0f);
            float swell = 0.28f + 0.72f * MathF.Pow(0.5f + 0.5f * MathF.Sin(lx * 0.0033f - t * 0.42f + phaseOff), 1.5f);
            float colIntensity = strength * swell * (0.42f + 0.58f * rayFine);
            float localH = hMax * (0.72f + 0.38f * (0.5f + 0.5f * fold));
            int yBot = Math.Min(bh - 1, (int)MathF.Floor(spine));
            int yTop = Math.Max(0, (int)MathF.Ceiling(spine - localH));
            if (yBot <= yTop) continue;
            float invH = 1f / MathF.Max(1f, yBot - yTop);
            for (int py = yTop; py <= yBot; py++)
            {
                float u = (yBot - py) * invH; // 0 at bright bottom edge -> 1 fading out at top
                float vEnv = u < 0.13f ? (u / 0.13f) : MathF.Pow(1f - (u - 0.13f) / 0.87f, 1.75f);
                float a = colIntensity * vEnv * 0.46f;
                if (a <= 0.006f) continue;

                // Crisp emerald bottom rim -> luminous cyan/teal -> soft violet/magenta crown
                float r, g, b;
                if (u < 0.30f)
                {
                    float m = u / 0.30f;
                    r = 0.16f + 0.02f * m;
                    g = 1.00f - 0.12f * m;
                    b = 0.48f + 0.32f * m;
                }
                else if (u < 0.66f)
                {
                    float m = (u - 0.30f) / 0.36f;
                    r = 0.18f + 0.42f * m;
                    g = 0.88f - 0.56f * m;
                    b = 0.80f + 0.16f * m;
                }
                else
                {
                    float m = (u - 0.66f) / 0.34f;
                    r = 0.60f + 0.28f * m;
                    g = 0.32f - 0.14f * m;
                    b = 0.96f - 0.24f * m;
                }

                uint* row = buf + (long)py * bw + px;
                int xEnd = Math.Min(xStep, bw - px);
                for (int dx = 0; dx < xEnd; dx++) Blend(row + dx, a, r, g, b);
            }
        }
    }

    static void DrawCloud(uint* buf, int bw, int bh, float cx, float cy, float scaleW, float s,
                          float rTop, float gTop, float bTop, float rBot, float gBot, float bBot, float maxAlpha, float seed)
    {
        float rx = 76f * scaleW * s;
        float topH = 44f * scaleW * s;
        float botH = 14f * scaleW * s;
        int x0 = Math.Max(0, (int)MathF.Floor(cx - rx));
        int x1 = Math.Min(bw - 1, (int)MathF.Ceiling(cx + rx));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - topH));
        int y1 = Math.Min(bh - 1, (int)MathF.Ceiling(cy + botH));
        if (x0 >= x1 || y0 >= y1) return;

        // 5 soft cumulus lobes unified via minimum normalized distance (zero overlapping circle seams)
        Span<float> lx = stackalloc float[5] { -0.48f, -0.22f, 0.04f, 0.30f, 0.54f };
        Span<float> ly = stackalloc float[5] { -0.02f, -0.24f, -0.34f, -0.20f, -0.02f };
        Span<float> lr = stackalloc float[5] {  0.34f,  0.42f,  0.48f,  0.40f,  0.30f };
        float totalH = topH + botH;

        for (int py = y0; py <= y1; py++)
        {
            float ny = (py + 0.5f - cy) / (topH * 1.15f);
            float baseCut = Math.Clamp((cy + botH - (py + 0.5f)) / MathF.Max(1f, botH * 1.35f), 0f, 1f);
            float lit = Math.Clamp((cy + botH - py) / MathF.Max(1f, totalH), 0f, 1f);
            float cr = rBot + (rTop - rBot) * lit;
            float cg = gBot + (gTop - gBot) * lit;
            float cb = bBot + (bTop - bBot) * lit;
            uint* row = buf + (long)py * bw;

            for (int px = x0; px <= x1; px++)
            {
                float nx = (px + 0.5f - cx) / rx;
                float minD = 9f;
                for (int k = 0; k < 5; k++)
                {
                    float dx = (nx - lx[k]) / (lr[k] * 1.15f);
                    float dy = (ny - ly[k]) / (lr[k] * 0.92f);
                    float d = dx * dx + dy * dy;
                    if (d < minD) minD = d;
                }
                if (minD >= 1.15f) continue;

                // Subtle wispy edge breakup
                float wisp = 0.09f * MathF.Sin((px + seed * 37f) * 0.055f / MathF.Max(0.5f, s))
                                   * MathF.Cos((py + seed * 19f) * 0.075f / MathF.Max(0.5f, s));
                float u = Math.Clamp((1.05f - MathF.Sqrt(minD) + wisp) * 1.55f, 0f, 1f);
                if (u <= 0.005f) continue;

                float soft = u * u * (3f - 2f * u);
                float a = maxAlpha * soft * baseCut;
                if (a > 0.004f) Blend(row + px, a, cr, cg, cb);
            }
        }
    }

    static void DrawSkyEffects(uint* buf, int bw, int bh, SnowWorld w, float s, SceneKind eff)
    {
        // Aurora Borealis flowing vertical-ray Northern Lights curtains
        if (w.HasWeather(SceneKind.Aurora) || (w.HasWeather(SceneKind.Stars) && ((int)(w.Time / 45f) % 2 == 1)))
        {
            float tierBoost = w.IntensityTier == 2 ? 1.25f : (w.IntensityTier == 0 ? 0.82f : 1.04f);
            float intensity = (w.HasWeather(SceneKind.Aurora) ? 1.0f : 0.48f) * tierBoost;
            DrawAuroraCurtain(buf, bw, bh, w, s, 0.24f, 165f, 0.52f, 0.0f, intensity * 0.82f);
            DrawAuroraCurtain(buf, bw, bh, w, s, 0.31f, 135f, 0.75f, 2.3f, intensity * 1.00f);
        }

        // Translucent flowing silver-blue wind gust ribbons in Wind (intensified when Storm/Snow/Leaves join Wind!)
        if (w.HasWeather(SceneKind.Wind) || (w.HasWeather(SceneKind.Storm) && (w.HasWeather(SceneKind.Snow) || w.HasWeather(SceneKind.Rain) || w.HasWeather(SceneKind.Leaves) || w.HasWeather(SceneKind.Blossoms))))
        {
            int ribbonCount = w.HasWeather(SceneKind.Wind) && w.HasWeather(SceneKind.Storm) ? 5 : (w.HasWeather(SceneKind.Wind) ? 3 : 2);
            float galeMul = w.HasWeather(SceneKind.Storm) ? 1.45f : 1.0f;
            float rAlpha = w.HasWeather(SceneKind.Wind) ? 0.22f : 0.14f;
            for (int r = 0; r < ribbonCount; r++)
            {
                float span = w.W + 360f;
                float rx = (((w.Time * (150f + r * 42f) * galeMul + r * 390f) % span) - 180f) * s;
                float ry = (88f + r * 72f + MathF.Sin(w.Time * 1.8f + r * 1.7f) * 18f) * s;
                float prevX = rx - 140f * s, prevY = ry + MathF.Sin(w.Time * 2.2f + r) * 10f * s;
                for (int seg = 1; seg <= 6; seg++)
                {
                    float u = seg / 6f;
                    float nx = prevX + 42f * s;
                    float ny = ry + MathF.Sin(u * MathF.PI * 2f + w.Time * 3.0f * galeMul + r) * 9f * s;
                    if (!w.IsPointInWindow(nx / s, ny / s, 6f))
                        Line(buf, bw, bh, prevX, prevY, nx, ny, (2.2f - u * 1.1f) * s, 0.84f, 0.93f, 1.0f, rAlpha);
                    prevX = nx; prevY = ny;
                }
            }
        }

        // Warm golden sunlit lens-flare bokeh orbs (+ gentle sunshower rainbow arc when Sun meets Rain/Bubbles)
        if (w.HasWeather(SceneKind.Sun))
        {
            float sx = bw * 0.90f;
            for (int k = 1; k <= 3; k++)
            {
                float bx = sx - k * 105f * s + MathF.Sin(w.Time * 0.7f + k) * 14f * s;
                float by = k * 82f * s + MathF.Cos(w.Time * 0.6f + k) * 10f * s;
                if (!w.IsPointInWindow(bx / s, by / s, 20f))
                    Glow(buf, bw, bh, bx, by, (26f + k * 7f) * s, 0.14f, 1.0f, 0.88f, 0.44f);
            }
            if (w.HasWeather(SceneKind.Rain) || w.HasWeather(SceneKind.Bubbles))
            {
                float cx = bw * 0.74f, cy = 225f * s, rxBase = 170f * s;
                (float r, float g, float b)[] bands =
                {
                    (1.0f, 0.36f, 0.36f), (1.0f, 0.68f, 0.28f), (0.98f, 0.92f, 0.34f),
                    (0.42f, 0.92f, 0.52f), (0.38f, 0.76f, 1.0f), (0.68f, 0.50f, 0.98f)
                };
                for (int bi = 0; bi < bands.Length; bi++)
                {
                    float rBand = rxBase - bi * 5.2f * s;
                    for (int seg = 0; seg < 10; seg++)
                    {
                        float a0 = MathF.PI * (1.08f + seg * 0.082f);
                        float a1 = MathF.PI * (1.08f + (seg + 1) * 0.082f);
                        float x0 = cx + MathF.Cos(a0) * rBand, y0 = cy + MathF.Sin(a0) * rBand * 0.68f;
                        float x1 = cx + MathF.Cos(a1) * rBand, y1 = cy + MathF.Sin(a1) * rBand * 0.68f;
                        if (!w.IsPointInWindow((x0 + x1) * 0.5f / s, (y0 + y1) * 0.5f / s, 12f))
                            Line(buf, bw, bh, x0, y0, x1, y1, 4.8f * s, bands[bi].r, bands[bi].g, bands[bi].b, 0.11f);
                    }
                }
            }
        }

        // Crescent moon on night scenes (shifted gently left if Sun is also mixed)
        if (w.HasWeather(SceneKind.Stars) || w.HasWeather(SceneKind.Fireflies) || w.HasWeather(SceneKind.Aurora))
        {
            float mx = bw * (w.HasWeather(SceneKind.Sun) ? 0.72f : 0.86f), my = 86f * s, mr = 24f * s;
            if (!w.IsPointInWindow(mx / s, my / s, 28f))
            {
                Glow(buf, bw, bh, mx, my, mr * 3.2f, 0.24f, 0.96f, 0.94f, 0.78f);
                Circle(buf, bw, bh, mx, my, mr, 0.99f, 0.96f, 0.84f, 0.92f);
                Circle(buf, bw, bh, mx - mr * 0.36f, my - mr * 0.16f, mr * 0.84f, 0.06f, 0.08f, 0.14f, 0.88f);
            }
        }

        // Soft shaded volumetric drifting clouds in Rain / Storm / Snow / Wind
        if (w.HasWeather(SceneKind.Rain) || w.HasWeather(SceneKind.Storm) || w.HasWeather(SceneKind.Snow) || w.HasWeather(SceneKind.Wind))
        {
            bool storm = w.HasWeather(SceneKind.Storm), rain = w.HasWeather(SceneKind.Rain);
            bool wind = w.HasWeather(SceneKind.Wind), sunMix = w.HasWeather(SceneKind.Sun);
            float flashBoost = storm ? w.StormFlash * 0.42f : 0f;
            float warmRim = sunMix ? 0.14f : 0f;
            float rTop = (storm ? 0.34f : (rain ? 0.54f : 0.94f)) + flashBoost * 0.55f + warmRim;
            float gTop = (storm ? 0.39f : (rain ? 0.60f : 0.96f)) + flashBoost * 0.65f + warmRim * 0.72f;
            float bTop = (storm ? 0.48f : (rain ? 0.70f : 1.00f)) + flashBoost * 0.80f;
            float rBot = (storm ? 0.16f : (rain ? 0.28f : 0.64f)) + flashBoost * 0.30f + warmRim * 0.35f;
            float gBot = (storm ? 0.20f : (rain ? 0.33f : 0.70f)) + flashBoost * 0.35f + warmRim * 0.20f;
            float bBot = (storm ? 0.27f : (rain ? 0.42f : 0.80f)) + flashBoost * 0.45f;
            float ca = storm ? 0.52f : (rain ? 0.40f : 0.32f);
            float windMul = wind && storm ? 2.45f : (wind ? 2.1f : (storm ? 1.45f : 1.0f));

            for (int c = 0; c < 5; c++)
            {
                float sc = 0.80f + (c % 3) * 0.28f;
                float spd = (8f + c * 3.2f) * windMul;
                float span = w.W + 320f;
                float cx = (((w.Time * spd + c * (span / 5f)) % span) - 160f) * s;
                float cy = (48f + (c % 2) * 34f + MathF.Sin(w.Time * 0.35f + c) * 5f) * s;
                DrawCloud(buf, bw, bh, cx, cy, sc, s,
                          Math.Min(1f, rTop), Math.Min(1f, gTop), Math.Min(1f, bTop),
                          Math.Min(1f, rBot), Math.Min(1f, gBot), Math.Min(1f, bBot), ca, c + 1);
            }
        }

        // Santa sleigh + two leaping reindeer (matches reel)
        if ((w.HasWeather(SceneKind.Snow) || (w.EffectiveFestivePropsOn && (w.HasWeather(SceneKind.Stars) || w.HasWeather(SceneKind.Aurora))))
            && w.SleighX > -95f && w.SleighX < w.W + 120f)
        {
            float sx = w.SleighX * s, sy = (92f + 12f * MathF.Sin(w.Time * 2.1f)) * s;
            if (w.FullScreenSnowOn || !w.IsPointInWindow(sx / s, sy / s, 36f))
            {
                if (!w.PowerSaving) Glow(buf, bw, bh, sx + 10f * s, sy, 42f * s, 0.22f, 1.0f, 0.84f, 0.42f);
                // Gold sled runners & red sleigh body
                Line(buf, bw, bh, sx - 20f * s, sy + 8f * s, sx + 16f * s, sy + 8f * s, 2.4f * s, 0.94f, 0.74f, 0.24f);
                Line(buf, bw, bh, sx + 16f * s, sy + 8f * s, sx + 21f * s, sy + 3f * s, 2.2f * s, 0.94f, 0.74f, 0.24f);
                RoundRect(buf, bw, bh, sx - 2f * s, sy + 1f * s, 14f * s, 6f * s, 2.5f * s, 0, sx, sy, 0.86f, 0.14f, 0.18f);
                // Santa + white beard & hat
                Circle(buf, bw, bh, sx - 3f * s, sy - 7f * s, 4.4f * s, 0.90f, 0.16f, 0.20f);
                Circle(buf, bw, bh, sx - 2f * s, sy - 11f * s, 2.5f * s, 0.98f, 0.86f, 0.76f);
                Triangle(buf, bw, bh, sx - 6f * s, sy - 12f * s, sx + 2f * s, sy - 12f * s, sx - 4f * s, sy - 18f * s, 0.90f, 0.14f, 0.18f);
                Circle(buf, bw, bh, sx - 4f * s, sy - 18f * s, 1.3f * s, 1f, 1f, 1f);
                // Reins + 2 leaping reindeer
                for (int ri = 0; ri < 2; ri++)
                {
                    float rx = sx + (32f + ri * 22f) * s;
                    float ry = sy + MathF.Sin(w.Time * 6.5f + ri * 1.4f) * 3.2f * s;
                    Line(buf, bw, bh, sx + 12f * s, sy, rx - 5f * s, ry - 1f * s, 1.0f * s, 0.96f, 0.84f, 0.44f, 0.75f);
                    RoundRect(buf, bw, bh, rx, ry, 7f * s, 3.4f * s, 2.2f * s, 0, rx, ry, 0.58f, 0.36f, 0.20f);
                    Circle(buf, bw, bh, rx + 7.5f * s, ry - 4.5f * s, 2.7f * s, 0.58f, 0.36f, 0.20f);
                    Line(buf, bw, bh, rx + 6f * s, ry - 7f * s, rx + 4f * s, ry - 11f * s, 1.0f * s, 0.42f, 0.26f, 0.14f);
                    if (ri == 1)
                    {
                        Glow(buf, bw, bh, rx + 10.2f * s, ry - 4.5f * s, 6.2f * s, 0.90f, 1.0f, 0.18f, 0.18f);
                        Circle(buf, bw, bh, rx + 10.2f * s, ry - 4.5f * s, 1.5f * s, 1.0f, 0.22f, 0.22f);
                    }
                }
            }
        }

        // Comet streak in Stars / Aurora
        if (w.CometLife > 0.01f)
        {
            float cx = w.CometX * s, cy = w.CometY * s;
            if (!w.IsPointInWindow(cx / s, cy / s, 18f))
            {
                float tx = cx - w.CometVx * 0.14f * s, ty = cy - w.CometVy * 0.14f * s;
                Line(buf, bw, bh, cx, cy, tx, ty, 3.2f * s, 0.56f, 0.86f, 1.0f, 0.65f);
                Glow(buf, bw, bh, cx, cy, 11f * s, 0.82f, 0.82f, 0.96f, 1.0f);
                Circle(buf, bw, bh, cx, cy, 2.6f * s, 1.0f, 1.0f, 1.0f);
            }
        }
    }

    static void DrawFootprints(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        for (int i = 0; i < w.Footprints.Count; i++)
        {
            var fp = w.Footprints[i];
            float a = Math.Clamp(1f - fp.Age / MathF.Max(0.1f, fp.MaxAge), 0f, 1f) * 0.42f;
            float fx = fp.X * s, fy = (fp.Y - 1.2f) * s;
            Circle(buf, bw, bh, fx, fy, 1.8f * s, 0.62f, 0.78f, 0.94f, a);
        }
    }

    static void DrawCampfire(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var cg = w.GroundForX(w.CampfireX);
        if (cg == null) return;
        float fireSnow = w.FullScreenSnowOn ? w.GroundSnowAt(w.CampfireX) : 0f;
        float cx = w.CampfireX * s, cy = (cg.TopY - fireSnow) * s;
        if (!w.FullScreenSnowOn && w.IsPointInWindow(w.CampfireX, cg.TopY - 8f, 12f)) return;
        float flick = 0.85f + 0.15f * MathF.Sin(w.Time * 11.5f);
        float sway = MathF.Sin(w.Time * 7.2f) * 2.2f * s;
        // Warm glow & flickering flames
        Glow(buf, bw, bh, cx, cy - 12f * s, 54f * s * flick, 0.36f * flick, 1.0f, 0.54f, 0.14f);
        Triangle(buf, bw, bh, cx - 7f * s, cy - 3f * s, cx + sway, cy - (21f + 4f * flick) * s, cx + 7f * s, cy - 3f * s, 1.0f, 0.38f, 0.08f, 0.92f);
        Triangle(buf, bw, bh, cx - 4.2f * s, cy - 3f * s, cx + sway * 0.6f, cy - (15f + 3f * flick) * s, cx + 4.2f * s, cy - 3f * s, 1.0f, 0.82f, 0.22f, 0.95f);
        // Logs & stones
        Line(buf, bw, bh, cx - 9f * s, cy - 1.5f * s, cx + 8f * s, cy - 4.2f * s, 2.8f * s, 0.38f, 0.22f, 0.12f);
        Line(buf, bw, bh, cx - 8f * s, cy - 4.2f * s, cx + 9f * s, cy - 1.5f * s, 2.8f * s, 0.30f, 0.17f, 0.09f);
        Circle(buf, bw, bh, cx - 10f * s, cy - 1.2f * s, 2.4f * s, 0.44f, 0.46f, 0.52f);
        Circle(buf, bw, bh, cx, cy - 0.8f * s, 2.6f * s, 0.50f, 0.52f, 0.58f);
        Circle(buf, bw, bh, cx + 10f * s, cy - 1.2f * s, 2.4f * s, 0.44f, 0.46f, 0.52f);
    }

    static void DrawToyBall(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var tb = w.Ball;
        if (w.IsPointInWindow(tb.X, tb.Y, tb.R * 0.8f)) return;
        float bx = tb.X * s, by = tb.Y * s, rad = tb.R * s;
        Circle(buf, bw, bh, bx, by, rad, 0.96f, 0.24f, 0.28f);
        Circle(buf, bw, bh, bx + MathF.Cos(tb.Rot) * rad * 0.36f, by + MathF.Sin(tb.Rot) * rad * 0.36f, rad * 0.44f, 1.0f, 0.86f, 0.20f);
        Circle(buf, bw, bh, bx - rad * 0.30f, by - rad * 0.32f, rad * 0.24f, 1.0f, 1.0f, 1.0f, 0.72f);
    }

    static void DrawSlingshot(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        if (!w.SlingAnchor(out float axLog, out float ayLog, out float baseLog)) return;
        float tilt = w.SlingTilt;
        float sn = MathF.Sin(tilt), cs = MathF.Cos(tilt);
        (float x, float y) RotPt(float lx, float ly) => ((axLog + (lx * cs - ly * sn)) * s, (baseLog + (lx * sn + ly * cs)) * s);

        var (bx, by) = RotPt(0f, 0f);
        var (jx, jy) = RotPt(0f, -30f);
        var (lx, ly) = RotPt(-16f, -54f);
        var (rx, ry) = RotPt(16f, -54f);

        // Soft ground shadow
        RoundRect(buf, bw, bh, bx, by + 1f * s, 14f * s, 3.2f * s, 3.2f * s, 0, bx, by, 0.08f, 0.14f, 0.26f, 0.28f);

        // Warm wooden Y-fork frame + highlight
        float woodW = 7.4f * s, forkW = 6.0f * s;
        Line(buf, bw, bh, bx, by - 2f * s, jx, jy, woodW, 0.56f, 0.32f, 0.16f);
        Line(buf, bw, bh, jx, jy, lx, ly, forkW, 0.58f, 0.34f, 0.17f);
        Line(buf, bw, bh, jx, jy, rx, ry, forkW, 0.58f, 0.34f, 0.17f);
        Line(buf, bw, bh, bx - 1.2f * s, by - 4f * s, jx - 1.2f * s, jy, 2.0f * s, 0.74f, 0.48f, 0.26f, 0.75f);

        // Red-and-white striped handle wrap (matching the reel's gulail)
        for (int k = 0; k < 4; k++)
        {
            var (wx, wy) = RotPt(0f, -8f - k * 5.2f);
            bool white = k % 2 == 1;
            RoundRect(buf, bw, bh, wx, wy, 4.4f * s, 2.3f * s, 1.4f * s, tilt, wx, wy,
                      white ? 0.98f : 0.88f, white ? 0.98f : 0.16f, white ? 1.0f : 0.20f);
        }

        // Elastic pouch position + vibration when released
        float vib = MathF.Sin(w.SlingBandTime) * w.SlingBandVib * 9.5f;
        float px = (axLog + w.SlingPullX) * s;
        float py = (ayLog + w.SlingPullY + vib) * s;

        // Parabolic aim trajectory preview dots while pulling
        if (w.SlingDragging)
        {
            float pullLen = MathF.Sqrt(w.SlingPullX * w.SlingPullX + w.SlingPullY * w.SlingPullY);
            if (pullLen >= 14f)
            {
                float vx = -w.SlingPullX * 11.4f, vy = -w.SlingPullY * 11.4f;
                float g = Cfg.Gravity * 0.68f;
                for (int d = 1; d <= 14; d++)
                {
                    float dtDot = d * 0.048f;
                    float dx = (axLog + w.SlingPullX + vx * dtDot) * s;
                    float dy = (ayLog + w.SlingPullY + vy * dtDot + 0.5f * g * dtDot * dtDot) * s;
                    if (dx < 0 || dx >= bw || dy < 0 || dy >= bh) break;
                    float da = (1f - d / 15f) * 0.86f;
                    float dr = (3.4f - d * 0.13f) * s;
                    if (!w.PowerSaving) Glow(buf, bw, bh, dx, dy, dr * 2.1f, da * 0.42f, 0.70f, 0.90f, 1.0f);
                    Circle(buf, bw, bh, dx, dy, dr, 0.96f, 0.99f, 1.0f, da);
                }
            }
        }

        // Pinkish-red elastic bands from both fork tips to pouch
        float bandW = w.SlingDragging ? 2.4f * s : 3.0f * s;
        Line(buf, bw, bh, lx, ly, px, py, bandW, 0.95f, 0.32f, 0.42f, 0.96f);
        Line(buf, bw, bh, rx, ry, px, py, bandW, 0.95f, 0.32f, 0.42f, 0.96f);
        Circle(buf, bw, bh, lx, ly, 3.2f * s, 0.86f, 0.22f, 0.30f);
        Circle(buf, bw, bh, rx, ry, 3.2f * s, 0.86f, 0.22f, 0.30f);

        // Leather pouch + reloading snowball
        float aimAng = MathF.Atan2(py - ayLog * s, px - axLog * s) + MathF.PI * 0.5f;
        RoundRect(buf, bw, bh, px, py, 8.0f * s, 4.4f * s, 3.6f * s, aimAng, px, py, 0.34f, 0.19f, 0.11f);
        if (w.SlingReload > 0.05f)
        {
            float sr = 7.6f * MathF.Min(1.12f, w.SlingReload * 1.1f) * s;
            if (!w.PowerSaving) Glow(buf, bw, bh, px, py - 1f * s, sr * 1.8f, 0.32f, 0.78f, 0.92f, 1.0f);
            Circle(buf, bw, bh, px, py - 1f * s, sr, 0.93f, 0.97f, 1.0f);
            Circle(buf, bw, bh, px - sr * 0.32f, py - sr * 0.35f - 1f * s, sr * 0.28f, 1f, 1f, 1f, 0.85f);
        }
    }

    static void DrawSlingShots(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        for (int i = 0; i < w.SlingShots.Count; i++)
        {
            var sh = w.SlingShots[i];
            int n = sh.Trail.Count;
            for (int ti = 0; ti < n; ti++)
            {
                float frac = (ti + 1f) / (n + 1f);
                var pt = sh.Trail[ti];
                Circle(buf, bw, bh, pt.x * s, pt.y * s, sh.R * frac * 0.75f * s, 0.76f, 0.92f, 1.0f, frac * 0.44f);
            }
            float sx = sh.X * s, sy = sh.Y * s, sr = sh.R * s;
            if (!w.PowerSaving) Glow(buf, bw, bh, sx, sy, sr * 2.2f, 0.46f, 0.74f, 0.92f, 1.0f);
            Circle(buf, bw, bh, sx, sy, sr, 0.94f, 0.98f, 1.0f);
            Circle(buf, bw, bh, sx - sr * 0.30f, sy - sr * 0.30f, sr * 0.32f, 1f, 1f, 1f, 0.90f);
        }
    }

    static void DrawScreenFrost(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        float pulse = 0.82f + 0.18f * MathF.Sin(w.Time * 1.4f);
        int edge = Math.Clamp((int)MathF.Round(18f * s), 6, Math.Min(bw, bh) / 8);
        float invE = 1f / edge;
        for (int y = 0; y < bh; y++)
        {
            int dy = Math.Min(y, bh - 1 - y);
            uint* row = buf + (long)y * bw;
            if (dy < edge)
            {
                float fy = (1f - dy * invE);
                float aEdge = fy * fy * 0.20f * pulse;
                for (int x = 0; x < bw; x++)
                {
                    int dx = Math.Min(x, bw - 1 - x);
                    float a = aEdge;
                    if (dx < edge) { float fx = 1f - dx * invE; a = MathF.Max(a, fx * fx * 0.24f * pulse); }
                    Blend(row + x, a, 0.72f, 0.90f, 1.0f);
                }
            }
            else
            {
                for (int x = 0; x < edge; x++)
                {
                    float fx = 1f - x * invE;
                    float a = fx * fx * 0.20f * pulse;
                    Blend(row + x, a, 0.72f, 0.90f, 1.0f);
                    Blend(row + (bw - 1 - x), a, 0.72f, 0.90f, 1.0f);
                }
            }
        }
        float cr = 56f * s;
        Glow(buf, bw, bh, 0f, 0f, cr, 0.22f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(buf, bw, bh, bw - 1f, 0f, cr, 0.22f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(buf, bw, bh, 0f, bh - 1f, cr, 0.18f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(buf, bw, bh, bw - 1f, bh - 1f, cr, 0.18f * pulse, 0.78f, 0.93f, 1.0f);
    }

    static void DrawOneTree(uint* buf, int bw, int bh, SnowWorld w, float txLog, float tyLog, float scaleTree, float s, float phaseOff)
    {
        var g = w.GroundForX(txLog);
        if (g == null || (!g.IsTaskbar && w.IsPointInWindow(txLog, tyLog - 35f * scaleTree, 8f))) return;
        float ts = s * scaleTree;
        float sway = MathF.Sin(w.TreeWobblePhase + phaseOff) * w.TreeWobble * 5.5f * ts;
        float tx = txLog * s, ty = tyLog * s;

        RoundRect(buf, bw, bh, tx, ty - 7f * ts, 5.5f * ts, 7f * ts, 1.5f * ts, 0, tx, ty, 0.42f, 0.25f, 0.13f);
        Triangle(buf, bw, bh, tx - 28f * ts, ty - 13f * ts, tx + 28f * ts, ty - 13f * ts, tx + sway * 0.35f, ty - 46f * ts, 0.10f, 0.42f, 0.22f);
        Triangle(buf, bw, bh, tx - 22f * ts + sway * 0.25f, ty - 33f * ts, tx + 22f * ts + sway * 0.25f, ty - 33f * ts, tx + sway * 0.65f, ty - 64f * ts, 0.12f, 0.50f, 0.26f);
        Triangle(buf, bw, bh, tx - 15f * ts + sway * 0.55f, ty - 51f * ts, tx + 15f * ts + sway * 0.55f, ty - 51f * ts, tx + sway, ty - 80f * ts, 0.15f, 0.58f, 0.30f);

        float sx = tx + sway, sy = ty - 82f * ts;
        if (!w.PowerSaving) Glow(buf, bw, bh, sx, sy, 14f * ts, 0.62f, 1.0f, 0.88f, 0.26f);
        Circle(buf, bw, bh, sx, sy, 4.2f * ts, 1.0f, 0.90f, 0.28f);

        (float ox, float oy, float r, float gr, float bl, float ph)[] orns =
        {
            (-13f, -21f, 1.0f, 0.22f, 0.26f, 0.2f), (11f, -23f, 0.28f, 0.84f, 1.0f, 1.5f),
            (-2f, -31f, 1.0f, 0.84f, 0.22f, 2.7f), (-9f, -43f, 0.96f, 0.38f, 0.74f, 3.8f),
            (8f, -45f, 1.0f, 0.26f, 0.26f, 4.9f), (0f, -58f, 0.34f, 0.95f, 0.54f, 5.7f),
        };
        foreach (var o in orns)
        {
            float ox = tx + o.ox * ts + sway * ((-o.oy) / 80f);
            float oy = ty + o.oy * ts;
            float pulse = 0.65f + 0.35f * MathF.Sin(w.Time * 3.4f + o.ph + phaseOff);
            if (!w.PowerSaving) Glow(buf, bw, bh, ox, oy, 7.5f * ts, 0.55f * pulse, o.r, o.gr, o.bl);
            Circle(buf, bw, bh, ox, oy, 2.5f * ts, o.r, o.gr, o.bl, 0.85f + 0.15f * pulse);
        }
    }

    static void DrawChristmasTree(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var (tx2, ty2) = w.SecondTreeBasePos();
        DrawOneTree(buf, bw, bh, w, tx2, ty2, 0.74f, s, 1.7f);
        var (tx1, ty1) = w.TreeBasePos();
        DrawOneTree(buf, bw, bh, w, tx1, ty1, 1.0f, s, 0f);
    }

    static void DrawHangingBells(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var (bxLog, byLog) = w.BellAnchorPos();
        if (!w.FullScreenSnowOn && w.IsPointInWindow(bxLog, byLog + 22f, 6f)) return;
        float bx = bxLog * s, by = byLog * s;
        float ang = w.BellAngle;

        for (int k = -1; k <= 1; k++)
        {
            float len = (k == 0 ? 25f : 20f) * s;
            float a = ang + k * 0.38f;
            float px = bx + MathF.Sin(a) * len;
            float py = by + 6f * s + MathF.Cos(a) * len;
            Line(buf, bw, bh, bx, by + 5f * s, px, py, 1.5f * s, 0.86f, 0.16f, 0.20f);
            if (!w.PowerSaving) Glow(buf, bw, bh, px, py, 11f * s, 0.35f, 1.0f, 0.84f, 0.28f);
            Circle(buf, bw, bh, px, py, (k == 0 ? 6.2f : 5.2f) * s, 0.98f, 0.80f, 0.22f);
            Circle(buf, bw, bh, px - 1.8f * s, py - 1.8f * s, 1.8f * s, 1.0f, 0.96f, 0.72f, 0.88f);
        }
        // Festive red bow at top center
        RoundRect(buf, bw, bh, bx - 7f * s, by + 6f * s, 6.5f * s, 3.6f * s, 2.5f * s, -0.35f, bx - 7f * s, by + 6f * s, 0.88f, 0.15f, 0.20f);
        RoundRect(buf, bw, bh, bx + 7f * s, by + 6f * s, 6.5f * s, 3.6f * s, 2.5f * s, 0.35f, bx + 7f * s, by + 6f * s, 0.88f, 0.15f, 0.20f);
        Circle(buf, bw, bh, bx, by + 6f * s, 3.6f * s, 0.96f, 0.20f, 0.24f);
    }

    static void DrawParachuteGifts(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        for (int i = 0; i < w.Gifts.Count; i++)
        {
            var g = w.Gifts[i];
            if (!w.FullScreenSnowOn && w.IsPointInWindow(g.X, g.Y, 6f)) continue;
            float gx = g.X * s, gy = g.Y * s;
            float sway = g.Landed ? 0f : MathF.Sin(g.SwayPhase) * 0.24f;
            if (!g.Landed)
            {
                float cx = gx + MathF.Sin(sway) * 20f * s, cy = gy - 22f * s;
                Line(buf, bw, bh, gx - 6f * s, gy - 8f * s, cx - 13f * s, cy + 4f * s, 1.0f * s, 0.92f, 0.92f, 0.96f, 0.82f);
                Line(buf, bw, bh, gx + 6f * s, gy - 8f * s, cx + 13f * s, cy + 4f * s, 1.0f * s, 0.92f, 0.92f, 0.96f, 0.82f);
                RoundRect(buf, bw, bh, cx, cy, 15f * s, 7f * s, 7f * s, sway, cx, cy, 0.92f, 0.18f, 0.24f);
                RoundRect(buf, bw, bh, cx, cy, 5f * s, 6.8f * s, 2f * s, sway, cx, cy, 0.98f, 0.98f, 1.0f);
            }
            float br = g.ColorKind == 0 ? 0.90f : (g.ColorKind == 1 ? 0.18f : 0.22f);
            float bg = g.ColorKind == 0 ? 0.18f : (g.ColorKind == 1 ? 0.68f : 0.56f);
            float bb = g.ColorKind == 0 ? 0.24f : (g.ColorKind == 1 ? 0.34f : 0.94f);
            if (!w.PowerSaving) Glow(buf, bw, bh, gx, gy, 15f * s, 0.34f, 1.0f, 0.86f, 0.36f);
            RoundRect(buf, bw, bh, gx, gy, 9.5f * s, 8.5f * s, 2.2f * s, sway * 0.6f, gx, gy, br, bg, bb);
            RoundRect(buf, bw, bh, gx, gy, 2.2f * s, 8.5f * s, 0.8f * s, sway * 0.6f, gx, gy, 1.0f, 0.86f, 0.24f);
            RoundRect(buf, bw, bh, gx, gy, 9.5f * s, 2.0f * s, 0.8f * s, sway * 0.6f, gx, gy, 1.0f, 0.86f, 0.24f);
        }
    }

    static void DrawEmotes(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        for (int i = 0; i < w.Emotes.Count; i++)
        {
            var e = w.Emotes[i];
            float a = Math.Clamp(1f - e.Age / MathF.Max(0.1f, e.MaxAge), 0f, 1f);
            float ex = e.X * s, ey = e.Y * s;
            Glow(buf, bw, bh, ex, ey, 9f * s, a * 0.30f, e.R, e.G, e.B);
            if (e.Kind == 0) // Heart ♥
            {
                Circle(buf, bw, bh, ex - 2.0f * s, ey - 1.2f * s, 2.1f * s, e.R, e.G, e.B, a);
                Circle(buf, bw, bh, ex + 2.0f * s, ey - 1.2f * s, 2.1f * s, e.R, e.G, e.B, a);
                Triangle(buf, bw, bh, ex - 4.0f * s, ey - 0.4f * s, ex + 4.0f * s, ey - 0.4f * s, ex, ey + 4.0f * s, e.R, e.G, e.B, a);
            }
            else if (e.Kind == 1) // Music note ♪
            {
                Circle(buf, bw, bh, ex - 1.5f * s, ey + 2.0f * s, 1.9f * s, e.R, e.G, e.B, a);
                Line(buf, bw, bh, ex, ey + 2.0f * s, ex, ey - 4.0f * s, 1.3f * s, e.R, e.G, e.B, a);
                Line(buf, bw, bh, ex, ey - 4.0f * s, ex + 3.6f * s, ey - 2.6f * s, 1.4f * s, e.R, e.G, e.B, a);
            }
            else // Sparkle ★
            {
                Line(buf, bw, bh, ex - 3.8f * s, ey, ex + 3.8f * s, ey, 1.4f * s, e.R, e.G, e.B, a);
                Line(buf, bw, bh, ex, ey - 3.8f * s, ex, ey + 3.8f * s, 1.4f * s, e.R, e.G, e.B, a);
                Circle(buf, bw, bh, ex, ey, 1.6f * s, 1.0f, 1.0f, 0.90f, a);
            }
        }
    }

    static void DrawBuddies(uint* buf, int bw, int bh, SnowWorld w, float s, bool flying)
    {
        var eff = w.EffectiveScene;
        int mixMask = w.MixMode ? w.MixMask : (eff != SceneKind.Off ? (1 << (int)eff) : 0);
        float windForce = w.StrongWindActive ? Math.Clamp(w.CurrentWind / 170f, -1.2f, 1.45f) : w.CurrentWind / 700f;
        for (int i = 0; i < w.Buddies.Count; i++)
        {
            var b = w.Buddies[i];
            bool drawHere = flying
                ? (b.IsFlying && b.State != CraneState.Dragging && b.SurfaceId == -1)
                : (!b.IsFlying || b.State == CraneState.Dragging || b.SurfaceId != -1);
            if (!drawHere) continue;
            if (flying && w.IsPointInWindow(b.X, b.Y, 12f)) continue;

            if (!flying)
            {
                clipBuf = buf; clipBw = bw; clipScale = s; clipWins = w.Order;
                clipCount = b.State == CraneState.Dragging || b.State == CraneState.Falling
                    ? 0
                    : (b.SurfaceOrderIndex > 0 ? b.SurfaceOrderIndex : (b.SurfaceId == -2 ? w.Order.Count : 0));
            }
            bool perched = b.Kind == CompanionKind.Bird && b.WaitTimer > 0 && b.SurfaceId != -1;
            DrawCompanion(buf, bw, bh, b.Kind, b.Variant, b.Dir, b.Phase, b.WaitTimer, b.SlideTimer, perched,
                          b.R, b.G, b.B, b.AccentR, b.AccentG, b.AccentB, eff, w.Time, s, b.X * s, (b.Y - b.JumpY) * s, w.BuddyHatsOn,
                          b.LookUpTimer > 0f, b.ActionTimer > 0f, mixMask, windForce);
            clipCount = 0;
        }
    }

    public static void DrawCompanion(uint* buf, int bw, int bh, CompanionKind kind, int variant, int d, float phase,
                                     float waitTimer, float slideTimer, bool perched, float r, float g, float bl,
                                     float ar, float ag, float ab, SceneKind eff, float t, float s, float cx, float cy,
                                     bool hatOn = false, bool lookUp = false, bool actionOn = false, int mixMask = 0, float windForce = 0f)
    {
        bool Has(SceneKind sk) => mixMask != 0 ? (mixMask & (1 << (int)sk)) != 0 : eff == sk;
        bool moving = waitTimer <= 0f;
        float stride = moving ? MathF.Sin(phase) : 0f;
        float bob = moving ? MathF.Abs(MathF.Sin(phase)) * 1.6f * s : 0f;
        bool rainy = Has(SceneKind.Rain) || Has(SceneKind.Storm);
        bool snowy = Has(SceneKind.Snow);
        bool sunny = Has(SceneKind.Sun);
        bool windy = Has(SceneKind.Wind) || Has(SceneKind.Storm);
        bool leaves = Has(SceneKind.Leaves);
        bool blossoms = Has(SceneKind.Blossoms);
        bool bubbles = Has(SceneKind.Bubbles);
        bool party = Has(SceneKind.Confetti);
        bool fireflies = Has(SceneKind.Fireflies);
        bool night = Has(SceneKind.Stars) || fireflies;
        float lean = (windy || rainy || snowy) ? Math.Clamp(windForce * 2.1f, -2.5f, 3.4f) * s : 0f;

        switch (kind)
        {
            case CompanionKind.Person:
            {
                float tx = cx + lean * 0.45f;
                float hipY = cy - 9.2f * s - bob * 0.5f;
                // Walking legs & weather-styled boots (bright yellow rain boots in rain/storm!)
                float f1x = cx + stride * 4.4f * s, f2x = cx - stride * 4.4f * s;
                Line(buf, bw, bh, tx, hipY, f1x, cy - 1.4f * s, 2.3f * s, 0.16f, 0.20f, 0.28f);
                Line(buf, bw, bh, tx, hipY, f2x, cy - 1.4f * s, 2.3f * s, 0.12f, 0.15f, 0.22f);
                float br1 = rainy ? 0.98f : (snowy ? 0.34f : 0.18f), bg1 = rainy ? 0.78f : (snowy ? 0.24f : 0.14f), bb1 = rainy ? 0.16f : (snowy ? 0.18f : 0.12f);
                RoundRect(buf, bw, bh, f1x + d * 0.8f * s, cy - 1.0f * s, 2.1f * s, 1.1f * s, 0.8f * s, 0, f1x, cy, br1, bg1, bb1);
                RoundRect(buf, bw, bh, f2x + d * 0.8f * s, cy - 1.0f * s, 2.1f * s, 1.1f * s, 0.8f * s, 0, f2x, cy, br1 * 0.82f, bg1 * 0.82f, bb1 * 0.82f);

                // Seasonal Coat / Sweater / Cardigan with wind lean
                float cr = rainy ? ar : (snowy ? r : (sunny ? 0.98f : (blossoms ? 0.96f : (leaves ? 0.86f : r))));
                float cg = rainy ? ag : (snowy ? g : (sunny ? 0.68f : (blossoms ? 0.62f : (leaves ? 0.42f : g))));
                float cb = rainy ? ab : (snowy ? bl : (sunny ? 0.16f : (blossoms ? 0.78f : (leaves ? 0.18f : bl))));
                float coatW = snowy ? 4.6f * s : 3.9f * s;
                RoundRect(buf, bw, bh, tx, cy - 13.6f * s - bob * 0.5f, coatW, 5.4f * s, 2.4f * s, 0, tx, cy, cr, cg, cb);
                RoundRect(buf, bw, bh, tx + d * 1.1f * s, cy - 13.6f * s - bob * 0.5f, 1.2f * s, 4.4f * s, 0.6f * s, 0, tx, cy,
                          MathF.Min(1f, cr + 0.14f), MathF.Min(1f, cg + 0.14f), MathF.Min(1f, cb + 0.14f));
                if (leaves)
                    Line(buf, bw, bh, tx - 3.6f * s, cy - 13.2f * s - bob * 0.5f, tx + 3.6f * s, cy - 13.2f * s - bob * 0.5f, 1.5f * s, 0.98f, 0.82f, 0.34f);
                else if (party)
                    Line(buf, bw, bh, tx - 3.0f * s, cy - 16.0f * s - bob * 0.5f, tx + 3.2f * s, cy - 10.8f * s - bob * 0.5f, 1.6f * s, ar, ag, ab);
                if (snowy)
                {
                    // Fluffy fur collar
                    RoundRect(buf, bw, bh, tx, cy - 17.8f * s - bob * 0.5f, 4.2f * s, 1.3f * s, 1.0f * s, 0, tx, cy, 0.96f, 0.97f, 0.99f);
                }
                if (snowy || windy || leaves)
                {
                    float sway = Math.Clamp(windForce * 5.8f - d * 3.6f + MathF.Sin(t * 10f + phase) * (windy ? 2.4f : 0.8f), -10f, 11f) * s;
                    Line(buf, bw, bh, tx - 2.4f * s, cy - 18.0f * s - bob * 0.5f, tx + 2.4f * s, cy - 18.0f * s - bob * 0.5f, 2.3f * s, ar, ag, ab);
                    Line(buf, bw, bh, tx, cy - 18.0f * s - bob * 0.5f, tx + sway, cy - 14.8f * s - bob * 0.5f + (windy ? -0.6f * s : 0f), 2.1f * s, ar, ag, ab);
                }

                // Head & facial detail (distinct skyward tilt + aerodynamic wind lean)
                float headY = cy - (lookUp ? 23.0f : 21.8f) * s - bob * 0.5f;
                float hx0 = cx + lean - (lookUp ? d * 0.9f : 0f) * s;
                Circle(buf, bw, bh, hx0, headY, 3.8f * s, 0.96f, 0.80f, 0.68f);
                Circle(buf, bw, bh, hx0 + d * 1.8f * s, headY - (lookUp ? 0.4f : -0.9f) * s, 1.0f * s, 0.96f, 0.60f, 0.56f, 0.55f);
                if (snowy)
                {
                    RoundRect(buf, bw, bh, hx0, headY - 2.4f * s, 4.0f * s, 2.1f * s, 1.6f * s, 0, hx0, cy, ar, ag, ab);
                    Line(buf, bw, bh, hx0 - 3.4f * s, headY - 1.2f * s, hx0 + 3.4f * s, headY - 1.2f * s, 1.4f * s, 0.98f, 0.98f, 1.0f);
                    Circle(buf, bw, bh, hx0, headY - 4.8f * s, 1.4f * s, 0.98f, 0.98f, 1.0f);
                }
                else
                {
                    RoundRect(buf, bw, bh, hx0 - d * (lookUp ? 1.1f : 0.4f) * s, headY - (lookUp ? 2.1f : 2.4f) * s, 3.6f * s, 1.4f * s, 1.0f * s, 0, hx0, cy, 0.18f, 0.14f, 0.12f);
                    if (sunny && !rainy && !party && !hatOn)
                    {
                        // Breezy golden straw sunhat with coral band
                        Line(buf, bw, bh, hx0 - 5.2f * s, headY - 2.5f * s, hx0 + 5.2f * s, headY - 2.5f * s, 1.7f * s, 0.96f, 0.82f, 0.44f);
                        RoundRect(buf, bw, bh, hx0, headY - 3.9f * s, 3.0f * s, 1.5f * s, 1.1f * s, 0, hx0, cy, 0.94f, 0.78f, 0.40f);
                        Line(buf, bw, bh, hx0 - 2.8f * s, headY - 3.0f * s, hx0 + 2.8f * s, headY - 3.0f * s, 1.0f * s, 0.98f, 0.44f, 0.48f);
                    }
                    else if (blossoms)
                    {
                        Circle(buf, bw, bh, hx0 - d * 2.1f * s, headY - 2.6f * s, 1.4f * s, 1.0f, 0.72f, 0.86f);
                    }
                    else if (party && !rainy && !hatOn)
                    {
                        Triangle(buf, bw, bh, hx0 - 2.9f * s, headY - 3.2f * s, hx0 + 2.9f * s, headY - 3.2f * s, hx0, headY - 9.2f * s, ar, ag, ab);
                        Circle(buf, bw, bh, hx0, headY - 9.4f * s, 1.2f * s, 1.0f, 0.92f, 0.34f);
                    }
                }
                if (sunny)
                    Line(buf, bw, bh, hx0 + d * 0.2f * s, headY - (lookUp ? 1.6f : 0.3f) * s, hx0 + d * 3.4f * s, headY - (lookUp ? 2.2f : 0.3f) * s, 1.6f * s, 0.08f, 0.09f, 0.12f);
                else
                    Circle(buf, bw, bh, hx0 + d * 1.7f * s, headY - (lookUp ? 1.8f : 0.4f) * s, 0.78f * s, 0.12f, 0.12f, 0.16f);

                // Props: Wind-tilted Umbrella in Rain/Storm, Bubble Wand, Firefly Jar, Sparkler, Lantern, or Throwing Snowball
                if (rainy)
                {
                    float umbTilt = windy ? Math.Clamp(windForce * 2.8f, -3.4f, 4.4f) * s : 0f;
                    float flutter = windy ? MathF.Sin(t * 16f + phase) * 0.45f * s : 0f;
                    float hx = tx + d * 3.6f * s, hy = cy - 14.5f * s - bob * 0.5f;
                    float topX = hx + umbTilt, topY = cy - 30.8f * s - bob * 0.5f + flutter;
                    Line(buf, bw, bh, tx, cy - 15.0f * s - bob * 0.5f, hx, hy, 1.5f * s, cr, cg, cb);
                    Line(buf, bw, bh, hx, hy + 2.0f * s, topX, topY - 1.2f * s, 1.3f * s, 0.32f, 0.34f, 0.40f);
                    // Curved J handle
                    Line(buf, bw, bh, hx, hy + 2.0f * s, hx - d * 1.6f * s, hy + 2.2f * s, 1.4f * s, 0.54f, 0.32f, 0.16f);
                    // Two-tone curved umbrella dome + ribs + rain sheen
                    RoundRect(buf, bw, bh, topX, topY + 2.4f * s, 12.4f * s, 3.4f * s, 3.2f * s, 0, topX, topY, r, g, bl);
                    RoundRect(buf, bw, bh, topX, topY + 0.8f * s, 8.8f * s, 2.4f * s, 2.2f * s, 0, topX, topY,
                              MathF.Min(1f, r + 0.15f), MathF.Min(1f, g + 0.15f), MathF.Min(1f, bl + 0.15f));
                    Line(buf, bw, bh, topX - 5.5f * s, topY + 4.4f * s, topX, topY - 0.8f * s, 0.8f * s, 0.96f, 0.98f, 1.0f, 0.45f);
                    Line(buf, bw, bh, topX + 5.5f * s, topY + 4.4f * s, topX, topY - 0.8f * s, 0.8f * s, 0.96f, 0.98f, 1.0f, 0.45f);
                    if (actionOn && lookUp && Has(SceneKind.Fireworks))
                    {
                        float sx = tx - d * 6.2f * s, sy = cy - 18.8f * s;
                        Line(buf, bw, bh, tx - d * 1.2f * s, cy - 15.0f * s, sx, sy, 1.4f * s, cr, cg, cb);
                        float sp = 0.7f + 0.3f * MathF.Sin(t * 24f);
                        Glow(buf, bw, bh, sx, sy, 8.8f * s * sp, 0.86f, 1.0f, 0.82f, 0.28f);
                        Circle(buf, bw, bh, sx, sy, 1.8f * s, 1.0f, 0.96f, 0.82f);
                    }
                }
                else if (actionOn && lookUp && Has(SceneKind.Fireworks))
                {
                    float sx = tx + d * 7.2f * s, sy = cy - 19.5f * s;
                    Line(buf, bw, bh, tx + d * 1.5f * s, cy - 15.0f * s, sx, sy, 1.5f * s, cr, cg, cb);
                    float sp = 0.7f + 0.3f * MathF.Sin(t * 24f);
                    Glow(buf, bw, bh, sx, sy, 9.5f * s * sp, 0.86f, 1.0f, 0.82f, 0.28f);
                    Circle(buf, bw, bh, sx, sy, 1.9f * s, 1.0f, 0.96f, 0.82f);
                }
                else if (actionOn && bubbles)
                {
                    float wx = tx + d * 7.6f * s, wy = cy - 20.5f * s;
                    Line(buf, bw, bh, tx + d * 1.4f * s, cy - 15.0f * s, wx, wy, 1.5f * s, cr, cg, cb);
                    Circle(buf, bw, bh, wx + d * 0.8f * s, wy - 1.2f * s, 2.4f * s, 0.72f, 0.94f, 1.0f, 0.76f);
                    Circle(buf, bw, bh, wx + d * 0.4f * s, wy - 1.6f * s, 0.9f * s, 1.0f, 1.0f, 1.0f, 0.92f);
                }
                else if (actionOn && fireflies)
                {
                    float jx = tx + d * 6.8f * s, jy = cy - 18.2f * s;
                    Line(buf, bw, bh, tx + d * 1.5f * s, cy - 15.0f * s, jx, jy - 2.2f * s, 1.5f * s, cr, cg, cb);
                    Glow(buf, bw, bh, jx, jy, 10.0f * s, 0.65f, 0.70f, 1.0f, 0.34f);
                    RoundRect(buf, bw, bh, jx, jy, 2.0f * s, 2.4f * s, 0.9f * s, 0, jx, jy, 0.74f, 1.0f, 0.42f);
                }
                else if (night || Has(SceneKind.Aurora))
                {
                    float lx = tx + d * 6.8f * s, ly = cy - (lookUp ? 19.2f : 11.2f) * s - bob * 0.5f;
                    Line(buf, bw, bh, tx + d * 1.5f * s, cy - 15.0f * s - bob * 0.5f, lx, ly - 3.2f * s, 1.5f * s, cr, cg, cb);
                    Glow(buf, bw, bh, lx, ly, 11.0f * s, 0.58f, 1.0f, 0.82f, 0.32f);
                    RoundRect(buf, bw, bh, lx, ly - 2.6f * s, 2.2f * s, 0.8f * s, 0.5f * s, 0, lx, ly, 0.22f, 0.24f, 0.30f);
                    RoundRect(buf, bw, bh, lx, ly, 1.9f * s, 2.3f * s, 0.7f * s, 0, lx, ly, 1.0f, 0.88f, 0.42f);
                    RoundRect(buf, bw, bh, lx, ly + 2.5f * s, 2.2f * s, 0.7f * s, 0.4f * s, 0, lx, ly, 0.22f, 0.24f, 0.30f);
                }
                else if (snowy && actionOn && !lookUp)
                {
                    float sx = tx + d * 6.2f * s, sy = cy - 18.8f * s;
                    Line(buf, bw, bh, tx + d * 1.2f * s, cy - 15.5f * s, sx, sy, 1.6f * s, cr, cg, cb);
                    Circle(buf, bw, bh, sx + d * 1.2f * s, sy, 2.1f * s, 0.97f, 0.99f, 1.0f);
                }
                else if (lookUp || actionOn)
                {
                    Line(buf, bw, bh, tx + d * 1.2f * s, cy - 15.5f * s - bob * 0.5f, tx + d * 6.4f * s, cy - (lookUp ? 22.8f : 18.8f) * s, 1.6f * s, cr, cg, cb);
                }
                else
                {
                    Line(buf, bw, bh, tx, cy - 15.5f * s - bob * 0.5f, tx - stride * 4.0f * s, cy - 10.8f * s, 1.6f * s, cr, cg, cb);
                    if (snowy) Circle(buf, bw, bh, tx - stride * 4.0f * s, cy - 10.8f * s, 1.4f * s, ar, ag, ab);
                }
                break;
            }
            case CompanionKind.Cat:
            {
                float bodyY = cy - 6.4f * s - bob * 0.5f;
                Line(buf, bw, bh, cx - 4.6f * s, bodyY + 1.5f * s, cx - 4.6f * s - stride * 2.6f * s, cy - 0.8f * s, 1.7f * s, r, g, bl);
                Line(buf, bw, bh, cx + 4.6f * s, bodyY + 1.5f * s, cx + 4.6f * s + stride * 2.6f * s, cy - 0.8f * s, 1.7f * s, r, g, bl);
                // Expressive curved wind-swayed tail
                float tailSway = MathF.Sin(t * 4.5f + phase) * 3.0f * s + windForce * 1.8f * s;
                float tailXShift = windForce * 2.2f * s;
                Line(buf, bw, bh, cx - d * 6.5f * s, bodyY - 0.5f * s, cx - d * 10.2f * s + tailXShift * 0.5f, bodyY - 4.8f * s + tailSway * 0.6f, 1.8f * s, r, g, bl);
                Line(buf, bw, bh, cx - d * 10.2f * s + tailXShift * 0.5f, bodyY - 4.8f * s + tailSway * 0.6f, cx - d * 12.2f * s + tailXShift, bodyY - 8.0f * s + tailSway, 1.6f * s, r, g, bl);
                RoundRect(buf, bw, bh, cx, bodyY, 7.2f * s, 3.4f * s, 2.9f * s, 0, cx, cy, r, g, bl);
                // Tabby stripes + chest bib
                Line(buf, bw, bh, cx - 1.5f * s, bodyY - 2.6f * s, cx - 1.5f * s, bodyY - 0.5f * s, 1.1f * s, r * 0.68f, g * 0.68f, bl * 0.68f);
                Line(buf, bw, bh, cx + 1.5f * s, bodyY - 2.6f * s, cx + 1.5f * s, bodyY - 0.5f * s, 1.1f * s, r * 0.68f, g * 0.68f, bl * 0.68f);
                Circle(buf, bw, bh, cx + d * 4.8f * s, bodyY + 0.8f * s, 2.0f * s, ar, ag, ab);
                float hx = cx + lean * 0.4f + d * 6.4f * s, hy = bodyY - 3.9f * s;
                Circle(buf, bw, bh, hx, hy, 3.8f * s, r, g, bl);
                // Outer & pink inner ears + fine whiskers
                Triangle(buf, bw, bh, hx - 2.7f * s, hy - 2.2f * s, hx - 1.3f * s, hy - 6.0f * s, hx + 0.1f * s, hy - 2.2f * s, r, g, bl);
                Triangle(buf, bw, bh, hx + 0.1f * s, hy - 2.2f * s, hx + 1.8f * s, hy - 6.0f * s, hx + 2.9f * s, hy - 2.2f * s, r, g, bl);
                Triangle(buf, bw, bh, hx + 0.6f * s, hy - 2.6f * s, hx + 1.6f * s, hy - 4.8f * s, hx + 2.3f * s, hy - 2.6f * s, 0.98f, 0.65f, 0.72f);
                Line(buf, bw, bh, hx + d * 2.2f * s, hy + 0.6f * s, hx + d * 4.6f * s, hy + 0.2f * s, 0.65f * s, 0.92f, 0.92f, 0.96f, 0.75f);
                Line(buf, bw, bh, hx + d * 2.2f * s, hy + 1.2f * s, hx + d * 4.5f * s, hy + 1.5f * s, 0.65f * s, 0.92f, 0.92f, 0.96f, 0.75f);
                Circle(buf, bw, bh, hx + d * 1.5f * s, hy - 0.6f * s, 0.85f * s, night || Has(SceneKind.Aurora) ? 0.62f : 0.14f, night || Has(SceneKind.Aurora) ? 0.98f : 0.16f, night || Has(SceneKind.Aurora) ? 0.40f : 0.18f);
                Circle(buf, bw, bh, hx + d * 3.1f * s, hy + 0.4f * s, 0.65f * s, 0.98f, 0.58f, 0.66f);
                if (snowy || rainy || leaves || windy)
                    Line(buf, bw, bh, hx - 2.2f * s, hy + 2.7f * s, hx + 2.2f * s, hy + 2.7f * s, 1.9f * s, rainy ? 0.22f : (leaves ? 0.96f : 0.90f), rainy ? 0.72f : (leaves ? 0.52f : 0.22f), rainy ? 0.96f : (leaves ? 0.18f : 0.24f));
                break;
            }
            case CompanionKind.Dog:
            {
                float bodyY = cy - 7.6f * s - bob * 0.7f;
                Line(buf, bw, bh, cx - 5.6f * s, bodyY + 2.0f * s, cx - 5.6f * s - stride * 3.3f * s, cy - 0.8f * s, 2.1f * s, r, g, bl);
                Line(buf, bw, bh, cx + 5.6f * s, bodyY + 2.0f * s, cx + 5.6f * s + stride * 3.3f * s, cy - 0.8f * s, 2.1f * s, r, g, bl);
                float wag = MathF.Sin(t * 12f + phase) * 2.5f * s;
                Line(buf, bw, bh, cx - d * 7.6f * s, bodyY - 1.0f * s, cx - d * 11.4f * s + windForce * 1.8f * s, bodyY - 5.4f * s + wag, 2.1f * s, r, g, bl);
                RoundRect(buf, bw, bh, cx, bodyY, 8.4f * s, 3.9f * s, 3.1f * s, 0, cx, cy, snowy ? ar : r, snowy ? ag : g, snowy ? ab : bl);
                Circle(buf, bw, bh, cx - d * 2.0f * s, bodyY - 1.4f * s, 2.2f * s, r * 0.72f, g * 0.72f, bl * 0.72f);
                float hx = cx + lean * 0.4f + d * 7.3f * s, hy = bodyY - 4.1f * s;
                Circle(buf, bw, bh, hx, hy, 4.1f * s, r, g, bl);
                // Muzzle + windblown ear + seasonal collar bandana
                RoundRect(buf, bw, bh, hx + d * 2.8f * s, hy + 0.6f * s, 2.0f * s, 1.5f * s, 1.2f * s, 0, hx, hy, 0.96f, 0.88f, 0.76f);
                RoundRect(buf, bw, bh, hx - d * 1.4f * s + windForce * 1.1f * s, hy + 0.8f * s, 1.6f * s, 2.9f * s, 1.2f * s, windForce * 0.25f, hx, hy, r * 0.66f, g * 0.66f, bl * 0.66f);
                Circle(buf, bw, bh, hx + d * 4.4f * s, hy - 0.1f * s, 1.1f * s, 0.12f, 0.12f, 0.14f);
                Circle(buf, bw, bh, hx + d * 1.6f * s, hy - 1.3f * s, 0.85f * s, 0.10f, 0.10f, 0.12f);
                Line(buf, bw, bh, hx - 2.2f * s, hy + 3.0f * s, hx + 2.0f * s, hy + 3.0f * s, 1.9f * s, rainy ? 0.18f : ar, rainy ? 0.74f : ag, rainy ? 0.96f : ab);
                Circle(buf, bw, bh, hx + d * 1.8f * s, hy + 4.2f * s, 0.95f * s, 0.98f, 0.82f, 0.22f);
                break;
            }
            case CompanionKind.Bird:
            {
                bool owl = Has(SceneKind.Stars);
                float flap = perched ? 1.5f * s : MathF.Sin(phase) * (windy ? 8.2f : 6.8f) * s;
                float br = owl ? 0.56f : r, bg2 = owl ? 0.44f : g, bb = owl ? 0.34f : bl;
                float by = perched ? cy - 4.5f * s : cy;
                if (perched)
                {
                    Line(buf, bw, bh, cx - 1.5f * s, by + 2.5f * s, cx - 1.5f * s, cy - 0.5f * s, 1.2f * s, ar, ag, ab);
                    Line(buf, bw, bh, cx + 1.5f * s, by + 2.5f * s, cx + 1.5f * s, cy - 0.5f * s, 1.2f * s, ar, ag, ab);
                }
                RoundRect(buf, bw, bh, cx, by, 6.4f * s, 3.5f * s, 3.1f * s, 0, cx, by, br, bg2, bb);
                RoundRect(buf, bw, bh, cx + d * 1.2f * s, by + 1.2f * s, 4.0f * s, 1.8f * s, 1.5f * s, 0, cx, by, 0.96f, 0.94f, 0.90f);
                Circle(buf, bw, bh, cx + d * 5.2f * s, by - 1.6f * s, 3.1f * s, br, bg2, bb);
                if (owl)
                {
                    Triangle(buf, bw, bh, cx + d * 3.2f * s, by - 3.6f * s, cx + d * 3.8f * s, by - 6.2f * s, cx + d * 4.8f * s, by - 3.6f * s, br, bg2, bb);
                    Triangle(buf, bw, bh, cx + d * 5.2f * s, by - 3.6f * s, cx + d * 6.0f * s, by - 6.2f * s, cx + d * 6.8f * s, by - 3.6f * s, br, bg2, bb);
                }
                else if (sunny || blossoms)
                {
                    Triangle(buf, bw, bh, cx + d * 3.4f * s, by - 4.0f * s, cx + d * 4.6f * s, by - 6.8f * s, cx + d * 5.8f * s, by - 4.0f * s, ar, ag, ab);
                }
                // Flapping wing + feather tip
                Line(buf, bw, bh, cx - d * 1.4f * s, by - 0.5f * s, cx - d * 4.8f * s, by - 4.6f * s + flap, 2.7f * s, br * 0.84f, bg2 * 0.84f, bb * 0.84f);
                Line(buf, bw, bh, cx - d * 5.8f * s, by, cx - d * 10.6f * s + windForce * 1.5f * s, by - 1.8f * s, 2.1f * s, br * 0.72f, bg2 * 0.72f, bb * 0.72f);
                Triangle(buf, bw, bh, cx + d * 7.8f * s, by - 2.1f * s, cx + d * 11.2f * s, by - 1.2f * s, cx + d * 7.8f * s, by - 0.2f * s, ar, ag, ab);
                Circle(buf, bw, bh, cx + d * 6.0f * s, by - 2.3f * s, owl ? 1.3f * s : 0.8f * s, owl ? 1.0f : 0.10f, owl ? 0.88f : 0.10f, owl ? 0.25f : 0.12f);
                break;
            }
            case CompanionKind.Penguin:
            {
                if (slideTimer > 0f)
                {
                    // Joyful belly-slide pose with trailing scarf
                    float bodyY = cy - 4.4f * s;
                    RoundRect(buf, bw, bh, cx, bodyY, 8.8f * s, 4.2f * s, 3.6f * s, 0, cx, bodyY, r, g, bl);
                    RoundRect(buf, bw, bh, cx + d * 0.5f * s, bodyY + 1.4f * s, 6.8f * s, 2.0f * s, 1.6f * s, 0, cx, bodyY, 0.96f, 0.97f, 0.99f);
                    Circle(buf, bw, bh, cx + d * 7.8f * s, bodyY - 2.0f * s, 3.6f * s, r, g, bl);
                    Triangle(buf, bw, bh, cx + d * 10.8f * s, bodyY - 2.4f * s, cx + d * 14.0f * s, bodyY - 1.6f * s, cx + d * 10.8f * s, bodyY - 0.8f * s, ar, ag, ab);
                    Circle(buf, bw, bh, cx + d * 9.0f * s, bodyY - 2.8f * s, 0.8f * s, 0.98f, 0.98f, 1.0f);
                    if (snowy || windy)
                        Line(buf, bw, bh, cx + d * 4.5f * s, bodyY - 2.2f * s, cx - d * 3.8f * s + windForce * 3.2f * s, bodyY - 4.4f * s, 1.9f * s, 0.92f, 0.22f, 0.26f);
                }
                else
                {
                    float waddle = moving ? MathF.Sin(phase) * 0.14f : 0f;
                    float bodyY = cy - 9.2f * s - bob * 0.4f;
                    Circle(buf, bw, bh, cx - 2.2f * s, cy - 1.2f * s, 1.9f * s, ar, ag, ab);
                    Circle(buf, bw, bh, cx + 2.2f * s, cy - 1.2f * s, 1.9f * s, ar, ag, ab);
                    RoundRect(buf, bw, bh, cx, bodyY, 5.4f * s, 7.6f * s, 4.6f * s, waddle, cx, bodyY, r, g, bl);
                    RoundRect(buf, bw, bh, cx + d * 1.2f * s, bodyY + 0.6f * s, 3.3f * s, 5.6f * s, 3.0f * s, waddle, cx, bodyY, 0.96f, 0.97f, 0.99f);
                    Circle(buf, bw, bh, cx + d * 0.6f * s, cy - 17.6f * s - bob * 0.4f, 4.1f * s, r, g, bl);
                    Circle(buf, bw, bh, cx + d * 1.8f * s, cy - 17.0f * s - bob * 0.4f, 2.2f * s, 0.96f, 0.97f, 0.99f);
                    Triangle(buf, bw, bh, cx + d * 3.8f * s, cy - 17.8f * s, cx + d * 7.4f * s, cy - 16.8f * s, cx + d * 3.8f * s, cy - 15.8f * s, ar, ag, ab);
                    Circle(buf, bw, bh, cx + d * 2.2f * s, cy - 18.4f * s, 0.8f * s, 0.12f, 0.14f, 0.18f);
                    Circle(buf, bw, bh, cx + d * 1.9f * s, cy - 16.4f * s, 0.9f * s, 0.98f, 0.56f, 0.64f, 0.65f);
                    if (snowy || windy)
                    {
                        Line(buf, bw, bh, cx - 3.6f * s, cy - 13.8f * s, cx + 3.6f * s, cy - 13.8f * s, 2.1f * s, 0.92f, 0.22f, 0.26f);
                        Line(buf, bw, bh, cx - d * 1.0f * s, cy - 13.8f * s, cx - d * 5.2f * s + windForce * 3.6f * s, cy - 11.2f * s, 1.8f * s, 0.92f, 0.22f, 0.26f);
                    }
                }
                break;
            }
            case CompanionKind.Rabbit:
            {
                float hop = moving ? MathF.Abs(MathF.Sin(phase)) * 5.5f * s : 0f;
                float bodyY = cy - 5.2f * s - hop;
                Circle(buf, bw, bh, cx - d * 5.8f * s, bodyY + 0.5f * s, 2.3f * s, 1.0f, 1.0f, 1.0f);
                RoundRect(buf, bw, bh, cx, bodyY, 5.8f * s, 4.1f * s, 3.6f * s, 0, cx, bodyY, r, g, bl);
                float hx = cx + d * 4.6f * s, hy = bodyY - 3.7f * s;
                Circle(buf, bw, bh, hx, hy, 3.5f * s, r, g, bl);
                float earTilt = Math.Clamp(windForce * 0.24f, -0.35f, 0.45f);
                RoundRect(buf, bw, bh, hx - d * 1.4f * s + windForce * 1.2f * s, hy - 5.8f * s, 1.3f * s, 3.8f * s, 1.0f * s, -d * 0.16f + earTilt, hx, hy, r, g, bl);
                RoundRect(buf, bw, bh, hx + d * 0.5f * s + windForce * 1.0f * s, hy - 5.5f * s, 1.2f * s, 3.5f * s, 1.0f * s, d * 0.10f + earTilt, hx, hy, ar, ag, ab);
                if (blossoms) Circle(buf, bw, bh, hx - d * 0.8f * s, hy - 2.6f * s, 1.4f * s, 1.0f, 0.68f, 0.84f);
                Circle(buf, bw, bh, hx + d * 3.0f * s, hy + 0.3f * s, 0.7f * s, 0.98f, 0.55f, 0.68f);
                Circle(buf, bw, bh, hx + d * 1.8f * s, hy - 0.6f * s, 0.75f * s, 0.14f, 0.14f, 0.18f);
                break;
            }
            case CompanionKind.Fox:
            {
                float bodyY = cy - 6.8f * s - bob * 0.5f;
                Line(buf, bw, bh, cx - 5.0f * s, bodyY + 1.6f * s, cx - 5.0f * s - stride * 3.1f * s, cy - 0.8f * s, 1.7f * s, 0.16f, 0.16f, 0.20f);
                Line(buf, bw, bh, cx + 5.0f * s, bodyY + 1.6f * s, cx + 5.0f * s + stride * 3.1f * s, cy - 0.8f * s, 1.7f * s, 0.16f, 0.16f, 0.20f);
                float sway = MathF.Sin(t * 4f + phase) * 1.8f * s + windForce * 1.5f * s;
                RoundRect(buf, bw, bh, cx - d * 9.5f * s + windForce * 1.6f * s, bodyY - 1.5f * s + sway, 5.4f * s, 2.3f * s, 2.0f * s, -d * 0.25f, cx, bodyY, r, g, bl);
                Circle(buf, bw, bh, cx - d * 13.4f * s + windForce * 2.1f * s, bodyY - 2.4f * s + sway, 1.9f * s, ar, ag, ab);
                RoundRect(buf, bw, bh, cx, bodyY, 7.8f * s, 3.5f * s, 2.8f * s, 0, cx, cy, r, g, bl);
                Circle(buf, bw, bh, cx + d * 5.2f * s, bodyY + 0.6f * s, 2.2f * s, ar, ag, ab);
                float hx = cx + lean * 0.35f + d * 7.0f * s, hy = bodyY - 3.6f * s;
                Circle(buf, bw, bh, hx, hy, 3.7f * s, r, g, bl);
                Circle(buf, bw, bh, hx + d * 2.4f * s, hy + 0.9f * s, 1.9f * s, ar, ag, ab);
                Triangle(buf, bw, bh, hx - 2.2f * s, hy - 2.2f * s, hx - 0.8f * s, hy - 6.2f * s, hx + 0.8f * s, hy - 2.2f * s, r, g, bl);
                Circle(buf, bw, bh, hx + d * 3.8f * s, hy + 0.2f * s, 0.7f * s, 0.10f, 0.10f, 0.14f);
                Circle(buf, bw, bh, hx + d * 1.5f * s, hy - 0.7f * s, 0.75f * s, 0.10f, 0.10f, 0.14f);
                break;
            }
            case CompanionKind.Duck:
            {
                float bodyY = cy - 5.4f * s - bob * 0.6f;
                Circle(buf, bw, bh, cx - 1.6f * s, cy - 1.0f * s, 1.5f * s, ar, ag, ab);
                Circle(buf, bw, bh, cx + 1.6f * s, cy - 1.0f * s, 1.5f * s, ar, ag, ab);
                RoundRect(buf, bw, bh, cx, bodyY, 6.4f * s, 3.7f * s, 3.2f * s, 0, cx, bodyY, r, g, bl);
                float wingLift = (actionOn || windy) ? -MathF.Abs(MathF.Sin(t * 20f + phase)) * 2.8f * s : 0f;
                RoundRect(buf, bw, bh, cx - d * 1.0f * s, bodyY - 0.3f * s + wingLift, 3.4f * s, 1.8f * s, 1.4f * s, 0, cx, bodyY,
                          MathF.Min(1f, r + 0.12f), MathF.Min(1f, g + 0.10f), MathF.Min(1f, bl + 0.12f));
                float hx = cx + d * 4.6f * s, hy = bodyY - 4.5f * s;
                Circle(buf, bw, bh, hx, hy, 3.3f * s, r, g, bl);
                RoundRect(buf, bw, bh, hx + d * 3.7f * s, hy + 0.4f * s, 2.3f * s, 1.0f * s, 0.8f * s, 0, hx, hy, ar, ag, ab);
                Circle(buf, bw, bh, hx + d * 1.3f * s, hy - 0.8f * s, 0.75f * s, 0.10f, 0.12f, 0.16f);
                break;
            }
            case CompanionKind.Butterfly:
            {
                float flap = 0.25f + 0.75f * MathF.Abs(MathF.Sin(phase));
                RoundRect(buf, bw, bh, cx - d * 2.6f * s, cy - 2.8f * s * flap, 4.8f * s, 3.4f * s * flap, 2.6f * s * flap, -0.3f, cx, cy, r, g, bl);
                RoundRect(buf, bw, bh, cx + d * 2.6f * s, cy - 2.2f * s * flap, 3.8f * s, 2.7f * s * flap, 2.1f * s * flap, 0.3f, cx, cy, ar, ag, ab);
                Circle(buf, bw, bh, cx - d * 2.8f * s, cy - 2.6f * s * flap, 1.4f * s * flap, 1.0f, 0.96f, 0.84f);
                Line(buf, bw, bh, cx - d * 3.6f * s, cy + 1.0f * s, cx + d * 3.6f * s, cy - 1.0f * s, 1.7f * s, 0.16f, 0.16f, 0.22f);
                Line(buf, bw, bh, cx + d * 3.2f * s, cy - 1.2f * s, cx + d * 5.2f * s, cy - 3.6f * s, 0.9f * s, 0.22f, 0.22f, 0.28f);
                break;
            }
            default: // SnowBuddy
            {
                float hop = moving ? MathF.Abs(MathF.Sin(phase)) * 3.2f * s : 0f;
                Circle(buf, bw, bh, cx, cy - 5.9f * s - hop, 5.9f * s, r, g, bl);
                Circle(buf, bw, bh, cx + lean * 0.4f, cy - 14.6f * s - hop, 4.3f * s, r, g, bl);
                // Twig arms wave cheerfully when playing!
                float armWave = actionOn ? -4.2f * s + MathF.Sin(t * 22f) * 2.0f * s : 0f;
                Line(buf, bw, bh, cx - 5.2f * s, cy - 7.5f * s - hop, cx - 8.6f * s, cy - 10.6f * s - hop + armWave, 1.1f * s, 0.42f, 0.28f, 0.16f);
                Line(buf, bw, bh, cx + 5.2f * s, cy - 7.5f * s - hop, cx + 8.6f * s, cy - 10.6f * s - hop + armWave, 1.1f * s, 0.42f, 0.28f, 0.16f);
                // Cozy wind-whipped scarf & carrot nose
                float scSway = Math.Clamp(windForce * 4.5f - d * 2.8f + MathF.Sin(t * 9f) * 1.2f, -8f, 9f) * s;
                Line(buf, bw, bh, cx - 3.8f * s, cy - 10.7f * s - hop, cx + 3.8f * s, cy - 10.7f * s - hop, 2.3f * s, ar, ag, ab);
                Line(buf, bw, bh, cx - 1.5f * s, cy - 10.7f * s - hop, cx + scSway, cy - 7.4f * s - hop, 1.8f * s, ar, ag, ab);
                float nhx = cx + lean * 0.4f;
                Triangle(buf, bw, bh, nhx + d * 1.5f * s, cy - 14.9f * s - hop, nhx + d * 5.4f * s, cy - 14.3f * s - hop, nhx + d * 1.5f * s, cy - 13.7f * s - hop, 0.96f, 0.52f, 0.13f);
                Circle(buf, bw, bh, nhx + d * 1.8f * s, cy - 13.5f * s - hop, 0.9f * s, 0.98f, 0.56f, 0.62f, 0.65f);
                if (sunny)
                    Line(buf, bw, bh, nhx + d * 0.2f * s, cy - 15.9f * s - hop, nhx + d * 3.5f * s, cy - 15.9f * s - hop, 1.5f * s, 0.08f, 0.09f, 0.12f);
                else
                    Circle(buf, bw, bh, nhx + d * 1.6f * s, cy - 15.9f * s - hop, 0.75f * s, 0.10f, 0.10f, 0.14f);
                Circle(buf, bw, bh, nhx, cy - 19.0f * s - hop, 2.3f * s, ar, ag, ab);
                break;
            }
        }

        if (hatOn && kind != CompanionKind.SnowBuddy)
        {
            float hxOff = kind switch
            {
                CompanionKind.Cat => d * 6.4f * s,
                CompanionKind.Dog => d * 7.3f * s,
                CompanionKind.Bird => d * 5.2f * s,
                CompanionKind.Penguin => (slideTimer > 0f ? d * 7.8f : d * 0.6f) * s,
                CompanionKind.Rabbit => d * 4.6f * s,
                CompanionKind.Fox => d * 7.0f * s,
                CompanionKind.Duck => d * 4.6f * s,
                CompanionKind.Butterfly => d * 1.5f * s,
                _ => 0f
            };
            float hyTop = kind switch
            {
                CompanionKind.Person => cy - (25.4f + bob * 0.5f / s) * s,
                CompanionKind.Cat => cy - (14.1f + bob * 0.5f / s) * s,
                CompanionKind.Dog => cy - (15.6f + bob * 0.7f / s) * s,
                CompanionKind.Bird => cy - (perched ? 9.0f : 4.5f) * s,
                CompanionKind.Penguin => cy - (slideTimer > 0f ? 9.5f : 21.5f) * s,
                CompanionKind.Rabbit => cy - 12.2f * s,
                CompanionKind.Fox => cy - (13.8f + bob * 0.5f / s) * s,
                CompanionKind.Duck => cy - (13.0f + bob * 0.6f / s) * s,
                CompanionKind.Butterfly => cy - 3.5f * s,
                _ => cy - 22.0f * s
            };
            float hcx = cx + hxOff;
            bool festiveHat = Has(SceneKind.Confetti) || Has(SceneKind.Fireworks);
            float hr = festiveHat ? ar : 0.90f, hg = festiveHat ? ag : 0.16f, hb = festiveHat ? ab : 0.20f;
            Triangle(buf, bw, bh, hcx - 3.4f * s, hyTop, hcx + 3.4f * s, hyTop, hcx - d * 1.0f * s, hyTop - 6.8f * s, hr, hg, hb);
            Line(buf, bw, bh, hcx - 3.6f * s, hyTop, hcx + 3.6f * s, hyTop, 1.7f * s, 0.98f, 0.98f, 1.0f);
            Circle(buf, bw, bh, hcx - d * 1.0f * s, hyTop - 7.1f * s, 1.35f * s, 1.0f, 1.0f, 1.0f);
        }
    }

    static void DrawTire(uint* buf, int bw, int bh, float wx, float wy, float rad, float rimRad,
                         float phase, int d, float rr, float rg, float rb, float s)
    {
        Circle(buf, bw, bh, wx, wy, rad, 0.13f, 0.14f, 0.17f);
        Circle(buf, bw, bh, wx, wy, rimRad, rr, rg, rb);
        for (int k = 0; k < 2; k++)
        {
            float a = phase * d + k * MathF.PI;
            Circle(buf, bw, bh, wx + MathF.Cos(a) * rimRad * 0.52f, wy + MathF.Sin(a) * rimRad * 0.52f,
                   MathF.Max(0.8f, rimRad * 0.28f), 0.18f, 0.20f, 0.24f);
        }
    }

    static void DrawSnowWave(uint* buf, int bw, int bh, float pbx, float pBotY, float bladeSnow, int d, float s)
    {
        if (bladeSnow <= 0.2f) return;
        float amt = MathF.Min(1f, bladeSnow / 32f);
        float r1 = (3.4f + 5.4f * amt) * s, r2 = (2.6f + 3.8f * amt) * s;
        Circle(buf, bw, bh, pbx + d * (2.5f * s + r1 * 0.45f), pBotY - r1 * 0.65f, r1, 0.96f, 0.98f, 1.0f);
        Circle(buf, bw, bh, pbx + d * (4.0f * s + r1 * 0.95f), pBotY - r2 * 0.55f, r2, 0.92f, 0.95f, 1.0f);
    }

    static void DrawPlowBlade(uint* buf, int bw, int bh, float pbx, float pTopY, float pBotY, int d, float r, float g, float b, float s)
    {
        float pMidX = pbx + d * 1.6f * s, pMidY = (pTopY + pBotY) * 0.5f;
        Line(buf, bw, bh, pbx - d * 0.8f * s, pTopY, pMidX, pMidY, 3.8f * s, r, g, b);
        Line(buf, bw, bh, pMidX, pMidY, pbx + d * 2.2f * s, pBotY, 3.8f * s, r, g, b);
        Line(buf, bw, bh, pbx + d * 0.6f * s, pBotY - 1.2f * s, pbx + d * 2.8f * s, pBotY + 0.3f * s, 2.2f * s, 0.32f, 0.36f, 0.42f);
    }

    static void DrawBeacon(uint* buf, int bw, int bh, float bx, float by, float t, float r, float g, float b, float s)
    {
        float pulse = 0.5f + 0.5f * MathF.Sin(t * 7.5f);
        Glow(buf, bw, bh, bx, by, (6.0f + 3.5f * pulse) * s, 0.42f + 0.45f * pulse, r, g, b);
        Circle(buf, bw, bh, bx, by, 1.9f * s, r, MathF.Min(1f, g + 0.2f * pulse), b);
    }

    // Snow-clearing vehicles: Bulldozer, Sports Car, 4x4 Snow Truck, Farm Tractor, or Monster Truck
    public static void Crane(uint* buf, int bw, int bh, SnowWorld w, float s)
    {
        var c = w.Crane;
        if (w.CraneWaitingForFullSnow || (c.SurfaceId == -1 && c.State == CraneState.Patrol)) return;

        clipBuf = buf; clipBw = bw; clipScale = s; clipWins = w.Order;
        clipCount = c.State == CraneState.Dragging || c.State == CraneState.Falling
            ? 0
            : (c.SurfaceOrderIndex > 0 ? c.SurfaceOrderIndex : (c.SurfaceId == -2 ? w.Order.Count : 0));

        float cx = c.X * s, cy = c.Y * s;
        int d = c.Dir;
        float bladeOffY = (1f - c.BladeDrop) * 4.2f * s;

        switch (c.Kind)
        {
            case VehicleKind.SportsCar:
            {
                // Headlight beam
                Glow(buf, bw, bh, cx + d * 21f * s, cy - 7.5f * s, 10.5f * s, 0.40f, 0.90f, 0.96f, 1.0f);
                // Rear spoiler wing
                Line(buf, bw, bh, cx - d * 15f * s, cy - 10.5f * s, cx - d * 19.5f * s, cy - 14.5f * s, 2.0f * s, 0.16f, 0.18f, 0.22f);
                Line(buf, bw, bh, cx - d * 22.5f * s, cy - 14.8f * s, cx - d * 16.5f * s, cy - 14.2f * s, 2.4f * s, 0.90f, 0.14f, 0.18f);
                // Sleek red body + white racing stripe
                RoundRect(buf, bw, bh, cx - d * 1f * s, cy - 7.2f * s, 18.5f * s, 3.8f * s, 2.8f * s, 0, cx, cy, 0.90f, 0.14f, 0.18f);
                RoundRect(buf, bw, bh, cx - d * 1f * s, cy - 6.8f * s, 16.0f * s, 0.9f * s, 0.5f * s, 0, cx, cy, 0.96f, 0.97f, 1.0f);
                // Aerodynamic cabin + sloped windshield
                RoundRect(buf, bw, bh, cx - d * 3.5f * s, cy - 12.2f * s, 9.2f * s, 3.2f * s, 2.6f * s, 0, cx, cy, 0.86f, 0.12f, 0.16f);
                RoundRect(buf, bw, bh, cx - d * 2.2f * s, cy - 12.2f * s, 6.4f * s, 2.0f * s, 1.5f * s, 0, cx, cy, 0.14f, 0.24f, 0.38f);
                // LED headlight
                Circle(buf, bw, bh, cx + d * 17.5f * s, cy - 7.4f * s, 1.5f * s, 0.94f, 0.98f, 1.0f);
                // Front snow-splitter plow lip + snow wave
                float pbx = cx + d * 20.5f * s, pTop = cy - 9.5f * s - bladeOffY, pBot = cy - 1.0f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 13f * s, cy - 4.5f * s, pbx, pBot - 2f * s, 2.2f * s, 0.24f, 0.26f, 0.30f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.92f, 0.16f, 0.20f, s);
                // Sporty alloy wheels
                DrawTire(buf, bw, bh, cx - d * 11.5f * s, cy - 4.4f * s, 4.4f * s, 2.5f * s, c.WheelPhase, d, 0.78f, 0.82f, 0.88f, s);
                DrawTire(buf, bw, bh, cx + d * 10.5f * s, cy - 4.4f * s, 4.4f * s, 2.5f * s, c.WheelPhase, d, 0.78f, 0.82f, 0.88f, s);
                break;
            }
            case VehicleKind.PickupTruck:
            {
                Glow(buf, bw, bh, cx + d * 19f * s, cy - 11f * s, 9.5f * s, 0.36f, 1.0f, 0.95f, 0.72f);
                // Truck bed + blue chassis
                RoundRect(buf, bw, bh, cx - d * 1.5f * s, cy - 10.6f * s, 17.0f * s, 4.4f * s, 2.0f * s, 0, cx, cy, 0.15f, 0.44f, 0.86f);
                RoundRect(buf, bw, bh, cx - d * 11.2f * s, cy - 13.8f * s, 6.2f * s, 1.5f * s, 0.8f * s, 0, cx, cy, 0.12f, 0.36f, 0.72f);
                // Cab + glass
                RoundRect(buf, bw, bh, cx + d * 0.2f * s, cy - 17.8f * s, 7.2f * s, 4.6f * s, 2.0f * s, 0, cx, cy, 0.15f, 0.44f, 0.86f);
                RoundRect(buf, bw, bh, cx + d * 2.2f * s, cy - 18.2f * s, 4.2f * s, 2.8f * s, 1.0f * s, 0, cx, cy, 0.16f, 0.28f, 0.42f);
                Circle(buf, bw, bh, cx + d * 15.2f * s, cy - 11.0f * s, 1.5f * s, 1.0f, 0.95f, 0.72f);
                DrawBeacon(buf, bw, bh, cx - d * 1.0f * s, cy - 23.8f * s, w.Time, 1.0f, 0.62f, 0.08f, s);
                // Front plow + snow wave
                float pbx = cx + d * 20.5f * s, pTop = cy - 14.5f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 11f * s, cy - 7.5f * s, pbx - d * 1f * s, pBot - 3.5f * s, 2.8f * s, 0.26f, 0.29f, 0.34f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.96f, 0.56f, 0.08f, s);
                // Chunky 4x4 tires
                DrawTire(buf, bw, bh, cx - d * 11.2f * s, cy - 5.2f * s, 5.2f * s, 2.6f * s, c.WheelPhase, d, 0.65f, 0.70f, 0.76f, s);
                DrawTire(buf, bw, bh, cx + d * 10.2f * s, cy - 5.2f * s, 5.2f * s, 2.6f * s, c.WheelPhase, d, 0.65f, 0.70f, 0.76f, s);
                break;
            }
            case VehicleKind.Tractor:
            {
                Glow(buf, bw, bh, cx + d * 17f * s, cy - 13f * s, 9.0f * s, 0.34f, 1.0f, 0.94f, 0.68f);
                // Green hood & chassis
                RoundRect(buf, bw, bh, cx + d * 2.5f * s, cy - 12.8f * s, 12.0f * s, 4.4f * s, 2.0f * s, 0, cx, cy, 0.16f, 0.66f, 0.22f);
                RoundRect(buf, bw, bh, cx + d * 5.0f * s, cy - 13.0f * s, 8.5f * s, 1.0f * s, 0.5f * s, 0, cx, cy, 0.96f, 0.80f, 0.12f);
                // Tall exhaust chimney
                Line(buf, bw, bh, cx + d * 9.5f * s, cy - 17f * s, cx + d * 9.5f * s, cy - 24.5f * s, 2.0f * s, 0.20f, 0.22f, 0.26f);
                // Cab + beacon
                RoundRect(buf, bw, bh, cx - d * 5.8f * s, cy - 20.5f * s, 6.2f * s, 6.2f * s, 2.0f * s, 0, cx, cy, 0.16f, 0.66f, 0.22f);
                RoundRect(buf, bw, bh, cx - d * 4.5f * s, cy - 21.0f * s, 3.8f * s, 3.8f * s, 1.0f * s, 0, cx, cy, 0.16f, 0.28f, 0.42f);
                Circle(buf, bw, bh, cx + d * 14.5f * s, cy - 13.0f * s, 1.5f * s, 1.0f, 0.95f, 0.72f);
                DrawBeacon(buf, bw, bh, cx - d * 5.8f * s, cy - 28.0f * s, w.Time, 1.0f, 0.65f, 0.08f, s);
                // Front plow
                float pbx = cx + d * 20.0f * s, pTop = cy - 14.0f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 8f * s, cy - 8f * s, pbx - d * 1f * s, pBot - 3f * s, 2.6f * s, 0.28f, 0.30f, 0.36f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.96f, 0.78f, 0.10f, s);
                // Giant rear tractor tire + smaller front tire
                DrawTire(buf, bw, bh, cx - d * 8.2f * s, cy - 7.4f * s, 7.4f * s, 3.8f * s, c.WheelPhase * 0.7f, d, 0.96f, 0.80f, 0.12f, s);
                DrawTire(buf, bw, bh, cx + d * 10.5f * s, cy - 4.2f * s, 4.2f * s, 2.1f * s, c.WheelPhase * 1.2f, d, 0.96f, 0.80f, 0.12f, s);
                break;
            }
            case VehicleKind.MonsterTruck:
            {
                Glow(buf, bw, bh, cx + d * 18f * s, cy - 15.5f * s, 10.0f * s, 0.38f, 1.0f, 0.94f, 0.72f);
                // Lifted suspension struts
                Line(buf, bw, bh, cx - d * 9.5f * s, cy - 7.0f * s, cx - d * 5.5f * s, cy - 14.0f * s, 2.2f * s, 0.96f, 0.50f, 0.08f);
                Line(buf, bw, bh, cx + d * 9.5f * s, cy - 7.0f * s, cx + d * 5.5f * s, cy - 14.0f * s, 2.2f * s, 0.96f, 0.50f, 0.08f);
                // Raised purple body + orange trim
                RoundRect(buf, bw, bh, cx - d * 0.5f * s, cy - 15.8f * s, 15.5f * s, 4.4f * s, 2.2f * s, 0, cx, cy, 0.54f, 0.20f, 0.82f);
                RoundRect(buf, bw, bh, cx - d * 0.5f * s, cy - 15.4f * s, 13.5f * s, 1.0f * s, 0.5f * s, 0, cx, cy, 0.98f, 0.52f, 0.08f);
                RoundRect(buf, bw, bh, cx - d * 1.5f * s, cy - 22.0f * s, 7.2f * s, 4.0f * s, 2.0f * s, 0, cx, cy, 0.54f, 0.20f, 0.82f);
                RoundRect(buf, bw, bh, cx + d * 0.6f * s, cy - 22.2f * s, 4.0f * s, 2.4f * s, 1.0f * s, 0, cx, cy, 0.16f, 0.26f, 0.40f);
                Circle(buf, bw, bh, cx + d * 14.8f * s, cy - 15.8f * s, 1.6f * s, 1.0f, 0.95f, 0.72f);
                DrawBeacon(buf, bw, bh, cx - d * 1.5f * s, cy - 27.5f * s, w.Time, 1.0f, 0.52f, 0.08f, s);
                // Front snow ram + snow wave
                float pbx = cx + d * 20.5f * s, pTop = cy - 15.0f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 10f * s, cy - 12f * s, pbx - d * 1f * s, pBot - 4f * s, 2.8f * s, 0.30f, 0.34f, 0.40f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.98f, 0.50f, 0.08f, s);
                // Giant monster tires
                DrawTire(buf, bw, bh, cx - d * 10.2f * s, cy - 7.0f * s, 7.0f * s, 3.4f * s, c.WheelPhase * 0.8f, d, 0.98f, 0.50f, 0.08f, s);
                DrawTire(buf, bw, bh, cx + d * 10.2f * s, cy - 7.0f * s, 7.0f * s, 3.4f * s, c.WheelPhase * 0.8f, d, 0.98f, 0.50f, 0.08f, s);
                break;
            }
            case VehicleKind.PoliceCar:
            {
                Glow(buf, bw, bh, cx + d * 21f * s, cy - 7.5f * s, 10.5f * s, 0.40f, 0.92f, 0.96f, 1.0f);
                // Sleek black cruiser body with white police door panel
                RoundRect(buf, bw, bh, cx - d * 1f * s, cy - 7.4f * s, 18.5f * s, 3.9f * s, 2.5f * s, 0, cx, cy, 0.12f, 0.14f, 0.18f);
                RoundRect(buf, bw, bh, cx - d * 1f * s, cy - 7.4f * s, 7.5f * s, 3.5f * s, 1.0f * s, 0, cx, cy, 0.95f, 0.96f, 0.99f);
                RoundRect(buf, bw, bh, cx - d * 2.5f * s, cy - 12.6f * s, 9.2f * s, 3.3f * s, 2.4f * s, 0, cx, cy, 0.95f, 0.96f, 0.99f);
                RoundRect(buf, bw, bh, cx - d * 1.2f * s, cy - 12.6f * s, 6.4f * s, 2.1f * s, 1.4f * s, 0, cx, cy, 0.14f, 0.24f, 0.38f);
                Circle(buf, bw, bh, cx + d * 17.5f * s, cy - 7.4f * s, 1.5f * s, 0.96f, 0.98f, 1.0f);
                // Flashing red/blue police lightbar
                bool redBright = MathF.Sin(w.Time * 14f) >= 0f;
                DrawBeacon(buf, bw, bh, cx - d * 3.8f * s, cy - 17.0f * s, w.Time, 1.0f, redBright ? 0.18f : 0.08f, 0.22f, s);
                DrawBeacon(buf, bw, bh, cx - d * 0.8f * s, cy - 17.0f * s, w.Time + 0.42f, 0.12f, redBright ? 0.45f : 0.65f, 1.0f, s);
                float pbx = cx + d * 20.5f * s, pTop = cy - 9.8f * s - bladeOffY, pBot = cy - 1.0f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 13f * s, cy - 4.5f * s, pbx, pBot - 2f * s, 2.2f * s, 0.22f, 0.24f, 0.28f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.20f, 0.56f, 0.98f, s);
                DrawTire(buf, bw, bh, cx - d * 11.2f * s, cy - 4.4f * s, 4.4f * s, 2.4f * s, c.WheelPhase, d, 0.82f, 0.85f, 0.90f, s);
                DrawTire(buf, bw, bh, cx + d * 10.5f * s, cy - 4.4f * s, 4.4f * s, 2.4f * s, c.WheelPhase, d, 0.82f, 0.85f, 0.90f, s);
                break;
            }
            case VehicleKind.FireTruck:
            {
                Glow(buf, bw, bh, cx + d * 20f * s, cy - 10f * s, 10.0f * s, 0.38f, 1.0f, 0.94f, 0.72f);
                // Bright red fire engine body + white safety stripe + silver equipment panel
                RoundRect(buf, bw, bh, cx - d * 0.5f * s, cy - 11.5f * s, 17.5f * s, 6.2f * s, 2.0f * s, 0, cx, cy, 0.88f, 0.12f, 0.14f);
                RoundRect(buf, bw, bh, cx - d * 0.5f * s, cy - 10.2f * s, 16.5f * s, 1.0f * s, 0.4f * s, 0, cx, cy, 0.96f, 0.97f, 0.99f);
                RoundRect(buf, bw, bh, cx - d * 8.5f * s, cy - 12.2f * s, 6.2f * s, 3.6f * s, 1.0f * s, 0, cx, cy, 0.76f, 0.80f, 0.86f);
                RoundRect(buf, bw, bh, cx + d * 11.2f * s, cy - 13.8f * s, 4.5f * s, 3.2f * s, 1.0f * s, 0, cx, cy, 0.16f, 0.28f, 0.42f);
                // Roof ladder
                Line(buf, bw, bh, cx - d * 15f * s, cy - 19.2f * s, cx + d * 5.5f * s, cy - 19.2f * s, 1.5f * s, 0.86f, 0.90f, 0.94f);
                Line(buf, bw, bh, cx - d * 15f * s, cy - 21.4f * s, cx + d * 5.5f * s, cy - 21.4f * s, 1.2f * s, 0.82f, 0.86f, 0.92f);
                for (int k = -3; k <= 1; k++)
                    Line(buf, bw, bh, cx + d * (k * 4.2f - 2f) * s, cy - 21.4f * s, cx + d * (k * 4.2f - 2f) * s, cy - 19.2f * s, 1.0f * s, 0.82f, 0.86f, 0.92f);
                Circle(buf, bw, bh, cx + d * 16.8f * s, cy - 10.5f * s, 1.6f * s, 1.0f, 0.95f, 0.72f);
                DrawBeacon(buf, bw, bh, cx + d * 11.2f * s, cy - 19.8f * s, w.Time, 1.0f, 0.22f, 0.18f, s);
                float pbx = cx + d * 21.0f * s, pTop = cy - 14.5f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 11f * s, cy - 7.5f * s, pbx - d * 1f * s, pBot - 3.5f * s, 2.8f * s, 0.26f, 0.29f, 0.34f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.94f, 0.22f, 0.18f, s);
                DrawTire(buf, bw, bh, cx - d * 11.2f * s, cy - 5.0f * s, 5.0f * s, 2.5f * s, c.WheelPhase, d, 0.88f, 0.16f, 0.18f, s);
                DrawTire(buf, bw, bh, cx + d * 10.2f * s, cy - 5.0f * s, 5.0f * s, 2.5f * s, c.WheelPhase, d, 0.88f, 0.16f, 0.18f, s);
                break;
            }
            case VehicleKind.CyberTruck:
            {
                Glow(buf, bw, bh, cx + d * 20f * s, cy - 10.0f * s, 10.5f * s, 0.42f, 0.45f, 0.95f, 1.0f);
                // Angular brushed-steel Cybertruck wedge body
                RoundRect(buf, bw, bh, cx - d * 0.5f * s, cy - 9.2f * s, 17.5f * s, 3.8f * s, 1.0f * s, 0, cx, cy, 0.72f, 0.76f, 0.82f);
                Triangle(buf, bw, bh, cx - d * 17.5f * s, cy - 11.2f * s, cx - d * 2.5f * s, cy - 18.8f * s, cx + d * 16.5f * s, cy - 11.2f * s, 0.78f, 0.82f, 0.88f);
                Triangle(buf, bw, bh, cx - d * 11.0f * s, cy - 11.8f * s, cx - d * 2.2f * s, cy - 16.8f * s, cx + d * 8.5f * s, cy - 11.8f * s, 0.14f, 0.20f, 0.30f);
                // Glowing cyan LED front bar
                Line(buf, bw, bh, cx + d * 14.5f * s, cy - 10.5f * s, cx + d * 17.5f * s, cy - 10.5f * s, 1.8f * s, 0.42f, 0.95f, 1.0f);
                float pbx = cx + d * 20.5f * s, pTop = cy - 11.5f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx + d * 12f * s, cy - 6.0f * s, pbx - d * 1f * s, pBot - 3f * s, 2.5f * s, 0.24f, 0.28f, 0.34f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.42f, 0.90f, 0.98f, s);
                DrawTire(buf, bw, bh, cx - d * 10.8f * s, cy - 5.2f * s, 5.2f * s, 2.6f * s, c.WheelPhase, d, 0.42f, 0.92f, 1.0f, s);
                DrawTire(buf, bw, bh, cx + d * 10.5f * s, cy - 5.2f * s, 5.2f * s, 2.6f * s, c.WheelPhase, d, 0.42f, 0.92f, 1.0f, s);
                break;
            }
            case VehicleKind.FormulaCar:
            {
                Glow(buf, bw, bh, cx + d * 21f * s, cy - 5.5f * s, 9.0f * s, 0.36f, 0.35f, 0.96f, 1.0f);
                // Rear carbon wing
                Line(buf, bw, bh, cx - d * 15.5f * s, cy - 7.5f * s, cx - d * 18.0f * s, cy - 13.5f * s, 2.0f * s, 0.14f, 0.16f, 0.20f);
                Line(buf, bw, bh, cx - d * 21.0f * s, cy - 13.8f * s, cx - d * 15.0f * s, cy - 13.4f * s, 2.6f * s, 0.06f, 0.72f, 0.86f);
                // Low-slung F1 teal chassis + tapered nose cone
                RoundRect(buf, bw, bh, cx - d * 2.0f * s, cy - 6.0f * s, 14.5f * s, 2.8f * s, 1.8f * s, 0, cx, cy, 0.06f, 0.72f, 0.86f);
                Triangle(buf, bw, bh, cx + d * 9.5f * s, cy - 7.8f * s, cx + d * 19.5f * s, cy - 4.2f * s, cx + d * 9.5f * s, cy - 3.6f * s, 0.06f, 0.72f, 0.86f);
                // Roll hoop + driver helmet
                RoundRect(buf, bw, bh, cx - d * 3.5f * s, cy - 9.5f * s, 2.6f * s, 2.2f * s, 1.0f * s, 0, cx, cy, 0.12f, 0.14f, 0.18f);
                Circle(buf, bw, bh, cx - d * 0.8f * s, cy - 9.6f * s, 2.3f * s, 0.98f, 0.84f, 0.14f);
                // Front wing splitter acting as snow plow
                float pbx = cx + d * 21.0f * s, pTop = cy - 7.5f * s - bladeOffY, pBot = cy - 1.0f * s - bladeOffY;
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.08f, 0.80f, 0.94f, s);
                // Open-wheel F1 tires
                DrawTire(buf, bw, bh, cx - d * 11.5f * s, cy - 5.0f * s, 5.0f * s, 2.6f * s, c.WheelPhase * 1.1f, d, 0.12f, 0.84f, 0.96f, s);
                DrawTire(buf, bw, bh, cx + d * 11.0f * s, cy - 4.4f * s, 4.4f * s, 2.3f * s, c.WheelPhase * 1.2f, d, 0.12f, 0.84f, 0.96f, s);
                break;
            }
            default: // VehicleKind.Bulldozer
            {
                Glow(buf, bw, bh, cx + d * 17f * s, cy - 13f * s, 9.5f * s, 0.35f, 1.0f, 0.94f, 0.68f);
                float tx = cx - d * 2.5f * s;
                RoundRect(buf, bw, bh, tx, cy - 4.8f * s, 16.5f * s, 4.7f * s, 4.5f * s, 0, tx, cy, 0.13f, 0.14f, 0.17f);
                RoundRect(buf, bw, bh, tx, cy - 4.8f * s, 13.4f * s, 2.5f * s, 2.2f * s, 0, tx, cy, 0.27f, 0.29f, 0.34f);
                for (int i = 0; i < 4; i++)
                {
                    float wx = tx + (-10.2f + i * 6.8f) * s, wy = cy - 4.8f * s;
                    Circle(buf, bw, bh, wx, wy, 2.1f * s, 0.48f, 0.51f, 0.56f);
                    float ang = c.WheelPhase * d + i * 0.9f;
                    Circle(buf, bw, bh, wx + MathF.Cos(ang) * 0.9f * s, wy + MathF.Sin(ang) * 0.9f * s,
                           0.8f * s, 0.16f, 0.18f, 0.21f);
                }
                RoundRect(buf, bw, bh, cx + d * 1.0f * s, cy - 12.6f * s, 13.0f * s, 4.8f * s, 2.2f * s, 0, cx, cy, 0.96f, 0.72f, 0.06f);
                RoundRect(buf, bw, bh, cx - d * 11.2f * s, cy - 12.8f * s, 2.5f * s, 3.8f * s, 1.0f * s, 0, cx, cy, 0.84f, 0.52f, 0.05f);
                Line(buf, bw, bh, cx + d * 8.2f * s, cy - 17f * s, cx + d * 8.2f * s, cy - 22.5f * s, 2.0f * s, 0.24f, 0.26f, 0.30f);
                Circle(buf, bw, bh, cx + d * 13.6f * s, cy - 13.0f * s, 1.6f * s, 1.0f, 0.95f, 0.72f);
                RoundRect(buf, bw, bh, cx - d * 4.2f * s, cy - 20.6f * s, 7.6f * s, 6.2f * s, 2.4f * s, 0, cx, cy, 0.96f, 0.74f, 0.08f);
                RoundRect(buf, bw, bh, cx - d * 2.2f * s, cy - 21.3f * s, 4.0f * s, 3.3f * s, 1.2f * s, 0, cx, cy, 0.16f, 0.28f, 0.42f);
                Line(buf, bw, bh, cx - d * 4.0f * s, cy - 23.2f * s, cx - d * 0.6f * s, cy - 19.6f * s, 1.0f * s, 0.72f, 0.86f, 0.98f, 0.55f);
                DrawBeacon(buf, bw, bh, cx - d * 4.5f * s, cy - 28.0f * s, w.Time, 1.0f, 0.62f, 0.08f, s);
                float pbx = cx + d * 20.5f * s, pTop = cy - 15.5f * s - bladeOffY, pBot = cy - 1.2f * s - bladeOffY;
                Line(buf, bw, bh, cx - d * 2f * s, cy - 6.5f * s, pbx - d * 1.5f * s, pBot - 3.5f * s, 3.2f * s, 0.26f, 0.29f, 0.34f);
                Line(buf, bw, bh, cx + d * 8f * s, cy - 12.2f * s, pbx - d * 1.0f * s, pTop + 3.5f * s, 2.0f * s, 0.68f, 0.72f, 0.78f);
                DrawSnowWave(buf, bw, bh, pbx, pBot, c.BladeSnow, d, s);
                DrawPlowBlade(buf, bw, bh, pbx, pTop, pBot, d, 0.95f, 0.58f, 0.06f, s);
                break;
            }
        }

        clipCount = 0;
    }

    // 32×32 tray icon: white six-armed snowflake on a blue circle (straight alpha, as icons expect)
    public static void TrayIcon(uint* buf, int n)
    {
        float c = n / 2f;
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float px = x + 0.5f - c, py = y + 0.5f - c;
                float r = MathF.Sqrt(px * px + py * py);
                float bgA = Math.Clamp(c - 0.5f - r, 0, 1);
                float dist = 99;
                for (int k = 0; k < 6; k++)
                {
                    float ang = k * MathF.PI / 3, ex = MathF.Cos(ang), ey = MathF.Sin(ang);
                    float tt = Math.Clamp(px * ex + py * ey, 0, c * 0.72f);
                    float qx = px - ex * tt, qy = py - ey * tt;
                    dist = MathF.Min(dist, MathF.Sqrt(qx * qx + qy * qy));
                }
                float flake = Math.Clamp(1.7f - dist, 0, 1) * bgA;
                float rr = 0.25f + 0.75f * flake, gg = 0.47f + 0.53f * flake, bb = 0.85f + 0.15f * flake;
                uint a = (uint)(bgA * 255);
                buf[y * n + x] = (a << 24) | ((uint)(rr * 255) << 16) | ((uint)(gg * 255) << 8) | (uint)(bb * 255);
            }
    }
}

// MARK: - Ambient weather-synced sound synthesizer (pure winmm waveOut, zero external files)

static unsafe class CozySound
{
    [StructLayout(LayoutKind.Sequential)]
    struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr hwo, uint devId, ref WAVEFORMATEX fmt, IntPtr cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr hdr, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr hwo);

    struct SynthState
    {
        public uint rng;
        public float p0, p1, p2, p3, p4, p5, p6, brown;
        public float lp1, lp2, hp1, dcPrevIn, dcPrevOut;
        public float svfLow, svfBand;
        public float lfo1, lfo2;
        public float gSnow, gRain, gStorm, gWind, gSun, gStars, gLeaves, gBlossoms, gBubbles, gFireflies, gFireworks, gAurora, gConfetti;
        public float thunderEnv, thunderAtk, thunderPh, thunderSubLp;
        public float fwWhistleEnv, fwWhistleAtk, fwWhistlePh, fwWhistleFreq;
        public float fwBoomEnv, fwBoomPh, fwCrackleEnv;
        public float bubbleEnv, bubbleAtk, bubblePh, bubbleFreq;
        public float splashEnv, splashAtk, splashLp;
        public float dropEnv, dropPh, dropFreq;
        public float birdEnv, birdAtk, birdPh, birdFreq, birdSlope;
        public float cricketEnv, cricketPh, cricketGate;
        public float chimeEnv, chimeAtk, chimePh, chimeFreq;
        public float leafEnv, leafLp, leafHp;
        public float padPh1, padPh2, padPh3;
    }

    static readonly float[] PentatonicHz = { 523.25f, 587.33f, 659.25f, 783.99f, 880.00f, 1046.50f };
    static volatile bool active;
    static volatile int targetMask;
    static volatile int targetTier = 1;
    static volatile float targetWindNorm;
    static volatile int thunderPending, fwLaunchPending, fwBurstPending, bubblePending, splashPending;
    static volatile bool stopRequested;
    static System.Threading.Thread worker;

    public static void TriggerThunder() { if (active) System.Threading.Interlocked.Increment(ref thunderPending); }
    public static void TriggerFireworkLaunch() { if (active) System.Threading.Interlocked.Increment(ref fwLaunchPending); }
    public static void TriggerFireworkBurst() { if (active) System.Threading.Interlocked.Increment(ref fwBurstPending); }
    public static void TriggerBubblePop() { if (active) System.Threading.Interlocked.Increment(ref bubblePending); }
    public static void TriggerSplash() { if (active) System.Threading.Interlocked.Increment(ref splashPending); }

    public static void Sync(bool enabled, SceneKind eff)
    {
        int mask = eff != SceneKind.Off ? (1 << (int)eff) : 0;
        Sync(enabled, mask, eff, 1, 0f);
    }

    public static void Sync(bool enabled, int activeMask, SceneKind primaryScene, int intensityTier, float currentWind)
    {
        int mask = activeMask != 0 ? activeMask : (primaryScene != SceneKind.Off ? (1 << (int)primaryScene) : 0);
        targetMask = mask;
        targetTier = intensityTier;
        targetWindNorm = Math.Clamp(currentWind / 180f, -1.6f, 1.6f);
        bool want = enabled && mask != 0;
        if (want == active && (!want || (worker != null && worker.IsAlive))) return;
        if (want) Start();
        else Stop();
    }

    static void Start()
    {
        Stop();
        stopRequested = false;
        thunderPending = fwLaunchPending = fwBurstPending = bubblePending = splashPending = 0;
        active = true;
        worker = new System.Threading.Thread(Run) { IsBackground = true, Name = "CozySound", Priority = System.Threading.ThreadPriority.AboveNormal };
        worker.Start();
    }

    public static void Stop()
    {
        stopRequested = true;
        active = false;
        try { worker?.Join(300); } catch { }
        worker = null;
    }

    static void Run()
    {
        IntPtr hwo = IntPtr.Zero;
        const int sr = 44100, chunkSamples = 2048, bufCount = 4;
        IntPtr* hdrs = stackalloc IntPtr[bufCount];
        IntPtr* bufs = stackalloc IntPtr[bufCount];
        for (int i = 0; i < bufCount; i++) { hdrs[i] = IntPtr.Zero; bufs[i] = IntPtr.Zero; }
        try
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, nChannels = 1, nSamplesPerSec = sr,
                wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = sr * 2, cbSize = 0
            };
            if (waveOutOpen(out hwo, 0xFFFFFFFFu, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            {
                active = false;
                return;
            }
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            int bytes = chunkSamples * 2;
            var st = new SynthState { rng = 0x13579BDFu };
            for (int i = 0; i < bufCount; i++)
            {
                bufs[i] = Marshal.AllocHGlobal(bytes);
                hdrs[i] = Marshal.AllocHGlobal(hdrSize);
                InitHdr(hdrs[i], bufs[i], (uint)bytes, hwo, hdrSize);
                FillChunk(bufs[i], chunkSamples, ref st);
                waveOutWrite(hwo, hdrs[i], (uint)hdrSize);
            }

            while (!stopRequested)
            {
                for (int i = 0; i < bufCount; i++)
                    CheckBuffer(hwo, hdrs[i], bufs[i], chunkSamples, hdrSize, ref st);
                System.Threading.Thread.Sleep(10);
            }
        }
        catch { active = false; }
        finally
        {
            if (hwo != IntPtr.Zero)
            {
                try { waveOutReset(hwo); } catch { }
                int hdrSize = Marshal.SizeOf<WAVEHDR>();
                for (int i = 0; i < bufCount; i++)
                    if (hdrs[i] != IntPtr.Zero) try { waveOutUnprepareHeader(hwo, hdrs[i], (uint)hdrSize); } catch { }
                try { waveOutClose(hwo); } catch { }
            }
            for (int i = 0; i < bufCount; i++)
            {
                if (hdrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(hdrs[i]);
                if (bufs[i] != IntPtr.Zero) Marshal.FreeHGlobal(bufs[i]);
            }
        }
    }

    static void InitHdr(IntPtr h, IntPtr buf, uint bytes, IntPtr hwo, int hdrSize)
    {
        var hdr = new WAVEHDR { lpData = buf, dwBufferLength = bytes };
        Marshal.StructureToPtr(hdr, h, false);
        waveOutPrepareHeader(hwo, h, (uint)hdrSize);
    }

    static void CheckBuffer(IntPtr hwo, IntPtr h, IntPtr buf, int n, int hdrSize, ref SynthState st)
    {
        uint flags = (uint)Marshal.ReadInt32(h, Marshal.OffsetOf<WAVEHDR>("dwFlags").ToInt32());
        if ((flags & 1u) != 0) // WHDR_DONE
        {
            FillChunk(buf, n, ref st);
            waveOutWrite(hwo, h, (uint)hdrSize);
        }
    }

    static float NextRand(ref uint rng)
    {
        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
        return ((rng & 0xFFFF) / 32768f) - 1f;
    }

    static void FillChunk(IntPtr dst, int n, ref SynthState s)
    {
        const float sr = 44100f;
        const float dt = 1f / sr;
        const float twoPi = MathF.PI * 2f;
        int mask = targetMask;
        int tier = targetTier;
        float tierMul = tier == 0 ? 0.65f : (tier >= 2 ? 1.25f : 1.0f);
        float wNorm = targetWindNorm;

        float tSnow = (mask & (1 << (int)SceneKind.Snow)) != 0 ? 1f : 0f;
        float tRain = (mask & (1 << (int)SceneKind.Rain)) != 0 ? 1f : 0f;
        float tStorm = (mask & (1 << (int)SceneKind.Storm)) != 0 ? 1f : 0f;
        float tWind = (mask & (1 << (int)SceneKind.Wind)) != 0 ? 1f : 0f;
        float tSun = (mask & (1 << (int)SceneKind.Sun)) != 0 ? 1f : 0f;
        float tStars = (mask & (1 << (int)SceneKind.Stars)) != 0 ? 1f : 0f;
        float tLeaves = (mask & (1 << (int)SceneKind.Leaves)) != 0 ? 1f : 0f;
        float tBlossoms = (mask & (1 << (int)SceneKind.Blossoms)) != 0 ? 1f : 0f;
        float tBubbles = (mask & (1 << (int)SceneKind.Bubbles)) != 0 ? 1f : 0f;
        float tFireflies = (mask & (1 << (int)SceneKind.Fireflies)) != 0 ? 1f : 0f;
        float tFireworks = (mask & (1 << (int)SceneKind.Fireworks)) != 0 ? 1f : 0f;
        float tAurora = (mask & (1 << (int)SceneKind.Aurora)) != 0 ? 1f : 0f;
        float tConfetti = (mask & (1 << (int)SceneKind.Confetti)) != 0 ? 1f : 0f;

        int activeCount = System.Numerics.BitOperations.PopCount((uint)mask);
        float mixNorm = activeCount > 1 ? 1f / MathF.Sqrt(activeCount) : 1f;

        if (System.Threading.Interlocked.Exchange(ref thunderPending, 0) > 0)
        {
            s.thunderEnv = 1.0f;
            s.thunderAtk = 0.0f;
        }
        if (System.Threading.Interlocked.Exchange(ref fwLaunchPending, 0) > 0)
        {
            s.fwWhistleEnv = 0.65f;
            s.fwWhistleAtk = 0.0f;
            s.fwWhistleFreq = 480f + (s.rng % 180u);
        }
        if (System.Threading.Interlocked.Exchange(ref fwBurstPending, 0) > 0)
        {
            s.fwBoomEnv = 0.95f;
            s.fwCrackleEnv = 0.72f;
        }
        if (System.Threading.Interlocked.Exchange(ref bubblePending, 0) > 0)
        {
            s.bubbleEnv = 0.88f;
            s.bubbleAtk = 0.0f;
            s.bubbleFreq = 260f + (s.rng % 140u);
        }
        if (System.Threading.Interlocked.Exchange(ref splashPending, 0) > 0)
        {
            s.splashEnv = MathF.Max(s.splashEnv, 0.68f);
            s.splashAtk = 0.0f;
        }

        const float smooth = 0.00075f;
        short* p = (short*)dst;
        for (int i = 0; i < n; i++)
        {
            // Smooth per-scene gain crossfade (no clicks on scene switch)
            s.gSnow += (tSnow - s.gSnow) * smooth;
            s.gRain += (tRain - s.gRain) * smooth;
            s.gStorm += (tStorm - s.gStorm) * smooth;
            s.gWind += (tWind - s.gWind) * smooth;
            s.gSun += (tSun - s.gSun) * smooth;
            s.gStars += (tStars - s.gStars) * smooth;
            s.gLeaves += (tLeaves - s.gLeaves) * smooth;
            s.gBlossoms += (tBlossoms - s.gBlossoms) * smooth;
            s.gBubbles += (tBubbles - s.gBubbles) * smooth;
            s.gFireflies += (tFireflies - s.gFireflies) * smooth;
            s.gFireworks += (tFireworks - s.gFireworks) * smooth;
            s.gAurora += (tAurora - s.gAurora) * smooth;
            s.gConfetti += (tConfetti - s.gConfetti) * smooth;

            // Clean, accurate Paul Kellet pink noise + warm brown noise at 44.1 kHz
            float white = NextRand(ref s.rng);
            s.p0 = 0.99886f * s.p0 + white * 0.0555179f;
            s.p1 = 0.99332f * s.p1 + white * 0.0750759f;
            s.p2 = 0.96900f * s.p2 + white * 0.1538520f;
            s.p3 = 0.86650f * s.p3 + white * 0.3104856f;
            s.p4 = 0.55000f * s.p4 + white * 0.5329522f;
            s.p5 = -0.7616f * s.p5 - white * 0.0168980f;
            float pink = (s.p0 + s.p1 + s.p2 + s.p3 + s.p4 + s.p5 + s.p6 + white * 0.5362f) * 0.11f;
            s.p6 = white * 0.115926f;
            s.brown = (s.brown + white * 0.014f) * 0.996f;

            // Smooth independent LFOs (never wrap discontinuously)
            s.lfo1 += twoPi * 0.13f * dt; if (s.lfo1 >= twoPi) s.lfo1 -= twoPi;
            s.lfo2 += twoPi * 0.07f * dt; if (s.lfo2 >= twoPi) s.lfo2 -= twoPi;

            // Shared smooth low-pass air & rain filters
            s.lp1 += (pink - s.lp1) * 0.022f;       // ~155 Hz silky low breeze
            s.lp2 += (pink - s.lp2) * 0.19f;        // ~1500 Hz warm rain body
            s.hp1 += (s.lp2 - s.hp1) * 0.018f;      // high-pass above ~130 Hz for clean rain
            float cleanRain = s.lp2 - s.hp1;

            float amb = 0f;

            // 1. Snow: silky quiet winter hush + rare soft crystal chime
            if (s.gSnow > 0.002f)
            {
                amb += (s.brown * 0.55f + s.lp1 * 0.35f) * s.gSnow;
                if ((s.rng % 75000u) == 0 && s.chimeEnv < 0.03f)
                {
                    s.chimeEnv = 0.24f; s.chimeAtk = 0f;
                    s.chimeFreq = PentatonicHz[s.rng % (uint)PentatonicHz.Length] * 1.5f;
                }
            }

            // 2. Rain & Storm: natural pattering rain + droplet plips + storm rumble
            float rainActive = MathF.Max(s.gRain, s.gStorm);
            if (rainActive > 0.002f)
            {
                float rainAmt = s.gRain * 0.95f + s.gStorm * 1.25f;
                amb += cleanRain * rainAmt + s.brown * s.gStorm * 0.85f;
                uint dropChance = s.gStorm > 0.4f ? 11000u : 16000u;
                if ((s.rng % dropChance) == 0 && s.dropEnv < 0.04f)
                {
                    s.dropEnv = 0.32f;
                    s.dropFreq = 780f + (s.rng % 920u);
                }
            }

            // 3. Wind: State-Variable Band-Pass Filter (smooth howling breeze, zero ringing/beating)
            float windActive = MathF.Max(s.gWind, s.gStorm * 0.65f);
            if (windActive > 0.002f)
            {
                float gust = MathF.Min(1.5f, MathF.Abs(wNorm) + (s.gWind > 0.2f ? 0.35f : 0.20f));
                float freq = 210f + 190f * gust + 55f * MathF.Sin(s.lfo1);
                float f = MathF.Min(0.18f, 2f * MathF.Sin(MathF.PI * freq * dt));
                const float q = 0.48f; // 1/Q (damping) -> gentle airy resonance
                float hp = pink - s.svfLow - q * s.svfBand;
                s.svfBand += f * hp;
                s.svfLow += f * s.svfBand;
                amb += s.svfBand * (0.85f + 0.75f * gust) * windActive;
            }

            // 4. Sun: gentle warm breeze + smooth melodic birdsong
            if (s.gSun > 0.002f)
            {
                amb += s.lp1 * 0.42f * s.gSun;
                if ((s.rng % 52000u) == 0 && s.birdEnv < 0.03f)
                {
                    s.birdEnv = 0.55f; s.birdAtk = 0f;
                    s.birdFreq = 2000f + (s.rng % 850u);
                    s.birdSlope = ((s.rng & 1u) == 0 ? 1600f : -1300f);
                }
            }

            // 5. Stars / Fireflies: quiet night air + smooth cosine-gated evening crickets
            float nightActive = MathF.Max(s.gStars, s.gFireflies);
            if (nightActive > 0.002f)
            {
                amb += s.brown * 0.32f * nightActive;
                s.cricketGate += dt * (s.gFireflies > s.gStars ? 1.8f : 1.3f);
                if (s.cricketGate >= 1f) s.cricketGate -= 1f;
                float crGate = 0f;
                if (s.cricketGate < 0.30f)
                {
                    float sub = (s.cricketGate / 0.30f) * 3f;
                    float frac = sub - MathF.Floor(sub);
                    crGate = 0.5f - 0.5f * MathF.Cos(twoPi * frac);
                }
                s.cricketEnv += (crGate - s.cricketEnv) * 0.015f;
                s.cricketPh += twoPi * (s.gFireflies > s.gStars ? 3950f : 4250f) * dt;
                if (s.cricketPh >= twoPi) s.cricketPh -= twoPi;
                amb += MathF.Sin(s.cricketPh) * s.cricketEnv * 0.085f * nightActive;
                if (s.gStars > 0.2f && (s.rng % 85000u) == 0 && s.chimeEnv < 0.03f)
                {
                    s.chimeEnv = 0.22f; s.chimeAtk = 0f;
                    s.chimeFreq = PentatonicHz[s.rng % (uint)PentatonicHz.Length] * 1.5f;
                }
            }

            // 6. Leaves: crisp autumn breeze + smooth soft leaf rustle
            if (s.gLeaves > 0.002f)
            {
                amb += s.lp1 * 0.45f * s.gLeaves;
                if ((s.rng % 20000u) == 0) s.leafEnv = MathF.Max(s.leafEnv, 0.45f + 0.30f * MathF.Abs(wNorm));
                s.leafLp += (pink - s.leafLp) * 0.26f;
                s.leafHp += (s.leafLp - s.leafHp) * 0.06f;
                amb += (s.leafLp - s.leafHp) * s.leafEnv * 0.55f * s.gLeaves;
                s.leafEnv *= 0.9995f;
            }

            // 7. Blossoms: soft spring breeze + warm pentatonic wind chimes
            if (s.gBlossoms > 0.002f)
            {
                amb += s.lp1 * 0.38f * s.gBlossoms;
                if ((s.rng % 48000u) == 0 && s.chimeEnv < 0.04f)
                {
                    s.chimeEnv = 0.42f; s.chimeAtk = 0f;
                    s.chimeFreq = PentatonicHz[s.rng % (uint)PentatonicHz.Length];
                }
            }

            // 8. Bubbles: soft water hum + smooth rising-pitch bubble bloops
            if (s.gBubbles > 0.002f)
            {
                amb += s.brown * 0.36f * s.gBubbles;
                if ((s.rng % 30000u) == 0 && s.bubbleEnv < 0.04f)
                {
                    s.bubbleEnv = 0.48f; s.bubbleAtk = 0f;
                    s.bubbleFreq = 260f + (s.rng % 160u);
                }
            }

            // 9. Aurora: pure harmonic fifth pad (110 + 165 + 220 Hz, zero beating) + arctic breeze
            if (s.gAurora > 0.002f)
            {
                amb += s.lp1 * 0.30f * s.gAurora;
                s.padPh1 += twoPi * 110.0f * dt; if (s.padPh1 >= twoPi) s.padPh1 -= twoPi;
                s.padPh2 += twoPi * 165.0f * dt; if (s.padPh2 >= twoPi) s.padPh2 -= twoPi;
                s.padPh3 += twoPi * 220.0f * dt; if (s.padPh3 >= twoPi) s.padPh3 -= twoPi;
                float padLfo = 0.72f + 0.28f * MathF.Sin(s.lfo2);
                float pad = (MathF.Sin(s.padPh1) * 0.48f + MathF.Sin(s.padPh2) * 0.32f + MathF.Sin(s.padPh3) * 0.20f) * padLfo;
                amb += pad * 0.22f * s.gAurora;
            }

            // 10. Fireworks quiet night bed
            if (s.gFireworks > 0.002f) amb += s.brown * 0.28f * s.gFireworks;

            // 11. Confetti: bright gentle party chimes
            if (s.gConfetti > 0.002f)
            {
                amb += s.lp1 * 0.25f * s.gConfetti;
                if ((s.rng % 28000u) == 0 && s.chimeEnv < 0.04f)
                {
                    s.chimeEnv = 0.38f; s.chimeAtk = 0f;
                    s.chimeFreq = PentatonicHz[s.rng % (uint)PentatonicHz.Length] * 1.25f;
                }
            }

            float sample = amb * mixNorm * tierMul * 2250f;

            // --- Live Effect-Synced Event Voices (all with smooth attack ramps, zero clicks) ---
            if (s.thunderEnv > 0.002f)
            {
                s.thunderAtk = MathF.Min(1f, s.thunderAtk + dt * 16f);
                s.thunderPh += twoPi * (52f + 22f * s.thunderEnv) * dt;
                if (s.thunderPh >= twoPi) s.thunderPh -= twoPi;
                s.thunderSubLp += (pink - s.thunderSubLp) * 0.015f;
                float rumble = (MathF.Sin(s.thunderPh) * 0.45f + s.thunderSubLp * 1.85f) * s.thunderEnv * s.thunderAtk;
                sample += rumble * 5600f;
                s.thunderEnv *= 0.999965f;
            }

            if (s.fwWhistleEnv > 0.002f)
            {
                s.fwWhistleAtk = MathF.Min(1f, s.fwWhistleAtk + dt * 45f);
                s.fwWhistleFreq += 1900f * dt;
                s.fwWhistlePh += twoPi * s.fwWhistleFreq * dt;
                if (s.fwWhistlePh >= twoPi) s.fwWhistlePh -= twoPi;
                sample += MathF.Sin(s.fwWhistlePh) * s.fwWhistleEnv * s.fwWhistleAtk * 1550f;
                s.fwWhistleEnv *= 0.99982f;
            }

            if (s.fwBoomEnv > 0.002f || s.fwCrackleEnv > 0.002f)
            {
                s.fwBoomPh += twoPi * (46f + 36f * s.fwBoomEnv) * dt;
                if (s.fwBoomPh >= twoPi) s.fwBoomPh -= twoPi;
                float boom = (MathF.Sin(s.fwBoomPh) * 0.7f + s.brown * 0.9f) * s.fwBoomEnv * 4400f;
                float crackle = (((s.rng & 15u) == 0) ? s.lp2 : 0f) * s.fwCrackleEnv * 2600f;
                sample += boom + crackle;
                s.fwBoomEnv *= 0.99982f;
                s.fwCrackleEnv *= 0.99972f;
            }

            if (s.bubbleEnv > 0.002f)
            {
                s.bubbleAtk = MathF.Min(1f, s.bubbleAtk + dt * 180f);
                s.bubbleFreq += 6800f * dt;
                s.bubblePh += twoPi * s.bubbleFreq * dt;
                if (s.bubblePh >= twoPi) s.bubblePh -= twoPi;
                sample += MathF.Sin(s.bubblePh) * s.bubbleEnv * s.bubbleAtk * 2100f;
                s.bubbleEnv *= 0.9989f;
            }

            if (s.splashEnv > 0.002f)
            {
                s.splashAtk = MathF.Min(1f, s.splashAtk + dt * 120f);
                s.splashLp += (pink - s.splashLp) * 0.24f;
                sample += (s.lp2 - s.splashLp * 0.4f) * s.splashEnv * s.splashAtk * 1850f;
                s.splashEnv *= 0.9992f;
            }

            if (s.dropEnv > 0.002f)
            {
                s.dropPh += twoPi * s.dropFreq * dt;
                if (s.dropPh >= twoPi) s.dropPh -= twoPi;
                sample += MathF.Sin(s.dropPh) * s.dropEnv * 1100f;
                s.dropEnv *= 0.9986f;
            }

            if (s.birdEnv > 0.002f)
            {
                s.birdAtk = MathF.Min(1f, s.birdAtk + dt * 95f);
                s.birdFreq = Math.Clamp(s.birdFreq + s.birdSlope * dt, 1500f, 3600f);
                s.birdPh += twoPi * s.birdFreq * dt;
                if (s.birdPh >= twoPi) s.birdPh -= twoPi;
                sample += MathF.Sin(s.birdPh) * s.birdEnv * s.birdAtk * 1250f;
                s.birdEnv *= 0.9994f;
            }

            if (s.chimeEnv > 0.002f)
            {
                s.chimeAtk = MathF.Min(1f, s.chimeAtk + dt * 75f);
                s.chimePh += twoPi * s.chimeFreq * dt;
                if (s.chimePh >= twoPi) s.chimePh -= twoPi;
                sample += MathF.Sin(s.chimePh) * s.chimeEnv * s.chimeAtk * 1450f;
                s.chimeEnv *= 0.99984f;
            }

            // DC blocker + soft limiter for crystal-clear output
            float dcOut = sample - s.dcPrevIn + 0.997f * s.dcPrevOut;
            s.dcPrevIn = sample;
            s.dcPrevOut = dcOut;
            dcOut = dcOut / (1f + MathF.Abs(dcOut) * 0.000045f);
            p[i] = (short)Math.Clamp((int)dcOut, -20000, 20000);
        }
    }
}

// MARK: - Win32 plumbing

static unsafe class Program
{
    // --- constants
    const uint WS_POPUP = 0x80000000;
    const uint WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOPMOST = 0x8,
               WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const int GWL_EXSTYLE = -20, GWL_STYLE = -16;
    const uint WS_CAPTION = 0x00C00000, GW_OWNER = 4;
    const uint WM_DESTROY = 0x2, WM_CLOSE = 0x10, WM_SETTINGCHANGE = 0x1A, WM_TIMER = 0x113, WM_DISPLAYCHANGE = 0x7E, WM_DPICHANGED = 0x02E0, WM_POWERBROADCAST = 0x0218, WM_NULL = 0, WM_QUIT = 0x12,
               WM_APP = 0x8000, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONUP = 0x205,
               WM_MOUSEACTIVATE = 0x21, WM_SETCURSOR = 0x20, WM_CAPTURECHANGED = 0x215, WM_HOTKEY = 0x0312;
    const uint MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004;
    const int HOTKEY_ID = 1001, SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    const uint MONITOR_DEFAULTTONEAREST = 2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    const uint PM_REMOVE = 1, QS_ALLINPUT = 0x04FF;
    const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002, TIMER_ALL_ACCESS = 0x001F0003;
    const int MA_NOACTIVATE = 3, VK_LBUTTON = 1, IDC_ARROW = 32512, IDC_HAND = 32649;
    const uint MB_OK = 0, MB_ICONINFORMATION = 0x40, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
    const int TIMER_FRAME = 1, TIMER_GUIDE = 2;
    const uint WM_TRAY = WM_APP + 1;
    const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    const uint ULW_ALPHA = 2;
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
    const uint NIM_ADD = 0, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    const uint MF_STRING = 0, MF_CHECKED = 8, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100;
    const uint WM_ACTIVATE = 0x6, WM_PAINT = 0xF, WM_ERASEBKGND = 0x14, WM_MOUSEMOVE = 0x200, WM_MOUSEWHEEL = 0x20A, WM_MOUSELEAVE = 0x2A3, WM_KEYDOWN = 0x100;
    const int VK_ESCAPE = 0x1B, SPI_GETWORKAREA = 0x30, SRCCOPY = 0x00CC0020;
    const uint SPI_SETDESKWALLPAPER = 0x0014, SPI_GETDESKWALLPAPER = 0x0073, SPIF_UPDATEINIFILE = 0x01, SPIF_SENDCHANGE = 0x02;
    const int DT_CENTER = 1, DT_VCENTER = 4, DT_SINGLELINE = 0x20, DT_LEFT = 0;

    // --- structs
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEXW
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO { public int fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)]
    struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; public fixed byte rgbReserved[32]; }
    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    delegate IntPtr WndProcFn(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    // --- imports
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
                                         IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG msg, IntPtr hWnd, uint min, uint max, uint removeMsg);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjectsEx(uint nCount, IntPtr[] pHandles, uint dwMilliseconds, uint dwWakeMask, uint dwFlags);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint uPeriod);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string lpTimerName, uint dwFlags, uint dwDesiredAccess);
    [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr hObject);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc,
                                           ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hWnd, UIntPtr id);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLengthW(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string name);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string text);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("user32.dll")] static extern IntPtr LoadCursorW(IntPtr inst, IntPtr name);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, IntPtr bits);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT lpPaint);
    [DllImport("user32.dll")] static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT lpPaint);
    [DllImport("user32.dll")] static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint action, uint param, out RECT rc, uint winIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfoW(uint action, uint param, StringBuilder pvParam, uint winIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfoW(uint action, uint param, string pvParam, uint winIni);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int DrawTextW(IntPtr hdc, string text, int len, ref RECT rc, uint format);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFontW(int h, int w, int esc, int ori, int weight, uint italic, uint ul, uint strike,
                                     uint cs, uint op, uint cp, uint qual, uint pf, string face);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int index, IntPtr value);
    [DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("gdiplus.dll")] static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] static extern int GdipCreateBitmapFromFile(string filename, out IntPtr bitmap);
    [DllImport("gdiplus.dll")] static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, IntPtr scan0, out IntPtr bitmap);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageGraphicsContext(IntPtr image, out IntPtr graphics);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageWidth(IntPtr image, out uint width);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageHeight(IntPtr image, out uint height);
    [DllImport("gdiplus.dll")] static extern int GdipSetInterpolationMode(IntPtr graphics, int mode);
    [DllImport("gdiplus.dll")] static extern int GdipDrawImageRectRectI(IntPtr graphics, IntPtr image, int dstx, int dsty, int dstwidth, int dstheight, int srcx, int srcy, int srcwidth, int srcheight, int srcUnit, IntPtr imageAttributes, IntPtr callback, IntPtr callbackData);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapLockBits(IntPtr bitmap, ref GpRect rect, uint flags, int format, out BitmapData locked);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapUnlockBits(IntPtr bitmap, ref BitmapData locked);
    [DllImport("gdiplus.dll")] static extern int GdipDeleteGraphics(IntPtr graphics);
    [DllImport("gdiplus.dll")] static extern int GdipDisposeImage(IntPtr image);

    [StructLayout(LayoutKind.Sequential)] struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread; public int SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)] struct GpRect { public int X, Y, Width, Height; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapData { public uint Width, Height; public int Stride; public int PixelFormat; public IntPtr Scan0; public IntPtr Reserved; }

    // --- state
    static WndProcFn wndProc;                 // kept alive so the GC doesn't collect the callback
    static EnumWindowsProc enumProc;
    static IntPtr overlay, tray, popup, screenDC, memDC, dib, bits, trayIcon, gdipToken;
    static IntPtr popMemDC, popDib, popBits, fontNorm, fontSemi, fontSmall, fontHead;
    static int bw, bh, vx0, vy0, popW, popH;
    const float PopLogicalW = 560, PopLogicalH = 626;
    static int activeTab = 0;   // 0=Scene, 1=Toys, 2=Physics, 3=Vehicles, 4=Buddies, 5=Focus, 6=Power
    static string hoverId = "";
    static string activeSlider = null;
    static bool popTracking;
    static readonly List<(float x, float y, float w, float h, string id, Action act)> popHits = new();
    static readonly List<(string id, float x, float y, float w, float h, float curT, Action<float> onSlide)> popSliders = new();
    static readonly Dictionary<string, float> sliderVisPos = new();
    static readonly Dictionary<string, uint[]> popWpCache = new();
    struct PopParticle { public float X, Y, Vx, Vy, Sz, Phase, Alpha; public int Kind; }
    static readonly PopParticle[] popBgParticles = new PopParticle[56];
    static readonly float[] popCardHover = new float[15];
    static bool popBgInit;
    static SceneKind popVisTarget = SceneKind.Snow, popVisPrev = SceneKind.Snow;
    static float popVisBlend = 1f, popHoverFade = 0f, popHoverFlash = 0f;
    static float popAnimDt = 1f / 60f;
    static readonly List<(RECT rc, string text, uint color, IntPtr font, uint fmt)> popTexts = new();
    static float scale = 1;                   // physical pixels per logical pixel (DPI / 96)
    static SnowWorld world;
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double lastT, nextFsCheckAt, nextWeatherAt, nextPowerCheckAt;
    static bool paused, fsPaused, fsClipActive;
    static int fsClipX0, fsClipY0, fsClipX1, fsClipY1;
    static bool highRefresh144, autoPauseFsOn = true, hotkeyOn = true, multiMonitorOn, soundOn, liveWeatherOn;
    static bool powerSaverManual, autoPowerSaverOn = true, autoPowerSaverTriggered, hasSystemBattery, onBattery;
    static int powerSaverThreshold = 30, batteryPercent = 100;
    static bool EffectivePowerSaving => powerSaverManual || autoPowerSaverTriggered;
    static string liveWeatherLabel = "Live Weather: Off";
    static string statusNotice = "";
    static double statusNoticeUntil;
    static SceneKind? pendingLiveScene;
    static readonly object lwLock = new();
    static bool prevMouseDown, wasInPopupClick;
    static bool focusTimerRunning;
    static float focusRemainingSec = 25 * 60f;
    static bool hiResTimerActive;
    static IntPtr frameTimer;
    static bool sceneWallpaperOn = true;
    const int WallpapersPerScene = 20;
    static SceneKind lastWallpaperScene = (SceneKind)(-1);
    static int lastWallpaperVar = -1;
    static readonly int[] wpVariants = new int[16];
    static string origWallpaper = "";
    static bool wallpaperChangedByApp;
    static readonly object wpLock = new();
    static string queuedWallpaperPath;
    static bool wpWorkerBusy;
    static bool catching;                     // overlay currently takes mouse clicks (mouse over a snowball)
    static bool dragging;
    static IntPtr handCursor, arrowCursor;
    static float mouseX, mouseY;              // logical pixels
    static readonly Dictionary<string, string> settings = new();
    static readonly string settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinterIsComing", "settings.txt");
    static readonly List<Win> found = new();
    static readonly StringBuilder clsName = new(64);

    [STAThread]
    static void Main()
    {
        SetProcessDpiAwarenessContext((IntPtr)(-4));   // per-monitor DPI aware v2: real pixel coordinates
        IntPtr inst = GetModuleHandleW(null);

        wndProc = WndProc;
        enumProc = EnumProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = inst,
            hCursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512),
            lpszClassName = "WinterIsComingWnd",
        };
        RegisterClassExW(ref wc);

        bw = GetSystemMetrics(0);   // SM_CXSCREEN (primary monitor)
        bh = GetSystemMetrics(1);   // SM_CYSCREEN
        // Transparent, click-through, always on top, never takes focus, not in Alt+Tab
        overlay = CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                                  "WinterIsComingWnd", "WinterIsComing", WS_POPUP, 0, 0, bw, bh,
                                  IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        // A hidden window that owns the tray icon
        tray = CreateWindowExW(WS_EX_TOOLWINDOW, "WinterIsComingWnd", "WinterIsComing tray", WS_POPUP, 0, 0, 0, 0,
                               IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);

        uint dpi = GetDpiForWindow(overlay);
        scale = dpi > 0 ? dpi / 96f : 1;
        popW = (int)MathF.Ceiling(PopLogicalW * scale);
        popH = (int)MathF.Ceiling(PopLogicalH * scale);
        popup = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, "WinterIsComingWnd", "WinterIsComing Menu",
                                WS_POPUP, 0, 0, popW, popH, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        int cornerPref = 2;   // DWMWCP_ROUND (Windows 11 rounded corners)
        DwmSetWindowAttribute(popup, 33, ref cornerPref, 4);

        screenDC = GetDC(IntPtr.Zero);
        handCursor = LoadCursorW(IntPtr.Zero, (IntPtr)IDC_HAND);
        arrowCursor = LoadCursorW(IntPtr.Zero, (IntPtr)IDC_ARROW);
        CreateSurface();
        CreatePopupResources();
        LoadSettings();
        sceneWallpaperOn = SettingDefaultTrue("sceneWallpaper");
        highRefresh144 = Setting("hz144");
        autoPauseFsOn = Setting("autoPauseFs");
        hotkeyOn = SettingDefaultTrue("hotkeyOn");
        multiMonitorOn = Setting("multiMon");
        soundOn = SettingDefaultTrue("cozySound");
        liveWeatherOn = Setting("liveWeather");
        powerSaverManual = Setting("powerSaver");
        autoPowerSaverOn = SettingDefaultTrue("autoPowerSaver");
        powerSaverThreshold = Math.Clamp(SettingInt("powerSaverPct", 30), 10, 80);
        for (int wi = 0; wi < wpVariants.Length; wi++) wpVariants[wi] = Math.Clamp(SettingInt($"wpVar_{wi}", 0), 0, WallpapersPerScene - 1);
        if (multiMonitorOn) ApplyOverlayBounds(resizeWorld: false);
        UpdateTimerResolution();
        InitWallpaperState();
        int savedVeh = SettingInt("vehicle", 0);
        int savedScene = SettingInt("scene", (int)SceneKind.Snow);
        bool savedMixMode = Setting("mixMode");
        int savedMixMask = SettingInt("mixMask", 0);
        int savedMixPrimary = SettingInt("mixPrimary", (int)SceneKind.Snow);
        int savedLook = SettingInt("winLook", 0);
        int savedTrail = SettingInt("trail", 2);
        int savedLayer = SettingInt("layerWidth", 1);
        int savedSplash = SettingInt("sweepSplash", 2);
        int savedBuddy = SettingInt("buddyKind", 0);
        int savedBuddyCount = SettingInt("buddyCount", 5);
        int savedBuddyMask = SettingInt("buddyMask", 1);
        int savedDim = SettingInt("dimLevel", 1);
        int savedAmt = SettingInt("amount", 460);
        Cfg.TargetFlakes = Math.Clamp(savedAmt, 120, 1200);
        world = new SnowWorld(bw / scale, bh / scale)
        {
            LightsOn = Setting("fairyLights"),
            CraneOn = SettingDefaultTrue("snowCrane"),
            VehicleAuto = SettingDefaultTrue("vehicleAuto"),
            BuddiesOn = SettingDefaultTrue("buddiesOn"),
            BuddiesAuto = SettingDefaultTrue("buddiesAuto"),
            BuddyCount = Math.Clamp(savedBuddyCount, 0, 10),
            ManualMask = savedBuddyMask > 0 ? (savedBuddyMask & 0x3FF) : (1 << Math.Clamp(savedBuddy, 0, 9)),
            SkyEffectsOn = SettingDefaultTrue("skyEffects"),
            DayTintOn = Setting("dayTint"),
            ClickBurstOn = SettingDefaultTrue("clickBurst"),
            CampfireOn = SettingDefaultTrue("campfire"),
            FootprintsOn = SettingDefaultTrue("footprints"),
            RampJumpOn = SettingDefaultTrue("rampJump"),
            BuddyEmotesOn = SettingDefaultTrue("buddyEmotes"),
            ToyBallOn = SettingDefaultTrue("toyBall"),
            BuddyHatsOn = Setting("buddyHats"),
            BuddyPlayOn = SettingDefaultTrue("buddyPlay"),
            SlingshotOn = SettingDefaultTrue("slingshot"),
            FestivePropsOn = SettingDefaultTrue("festiveProps"),
            FullScreenSnowOn = SettingDefaultTrue("fullScreenSnow"),
            LayerBrushOn = Setting("layerBrush"),
            SnowballsOn = SettingDefaultTrue("snowballs"),
            WindowShakeOn = SettingDefaultTrue("winShake"),
            MouseTrailMode = Math.Clamp(savedTrail, 0, 3),
            SplashLevel = Math.Clamp(savedSplash, 0, 3),
            MouseSweepOn = SettingDefaultTrue("mouseSweep"),
            MouseRadius = Math.Clamp(SettingInt("mouseRadius", 56), 20, 140),
            DimmerOn = Setting("dimmer"),
            DimmerStrength = savedDim == 0 ? 0.20f : (savedDim == 2 ? 0.55f : 0.35f),
        };
        if (Enum.IsDefined(typeof(VehicleKind), savedVeh))
        {
            world.ManualVehicleKind = (VehicleKind)savedVeh;
            world.Crane.Kind = (VehicleKind)savedVeh;
        }
        if (Enum.IsDefined(typeof(SceneKind), savedScene)) world.SetScene((SceneKind)savedScene);
        if (savedMixMode)
        {
            int cleanMask = savedMixMask & SnowWorld.AllMixBits;
            var pm = Enum.IsDefined(typeof(SceneKind), savedMixPrimary) && SnowWorld.IsMixable((SceneKind)savedMixPrimary)
                ? (SceneKind)savedMixPrimary
                : (SnowWorld.IsMixable(world.Scene) ? world.Scene : SceneKind.Snow);
            if (cleanMask == 0) cleanMask = 1 << (int)pm;
            if ((cleanMask & (1 << (int)pm)) == 0)
            {
                foreach (var k in SnowWorld.MixableScenes) if ((cleanMask & (1 << (int)k)) != 0) { pm = k; break; }
            }
            world.MixMode = true;
            world.MixMask = cleanMask;
            world.PrimaryMixScene = pm;
            world.Scene = pm;
        }
        if (Enum.IsDefined(typeof(WindowLook), savedLook)) world.WinLook = (WindowLook)savedLook;
        if (settings.TryGetValue("layerScale", out var lsStr) && float.TryParse(lsStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float savedLayerScale))
            world.SetCustomLayerScale(savedLayerScale);
        else
            world.SetLayerLevel(savedLayer);
        world.SetFullScreenSnow(SettingDefaultTrue("fullScreenSnow"));
        SyncSceneWallpaper(force: true);
        SyncHotkey();
        CheckPowerStatus(0.0, force: true);
        CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
        if (liveWeatherOn) TriggerLiveWeatherFetch();

        ShowWindow(overlay, SW_SHOWNOACTIVATE);
        AddTrayIcon();
        // Show the how-to-play tips once, the very first time the app opens
        if (!Setting("seenGuide"))
        {
            SaveSetting("seenGuide", true);
            SetTimer(overlay, (UIntPtr)TIMER_GUIDE, 1000, IntPtr.Zero);
        }

        frameTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (frameTimer == IntPtr.Zero) frameTimer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
        IntPtr[] waitHandles = frameTimer != IntPtr.Zero ? new[] { frameTimer } : null;
        lastT = clock.Elapsed.TotalSeconds;
        double nextTick = lastT;

        while (true)
        {
            while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) return;
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            if (paused)
            {
                if (GetMessageW(out var msg, IntPtr.Zero, 0, 0) <= 0) return;
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
                lastT = clock.Elapsed.TotalSeconds;
                nextTick = lastT;
                continue;
            }
            if (fsPaused)
            {
                MsgWaitForMultipleObjectsEx(0, null, 450, QS_ALLINPUT, 0);
                CheckFullscreenPause(clock.Elapsed.TotalSeconds);
                lastT = clock.Elapsed.TotalSeconds;
                nextTick = lastT;
                continue;
            }

            double period = EffectivePowerSaving ? (1.0 / 24.0) : (highRefresh144 ? (1.0 / 144.0) : (1.0 / 60.0));
            double now = clock.Elapsed.TotalSeconds;
            if (now >= nextTick)
            {
                nextTick += period;
                if (nextTick < now - period * 2) nextTick = now + period;
                Tick();
                now = clock.Elapsed.TotalSeconds;
            }

            double remain = nextTick - now;
            if (remain > 0.0005)
            {
                if (EffectivePowerSaving)
                {
                    uint ms = (uint)Math.Max(1, (int)(remain * 1000.0));
                    MsgWaitForMultipleObjectsEx(0, null, ms, QS_ALLINPUT, 0);
                }
                else if (waitHandles != null)
                {
                    double sleepSec = Math.Max(0.0002, remain - (highRefresh144 ? 0.00035 : 0.001));
                    long due = -(long)(sleepSec * 10_000_000.0);
                    SetWaitableTimer(frameTimer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                    MsgWaitForMultipleObjectsEx(1, waitHandles, (uint)Math.Max(1, (int)(sleepSec * 1000) + 2), QS_ALLINPUT, 0);
                }
                else
                {
                    uint ms = (uint)Math.Max(1, (int)(remain * 1000.0));
                    MsgWaitForMultipleObjectsEx(0, null, ms, QS_ALLINPUT, 0);
                }
            }
            else if (highRefresh144 && !EffectivePowerSaving && remain > 0)
            {
                System.Threading.Thread.SpinWait(64);
            }
        }
    }

    static void ToggleUserPause()
    {
        paused = !paused;
        if (paused) { EndDrag(); SetCatching(false); }
        UpdateTimerResolution();
        ShowWindow(overlay, (paused || fsPaused) ? SW_HIDE : SW_SHOWNOACTIVATE);
        CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
    }

    static void CheckPowerStatus(double now, bool force = false)
    {
        if (!force && now < nextPowerCheckAt) return;
        nextPowerCheckAt = now + 2.0;
        bool prevAuto = autoPowerSaverTriggered, prevEff = EffectivePowerSaving;
        int prevBatt = batteryPercent;
        bool prevOnBatt = onBattery, prevHasBatt = hasSystemBattery;
        try
        {
            if (GetSystemPowerStatus(out var sps))
            {
                hasSystemBattery = (sps.BatteryFlag & 128) == 0 && sps.BatteryLifePercent <= 100;
                onBattery = hasSystemBattery && sps.ACLineStatus == 0;
                batteryPercent = hasSystemBattery ? (int)sps.BatteryLifePercent : 100;
            }
        }
        catch { }

        if (!autoPowerSaverOn || !hasSystemBattery || !onBattery)
        {
            autoPowerSaverTriggered = false;
        }
        else
        {
            if (!autoPowerSaverTriggered && batteryPercent <= powerSaverThreshold)
                autoPowerSaverTriggered = true;
            else if (autoPowerSaverTriggered && batteryPercent > powerSaverThreshold + 2)
                autoPowerSaverTriggered = false;
        }

        bool eff = EffectivePowerSaving;
        if (world != null && world.PowerSaving != eff) world.PowerSaving = eff;
        if (eff != prevEff || force)
        {
            UpdateTimerResolution();
            CozySound.Sync(soundOn && !paused && !fsPaused && !eff, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
        }
        if ((eff != prevEff || autoPowerSaverTriggered != prevAuto || batteryPercent != prevBatt || onBattery != prevOnBatt || hasSystemBattery != prevHasBatt)
            && popup != IntPtr.Zero && IsWindowVisible(popup) && (activeTab == 5 || activeTab == 6))
        {
            InvalidateRect(popup, IntPtr.Zero, false);
        }
    }

    static void SyncHotkey()
    {
        try
        {
            UnregisterHotKey(tray, HOTKEY_ID);
            if (hotkeyOn) RegisterHotKey(tray, HOTKEY_ID, MOD_CONTROL | MOD_SHIFT, 0x57); // Ctrl+Shift+W
        }
        catch { }
    }

    static void ApplyOverlayBounds(bool resizeWorld = true)
    {
        if (multiMonitorOn)
        {
            vx0 = GetSystemMetrics(SM_XVIRTUALSCREEN);
            vy0 = GetSystemMetrics(SM_YVIRTUALSCREEN);
            bw = Math.Max(320, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            bh = Math.Max(240, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        }
        else
        {
            vx0 = 0; vy0 = 0;
            bw = Math.Max(320, GetSystemMetrics(0));
            bh = Math.Max(240, GetSystemMetrics(1));
        }
        SetWindowPos(overlay, IntPtr.Zero, vx0, vy0, bw, bh, SWP_NOZORDER | SWP_NOACTIVATE);
        uint dpi = GetDpiForWindow(overlay);
        if (dpi > 0) scale = dpi / 96f;
        CreateSurface();
        if (resizeWorld && world != null) world.Resize(bw / scale, bh / scale);
    }

    static void CheckFullscreenPause(double now)
    {
        if (now < nextFsCheckAt) return;
        nextFsCheckAt = now + 0.65;
        bool wantFs = false;
        bool wantClip = false;
        int cx0 = 0, cy0 = 0, cx1 = 0, cy1 = 0;
        if (autoPauseFsOn && !paused)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != overlay && fg != popup && fg != tray && !IsIconic(fg))
                {
                    clsName.Clear();
                    GetClassNameW(fg, clsName, clsName.Capacity);
                    string cls = clsName.ToString();
                    if (cls != "Progman" && cls != "WorkerW" && cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd")
                    {
                        if (GetWindowRect(fg, out RECT rc))
                        {
                            IntPtr mon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
                            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                            if (mon != IntPtr.Zero && GetMonitorInfoW(mon, ref mi))
                            {
                                bool covers = rc.Left <= mi.rcMonitor.Left && rc.Top <= mi.rcMonitor.Top &&
                                              rc.Right >= mi.rcMonitor.Right && rc.Bottom >= mi.rcMonitor.Bottom;
                                long style = GetWindowLongPtrW(fg, GWL_STYLE).ToInt64();
                                bool borderlessOrFull = (style & WS_CAPTION) != WS_CAPTION || covers;
                                if (covers && borderlessOrFull)
                                {
                                    bool multi = multiMonitorOn && GetSystemMetrics(80) > 1;
                                    bool coversAll = rc.Left <= vx0 && rc.Top <= vy0 && rc.Right >= vx0 + bw && rc.Bottom >= vy0 + bh;
                                    if (!multi || coversAll) wantFs = true;
                                    else
                                    {
                                        wantClip = true;
                                        cx0 = Math.Clamp(mi.rcMonitor.Left - vx0, 0, bw);
                                        cy0 = Math.Clamp(mi.rcMonitor.Top - vy0, 0, bh);
                                        cx1 = Math.Clamp(mi.rcMonitor.Right - vx0, 0, bw);
                                        cy1 = Math.Clamp(mi.rcMonitor.Bottom - vy0, 0, bh);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }
        fsClipActive = wantClip;
        fsClipX0 = cx0; fsClipY0 = cy0; fsClipX1 = cx1; fsClipY1 = cy1;
        if (wantFs != fsPaused)
        {
            fsPaused = wantFs;
            if (fsPaused) { EndDrag(); SetCatching(false); }
            UpdateTimerResolution();
            ShowWindow(overlay, (paused || fsPaused) ? SW_HIDE : SW_SHOWNOACTIVATE);
            CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
        }
    }

    static readonly HttpClient weatherHttp = new() { Timeout = TimeSpan.FromSeconds(7) };

    static void TriggerLiveWeatherFetch()
    {
        nextWeatherAt = clock.Elapsed.TotalSeconds + 1200.0;
        liveWeatherLabel = "Live Weather: Fetching...";
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://wttr.in/?format=j1");
                req.Headers.UserAgent.ParseAdd("WinterIsComing/2.0");
                using var resp = weatherHttp.SendAsync(req).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) { lock (lwLock) liveWeatherLabel = "Live Weather: Unavailable"; return; }
                string json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(json);
                var cc = doc.RootElement.GetProperty("current_condition")[0];
                int code = int.TryParse(cc.GetProperty("weatherCode").GetString(), out int wc) ? wc : 113;
                string tempC = cc.GetProperty("temp_C").GetString() ?? "";
                string desc = cc.GetProperty("weatherDesc")[0].GetProperty("value").GetString() ?? "Clear";
                string area = "";
                if (doc.RootElement.TryGetProperty("nearest_area", out var na) && na.GetArrayLength() > 0)
                    area = na[0].GetProperty("areaName")[0].GetProperty("value").GetString() ?? "";
                bool nightNow = DateTime.Now.Hour >= 19 || DateTime.Now.Hour < 6;
                SceneKind mapped = MapWeatherCode(code, nightNow);
                lock (lwLock)
                {
                    liveWeatherLabel = string.IsNullOrEmpty(area) ? $"{tempC}°C {desc}" : $"{tempC}°C {desc} • {area}";
                    if (liveWeatherOn) pendingLiveScene = mapped;
                }
            }
            catch
            {
                lock (lwLock) liveWeatherLabel = "Live Weather: Offline";
            }
        });
    }

    static SceneKind MapWeatherCode(int code, bool night)
    {
        if (code is 200 or 386 or 389 or 392 or 395) return SceneKind.Storm;
        if (code is 179 or 182 or 185 or 227 or 230 or 323 or 326 or 329 or 332 or 335 or 338 or 368 or 371) return SceneKind.Snow;
        if (code is 176 or 263 or 266 or 281 or 284 or 293 or 296 or 299 or 302 or 305 or 308 or 311 or 314 or 317 or 320 or 353 or 356 or 359 or 362 or 365) return SceneKind.Rain;
        if (code is 143 or 248 or 260) return SceneKind.Wind;
        if (code == 113) return night ? SceneKind.Stars : SceneKind.Sun;
        return night ? SceneKind.Fireflies : SceneKind.Wind;
    }

    static void UpdateTimerResolution()
    {
        bool need = highRefresh144 && !paused && !fsPaused && !EffectivePowerSaving;
        if (need && !hiResTimerActive) { timeBeginPeriod(1); hiResTimerActive = true; }
        else if (!need && hiResTimerActive) { timeEndPeriod(1); hiResTimerActive = false; }
    }

    static void CreateSurface()
    {
        if (memDC == IntPtr.Zero) memDC = CreateCompatibleDC(IntPtr.Zero);
        if (dib != IntPtr.Zero) DeleteObject(dib);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = bw, biHeight = -bh,   // negative = top-down rows
                biPlanes = 1, biBitCount = 32, biCompression = 0,
            }
        };
        dib = CreateDIBSection(memDC, ref bmi, 0, out bits, IntPtr.Zero, 0);
        SelectObject(memDC, dib);
    }

    static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (hWnd == popup)
        {
            switch (msg)
            {
                case WM_ACTIVATE:
                    if ((wParam.ToInt64() & 0xFFFF) == 0) { if (activeSlider != null) { activeSlider = null; ReleaseCapture(); } HidePopup(); }
                    return IntPtr.Zero;
                case WM_KEYDOWN:
                    if ((int)wParam == VK_ESCAPE) HidePopup();
                    return IntPtr.Zero;
                case WM_MOUSEMOVE:
                    if (!popTracking)
                    {
                        var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = popup };
                        TrackMouseEvent(ref tme);
                        popTracking = true;
                    }
                    OnPopupMouseMove((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                    return IntPtr.Zero;
                case WM_MOUSEWHEEL:
                {
                    float notches = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120f;
                    if (notches != 0f)
                    {
                        GetCursorPos(out POINT pt);
                        ScreenToClient(popup, ref pt);
                        float lx = pt.X / scale, ly = pt.Y / scale;
                        bool slid = false;
                        for (int i = popSliders.Count - 1; i >= 0; i--)
                        {
                            var sl = popSliders[i];
                            if (ly >= sl.y - 6f && ly <= sl.y + sl.h + 6f)
                            {
                                sl.onSlide(Math.Clamp(sl.curT + notches * 0.04f, 0f, 1f));
                                FlushSettings();
                                InvalidateRect(popup, IntPtr.Zero, false);
                                slid = true;
                                break;
                            }
                        }
                        if (!slid && ly >= 44f && ly <= 84f)
                        {
                            activeTab = (activeTab + (notches < 0 ? 1 : 6)) % 7;
                            InvalidateRect(popup, IntPtr.Zero, false);
                        }
                    }
                    return IntPtr.Zero;
                }
                case WM_MOUSELEAVE:
                    popTracking = false;
                    if (activeSlider == null && hoverId != "") { hoverId = ""; InvalidateRect(popup, IntPtr.Zero, false); }
                    return IntPtr.Zero;
                case WM_SETCURSOR:
                    SetCursor((hoverId != "" || activeSlider != null) ? handCursor : arrowCursor);
                    return (IntPtr)1;
                case WM_LBUTTONDOWN:
                    OnPopupClick((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF));
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    if (activeSlider != null)
                    {
                        activeSlider = null;
                        ReleaseCapture();
                        FlushSettings();
                        InvalidateRect(popup, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                case WM_ERASEBKGND:
                    return (IntPtr)1;
                case WM_PAINT:
                    PaintPopup();
                    return IntPtr.Zero;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        switch (msg)
        {
            case WM_TIMER:
                if (hWnd != overlay) return IntPtr.Zero;
                if ((long)wParam == TIMER_GUIDE) { KillTimer(overlay, (UIntPtr)TIMER_GUIDE); ShowGuide(); }
                else Tick();
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                return (IntPtr)MA_NOACTIVATE;           // grabbing a snowball never steals focus from your apps
            case WM_SETCURSOR:
                if (hWnd == overlay) { SetCursor(handCursor); return (IntPtr)1; }
                break;
            case WM_LBUTTONDOWN:
                if (hWnd == overlay)
                {
                    UpdateMouse();
                    if (world.MouseDown(mouseX, mouseY)) { dragging = true; SetCapture(overlay); }
                }
                return IntPtr.Zero;
            case WM_LBUTTONUP:
                if (hWnd == overlay) EndDrag();
                else break;
                return IntPtr.Zero;
            case WM_CAPTURECHANGED:
                if (hWnd == overlay && dragging) EndDrag();
                return IntPtr.Zero;
            case WM_POWERBROADCAST:
                CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);
                break;
            case WM_DISPLAYCHANGE:
            case WM_DPICHANGED:
                if (hWnd == overlay) ApplyOverlayBounds(resizeWorld: true);
                return IntPtr.Zero;
            case WM_SETTINGCHANGE:
                if (hWnd == overlay && wParam == (IntPtr)0x002F) ApplyOverlayBounds(resizeWorld: true);
                break;
            case WM_HOTKEY:
                if ((int)wParam == HOTKEY_ID) ToggleUserPause();
                return IntPtr.Zero;
            case WM_TRAY:
                uint ev = (uint)(lParam.ToInt64() & 0xFFFF);
                if (ev == WM_RBUTTONUP || ev == WM_LBUTTONUP) TogglePopup();
                return IntPtr.Zero;
            case WM_CLOSE:
                if (hWnd == overlay || hWnd == tray) { Quit(); return IntPtr.Zero; }
                break;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    static void Tick()
    {
        double now = clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - lastT, 1.0 / 360.0, 1.0 / 12.0);
        lastT = now;
        CheckPowerStatus(now);
        CheckFullscreenPause(now);
        if (paused || fsPaused) return;

        if (liveWeatherOn)
        {
            if (now >= nextWeatherAt) TriggerLiveWeatherFetch();
            SceneKind? nextLive = null;
            lock (lwLock) { nextLive = pendingLiveScene; pendingLiveScene = null; }
            if (nextLive.HasValue && world.Scene != nextLive.Value)
            {
                world.SetScene(nextLive.Value);
                SaveSettingRaw("scene", ((int)nextLive.Value).ToString());
                if (popup != IntPtr.Zero && IsWindowVisible(popup)) InvalidateRect(popup, IntPtr.Zero, false);
            }
        }

        if (focusTimerRunning)
        {
            focusRemainingSec -= dt;
            if (focusRemainingSec <= 0f)
            {
                focusRemainingSec = 0f;
                focusTimerRunning = false;
                world.TriggerCelebration();
                if (popup != IntPtr.Zero && IsWindowVisible(popup)) InvalidateRect(popup, IntPtr.Zero, false);
            }
            else if (popup != IntPtr.Zero && IsWindowVisible(popup) && activeTab == 5)
            {
                if (((int)(focusRemainingSec + dt)) != (int)focusRemainingSec)
                    InvalidateRect(popup, IntPtr.Zero, false);
            }
        }

        UpdateMouse();
        bool mouseDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        if (mouseDown && !prevMouseDown)
        {
            wasInPopupClick = popup != IntPtr.Zero && IsWindowVisible(popup);
            if (!wasInPopupClick && !dragging && !world.WantsMouse(mouseX, mouseY))
                world.TriggerClickBurst(mouseX, mouseY);
        }
        prevMouseDown = mouseDown;

        // Safety net: if the button was released somewhere we didn't hear about, let go of the ball
        if (dragging && !mouseDown) EndDrag();
        world.Update(dt, ReadWindows, ReadGroundSpans, mouseX, mouseY);
        SyncSceneWallpaper();
        CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
        bool inFsClip = fsClipActive && mouseX * scale >= fsClipX0 && mouseX * scale < fsClipX1 && mouseY * scale >= fsClipY0 && mouseY * scale < fsClipY1;
        SetCatching(!inFsClip && world.WantsMouse(mouseX, mouseY));
        Render.World((uint*)bits, bw, bh, world, scale);
        if (fsClipActive && fsClipX1 > fsClipX0 && fsClipY1 > fsClipY0)
        {
            int x0 = Math.Clamp(fsClipX0, 0, bw), x1 = Math.Clamp(fsClipX1, 0, bw);
            int y0 = Math.Clamp(fsClipY0, 0, bh), y1 = Math.Clamp(fsClipY1, 0, bh);
            int spanW = x1 - x0;
            if (spanW > 0)
                for (int py = y0; py < y1; py++)
                    new Span<uint>((uint*)bits + py * bw + x0, spanW).Clear();
        }

        if (popup != IntPtr.Zero && IsWindowVisible(popup))
        {
            popAnimDt = dt;
            InvalidateRect(popup, IntPtr.Zero, false);
        }

        var dst = new POINT { X = vx0, Y = vy0 };
        var src = new POINT();
        var size = new SIZE { cx = bw, cy = bh };
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };   // AC_SRC_ALPHA
        UpdateLayeredWindow(overlay, screenDC, ref dst, ref size, memDC, ref src, 0, ref blend, ULW_ALPHA);
    }

    // MARK: Mouse

    static void UpdateMouse()
    {
        GetCursorPos(out POINT pt);
        mouseX = (pt.X - vx0) / scale;
        mouseY = (pt.Y - vy0) / scale;
    }

    static void EndDrag()
    {
        if (!dragging) return;
        dragging = false;
        world.MouseUp();
        ReleaseCapture();
    }

    /// The overlay is click-through (WS_EX_TRANSPARENT) except while the mouse is over a snowball,
    /// so you can grab the ball without clicking whatever is underneath.
    static void SetCatching(bool on)
    {
        if (on == catching) return;
        catching = on;
        long ex = GetWindowLongPtrW(overlay, GWL_EXSTYLE).ToInt64();
        ex = on ? ex & ~(long)WS_EX_TRANSPARENT : ex | WS_EX_TRANSPARENT;
        SetWindowLongPtrW(overlay, GWL_EXSTYLE, (IntPtr)ex);
        if (!on) SetCursor(arrowCursor);
    }

    // MARK: Settings (a tiny key=value file in %APPDATA%\WinterIsComing)

    static string WallpaperBaseName(SceneKind eff) => eff switch
    {
        SceneKind.Snow => "snow",
        SceneKind.Rain => "rain",
        SceneKind.Storm => "storm",
        SceneKind.Wind => "wind",
        SceneKind.Sun => "sun",
        SceneKind.Stars => "stars",
        SceneKind.Fireworks => "fireworks",
        SceneKind.Aurora => "aurora",
        SceneKind.Leaves => "leaves",
        SceneKind.Blossoms => "blossoms",
        SceneKind.Bubbles => "bubbles",
        SceneKind.Confetti => "confetti",
        SceneKind.Fireflies => "fireflies",
        _ => null
    };

    static string ResolveWallpaperFile(string sceneFolder, string file)
    {
        if (file == null) return null;
        string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        foreach (var root in new[] { exeDir, AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(root)) continue;
            string pSub = Path.Combine(root, "wallpapers", sceneFolder, file);
            if (File.Exists(pSub)) return pSub;
            string pFlat = Path.Combine(root, "wallpapers", file);
            if (File.Exists(pFlat)) return pFlat;
        }
        string appDataWp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinterIsComing", "wallpapers");
        string tempWp = Path.Combine(Path.GetTempPath(), "WinterIsComing", "wallpapers");
        string p3 = Path.Combine(appDataWp, sceneFolder, file);
        string p4 = Path.Combine(tempWp, sceneFolder, file);
        if (File.Exists(p3)) return p3;
        if (File.Exists(p4)) return p4;
        string p3Flat = Path.Combine(appDataWp, file);
        string p4Flat = Path.Combine(tempWp, file);
        if (File.Exists(p3Flat)) return p3Flat;
        if (File.Exists(p4Flat)) return p4Flat;
        try
        {
            using var res = typeof(Program).Assembly.GetManifestResourceStream("WinterIsComing.wallpapers." + file);
            if (res != null)
            {
                foreach (var target in new[] { p3, p4 })
                {
                    try
                    {
                        if (!File.Exists(target) || new FileInfo(target).Length != res.Length)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            res.Position = 0;
                            using var fs = File.Create(target);
                            res.CopyTo(fs);
                        }
                        return target;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return null;
    }

    static string ResolveWallpaperPath(SceneKind eff)
    {
        string baseName = WallpaperBaseName(eff);
        if (baseName == null) return null;
        int idx = Math.Clamp(wpVariants[(int)eff], 0, WallpapersPerScene - 1);
        if (idx > 0)
        {
            string vPath = ResolveWallpaperFile(baseName, $"{baseName}_{idx + 1}.jpg");
            if (vPath != null) return vPath;
        }
        return ResolveWallpaperFile(baseName, baseName + ".jpg");
    }

    static void CycleWallpaper(int delta)
    {
        var eff = world.WallpaperScene;
        if (WallpaperBaseName(eff) == null) return;
        int idx = (wpVariants[(int)eff] + delta + WallpapersPerScene) % WallpapersPerScene;
        wpVariants[(int)eff] = idx;
        SaveSettingRaw($"wpVar_{(int)eff}", idx.ToString());
        if (!sceneWallpaperOn) { sceneWallpaperOn = true; SaveSetting("sceneWallpaper", true); }
        SyncSceneWallpaper(force: true);
    }

    static void InitWallpaperState()
    {
        try
        {
            var sb = new StringBuilder(512);
            SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0);
            string cur = sb.ToString().Trim();
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            string d1 = Path.Combine(exeDir, "wallpapers");
            string d2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinterIsComing", "wallpapers");
            string d3 = Path.Combine(Path.GetTempPath(), "WinterIsComing", "wallpapers");
            bool isOurs = !string.IsNullOrEmpty(cur) &&
                (cur.StartsWith(d1, StringComparison.OrdinalIgnoreCase) || cur.StartsWith(d2, StringComparison.OrdinalIgnoreCase) || cur.StartsWith(d3, StringComparison.OrdinalIgnoreCase));
            if (!isOurs && !string.IsNullOrEmpty(cur))
            {
                origWallpaper = cur;
                SaveSettingRaw("origWallpaper", cur);
            }
            else if (settings.TryGetValue("origWallpaper", out var saved))
            {
                origWallpaper = saved;
            }
        }
        catch { }
    }

    static void QueueWallpaper(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (wpLock)
        {
            queuedWallpaperPath = path;
            if (wpWorkerBusy) return;
            wpWorkerBusy = true;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            while (true)
            {
                string next;
                lock (wpLock)
                {
                    next = queuedWallpaperPath;
                    queuedWallpaperPath = null;
                    if (next == null) { wpWorkerBusy = false; return; }
                }
                try { SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, next, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE); }
                catch { }
            }
        });
    }

    static void SyncSceneWallpaper(bool force = false)
    {
        var eff = world.WallpaperScene;
        int curVar = (int)eff >= 0 && (int)eff < wpVariants.Length ? wpVariants[(int)eff] : 0;
        if (!force && eff == lastWallpaperScene && curVar == lastWallpaperVar) return;
        lastWallpaperScene = eff;
        lastWallpaperVar = curVar;

        if (!sceneWallpaperOn || eff == SceneKind.Off)
        {
            if (wallpaperChangedByApp && !string.IsNullOrEmpty(origWallpaper) && File.Exists(origWallpaper))
            {
                wallpaperChangedByApp = false;
                QueueWallpaper(origWallpaper);
            }
            return;
        }

        string path = ResolveWallpaperPath(eff);
        if (path != null)
        {
            wallpaperChangedByApp = true;
            QueueWallpaper(path);
        }
    }

    static void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            foreach (var line in File.ReadAllLines(settingsPath))
            {
                int i = line.IndexOf('=');
                if (i > 0) settings[line[..i].Trim()] = line[(i + 1)..].Trim();
            }
        }
        catch { /* no settings yet, or unreadable: use the defaults */ }
    }

    static bool Setting(string key) => settings.TryGetValue(key, out var v) && v == "1";

    static bool SettingDefaultTrue(string key) => !settings.TryGetValue(key, out var v) || v == "1";

    static int SettingInt(string key, int fallback) =>
        settings.TryGetValue(key, out var v) && int.TryParse(v, out int n) ? n : fallback;

    static void SaveSetting(string key, bool value) => SaveSettingRaw(key, value ? "1" : "0");

    static void SaveSettingRaw(string key, string value)
    {
        settings[key] = value;
        FlushSettings();
    }

    static void FlushSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            var lines = new List<string>();
            foreach (var kv in settings) lines.Add(kv.Key + "=" + kv.Value);
            File.WriteAllLines(settingsPath, lines);
        }
        catch { /* not being able to remember a setting is not worth crashing over */ }
    }

    static void SaveSceneAndMixSettings()
    {
        settings["scene"] = ((int)world.Scene).ToString();
        settings["mixMode"] = world.MixMode ? "1" : "0";
        settings["mixMask"] = world.MixMask.ToString();
        settings["mixPrimary"] = ((int)world.PrimaryMixScene).ToString();
        FlushSettings();
    }

    static void SaveAllCurrentSettings(string notice = null)
    {
        int dimIdx = world.DimmerStrength <= 0.25f ? 0 : (world.DimmerStrength >= 0.45f ? 2 : 1);
        settings["scene"] = ((int)world.Scene).ToString();
        settings["mixMode"] = world.MixMode ? "1" : "0";
        settings["mixMask"] = world.MixMask.ToString();
        settings["mixPrimary"] = ((int)world.PrimaryMixScene).ToString();
        settings["winLook"] = ((int)world.WinLook).ToString();
        settings["fairyLights"] = world.LightsOn ? "1" : "0";
        settings["skyEffects"] = world.SkyEffectsOn ? "1" : "0";
        settings["dayTint"] = world.DayTintOn ? "1" : "0";
        settings["mouseSweep"] = world.MouseSweepOn ? "1" : "0";
        settings["mouseRadius"] = ((int)MathF.Round(world.MouseRadius)).ToString();
        settings["snowballs"] = world.SnowballsOn ? "1" : "0";
        settings["winShake"] = world.WindowShakeOn ? "1" : "0";
        settings["clickBurst"] = world.ClickBurstOn ? "1" : "0";
        settings["campfire"] = world.CampfireOn ? "1" : "0";
        settings["footprints"] = world.FootprintsOn ? "1" : "0";
        settings["trail"] = world.MouseTrailMode.ToString();
        settings["layerWidth"] = world.LayerLevel.ToString();
        settings["layerScale"] = world.CustomLayerScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        settings["sweepSplash"] = world.SplashLevel.ToString();
        settings["snowCrane"] = world.CraneOn ? "1" : "0";
        settings["vehicleAuto"] = world.VehicleAuto ? "1" : "0";
        settings["vehicle"] = ((int)world.Crane.Kind).ToString();
        settings["rampJump"] = world.RampJumpOn ? "1" : "0";
        settings["buddiesOn"] = world.BuddiesOn ? "1" : "0";
        settings["buddiesAuto"] = world.BuddiesAuto ? "1" : "0";
        settings["buddyCount"] = world.BuddyCount.ToString();
        settings["buddyMask"] = world.ManualMask.ToString();
        settings["buddyEmotes"] = world.BuddyEmotesOn ? "1" : "0";
        settings["toyBall"] = world.ToyBallOn ? "1" : "0";
        settings["buddyHats"] = world.BuddyHatsOn ? "1" : "0";
        settings["buddyPlay"] = world.BuddyPlayOn ? "1" : "0";
        settings["slingshot"] = world.SlingshotOn ? "1" : "0";
        settings["festiveProps"] = world.FestivePropsOn ? "1" : "0";
        settings["fullScreenSnow"] = world.FullScreenSnowOn ? "1" : "0";
        settings["layerBrush"] = world.LayerBrushOn ? "1" : "0";
        for (int wi = 0; wi < wpVariants.Length; wi++) settings[$"wpVar_{wi}"] = wpVariants[wi].ToString();
        settings["amount"] = Cfg.TargetFlakes.ToString();
        settings["dimmer"] = world.DimmerOn ? "1" : "0";
        settings["dimLevel"] = dimIdx.ToString();
        settings["liveWeather"] = liveWeatherOn ? "1" : "0";
        settings["cozySound"] = soundOn ? "1" : "0";
        settings["autoPauseFs"] = autoPauseFsOn ? "1" : "0";
        settings["hotkeyOn"] = hotkeyOn ? "1" : "0";
        settings["sceneWallpaper"] = sceneWallpaperOn ? "1" : "0";
        settings["multiMon"] = multiMonitorOn ? "1" : "0";
        settings["hz144"] = highRefresh144 ? "1" : "0";
        settings["powerSaver"] = powerSaverManual ? "1" : "0";
        settings["autoPowerSaver"] = autoPowerSaverOn ? "1" : "0";
        settings["powerSaverPct"] = powerSaverThreshold.ToString();
        FlushSettings();
        statusNotice = notice ?? "Saved permanently! App always opens on this setup.";
        statusNoticeUntil = clock.Elapsed.TotalSeconds + 4.5;
    }

    static void ApplyBestDefaults()
    {
        if (paused) paused = false;
        world.MixMode = false;
        world.MixMask = 0;
        world.PrimaryMixScene = SceneKind.Snow;
        world.SetScene(SceneKind.Snow);
        world.WinLook = WindowLook.Frost;
        world.LightsOn = true;
        world.SkyEffectsOn = true;
        world.DayTintOn = false;
        world.MouseSweepOn = true;
        world.MouseRadius = 56f;
        world.SnowballsOn = true;
        world.WindowShakeOn = true;
        world.ClickBurstOn = true;
        world.CampfireOn = true;
        world.FootprintsOn = true;
        world.MouseTrailMode = 2;       // Golden sparkles
        world.SetLayerLevel(1);         // Normal balanced snow/water depth
        world.SplashLevel = 2;          // Normal splash
        world.SetCraneEnabled(true);
        world.VehicleAuto = true;
        world.ManualVehicleKind = VehicleKind.PickupTruck;
        world.Crane.Kind = VehicleKind.Bulldozer;
        world.RampJumpOn = true;
        world.BuddiesOn = true;
        world.BuddiesAuto = true;
        world.BuddyCount = 5;
        world.ManualMask = 1;
        world.BuddyEmotesOn = true;
        world.ToyBallOn = true;
        world.BuddyHatsOn = false;
        world.BuddyPlayOn = true;
        world.SetSlingshotEnabled(true);
        world.FestivePropsOn = true;
        world.SetFullScreenSnow(true);
        world.LayerBrushOn = false;
        Array.Clear(wpVariants);
        Cfg.TargetFlakes = 460;
        world.DimmerOn = false;
        world.DimmerStrength = 0.35f;

        liveWeatherOn = false;
        lock (lwLock) liveWeatherLabel = "Live Weather: Off";
        soundOn = true;
        autoPauseFsOn = false;
        hotkeyOn = true;
        sceneWallpaperOn = true;
        bool monChanged = multiMonitorOn;
        multiMonitorOn = false;
        highRefresh144 = false;
        powerSaverManual = false;
        autoPowerSaverOn = true;
        powerSaverThreshold = 30;
        CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);

        if (monChanged) ApplyOverlayBounds(resizeWorld: true);
        UpdateTimerResolution();
        SyncHotkey();
        ShowWindow(overlay, fsPaused ? SW_HIDE : SW_SHOWNOACTIVATE);
        SyncSceneWallpaper(force: true);
        CozySound.Sync(false, world.WallpaperScene);
        SaveAllCurrentSettings("Best Default preset applied & saved!");
    }

    /// A small how-to-play note: the app has no window, so this is where people learn the tricks
    static void ShowGuide()
    {
        const string text =
            "It's snowing on your desktop! Here's what you can do:\n\n" +
            "•  Roll a snowball: slide your mouse sideways over snow\n" +
            "•  Push it: roll one snowball into another\n" +
            "•  Carry it: hold the left mouse button on a snowball and drag\n" +
            "•  Build a snowman: stack three snowballs (or click Spawn Big Snowman in Effects)\n" +
            "•  Gulail (Slingshot): drag the pouch to aim & shoot snowmen, gifts & jingle bells!\n" +
            "•  Festive Gifts & Bells: Santa drops parachute gifts you can click or shoot\n" +
            "•  Make snow fly: drag a window\n" +
            "•  Snow vehicle: pushes snow off windows onto the taskbar; drag & drop it anywhere\n" +
            "•  Hang fairy lights: tray icon → Fairy lights\n\n" +
            "Find everything under the ❄ icon in the system tray (bottom right; click ^ if you don't see it).";
        MessageBoxW(IntPtr.Zero, text, "Welcome to WinterIsComing ❄", MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);
    }

    // MARK: Windows on screen

    static List<Win> ReadWindows()
    {
        found.Clear();
        EnumWindows(enumProc, IntPtr.Zero);       // top-level windows, front to back
        return found;
    }

    static bool EnumProc(IntPtr h, IntPtr _)
    {
        if (h == overlay || h == tray || h == popup) return true;
        if (!IsWindowVisible(h) || IsIconic(h)) return true;
        long ex = GetWindowLongPtrW(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0) return true;                       // tool windows, popups
        if ((ex & WS_EX_TRANSPARENT) != 0 && (ex & WS_EX_LAYERED) != 0) return true;  // other overlays
        // Menus, right-click menus and other popups: no title bar, and owned by an app window, always on top
        // or never activated. Real app windows (even frameless ones) are none of these.
        long style = GetWindowLongPtrW(h, GWL_STYLE).ToInt64();
        bool hasCaption = (style & WS_CAPTION) == WS_CAPTION;
        bool owned = GetWindow(h, GW_OWNER) != IntPtr.Zero;
        if (!hasCaption && (owned || (ex & WS_EX_NOACTIVATE) != 0)) return true;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true; // other desktops, hidden UWP
        if (GetWindowTextLengthW(h) == 0) return true;
        clsName.Clear();
        GetClassNameW(h, clsName, clsName.Capacity);
        string cls = clsName.ToString();
        if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return true;

        // The visible frame (GetWindowRect includes invisible resize borders on Windows 10/11)
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rc, Marshal.SizeOf<RECT>()) != 0)
            GetWindowRect(h, out rc);
        float l = (rc.Left - vx0) / scale, t = (rc.Top - vy0) / scale, r = (rc.Right - vx0) / scale, b = (rc.Bottom - vy0) / scale;
        if (r - l < 80 || b - t < 40) return true;
        bool isFullscreenLike = (r - l) >= (bw / scale) * 0.90f && (b - t) >= (bh / scale) * 0.90f;
        if (!hasCaption && (ex & WS_EX_TOPMOST) != 0 && !isFullscreenLike) return true;
        found.Add(new Win(h.ToInt64(), l, t, r, b));
        return true;
    }

    // Top edge of the taskbar when it sits at the bottom and is visible; otherwise null
    static float? ReadTaskbarTop()
    {
        IntPtr tb = FindWindowW("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero || !IsWindowVisible(tb) || !GetWindowRect(tb, out RECT rc)) return null;
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top, topOff = rc.Top - vy0;
        if (w <= h || topOff < bh / 2 || topOff >= bh - 4) return null;   // not at the bottom, or auto-hidden
        return topOff / scale;
    }

    static readonly List<SnowWorld.GroundSpan> groundSpans = new();

    static List<SnowWorld.GroundSpan> ReadGroundSpans()
    {
        groundSpans.Clear();
        if (multiMonitorOn)
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT lprc, IntPtr data) =>
            {
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    float minX = (mi.rcMonitor.Left - vx0) / scale;
                    float width = MathF.Max(1f, (mi.rcMonitor.Right - mi.rcMonitor.Left) / scale);
                    int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                    int tbH = mi.rcMonitor.Bottom - mi.rcWork.Bottom;
                    bool isTaskbar = tbH >= 4 && tbH < monH / 2;
                    float topY = ((isTaskbar ? mi.rcWork.Bottom : mi.rcMonitor.Bottom) - vy0) / scale;
                    groundSpans.Add(new SnowWorld.GroundSpan(minX, width, topY, isTaskbar));
                }
                return true;
            }, IntPtr.Zero);
            if (groundSpans.Count > 1)
                groundSpans.Sort((a, b) => a.MinX.CompareTo(b.MinX));
        }
        if (groundSpans.Count == 0)
        {
            float? tb = ReadTaskbarTop();
            groundSpans.Add(new SnowWorld.GroundSpan(0f, bw / scale, tb ?? (bh / scale), tb.HasValue));
        }
        return groundSpans;
    }

    // MARK: Tray icon and menu

    static void AddTrayIcon()
    {
        const int n = 32;
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = n, biHeight = -n, biPlanes = 1, biBitCount = 32,
            }
        };
        IntPtr color = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr px, IntPtr.Zero, 0);
        Render.TrayIcon((uint*)px, n);
        IntPtr mask = CreateBitmap(n, n, 1, 1, IntPtr.Zero);
        var info = new ICONINFO { fIcon = 1, hbmMask = mask, hbmColor = color };
        trayIcon = CreateIconIndirect(ref info);
        DeleteObject(color);
        DeleteObject(mask);

        var nid = TrayData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    static NOTIFYICONDATAW TrayData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = tray, uID = 1, uCallbackMessage = WM_TRAY, hIcon = trayIcon,
        szTip = "WinterIsComing ❄", szInfo = "", szInfoTitle = "",
    };

    static void CreatePopupResources()
    {
        if (gdipToken == IntPtr.Zero)
        {
            var gsi = new GdiplusStartupInput { GdiplusVersion = 1 };
            try { GdiplusStartup(out gdipToken, ref gsi, IntPtr.Zero); } catch { }
        }
        popWpCache.Clear();
        if (popMemDC == IntPtr.Zero) popMemDC = CreateCompatibleDC(IntPtr.Zero);
        if (popDib != IntPtr.Zero) DeleteObject(popDib);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = popW, biHeight = -popH, biPlanes = 1, biBitCount = 32,
            }
        };
        popDib = CreateDIBSection(popMemDC, ref bmi, 0, out popBits, IntPtr.Zero, 0);
        SelectObject(popMemDC, popDib);

        fontNorm = CreateFontW(-(int)(13.0f * scale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontSemi = CreateFontW(-(int)(13.4f * scale), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontSmall = CreateFontW(-(int)(11.8f * scale), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontHead = CreateFontW(-(int)(10.8f * scale), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
    }

    static void TogglePopup()
    {
        if (IsWindowVisible(popup)) { HidePopup(); return; }
        GetCursorPos(out POINT pt);
        SystemParametersInfoW(SPI_GETWORKAREA, 0, out RECT wa, 0);
        int x = Math.Clamp(pt.X - popW / 2, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - popW - 8));
        int y = Math.Max(wa.Top + 8, wa.Bottom - popH - 10);
        hoverId = "";
        SetWindowPos(popup, (IntPtr)(-1), x, y, popW, popH, 0x0040);   // SWP_SHOWWINDOW
        SetForegroundWindow(popup);
        InvalidateRect(popup, IntPtr.Zero, false);
    }

    static void HidePopup() { activeSlider = null; ShowWindow(popup, SW_HIDE); }

    static void OnPopupMouseMove(int px, int py)
    {
        float lx = px / scale, ly = py / scale;
        if (activeSlider != null)
        {
            for (int i = 0; i < popSliders.Count; i++)
            {
                var sl = popSliders[i];
                if (sl.id == activeSlider)
                {
                    float t01 = Math.Clamp((lx - sl.x) / MathF.Max(1f, sl.w), 0f, 1f);
                    sl.onSlide(t01);
                    hoverId = sl.id;
                    InvalidateRect(popup, IntPtr.Zero, false);
                    return;
                }
            }
        }
        string hit = "";
        for (int i = popSliders.Count - 1; i >= 0; i--)
        {
            var sl = popSliders[i];
            if (lx >= sl.x - 4f && lx <= sl.x + sl.w + 4f && ly >= sl.y && ly <= sl.y + sl.h) { hit = sl.id; break; }
        }
        if (hit == "")
        {
            for (int i = popHits.Count - 1; i >= 0; i--)
            {
                var h = popHits[i];
                if (lx >= h.x && lx <= h.x + h.w && ly >= h.y && ly <= h.y + h.h) { hit = h.id; break; }
            }
        }
        if (hit != hoverId)
        {
            hoverId = hit;
            InvalidateRect(popup, IntPtr.Zero, false);
        }
    }

    static void OnPopupClick(int px, int py)
    {
        float lx = px / scale, ly = py / scale;
        for (int i = popSliders.Count - 1; i >= 0; i--)
        {
            var sl = popSliders[i];
            if (lx >= sl.x - 4f && lx <= sl.x + sl.w + 4f && ly >= sl.y && ly <= sl.y + sl.h)
            {
                activeSlider = sl.id;
                SetCapture(popup);
                float t01 = Math.Clamp((lx - sl.x) / MathF.Max(1f, sl.w), 0f, 1f);
                sl.onSlide(t01);
                InvalidateRect(popup, IntPtr.Zero, false);
                return;
            }
        }
        for (int i = popHits.Count - 1; i >= 0; i--)
        {
            var h = popHits[i];
            if (lx >= h.x && lx <= h.x + h.w && ly >= h.y && ly <= h.y + h.h)
            {
                h.act();
                InvalidateRect(popup, IntPtr.Zero, false);
                return;
            }
        }
    }

    static uint GdiColor(byte r, byte g, byte b) => (uint)((b << 16) | (g << 8) | r);

    static void AddText(float x, float y, float w, float h, string text, uint gdiCol, IntPtr font, uint fmt = DT_CENTER | DT_VCENTER | DT_SINGLELINE)
    {
        var rc = new RECT
        {
            Left = (int)MathF.Round(x * scale), Top = (int)MathF.Round(y * scale),
            Right = (int)MathF.Round((x + w) * scale), Bottom = (int)MathF.Round((y + h) * scale)
        };
        popTexts.Add((rc, text, gdiCol, font, fmt | 0x800u)); // always DT_NOPREFIX so '&' prints cleanly
    }

    static void DrawPanel(uint* b, float x, float y, float w, float h, float rad = 13f)
    {
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = rad * scale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.085f);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * scale, hh - 1.0f * scale, MathF.Max(1f, rr - 1.0f * scale),
                         0, cx, cy, 0.055f, 0.065f, 0.105f, 0.80f);
    }

    static void DrawMiniToyIcon(uint* b, string iconKey, float cx, float cy, bool on, float acR, float acG, float acB)
    {
        float x = cx * scale, y = cy * scale, sc = scale;
        float br = on ? acR : 0.62f, bg = on ? acG : 0.66f, bb = on ? acB : 0.78f;
        switch (iconKey)
        {
            case "gulail":
                Render.Line(b, popW, popH, x, y + 7.5f * sc, x, y + 1.5f * sc, 2.2f * sc, 0.76f, 0.52f, 0.28f);
                Render.Line(b, popW, popH, x, y + 1.5f * sc, x - 5.5f * sc, y - 5.5f * sc, 2.0f * sc, 0.82f, 0.56f, 0.30f);
                Render.Line(b, popW, popH, x, y + 1.5f * sc, x + 5.5f * sc, y - 5.5f * sc, 2.0f * sc, 0.82f, 0.56f, 0.30f);
                Render.Line(b, popW, popH, x - 5.5f * sc, y - 5.5f * sc, x, y - 2.0f * sc, 1.3f * sc, br, bg, bb);
                Render.Line(b, popW, popH, x + 5.5f * sc, y - 5.5f * sc, x, y - 2.0f * sc, 1.3f * sc, br, bg, bb);
                Render.Circle(b, popW, popH, x, y - 2.2f * sc, 2.5f * sc, 0.72f, 0.94f, 1.0f);
                break;
            case "snowman":
                Render.Circle(b, popW, popH, x, y + 4.5f * sc, 4.6f * sc, 0.94f, 0.97f, 1.0f);
                Render.Circle(b, popW, popH, x, y - 1.2f * sc, 3.4f * sc, 0.96f, 0.98f, 1.0f);
                Render.Circle(b, popW, popH, x, y - 5.8f * sc, 2.5f * sc, 0.98f, 0.99f, 1.0f);
                Render.Line(b, popW, popH, x - 2.8f * sc, y - 3.3f * sc, x + 2.8f * sc, y - 3.3f * sc, 1.6f * sc, 0.92f, 0.24f, 0.28f);
                Render.Line(b, popW, popH, x + 1.2f * sc, y - 5.8f * sc, x + 4.2f * sc, y - 5.3f * sc, 1.3f * sc, 1.0f, 0.56f, 0.14f);
                break;
            case "gifts":
                Render.RoundRect(b, popW, popH, x, y + 2.0f * sc, 6.2f * sc, 5.2f * sc, 1.8f * sc, 0, x, y, 0.88f, 0.22f, 0.28f);
                Render.Line(b, popW, popH, x, y - 3.2f * sc, x, y + 7.2f * sc, 2.0f * sc, 1.0f, 0.84f, 0.26f);
                Render.Line(b, popW, popH, x - 6.2f * sc, y + 2.0f * sc, x + 6.2f * sc, y + 2.0f * sc, 2.0f * sc, 1.0f, 0.84f, 0.26f);
                Render.Circle(b, popW, popH, x - 2.4f * sc, y - 4.6f * sc, 2.0f * sc, 1.0f, 0.86f, 0.30f);
                Render.Circle(b, popW, popH, x + 2.4f * sc, y - 4.6f * sc, 2.0f * sc, 1.0f, 0.86f, 0.30f);
                break;
            case "campfire":
                Render.Line(b, popW, popH, x - 6.2f * sc, y + 6.0f * sc, x + 6.2f * sc, y + 3.6f * sc, 2.0f * sc, 0.62f, 0.38f, 0.20f);
                Render.Line(b, popW, popH, x + 6.2f * sc, y + 6.0f * sc, x - 6.2f * sc, y + 3.6f * sc, 2.0f * sc, 0.56f, 0.34f, 0.18f);
                Render.Circle(b, popW, popH, x, y - 0.5f * sc, 4.4f * sc, 1.0f, 0.44f, 0.14f);
                Render.Circle(b, popW, popH, x, y - 4.0f * sc, 2.6f * sc, 1.0f, 0.58f, 0.16f);
                Render.Circle(b, popW, popH, x, y + 0.4f * sc, 2.3f * sc, 1.0f, 0.88f, 0.32f);
                break;
            case "fssnow":
                for (int k = 0; k < 3; k++)
                {
                    float a = k * MathF.PI / 3;
                    float dx = MathF.Cos(a) * 6.5f * sc, dy = MathF.Sin(a) * 6.5f * sc;
                    Render.Line(b, popW, popH, x - dx, y - 1.5f * sc - dy, x + dx, y - 1.5f * sc + dy, 1.5f * sc, br, bg, bb);
                }
                Render.RoundRect(b, popW, popH, x, y + 6.2f * sc, 7.0f * sc, 1.8f * sc, 1.2f * sc, 0, x, y, 0.86f, 0.96f, 1.0f);
                break;
            case "brush":
                Render.Line(b, popW, popH, x - 4.5f * sc, y + 4.5f * sc, x + 4.5f * sc, y - 5.5f * sc, 2.4f * sc, br, bg, bb);
                Render.RoundRect(b, popW, popH, x - 4.8f * sc, y + 5.0f * sc, 3.2f * sc, 2.0f * sc, 1.0f * sc, -0.7f, x, y, 0.95f, 0.88f, 1.0f);
                Render.Line(b, popW, popH, x + 1.5f * sc, y + 6.0f * sc, x + 7.2f * sc, y + 6.0f * sc, 1.6f * sc, 0.56f, 0.86f, 1.0f);
                break;
            case "sweep":
                Render.Line(b, popW, popH, x - 6f * sc, y + 4f * sc, x + 4f * sc, y - 4f * sc, 1.6f * sc, br, bg, bb);
                Render.Line(b, popW, popH, x - 2f * sc, y + 6f * sc, x + 6f * sc, y, 1.4f * sc, br, bg, bb);
                Render.Circle(b, popW, popH, x + 4.5f * sc, y - 4.5f * sc, 2.4f * sc, 0.95f, 0.98f, 1.0f);
                break;
            case "shake":
                Render.RoundRect(b, popW, popH, x, y, 6.2f * sc, 4.6f * sc, 1.5f * sc, -0.18f, x, y, br, bg, bb);
                Render.RoundRect(b, popW, popH, x, y + 0.6f * sc, 4.6f * sc, 2.8f * sc, 0.8f * sc, -0.18f, x, y, 0.08f, 0.10f, 0.16f);
                Render.Line(b, popW, popH, x - 8f * sc, y - 3f * sc, x - 8f * sc, y + 2f * sc, 1.2f * sc, 0.88f, 0.94f, 1.0f);
                Render.Line(b, popW, popH, x + 8f * sc, y - 2f * sc, x + 8f * sc, y + 3f * sc, 1.2f * sc, 0.88f, 0.94f, 1.0f);
                break;
            case "burst":
                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.PI / 3;
                    Render.Line(b, popW, popH, x + MathF.Cos(a) * 2.2f * sc, y + MathF.Sin(a) * 2.2f * sc,
                                x + MathF.Cos(a) * 6.8f * sc, y + MathF.Sin(a) * 6.8f * sc, 1.4f * sc, br, bg, bb);
                }
                Render.Circle(b, popW, popH, x, y, 1.8f * sc, 1f, 0.94f, 0.56f);
                break;
            case "foot":
                Render.Circle(b, popW, popH, x - 2.8f * sc, y - 2.0f * sc, 2.2f * sc, br, bg, bb);
                Render.Circle(b, popW, popH, x + 2.8f * sc, y + 2.6f * sc, 2.2f * sc, br, bg, bb);
                Render.Circle(b, popW, popH, x - 2.8f * sc, y - 5.2f * sc, 1.0f * sc, br, bg, bb);
                Render.Circle(b, popW, popH, x + 2.8f * sc, y - 0.6f * sc, 1.0f * sc, br, bg, bb);
                break;
            case "sleigh":
                Render.RoundRect(b, popW, popH, x, y + 1.5f * sc, 6.2f * sc, 3.0f * sc, 1.5f * sc, 0, x, y, 0.92f, 0.22f, 0.26f);
                Render.Line(b, popW, popH, x - 7.5f * sc, y + 5.5f * sc, x + 7.0f * sc, y + 5.5f * sc, 1.6f * sc, 1.0f, 0.84f, 0.26f);
                Render.Circle(b, popW, popH, x + 4.5f * sc, y - 3.0f * sc, 2.2f * sc, 1.0f, 0.86f, 0.34f);
                break;
            case "layer":
                Render.RoundRect(b, popW, popH, x, y - 3.5f * sc, 6.6f * sc, 1.6f * sc, 1.0f * sc, 0, x, y, 0.98f, 0.84f, 0.42f);
                Render.RoundRect(b, popW, popH, x, y + 1.0f * sc, 6.6f * sc, 1.6f * sc, 1.0f * sc, 0, x, y, 0.66f, 0.88f, 1.0f);
                Render.RoundRect(b, popW, popH, x, y + 5.5f * sc, 6.6f * sc, 1.6f * sc, 1.0f * sc, 0, x, y, 0.46f, 0.68f, 0.96f);
                break;
            case "clear":
                Render.Line(b, popW, popH, x - 5f * sc, y - 5f * sc, x + 5f * sc, y + 5f * sc, 1.8f * sc, 0.94f, 0.96f, 1.0f);
                Render.Line(b, popW, popH, x + 5f * sc, y - 5f * sc, x - 5f * sc, y + 5f * sc, 1.8f * sc, 0.94f, 0.96f, 1.0f);
                break;
        }
    }

    static void DrawFeatureCard(uint* b, float x, float y, float w, float h, string id, string title, string subtitle,
                                bool on, float acR, float acG, float acB, string iconKey, Action onClick, bool compact = false)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = 12f * scale;
        float rimA = on ? (hov ? 0.62f : 0.44f) : (hov ? 0.22f : 0.08f);
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? acR : 1f, on ? acG : 1f, on ? acB : 1f, rimA);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * scale, hh - 1.1f * scale, MathF.Max(1f, rr - 1.1f * scale), 0, cx, cy,
                         on ? 0.08f + acR * 0.09f : (hov ? 0.13f : 0.085f),
                         on ? 0.09f + acG * 0.09f : (hov ? 0.14f : 0.095f),
                         on ? 0.14f + acB * 0.11f : (hov ? 0.21f : 0.145f), 0.86f);
        popHits.Add((x, y, w, h, id, onClick));

        float badgeR = compact ? 14.5f : 17.5f;
        float icx = x + (compact ? 24f : 27f), icy = y + h * 0.5f;
        Render.Circle(b, popW, popH, icx * scale, icy * scale, badgeR * scale,
                      on ? acR : 0.52f, on ? acG : 0.56f, on ? acB : 0.70f, on ? 0.22f : 0.12f);
        DrawMiniToyIcon(b, iconKey, icx, icy, on, acR, acG, acB);

        float textX = x + (compact ? 45f : 52f), textW = w - (compact ? 88f : 96f);
        if (compact)
        {
            AddText(textX, y + 5f, textW, 18f, title, on ? GdiColor(250, 252, 255) : GdiColor(222, 226, 240), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(textX, y + 22f, textW, 16f, subtitle, on ? GdiColor(194, 212, 236) : GdiColor(152, 158, 184), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        }
        else
        {
            AddText(textX, y + 11f, textW, 21f, title, on ? GdiColor(252, 253, 255) : GdiColor(224, 228, 242), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(textX, y + 34f, textW, 19f, subtitle, on ? GdiColor(198, 216, 240) : GdiColor(154, 162, 188), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        }

        float sx = (x + w - 23f) * scale, sy = (y + h * 0.5f) * scale;
        float sw = 14.5f * scale, sh = 8.0f * scale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, acR * 0.85f + 0.10f, acG * 0.85f + 0.08f, acB * 0.85f + 0.12f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.34f);
        float kx = on ? sx + 5.9f * scale : sx - 5.9f * scale;
        Render.Circle(b, popW, popH, kx, sy, 5.8f * scale, 0.99f, 0.99f, 1.0f);
    }

    static void DrawActionTile(uint* b, float x, float y, float w, float h, string id, string title, string subtitle,
                               float acR, float acG, float acB, string iconKey, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = 11f * scale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, acR, acG, acB, hov ? 0.42f : 0.22f);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * scale, hh - 1.1f * scale, MathF.Max(1f, rr - 1.1f * scale), 0, cx, cy,
                         hov ? 0.12f + acR * 0.08f : 0.09f + acR * 0.04f,
                         hov ? 0.13f + acG * 0.08f : 0.10f + acG * 0.04f,
                         hov ? 0.18f + acB * 0.09f : 0.14f + acB * 0.06f, 0.88f);
        popHits.Add((x, y, w, h, id, onClick));

        float icx = x + 24f, icy = y + h * 0.5f;
        Render.Circle(b, popW, popH, icx * scale, icy * scale, 15.5f * scale, acR, acG, acB, hov ? 0.30f : 0.20f);
        DrawMiniToyIcon(b, iconKey, icx, icy, true, acR, acG, acB);
        AddText(x + 46f, y + 6f, w - 54f, 19f, title, GdiColor(250, 252, 255), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        AddText(x + 46f, y + 25f, w - 54f, 17f, subtitle, GdiColor(186, 200, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
    }

    static void DrawCard(uint* b, float x, float y, float w, float h, float rad, bool active, string id, float hoverGlow = 0f)
    {
        bool hov = hoverId == id;
        float glowAmt = MathF.Max(hov ? 1f : 0f, hoverGlow);
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = rad * scale;
        if (active)
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                             0.56f + 0.10f * glowAmt, 0.50f + 0.10f * glowAmt, 0.98f, 0.72f);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * scale, hh - 1.1f * scale, MathF.Max(1, rr - 1.1f * scale),
                             0, cx, cy, 0.25f + 0.06f * glowAmt, 0.22f + 0.05f * glowAmt, 0.58f, 0.88f);
        }
        else if (glowAmt > 0.02f)
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.16f * glowAmt);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * scale, hh - 1.0f * scale, MathF.Max(1, rr - 1.0f * scale),
                             0, cx, cy, 0.14f + 0.04f * glowAmt, 0.16f + 0.04f * glowAmt, 0.24f + 0.05f * glowAmt, 0.80f);
        }
        else
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.06f);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * scale, hh - 1.0f * scale, MathF.Max(1, rr - 1.0f * scale),
                             0, cx, cy, 0.09f, 0.10f, 0.15f, 0.76f);
        }
    }

    static void DrawToggleRow(uint* b, float x, float y, float w, float h, string id, string label, bool on, Action drawIcon, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = 10f * scale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? 0.52f : 1f, on ? 0.46f : 1f, on ? 0.96f : 1f, hov ? 0.18f : (on ? 0.22f : 0.07f));
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * scale, hh - 1.0f * scale, MathF.Max(1f, rr - 1.0f * scale),
                         0, cx, cy, on ? 0.13f : (hov ? 0.13f : 0.09f), on ? 0.14f : (hov ? 0.14f : 0.10f), on ? 0.23f : (hov ? 0.21f : 0.15f), 0.78f);
        popHits.Add((x, y, w, h, id, onClick));
        drawIcon?.Invoke();
        AddText(x + (drawIcon != null ? 38f : 13f), y, w - 76f, h, label, on ? GdiColor(248, 250, 255) : GdiColor(214, 218, 232), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

        float sx = (x + w - 26f) * scale, sy = (y + h * 0.5f) * scale;
        float sw = 16.5f * scale, sh = 9.0f * scale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.44f, 0.38f, 0.94f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.33f);
        float kx = on ? sx + 6.8f * scale : sx - 6.8f * scale;
        Render.Circle(b, popW, popH, kx, sy, 6.6f * scale, 0.98f, 0.98f, 1.0f);
    }

    static void DrawMiniToggle(uint* b, float x, float y, float w, float h, string id, string label, bool on, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        float hw = w * 0.5f * scale, hh = h * 0.5f * scale, rr = 9f * scale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? 0.54f : 1f, on ? 0.48f : 1f, on ? 0.96f : 1f, hov ? 0.18f : (on ? 0.24f : 0.07f));
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * scale, hh - 1.0f * scale, MathF.Max(1f, rr - 1.0f * scale),
                         0, cx, cy, on ? 0.14f : (hov ? 0.14f : 0.09f), on ? 0.15f : (hov ? 0.15f : 0.10f), on ? 0.24f : (hov ? 0.21f : 0.15f), 0.78f);
        popHits.Add((x, y, w, h, id, onClick));
        AddText(x + 11f, y, w - 46f, h, label, on ? GdiColor(248, 250, 255) : GdiColor(196, 200, 218), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        float sx = (x + w - 20f) * scale, sy = (y + h * 0.5f) * scale;
        float sw = 12f * scale, sh = 6.6f * scale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.44f, 0.38f, 0.94f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.33f);
        float kx = on ? sx + 4.8f * scale : sx - 4.8f * scale;
        Render.Circle(b, popW, popH, kx, sy, 4.7f * scale, 0.98f, 0.98f, 1.0f);
    }

    static void DrawSegmented(uint* b, float x, float y, float w, float h, string prefix, string[] labels, int activeIdx, Action<int> onPick)
    {
        float cx = (x + w * 0.5f) * scale, cy = (y + h * 0.5f) * scale;
        Render.RoundRect(b, popW, popH, cx, cy, w * 0.5f * scale, h * 0.5f * scale, 10 * scale, 0, cx, cy, 0.10f, 0.11f, 0.16f, 0.74f);
        float segW = (w - 4f) / labels.Length;
        for (int i = 0; i < labels.Length; i++)
        {
            float sx = x + 2f + i * segW, sy = y + 2f, sh = h - 4f;
            string id = $"{prefix}_{i}";
            bool act = i == activeIdx, hov = hoverId == id;
            if (act || hov)
            {
                float scx = (sx + segW * 0.5f) * scale, scy = (sy + sh * 0.5f) * scale;
                float r = act ? 0.46f : 0.22f, g = act ? 0.38f : 0.23f, bl = act ? 0.96f : 0.32f;
                Render.RoundRect(b, popW, popH, scx, scy, segW * 0.5f * scale, sh * 0.5f * scale, 8 * scale, 0, scx, scy, r, g, bl, act ? 0.92f : 0.78f);
            }
            int cap = i;
            popHits.Add((sx, sy, segW, sh, id, () => onPick(cap)));
            AddText(sx, sy, segW, sh, labels[i], act ? GdiColor(255, 255, 255) : GdiColor(186, 190, 210), fontSmall);
        }
    }

    static void DrawSlider(uint* b, float x, float y, float w, float h, string id, string label, string valueLabel, float t01, Action<float> onSlide)
    {
        t01 = Math.Clamp(t01, 0f, 1f);
        float visT = t01;
        if (activeSlider != id && sliderVisPos.TryGetValue(id, out float prevT))
        {
            float alpha = MathF.Min(1f, 1f - MathF.Exp(-22f * MathF.Max(0.004f, popAnimDt)));
            visT = prevT + (t01 - prevT) * alpha;
            if (MathF.Abs(visT - t01) < 0.001f) visT = t01;
        }
        sliderVisPos[id] = visT;

        bool hot = activeSlider == id || hoverId == id;
        float bgX = (x + w * 0.5f) * scale, bgY = (y + h * 0.5f) * scale;
        Render.RoundRect(b, popW, popH, bgX, bgY, w * 0.5f * scale, h * 0.5f * scale, 9 * scale, 0, bgX, bgY, 1f, 1f, 1f, hot ? 0.14f : 0.07f);
        Render.RoundRect(b, popW, popH, bgX, bgY, (w * 0.5f - 1f) * scale, (h * 0.5f - 1f) * scale, 8 * scale, 0, bgX, bgY, 0.09f, 0.10f, 0.15f, 0.78f);
        AddText(x + 12f, y, 128f, h, label, GdiColor(214, 218, 234), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

        float trX = x + 144f, trW = MathF.Max(48f, w - 202f), trCy = y + h * 0.5f;
        float trPxX = trX * scale, trPxW = trW * scale, trPxY = trCy * scale;
        Render.RoundRect(b, popW, popH, trPxX + trPxW * 0.5f, trPxY, trPxW * 0.5f, 2.2f * scale, 2.2f * scale, 0, trPxX, trPxY, 0.24f, 0.26f, 0.36f, 0.90f);

        float fillW = trPxW * visT;
        if (fillW > 1f)
            Render.RoundRect(b, popW, popH, trPxX + fillW * 0.5f, trPxY, fillW * 0.5f, 2.4f * scale, 2.4f * scale, 0, trPxX, trPxY, 0.46f, 0.40f, 0.95f, 0.96f);

        float kx = trPxX + fillW;
        if (hot) Render.Circle(b, popW, popH, kx, trPxY, 8.0f * scale, 0.48f, 0.44f, 0.96f, 0.35f);
        Render.Circle(b, popW, popH, kx, trPxY, (hot ? 5.8f : 5.0f) * scale, 0.98f, 0.98f, 1.0f);
        AddText(x + w - 52f, y, 42f, h, valueLabel, hot ? GdiColor(255, 255, 255) : GdiColor(186, 208, 255), fontSmall, 2u | DT_VCENTER | DT_SINGLELINE);
        popSliders.Add((id, trX, y, trW, h, t01, onSlide));
    }

    static void DrawSceneIcon(uint* b, SceneKind kind, float cx, float cy, bool active)
    {
        float x = cx * scale, y = cy * scale, lw = 1.5f * scale;
        float r = active ? 0.98f : 0.90f, g = active ? 0.98f : 0.91f, bl = active ? 1.0f : 0.95f;
        switch (kind)
        {
            case SceneKind.Off:
                for (int k = 0; k < 8; k++)
                {
                    float a1 = k * MathF.PI / 4 + 0.12f, a2 = (k + 1) * MathF.PI / 4 - 0.12f;
                    Render.Line(b, popW, popH, x + MathF.Cos(a1) * 7.5f * scale, y + MathF.Sin(a1) * 7.5f * scale,
                                x + MathF.Cos(a2) * 7.5f * scale, y + MathF.Sin(a2) * 7.5f * scale, lw, r, g, bl);
                }
                break;
            case SceneKind.Snow:
                for (int k = 0; k < 3; k++)
                {
                    float a = k * MathF.PI / 3;
                    float dx = MathF.Cos(a) * 8f * scale, dy = MathF.Sin(a) * 8f * scale;
                    Render.Line(b, popW, popH, x - dx, y - dy, x + dx, y + dy, lw, r, g, bl);
                }
                break;
            case SceneKind.Auto:
                Render.Circle(b, popW, popH, x + 3f * scale, y - 3f * scale, 4.2f * scale, r, g, bl);
                Render.Circle(b, popW, popH, x + 3f * scale, y - 3f * scale, 2.7f * scale, 0.15f, 0.15f, 0.21f);
                Render.RoundRect(b, popW, popH, x - 1.5f * scale, y + 2.5f * scale, 6.5f * scale, 3.5f * scale, 3.2f * scale, 0, x, y, r, g, bl);
                break;
            case SceneKind.Rain:
                Render.RoundRect(b, popW, popH, x, y - 2.5f * scale, 7.2f * scale, 3.6f * scale, 3.4f * scale, 0, x, y, r, g, bl);
                for (int k = -1; k <= 1; k++)
                    Render.Line(b, popW, popH, x + k * 3.8f * scale, y + 3.2f * scale, x + (k * 3.8f - 1.2f) * scale, y + 7.2f * scale, lw, r, g, bl);
                break;
            case SceneKind.Storm:
                Render.RoundRect(b, popW, popH, x, y - 3f * scale, 7.2f * scale, 3.6f * scale, 3.4f * scale, 0, x, y, r, g, bl);
                Render.Line(b, popW, popH, x + 1f * scale, y + 1.5f * scale, x - 2f * scale, y + 5f * scale, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 2f * scale, y + 5f * scale, x + 1.5f * scale, y + 5f * scale, lw, r, g, bl);
                Render.Line(b, popW, popH, x + 1.5f * scale, y + 5f * scale, x - 1f * scale, y + 8.5f * scale, lw, r, g, bl);
                break;
            case SceneKind.Wind:
                Render.Line(b, popW, popH, x - 7f * scale, y - 4f * scale, x + 6f * scale, y - 4f * scale, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 5f * scale, y, x + 8f * scale, y, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 7f * scale, y + 4f * scale, x + 4f * scale, y + 4f * scale, lw, r, g, bl);
                break;
            case SceneKind.Sun:
                Render.Circle(b, popW, popH, x, y, 3.8f * scale, r, g, bl);
                for (int k = 0; k < 8; k++)
                {
                    float a = k * MathF.PI / 4;
                    Render.Line(b, popW, popH, x + MathF.Cos(a) * 5.8f * scale, y + MathF.Sin(a) * 5.8f * scale,
                                x + MathF.Cos(a) * 8.2f * scale, y + MathF.Sin(a) * 8.2f * scale, lw, r, g, bl);
                }
                break;
            case SceneKind.Stars:
                for (int k = 0; k < 5; k++)
                {
                    float a1 = k * 2 * MathF.PI / 5 - MathF.PI / 2;
                    float a2 = (k + 2) % 5 * 2 * MathF.PI / 5 - MathF.PI / 2;
                    Render.Line(b, popW, popH, x + MathF.Cos(a1) * 7.8f * scale, y + MathF.Sin(a1) * 7.8f * scale,
                                x + MathF.Cos(a2) * 7.8f * scale, y + MathF.Sin(a2) * 7.8f * scale, lw * 0.85f, r, g, bl);
                }
                break;
            case SceneKind.Leaves:
                Render.RoundRect(b, popW, popH, x, y, 6.8f * scale, 3.4f * scale, 3.2f * scale, -0.55f, x, y, r, g, bl);
                Render.Line(b, popW, popH, x - 5f * scale, y + 4f * scale, x + 4f * scale, y - 3f * scale, 1.1f * scale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Blossoms:
                for (int k = 0; k < 5; k++)
                {
                    float a = k * 2 * MathF.PI / 5 - MathF.PI / 2;
                    Render.Circle(b, popW, popH, x + MathF.Cos(a) * 4.5f * scale, y + MathF.Sin(a) * 4.5f * scale, 2.8f * scale, r, g, bl);
                }
                Render.Circle(b, popW, popH, x, y, 2.0f * scale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Bubbles:
                Render.Circle(b, popW, popH, x - 2.2f * scale, y + 1.5f * scale, 5.2f * scale, r, g, bl);
                Render.Circle(b, popW, popH, x - 2.2f * scale, y + 1.5f * scale, 3.7f * scale, 0.15f, 0.15f, 0.21f);
                Render.Circle(b, popW, popH, x + 4.8f * scale, y - 4.2f * scale, 2.8f * scale, r, g, bl);
                Render.Circle(b, popW, popH, x + 4.8f * scale, y - 4.2f * scale, 1.6f * scale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Fireflies:
                Render.Line(b, popW, popH, x - 7f * scale, y, x + 7f * scale, y, lw, r, g, bl);
                Render.Line(b, popW, popH, x, y - 7f * scale, x, y + 7f * scale, lw, r, g, bl);
                Render.Circle(b, popW, popH, x, y, 2.5f * scale, r, g, bl);
                break;
            case SceneKind.Fireworks:
                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.PI / 3;
                    Render.Line(b, popW, popH, x + MathF.Cos(a) * 2.5f * scale, y + MathF.Sin(a) * 2.5f * scale,
                                x + MathF.Cos(a) * 7.5f * scale, y + MathF.Sin(a) * 7.5f * scale, lw * 0.9f, r, g, bl);
                }
                Render.Circle(b, popW, popH, x, y, 2.0f * scale, 1.0f, 0.85f, 0.32f);
                break;
            case SceneKind.Aurora:
                Render.Line(b, popW, popH, x - 7f * scale, y + 4f * scale, x - 2f * scale, y - 4f * scale, lw * 1.4f, 0.22f, 0.92f, 0.72f);
                Render.Line(b, popW, popH, x - 2f * scale, y - 4f * scale, x + 3f * scale, y + 3f * scale, lw * 1.4f, 0.36f, 0.76f, 1.0f);
                Render.Line(b, popW, popH, x + 3f * scale, y + 3f * scale, x + 7f * scale, y - 3f * scale, lw * 1.4f, 0.70f, 0.44f, 1.0f);
                break;
            case SceneKind.Confetti:
                Render.RoundRect(b, popW, popH, x - 4f * scale, y - 3f * scale, 2.6f * scale, 1.3f * scale, 0.6f * scale, -0.4f, x, y, 1.0f, 0.35f, 0.45f);
                Render.RoundRect(b, popW, popH, x + 4f * scale, y - 1f * scale, 2.6f * scale, 1.3f * scale, 0.6f * scale, 0.5f, x, y, 0.28f, 0.82f, 1.0f);
                Render.RoundRect(b, popW, popH, x - 1f * scale, y + 4f * scale, 2.6f * scale, 1.3f * scale, 0.6f * scale, 0.2f, x, y, 1.0f, 0.84f, 0.22f);
                break;
        }
    }

    static uint[] GetPopupBackdropPixels(SceneKind sc)
    {
        SceneKind resolved = sc == SceneKind.Auto ? world.EffectiveScene : sc;
        string path = ResolveWallpaperPath(resolved);
        string key = $"{path ?? ("grad_" + resolved)}|{popW}x{popH}";
        if (popWpCache.TryGetValue(key, out var cached)) return cached;

        uint[] buf = new uint[popW * popH];
        bool loaded = false;
        if (!string.IsNullOrEmpty(path) && File.Exists(path) && gdipToken != IntPtr.Zero)
        {
            IntPtr src = IntPtr.Zero, dst = IntPtr.Zero, gfx = IntPtr.Zero;
            try
            {
                if (GdipCreateBitmapFromFile(path, out src) == 0 && src != IntPtr.Zero)
                {
                    GdipGetImageWidth(src, out uint iw);
                    GdipGetImageHeight(src, out uint ih);
                    if (iw > 0 && ih > 0 && GdipCreateBitmapFromScan0(popW, popH, 0, 0x26200A, IntPtr.Zero, out dst) == 0)
                    {
                        if (GdipGetImageGraphicsContext(dst, out gfx) == 0)
                        {
                            GdipSetInterpolationMode(gfx, 7); // HighQualityBicubic
                            float dstRatio = popW / (float)Math.Max(1, popH);
                            float srcRatio = iw / (float)Math.Max(1, ih);
                            int sx = 0, sy = 0, sw = (int)iw, sh = (int)ih;
                            if (srcRatio > dstRatio) { sw = Math.Max(1, (int)(ih * dstRatio)); sx = ((int)iw - sw) / 2; }
                            else { sh = Math.Max(1, (int)(iw / dstRatio)); sy = ((int)ih - sh) / 2; }
                            GdipDrawImageRectRectI(gfx, src, 0, 0, popW, popH, sx, sy, sw, sh, 2, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                            var rc = new GpRect { X = 0, Y = 0, Width = popW, Height = popH };
                            if (GdipBitmapLockBits(dst, ref rc, 1, 0x26200A, out var bd) == 0)
                            {
                                for (int y = 0; y < popH; y++)
                                {
                                    byte* row = (byte*)bd.Scan0 + (long)y * bd.Stride;
                                    float vFade = 0.88f + 0.14f * MathF.Sin(MathF.PI * y / MathF.Max(1, popH));
                                    for (int x = 0; x < popW; x++)
                                    {
                                        uint px = ((uint*)row)[x];
                                        float cr = ((px >> 16) & 0xFF) * 0.19f * vFade + 9f;
                                        float cg = ((px >> 8) & 0xFF) * 0.20f * vFade + 11f;
                                        float cb = (px & 0xFF) * 0.25f * vFade + 17f;
                                        uint ur = (uint)Math.Clamp(cr, 0f, 255f);
                                        uint ug = (uint)Math.Clamp(cg, 0f, 255f);
                                        uint ub = (uint)Math.Clamp(cb, 0f, 255f);
                                        buf[y * popW + x] = 0xFF000000u | (ur << 16) | (ug << 8) | ub;
                                    }
                                }
                                GdipBitmapUnlockBits(dst, ref bd);
                                loaded = true;
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (gfx != IntPtr.Zero) GdipDeleteGraphics(gfx);
                if (dst != IntPtr.Zero) GdipDisposeImage(dst);
                if (src != IntPtr.Zero) GdipDisposeImage(src);
            }
        }
        if (!loaded)
        {
            ((float r, float g, float bl) topC, (float r, float g, float bl) botC) = resolved switch
            {
                SceneKind.Snow      => ((0.09f, 0.14f, 0.24f), (0.06f, 0.08f, 0.15f)),
                SceneKind.Rain      => ((0.07f, 0.15f, 0.22f), (0.05f, 0.09f, 0.14f)),
                SceneKind.Storm     => ((0.06f, 0.07f, 0.14f), (0.04f, 0.05f, 0.10f)),
                SceneKind.Wind      => ((0.08f, 0.13f, 0.19f), (0.06f, 0.08f, 0.13f)),
                SceneKind.Sun       => ((0.22f, 0.16f, 0.09f), (0.11f, 0.08f, 0.12f)),
                SceneKind.Stars     => ((0.05f, 0.06f, 0.15f), (0.07f, 0.05f, 0.12f)),
                SceneKind.Leaves    => ((0.18f, 0.10f, 0.07f), (0.09f, 0.07f, 0.10f)),
                SceneKind.Blossoms  => ((0.19f, 0.10f, 0.17f), (0.09f, 0.07f, 0.13f)),
                SceneKind.Bubbles   => ((0.06f, 0.16f, 0.24f), (0.07f, 0.09f, 0.17f)),
                SceneKind.Fireflies => ((0.06f, 0.13f, 0.11f), (0.05f, 0.07f, 0.11f)),
                SceneKind.Fireworks => ((0.12f, 0.07f, 0.18f), (0.06f, 0.06f, 0.12f)),
                SceneKind.Aurora    => ((0.05f, 0.17f, 0.16f), (0.09f, 0.06f, 0.18f)),
                SceneKind.Confetti  => ((0.13f, 0.09f, 0.20f), (0.08f, 0.08f, 0.15f)),
                _                   => ((0.08f, 0.09f, 0.13f), (0.06f, 0.07f, 0.10f)),
            };
            for (int y = 0; y < popH; y++)
            {
                float fy = y / MathF.Max(1f, popH - 1f);
                uint ur = (uint)((topC.r * (1f - fy) + botC.r * fy) * 255f);
                uint ug = (uint)((topC.g * (1f - fy) + botC.g * fy) * 255f);
                uint ub = (uint)((topC.bl * (1f - fy) + botC.bl * fy) * 255f);
                uint col = 0xFF000000u | (ur << 16) | (ug << 8) | ub;
                new Span<uint>(buf, y * popW, popW).Fill(col);
            }
        }
        if (popWpCache.Count > 24) popWpCache.Clear();
        popWpCache[key] = buf;
        return buf;
    }

    static string SceneDescription(SceneKind k) => k switch
    {
        SceneKind.Off       => "Clean desktop with extras (lights, dimmer & toys)",
        SceneKind.Snow      => "Fluffy snowfall, snowballs & 3-ball snowman",
        SceneKind.Auto      => "Cycles automatically across 7 seasonal scenes",
        SceneKind.Rain      => "Translucent aqua rain, ripples & roof puddles",
        SceneKind.Storm     => "Driving downpour, wind gusts & lightning flashes",
        SceneKind.Wind      => "Sweeping gusts, mist wisps & drifting surfaces",
        SceneKind.Sun       => "Warm golden sunbeams & slow water evaporation",
        SceneKind.Stars     => "Twinkling night canopy & periodic shooting stars",
        SceneKind.Leaves    => "Fluttering autumn leaves settling along rooftops",
        SceneKind.Blossoms  => "5-petal pink sakura petals drifting in breeze",
        SceneKind.Bubbles   => "Floating iridescent bubbles with pop sparkles",
        SceneKind.Fireflies => "Soft chartreuse fireflies glowing across night",
        SceneKind.Fireworks => "Rockets launching & blooming spark bursts",
        SceneKind.Aurora    => "Flowing emerald & violet polar light curtains",
        SceneKind.Confetti  => "Spinning festive ribbons & party snowfall",
        _                   => "Interactive desktop weather overlay",
    };

    static void PaintPopupBackdrop(uint* b, SceneKind desiredBg, float dt, float t)
    {
        if (!popBgInit)
        {
            popBgInit = true;
            for (int i = 0; i < popBgParticles.Length; i++)
            {
                popBgParticles[i] = new PopParticle
                {
                    X = Rnd.F(0, PopLogicalW), Y = Rnd.F(0, PopLogicalH),
                    Vx = Rnd.F(-14f, 14f), Vy = Rnd.F(28f, 82f),
                    Sz = Rnd.F(1.6f, 4.2f), Phase = Rnd.F(0, 6.28f),
                    Alpha = Rnd.F(0.35f, 0.85f), Kind = i % 6,
                };
            }
            popVisTarget = popVisPrev = desiredBg;
            popVisBlend = 1f;
        }

        if (desiredBg != popVisTarget)
        {
            popVisPrev = popVisTarget;
            popVisTarget = desiredBg;
            popVisBlend = 0f;
        }
        if (popVisBlend < 1f)
            popVisBlend = MathF.Min(1f, popVisBlend + MathF.Max(0.004f, dt) * 6.8f);

        uint[] dstArr = GetPopupBackdropPixels(popVisTarget);
        if (popVisBlend >= 0.999f)
        {
            fixed (uint* src = dstArr) Buffer.MemoryCopy(src, b, (long)popW * popH * 4, (long)popW * popH * 4);
        }
        else
        {
            uint[] srcArr = GetPopupBackdropPixels(popVisPrev);
            float u = popVisBlend * popVisBlend * (3f - 2f * popVisBlend);
            int w1 = Math.Clamp((int)(u * 256f), 0, 256), w0 = 256 - w1;
            int total = popW * popH;
            fixed (uint* p0 = srcArr, p1 = dstArr)
            {
                for (int i = 0; i < total; i++)
                {
                    uint a = p0[i], c = p1[i];
                    uint r = (((a >> 16) & 0xFF) * (uint)w0 + ((c >> 16) & 0xFF) * (uint)w1) >> 8;
                    uint g = (((a >> 8) & 0xFF) * (uint)w0 + ((c >> 8) & 0xFF) * (uint)w1) >> 8;
                    uint bl = ((a & 0xFF) * (uint)w0 + (c & 0xFF) * (uint)w1) >> 8;
                    b[i] = 0xFF000000u | (r << 16) | (g << 8) | bl;
                }
            }
        }

        // Animated atmospheric background effects matching currently active / hovered weather
        SceneKind vis = popVisTarget == SceneKind.Auto ? world.EffectiveScene : popVisTarget;
        if (vis == SceneKind.Off) return;

        if (vis == SceneKind.Aurora)
        {
            for (int x = 0; x < popW; x += 2)
            {
                float lx = x / scale;
                float wave1 = 92f + MathF.Sin(lx * 0.022f + t * 1.4f) * 28f + MathF.Cos(lx * 0.045f - t * 0.9f) * 14f;
                float amp = 0.5f + 0.5f * MathF.Sin(lx * 0.015f - t * 0.8f);
                float cr = 0.16f + 0.45f * amp, cg = 0.90f - 0.35f * amp, cb = 0.65f + 0.32f * amp;
                Render.Glow(b, popW, popH, x, wave1 * scale, 26f * scale, 0.11f, cr, cg, cb);
            }
        }
        else if (vis == SceneKind.Sun)
        {
            Render.Glow(b, popW, popH, popW * 0.88f, 18f * scale, 145f * scale, 0.24f, 1.0f, 0.84f, 0.36f);
            Render.Line(b, popW, popH, popW * 0.88f, 0, popW * 0.35f, popH * 0.45f, 34f * scale, 1.0f, 0.90f, 0.55f, 0.07f);
        }
        else if (vis == SceneKind.Storm)
        {
            if (Rnd.F(0, 1) < 0.014f) popHoverFlash = 0.95f;
            popHoverFlash = MathF.Max(0f, popHoverFlash - dt * 3.8f);
            if (popHoverFlash > 0.02f)
                Render.Glow(b, popW, popH, popW * 0.55f, popH * 0.18f, 210f * scale, 0.24f * popHoverFlash, 0.78f, 0.88f, 1.0f);
        }

        float dtEff = Math.Clamp(dt, 0.004f, 0.05f);
        int bgCount = EffectivePowerSaving ? Math.Min(12, popBgParticles.Length) : popBgParticles.Length;
        for (int i = 0; i < bgCount; i++)
        {
            ref var p = ref popBgParticles[i];
            switch (vis)
            {
                case SceneKind.Rain:
                case SceneKind.Storm:
                {
                    bool st = vis == SceneKind.Storm;
                    p.X += (st ? 68f : 18f) * dtEff;
                    p.Y += (st ? 340f : 260f) * dtEff;
                    if (p.Y > PopLogicalH + 14) { p.Y = -14; p.X = Rnd.F(-30, PopLogicalW); }
                    if (p.X > PopLogicalW + 14) p.X -= PopLogicalW + 28;
                    float len = (8f + p.Sz * 2.2f) * scale, dx = (st ? 2.4f : 0.7f) * scale;
                    Render.Line(b, popW, popH, p.X * scale, p.Y * scale, p.X * scale - dx, p.Y * scale - len, 1.15f * scale, 0.78f, 0.90f, 1.0f, p.Alpha * 0.52f);
                    break;
                }
                case SceneKind.Wind:
                {
                    p.X += (210f + p.Sz * 30f) * dtEff;
                    p.Y += MathF.Sin(t * 2.2f + p.Phase) * 18f * dtEff;
                    if (p.X > PopLogicalW + 28) { p.X = -28; p.Y = Rnd.F(12, PopLogicalH - 12); }
                    Render.Line(b, popW, popH, p.X * scale, p.Y * scale, (p.X - 18f - p.Sz * 3f) * scale, p.Y * scale, 1.2f * scale, 0.84f, 0.92f, 1.0f, p.Alpha * 0.36f);
                    break;
                }
                case SceneKind.Bubbles:
                {
                    p.X += MathF.Sin(t * 1.4f + p.Phase) * 12f * dtEff;
                    p.Y -= (26f + p.Sz * 4f) * dtEff;
                    if (p.Y < -14) { p.Y = PopLogicalH + 14; p.X = Rnd.F(12, PopLogicalW - 12); }
                    float rad = (p.Sz * 2.1f + 2.5f) * scale;
                    Render.Circle(b, popW, popH, p.X * scale, p.Y * scale, rad, 0.58f, 0.88f, 1.0f, p.Alpha * 0.24f);
                    Render.Circle(b, popW, popH, (p.X - p.Sz * 0.65f) * scale, (p.Y - p.Sz * 0.65f) * scale, MathF.Max(1f, rad * 0.26f), 1f, 1f, 1f, p.Alpha * 0.52f);
                    break;
                }
                case SceneKind.Stars:
                case SceneKind.Fireflies:
                {
                    bool ff = vis == SceneKind.Fireflies;
                    p.X += MathF.Cos(t * 0.9f + p.Phase) * (ff ? 16f : 1.5f) * dtEff;
                    p.Y += MathF.Sin(t * 1.1f + p.Phase * 1.3f) * (ff ? 14f : 1.0f) * dtEff;
                    if (p.X < 6) p.X = PopLogicalW - 6; if (p.X > PopLogicalW - 6) p.X = 6;
                    if (p.Y < 6) p.Y = PopLogicalH - 6; if (p.Y > PopLogicalH - 6) p.Y = 6;
                    float tw = 0.35f + 0.65f * (0.5f + 0.5f * MathF.Sin(t * 3.0f + p.Phase * 2f));
                    (float cr, float cg, float cb) = ff ? (0.82f, 1.0f, 0.34f) : (0.94f, 0.96f, 1.0f);
                    Render.Glow(b, popW, popH, p.X * scale, p.Y * scale, (p.Sz * 2.4f + 2f) * scale, p.Alpha * tw * 0.45f, cr, cg, cb);
                    Render.Circle(b, popW, popH, p.X * scale, p.Y * scale, MathF.Max(1f, p.Sz * 0.55f) * scale, 1f, 1f, 0.92f, p.Alpha * tw);
                    break;
                }
                case SceneKind.Leaves:
                case SceneKind.Blossoms:
                {
                    bool pink = vis == SceneKind.Blossoms;
                    p.X += (18f + MathF.Sin(t * 1.7f + p.Phase) * 20f) * dtEff;
                    p.Y += (34f + p.Sz * 6f) * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(0, PopLogicalW); }
                    if (p.X > PopLogicalW + 10) p.X -= PopLogicalW + 20;
                    (float cr, float cg, float cb) = pink ? (1.0f, 0.70f, 0.84f) : ((p.Kind & 1) == 0 ? (0.96f, 0.46f, 0.14f) : (0.96f, 0.72f, 0.18f));
                    Render.RoundRect(b, popW, popH, p.X * scale, p.Y * scale, (p.Sz * 0.8f + 1.5f) * scale, (p.Sz * 0.45f + 0.8f) * scale, 1.0f * scale, t * 2.2f + p.Phase, p.X * scale, p.Y * scale, cr, cg, cb, p.Alpha * 0.55f);
                    break;
                }
                case SceneKind.Confetti:
                case SceneKind.Fireworks:
                {
                    p.X += MathF.Sin(t * 2.0f + p.Phase) * 22f * dtEff;
                    p.Y += (vis == SceneKind.Fireworks ? 36f : 56f) * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(12, PopLogicalW - 12); }
                    (float cr, float cg, float cb) = (p.Kind % 4) switch { 0 => (1f, 0.34f, 0.46f), 1 => (0.28f, 0.84f, 1f), 2 => (1f, 0.84f, 0.22f), _ => (0.72f, 0.48f, 1f) };
                    if (vis == SceneKind.Fireworks) Render.Glow(b, popW, popH, p.X * scale, p.Y * scale, p.Sz * 2.2f * scale, p.Alpha * 0.45f, cr, cg, cb);
                    else Render.RoundRect(b, popW, popH, p.X * scale, p.Y * scale, 2.5f * scale, 1.4f * scale, 0.5f * scale, t * 3.5f + p.Phase, p.X * scale, p.Y * scale, cr, cg, cb, p.Alpha * 0.62f);
                    break;
                }
                case SceneKind.Sun:
                {
                    p.X += MathF.Sin(t * 0.8f + p.Phase) * 10f * dtEff;
                    p.Y += 16f * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(10, PopLogicalW - 10); }
                    Render.Glow(b, popW, popH, p.X * scale, p.Y * scale, (p.Sz * 2f + 1.5f) * scale, p.Alpha * 0.34f, 1.0f, 0.88f, 0.42f);
                    break;
                }
                default: // Snow & Aurora gentle flakes
                {
                    p.X += MathF.Sin(t * 1.4f + p.Phase) * 14f * dtEff;
                    p.Y += (28f + p.Sz * 8f) * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(0, PopLogicalW); }
                    Render.Disc(b, popW, popH, p.X * scale, p.Y * scale, MathF.Max(1.2f, p.Sz * 0.72f) * scale, p.Alpha * 0.52f);
                    break;
                }
            }
        }
    }

    static void PaintPopup()
    {
        PAINTSTRUCT ps;
        IntPtr hdc = BeginPaint(popup, out ps);
        uint* b = (uint*)popBits;
        popHits.Clear();
        popSliders.Clear();
        popTexts.Clear();

        (SceneKind kind, string name)[] scenes =
        {
            (SceneKind.Off, "Off"), (SceneKind.Snow, "Snow"), (SceneKind.Auto, "Auto"), (SceneKind.Rain, "Rain"), (SceneKind.Storm, "Storm"),
            (SceneKind.Wind, "Wind"), (SceneKind.Sun, "Sun"), (SceneKind.Stars, "Stars"), (SceneKind.Leaves, "Leaves"), (SceneKind.Blossoms, "Blossom"),
            (SceneKind.Bubbles, "Bubbles"), (SceneKind.Fireflies, "Firefly"), (SceneKind.Fireworks, "Firework"), (SceneKind.Aurora, "Aurora"), (SceneKind.Confetti, "Confetti"),
        };

        SceneKind? hoveredCardScene = null;
        if (activeTab == 0 && hoverId.StartsWith("sc_", StringComparison.Ordinal) && int.TryParse(hoverId.AsSpan(3), out int hIdx) && hIdx >= 0 && hIdx < scenes.Length)
            hoveredCardScene = scenes[hIdx].kind;

        popHoverFade = hoveredCardScene.HasValue
            ? MathF.Min(1f, popHoverFade + MathF.Max(0.004f, popAnimDt) * 10f)
            : MathF.Max(0f, popHoverFade - MathF.Max(0.004f, popAnimDt) * 8f);

        SceneKind activeApplied = world.MixMode ? world.WallpaperScene : (world.Scene == SceneKind.Auto ? world.EffectiveScene : world.Scene);
        PaintPopupBackdrop(b, hoveredCardScene ?? activeApplied, popAnimDt, world.Time);

        // Subtle inner edge rim around popup for crisp glass finish
        Render.RoundRect(b, popW, popH, PopLogicalW * 0.5f * scale, PopLogicalH * 0.5f * scale,
                         PopLogicalW * 0.5f * scale, PopLogicalH * 0.5f * scale, 10f * scale, 0, 0, 0, 1f, 1f, 1f, 0.05f);

        float pad = 16f, innerW = PopLogicalW - pad * 2f;

        // Top Header Strip: Brand + Live Status Badge + Quick Controls (Pause / Clear / Close)
        DrawSceneIcon(b, paused ? SceneKind.Off : SceneKind.Snow, pad + 11f, 25f, true);
        AddText(pad + 25f, 12f, 118f, 26f, "WinterIsComing", GdiColor(248, 250, 255), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

        string hdrStatus = paused
            ? "Paused"
            : (world.FullScreenSnowOn
                ? (world.FullSnowAutoClearing ? "Snow • Auto-Clearing" : "Full-Screen Snow")
                : (world.MixMode ? world.MixSummary : $"{world.EffectiveScene} • {Cfg.TargetFlakes}"));
        float stX = pad + 146f, stW = 196f, stH = 23f, stY = 13.5f;
        float stCx = (stX + stW * 0.5f) * scale, stCy = (stY + stH * 0.5f) * scale;
        Render.RoundRect(b, popW, popH, stCx, stCy, stW * 0.5f * scale, stH * 0.5f * scale, 11.5f * scale, 0, stCx, stCy,
                         paused ? 0.42f : 0.24f, paused ? 0.22f : 0.42f, paused ? 0.26f : 0.72f, 0.34f);
        AddText(stX + 8f, stY, stW - 16f, stH, hdrStatus,
                paused ? GdiColor(255, 198, 206) : GdiColor(186, 226, 255), fontSmall, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

        float clsX = pad + innerW - 28f, clrHdrX = clsX - 58f, psHdrX = clrHdrX - 72f;
        DrawCard(b, psHdrX, 12f, 66f, 26f, 8, paused, "hdr_pause");
        AddText(psHdrX, 12f, 66f, 26f, paused ? "Resume" : "Pause", paused ? GdiColor(255, 228, 178) : GdiColor(228, 232, 246), fontSmall);
        popHits.Add((psHdrX, 12f, 66f, 26f, "hdr_pause", ToggleUserPause));

        DrawCard(b, clrHdrX, 12f, 52f, 26f, 8, false, "hdr_clr");
        AddText(clrHdrX, 12f, 52f, 26f, "Clear", GdiColor(218, 230, 248), fontSmall);
        popHits.Add((clrHdrX, 12f, 52f, 26f, "hdr_clr", () => { EndDrag(); world.ClearAll(); }));

        DrawCard(b, clsX, 12f, 28f, 26f, 8, false, "hdr_close");
        AddText(clsX, 12f, 28f, 26f, "×", GdiColor(220, 224, 240), fontSemi);
        popHits.Add((clsX, 12f, 28f, 26f, "hdr_close", HidePopup));

        // 7 Clean Tabs: Scene | Toys | Physics | Vehicles | Buddies | Focus | Power
        Render.RoundRect(b, popW, popH, PopLogicalW * 0.5f * scale, 62f * scale, innerW * 0.5f * scale, 16f * scale, 11f * scale, 0, 0, 0, 0.06f, 0.07f, 0.12f, 0.86f);
        string[] tabs = { "Scene", "Toys", "Physics", "Vehicles", "Buddies", "Focus", "Power" };
        float tabW = (innerW - 8f) / tabs.Length;
        for (int i = 0; i < tabs.Length; i++)
        {
            float tx = pad + 4f + i * tabW, ty = 49f, th = 26f;
            string tid = $"tab_{i}";
            bool act = i == activeTab, hov = hoverId == tid;
            if (act || hov)
            {
                float tcx = (tx + tabW * 0.5f) * scale, tcy = (ty + th * 0.5f) * scale;
                float r = act ? 0.44f : 0.20f, g = act ? 0.38f : 0.22f, bl = act ? 0.94f : 0.34f;
                Render.RoundRect(b, popW, popH, tcx, tcy, tabW * 0.5f * scale, th * 0.5f * scale, 8 * scale, 0, tcx, tcy, r, g, bl, act ? 0.94f : 0.78f);
            }
            int cap = i;
            popHits.Add((tx, ty, tabW, th, tid, () => activeTab = cap));
            AddText(tx, ty, tabW, th, tabs[i], act ? GdiColor(255, 255, 255) : GdiColor(186, 192, 214), fontSemi);
        }

        if (activeTab == 0) // Scene
        {
            float gap = 7f, cw = (innerW - gap * 4f) / 5f, ch = 53f;
            float dtCard = Math.Clamp(popAnimDt, 0.004f, 0.05f);
            for (int i = 0; i < scenes.Length; i++)
            {
                int row = i / 5, col = i % 5;
                float x = pad + col * (cw + gap), y = 88f + row * (ch + gap);
                var (sk, nm) = scenes[i];
                bool act = world.MixMode
                    ? (SnowWorld.IsMixable(sk) && world.HasWeather(sk))
                    : world.Scene == sk;
                string id = $"sc_{i}";
                bool isHov = hoverId == id;
                popCardHover[i] = isHov
                    ? MathF.Min(1f, popCardHover[i] + dtCard * 12f)
                    : MathF.Max(0f, popCardHover[i] - dtCard * 9f);

                DrawCard(b, x, y, cw, ch, 10, act, id, popCardHover[i]);
                DrawSceneIcon(b, sk, x + cw * 0.5f, y + 19f - popCardHover[i] * 1.6f, act || popCardHover[i] > 0.3f);
                AddText(x, y + 32f, cw, 18f, nm, (act || popCardHover[i] > 0.4f) ? GdiColor(255, 255, 255) : GdiColor(220, 224, 238), fontSmall);
                popHits.Add((x, y, cw, ch, id, () =>
                {
                    world.SetScene(sk);
                    SaveSceneAndMixSettings();
                    SyncSceneWallpaper(force: true);
                    CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
                }));
            }

            // Live Hover Preview Banner + Mix Mode
            float bannerY = 270f, bannerH = 52f;
            float mixW = 138f, infoW = innerW - mixW - 8f;
            DrawCard(b, pad, bannerY, infoW, bannerH, 11, false, "sc_prev_box", popHoverFade * 0.85f);
            SceneKind dispKind = hoveredCardScene ?? (world.MixMode ? world.WallpaperScene : world.EffectiveScene);
            DrawSceneIcon(b, dispKind, pad + 24f, bannerY + bannerH * 0.5f, true);
            string topLine = hoveredCardScene.HasValue
                ? $"Preview: {hoveredCardScene.Value}"
                : (world.MixMode ? world.MixSummary : (world.Scene == SceneKind.Off ? "Effects Off" : $"Active: {world.EffectiveScene}"));
            string subLine = hoveredCardScene.HasValue
                ? SceneDescription(hoveredCardScene.Value)
                : (world.MixMode ? "Combined physics & smart wallpaper active" : (world.Scene == SceneKind.Off ? "Extras active (lights, dimmer & toys)" : "Sky, window ledges & fluid physics active"));
            AddText(pad + 46f, bannerY + 6f, infoW - 54f, 19f, topLine,
                    hoveredCardScene.HasValue ? GdiColor(172, 225, 255) : GdiColor(246, 248, 255), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 46f, bannerY + 27f, infoW - 54f, 18f, subLine,
                    hoveredCardScene.HasValue ? GdiColor(218, 226, 245) : GdiColor(176, 182, 206), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawMiniToggle(b, pad + infoW + 8f, bannerY, mixW, bannerH, "mix_mode", "Mix Mode", world.MixMode, () =>
            {
                world.ToggleMixMode();
                SaveSceneAndMixSettings();
                SyncSceneWallpaper(force: true);
                CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
            });

            // Atmosphere & 4K Wallpaper Panel
            DrawPanel(b, pad, 332f, innerW, 104f, 13f);
            AddText(pad + 12f, 340f, innerW - 24f, 15f, "ATMOSPHERE & 4K WALLPAPER", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float mw3 = (innerW - 32f) / 3f;
            DrawMiniToggle(b, pad + 10f, 359f, mw3, 32f, "fairy", "Fairy Lights", world.LightsOn, () =>
            {
                world.LightsOn = !world.LightsOn;
                SaveSetting("fairyLights", world.LightsOn);
            });
            DrawMiniToggle(b, pad + 16f + mw3, 359f, mw3, 32f, "sky_fx", "Sky Effects", world.SkyEffectsOn, () =>
            {
                world.SkyEffectsOn = !world.SkyEffectsOn;
                SaveSetting("skyEffects", world.SkyEffectsOn);
            });
            DrawMiniToggle(b, pad + 22f + mw3 * 2f, 359f, mw3, 32f, "day_tint", "Golden Tint", world.DayTintOn, () =>
            {
                world.DayTintOn = !world.DayTintOn;
                SaveSetting("dayTint", world.DayTintOn);
            });

            var effSc = world.WallpaperScene;
            bool hasWp = WallpaperBaseName(effSc) != null;
            int curWp = hasWp ? wpVariants[(int)effSc] + 1 : 0;
            float wpTogW = 96f, wpNavW = innerW - wpTogW - 28f, btnSq = 38f;
            DrawCard(b, pad + 10f, 397f, btnSq, 31f, 8, false, "wp_prev");
            AddText(pad + 10f, 397f, btnSq, 31f, "<", GdiColor(238, 240, 250), fontSemi);
            if (hasWp) popHits.Add((pad + 10f, 397f, btnSq, 31f, "wp_prev", () => CycleWallpaper(-1)));

            float wpMidX = pad + 10f + btnSq + 6f, wpMidW = wpNavW - btnSq * 2f - 12f;
            DrawCard(b, wpMidX, 397f, wpMidW, 31f, 8, sceneWallpaperOn && hasWp, "wp_next_lbl");
            AddText(wpMidX, 397f, wpMidW, 31f,
                    hasWp ? (world.MixMode ? $"WP ({effSc})  {curWp} / {WallpapersPerScene}" : $"Wallpaper  {curWp} / {WallpapersPerScene}  (Next)") : "No Wallpaper (Off)",
                    sceneWallpaperOn && hasWp ? GdiColor(255, 255, 255) : GdiColor(186, 190, 210), fontSmall);
            if (hasWp) popHits.Add((wpMidX, 397f, wpMidW, 31f, "wp_next_lbl", () => CycleWallpaper(1)));

            float wpRightBtnX = wpMidX + wpMidW + 6f;
            DrawCard(b, wpRightBtnX, 397f, btnSq, 31f, 8, false, "wp_next");
            AddText(wpRightBtnX, 397f, btnSq, 31f, ">", GdiColor(238, 240, 250), fontSemi);
            if (hasWp) popHits.Add((wpRightBtnX, 397f, btnSq, 31f, "wp_next", () => CycleWallpaper(1)));

            DrawMiniToggle(b, pad + 18f + wpNavW, 397f, wpTogW, 31f, "sc_wp", "4K WP", sceneWallpaperOn, () =>
            {
                sceneWallpaperOn = !sceneWallpaperOn;
                SaveSetting("sceneWallpaper", sceneWallpaperOn);
                SyncSceneWallpaper(force: true);
            });

            // Window Look Panel
            DrawPanel(b, pad, 446f, innerW, 96f, 13f);
            AddText(pad + 12f, 454f, innerW - 24f, 15f, "WINDOW LOOK", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            string[] looks = { "None", "Rainbow", "Flashlight", "Glow frame", "Icicles", "Frost" };
            float lw3 = (innerW - 32f) / 3f;
            for (int i = 0; i < looks.Length; i++)
            {
                int row = i / 3, col = i % 3;
                float x = pad + 10f + col * (lw3 + 6f), y = 472f + row * 33f;
                bool act = (int)world.WinLook == i;
                string lid = $"lk_{i}";
                DrawCard(b, x, y, lw3, 28f, 8, act, lid);
                AddText(x, y, lw3, 28f, looks[i], act ? GdiColor(255, 255, 255) : GdiColor(216, 220, 236), fontSmall);
                int cap = i;
                popHits.Add((x, y, lw3, 28f, lid, () => { world.WinLook = (WindowLook)cap; SaveSettingRaw("winLook", cap.ToString()); }));
            }

            DrawCard(b, pad, 552f, innerW, 38f, 11, false, "sc_cel");
            AddText(pad, 552f, innerW, 38f, "Launch Celebration Fireworks Burst", GdiColor(252, 228, 152), fontSemi);
            popHits.Add((pad, 552f, innerW, 38f, "sc_cel", () => world.TriggerCelebration()));

            AddText(pad, 595f, innerW, 18f, "Hover any card for live preview  •  Open Toys tab for Gulail, Snowman & Full-Screen Snow", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 1) // Toys & Festive Fun
        {
            AddText(pad, 88f, innerW, 15f, "INTERACTIVE TOYS & CHRISTMAS PROPS", GdiColor(180, 188, 218), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float cw2 = (innerW - 10f) / 2f, ch2 = 66f, gapY = 10f;

            DrawFeatureCard(b, pad, 108f, cw2, ch2, "sling_on", "Gulail (Slingshot)", "Aim & shoot snowmen, gifts & bells",
                            world.SlingshotOn, 0.96f, 0.68f, 0.24f, "gulail", () =>
            {
                world.SetSlingshotEnabled(!world.SlingshotOn);
                SaveSetting("slingshot", world.SlingshotOn);
            });
            DrawFeatureCard(b, pad + cw2 + 10f, 108f, cw2, ch2, "balls", "Snowballs & Snowman", "Roll, drag & stack 3-ball snowmen",
                            world.SnowballsOn, 0.44f, 0.80f, 1.0f, "snowman", () =>
            {
                world.SnowballsOn = !world.SnowballsOn;
                SaveSetting("snowballs", world.SnowballsOn);
            });

            DrawFeatureCard(b, pad, 108f + ch2 + gapY, cw2, ch2, "fest_on", "Festive Gifts & Bells", "Santa sleigh, trees & jingle bells",
                            world.FestivePropsOn, 0.94f, 0.34f, 0.42f, "gifts", () =>
            {
                world.FestivePropsOn = !world.FestivePropsOn;
                SaveSetting("festiveProps", world.FestivePropsOn);
            });
            DrawFeatureCard(b, pad + cw2 + 10f, 108f + ch2 + gapY, cw2, ch2, "fire_on", "Cozy Campfire", "Warm glowing fire & floating sparks",
                            world.CampfireOn, 1.0f, 0.56f, 0.20f, "campfire", () =>
            {
                world.CampfireOn = !world.CampfireOn;
                SaveSetting("campfire", world.CampfireOn);
            });

            DrawFeatureCard(b, pad, 108f + (ch2 + gapY) * 2f, cw2, ch2, "fs_snow", "Full-Screen Snow", "Uncapped deep snow + auto car clear",
                            world.FullScreenSnowOn, 0.34f, 0.88f, 0.98f, "fssnow", () =>
            {
                world.SetFullScreenSnow(!world.FullScreenSnowOn);
                SaveSetting("fullScreenSnow", world.FullScreenSnowOn);
                SaveSetting("snowCrane", world.CraneOn);
                SaveSetting("vehicleAuto", world.VehicleAuto);
            });
            DrawFeatureCard(b, pad + cw2 + 10f, 108f + (ch2 + gapY) * 2f, cw2, ch2, "layer_br", "Layer Brush", "Sweep mouse to peel snow layer-by-layer",
                            world.LayerBrushOn, 0.62f, 0.52f, 0.98f, "brush", () =>
            {
                world.LayerBrushOn = !world.LayerBrushOn;
                if (world.LayerBrushOn && !world.MouseSweepOn) { world.MouseSweepOn = true; SaveSetting("mouseSweep", true); }
                SaveSetting("layerBrush", world.LayerBrushOn);
            });

            // Quick Actions Panel
            DrawPanel(b, pad, 338f, innerW, 148f, 13f);
            AddText(pad + 12f, 346f, innerW - 24f, 15f, "QUICK ACTIONS & SNOW CONTROLS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float aw = (innerW - 30f) / 2f, ah = 50f;
            DrawActionTile(b, pad + 10f, 368f, aw, ah, "spawn_sm", "Spawn Big Snowman", "Drops a 3-ball snowman behind windows",
                           0.44f, 0.80f, 1.0f, "snowman", () => world.SpawnBigSnowman());
            DrawActionTile(b, pad + 20f + aw, 368f, aw, ah, "launch_sg", "Launch Gift Sleigh", "Flies Santa sleigh & drops parachute gift",
                           0.96f, 0.42f, 0.46f, "sleigh", () => world.LaunchGiftSleigh());
            DrawActionTile(b, pad + 10f, 426f, aw, ah, "rem_layer", "-1 Snow Layer", "Smoothly peels one layer across desktop",
                           0.98f, 0.82f, 0.34f, "layer", () => world.RemoveSnowLayer());
            DrawActionTile(b, pad + 20f + aw, 426f, aw, ah, "clr_r", "Clear All Snow", "Resets snow, piles & active balls cleanly",
                           0.62f, 0.68f, 0.90f, "clear", () => { EndDrag(); world.ClearAll(); });

            // Mini How-To-Play Panel
            DrawPanel(b, pad, 496f, innerW, 98f, 13f);
            AddText(pad + 12f, 504f, innerW - 24f, 15f, "QUICK PLAY TIPS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 14f, 524f, innerW - 28f, 20f, "•  Gulail: Drag pouch back on desktop & release to shoot snowmen, gifts & bells!",
                    GdiColor(220, 228, 246), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 14f, 545f, innerW - 28f, 20f, "•  Full-Screen Snow: Snow builds deeply, then the car clears it smoothly layer-by-layer.",
                    GdiColor(200, 222, 248), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 14f, 566f, innerW - 28f, 20f, "•  Desktop Props: Snowmen, trees & gulail stay behind open windows so you can work cleanly.",
                    GdiColor(176, 188, 214), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            AddText(pad, 599f, innerW, 18f, "Tip: Turn on Physics settings in the next tab for trails, splashes & layer depth", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 2) // Physics
        {
            // Panel 1: Cursor & Window Interaction
            DrawPanel(b, pad, 88f, innerW, 136f, 13f);
            AddText(pad + 12f, 97f, innerW - 24f, 15f, "CURSOR & WINDOW INTERACTION", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float pw2 = (innerW - 30f) / 2f, ph2 = 44f;
            DrawFeatureCard(b, pad + 10f, 118f, pw2, ph2, "sweep", "Mouse Sweep", "Scatter snow & splash puddles",
                            world.MouseSweepOn, 0.48f, 0.78f, 1.0f, "sweep", () =>
            {
                world.MouseSweepOn = !world.MouseSweepOn;
                SaveSetting("mouseSweep", world.MouseSweepOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 20f + pw2, 118f, pw2, ph2, "shake", "Window Shake", "Shake window for snowballs",
                            world.WindowShakeOn, 0.62f, 0.56f, 0.98f, "shake", () =>
            {
                world.WindowShakeOn = !world.WindowShakeOn;
                SaveSetting("winShake", world.WindowShakeOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 10f, 169f, pw2, ph2, "clickb", "Click Burst", "Click desktop to burst particles",
                            world.ClickBurstOn, 0.98f, 0.76f, 0.28f, "burst", () =>
            {
                world.ClickBurstOn = !world.ClickBurstOn;
                SaveSetting("clickBurst", world.ClickBurstOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 20f + pw2, 169f, pw2, ph2, "foot_on", "Footprints & Drips", "Trail steps & melting roof drips",
                            world.FootprintsOn, 0.38f, 0.86f, 0.74f, "foot", () =>
            {
                world.FootprintsOn = !world.FootprintsOn;
                SaveSetting("footprints", world.FootprintsOn);
            }, compact: true);

            // Panel 2: Trail, Splash & Radius
            DrawPanel(b, pad, 234f, innerW, 176f, 13f);
            AddText(pad + 12f, 243f, innerW - 24f, 15f, "MOUSE TRAIL & SPLASH PHYSICS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            AddText(pad + 12f, 262f, innerW - 24f, 15f, "Trail Style", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            DrawSegmented(b, pad + 10f, 279f, innerW - 20f, 32f, "trail", new[] { "None", "Snowdust", "Sparkles", "Bubbles" }, world.MouseTrailMode, idx =>
            {
                world.MouseTrailMode = idx;
                SaveSettingRaw("trail", idx.ToString());
            });

            AddText(pad + 12f, 316f, innerW - 24f, 15f, "Splash & Push Force", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            DrawSegmented(b, pad + 10f, 333f, innerW - 20f, 32f, "splash", new[] { "Off", "Low", "Normal", "High" }, world.SplashLevel, idx =>
            {
                world.SplashLevel = idx;
                SaveSettingRaw("sweepSplash", idx.ToString());
            });

            DrawSlider(b, pad + 10f, 371f, innerW - 20f, 31f, "sl_mrad", "Mouse Radius", $"{(int)MathF.Round(world.MouseRadius)}px",
                       (world.MouseRadius - 20f) / 120f, t01 =>
            {
                world.MouseRadius = MathF.Round(20f + t01 * 120f);
                settings["mouseRadius"] = ((int)world.MouseRadius).ToString();
            });

            // Panel 3: Snow & Water Layer Depth
            DrawPanel(b, pad, 420f, innerW, 148f, 13f);
            if (world.FullScreenSnowOn)
            {
                AddText(pad + 12f, 429f, innerW - 24f, 15f, "SNOW & WATER LAYER DEPTH — AUTO (FULL-SCREEN SNOW ON)", GdiColor(136, 206, 248), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                float bx = (pad + innerW * 0.5f) * scale, by = 482f * scale;
                Render.RoundRect(b, popW, popH, bx, by, (innerW - 20f) * 0.5f * scale, 28f * scale, 10f * scale, 0, bx, by, 0.09f, 0.12f, 0.19f, 0.85f);
                string autoNote = world.FullSnowAutoClearing
                    ? "Car is currently auto-clearing full-screen snow layer-by-layer..."
                    : "Custom depth is paused while Full-Screen Snow builds & triggers the car automatically.";
                AddText(pad + 18f, 456f, innerW - 36f, 52f, autoNote, GdiColor(176, 224, 255), fontSmall, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

                DrawCard(b, pad + 120f, 520f, innerW - 240f, 34f, 9, false, "ph_fs_off");
                AddText(pad + 120f, 520f, innerW - 240f, 34f, "Return to Manual Layer Depth", GdiColor(246, 248, 255), fontSmall);
                popHits.Add((pad + 120f, 520f, innerW - 240f, 34f, "ph_fs_off", () =>
                {
                    world.SetFullScreenSnow(false);
                    SaveSetting("fullScreenSnow", world.FullScreenSnowOn);
                    SaveSetting("snowCrane", world.CraneOn);
                    SaveSetting("vehicleAuto", world.VehicleAuto);
                }));
            }
            else
            {
                AddText(pad + 12f, 429f, innerW - 24f, 15f, "SNOW & WATER LAYER DEPTH", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                AddText(pad + 12f, 449f, innerW - 24f, 15f, "Depth Preset", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                DrawSegmented(b, pad + 10f, 467f, innerW - 20f, 34f, "layerw", new[] { "Thin", "Normal", "Thick", "Deep" }, world.LayerLevel, idx =>
                {
                    world.SetLayerLevel(idx);
                    settings["layerWidth"] = idx.ToString();
                    settings["layerScale"] = world.CustomLayerScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    FlushSettings();
                });
                DrawSlider(b, pad + 10f, 513f, innerW - 20f, 36f, "sl_layer", "Custom Depth", $"{world.CustomLayerScale:0.00}x",
                           (world.CustomLayerScale - 0.30f) / 4.70f, t01 =>
                {
                    float val = MathF.Round((0.30f + t01 * 4.70f) * 100f) / 100f;
                    world.SetCustomLayerScale(val);
                    settings["layerScale"] = world.CustomLayerScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    settings["layerWidth"] = world.LayerLevel.ToString();
                });
            }

            AddText(pad, 582f, innerW, 20f, "Tip: Scroll mouse wheel over any slider bar to fine-tune values smoothly", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 3) // Vehicles
        {
            DrawPanel(b, pad, 88f, innerW, 98f, 13f);
            float mw2 = (innerW - 28f) / 2f;
            DrawMiniToggle(b, pad + 10f, 99f, mw2, 34f, "veh_on", "Snow Vehicle", world.CraneOn, () =>
            {
                world.SetCraneEnabled(!world.CraneOn);
                SaveSetting("snowCrane", world.CraneOn);
            });
            DrawMiniToggle(b, pad + 18f + mw2, 99f, mw2, 34f, "ramp_on", "Snow Ramp Jump", world.RampJumpOn, () =>
            {
                world.RampJumpOn = !world.RampJumpOn;
                SaveSetting("rampJump", world.RampJumpOn);
            });

            DrawSegmented(b, pad + 10f, 141f, innerW - 20f, 32f, "veh_auto", new[] { "Auto (Weather)", "Manual Select" }, world.VehicleAuto ? 0 : 1, idx =>
            {
                world.VehicleAuto = idx == 0;
                SaveSetting("vehicleAuto", world.VehicleAuto);
                if (!world.CraneOn) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                if (!world.VehicleAuto) world.Crane.Kind = world.ManualVehicleKind;
            });

            DrawPanel(b, pad, 196f, innerW, 286f, 13f);
            var autoVeh = world.AutoVehicleKindForWeather();
            string vehHeader = !world.CraneOn ? "CHOOSE VEHICLE (CURRENTLY OFF)"
                : (world.VehicleAuto
                    ? (autoVeh.HasValue ? $"AUTO ACTIVE: {autoVeh.Value} (TAP TO PICK MANUAL)" : "AUTO PARKED (NOT NEEDED IN THIS WEATHER)")
                    : "MANUAL SELECT (ACTIVE IN ALL WEATHERS)");
            AddText(pad + 12f, 205f, innerW - 24f, 15f, vehHeader, GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            (VehicleKind kind, string label, (float r, float g, float bl) col)[] vehs =
            {
                (VehicleKind.Bulldozer, "Bulldozer", (0.96f, 0.72f, 0.08f)),
                (VehicleKind.SportsCar, "Sports Car", (0.90f, 0.16f, 0.20f)),
                (VehicleKind.PickupTruck, "4x4 Truck", (0.16f, 0.48f, 0.88f)),
                (VehicleKind.Tractor, "Tractor", (0.18f, 0.68f, 0.24f)),
                (VehicleKind.MonsterTruck, "Monster", (0.58f, 0.22f, 0.84f)),
                (VehicleKind.PoliceCar, "Police Car", (0.18f, 0.46f, 0.94f)),
                (VehicleKind.FireTruck, "Fire Truck", (0.88f, 0.14f, 0.16f)),
                (VehicleKind.CyberTruck, "Cybertruck", (0.74f, 0.78f, 0.85f)),
                (VehicleKind.FormulaCar, "F1 Racer", (0.06f, 0.74f, 0.88f)),
            };
            float vgapX = 8f, vgapY = 8f, vw = (innerW - 20f - vgapX * 2f) / 3f, vh = 74f;
            for (int i = 0; i < vehs.Length; i++)
            {
                int row = i / 3, col = i % 3;
                float x = pad + 10f + col * (vw + vgapX), y = 228f + row * (vh + vgapY);
                var (vk, nm, cc) = vehs[i];
                bool act = world.EffectiveCraneOn && world.Crane.Kind == vk;
                string id = $"veh_{i}";
                DrawCard(b, x, y, vw, vh, 10, act, id);

                float mx = (x + vw * 0.5f) * scale, my = (y + 26f) * scale;
                float bodyR = vk == VehicleKind.PoliceCar ? 0.14f : cc.r;
                float bodyG = vk == VehicleKind.PoliceCar ? 0.16f : cc.g;
                float bodyB = vk == VehicleKind.PoliceCar ? 0.22f : cc.bl;
                Render.RoundRect(b, popW, popH, mx, my, 13.5f * scale, 4.8f * scale, 2.8f * scale, 0, mx, my, bodyR, bodyG, bodyB);
                Render.RoundRect(b, popW, popH, mx - 1.5f * scale, my - 5.0f * scale, 6.6f * scale, 3.1f * scale, 1.8f * scale, 0, mx, my,
                                 vk == VehicleKind.PoliceCar ? 0.94f : bodyR, vk == VehicleKind.PoliceCar ? 0.96f : bodyG, vk == VehicleKind.PoliceCar ? 0.99f : bodyB);
                if (vk == VehicleKind.PoliceCar)
                {
                    Render.Circle(b, popW, popH, mx - 3.2f * scale, my - 8.4f * scale, 1.6f * scale, 1.0f, 0.20f, 0.22f);
                    Render.Circle(b, popW, popH, mx + 0.5f * scale, my - 8.4f * scale, 1.6f * scale, 0.20f, 0.55f, 1.0f);
                }
                else if (vk == VehicleKind.FireTruck)
                    Render.Line(b, popW, popH, mx - 8.5f * scale, my - 8.4f * scale, mx + 4.5f * scale, my - 8.4f * scale, 1.3f * scale, 0.88f, 0.90f, 0.94f);
                else if (vk == VehicleKind.CyberTruck)
                    Render.Line(b, popW, popH, mx + 7.5f * scale, my - 1.2f * scale, mx + 13.0f * scale, my - 1.2f * scale, 1.5f * scale, 0.42f, 0.95f, 1.0f);
                else if (vk == VehicleKind.FormulaCar)
                    Render.Line(b, popW, popH, mx - 13.5f * scale, my - 7.2f * scale, mx - 8.5f * scale, my - 7.2f * scale, 1.7f * scale, cc.r, cc.g, cc.bl);

                Render.Circle(b, popW, popH, mx - 7.4f * scale, my + 5.2f * scale, 3.1f * scale, 0.12f, 0.13f, 0.16f);
                Render.Circle(b, popW, popH, mx + 7.4f * scale, my + 5.2f * scale, 3.1f * scale, 0.12f, 0.13f, 0.16f);

                AddText(x, y + 43f, vw, 22f, nm, act ? GdiColor(255, 255, 255) : GdiColor(218, 222, 236), fontSmall);
                popHits.Add((x, y, vw, vh, id, () =>
                {
                    world.VehicleAuto = false;
                    world.ManualVehicleKind = vk;
                    world.Crane.Kind = vk;
                    SaveSetting("vehicleAuto", false);
                    SaveSettingRaw("vehicle", ((int)vk).ToString());
                    if (!world.CraneOn) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                }));
            }

            DrawCard(b, pad, 494f, innerW, 40f, 11, false, "drop_v");
            AddText(pad, 494f, innerW, 40f, "Re-drop Vehicle on Top Window", GdiColor(246, 248, 255), fontSemi);
            popHits.Add((pad, 494f, innerW, 40f, "drop_v", () =>
            {
                if (!world.CraneOn) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                world.Crane.SurfaceId = -1;
                world.Crane.State = CraneState.Patrol;
            }));

            DrawPanel(b, pad, 544f, innerW, 56f, 12f);
            string autoTip = world.VehicleAuto
                ? "Auto spawns Bulldozer (Snow), Fire Truck (Storm), Tractor (Leaves),\nPolice Car (Rain) & Sports Car (Confetti). Calm scenes stay clean!"
                : "Manual Mode: Drag any vehicle on desktop & drop onto any window!";
            AddText(pad + 10f, 548f, innerW - 20f, 48f, autoTip, GdiColor(174, 182, 206), fontSmall, DT_CENTER);
        }
        else if (activeTab == 4) // Buddies
        {
            DrawPanel(b, pad, 88f, innerW, 122f, 13f);
            DrawToggleRow(b, pad + 10f, 98f, innerW - 20f, 34f, "bud_on", "Weather Companions (Pick & Drag)", world.BuddiesOn, null, () =>
            {
                world.BuddiesOn = !world.BuddiesOn;
                SaveSetting("buddiesOn", world.BuddiesOn);
            });

            DrawSegmented(b, pad + 10f, 138f, innerW - 20f, 30f, "bud_m", new[] { "Auto (Weather)", "Manual Select" }, world.BuddiesAuto ? 0 : 1, idx =>
            {
                world.BuddiesAuto = idx == 0;
                SaveSetting("buddiesAuto", world.BuddiesAuto);
                if (!world.BuddiesOn) { world.BuddiesOn = true; SaveSetting("buddiesOn", true); }
            });

            DrawCard(b, pad + 10f, 174f, innerW - 20f, 29f, 8, false, "bud_row");
            AddText(pad + 20f, 174f, 130f, 29f, $"Count:  {world.BuddyCount} / 10", GdiColor(238, 240, 252), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            (string lbl, int val, float bwBtn)[] cntBtns = { ("-", -1, 32f), ("+", -2, 32f), ("0", 0, 30f), ("2", 2, 30f), ("5", 5, 30f), ("10", 10, 34f) };
            float bx = pad + innerW - 16f;
            for (int i = cntBtns.Length - 1; i >= 0; i--)
            {
                var (lbl, val, bwBtn) = cntBtns[i];
                bx -= bwBtn;
                bool act = val >= 0 && world.BuddyCount == val;
                string cid = $"bc_{i}";
                DrawCard(b, bx, 177f, bwBtn, 23f, 6, act, cid);
                AddText(bx, 177f, bwBtn, 23f, lbl, act ? GdiColor(255, 255, 255) : GdiColor(220, 224, 238), fontSmall);
                popHits.Add((bx, 177f, bwBtn, 23f, cid, () =>
                {
                    world.BuddyCount = val == -1 ? Math.Max(0, world.BuddyCount - 1)
                                     : (val == -2 ? Math.Min(10, world.BuddyCount + 1) : val);
                    SaveSettingRaw("buddyCount", world.BuddyCount.ToString());
                    if (world.BuddyCount > 0 && !world.BuddiesOn) { world.BuddiesOn = true; SaveSetting("buddiesOn", true); }
                }));
                bx -= 5f;
            }

            AddText(pad, 220f, innerW, 15f, world.BuddiesAuto ? "10 COMPANIONS (TAP TO PICK IN MANUAL)" : "10 COMPANIONS (TAP TO TOGGLE MULTI-SELECT)",
                    GdiColor(180, 188, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            (CompanionKind kind, string name, (float r, float g, float bl) col, (float r, float g, float bl) acc)[] buddiesList =
            {
                (CompanionKind.Person, "Person", (0.90f, 0.24f, 0.26f), (0.98f, 0.78f, 0.16f)),
                (CompanionKind.Cat, "Cat", (0.95f, 0.62f, 0.22f), (0.98f, 0.92f, 0.86f)),
                (CompanionKind.Dog, "Dog", (0.76f, 0.50f, 0.26f), (0.92f, 0.22f, 0.24f)),
                (CompanionKind.Bird, "Bird", (0.28f, 0.68f, 0.96f), (0.98f, 0.82f, 0.24f)),
                (CompanionKind.Penguin, "Penguin", (0.16f, 0.19f, 0.26f), (0.98f, 0.58f, 0.12f)),
                (CompanionKind.Rabbit, "Rabbit", (0.94f, 0.93f, 0.96f), (0.98f, 0.62f, 0.72f)),
                (CompanionKind.Fox, "Fox", (0.92f, 0.40f, 0.14f), (0.98f, 0.96f, 0.92f)),
                (CompanionKind.Duck, "Duck", (0.98f, 0.80f, 0.18f), (0.96f, 0.48f, 0.12f)),
                (CompanionKind.Butterfly, "Butterfly", (0.98f, 0.52f, 0.86f), (0.98f, 0.90f, 0.34f)),
                (CompanionKind.SnowBuddy, "Snow Kid", (0.96f, 0.98f, 1.0f), (0.90f, 0.22f, 0.26f)),
            };
            var eff = world.EffectiveScene;
            float bgapX = 10f, bgapY = 6f, bw2 = (innerW - bgapX) / 2f, bh2 = 39f;
            for (int i = 0; i < buddiesList.Length; i++)
            {
                int row = i / 2, col = i % 2;
                float x = pad + col * (bw2 + bgapX), y = 240f + row * (bh2 + bgapY);
                var (bk, nm, cc, ac) = buddiesList[i];
                bool isActiveInAuto = world.BuddiesAuto && world.Buddies.Exists(u => u.Kind == bk);
                bool isManualSel = !world.BuddiesAuto && (world.ManualMask & (1 << i)) != 0;
                bool act = world.BuddiesOn && world.BuddyCount > 0 && (world.BuddiesAuto ? isActiveInAuto : isManualSel);
                string id = $"bud_{i}";
                DrawCard(b, x, y, bw2, bh2, 10, act, id);

                bool isFly = bk is CompanionKind.Bird or CompanionKind.Butterfly;
                float ix = (x + 25f) * scale;
                float iy = (y + (isFly ? 20f : 29f)) * scale;
                Render.DrawCompanion(b, popW, popH, bk, 0, 1, world.Time * 3.2f, 0f, 0f, false,
                                     cc.r, cc.g, cc.bl, ac.r, ac.g, ac.bl, eff, world.Time, scale * 0.68f, ix, iy, world.BuddyHatsOn);

                AddText(x + 48f, y, bw2 - 56f, bh2, nm, act ? GdiColor(255, 255, 255) : GdiColor(218, 222, 236), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                int bit = 1 << i;
                popHits.Add((x, y, bw2, bh2, id, () =>
                {
                    if (world.BuddiesAuto) { world.BuddiesAuto = false; world.ManualMask = bit; }
                    else { int nextMask = world.ManualMask ^ bit; if (nextMask != 0) world.ManualMask = nextMask; }
                    if (world.BuddyCount == 0) { world.BuddyCount = 2; SaveSettingRaw("buddyCount", "2"); }
                    world.BuddiesOn = true;
                    SaveSettingRaw("buddyMask", world.ManualMask.ToString());
                    SaveSetting("buddiesAuto", false);
                    SaveSetting("buddiesOn", true);
                }));
            }

            DrawPanel(b, pad, 466f, innerW, 102f, 13f);
            AddText(pad + 12f, 474f, innerW - 24f, 15f, "PLAY & ACCESSORIES", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float bmw2 = (innerW - 28f) / 2f;
            DrawMiniToggle(b, pad + 10f, 494f, bmw2, 31f, "b_play", "Weather Play (Games)", world.BuddyPlayOn, () =>
            {
                world.BuddyPlayOn = !world.BuddyPlayOn;
                SaveSetting("buddyPlay", world.BuddyPlayOn);
            });
            DrawMiniToggle(b, pad + 18f + bmw2, 494f, bmw2, 31f, "b_em", "Emotes", world.BuddyEmotesOn, () =>
            {
                world.BuddyEmotesOn = !world.BuddyEmotesOn;
                SaveSetting("buddyEmotes", world.BuddyEmotesOn);
            });
            DrawMiniToggle(b, pad + 10f, 531f, bmw2, 31f, "b_ball", "Toy Ball", world.ToyBallOn, () =>
            {
                world.ToyBallOn = !world.ToyBallOn;
                SaveSetting("toyBall", world.ToyBallOn);
            });
            DrawMiniToggle(b, pad + 18f + bmw2, 531f, bmw2, 31f, "b_hats", "Festive Hats", world.BuddyHatsOn, () =>
            {
                world.BuddyHatsOn = !world.BuddyHatsOn;
                SaveSetting("buddyHats", world.BuddyHatsOn);
            });

            AddText(pad, 578f, innerW, 24f,
                    !world.BuddiesOn ? "Companions are currently turned off" : (world.BuddiesAuto ? world.BuddyAutoSummary : $"Manual Mode ({world.BuddyCount} active): Drag companions & Toy Ball on desktop!"),
                    GdiColor(170, 176, 200), fontSmall);
        }
        else if (activeTab == 5) // Focus (Atmosphere, Intensity, Dimmer & Timer)
        {
            // Panel 1: Weather Intensity
            DrawPanel(b, pad, 88f, innerW, 118f, 13f);
            AddText(pad + 12f, 97f, innerW - 24f, 16f, "WEATHER INTENSITY", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            int amtIdx = Cfg.TargetFlakes < 340 ? 0 : (Cfg.TargetFlakes >= 660 ? 2 : 1);
            DrawSegmented(b, pad + 10f, 119f, innerW - 20f, 34f, "amt", new[] { "Light", "Medium", "Heavy" }, amtIdx, idx =>
            {
                Cfg.TargetFlakes = idx == 0 ? 220 : (idx == 2 ? 850 : 460);
                SaveSettingRaw("amount", Cfg.TargetFlakes.ToString());
            });
            DrawSlider(b, pad + 10f, 161f, innerW - 20f, 34f, "sl_amt", "Particle Density", $"{Cfg.TargetFlakes}",
                       (Cfg.TargetFlakes - 120f) / 1080f, t01 =>
            {
                int v = (int)MathF.Round(120f + t01 * 1080f);
                Cfg.TargetFlakes = Math.Clamp(v, 120, 1200);
                settings["amount"] = Cfg.TargetFlakes.ToString();
            });

            // Panel 2: Screen Dimmer
            DrawPanel(b, pad, 216f, innerW, 106f, 13f);
            DrawToggleRow(b, pad + 10f, 226f, innerW - 20f, 36f, "dim_on", "Screen Dimmer", world.DimmerOn, null, () =>
            {
                world.DimmerOn = !world.DimmerOn;
                SaveSetting("dimmer", world.DimmerOn);
            });
            int dimIdx = world.DimmerStrength <= 0.25f ? 0 : (world.DimmerStrength >= 0.45f ? 2 : 1);
            DrawSegmented(b, pad + 10f, 272f, innerW - 20f, 36f, "diml", new[] { "Soft 20%", "Medium 35%", "Deep 55%" }, dimIdx, idx =>
            {
                world.DimmerStrength = idx == 0 ? 0.20f : (idx == 2 ? 0.55f : 0.35f);
                if (!world.DimmerOn) { world.DimmerOn = true; SaveSetting("dimmer", true); }
                SaveSettingRaw("dimLevel", idx.ToString());
            });

            // Panel 3: Atmosphere, Audio & Display
            DrawPanel(b, pad, 332f, innerW, 164f, 13f);
            AddText(pad + 12f, 342f, innerW - 24f, 16f, "AUDIO & DISPLAY", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float pmw2 = (innerW - 28f) / 2f;
            DrawMiniToggle(b, pad + 10f, 364f, pmw2, 36f, "lw_on", "Live Weather", liveWeatherOn, () =>
            {
                liveWeatherOn = !liveWeatherOn;
                SaveSetting("liveWeather", liveWeatherOn);
                if (liveWeatherOn) TriggerLiveWeatherFetch();
                else lock (lwLock) liveWeatherLabel = "Live Weather: Off";
            });
            DrawMiniToggle(b, pad + 18f + pmw2, 364f, pmw2, 36f, "snd_on", "Weather Sound", soundOn, () =>
            {
                soundOn = !soundOn;
                SaveSetting("cozySound", soundOn);
                CozySound.Sync(soundOn && !paused && !fsPaused && !EffectivePowerSaving, world.ActiveSoundMask, world.WallpaperScene, world.IntensityTier, world.CurrentWind);
            });
            DrawMiniToggle(b, pad + 10f, 406f, pmw2, 36f, "wp_on", "4K Wallpapers", sceneWallpaperOn, () =>
            {
                sceneWallpaperOn = !sceneWallpaperOn;
                SaveSetting("sceneWallpaper", sceneWallpaperOn);
                SyncSceneWallpaper(force: true);
            });
            DrawMiniToggle(b, pad + 18f + pmw2, 406f, pmw2, 36f, "mm_on", "Multi-Monitor", multiMonitorOn, () =>
            {
                multiMonitorOn = !multiMonitorOn;
                SaveSetting("multiMon", multiMonitorOn);
                ApplyOverlayBounds(resizeWorld: true);
            });
            DrawMiniToggle(b, pad + 10f, 448f, pmw2, 36f, "fs_on", "FS Auto-Pause", autoPauseFsOn, () =>
            {
                autoPauseFsOn = !autoPauseFsOn;
                SaveSetting("autoPauseFs", autoPauseFsOn);
                if (!autoPauseFsOn) { fsClipActive = false; if (fsPaused) { fsPaused = false; ShowWindow(overlay, paused ? SW_HIDE : SW_SHOWNOACTIVATE); } }
            });
            DrawMiniToggle(b, pad + 18f + pmw2, 448f, pmw2, 36f, "hz_tog", "144 Hz Smooth", highRefresh144, () =>
            {
                highRefresh144 = !highRefresh144;
                SaveSetting("hz144", highRefresh144);
                UpdateTimerResolution();
            });

            // Bottom Quick Focus Bar
            float mw2 = (innerW - 10f) / 2f;
            int mins = Math.Max(0, (int)MathF.Ceiling(focusRemainingSec)) / 60;
            int secs = Math.Max(0, (int)MathF.Ceiling(focusRemainingSec)) % 60;
            string timerTxt = focusTimerRunning ? $"Stop Timer ({mins:D2}:{secs:D2})" : "Focus 25:00 Timer";
            DrawCard(b, pad, 508f, mw2, 38f, 10, focusTimerRunning, "f_tmr");
            AddText(pad, 508f, mw2, 38f, timerTxt, focusTimerRunning ? GdiColor(255, 255, 255) : GdiColor(230, 234, 246), fontSemi);
            popHits.Add((pad, 508f, mw2, 38f, "f_tmr", () =>
            {
                if (focusTimerRunning) focusTimerRunning = false;
                else { focusRemainingSec = 25 * 60f; focusTimerRunning = true; }
            }));

            DrawMiniToggle(b, pad + mw2 + 10f, 508f, mw2, 38f, "hk_on", "Hotkey Ctrl+Shift+W", hotkeyOn, () =>
            {
                hotkeyOn = !hotkeyOn;
                SaveSetting("hotkeyOn", hotkeyOn);
                SyncHotkey();
            });

            DrawToggleRow(b, pad, 556f, innerW, 40f, "pause", "Pause All Desktop Effects", paused, null, ToggleUserPause);
        }
        else // Power & System
        {
            // Panel 1: Hero Battery Status Card with Custom Vector Battery Gauge
            DrawPanel(b, pad, 88f, innerW, 88f, 13f);
            float bx0 = pad + 18f, by0 = 119f, bwBat = 44f, bhBat = 25f;
            float bcx = (bx0 + bwBat * 0.5f) * scale, bcy = (by0 + bhBat * 0.5f) * scale;
            Render.RoundRect(b, popW, popH, bcx, bcy, bwBat * 0.5f * scale, bhBat * 0.5f * scale, 5f * scale, 0, bcx, bcy, 0.56f, 0.62f, 0.76f, 0.85f);
            Render.RoundRect(b, popW, popH, bcx, bcy, (bwBat * 0.5f - 1.5f) * scale, (bhBat * 0.5f - 1.5f) * scale, 3.6f * scale, 0, bcx, bcy, 0.08f, 0.09f, 0.14f, 0.96f);
            Render.RoundRect(b, popW, popH, (bx0 + bwBat + 2.5f) * scale, bcy, 2.0f * scale, 5.5f * scale, 1.5f * scale, 0, 0, 0, 0.56f, 0.62f, 0.76f, 0.85f);

            float fillFrac = hasSystemBattery ? Math.Clamp(batteryPercent / 100f, 0.06f, 1f) : 1f;
            float maxInnerW = (bwBat - 6f) * fillFrac;
            (float br, float bg, float bbl) = !hasSystemBattery || !onBattery
                ? (0.24f, 0.86f, 0.56f)
                : (batteryPercent <= 15 ? (0.96f, 0.32f, 0.36f) : (batteryPercent <= powerSaverThreshold ? (0.98f, 0.72f, 0.22f) : (0.28f, 0.84f, 0.62f)));
            if (maxInnerW > 1f)
            {
                float fcx = (bx0 + 3f + maxInnerW * 0.5f) * scale;
                Render.RoundRect(b, popW, popH, fcx, bcy, maxInnerW * 0.5f * scale, (bhBat * 0.5f - 3f) * scale, 2.5f * scale, 0, fcx, bcy, br, bg, bbl, 0.95f);
            }
            if (!hasSystemBattery || !onBattery)
            {
                float lx = bcx, ly = bcy;
                Render.Line(b, popW, popH, lx + 2f * scale, ly - 5f * scale, lx - 2.5f * scale, ly + 0.5f * scale, 1.5f * scale, 1f, 1f, 1f, 0.96f);
                Render.Line(b, popW, popH, lx - 2.5f * scale, ly + 0.5f * scale, lx + 2.5f * scale, ly + 0.5f * scale, 1.4f * scale, 1f, 1f, 1f, 0.96f);
                Render.Line(b, popW, popH, lx + 2.5f * scale, ly + 0.5f * scale, lx - 1.5f * scale, ly + 5.2f * scale, 1.5f * scale, 1f, 1f, 1f, 0.96f);
            }

            string heroTitle = hasSystemBattery
                ? $"Battery {batteryPercent}%  •  {(onBattery ? "On Battery" : "Plugged In")}"
                : "AC Power  •  Desktop Mode";
            string heroSub = EffectivePowerSaving
                ? "Power Saver active (24 FPS • 28% particles • Glow & audio off)"
                : "Normal mode (Full particle density & smooth effects)";
            AddText(pad + 76f, 102f, innerW - 172f, 24f, heroTitle, GdiColor(248, 250, 255), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 76f, 129f, innerW - 92f, 22f, heroSub,
                    EffectivePowerSaving ? GdiColor(148, 236, 186) : GdiColor(174, 182, 208), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            float pillX = pad + innerW - 88f, pillY = 102f, pillW = 74f, pillH = 23f;
            float pcx = (pillX + pillW * 0.5f) * scale, pcy = (pillY + pillH * 0.5f) * scale;
            Render.RoundRect(b, popW, popH, pcx, pcy, pillW * 0.5f * scale, pillH * 0.5f * scale, 11.5f * scale, 0, pcx, pcy,
                             EffectivePowerSaving ? 0.16f : 0.18f, EffectivePowerSaving ? 0.54f : 0.20f, EffectivePowerSaving ? 0.36f : 0.28f, 0.92f);
            AddText(pillX, pillY, pillW, pillH, EffectivePowerSaving ? "SAVING" : "NORMAL",
                    EffectivePowerSaving ? GdiColor(180, 255, 212) : GdiColor(198, 204, 224), fontSmall);

            // Panel 2: Power Saving Rules & Threshold Slider
            DrawPanel(b, pad, 186f, innerW, 208f, 13f);
            AddText(pad + 12f, 196f, innerW - 24f, 16f, "POWER SAVING CONTROLS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawToggleRow(b, pad + 10f, 218f, innerW - 20f, 38f, "ps_man", "Power Saver Mode (Manual)", powerSaverManual, null, () =>
            {
                powerSaverManual = !powerSaverManual;
                SaveSetting("powerSaver", powerSaverManual);
                CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);
            });
            DrawToggleRow(b, pad + 10f, 263f, innerW - 20f, 38f, "ps_auto", $"Auto-Enable on Battery (<= {powerSaverThreshold}%)", autoPowerSaverOn, null, () =>
            {
                autoPowerSaverOn = !autoPowerSaverOn;
                SaveSetting("autoPowerSaver", autoPowerSaverOn);
                CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);
            });
            DrawSlider(b, pad + 10f, 309f, innerW - 20f, 34f, "sl_bat", "Battery Trigger", $"{powerSaverThreshold}%",
                       (powerSaverThreshold - 10f) / 70f, t01 =>
            {
                powerSaverThreshold = Math.Clamp((int)MathF.Round(10f + t01 * 70f), 10, 80);
                settings["powerSaverPct"] = powerSaverThreshold.ToString();
                CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);
            });

            string[] chips = { "24 FPS Cap", "28% Particles", "Glow & Audio Off", "Slow Window Poll" };
            float chipGap = 8f, chipW = (innerW - 20f - chipGap * 3f) / 4f;
            for (int ci = 0; ci < chips.Length; ci++)
            {
                float chX = pad + 10f + ci * (chipW + chipGap), chY = 352f, chH = 28f;
                float ccx = (chX + chipW * 0.5f) * scale, ccy = (chY + chH * 0.5f) * scale;
                Render.RoundRect(b, popW, popH, ccx, ccy, chipW * 0.5f * scale, chH * 0.5f * scale, 8f * scale, 0, ccx, ccy,
                                 EffectivePowerSaving ? 0.14f : 0.10f, EffectivePowerSaving ? 0.24f : 0.11f, EffectivePowerSaving ? 0.20f : 0.16f, 0.85f);
                AddText(chX, chY, chipW, chH, chips[ci],
                        EffectivePowerSaving ? GdiColor(164, 244, 198) : GdiColor(156, 164, 188), fontSmall);
            }

            // Panel 3: App & Presets
            DrawPanel(b, pad, 404f, innerW, 160f, 13f);
            AddText(pad + 12f, 414f, innerW - 24f, 16f, "SETTINGS & APP", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            float pmw2 = (innerW - 28f) / 2f;
            bool recentlySaved = clock.Elapsed.TotalSeconds < statusNoticeUntil;
            DrawCard(b, pad + 10f, 437f, pmw2, 38f, 10, recentlySaved, "f_save");
            AddText(pad + 10f, 437f, pmw2, 38f, "Save Permanent", recentlySaved ? GdiColor(255, 255, 255) : GdiColor(156, 232, 186), fontSemi);
            popHits.Add((pad + 10f, 437f, pmw2, 38f, "f_save", () => SaveAllCurrentSettings()));

            DrawCard(b, pad + 18f + pmw2, 437f, pmw2, 38f, 10, false, "f_def");
            AddText(pad + 18f + pmw2, 437f, pmw2, 38f, "Best Default", GdiColor(170, 206, 255), fontSemi);
            popHits.Add((pad + 18f + pmw2, 437f, pmw2, 38f, "f_def", () => ApplyBestDefaults()));

            float pbw3 = (innerW - 32f) / 3f;
            DrawCard(b, pad + 10f, 483f, pbw3, 36f, 10, false, "f_clr");
            AddText(pad + 10f, 483f, pbw3, 36f, "Clear Snow", GdiColor(235, 237, 245), fontSmall);
            popHits.Add((pad + 10f, 483f, pbw3, 36f, "f_clr", () => { EndDrag(); world.ClearAll(); }));

            DrawCard(b, pad + 16f + pbw3, 483f, pbw3, 36f, 10, false, "f_hlp");
            AddText(pad + 16f + pbw3, 483f, pbw3, 36f, "How to Play", GdiColor(235, 237, 245), fontSmall);
            popHits.Add((pad + 16f + pbw3, 483f, pbw3, 36f, "f_hlp", () => { HidePopup(); ShowGuide(); }));

            DrawCard(b, pad + 22f + pbw3 * 2f, 483f, pbw3, 36f, 10, false, "f_quit");
            AddText(pad + 22f + pbw3 * 2f, 483f, pbw3, 36f, "Quit App", GdiColor(255, 134, 146), fontSemi);
            popHits.Add((pad + 22f + pbw3 * 2f, 483f, pbw3, 36f, "f_quit", () => { HidePopup(); Quit(); }));

            AddText(pad + 10f, 529f, innerW - 20f, 22f,
                    "Auto saver wakes smoothly on charger  •  Default trigger: 30%",
                    GdiColor(154, 162, 188), fontSmall, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

            string lwCopy;
            lock (lwLock) lwCopy = liveWeatherLabel;
            string footTxt = clock.Elapsed.TotalSeconds < statusNoticeUntil && !string.IsNullOrEmpty(statusNotice)
                ? statusNotice
                : (liveWeatherOn ? lwCopy : "Tray menu saves settings to AppData automatically");
            AddText(pad, 578f, innerW, 24f, footTxt,
                    clock.Elapsed.TotalSeconds < statusNoticeUntil ? GdiColor(156, 236, 188) : GdiColor(168, 174, 198),
                    fontSmall, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        }

        GdiFlush();
        SetBkMode(popMemDC, 1);
        foreach (var t in popTexts)
        {
            var rc = t.rc;
            SelectObject(popMemDC, t.font);
            SetTextColor(popMemDC, t.color);
            DrawTextW(popMemDC, t.text, t.text.Length, ref rc, t.fmt);
        }

        BitBlt(hdc, 0, 0, popW, popH, popMemDC, 0, 0, SRCCOPY);
        EndPaint(popup, ref ps);
    }

    static void Quit()
    {
        CozySound.Stop();
        try { UnregisterHotKey(tray, HOTKEY_ID); } catch { }
        if (hiResTimerActive) { timeEndPeriod(1); hiResTimerActive = false; }
        if (frameTimer != IntPtr.Zero) { CloseHandle(frameTimer); frameTimer = IntPtr.Zero; }
        if (wallpaperChangedByApp && !string.IsNullOrEmpty(origWallpaper) && File.Exists(origWallpaper))
            try { SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, origWallpaper, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE); } catch { }
        var nid = TrayData();
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        DestroyWindow(popup);
        DestroyWindow(overlay);
        DestroyWindow(tray);
        if (gdipToken != IntPtr.Zero) { try { GdiplusShutdown(gdipToken); } catch { } gdipToken = IntPtr.Zero; }
        PostQuitMessage(0);
    }
}
