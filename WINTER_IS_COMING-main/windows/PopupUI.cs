using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace WinterIsComing;

static unsafe partial class Program
{
    static void CreatePopupResources()
    {
        if (gdipToken == IntPtr.Zero)
        {
            var gsi = new GdiplusStartupInput { GdiplusVersion = 1 };
            try { GdiplusStartup(out gdipToken, ref gsi, IntPtr.Zero); } catch { }
        }
        lock (popWpBgLock) popWpCache.Clear();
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

        if (fontNorm != IntPtr.Zero) DeleteObject(fontNorm);
        if (fontSemi != IntPtr.Zero) DeleteObject(fontSemi);
        if (fontSmall != IntPtr.Zero) DeleteObject(fontSmall);
        if (fontHead != IntPtr.Zero) DeleteObject(fontHead);
        fontNorm = CreateFontW(-(int)(13.0f * popScale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontSemi = CreateFontW(-(int)(13.4f * popScale), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontSmall = CreateFontW(-(int)(11.8f * popScale), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        fontHead = CreateFontW(-(int)(10.8f * popScale), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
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

    static void HidePopup() { activeSlider = null; dragSliderSnapId = null; ShowWindow(popup, SW_HIDE); }

    static void OnPopupMouseMove(int px, int py)
    {
        float lx = px / popScale, ly = py / popScale;
        if (activeSlider != null)
        {
            for (int i = 0; i < popSliders.Count; i++)
            {
                var sl = popSliders[i];
                if (sl.id == activeSlider)
                {
                    float t01 = Math.Clamp((lx - sl.x) / MathF.Max(1f, sl.w), 0f, 1f);
                    sl.onSlide(t01);
                    sl.curT = t01;
                    popSliders[i] = sl;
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
        float lx = px / popScale, ly = py / popScale;
        for (int i = popSliders.Count - 1; i >= 0; i--)
        {
            var sl = popSliders[i];
            if (lx >= sl.x - 4f && lx <= sl.x + sl.w + 4f && ly >= sl.y && ly <= sl.y + sl.h)
            {
                activeSlider = sl.id;
                dragSliderSnapId = null;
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
                dragSliderSnapId = null;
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
            Left = (int)MathF.Round(x * popScale), Top = (int)MathF.Round(y * popScale),
            Right = (int)MathF.Round((x + w) * popScale), Bottom = (int)MathF.Round((y + h) * popScale)
        };
        popTexts.Add((rc, text, gdiCol, font, fmt | 0x800u)); // always DT_NOPREFIX so '&' prints cleanly
    }

    static void DrawPanel(uint* b, float x, float y, float w, float h, float rad = 13f)
    {
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = rad * popScale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.085f);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * popScale, hh - 1.0f * popScale, MathF.Max(1f, rr - 1.0f * popScale),
                         0, cx, cy, 0.055f, 0.065f, 0.105f, 0.80f);
    }

    static void DrawMiniToyIcon(uint* b, string iconKey, float cx, float cy, bool on, float acR, float acG, float acB)
    {
        float x = cx * popScale, y = cy * popScale, sc = popScale;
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
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = 12f * popScale;
        float rimA = on ? (hov ? 0.62f : 0.44f) : (hov ? 0.22f : 0.08f);
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? acR : 1f, on ? acG : 1f, on ? acB : 1f, rimA);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * popScale, hh - 1.1f * popScale, MathF.Max(1f, rr - 1.1f * popScale), 0, cx, cy,
                         on ? 0.08f + acR * 0.09f : (hov ? 0.13f : 0.085f),
                         on ? 0.09f + acG * 0.09f : (hov ? 0.14f : 0.095f),
                         on ? 0.14f + acB * 0.11f : (hov ? 0.21f : 0.145f), 0.86f);
        popHits.Add((x, y, w, h, id, onClick));

        float badgeR = compact ? 14.5f : 17.5f;
        float icx = x + (compact ? 24f : 27f), icy = y + h * 0.5f;
        Render.Circle(b, popW, popH, icx * popScale, icy * popScale, badgeR * popScale,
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

        float sx = (x + w - 23f) * popScale, sy = (y + h * 0.5f) * popScale;
        float sw = 14.5f * popScale, sh = 8.0f * popScale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, acR * 0.85f + 0.10f, acG * 0.85f + 0.08f, acB * 0.85f + 0.12f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.34f);
        float kx = on ? sx + 5.9f * popScale : sx - 5.9f * popScale;
        Render.Circle(b, popW, popH, kx, sy, 5.8f * popScale, 0.99f, 0.99f, 1.0f);
    }

    static void DrawActionTile(uint* b, float x, float y, float w, float h, string id, string title, string subtitle,
                               float acR, float acG, float acB, string iconKey, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = 11f * popScale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, acR, acG, acB, hov ? 0.42f : 0.22f);
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * popScale, hh - 1.1f * popScale, MathF.Max(1f, rr - 1.1f * popScale), 0, cx, cy,
                         hov ? 0.12f + acR * 0.08f : 0.09f + acR * 0.04f,
                         hov ? 0.13f + acG * 0.08f : 0.10f + acG * 0.04f,
                         hov ? 0.18f + acB * 0.09f : 0.14f + acB * 0.06f, 0.88f);
        popHits.Add((x, y, w, h, id, onClick));

        float icx = x + 24f, icy = y + h * 0.5f;
        Render.Circle(b, popW, popH, icx * popScale, icy * popScale, 15.5f * popScale, acR, acG, acB, hov ? 0.30f : 0.20f);
        DrawMiniToyIcon(b, iconKey, icx, icy, true, acR, acG, acB);
        AddText(x + 46f, y + 6f, w - 54f, 19f, title, GdiColor(250, 252, 255), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        AddText(x + 46f, y + 25f, w - 54f, 17f, subtitle, GdiColor(186, 200, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
    }

    static void DrawCard(uint* b, float x, float y, float w, float h, float rad, bool active, string id, float hoverGlow = 0f)
    {
        bool hov = hoverId == id;
        float glowAmt = MathF.Max(hov ? 1f : 0f, hoverGlow);
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = rad * popScale;
        if (active)
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                             0.56f + 0.10f * glowAmt, 0.50f + 0.10f * glowAmt, 0.98f, 0.72f);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.1f * popScale, hh - 1.1f * popScale, MathF.Max(1, rr - 1.1f * popScale),
                             0, cx, cy, 0.25f + 0.06f * glowAmt, 0.22f + 0.05f * glowAmt, 0.58f, 0.88f);
        }
        else if (glowAmt > 0.02f)
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.16f * glowAmt);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * popScale, hh - 1.0f * popScale, MathF.Max(1, rr - 1.0f * popScale),
                             0, cx, cy, 0.14f + 0.04f * glowAmt, 0.16f + 0.04f * glowAmt, 0.24f + 0.05f * glowAmt, 0.80f);
        }
        else
        {
            Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy, 1f, 1f, 1f, 0.06f);
            Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * popScale, hh - 1.0f * popScale, MathF.Max(1, rr - 1.0f * popScale),
                             0, cx, cy, 0.09f, 0.10f, 0.15f, 0.76f);
        }
    }

    static void DrawToggleRow(uint* b, float x, float y, float w, float h, string id, string label, bool on, Action drawIcon, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = 10f * popScale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? 0.52f : 1f, on ? 0.46f : 1f, on ? 0.96f : 1f, hov ? 0.18f : (on ? 0.22f : 0.07f));
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * popScale, hh - 1.0f * popScale, MathF.Max(1f, rr - 1.0f * popScale),
                         0, cx, cy, on ? 0.13f : (hov ? 0.13f : 0.09f), on ? 0.14f : (hov ? 0.14f : 0.10f), on ? 0.23f : (hov ? 0.21f : 0.15f), 0.78f);
        popHits.Add((x, y, w, h, id, onClick));
        drawIcon?.Invoke();
        AddText(x + (drawIcon != null ? 38f : 13f), y, w - 76f, h, label, on ? GdiColor(248, 250, 255) : GdiColor(214, 218, 232), fontSemi, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

        float sx = (x + w - 26f) * popScale, sy = (y + h * 0.5f) * popScale;
        float sw = 16.5f * popScale, sh = 9.0f * popScale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.44f, 0.38f, 0.94f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.33f);
        float kx = on ? sx + 6.8f * popScale : sx - 6.8f * popScale;
        Render.Circle(b, popW, popH, kx, sy, 6.6f * popScale, 0.98f, 0.98f, 1.0f);
    }

    static void DrawMiniToggle(uint* b, float x, float y, float w, float h, string id, string label, bool on, Action onClick)
    {
        bool hov = hoverId == id;
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        float hw = w * 0.5f * popScale, hh = h * 0.5f * popScale, rr = 9f * popScale;
        Render.RoundRect(b, popW, popH, cx, cy, hw, hh, rr, 0, cx, cy,
                         on ? 0.54f : 1f, on ? 0.48f : 1f, on ? 0.96f : 1f, hov ? 0.18f : (on ? 0.24f : 0.07f));
        Render.RoundRect(b, popW, popH, cx, cy, hw - 1.0f * popScale, hh - 1.0f * popScale, MathF.Max(1f, rr - 1.0f * popScale),
                         0, cx, cy, on ? 0.14f : (hov ? 0.14f : 0.09f), on ? 0.15f : (hov ? 0.15f : 0.10f), on ? 0.24f : (hov ? 0.21f : 0.15f), 0.78f);
        popHits.Add((x, y, w, h, id, onClick));
        AddText(x + 11f, y, w - 46f, h, label, on ? GdiColor(248, 250, 255) : GdiColor(196, 200, 218), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        float sx = (x + w - 20f) * popScale, sy = (y + h * 0.5f) * popScale;
        float sw = 12f * popScale, sh = 6.6f * popScale;
        if (on) Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.44f, 0.38f, 0.94f);
        else Render.RoundRect(b, popW, popH, sx, sy, sw, sh, sh, 0, sx, sy, 0.24f, 0.26f, 0.33f);
        float kx = on ? sx + 4.8f * popScale : sx - 4.8f * popScale;
        Render.Circle(b, popW, popH, kx, sy, 4.7f * popScale, 0.98f, 0.98f, 1.0f);
    }

    static void DrawSegmented(uint* b, float x, float y, float w, float h, string prefix, string[] labels, int activeIdx, Action<int> onPick)
    {
        float cx = (x + w * 0.5f) * popScale, cy = (y + h * 0.5f) * popScale;
        Render.RoundRect(b, popW, popH, cx, cy, w * 0.5f * popScale, h * 0.5f * popScale, 10 * popScale, 0, cx, cy, 0.10f, 0.11f, 0.16f, 0.74f);
        float segW = (w - 4f) / labels.Length;
        for (int i = 0; i < labels.Length; i++)
        {
            float sx = x + 2f + i * segW, sy = y + 2f, sh = h - 4f;
            string id = $"{prefix}_{i}";
            bool act = i == activeIdx, hov = hoverId == id;
            if (act || hov)
            {
                float scx = (sx + segW * 0.5f) * popScale, scy = (sy + sh * 0.5f) * popScale;
                float r = act ? 0.46f : 0.22f, g = act ? 0.38f : 0.23f, bl = act ? 0.96f : 0.32f;
                Render.RoundRect(b, popW, popH, scx, scy, segW * 0.5f * popScale, sh * 0.5f * popScale, 8 * popScale, 0, scx, scy, r, g, bl, act ? 0.92f : 0.78f);
            }
            int cap = i;
            popHits.Add((sx, sy, segW, sh, id, () => onPick(cap)));
            AddText(sx, sy, segW, sh, labels[i], act ? GdiColor(255, 255, 255) : GdiColor(186, 190, 210), fontSmall);
        }
    }

    static (float t01, string valLabel) GetLiveSliderInfo(string id) => id switch
    {
        "sl_sm_size" => ((world.SnowmanScale - 0.15f) / 1.65f, $"{world.SnowmanScale:0.00}x ({((40f * world.SnowmanScale <= SnowWorld.ForegroundSnowmanMaxR) ? "Front" : "Behind")})"),
        "sl_mrad"    => ((world.MouseRadius - 20f) / 120f, $"{(int)MathF.Round(world.MouseRadius)}px"),
        "sl_layer"   => ((world.CustomLayerScale - 0.30f) / 4.70f, $"{world.CustomLayerScale:0.00}x"),
        "sl_amt"     => ((Cfg.TargetFlakes - 120f) / 1080f, $"{Cfg.TargetFlakes}"),
        "sl_bat"     => ((powerSaverThreshold - 10f) / 70f, $"{powerSaverThreshold}%"),
        _            => (0f, ""),
    };

    static void DrawSlider(uint* b, float x, float y, float w, float h, string id, string label, string valueLabel, float t01, Action<float> onSlide)
    {
        t01 = Math.Clamp(t01, 0f, 1f);
        if (activeSlider == id && (dragSliderSnapId != id || dragSliderTab != activeTab))
        {
            // Snapshot clean panel background behind this slider before painting it so slider drags run in <0.2ms
            int py0 = Math.Clamp((int)MathF.Floor((y - 2f) * popScale), 0, popH - 1);
            int py1 = Math.Clamp((int)MathF.Ceiling((y + h + 2f) * popScale), py0 + 1, popH);
            int stripH = py1 - py0;
            int need = popW * stripH;
            if (popDragStripBits == null || popDragStripBits.Length < need) popDragStripBits = new uint[need];
            fixed (uint* dstStrip = popDragStripBits)
                Buffer.MemoryCopy(b + (long)py0 * popW, dstStrip, (long)need * 4, (long)need * 4);
            dragSliderSnapId = id;
            dragSliderTab = activeTab;
            dragStripY0 = py0;
            dragStripH = stripH;
            dragBoxX = x; dragBoxY = y; dragBoxW = w; dragBoxH = h;
            dragBoxLabel = label;
            dragBoxSlide = onSlide;
        }
        float visT = t01;
        if (activeSlider != id && sliderVisPos.TryGetValue(id, out float prevT))
        {
            float alpha = MathF.Min(1f, 1f - MathF.Exp(-22f * MathF.Max(0.004f, popAnimDt)));
            visT = prevT + (t01 - prevT) * alpha;
            if (MathF.Abs(visT - t01) < 0.001f) visT = t01;
        }
        sliderVisPos[id] = visT;

        bool hot = activeSlider == id || hoverId == id;
        float bgX = (x + w * 0.5f) * popScale, bgY = (y + h * 0.5f) * popScale;
        Render.RoundRect(b, popW, popH, bgX, bgY, w * 0.5f * popScale, h * 0.5f * popScale, 9 * popScale, 0, bgX, bgY, 1f, 1f, 1f, hot ? 0.14f : 0.07f);
        Render.RoundRect(b, popW, popH, bgX, bgY, (w * 0.5f - 1f) * popScale, (h * 0.5f - 1f) * popScale, 8 * popScale, 0, bgX, bgY, 0.09f, 0.10f, 0.15f, 0.78f);
        AddText(x + 12f, y, 122f, h, label, GdiColor(214, 218, 234), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

        float valBoxW = Math.Clamp(valueLabel.Length * 7.2f + 12f, 48f, 122f);
        float valBoxX = x + w - 10f - valBoxW;
        float trX = x + 140f, trW = MathF.Max(48f, valBoxX - trX - 14f), trCy = y + h * 0.5f;
        float trPxX = trX * popScale, trPxW = trW * popScale, trPxY = trCy * popScale;
        Render.RoundRect(b, popW, popH, trPxX + trPxW * 0.5f, trPxY, trPxW * 0.5f, 2.2f * popScale, 2.2f * popScale, 0, trPxX, trPxY, 0.24f, 0.26f, 0.36f, 0.90f);

        float fillW = trPxW * visT;
        if (fillW > 1f)
            Render.RoundRect(b, popW, popH, trPxX + fillW * 0.5f, trPxY, fillW * 0.5f, 2.4f * popScale, 2.4f * popScale, 0, trPxX, trPxY, 0.46f, 0.40f, 0.95f, 0.96f);

        float kx = trPxX + fillW;
        if (hot) Render.Circle(b, popW, popH, kx, trPxY, 8.0f * popScale, 0.48f, 0.44f, 0.96f, 0.35f);
        Render.Circle(b, popW, popH, kx, trPxY, (hot ? 5.8f : 5.0f) * popScale, 0.98f, 0.98f, 1.0f);
        AddText(valBoxX, y, valBoxW, h, valueLabel, hot ? GdiColor(255, 255, 255) : GdiColor(186, 208, 255), fontSmall, 2u | DT_VCENTER | DT_SINGLELINE);
        popSliders.Add((id, trX, y, trW, h, t01, onSlide));
    }

    static void DrawSceneIcon(uint* b, SceneKind kind, float cx, float cy, bool active)
    {
        float x = cx * popScale, y = cy * popScale, lw = 1.5f * popScale;
        float r = active ? 0.98f : 0.90f, g = active ? 0.98f : 0.91f, bl = active ? 1.0f : 0.95f;
        switch (kind)
        {
            case SceneKind.Off:
                for (int k = 0; k < 8; k++)
                {
                    float a1 = k * MathF.PI / 4 + 0.12f, a2 = (k + 1) * MathF.PI / 4 - 0.12f;
                    Render.Line(b, popW, popH, x + MathF.Cos(a1) * 7.5f * popScale, y + MathF.Sin(a1) * 7.5f * popScale,
                                x + MathF.Cos(a2) * 7.5f * popScale, y + MathF.Sin(a2) * 7.5f * popScale, lw, r, g, bl);
                }
                break;
            case SceneKind.Snow:
                for (int k = 0; k < 3; k++)
                {
                    float a = k * MathF.PI / 3;
                    float dx = MathF.Cos(a) * 8f * popScale, dy = MathF.Sin(a) * 8f * popScale;
                    Render.Line(b, popW, popH, x - dx, y - dy, x + dx, y + dy, lw, r, g, bl);
                }
                break;
            case SceneKind.Auto:
                Render.Circle(b, popW, popH, x + 3f * popScale, y - 3f * popScale, 4.2f * popScale, r, g, bl);
                Render.Circle(b, popW, popH, x + 3f * popScale, y - 3f * popScale, 2.7f * popScale, 0.15f, 0.15f, 0.21f);
                Render.RoundRect(b, popW, popH, x - 1.5f * popScale, y + 2.5f * popScale, 6.5f * popScale, 3.5f * popScale, 3.2f * popScale, 0, x, y, r, g, bl);
                break;
            case SceneKind.Rain:
                Render.RoundRect(b, popW, popH, x, y - 2.5f * popScale, 7.2f * popScale, 3.6f * popScale, 3.4f * popScale, 0, x, y, r, g, bl);
                for (int k = -1; k <= 1; k++)
                    Render.Line(b, popW, popH, x + k * 3.8f * popScale, y + 3.2f * popScale, x + (k * 3.8f - 1.2f) * popScale, y + 7.2f * popScale, lw, r, g, bl);
                break;
            case SceneKind.Storm:
                Render.RoundRect(b, popW, popH, x, y - 3f * popScale, 7.2f * popScale, 3.6f * popScale, 3.4f * popScale, 0, x, y, r, g, bl);
                Render.Line(b, popW, popH, x + 1f * popScale, y + 1.5f * popScale, x - 2f * popScale, y + 5f * popScale, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 2f * popScale, y + 5f * popScale, x + 1.5f * popScale, y + 5f * popScale, lw, r, g, bl);
                Render.Line(b, popW, popH, x + 1.5f * popScale, y + 5f * popScale, x - 1f * popScale, y + 8.5f * popScale, lw, r, g, bl);
                break;
            case SceneKind.Wind:
                Render.Line(b, popW, popH, x - 7f * popScale, y - 4f * popScale, x + 6f * popScale, y - 4f * popScale, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 5f * popScale, y, x + 8f * popScale, y, lw, r, g, bl);
                Render.Line(b, popW, popH, x - 7f * popScale, y + 4f * popScale, x + 4f * popScale, y + 4f * popScale, lw, r, g, bl);
                break;
            case SceneKind.Sun:
                Render.Circle(b, popW, popH, x, y, 3.8f * popScale, r, g, bl);
                for (int k = 0; k < 8; k++)
                {
                    float a = k * MathF.PI / 4;
                    Render.Line(b, popW, popH, x + MathF.Cos(a) * 5.8f * popScale, y + MathF.Sin(a) * 5.8f * popScale,
                                x + MathF.Cos(a) * 8.2f * popScale, y + MathF.Sin(a) * 8.2f * popScale, lw, r, g, bl);
                }
                break;
            case SceneKind.Stars:
                for (int k = 0; k < 5; k++)
                {
                    float a1 = k * 2 * MathF.PI / 5 - MathF.PI / 2;
                    float a2 = (k + 2) % 5 * 2 * MathF.PI / 5 - MathF.PI / 2;
                    Render.Line(b, popW, popH, x + MathF.Cos(a1) * 7.8f * popScale, y + MathF.Sin(a1) * 7.8f * popScale,
                                x + MathF.Cos(a2) * 7.8f * popScale, y + MathF.Sin(a2) * 7.8f * popScale, lw * 0.85f, r, g, bl);
                }
                break;
            case SceneKind.Leaves:
                Render.RoundRect(b, popW, popH, x, y, 6.8f * popScale, 3.4f * popScale, 3.2f * popScale, -0.55f, x, y, r, g, bl);
                Render.Line(b, popW, popH, x - 5f * popScale, y + 4f * popScale, x + 4f * popScale, y - 3f * popScale, 1.1f * popScale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Blossoms:
                for (int k = 0; k < 5; k++)
                {
                    float a = k * 2 * MathF.PI / 5 - MathF.PI / 2;
                    Render.Circle(b, popW, popH, x + MathF.Cos(a) * 4.5f * popScale, y + MathF.Sin(a) * 4.5f * popScale, 2.8f * popScale, r, g, bl);
                }
                Render.Circle(b, popW, popH, x, y, 2.0f * popScale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Bubbles:
                Render.Circle(b, popW, popH, x - 2.2f * popScale, y + 1.5f * popScale, 5.2f * popScale, r, g, bl);
                Render.Circle(b, popW, popH, x - 2.2f * popScale, y + 1.5f * popScale, 3.7f * popScale, 0.15f, 0.15f, 0.21f);
                Render.Circle(b, popW, popH, x + 4.8f * popScale, y - 4.2f * popScale, 2.8f * popScale, r, g, bl);
                Render.Circle(b, popW, popH, x + 4.8f * popScale, y - 4.2f * popScale, 1.6f * popScale, 0.15f, 0.15f, 0.21f);
                break;
            case SceneKind.Fireflies:
                Render.Line(b, popW, popH, x - 7f * popScale, y, x + 7f * popScale, y, lw, r, g, bl);
                Render.Line(b, popW, popH, x, y - 7f * popScale, x, y + 7f * popScale, lw, r, g, bl);
                Render.Circle(b, popW, popH, x, y, 2.5f * popScale, r, g, bl);
                break;
            case SceneKind.Fireworks:
                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.PI / 3;
                    Render.Line(b, popW, popH, x + MathF.Cos(a) * 2.5f * popScale, y + MathF.Sin(a) * 2.5f * popScale,
                                x + MathF.Cos(a) * 7.5f * popScale, y + MathF.Sin(a) * 7.5f * popScale, lw * 0.9f, r, g, bl);
                }
                Render.Circle(b, popW, popH, x, y, 2.0f * popScale, 1.0f, 0.85f, 0.32f);
                break;
            case SceneKind.Aurora:
                Render.Line(b, popW, popH, x - 7f * popScale, y + 4f * popScale, x - 2f * popScale, y - 4f * popScale, lw * 1.4f, 0.22f, 0.92f, 0.72f);
                Render.Line(b, popW, popH, x - 2f * popScale, y - 4f * popScale, x + 3f * popScale, y + 3f * popScale, lw * 1.4f, 0.36f, 0.76f, 1.0f);
                Render.Line(b, popW, popH, x + 3f * popScale, y + 3f * popScale, x + 7f * popScale, y - 3f * popScale, lw * 1.4f, 0.70f, 0.44f, 1.0f);
                break;
            case SceneKind.Confetti:
                Render.RoundRect(b, popW, popH, x - 4f * popScale, y - 3f * popScale, 2.6f * popScale, 1.3f * popScale, 0.6f * popScale, -0.4f, x, y, 1.0f, 0.35f, 0.45f);
                Render.RoundRect(b, popW, popH, x + 4f * popScale, y - 1f * popScale, 2.6f * popScale, 1.3f * popScale, 0.6f * popScale, 0.5f, x, y, 0.28f, 0.82f, 1.0f);
                Render.RoundRect(b, popW, popH, x - 1f * popScale, y + 4f * popScale, 2.6f * popScale, 1.3f * popScale, 0.6f * popScale, 0.2f, x, y, 1.0f, 0.84f, 0.22f);
                break;
        }
    }

    static readonly object popWpBgLock = new();
    static readonly HashSet<string> popWpPending = new();

    static uint[] GetPopupBackdropPixels(SceneKind sc)
    {
        SceneKind resolved = sc == SceneKind.Auto ? world.EffectiveScene : sc;
        string path = ResolveWallpaperPath(resolved);
        string wpKey = path != null ? $"{path}|{popW}x{popH}" : null;
        if (wpKey != null)
        {
            lock (popWpBgLock)
            {
                if (popWpCache.TryGetValue(wpKey, out var cachedWp)) return cachedWp;
                if (!string.IsNullOrEmpty(path) && File.Exists(path) && gdipToken != IntPtr.Zero && popWpPending.Add(wpKey))
                {
                    int wCap = popW, hCap = popH;
                    string pathCap = path, keyCap = wpKey;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        uint[] decoded = DecodePopupWallpaper(pathCap, wCap, hCap);
                        lock (popWpBgLock)
                        {
                            popWpPending.Remove(keyCap);
                            if (decoded != null)
                            {
                                if (popWpCache.Count > 24) popWpCache.Clear();
                                popWpCache[keyCap] = decoded;
                            }
                        }
                        if (decoded != null && popup != IntPtr.Zero && IsWindowVisible(popup))
                            InvalidateRect(popup, IntPtr.Zero, false);
                    });
                }
            }
        }
        string gradKey = $"grad_{resolved}|{popW}x{popH}";
        lock (popWpBgLock)
        {
            if (popWpCache.TryGetValue(gradKey, out var cachedGrad)) return cachedGrad;
        }
        uint[] grad = BuildPopupGradient(resolved, popW, popH);
        lock (popWpBgLock)
        {
            if (popWpCache.Count > 32) popWpCache.Clear();
            popWpCache[gradKey] = grad;
        }
        return grad;
    }

    static uint[] BuildPopupGradient(SceneKind resolved, int w, int h)
    {
        uint[] buf = new uint[w * h];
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
        for (int y = 0; y < h; y++)
        {
            float fy = y / MathF.Max(1f, h - 1f);
            uint ur = (uint)((topC.r * (1f - fy) + botC.r * fy) * 255f);
            uint ug = (uint)((topC.g * (1f - fy) + botC.g * fy) * 255f);
            uint ub = (uint)((topC.bl * (1f - fy) + botC.bl * fy) * 255f);
            uint col = 0xFF000000u | (ur << 16) | (ug << 8) | ub;
            new Span<uint>(buf, y * w, w).Fill(col);
        }
        return buf;
    }

    static uint[] DecodePopupWallpaper(string path, int popW, int popH)
    {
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
                            GdipSetInterpolationMode(gfx, 3); // Fast bilinear (dramatically faster first-time wallpaper decode)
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
        return loaded ? buf : null;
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
        // Skip heavy per-pixel effects while dragging a slider so slider motion stays 100% lag-free
        if (activeSlider != null) return;
        SceneKind vis = popVisTarget == SceneKind.Auto ? world.EffectiveScene : popVisTarget;
        if (vis == SceneKind.Off) return;

        if (vis == SceneKind.Aurora)
        {
            int xStep = Math.Max(14, (int)(16f * popScale));
            for (int x = 0; x < popW; x += xStep)
            {
                float lx = x / popScale;
                float wave1 = 92f + MathF.Sin(lx * 0.022f + t * 1.4f) * 28f + MathF.Cos(lx * 0.045f - t * 0.9f) * 14f;
                float amp = 0.5f + 0.5f * MathF.Sin(lx * 0.015f - t * 0.8f);
                float cr = 0.16f + 0.45f * amp, cg = 0.90f - 0.35f * amp, cb = 0.65f + 0.32f * amp;
                Render.Glow(b, popW, popH, x, wave1 * popScale, 28f * popScale, 0.16f, cr, cg, cb);
            }
        }
        else if (vis == SceneKind.Sun)
        {
            Render.Glow(b, popW, popH, popW * 0.88f, 18f * popScale, 145f * popScale, 0.24f, 1.0f, 0.84f, 0.36f);
            Render.Line(b, popW, popH, popW * 0.88f, 0, popW * 0.35f, popH * 0.45f, 34f * popScale, 1.0f, 0.90f, 0.55f, 0.07f);
        }
        else if (vis == SceneKind.Storm)
        {
            if (Rnd.F(0, 1) < 0.014f) popHoverFlash = 0.95f;
            popHoverFlash = MathF.Max(0f, popHoverFlash - dt * 3.8f);
            if (popHoverFlash > 0.02f)
                Render.Glow(b, popW, popH, popW * 0.55f, popH * 0.18f, 210f * popScale, 0.24f * popHoverFlash, 0.78f, 0.88f, 1.0f);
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
                    float len = (8f + p.Sz * 2.2f) * popScale, dx = (st ? 2.4f : 0.7f) * popScale;
                    Render.Line(b, popW, popH, p.X * popScale, p.Y * popScale, p.X * popScale - dx, p.Y * popScale - len, 1.15f * popScale, 0.78f, 0.90f, 1.0f, p.Alpha * 0.52f);
                    break;
                }
                case SceneKind.Wind:
                {
                    p.X += (210f + p.Sz * 30f) * dtEff;
                    p.Y += MathF.Sin(t * 2.2f + p.Phase) * 18f * dtEff;
                    if (p.X > PopLogicalW + 28) { p.X = -28; p.Y = Rnd.F(12, PopLogicalH - 12); }
                    Render.Line(b, popW, popH, p.X * popScale, p.Y * popScale, (p.X - 18f - p.Sz * 3f) * popScale, p.Y * popScale, 1.2f * popScale, 0.84f, 0.92f, 1.0f, p.Alpha * 0.36f);
                    break;
                }
                case SceneKind.Bubbles:
                {
                    p.X += MathF.Sin(t * 1.4f + p.Phase) * 12f * dtEff;
                    p.Y -= (26f + p.Sz * 4f) * dtEff;
                    if (p.Y < -14) { p.Y = PopLogicalH + 14; p.X = Rnd.F(12, PopLogicalW - 12); }
                    float rad = (p.Sz * 2.1f + 2.5f) * popScale;
                    Render.Circle(b, popW, popH, p.X * popScale, p.Y * popScale, rad, 0.58f, 0.88f, 1.0f, p.Alpha * 0.24f);
                    Render.Circle(b, popW, popH, (p.X - p.Sz * 0.65f) * popScale, (p.Y - p.Sz * 0.65f) * popScale, MathF.Max(1f, rad * 0.26f), 1f, 1f, 1f, p.Alpha * 0.52f);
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
                    Render.Glow(b, popW, popH, p.X * popScale, p.Y * popScale, (p.Sz * 2.4f + 2f) * popScale, p.Alpha * tw * 0.45f, cr, cg, cb);
                    Render.Circle(b, popW, popH, p.X * popScale, p.Y * popScale, MathF.Max(1f, p.Sz * 0.55f) * popScale, 1f, 1f, 0.92f, p.Alpha * tw);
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
                    Render.RoundRect(b, popW, popH, p.X * popScale, p.Y * popScale, (p.Sz * 0.8f + 1.5f) * popScale, (p.Sz * 0.45f + 0.8f) * popScale, 1.0f * popScale, t * 2.2f + p.Phase, p.X * popScale, p.Y * popScale, cr, cg, cb, p.Alpha * 0.55f);
                    break;
                }
                case SceneKind.Confetti:
                case SceneKind.Fireworks:
                {
                    p.X += MathF.Sin(t * 2.0f + p.Phase) * 22f * dtEff;
                    p.Y += (vis == SceneKind.Fireworks ? 36f : 56f) * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(12, PopLogicalW - 12); }
                    (float cr, float cg, float cb) = (p.Kind % 4) switch { 0 => (1f, 0.34f, 0.46f), 1 => (0.28f, 0.84f, 1f), 2 => (1f, 0.84f, 0.22f), _ => (0.72f, 0.48f, 1f) };
                    if (vis == SceneKind.Fireworks) Render.Glow(b, popW, popH, p.X * popScale, p.Y * popScale, p.Sz * 2.2f * popScale, p.Alpha * 0.45f, cr, cg, cb);
                    else Render.RoundRect(b, popW, popH, p.X * popScale, p.Y * popScale, 2.5f * popScale, 1.4f * popScale, 0.5f * popScale, t * 3.5f + p.Phase, p.X * popScale, p.Y * popScale, cr, cg, cb, p.Alpha * 0.62f);
                    break;
                }
                case SceneKind.Sun:
                {
                    p.X += MathF.Sin(t * 0.8f + p.Phase) * 10f * dtEff;
                    p.Y += 16f * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(10, PopLogicalW - 10); }
                    Render.Glow(b, popW, popH, p.X * popScale, p.Y * popScale, (p.Sz * 2f + 1.5f) * popScale, p.Alpha * 0.34f, 1.0f, 0.88f, 0.42f);
                    break;
                }
                default: // Snow & Aurora gentle flakes
                {
                    p.X += MathF.Sin(t * 1.4f + p.Phase) * 14f * dtEff;
                    p.Y += (28f + p.Sz * 8f) * dtEff;
                    if (p.Y > PopLogicalH + 10) { p.Y = -10; p.X = Rnd.F(0, PopLogicalW); }
                    Render.Disc(b, popW, popH, p.X * popScale, p.Y * popScale, MathF.Max(1.2f, p.Sz * 0.72f) * popScale, p.Alpha * 0.52f);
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

        // Ultra-fast slider drag path (<0.2ms): restore only the active slider's panel strip & redraw 1 slider + 2 labels
        if (activeSlider != null && dragSliderSnapId == activeSlider && dragSliderTab == activeTab && popDragStripBits != null)
        {
            var (liveT, liveVal) = GetLiveSliderInfo(activeSlider);
            int need = popW * dragStripH;
            fixed (uint* srcStrip = popDragStripBits)
                Buffer.MemoryCopy(srcStrip, b + (long)dragStripY0 * popW, (long)need * 4, (long)need * 4);
            popTexts.Clear();
            // Redraw active slider cleanly without re-snapshotting or disturbing cached popSliders list
            var prevSlidersCount = popSliders.Count;
            DrawSlider(b, dragBoxX, dragBoxY, dragBoxW, dragBoxH, dragSliderSnapId, dragBoxLabel, liveVal, liveT, dragBoxSlide);
            if (popSliders.Count > prevSlidersCount) popSliders.RemoveRange(prevSlidersCount, popSliders.Count - prevSlidersCount);
            GdiFlush();
            SetBkMode(popMemDC, 1);
            foreach (var t in popTexts)
            {
                var rc = t.rc;
                SelectObject(popMemDC, t.font);
                SetTextColor(popMemDC, t.color);
                DrawTextW(popMemDC, t.text, t.text.Length, ref rc, t.fmt);
            }
            BitBlt(hdc, 0, dragStripY0, popW, dragStripH, popMemDC, 0, dragStripY0, SRCCOPY);
            EndPaint(popup, ref ps);
            return;
        }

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
        Render.RoundRect(b, popW, popH, PopLogicalW * 0.5f * popScale, PopLogicalH * 0.5f * popScale,
                         PopLogicalW * 0.5f * popScale, PopLogicalH * 0.5f * popScale, 10f * popScale, 0, 0, 0, 1f, 1f, 1f, 0.05f);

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
        float stCx = (stX + stW * 0.5f) * popScale, stCy = (stY + stH * 0.5f) * popScale;
        Render.RoundRect(b, popW, popH, stCx, stCy, stW * 0.5f * popScale, stH * 0.5f * popScale, 11.5f * popScale, 0, stCx, stCy,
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

        // 7 Clean Beginner-Friendly Tabs: Weather | Fun & Toys | Effects | Cars & Boats | Pets | Focus | Battery
        Render.RoundRect(b, popW, popH, PopLogicalW * 0.5f * popScale, 62f * popScale, innerW * 0.5f * popScale, 16f * popScale, 11f * popScale, 0, 0, 0, 0.06f, 0.07f, 0.12f, 0.86f);
        string[] tabs = { "Weather", "Fun & Toys", "Effects", "Cars & Boats", "Pets", "Focus", "Battery" };
        float[] tabWeights = { 72f, 90f, 64f, 102f, 52f, 62f, 74f };
        float tabSpan = innerW - 8f, weightSum = 0f;
        for (int i = 0; i < tabWeights.Length; i++) weightSum += tabWeights[i];
        float tx = pad + 4f;
        for (int i = 0; i < tabs.Length; i++)
        {
            float tabW = tabSpan * (tabWeights[i] / weightSum), ty = 49f, th = 26f;
            string tid = $"tab_{i}";
            bool act = i == activeTab, hov = hoverId == tid;
            if (act || hov)
            {
                float tcx = (tx + tabW * 0.5f) * popScale, tcy = (ty + th * 0.5f) * popScale;
                float r = act ? 0.44f : 0.20f, g = act ? 0.38f : 0.22f, bl = act ? 0.94f : 0.34f;
                Render.RoundRect(b, popW, popH, tcx, tcy, tabW * 0.5f * popScale, th * 0.5f * popScale, 8 * popScale, 0, tcx, tcy, r, g, bl, act ? 0.94f : 0.78f);
            }
            int cap = i;
            popHits.Add((tx, ty, tabW, th, tid, () => activeTab = cap));
            AddText(tx, ty, tabW, th, tabs[i], act ? GdiColor(255, 255, 255) : GdiColor(186, 192, 214), fontSemi);
            tx += tabW;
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
            int wpTotal = hasWp ? WallpaperCountForScene(effSc) : 0;
            int curWp = hasWp ? Math.Clamp(wpVariants[(int)effSc], 0, Math.Max(0, wpTotal - 1)) + 1 : 0;
            float wpTogW = 96f, wpNavW = innerW - wpTogW - 28f, btnSq = 38f;
            DrawCard(b, pad + 10f, 397f, btnSq, 31f, 8, false, "wp_prev");
            AddText(pad + 10f, 397f, btnSq, 31f, "<", GdiColor(238, 240, 250), fontSemi);
            if (hasWp) popHits.Add((pad + 10f, 397f, btnSq, 31f, "wp_prev", () => CycleWallpaper(-1)));

            float wpMidX = pad + 10f + btnSq + 6f, wpMidW = wpNavW - btnSq * 2f - 12f;
            DrawCard(b, wpMidX, 397f, wpMidW, 31f, 8, sceneWallpaperOn && hasWp, "wp_next_lbl");
            AddText(wpMidX, 397f, wpMidW, 31f,
                    hasWp ? (world.MixMode ? $"WP ({effSc})  {curWp} / {wpTotal}" : $"Wallpaper  {curWp} / {wpTotal}  (Next)") : "No Wallpaper (Off)",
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

            AddText(pad, 595f, innerW, 18f, "Tip: Slide mouse over snow to roll snowballs  •  Tap/double-tap a snowball to burst back into snow", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 1) // Fun & Toys
        {
            AddText(pad, 88f, innerW, 15f, "INTERACTIVE TOYS & FESTIVE PROPS", GdiColor(180, 188, 218), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float cw2 = (innerW - 10f) / 2f, ch2 = 66f, gapY = 10f;

            DrawFeatureCard(b, pad, 108f, cw2, ch2, "sling_on", "Gulail (Slingshot)", "Pull pouch to shoot; drag base to move",
                            world.SlingshotOn, 0.96f, 0.68f, 0.24f, "gulail", () =>
            {
                world.SetSlingshotEnabled(!world.SlingshotOn);
                SaveSetting("slingshot", world.SlingshotOn);
            });
            DrawFeatureCard(b, pad + cw2 + 10f, 108f, cw2, ch2, "balls", "Snowballs & Snowman", "Roll & stack 3 balls; tap ball for snow",
                            world.SnowballsOn, 0.44f, 0.80f, 1.0f, "snowman", () =>
            {
                world.SnowballsOn = !world.SnowballsOn;
                if (world.SnowballsOn && world.LayerBrushOn)
                {
                    world.LayerBrushOn = false;
                    SaveSetting("layerBrush", false);
                }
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

            DrawFeatureCard(b, pad, 108f + (ch2 + gapY) * 2f, cw2, ch2, "fs_snow", "Full-Screen Snow", "Fills whole screen + auto car clear",
                            world.FullScreenSnowOn, 0.34f, 0.88f, 0.98f, "fssnow", () =>
            {
                world.SetFullScreenSnow(!world.FullScreenSnowOn);
                SaveSetting("fullScreenSnow", world.FullScreenSnowOn);
                SaveSetting("snowCrane", world.CraneOn);
                SaveSetting("vehicleAuto", world.VehicleAuto);
            });
            DrawFeatureCard(b, pad + cw2 + 10f, 108f + (ch2 + gapY) * 2f, cw2, ch2, "layer_br", "Layer Brush", "Brush peels snow layers (pauses rolling)",
                            world.LayerBrushOn, 0.62f, 0.52f, 0.98f, "brush", () =>
            {
                world.LayerBrushOn = !world.LayerBrushOn;
                if (world.LayerBrushOn && !world.MouseSweepOn) { world.MouseSweepOn = true; SaveSetting("mouseSweep", true); }
                SaveSetting("layerBrush", world.LayerBrushOn);
            });

            // Quick Actions Panel + Snowman Ball Size Slider
            DrawPanel(b, pad, 336f, innerW, 186f, 13f);
            AddText(pad + 12f, 344f, innerW - 24f, 15f, "QUICK ACTIONS & SNOWBALL / SNOWMAN SIZE", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float aw = (innerW - 30f) / 2f, ah = 44f;
            DrawActionTile(b, pad + 10f, 365f, aw, ah, "spawn_sm", "Spawn Snowman", "Drops snowman (tiny=front, big=behind)",
                           0.44f, 0.80f, 1.0f, "snowman", () => world.SpawnBigSnowman());
            DrawActionTile(b, pad + 20f + aw, 365f, aw, ah, "launch_sg", "Launch Gift Sleigh", "Flies Santa sleigh & drops parachute gift",
                           0.96f, 0.42f, 0.46f, "sleigh", () => world.LaunchGiftSleigh());
            DrawActionTile(b, pad + 10f, 415f, aw, ah, "rem_layer", "-1 Snow Layer", "Gently removes one snow layer",
                           0.98f, 0.82f, 0.34f, "layer", () => world.RemoveSnowLayer());
            DrawActionTile(b, pad + 20f + aw, 415f, aw, ah, "clr_r", "Clear All Snow", "Clears all snow, piles & snowballs",
                           0.62f, 0.68f, 0.90f, "clear", () => { EndDrag(); world.ClearAll(); });
            string smLayerTag = (40f * world.SnowmanScale <= SnowWorld.ForegroundSnowmanMaxR) ? "Front" : "Behind";
            DrawSlider(b, pad + 10f, 469f, innerW - 20f, 40f, "sl_sm_size", "Snowball & Man", $"{world.SnowmanScale:0.00}x ({smLayerTag})",
                       (world.SnowmanScale - 0.15f) / 1.65f, t01 =>
            {
                float val = MathF.Round((0.15f + t01 * 1.65f) * 100f) / 100f;
                world.SetSnowmanScale(val);
                settings["snowmanScale"] = world.SnowmanScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            });

            // Mini How-To-Play Panel
            DrawPanel(b, pad, 530f, innerW, 66f, 13f);
            AddText(pad + 12f, 536f, innerW - 24f, 15f, "HOW TO PLAY", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 14f, 554f, innerW - 28f, 18f, "•  Snowballs: Roll on snow, stack 3 high, or tap a ball to burst back to snow.",
                    GdiColor(220, 228, 246), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            AddText(pad + 14f, 573f, innerW - 28f, 18f, "•  Gulail: Drag pouch back & release to shoot snowmen, gifts, bells, cars & pets!",
                    GdiColor(176, 188, 214), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            AddText(pad, 602f, innerW, 18f, "Tip: Open Effects tab to customize snow thickness, trails & cursor splash", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 2) // Effects
        {
            // Panel 1: Cursor & Window Interaction
            DrawPanel(b, pad, 88f, innerW, 136f, 13f);
            AddText(pad + 12f, 97f, innerW - 24f, 15f, "MOUSE & WINDOW REACTIONS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float pw2 = (innerW - 30f) / 2f, ph2 = 44f;
            DrawFeatureCard(b, pad + 10f, 118f, pw2, ph2, "sweep", "Mouse Sweep", "Brush snow & splash puddles",
                            world.MouseSweepOn, 0.48f, 0.78f, 1.0f, "sweep", () =>
            {
                world.MouseSweepOn = !world.MouseSweepOn;
                SaveSetting("mouseSweep", world.MouseSweepOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 20f + pw2, 118f, pw2, ph2, "shake", "Window Shake", "Shake window to drop snow cascades",
                            world.WindowShakeOn, 0.62f, 0.56f, 0.98f, "shake", () =>
            {
                world.WindowShakeOn = !world.WindowShakeOn;
                SaveSetting("winShake", world.WindowShakeOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 10f, 169f, pw2, ph2, "clickb", "Click Burst", "Click desktop for sparkle burst",
                            world.ClickBurstOn, 0.98f, 0.76f, 0.28f, "burst", () =>
            {
                world.ClickBurstOn = !world.ClickBurstOn;
                SaveSetting("clickBurst", world.ClickBurstOn);
            }, compact: true);
            DrawFeatureCard(b, pad + 20f + pw2, 169f, pw2, ph2, "foot_on", "Footprints & Drips", "Pet footprints & dripping roof edges",
                            world.FootprintsOn, 0.38f, 0.86f, 0.74f, "foot", () =>
            {
                world.FootprintsOn = !world.FootprintsOn;
                SaveSetting("footprints", world.FootprintsOn);
            }, compact: true);

            // Panel 2: Trail, Splash & Radius
            DrawPanel(b, pad, 234f, innerW, 176f, 13f);
            AddText(pad + 12f, 243f, innerW - 24f, 15f, "CURSOR TRAIL & SPLASH", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            AddText(pad + 12f, 262f, innerW - 24f, 15f, "Cursor Trail", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            DrawSegmented(b, pad + 10f, 279f, innerW - 20f, 32f, "trail", new[] { "None", "Snowdust", "Sparkles", "Bubbles" }, world.MouseTrailMode, idx =>
            {
                world.MouseTrailMode = idx;
                SaveSettingRaw("trail", idx.ToString());
            });

            AddText(pad + 12f, 316f, innerW - 24f, 15f, "Splash Strength", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            DrawSegmented(b, pad + 10f, 333f, innerW - 20f, 32f, "splash", new[] { "Off", "Low", "Normal", "High" }, world.SplashLevel, idx =>
            {
                world.SplashLevel = idx;
                SaveSettingRaw("sweepSplash", idx.ToString());
            });

            DrawSlider(b, pad + 10f, 371f, innerW - 20f, 31f, "sl_mrad", "Brush Size", $"{(int)MathF.Round(world.MouseRadius)}px",
                       (world.MouseRadius - 20f) / 120f, t01 =>
            {
                world.MouseRadius = MathF.Round(20f + t01 * 120f);
                settings["mouseRadius"] = ((int)world.MouseRadius).ToString();
            });

            // Panel 3: Snow & Water Layer Depth
            DrawPanel(b, pad, 420f, innerW, 148f, 13f);
            if (world.FullScreenSnowOn)
            {
                AddText(pad + 12f, 429f, innerW - 24f, 15f, "SNOW HEIGHT — AUTO (FULL-SCREEN SNOW ON)", GdiColor(136, 206, 248), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                float bx = (pad + innerW * 0.5f) * popScale, by = 482f * popScale;
                Render.RoundRect(b, popW, popH, bx, by, (innerW - 20f) * 0.5f * popScale, 28f * popScale, 10f * popScale, 0, bx, by, 0.09f, 0.12f, 0.19f, 0.85f);
                string autoNote = world.FullSnowAutoClearing
                    ? "Car is auto-clearing full-screen snow layer-by-layer..."
                    : "Manual height is paused while Full-Screen Snow fills screen.";
                AddText(pad + 18f, 456f, innerW - 36f, 52f, autoNote, GdiColor(176, 224, 255), fontSmall, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

                DrawCard(b, pad + 120f, 520f, innerW - 240f, 34f, 9, false, "ph_fs_off");
                AddText(pad + 120f, 520f, innerW - 240f, 34f, "Turn Off Full-Screen Snow", GdiColor(246, 248, 255), fontSmall);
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
                AddText(pad + 12f, 429f, innerW - 24f, 15f, "SNOW & WATER THICKNESS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                AddText(pad + 12f, 449f, innerW - 24f, 15f, "Quick Preset", GdiColor(198, 204, 224), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
                DrawSegmented(b, pad + 10f, 467f, innerW - 20f, 34f, "layerw", new[] { "Thin", "Normal", "Thick", "Deep" }, world.LayerLevel, idx =>
                {
                    world.SetLayerLevel(idx);
                    settings["layerWidth"] = idx.ToString();
                    settings["layerScale"] = world.CustomLayerScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    FlushSettings();
                });
                DrawSlider(b, pad + 10f, 513f, innerW - 20f, 36f, "sl_layer", "Thickness", $"{world.CustomLayerScale:0.00}x",
                           (world.CustomLayerScale - 0.30f) / 4.70f, t01 =>
                {
                    float val = MathF.Round((0.30f + t01 * 4.70f) * 100f) / 100f;
                    world.SetCustomLayerScale(val);
                    settings["layerScale"] = world.CustomLayerScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    settings["layerWidth"] = world.LayerLevel.ToString();
                });
            }

            AddText(pad, 582f, innerW, 20f, "Tip: Use your mouse wheel over any slider for smooth adjustments", GdiColor(168, 174, 198), fontSmall);
        }
        else if (activeTab == 3) // Cars & Boats
        {
            DrawPanel(b, pad, 88f, innerW, 152f, 13f);
            float mw4 = (innerW - 38f) / 4f;
            DrawMiniToggle(b, pad + 10f, 96f, mw4, 30f, "veh_on", "Snow Car", world.CraneOn, () =>
            {
                world.SetCraneEnabled(!world.CraneOn);
                SaveSetting("snowCrane", world.CraneOn);
            });
            DrawMiniToggle(b, pad + 16f + mw4, 96f, mw4, 30f, "boat_on", "Water Boats", world.BoatsOn, () =>
            {
                world.BoatsOn = !world.BoatsOn;
                if (world.BoatsOn && world.BoatCount == 0) { world.BoatCount = 3; SaveSettingRaw("boatCount", "3"); }
                SaveSetting("boatsOn", world.BoatsOn);
            });
            DrawMiniToggle(b, pad + 22f + mw4 * 2f, 96f, mw4, 30f, "bud_v_on", "Show Pets", world.EffectiveBuddiesOn, () =>
            {
                world.ToggleBuddiesUser();
                SaveSetting("buddiesOn", world.BuddiesOn);
            });
            DrawMiniToggle(b, pad + 28f + mw4 * 3f, 96f, mw4, 30f, "ramp_on", "Jump Ramp", world.RampJumpOn, () =>
            {
                world.RampJumpOn = !world.RampJumpOn;
                SaveSetting("rampJump", world.RampJumpOn);
            });

            DrawSegmented(b, pad + 10f, 131f, innerW - 20f, 28f, "veh_auto", new[] { "Auto (Rain=Boats, Snow=Car)", "Always Show Car" }, world.VehicleAuto ? 0 : 1, idx =>
            {
                world.VehicleAuto = idx == 0;
                SaveSetting("vehicleAuto", world.VehicleAuto);
                if (!world.CraneOn && idx == 1) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                if (!world.VehicleAuto) world.Crane.Kind = world.ManualVehicleKind;
            });

            DrawSegmented(b, pad + 10f, 164f, innerW - 20f, 27f, "boat_kind",
                          new[] { "All Ships", "Sail", "Paper", "Cruise", "Speed", "Pirate" }, world.BoatStyle + 1, idx =>
            {
                world.BoatStyle = idx - 1;
                if (!world.BoatsOn) { world.BoatsOn = true; SaveSetting("boatsOn", true); }
                SaveSettingRaw("boatStyle", world.BoatStyle.ToString());
            });

            // Boat Count + Playful / Battle mode bar
            float bcW = innerW - 140f;
            DrawCard(b, pad + 10f, 197f, bcW, 33f, 8, false, "boat_cnt_box");
            AddText(pad + 18f, 197f, 102f, 33f, $"Boats:  {world.BoatCount} / 10", GdiColor(238, 240, 252), fontSmall, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            (string lbl, int val, float bwBtn)[] boatBtns = { ("-", -1, 28f), ("+", -2, 28f), ("1", 1, 26f), ("3", 3, 26f), ("5", 5, 26f), ("8", 8, 26f), ("10", 10, 30f) };
            float bbx = pad + 10f + bcW - 8f;
            for (int i = boatBtns.Length - 1; i >= 0; i--)
            {
                var (lbl, val, bwBtn) = boatBtns[i];
                bbx -= bwBtn;
                bool act = val >= 0 && world.BoatCount == val;
                string cid = $"btc_{i}";
                DrawCard(b, bbx, 201f, bwBtn, 25f, 6, act, cid);
                AddText(bbx, 201f, bwBtn, 25f, lbl, act ? GdiColor(255, 255, 255) : GdiColor(220, 224, 238), fontSmall);
                popHits.Add((bbx, 201f, bwBtn, 25f, cid, () =>
                {
                    world.BoatCount = val == -1 ? Math.Max(0, world.BoatCount - 1)
                                    : (val == -2 ? Math.Min(10, world.BoatCount + 1) : val);
                    SaveSettingRaw("boatCount", world.BoatCount.ToString());
                    if (world.BoatCount > 0 && !world.BoatsOn) { world.BoatsOn = true; SaveSetting("boatsOn", true); }
                }));
                bbx -= 4f;
            }
            DrawMiniToggle(b, pad + 16f + bcW, 197f, innerW - 26f - bcW, 33f, "boat_war", "Pirate War", world.BoatBattleOn, () =>
            {
                world.BoatBattleOn = !world.BoatBattleOn;
                if (!world.BoatBattleOn) world.BoatShots.Clear();
                SaveSetting("boatBattle", world.BoatBattleOn);
            });

            DrawPanel(b, pad, 246f, innerW, 234f, 13f);
            var autoVeh = world.AutoVehicleKindForWeather();
            bool anyRainNow = world.HasWeather(SceneKind.Rain) || world.HasWeather(SceneKind.Storm);
            string vehHeader = !world.CraneOn ? "SNOW CAR STYLE (CAR CURRENTLY OFF)"
                : (world.VehicleAuto
                    ? (anyRainNow ? "RAIN / STORM ACTIVE: BOATS ONLY ON WATER (NO CAR)"
                        : (autoVeh.HasValue ? $"SNOW ACTIVE: {autoVeh.Value} ON DUTY (TAP TO PICK STYLE)" : "AUTO MODE: BOATS ON RAIN/STORM, CAR ON SNOW"))
                    : "ALWAYS-ON CAR MODE (TAP TO PICK CAR STYLE)");
            AddText(pad + 12f, 252f, innerW - 24f, 15f, vehHeader, GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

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
            float vgapX = 8f, vgapY = 6f, vw = (innerW - 20f - vgapX * 2f) / 3f, vh = 61f;
            for (int i = 0; i < vehs.Length; i++)
            {
                int row = i / 3, col = i % 3;
                float x = pad + 10f + col * (vw + vgapX), y = 272f + row * (vh + vgapY);
                var (vk, nm, cc) = vehs[i];
                bool act = world.CraneOn && ((world.VehicleAuto && autoVeh.HasValue) ? autoVeh.Value == vk : world.ManualVehicleKind == vk);
                string id = $"veh_{i}";
                DrawCard(b, x, y, vw, vh, 10, act, id);

                float mx = (x + vw * 0.5f) * popScale, my = (y + 21f) * popScale;
                float bodyR = vk == VehicleKind.PoliceCar ? 0.14f : cc.r;
                float bodyG = vk == VehicleKind.PoliceCar ? 0.16f : cc.g;
                float bodyB = vk == VehicleKind.PoliceCar ? 0.22f : cc.bl;
                Render.RoundRect(b, popW, popH, mx, my, 13.5f * popScale, 4.8f * popScale, 2.8f * popScale, 0, mx, my, bodyR, bodyG, bodyB);
                Render.RoundRect(b, popW, popH, mx - 1.5f * popScale, my - 5.0f * popScale, 6.6f * popScale, 3.1f * popScale, 1.8f * popScale, 0, mx, my,
                                 vk == VehicleKind.PoliceCar ? 0.94f : bodyR, vk == VehicleKind.PoliceCar ? 0.96f : bodyG, vk == VehicleKind.PoliceCar ? 0.99f : bodyB);
                if (vk == VehicleKind.PoliceCar)
                {
                    Render.Circle(b, popW, popH, mx - 3.2f * popScale, my - 8.4f * popScale, 1.6f * popScale, 1.0f, 0.20f, 0.22f);
                    Render.Circle(b, popW, popH, mx + 0.5f * popScale, my - 8.4f * popScale, 1.6f * popScale, 0.20f, 0.55f, 1.0f);
                }
                else if (vk == VehicleKind.FireTruck)
                    Render.Line(b, popW, popH, mx - 8.5f * popScale, my - 8.4f * popScale, mx + 4.5f * popScale, my - 8.4f * popScale, 1.3f * popScale, 0.88f, 0.90f, 0.94f);
                else if (vk == VehicleKind.CyberTruck)
                    Render.Line(b, popW, popH, mx + 7.5f * popScale, my - 1.2f * popScale, mx + 13.0f * popScale, my - 1.2f * popScale, 1.5f * popScale, 0.42f, 0.95f, 1.0f);
                else if (vk == VehicleKind.FormulaCar)
                    Render.Line(b, popW, popH, mx - 13.5f * popScale, my - 7.2f * popScale, mx - 8.5f * popScale, my - 7.2f * popScale, 1.7f * popScale, cc.r, cc.g, cc.bl);

                Render.Circle(b, popW, popH, mx - 7.4f * popScale, my + 5.2f * popScale, 3.1f * popScale, 0.12f, 0.13f, 0.16f);
                Render.Circle(b, popW, popH, mx + 7.4f * popScale, my + 5.2f * popScale, 3.1f * popScale, 0.12f, 0.13f, 0.16f);

                AddText(x, y + 36f, vw, 20f, nm, act ? GdiColor(255, 255, 255) : GdiColor(218, 222, 236), fontSmall);
                popHits.Add((x, y, vw, vh, id, () =>
                {
                    world.ManualVehicleKind = vk;
                    world.Crane.Kind = vk;
                    SaveSettingRaw("vehicle", ((int)vk).ToString());
                    if (!world.CraneOn) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                }));
            }

            DrawCard(b, pad, 485f, innerW, 31f, 10, false, "drop_v");
            AddText(pad, 485f, innerW, 31f, "Re-drop Vehicle & Refresh Fleet", GdiColor(246, 248, 255), fontSemi);
            popHits.Add((pad, 485f, innerW, 31f, "drop_v", () =>
            {
                if (!world.CraneOn) { world.SetCraneEnabled(true); SaveSetting("snowCrane", true); }
                world.Crane.SurfaceId = -1;
                world.Crane.State = CraneState.Patrol;
                world.Boats.Clear();
            }));

            DrawPanel(b, pad, 522f, innerW, 86f, 12f);
            AddText(pad + 12f, 528f, innerW - 24f, 15f, "WINDOW DEPTH (CARS, BOATS & BUDDIES)", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            DrawSegmented(b, pad + 10f, 546f, innerW - 20f, 29f, "prop_depth_v", new[] { "Behind Windows (Default)", "In Front of Windows" }, world.PropsInFront ? 1 : 0, idx =>
            {
                world.PropsInFront = idx == 1;
                SaveSetting("propsInFront", world.PropsInFront);
            });
            AddText(pad + 10f, 579f, innerW - 20f, 24f,
                    world.PropsInFront ? "Front Mode: Cars, Boats & Buddies stay visible on top of open windows."
                                       : "Behind Mode: Cars, Boats & Buddies tuck cleanly behind open windows.",
                    GdiColor(174, 182, 206), fontSmall, DT_CENTER);
        }
        else if (activeTab == 4) // Buddies
        {
            DrawPanel(b, pad, 88f, innerW, 122f, 13f);
            string budLbl = world.WaterBoatsActive && world.HasWaterLayer && world.BuddiesOn && !world.BuddiesWithBoatsOverride
                ? "Desktop Pets (Hidden for Boats — Tap to Show)"
                : "Desktop Pets (Pick & Drag)";
            DrawToggleRow(b, pad + 10f, 98f, innerW - 20f, 34f, "bud_on", budLbl, world.EffectiveBuddiesOn, null, () =>
            {
                world.ToggleBuddiesUser();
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
                float ix = (x + 25f) * popScale;
                float iy = (y + (isFly ? 20f : 29f)) * popScale;
                Render.DrawCompanion(b, popW, popH, bk, 0, 1, world.Time * 3.2f, 0f, 0f, false,
                                     cc.r, cc.g, cc.bl, ac.r, ac.g, ac.bl, eff, world.Time, popScale * 0.68f, ix, iy, world.BuddyHatsOn);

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

            DrawPanel(b, pad, 462f, innerW, 134f, 13f);
            AddText(pad + 12f, 469f, innerW - 24f, 15f, "PLAY, ACCESSORIES & WINDOW DEPTH", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            float bmw2 = (innerW - 28f) / 2f;
            DrawMiniToggle(b, pad + 10f, 488f, bmw2, 29f, "b_play", "Weather Play (Games)", world.BuddyPlayOn, () =>
            {
                world.BuddyPlayOn = !world.BuddyPlayOn;
                SaveSetting("buddyPlay", world.BuddyPlayOn);
            });
            DrawMiniToggle(b, pad + 18f + bmw2, 488f, bmw2, 29f, "b_em", "Emotes", world.BuddyEmotesOn, () =>
            {
                world.BuddyEmotesOn = !world.BuddyEmotesOn;
                SaveSetting("buddyEmotes", world.BuddyEmotesOn);
            });
            DrawMiniToggle(b, pad + 10f, 522f, bmw2, 29f, "b_ball", "Toy Ball", world.ToyBallOn, () =>
            {
                world.ToyBallOn = !world.ToyBallOn;
                SaveSetting("toyBall", world.ToyBallOn);
            });
            DrawMiniToggle(b, pad + 18f + bmw2, 522f, bmw2, 29f, "b_hats", "Festive Hats", world.BuddyHatsOn, () =>
            {
                world.BuddyHatsOn = !world.BuddyHatsOn;
                SaveSetting("buddyHats", world.BuddyHatsOn);
            });
            DrawSegmented(b, pad + 10f, 558f, innerW - 20f, 28f, "prop_depth_b", new[] { "Behind Windows (Default)", "In Front of Windows" }, world.PropsInFront ? 1 : 0, idx =>
            {
                world.PropsInFront = idx == 1;
                SaveSetting("propsInFront", world.PropsInFront);
            });

            AddText(pad, 599f, innerW, 20f,
                    !world.EffectiveBuddiesOn ? "Buddies are off (or auto-hidden while boats sail)" : (world.BuddiesAuto ? world.BuddyAutoSummary : $"Manual ({world.BuddyCount} active) • Drag buddies on desktop!"),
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
            DrawMiniToggle(b, pad + 10f, 448f, pmw2, 36f, "fs_on", "Fullscreen Pause", autoPauseFsOn, () =>
            {
                autoPauseFsOn = !autoPauseFsOn;
                SaveSetting("autoPauseFs", autoPauseFsOn);
                if (!autoPauseFsOn) { fsClipActive = false; if (fsPaused) { fsPaused = false; ShowWindow(overlay, paused ? SW_HIDE : SW_SHOWNOACTIVATE); } }
            });
            DrawMiniToggle(b, pad + 18f + pmw2, 448f, pmw2, 36f, "hz_tog", "Smooth High-FPS", highRefresh144, () =>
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

            DrawMiniToggle(b, pad + mw2 + 10f, 508f, mw2, 38f, "hk_on", "Shortcut Ctrl+Shift+W", hotkeyOn, () =>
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
            float bcx = (bx0 + bwBat * 0.5f) * popScale, bcy = (by0 + bhBat * 0.5f) * popScale;
            Render.RoundRect(b, popW, popH, bcx, bcy, bwBat * 0.5f * popScale, bhBat * 0.5f * popScale, 5f * popScale, 0, bcx, bcy, 0.56f, 0.62f, 0.76f, 0.85f);
            Render.RoundRect(b, popW, popH, bcx, bcy, (bwBat * 0.5f - 1.5f) * popScale, (bhBat * 0.5f - 1.5f) * popScale, 3.6f * popScale, 0, bcx, bcy, 0.08f, 0.09f, 0.14f, 0.96f);
            Render.RoundRect(b, popW, popH, (bx0 + bwBat + 2.5f) * popScale, bcy, 2.0f * popScale, 5.5f * popScale, 1.5f * popScale, 0, 0, 0, 0.56f, 0.62f, 0.76f, 0.85f);

            float fillFrac = hasSystemBattery ? Math.Clamp(batteryPercent / 100f, 0.06f, 1f) : 1f;
            float maxInnerW = (bwBat - 6f) * fillFrac;
            (float br, float bg, float bbl) = !hasSystemBattery || !onBattery
                ? (0.24f, 0.86f, 0.56f)
                : (batteryPercent <= 15 ? (0.96f, 0.32f, 0.36f) : (batteryPercent <= powerSaverThreshold ? (0.98f, 0.72f, 0.22f) : (0.28f, 0.84f, 0.62f)));
            if (maxInnerW > 1f)
            {
                float fcx = (bx0 + 3f + maxInnerW * 0.5f) * popScale;
                Render.RoundRect(b, popW, popH, fcx, bcy, maxInnerW * 0.5f * popScale, (bhBat * 0.5f - 3f) * popScale, 2.5f * popScale, 0, fcx, bcy, br, bg, bbl, 0.95f);
            }
            if (!hasSystemBattery || !onBattery)
            {
                float lx = bcx, ly = bcy;
                Render.Line(b, popW, popH, lx + 2f * popScale, ly - 5f * popScale, lx - 2.5f * popScale, ly + 0.5f * popScale, 1.5f * popScale, 1f, 1f, 1f, 0.96f);
                Render.Line(b, popW, popH, lx - 2.5f * popScale, ly + 0.5f * popScale, lx + 2.5f * popScale, ly + 0.5f * popScale, 1.4f * popScale, 1f, 1f, 1f, 0.96f);
                Render.Line(b, popW, popH, lx + 2.5f * popScale, ly + 0.5f * popScale, lx - 1.5f * popScale, ly + 5.2f * popScale, 1.5f * popScale, 1f, 1f, 1f, 0.96f);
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
            float pcx = (pillX + pillW * 0.5f) * popScale, pcy = (pillY + pillH * 0.5f) * popScale;
            Render.RoundRect(b, popW, popH, pcx, pcy, pillW * 0.5f * popScale, pillH * 0.5f * popScale, 11.5f * popScale, 0, pcx, pcy,
                             EffectivePowerSaving ? 0.16f : 0.18f, EffectivePowerSaving ? 0.54f : 0.20f, EffectivePowerSaving ? 0.36f : 0.28f, 0.92f);
            AddText(pillX, pillY, pillW, pillH, EffectivePowerSaving ? "SAVING" : "NORMAL",
                    EffectivePowerSaving ? GdiColor(180, 255, 212) : GdiColor(198, 204, 224), fontSmall);

            // Panel 2: Power Saving Rules & Threshold Slider
            DrawPanel(b, pad, 186f, innerW, 208f, 13f);
            AddText(pad + 12f, 196f, innerW - 24f, 16f, "POWER SAVING CONTROLS", GdiColor(178, 186, 214), fontHead, DT_LEFT | DT_VCENTER | DT_SINGLELINE);

            DrawToggleRow(b, pad + 10f, 218f, innerW - 20f, 38f, "ps_man", "Low Battery Mode (24 FPS)", powerSaverManual, null, () =>
            {
                powerSaverManual = !powerSaverManual;
                SaveSetting("powerSaver", powerSaverManual);
                CheckPowerStatus(clock.Elapsed.TotalSeconds, force: true);
            });
            DrawToggleRow(b, pad + 10f, 263f, innerW - 20f, 38f, "ps_auto", $"Auto-Save Battery (<= {powerSaverThreshold}%)", autoPowerSaverOn, null, () =>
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
            });

            string[] chips = { "24 FPS Cap", "28% Particles", "Glow & Audio Off", "Slow Window Poll" };
            float chipGap = 8f, chipW = (innerW - 20f - chipGap * 3f) / 4f;
            for (int ci = 0; ci < chips.Length; ci++)
            {
                float chX = pad + 10f + ci * (chipW + chipGap), chY = 352f, chH = 28f;
                float ccx = (chX + chipW * 0.5f) * popScale, ccy = (chY + chH * 0.5f) * popScale;
                Render.RoundRect(b, popW, popH, ccx, ccy, chipW * 0.5f * popScale, chH * 0.5f * popScale, 8f * popScale, 0, ccx, ccy,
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
        FlushSettings(immediate: true);
        CozySound.Stop(wait: true);
        try { UnregisterHotKey(tray, HOTKEY_ID); } catch { }
        if (hiResTimerActive) { timeEndPeriod(1); hiResTimerActive = false; }
        if (frameTimer != IntPtr.Zero) { CloseHandle(frameTimer); frameTimer = IntPtr.Zero; }
        if (wallpaperChangedByApp && !string.IsNullOrEmpty(origWallpaper) && File.Exists(origWallpaper))
            try { SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, origWallpaper, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE); } catch { }
        var nid = TrayData();
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        Render.Gpu?.Dispose();
        Render.Gpu = null;
        DestroyWindow(popup);
        DestroyWindow(overlay);
        DestroyWindow(tray);
        if (gdipToken != IntPtr.Zero) { try { GdiplusShutdown(gdipToken); } catch { } gdipToken = IntPtr.Zero; }
        PostQuitMessage(0);
    }
}