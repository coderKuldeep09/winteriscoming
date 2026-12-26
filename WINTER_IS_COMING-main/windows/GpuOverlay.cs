using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DAlpha = Vortice.DCommon.AlphaMode;
using D2DFillMode = Vortice.Direct2D1.FillMode;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using DxgiAlpha = Vortice.DXGI.AlphaMode;

namespace WinterIsComing;

unsafe sealed class GpuOverlay : IDisposable
{
    public bool IsReady { get; private set; }
    public IntPtr FrameLatencyWaitHandle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    IntPtr targetHwnd;
    ID3D11Device d3dDevice;
    ID3D11DeviceContext d3dContext;
    IDXGIDevice dxgiDevice;
    IDXGISwapChain1 swapChain;
    IDCompositionDevice dcompDevice;
    IDCompositionTarget dcompTarget;
    IDCompositionVisual dcompVisual;
    ID2D1Factory1 d2dFactory;
    ID2D1Device d2dDevice;
    ID2D1DeviceContext d2dCtx;
    ID2D1Bitmap1 targetBmp;

    ID2D1SolidColorBrush solidBrush;
    ID2D1StrokeStyle roundStroke;
    ID2D1Bitmap glowMaskBmp;
    static readonly RawRectF GlowMaskSrc = RectLtrb(0f, 0f, 128f, 128f);

    ID2D1GradientStopCollection flashStops;
    ID2D1RadialGradientBrush flashBrush;
    float lastFlashBaseA = -1f;
    ID2D1GradientStopCollection ballStops;
    ID2D1RadialGradientBrush ballBrush;
    ID2D1GradientStopCollection frostStops;
    ID2D1LinearGradientBrush frostBrush;
    ID2D1GradientStopCollection auroraStops;
    ID2D1LinearGradientBrush auroraBrush;
    ID2D1GradientStopCollection snowStops;
    ID2D1LinearGradientBrush snowBrush;
    ID2D1PathGeometry icicleGeo;
    ID2D1PathGeometry unitTriGeo;
    readonly Dictionary<int, Vector2[]> pileBufCache = new();
    public double LastPresentDurationSec { get; private set; }

    sealed class CachedPileGeo : IDisposable
    {
        public ID2D1PathGeometry Geo;
        public float MinX, MaxH;
        public int C0, C1;
        public float AnchorY;
        public double BuiltAt;
        public void Dispose() { Geo?.Dispose(); Geo = null; }
    }
    readonly Dictionary<(Pile p, int kind), CachedPileGeo> pileGeoCache = new();
    double gpuTime;

    readonly List<ID2D1Geometry> frameTempGeos = new();
    readonly Dictionary<int, ID2D1Geometry> clipCache = new();
    ulong lastClipSig;
    sealed class PileMaskCache : IDisposable
    {
        public int W, H;
        public uint[] Bgra;
        public ID2D1Bitmap Bmp;
        public ID2D1BitmapBrush Brush;
        public void Dispose() { Brush?.Dispose(); Brush = null; Bmp?.Dispose(); Bmp = null; Bgra = null; }
    }
    readonly Dictionary<Pile, PileMaskCache> pileMaskCache = new();
    int activeLayerPushes;

    public static RawRectF RectLtrb(float l, float t, float r, float b) => new RectangleF(l, t, MathF.Max(0f, r - l), MathF.Max(0f, b - t));

    public bool TryInit(IntPtr hwnd, int width, int height)
    {
        Dispose();
        targetHwnd = hwnd;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        try
        {
            var levels = new[]
            {
                D3DFeatureLevel.Level_11_1,
                D3DFeatureLevel.Level_11_0,
                D3DFeatureLevel.Level_10_1,
                D3DFeatureLevel.Level_10_0,
            };

            try
            {
                d3dDevice = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels);
            }
            catch { d3dDevice = null; }
            if (d3dDevice == null)
            {
                try
                {
                    d3dDevice = D3D11.D3D11CreateDevice(DriverType.Warp, DeviceCreationFlags.BgraSupport, levels);
                }
                catch { d3dDevice = null; }
            }
            if (d3dDevice == null) return false;
            d3dContext = d3dDevice.ImmediateContext;

            dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
            d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);
            d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
            d2dCtx = d2dDevice.CreateDeviceContext(DeviceContextOptions.EnableMultithreadedOptimizations);

            using var adapter = dxgiDevice.GetAdapter();
            using var dxgiFactory = adapter.GetParent<IDXGIFactory2>();

            var scDesc = new SwapChainDescription1
            {
                Width = (uint)Width,
                Height = (uint)Height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 3,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = DxgiAlpha.Premultiplied,
                Flags = SwapChainFlags.FrameLatencyWaitableObject,
            };
            swapChain = dxgiFactory.CreateSwapChainForComposition(d3dDevice, scDesc, null);
            try
            {
                using var sc2 = swapChain.QueryInterface<IDXGISwapChain2>();
                sc2.MaximumFrameLatency = 1;
                FrameLatencyWaitHandle = sc2.FrameLatencyWaitableObject;
            }
            catch { FrameLatencyWaitHandle = IntPtr.Zero; }

            dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            dcompDevice.CreateTargetForHwnd(hwnd, true, out dcompTarget);
            dcompDevice.CreateVisual(out dcompVisual);
            dcompVisual.SetContent(swapChain);
            dcompTarget.SetRoot(dcompVisual);
            dcompDevice.Commit();

            BindBackbuffer();
            CreateStaticResources();
            IsReady = true;
            return true;
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    void BindBackbuffer()
    {
        d2dCtx.Target = null;
        targetBmp?.Dispose();
        targetBmp = null;
        using var surf = swapChain.GetBuffer<IDXGISurface>(0);
        var bp = new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied),
            96f, 96f, BitmapOptions.Target | BitmapOptions.CannotDraw);
        targetBmp = d2dCtx.CreateBitmapFromDxgiSurface(surf, bp);
        d2dCtx.Target = targetBmp;
    }

    void CreateStaticResources()
    {
        solidBrush = d2dCtx.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
        var st = new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            LineJoin = LineJoin.Round,
        };
        roundStroke = d2dFactory.CreateStrokeStyle(st);

        const int sz = 128;
        uint[] px = new uint[sz * sz];
        float half = sz * 0.5f, inv = 1f / half;
        for (int y = 0; y < sz; y++)
        {
            float dy = (y + 0.5f - half) * inv;
            for (int x = 0; x < sz; x++)
            {
                float dx = (x + 0.5f - half) * inv;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d >= 1f) continue;
                float a = d < 0.45f ? 1f - 0.4f * (d / 0.45f) : 0.6f * (1f - (d - 0.45f) / 0.55f);
                uint ba = (uint)Math.Clamp(a * 255f + 0.5f, 0f, 255f);
                px[y * sz + x] = (ba << 24) | (ba << 16) | (ba << 8) | ba;
            }
        }
        fixed (uint* ptr = px)
        {
            var bmpProps = new BitmapProperties1(
                new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied),
                96f, 96f, BitmapOptions.None);
            glowMaskBmp = d2dCtx.CreateBitmap(new SizeI(sz, sz), (IntPtr)ptr, sz * 4u, bmpProps);
        }

        var bStops = new[]
        {
            new GradientStop(0.0f, new Color4(1.00f, 1.00f, 1.00f, 1.0f)),
            new GradientStop(0.55f, new Color4(0.95f, 0.97f, 1.00f, 1.0f)),
            new GradientStop(1.0f, new Color4(0.70f, 0.78f, 0.90f, 1.0f)),
        };
        ballStops = d2dCtx.CreateGradientStopCollection(bStops, Gamma.StandardRgb, ExtendMode.Clamp);
        ballBrush = d2dCtx.CreateRadialGradientBrush(new RadialGradientBrushProperties(Vector2.Zero, Vector2.Zero, 10f, 10f), ballStops);

        var frStops = new[]
        {
            new GradientStop(0f, new Color4(0.72f, 0.90f, 1.0f, 0.22f)),
            new GradientStop(1f, new Color4(0.72f, 0.90f, 1.0f, 0f)),
        };
        frostStops = d2dCtx.CreateGradientStopCollection(frStops, Gamma.StandardRgb, ExtendMode.Clamp);
        frostBrush = d2dCtx.CreateLinearGradientBrush(new LinearGradientBrushProperties(Vector2.Zero, new Vector2(1f, 0f)), frostStops);

        var auStops = new[]
        {
            new GradientStop(0.0f, new Color4(0.16f, 1.0f, 0.52f, 0f)),
            new GradientStop(0.22f, new Color4(0.18f, 0.94f, 0.68f, 1.0f)),
            new GradientStop(0.62f, new Color4(0.45f, 0.52f, 0.96f, 0.82f)),
            new GradientStop(1.0f, new Color4(0.62f, 0.30f, 0.90f, 0f)),
        };
        auroraStops = d2dCtx.CreateGradientStopCollection(auStops, Gamma.StandardRgb, ExtendMode.Clamp);
        auroraBrush = d2dCtx.CreateLinearGradientBrush(new LinearGradientBrushProperties(Vector2.Zero, new Vector2(0f, 100f)), auroraStops);

        var snStops = new[]
        {
            new GradientStop(0.0f, new Color4(1.00f, 1.00f, 1.00f, 1.0f)),
            new GradientStop(0.55f, new Color4(0.97f, 0.99f, 1.00f, 1.0f)),
            new GradientStop(1.0f, new Color4(0.89f, 0.94f, 1.00f, 1.0f)),
        };
        snowStops = d2dCtx.CreateGradientStopCollection(snStops, Gamma.StandardRgb, ExtendMode.Clamp);
        snowBrush = d2dCtx.CreateLinearGradientBrush(new LinearGradientBrushProperties(Vector2.Zero, new Vector2(0f, 20f)), snowStops);

        icicleGeo = d2dFactory.CreatePathGeometry();
        using (var sink = icicleGeo.Open())
        {
            sink.BeginFigure(new Vector2(-1f, 0f), FigureBegin.Filled);
            sink.AddLine(new Vector2(1f, 0f));
            sink.AddLine(new Vector2(0f, 1f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        unitTriGeo = d2dFactory.CreatePathGeometry();
        using (var sink = unitTriGeo.Open())
        {
            sink.BeginFigure(new Vector2(0f, 0f), FigureBegin.Filled);
            sink.AddLine(new Vector2(1f, 0f));
            sink.AddLine(new Vector2(0f, 1f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }
    }

    public bool Resize(int width, int height)
    {
        if (!IsReady) return false;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height) return true;
        try
        {
            Width = width;
            Height = height;
            d2dCtx.Target = null;
            targetBmp?.Dispose();
            targetBmp = null;
            var swapFlags = FrameLatencyWaitHandle != IntPtr.Zero ? SwapChainFlags.FrameLatencyWaitableObject : SwapChainFlags.None;
            swapChain.ResizeBuffers(3, (uint)Width, (uint)Height, Format.B8G8R8A8_UNorm, swapFlags);
            BindBackbuffer();
            dcompDevice.Commit();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void BeginFrame()
    {
        if (!IsReady) return;
        d2dCtx.Target = targetBmp;
        d2dCtx.BeginDraw();
        d2dCtx.Transform = Matrix3x2.Identity;
        d2dCtx.AntialiasMode = AntialiasMode.PerPrimitive;
        activeLayerPushes = 0;
        gpuTime = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
    }

    public void EndFrame(int fsX0, int fsY0, int fsX1, int fsY1, bool hasFsClip, uint syncInterval = 1)
    {
        if (!IsReady) return;
        while (activeLayerPushes > 0)
        {
            d2dCtx.PopLayer();
            activeLayerPushes--;
        }
        if (hasFsClip && fsX1 > fsX0 && fsY1 > fsY0)
        {
            d2dCtx.PushAxisAlignedClip(RectLtrb(fsX0, fsY0, fsX1, fsY1), AntialiasMode.Aliased);
            d2dCtx.Clear(new Color4(0f, 0f, 0f, 0f));
            d2dCtx.PopAxisAlignedClip();
        }
        var endRes = d2dCtx.EndDraw(out _, out _);
        foreach (var g in frameTempGeos) g.Dispose();
        frameTempGeos.Clear();

        if (endRes.Failure)
        {
            TryInit(targetHwnd, Width, Height);
            LastPresentDurationSec = 0;
            return;
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var pres = swapChain.Present(syncInterval, PresentFlags.None);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        LastPresentDurationSec = (t1 - t0) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (pres.Failure) TryInit(targetHwnd, Width, Height);
    }

    public void ClearTransparent() => d2dCtx.Clear(new Color4(0f, 0f, 0f, 0f));

    public void ClearDim(float alpha, float cr = 0.02f, float cg = 0.02f, float cb = 0.05f) =>
        d2dCtx.Clear(new Color4(cr, cg, cb, Math.Clamp(alpha, 0f, 1f)));

    public void TintOverlay(float da, float r, float g, float b)
    {
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(da, 0f, 1f));
        d2dCtx.FillRectangle(RectLtrb(0, 0, Width, Height), solidBrush);
    }

    public void BeginClipExclude(List<Win> order, int count, float s)
    {
        if (count <= 0 || order == null || order.Count == 0) return;
        count = Math.Min(count, order.Count);
        ulong sig = (ulong)BitConverter.SingleToInt32Bits(s) * 0x9E3779B97F4A7C15UL ^ (ulong)order.Count;
        for (int i = 0; i < order.Count; i++)
        {
            var r = order[i];
            ulong h = ((ulong)(long)MathF.Round(r.L * 2f) & 0xFFFFUL)
                    | (((ulong)(long)MathF.Round(r.T * 2f) & 0xFFFFUL) << 16)
                    | (((ulong)(long)MathF.Round(r.R * 2f) & 0xFFFFUL) << 32)
                    | (((ulong)(long)MathF.Round(r.B * 2f) & 0xFFFFUL) << 48);
            sig = (sig ^ h) * 0x100000001B3UL;
        }
        if (sig != lastClipSig)
        {
            foreach (var kv in clipCache) kv.Value.Dispose();
            clipCache.Clear();
            lastClipSig = sig;
        }
        if (!clipCache.TryGetValue(count, out var maskGeo))
        {
            using var screenGeo = d2dFactory.CreateRectangleGeometry(RectLtrb(0f, 0f, Width, Height));
            var winGeos = new ID2D1Geometry[count];
            for (int i = 0; i < count; i++)
            {
                var r = order[i];
                winGeos[i] = d2dFactory.CreateRectangleGeometry(RectLtrb(r.L * s, r.T * s, r.R * s, r.B * s));
            }
            using var winGroup = d2dFactory.CreateGeometryGroup(D2DFillMode.Winding, winGeos);
            for (int i = 0; i < count; i++) winGeos[i].Dispose();
            var pg = d2dFactory.CreatePathGeometry();
            using (var sink = pg.Open())
            {
                screenGeo.CombineWithGeometry(winGroup, CombineMode.Exclude, sink);
                sink.Close();
            }
            clipCache[count] = pg;
            maskGeo = pg;
        }

        var lp = new LayerParameters1
        {
            ContentBounds = RectLtrb(0f, 0f, Width, Height),
            GeometricMask = maskGeo,
            MaskAntialiasMode = AntialiasMode.Aliased,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f,
            OpacityBrush = null,
            LayerOptions = LayerOptions1.None,
        };
        d2dCtx.PushLayer(ref lp, null);
        activeLayerPushes++;
    }

    void BeginCarveMask(Pile p, float anchorY, float s)
    {
        if (!pileMaskCache.TryGetValue(p, out var cache))
        {
            cache = new PileMaskCache();
            pileMaskCache[p] = cache;
        }
        int w = p.CarveW, h = p.CarveH;
        int count = w * h;
        if (p.CarveDirty || cache.Bmp == null || cache.Brush == null || cache.W != w || cache.H != h)
        {
            if (cache.Bgra == null || cache.Bgra.Length != count) cache.Bgra = new uint[count];
            for (int idx = 0; idx < count; idx++)
            {
                uint a = p.CarveMask[idx];
                cache.Bgra[idx] = (a << 24) | (a << 16) | (a << 8) | a;
            }
            cache.Brush?.Dispose(); cache.Brush = null;
            cache.Bmp?.Dispose(); cache.Bmp = null;
            fixed (uint* ptr = cache.Bgra)
            {
                var bmpProps = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied),
                    96f, 96f, BitmapOptions.None);
                cache.Bmp = d2dCtx.CreateBitmap(new SizeI(w, h), (IntPtr)ptr, (uint)(w * 4), bmpProps);
            }
            cache.Brush = d2dCtx.CreateBitmapBrush(cache.Bmp,
                new BitmapBrushProperties(ExtendMode.Clamp, ExtendMode.Clamp, Vortice.Direct2D1.BitmapInterpolationMode.Linear));
            cache.W = w;
            cache.H = h;
            p.CarveDirty = false;
        }
        cache.Brush.Transform = Matrix3x2.CreateScale(Pile.CarveCell * s, Pile.CarveCell * s)
                              * Matrix3x2.CreateTranslation(p.MinX * s, anchorY - h * Pile.CarveCell * s);
        var lp = new LayerParameters1
        {
            ContentBounds = RectLtrb(0f, 0f, Width, Height),
            GeometricMask = null,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f,
            OpacityBrush = cache.Brush,
            LayerOptions = LayerOptions1.None,
        };
        d2dCtx.PushLayer(ref lp, null);
        activeLayerPushes++;
    }

    public void EndClipExclude()
    {
        if (activeLayerPushes <= 0) return;
        d2dCtx.PopLayer();
        activeLayerPushes--;
    }

    public void Disc(float cx, float cy, float radius, float alpha) => Glow(cx, cy, radius, alpha, 1f, 1f, 1f);

    public void Glow(float cx, float cy, float radius, float alpha, float r, float g, float b)
    {
        if (alpha <= 0.003f || radius <= 0.25f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        d2dCtx.AntialiasMode = AntialiasMode.Aliased;
        d2dCtx.FillOpacityMask(glowMaskBmp, solidBrush, RectLtrb(cx - radius, cy - radius, cx + radius, cy + radius), GlowMaskSrc);
        d2dCtx.AntialiasMode = AntialiasMode.PerPrimitive;
    }

    public void Circle(float cx, float cy, float rad, float r, float g, float b, float alpha = 1f)
    {
        if (alpha <= 0.003f || rad <= 0.1f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        d2dCtx.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), solidBrush);
    }

    public void DrawRipple(float cx, float cy, float rx, float ry, float r, float g, float b, float alpha)
    {
        if (alpha <= 0.003f || rx <= 0.2f || ry <= 0.2f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        d2dCtx.DrawEllipse(new Ellipse(new Vector2(cx, cy), rx, ry), solidBrush, MathF.Max(0.9f, MathF.Min(rx, ry) * 0.16f));
    }

    public void DrawBubble(float cx, float cy, float rad, float r, float g, float b, float alpha)
    {
        if (alpha <= 0.003f || rad <= 0.2f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha * 0.09f, 0f, 1f));
        d2dCtx.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), solidBrush);
        solidBrush.Color = new Color4(Math.Clamp(r + 0.12f, 0f, 1f), Math.Clamp(g + 0.08f, 0f, 1f), Math.Clamp(b + 0.12f, 0f, 1f), Math.Clamp(alpha * 0.85f, 0f, 1f));
        d2dCtx.DrawEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), solidBrush, MathF.Max(1.0f, rad * 0.14f));
        Circle(cx - rad * 0.36f, cy - rad * 0.36f, MathF.Max(1.2f, rad * 0.17f), 1f, 1f, 1f, alpha * 0.88f);
        Circle(cx - rad * 0.15f, cy - rad * 0.52f, MathF.Max(0.8f, rad * 0.09f), 1f, 1f, 1f, alpha * 0.72f);
    }

    public void DrawShadedBall(float cx, float cy, float rad)
    {
        if (rad <= 0.1f) return;
        float hx = cx - 0.24f * rad, hy = cy - 0.28f * rad;
        ballBrush.Center = new Vector2(hx, hy);
        ballBrush.RadiusX = rad * 1.15f;
        ballBrush.RadiusY = rad * 1.15f;
        d2dCtx.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), ballBrush);
    }

    public void Line(float ax, float ay, float bx, float by, float width, float r, float g, float b, float alpha = 1f)
    {
        if (alpha <= 0.003f || width <= 0.05f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        d2dCtx.DrawLine(new Vector2(ax, ay), new Vector2(bx, by), solidBrush, width, roundStroke);
    }

    public void RoundRect(float cx, float cy, float hw, float hh, float radius, float angle, float ox, float oy, float r, float g, float b, float alpha = 1f)
    {
        if (alpha <= 0.003f || hw <= 0.05f || hh <= 0.05f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        if (MathF.Abs(angle) > 0.0001f)
            d2dCtx.Transform = Matrix3x2.CreateRotation(angle, new Vector2(ox, oy));
        var rr = new RoundedRectangle(new RectangleF(cx - hw, cy - hh, hw * 2f, hh * 2f), radius, radius);
        d2dCtx.FillRoundedRectangle(ref rr, solidBrush);
        if (MathF.Abs(angle) > 0.0001f)
            d2dCtx.Transform = Matrix3x2.Identity;
    }

    public void Triangle(float ax, float ay, float bx, float by, float cx, float cy, float r, float g, float b, float alpha = 1f)
    {
        if (alpha <= 0.003f || unitTriGeo == null) return;
        float m11 = bx - ax, m12 = by - ay, m21 = cx - ax, m22 = cy - ay;
        if (MathF.Abs(m11 * m22 - m12 * m21) < 0.05f) return;
        solidBrush.Color = new Color4(r, g, b, Math.Clamp(alpha, 0f, 1f));
        d2dCtx.Transform = new Matrix3x2(m11, m12, m21, m22, ax, ay);
        d2dCtx.FillGeometry(unitTriGeo, solidBrush);
        d2dCtx.Transform = Matrix3x2.Identity;
    }

    public void DrawFlashlight(float mx, float my, float rad, float baseAlpha)
    {
        ClearDim(baseAlpha, 0f, 0f, 0f);
        d2dCtx.PushAxisAlignedClip(RectLtrb(mx - rad, my - rad, mx + rad, my + rad), AntialiasMode.Aliased);
        d2dCtx.Clear(new Color4(0f, 0f, 0f, 0f));
        FillFlashlightRect(mx - rad, my - rad, mx + rad, my + rad, mx, my, rad, baseAlpha);
        d2dCtx.PopAxisAlignedClip();
    }

    void FillFlashlightRect(float l, float t, float r, float b, float mx, float my, float rad, float baseAlpha)
    {
        if (flashStops == null || flashBrush == null || MathF.Abs(lastFlashBaseA - baseAlpha) > 0.005f)
        {
            flashBrush?.Dispose();
            flashStops?.Dispose();
            var stops = new[]
            {
                new GradientStop(0.0f, new Color4(0f, 0f, 0f, 0f)),
                new GradientStop(0.35f, new Color4(0f, 0f, 0f, 0f)),
                new GradientStop(1.0f, new Color4(0f, 0f, 0f, Math.Clamp(baseAlpha, 0f, 1f))),
            };
            flashStops = d2dCtx.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
            flashBrush = d2dCtx.CreateRadialGradientBrush(new RadialGradientBrushProperties(Vector2.Zero, Vector2.Zero, 100f, 100f), flashStops);
            lastFlashBaseA = baseAlpha;
        }
        flashBrush.Center = new Vector2(mx, my);
        flashBrush.RadiusX = rad;
        flashBrush.RadiusY = rad;
        d2dCtx.FillRectangle(RectLtrb(l, t, r, b), flashBrush);
    }

    public void MaskOpenWindows(SnowWorld w, float s)
    {
        if (w.Order.Count == 0) return;
        bool flashlight = w.EffectiveWinLook == WindowLook.Flashlight;
        float flBase = w.DimmerOn ? MathF.Max(0.65f, w.DimmerStrength + 0.25f) : 0.62f;
        float flMx = w.MouseX * s, flMy = w.MouseY * s, flRad = 145f * s;
        float dimA = Math.Clamp(w.DimmerStrength, 0f, 1f);

        for (int i = 0; i < w.Order.Count; i++)
        {
            var r = w.Order[i];
            // Skip windows completely covered by an earlier window in z-order to save iGPU fillrate
            bool covered = false;
            for (int j = 0; j < i; j++)
            {
                var f = w.Order[j];
                if (f.L <= r.L && f.T <= r.T && f.R >= r.R && f.B >= r.B) { covered = true; break; }
            }
            if (covered) continue;
            float x0 = MathF.Floor(r.L * s), x1 = MathF.Ceiling(r.R * s);
            float y0 = MathF.Floor(r.T * s), y1 = MathF.Ceiling(r.B * s);
            if (x1 <= x0 || y1 <= y0) continue;
            var rect = RectLtrb(x0, y0, x1, y1);
            if (flashlight)
            {
                d2dCtx.PushAxisAlignedClip(rect, AntialiasMode.Aliased);
                d2dCtx.Clear(new Color4(0f, 0f, 0f, 0f));
                FillFlashlightRect(x0, y0, x1, y1, flMx, flMy, flRad, flBase);
                d2dCtx.PopAxisAlignedClip();
            }
            else
            {
                solidBrush.Color = w.DimmerOn ? new Color4(0.02f, 0.02f, 0.05f, dimA) : new Color4(0f, 0f, 0f, 0f);
                d2dCtx.PrimitiveBlend = PrimitiveBlend.Copy;
                d2dCtx.FillRectangle(rect, solidBrush);
                d2dCtx.PrimitiveBlend = PrimitiveBlend.SourceOver;
            }
        }
    }

    public void DrawScreenFrost(SnowWorld w, float s)
    {
        float pulse = 0.82f + 0.18f * MathF.Sin(w.Time * 1.4f);
        float edge = Math.Clamp(MathF.Round(18f * s), 6f, MathF.Min(Width, Height) / 8f);
        frostBrush.Opacity = pulse;

        void EdgeBand(float x0, float y0, float x1, float y1, Vector2 p0, Vector2 p1)
        {
            frostBrush.StartPoint = p0;
            frostBrush.EndPoint = p1;
            d2dCtx.FillRectangle(RectLtrb(x0, y0, x1, y1), frostBrush);
        }

        EdgeBand(0, 0, Width, edge, new Vector2(0, 0), new Vector2(0, edge));
        EdgeBand(0, Height - edge, Width, Height, new Vector2(0, Height), new Vector2(0, Height - edge));
        EdgeBand(0, edge, edge, Height - edge, new Vector2(0, 0), new Vector2(edge, 0));
        EdgeBand(Width - edge, edge, Width, Height - edge, new Vector2(Width, 0), new Vector2(Width - edge, 0));

        float cr = 56f * s;
        Glow(0f, 0f, cr, 0.22f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(Width - 1f, 0f, cr, 0.22f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(0f, Height - 1f, cr, 0.18f * pulse, 0.78f, 0.93f, 1.0f);
        Glow(Width - 1f, Height - 1f, cr, 0.18f * pulse, 0.78f, 0.93f, 1.0f);
    }

    public void DrawAuroraCurtain(SnowWorld w, float s, float baseYRatio, float curtHeightLog, float speed, float phaseOff, float strength)
    {
        float curtH = curtHeightLog * s;
        float step = MathF.Max(10f, 16f * s);
        for (float px = 0f; px < Width; px += step)
        {
            float lx = px / s;
            float topY = (Height * baseYRatio)
                       + MathF.Sin(lx * 0.0052f + w.Time * speed * 0.85f + phaseOff) * 32f * s
                       + MathF.Cos(lx * 0.0110f - w.Time * speed * 0.55f + phaseOff * 1.4f) * 16f * s;
            float botY = topY + curtH * (0.72f + 0.34f * MathF.Sin(lx * 0.0040f - w.Time * speed * 0.45f + phaseOff * 0.7f));
            if (botY <= 0f || topY >= Height) continue;
            if (w.IsPointInWindow(lx, ((topY + botY) * 0.5f) / s, 8f)) continue;

            float ray = 0.58f + 0.42f * MathF.Sin(lx * 0.032f + w.Time * speed * 2.2f + phaseOff * 2.1f);
            float ray2 = 0.68f + 0.32f * MathF.Cos(lx * 0.072f - w.Time * speed * 3.1f + phaseOff);
            float alpha = Math.Clamp(0.24f * strength * ray * ray2, 0.02f, 0.46f);
            auroraBrush.StartPoint = new Vector2(px, topY);
            auroraBrush.EndPoint = new Vector2(px, botY);
            auroraBrush.Opacity = alpha;
            d2dCtx.FillRectangle(RectLtrb(px, topY, MathF.Min(Width, px + step + 1f), botY), auroraBrush);
        }
    }

    public void DrawCloud(float cx, float cy, float scaleW, float s,
                          float rTop, float gTop, float bTop, float rBot, float gBot, float bBot, float maxAlpha, float seed)
    {
        float rx = 76f * scaleW * s, topH = 44f * scaleW * s;
        float[] lx = { -0.48f, -0.22f, 0.04f, 0.30f, 0.54f };
        float[] ly = { -0.02f, -0.24f, -0.34f, -0.20f, -0.02f };
        float[] lr = { 0.34f, 0.42f, 0.48f, 0.40f, 0.30f };
        float rMid = (rTop + rBot) * 0.5f, gMid = (gTop + gBot) * 0.5f, bMid = (bTop + bBot) * 0.5f;
        for (int k = 0; k < 5; k++)
        {
            float px = cx + lx[k] * rx, py = cy + ly[k] * topH * 1.15f;
            float radX = lr[k] * 1.15f * rx, radY = lr[k] * 0.92f * topH * 1.15f;
            Glow(px, py + radY * 0.15f, MathF.Max(radX, radY) * 1.05f, maxAlpha * 0.45f, rBot, gBot, bBot);
            Glow(px, py - radY * 0.10f, MathF.Max(radX, radY) * 0.88f, maxAlpha * 0.62f, rMid, gMid, bMid);
            Glow(px, py - radY * 0.25f, MathF.Max(radX, radY) * 0.62f, maxAlpha * 0.48f, rTop, gTop, bTop);
        }
    }

    public void DrawWindowBorders(SnowWorld w, float s)
    {
        var look = w.EffectiveWinLook;
        if (look == WindowLook.None || look == WindowLook.Flashlight) return;
        int limit = Math.Min(w.Order.Count, 8);

        for (int idx = 0; idx < limit; idx++)
        {
            var r = w.Order[idx];
            float l = r.L * s, rr = r.R * s, top = r.T * s, bot = r.B * s;
            bool overlapsFront = false;
            for (int j = 0; j < idx; j++)
            {
                var f = w.Order[j];
                if (f.L < r.R && f.R > r.L && f.T < r.B && f.B > r.T) { overlapsFront = true; break; }
            }
            if (overlapsFront) BeginClipExclude(w.Order, idx, s);

            if (look == WindowLook.Icicles)
            {
                float shimmer = 0.72f + 0.16f * MathF.Sin(w.Time * 1.6f + idx);
                Line(l, top, rr, top, 2.4f * s, 0.84f, 0.94f, 1.0f, shimmer * 0.76f);
                Line(l, bot, rr, bot, 2.0f * s, 0.76f, 0.89f, 1.0f, shimmer * 0.52f);
                Line(l, top, l, bot, 1.8f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.45f);
                Line(rr, top, rr, bot, 1.8f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.45f);
                Glow(l, top, 10f * s, 0.20f * shimmer, 0.84f, 0.95f, 1.0f);
                Glow(rr, top, 10f * s, 0.20f * shimmer, 0.84f, 0.95f, 1.0f);
            }
            else if (look == WindowLook.Frost)
            {
                float shimmer = 0.68f + 0.20f * MathF.Sin(w.Time * 1.8f + idx);
                Line(l, top, rr, top, 2.4f * s, 0.84f, 0.94f, 1.0f, shimmer * 0.75f);
                Line(l, bot, rr, bot, 2.4f * s, 0.78f, 0.90f, 1.0f, shimmer * 0.65f);
                Line(l, top, l, bot, 2.4f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.65f);
                Line(rr, top, rr, bot, 2.4f * s, 0.80f, 0.92f, 1.0f, shimmer * 0.65f);
                Glow(l, top, 12f * s, 0.24f * shimmer, 0.86f, 0.96f, 1.0f);
                Glow(rr, top, 12f * s, 0.24f * shimmer, 0.86f, 0.96f, 1.0f);
                Glow(l, bot, 12f * s, 0.22f * shimmer, 0.82f, 0.94f, 1.0f);
                Glow(rr, bot, 12f * s, 0.22f * shimmer, 0.82f, 0.94f, 1.0f);
            }
            else
            {
                float pad = 1.8f * s;
                if (look == WindowLook.Rainbow)
                {
                    float phase = (w.Time * 0.35f) % 1f;
                    var stops = new GradientStop[5];
                    for (int k = 0; k < 5; k++)
                    {
                        float h = ((k * 0.25f) - phase + 2f) % 1f * 6f;
                        int hi = (int)h;
                        float f = h - hi;
                        (float rC, float gC, float bC) = hi switch
                        {
                            0 => (1f, f, 0f), 1 => (1f - f, 1f, 0f), 2 => (0f, 1f, f),
                            3 => (0f, 1f - f, 1f), 4 => (f, 0f, 1f), _ => (1f, 0f, 1f - f),
                        };
                        stops[k] = new GradientStop(k * 0.25f, new Color4(rC, gC, bC, 0.78f));
                    }
                    using var gsc = d2dCtx.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
                    using var lgb = d2dCtx.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties(new Vector2(l, top), new Vector2(rr, bot)), gsc);
                    d2dCtx.DrawRectangle(RectLtrb(l - pad, top - pad, rr + pad, bot + pad), lgb, 3.2f * s);
                }
                else
                {
                    solidBrush.Color = new Color4(0.48f, 0.42f, 0.98f, 0.78f);
                    d2dCtx.DrawRectangle(RectLtrb(l - pad, top - pad, rr + pad, bot + pad), solidBrush, 3.2f * s);
                }
            }

            if (overlapsFront) EndClipExclude();
        }
    }

    static float WaterWaveOffset(float x, float h, float t, float s, bool hang)
    {
        if (h <= 0.35f * s) return h;
        float amp = Math.Clamp((h - 0.55f * s) / (3.4f * s), 0f, 1f);
        float rip = (MathF.Sin(x * 0.024f - t * 2.8f) * 0.18f + MathF.Sin(x * 0.050f + t * 4.0f) * 0.08f) * s;
        return MathF.Max(0f, h + (hang ? -rip : rip) * amp);
    }

    void FillPileSpan(Pile p, int layerKind, int c0, int c1, float anchorY, bool hang, float s, float maxHang,
                      Func<int, float> getHeight, float r, float g, float b, float a, bool useWaterWaves = false, float t = 0f, bool useSnowGradient = false, bool dirtyFlag = true)
    {
        if (c1 < c0) return;
        // Cache span geometry per (Pile, layerKind) when data & anchor match (saves thousands of COM allocations/sec)
        bool singleSpan = p.IsGround || c0 == 0; // typical whole-edge span; still verify c0/c1 below
        var key = (p, layerKind);
        if (pileGeoCache.TryGetValue(key, out var cached) && cached.Geo != null &&
            cached.C0 == c0 && cached.C1 == c1 && MathF.Abs(cached.AnchorY - anchorY) < 0.15f && MathF.Abs(cached.MinX - p.MinX) < 0.15f &&
            (!dirtyFlag && (!useWaterWaves || (gpuTime - cached.BuiltAt) < 0.024)))
        {
            float lxS = p.MinX + c0 * Cfg.ColW;
            float xS = lxS * s;
            if (useSnowGradient && snowBrush != null)
            {
                snowBrush.StartPoint = new Vector2(xS, hang ? anchorY + cached.MaxH : anchorY - cached.MaxH);
                snowBrush.EndPoint = new Vector2(xS, anchorY);
                snowBrush.Opacity = Math.Clamp(a, 0f, 1f);
                d2dCtx.FillGeometry(cached.Geo, snowBrush);
            }
            else
            {
                solidBrush.Color = new Color4(r, g, b, Math.Clamp(a, 0f, 1f));
                d2dCtx.FillGeometry(cached.Geo, solidBrush);
            }
            return;
        }
        float lxStart = p.MinX + c0 * Cfg.ColW;
        float lxEnd = p.MinX + (c1 + 1) * Cfg.ColW;
        float xStart = lxStart * s;
        float xEnd = lxEnd * s;
        int n = c1 - c0 + 1;
        bool curveCorners = !p.IsGround && !hang && p.CornerRadius > 0f;
        int topCount = n + 2;
        if (!pileBufCache.TryGetValue(topCount, out var topPts))
        {
            topPts = new Vector2[topCount];
            if (pileBufCache.Count > 32) pileBufCache.Clear();
            pileBufCache[topCount] = topPts;
        }

        float yBaseStart = curveCorners ? anchorY + p.CornerDropAt(lxStart) * s : anchorY;
        float yBaseEnd = curveCorners ? anchorY + p.CornerDropAt(lxEnd) * s : anchorY;
        bool smoothSnow = layerKind == 0 && !useWaterWaves && !hang;

        float h0 = (curveCorners && c0 == 0) ? 0f : getHeight(c0) * s;
        if (hang) h0 = MathF.Min(h0, maxHang);
        if (useWaterWaves) h0 = WaterWaveOffset(xStart, h0, t, s, hang);
        float maxH = MathF.Max(2f * s, h0);
        topPts[0] = new Vector2(xStart, hang ? yBaseStart + h0 : yBaseStart - h0);
        for (int k = 0; k < n; k++)
        {
            int c = c0 + k;
            float lx = p.ColX(c);
            float x = lx * s;
            float yBase = curveCorners ? anchorY + p.CornerDropAt(lx) * s : anchorY;
            float hc = getHeight(c) * s;
            float h = hc;
            if (smoothSnow)
            {
                float hL = c > c0 ? getHeight(c - 1) * s : (c0 == 0 && curveCorners ? 0f : hc);
                float hR = c < c1 ? getHeight(c + 1) * s : (c1 == p.Count - 1 && curveCorners ? 0f : hc);
                h = hL * 0.22f + hc * 0.56f + hR * 0.22f;
            }
            if (hang) h = MathF.Min(h, maxHang);
            if (useWaterWaves) h = WaterWaveOffset(x, h, t, s, hang);
            if (h > maxH) maxH = h;
            topPts[1 + k] = new Vector2(x, hang ? yBase + h : yBase - h);
        }
        float hLast = (curveCorners && c1 == p.Count - 1) ? 0f : getHeight(c1) * s;
        if (hang) hLast = MathF.Min(hLast, maxHang);
        if (useWaterWaves) hLast = WaterWaveOffset(xEnd, hLast, t, s, hang);
        topPts[1 + n] = new Vector2(xEnd, hang ? yBaseEnd + hLast : yBaseEnd - hLast);

        var pg = d2dFactory.CreatePathGeometry();
        using (var sink = pg.Open())
        {
            sink.BeginFigure(new Vector2(xStart, yBaseStart), FigureBegin.Filled);
            sink.AddLine(topPts[0]);
            if (topCount >= 3)
            {
                for (int m = 1; m < topCount - 1; m++)
                {
                    Vector2 mid = new Vector2((topPts[m].X + topPts[m + 1].X) * 0.5f, (topPts[m].Y + topPts[m + 1].Y) * 0.5f);
                    sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = topPts[m], Point2 = mid });
                }
            }
            sink.AddLine(topPts[topCount - 1]);
            sink.AddLine(new Vector2(xEnd, yBaseEnd));
            if (curveCorners)
            {
                float rLog = p.CornerRadius;
                float rightEdgeStart = p.MinX + p.Width - rLog;
                if (lxEnd > rightEdgeStart - 0.1f)
                {
                    float arcR0 = MathF.Max(lxStart, rightEdgeStart);
                    for (int st = 1; st <= 8; st++)
                    {
                        float lx = lxEnd + (arcR0 - lxEnd) * (st / 8f);
                        sink.AddLine(new Vector2(lx * s, anchorY + p.CornerDropAt(lx) * s));
                    }
                }
                float leftEdgeEnd = p.MinX + rLog;
                if (lxStart < leftEdgeEnd + 0.1f)
                {
                    float arcL1 = MathF.Min(lxEnd, leftEdgeEnd);
                    sink.AddLine(new Vector2(arcL1 * s, anchorY + p.CornerDropAt(arcL1) * s));
                    for (int st = 1; st <= 8; st++)
                    {
                        float lx = arcL1 + (lxStart - arcL1) * (st / 8f);
                        sink.AddLine(new Vector2(lx * s, anchorY + p.CornerDropAt(lx) * s));
                    }
                }
            }
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }
        if (useSnowGradient && snowBrush != null)
        {
            snowBrush.StartPoint = new Vector2(xStart, hang ? anchorY + maxH : anchorY - maxH);
            snowBrush.EndPoint = new Vector2(xStart, anchorY);
            snowBrush.Opacity = Math.Clamp(a, 0f, 1f);
            d2dCtx.FillGeometry(pg, snowBrush);
        }
        else
        {
            solidBrush.Color = new Color4(r, g, b, Math.Clamp(a, 0f, 1f));
            d2dCtx.FillGeometry(pg, solidBrush);
        }
        bool isFullUnoccluded = c0 == 0 && c1 == p.Count - 1;
        if (isFullUnoccluded)
        {
            if (cached == null) { cached = new CachedPileGeo(); if (pileGeoCache.Count > 96) { foreach (var kv in pileGeoCache) kv.Value.Dispose(); pileGeoCache.Clear(); } pileGeoCache[key] = cached; }
            else cached.Geo?.Dispose();
            cached.Geo = pg;
            cached.MinX = p.MinX;
            cached.AnchorY = anchorY;
            cached.C0 = c0;
            cached.C1 = c1;
            cached.MaxH = maxH;
            cached.BuiltAt = gpuTime;
        }
        else
        {
            frameTempGeos.Add(pg);
        }
    }

    public void DrawPile(Pile p, float t, float s, float stormFlash = 0f, bool warmSun = false)
    {
        if (p.Count <= 0) return;
        bool hang = p.HangDown;
        float anchorY = hang ? MathF.Max(0f, p.VisualAnchorY * s) : p.TopY * s;
        float maxHang = 15f * s;

        int i = 0;
        while (i < p.Count)
        {
            while (i < p.Count && p.Occ[i]) i++;
            if (i >= p.Count) break;
            int c0 = i;
            while (i < p.Count && !p.Occ[i]) i++;
            int c1 = i - 1;

            bool spanAmb = false, spanLeaf = false, spanWater = false, spanSnow = false;
            float maxH = 0f, maxW = 0f;
            for (int c = c0; c <= c1; c++)
            {
                if (p.A[c] * s >= 0.28f * s) spanAmb = true;
                if (p.L[c] * s >= 0.25f * s) spanLeaf = true;
                if (p.W[c] * s >= 0.09f * s) { spanWater = true; maxW = MathF.Max(maxW, p.W[c] * s); }
                if (p.H[c] * s >= 0.30f * s) { spanSnow = true; maxH = MathF.Max(maxH, p.H[c] * s); }
            }

            if (spanAmb && p.AmbKind != SceneKind.Off)
            {
                (float ar, float ag, float ab, float aa) = p.AmbKind switch
                {
                    SceneKind.Aurora    => (0.34f, 0.88f, 0.78f, 0.76f),
                    SceneKind.Stars     => (0.30f, 0.44f, 0.82f, 0.75f),
                    SceneKind.Fireworks => (0.90f, 0.56f, 0.26f, 0.78f),
                    SceneKind.Sun       => (1.00f, 0.84f, 0.38f, 0.70f),
                    SceneKind.Wind      => (0.82f, 0.91f, 1.00f, 0.58f),
                    SceneKind.Confetti  => (0.94f, 0.48f, 0.72f, 0.88f),
                    SceneKind.Fireflies => (0.52f, 0.88f, 0.28f, 0.80f),
                    _                   => (0.72f, 0.90f, 1.00f, 0.68f),
                };
                FillPileSpan(p, 3, c0, c1, anchorY, hang, s, maxHang, c => p.A[c], ar, ag, ab, aa, dirtyFlag: p.AmbDirty);
            }

            if (spanLeaf)
            {
                float lr = p.LeafIsPink ? 0.96f : 0.88f;
                float lg = p.LeafIsPink ? 0.66f : 0.42f;
                float lb = p.LeafIsPink ? 0.80f : 0.12f;
                FillPileSpan(p, 2, c0, c1, anchorY, hang, s, maxHang, c => p.L[c], lr, lg, lb, 0.92f, dirtyFlag: p.LeafDirty);
            }

            if (spanWater && maxW > maxH * 0.85f)
            {
                float depthAlpha = Math.Clamp(0.22f + maxW / (20f * s), 0.22f, 0.40f);
                float wr = warmSun ? 0.74f : 0.56f;
                float wg = warmSun ? 0.86f : 0.82f;
                float wb = warmSun ? 0.96f : 1.00f;
                FillPileSpan(p, 1, c0, c1, anchorY, hang, s, maxHang, c => p.W[c], wr, wg, wb, depthAlpha, useWaterWaves: true, t: t, dirtyFlag: p.WaterDirty);
            }

            if (spanSnow)
            {
                bool useCarveMask = !hang && p.HasCarve && p.CarveMask != null && p.CarveW > 0 && p.CarveH > 0;
                if (useCarveMask) BeginCarveMask(p, anchorY, s);
                bool mixedSlush = maxW >= 0.18f * s;
                if (!hang)
                {
                    float inset = (!p.IsGround && p.CornerRadius > 0f) ? p.CornerRadius : 0f;
                    float xL = MathF.Max((p.MinX + inset) * s, (p.MinX + c0 * Cfg.ColW) * s);
                    float xR = MathF.Min((p.MinX + p.Width - inset) * s, (p.MinX + (c1 + 1) * Cfg.ColW) * s);
                    if (xR > xL)
                    {
                        solidBrush.Color = new Color4(mixedSlush ? 0.65f : 0.72f, mixedSlush ? 0.70f : 0.79f, mixedSlush ? 0.76f : 0.90f, mixedSlush ? 0.30f : 0.42f);
                        d2dCtx.FillRectangle(RectLtrb(xL, anchorY, xR, anchorY + 1.5f * s), solidBrush);
                    }
                }
                FillPileSpan(p, 0, c0, c1, anchorY, hang, s, maxHang, c => p.H[c], 1f, 1f, 1f, mixedSlush ? 0.82f : 0.99f, useSnowGradient: !mixedSlush, dirtyFlag: p.Dirty);
                if (useCarveMask) EndClipExclude();
            }
        }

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
                if (by > 2 && by < Height - 2 && bx > 2 && bx < Width - 2)
                {
                    Circle(bx, by, br, 0.68f, 0.94f, 1.0f, 0.58f);
                    Circle(bx - br * 0.35f, by - br * 0.35f, MathF.Max(0.8f, br * 0.26f), 1f, 1f, 1f, 0.86f);
                }
            }
        }
    }

    public void Dispose()
    {
        IsReady = false;
        foreach (var g in frameTempGeos) g.Dispose();
        frameTempGeos.Clear();
        foreach (var kv in clipCache) kv.Value.Dispose();
        clipCache.Clear();
        foreach (var kv in pileMaskCache) kv.Value.Dispose();
        pileMaskCache.Clear();
        foreach (var kv in pileGeoCache) kv.Value.Dispose();
        pileGeoCache.Clear();
        pileBufCache.Clear();
        unitTriGeo?.Dispose(); unitTriGeo = null;
        icicleGeo?.Dispose(); icicleGeo = null;
        snowBrush?.Dispose(); snowBrush = null;
        snowStops?.Dispose(); snowStops = null;
        auroraBrush?.Dispose(); auroraBrush = null;
        auroraStops?.Dispose(); auroraStops = null;
        frostBrush?.Dispose(); frostBrush = null;
        frostStops?.Dispose(); frostStops = null;
        ballBrush?.Dispose(); ballBrush = null;
        ballStops?.Dispose(); ballStops = null;
        flashBrush?.Dispose(); flashBrush = null;
        flashStops?.Dispose(); flashStops = null;
        glowMaskBmp?.Dispose(); glowMaskBmp = null;
        roundStroke?.Dispose(); roundStroke = null;
        solidBrush?.Dispose(); solidBrush = null;
        if (d2dCtx != null) try { d2dCtx.Target = null; } catch { }
        targetBmp?.Dispose(); targetBmp = null;
        d2dCtx?.Dispose(); d2dCtx = null;
        d2dDevice?.Dispose(); d2dDevice = null;
        d2dFactory?.Dispose(); d2dFactory = null;
        dcompVisual?.Dispose(); dcompVisual = null;
        dcompTarget?.Dispose(); dcompTarget = null;
        dcompDevice?.Dispose(); dcompDevice = null;
        if (FrameLatencyWaitHandle != IntPtr.Zero) { CloseHandle(FrameLatencyWaitHandle); FrameLatencyWaitHandle = IntPtr.Zero; }
        swapChain?.Dispose(); swapChain = null;
        dxgiDevice?.Dispose(); dxgiDevice = null;
        d3dContext?.Dispose(); d3dContext = null;
        d3dDevice?.Dispose(); d3dDevice = null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr hObject);
}
