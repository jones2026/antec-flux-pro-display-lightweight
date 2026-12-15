using FluxProDisplay.Native;
using Microsoft.Win32;

namespace FluxProDisplay;

/// <summary>
/// draws the tray icon: one thermometer whose fill level and colour (green, yellow, orange, red)
/// follow whichever of the CPU and GPU is further into its warning thresholds; an empty grey
/// thermometer with a red dot when the display isn't connected. rendered in managed code
/// (4x4 supersampled) into a 32-bit icon, and only redrawn when what it shows actually changes.
/// </summary>
internal sealed unsafe class ThermometerIcon : IDisposable
{
    // fill fraction where each colour band starts; the same scale is used for CPU and GPU
    private const float YellowAt = 0.40f, OrangeAt = 0.60f, RedAt = 0.80f, Floor = 0.05f;
    private const float MinTemperature = 25f;

    private static readonly (byte R, byte G, byte B) Green = (40, 200, 90);
    private static readonly (byte R, byte G, byte B) Yellow = (255, 225, 0);
    private static readonly (byte R, byte G, byte B) Orange = (255, 110, 0);
    private static readonly (byte R, byte G, byte B) Red = (220, 20, 40);

    private readonly int[] _cpuThresholds;
    private readonly int[] _gpuThresholds;
    private readonly int _cpuMax;
    private readonly int _gpuMax;

    private nint _icon;
    private (int Size, bool Dark, bool Connected, int Band, int FillRow) _drawn = (-1, false, false, -1, -1);

    /// <summary>
    /// which reading the icon currently follows: "CPU" or "GPU".
    /// </summary>
    public string Source { get; private set; } = "CPU";

    public ThermometerIcon(int[] cpuThresholds, int[] gpuThresholds, int cpuMax = 95, int gpuMax = 90)
    {
        _cpuThresholds = cpuThresholds;
        _gpuThresholds = gpuThresholds;
        _cpuMax = cpuMax;
        _gpuMax = gpuMax;
    }

    /// <summary>
    /// returns the icon for the current state, redrawing only if it changed.
    /// the previous icon handle is destroyed when replaced, so call SetIcon with the result right away.
    /// </summary>
    public nint Update(bool connected, float? cpu, float? gpu)
    {
        var size = Win32.GetSystemMetrics(Win32.SM_CXSMICON);
        var dark = IsTaskbarDark();

        var cpuLevel = Level(cpu, _cpuThresholds, _cpuMax);
        var gpuLevel = Level(gpu, _gpuThresholds, _gpuMax);
        var level = Math.Max(cpuLevel, gpuLevel);
        Source = gpuLevel > cpuLevel ? "GPU" : "CPU";

        var band = level >= RedAt ? 3 : level >= OrangeAt ? 2 : level >= YellowAt ? 1 : 0;
        var geometry = new Geometry(size);
        var fillRow = connected ? (int)MathF.Round(geometry.FillTop(level)) : -1;

        var key = (size, dark, connected, connected ? band : -1, fillRow);
        if (key == _drawn && _icon != 0) return _icon;

        var pixels = Render(geometry, connected, level, band, dark);
        var icon = CreateIcon(pixels, size);
        if (icon == 0) return _icon;

        if (_icon != 0) Win32.DestroyIcon(_icon);
        _icon = icon;
        _drawn = key;
        return _icon;
    }

    /// <summary>
    /// forces a redraw on the next update (taskbar theme or DPI changed).
    /// </summary>
    public void Invalidate() => _drawn = (-1, false, false, -1, -1);

    public void Dispose()
    {
        if (_icon != 0) Win32.DestroyIcon(_icon);
        _icon = 0;
    }

    /// <summary>
    /// maps a temperature onto the shared fill scale using that part's own thresholds
    /// (yellow, orange, red): below yellow fills up to 40%, each band after that 20%.
    /// </summary>
    private static float Level(float? temperature, int[] thresholds, int max)
    {
        if (temperature is not { } t || thresholds.Length < 3) return 0;

        float[] from = [MinTemperature, thresholds[0], thresholds[1], thresholds[2], max];
        float[] to = [Floor, YellowAt, OrangeAt, RedAt, 1f];

        if (t <= from[0]) return Floor;
        for (var i = 0; i < 4; i++)
        {
            if (t > from[i + 1] && i < 3) continue;
            var span = Math.Max(1f, from[i + 1] - from[i]);
            return Math.Clamp(to[i] + (t - from[i]) / span * (to[i + 1] - to[i]), Floor, 1f);
        }
        return 1f;
    }

    private static bool IsTaskbarDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is not int light || light == 0;
    }

    /// <summary>
    /// thermometer shape in pixels: a capsule tube over a round bulb, sized to use most of the
    /// icon's width so the colour still reads at 16x16.
    /// </summary>
    private readonly struct Geometry
    {
        public readonly int Size;
        public readonly float Stroke, Cx, TubeHalf, CapY, BulbR, BulbCy, Gap;

        public Geometry(int size)
        {
            Size = size;
            Stroke = Math.Max(1f, MathF.Round(size / 16f));
            Gap = size >= 24 ? 1f : 0f;
            Cx = size / 2f;
            TubeHalf = size * 0.20f;
            BulbR = size * 0.28f;
            BulbCy = size - BulbR - 0.25f;
            CapY = 0.25f + TubeHalf;
        }

        /// <summary>
        /// y of the top of the liquid for a fill level (0 = bulb only, 1 = full tube), snapped to a
        /// whole pixel so the liquid has a crisp edge
        /// </summary>
        public float FillTop(float level)
        {
            var innerTop = CapY - (TubeHalf - Stroke - Gap);
            var bulbTop = BulbCy - (BulbR - Stroke - Gap);
            return MathF.Round(bulbTop - level * (bulbTop - innerTop));
        }

        /// <summary>inside the thermometer outline grown or shrunk by <paramref name="inset"/></summary>
        public bool Inside(float x, float y, float inset)
        {
            var dx = x - Cx;
            var bulb = dx * dx + (y - BulbCy) * (y - BulbCy);
            var bulbR = BulbR - inset;
            if (bulbR > 0 && bulb <= bulbR * bulbR) return true;

            var ty = Math.Clamp(y, CapY, BulbCy);
            var tube = dx * dx + (y - ty) * (y - ty);
            var tubeR = TubeHalf - inset;
            return tubeR > 0 && tube <= tubeR * tubeR;
        }

        public bool InBulb(float x, float y, float inset)
        {
            var r = BulbR - inset;
            return (x - Cx) * (x - Cx) + (y - BulbCy) * (y - BulbCy) <= r * r;
        }
    }

    /// <summary>
    /// renders straight-alpha BGRA pixels, top row first.
    /// </summary>
    private static uint[] Render(Geometry g, bool connected, float level, int band, bool dark)
    {
        var size = g.Size;
        var pixels = new uint[size * size];

        (byte R, byte G, byte B) outline = connected
            ? dark ? ((byte)235, (byte)235, (byte)235) : ((byte)30, (byte)30, (byte)30)
            : ((byte)140, (byte)140, (byte)140);
        var fill = band switch { 3 => Red, 2 => Orange, 1 => Yellow, _ => Green };
        var fillTop = g.FillTop(level);

        // red dot for "not connected", bottom right, with a dark ring so it reads on any background
        var dotR = size * 0.19f;
        var dotC = size - dotR - 0.25f;

        const int Samples = 4;
        for (var py = 0; py < size; py++)
        for (var px = 0; px < size; px++)
        {
            int outlineHits = 0, fillHits = 0, dotHits = 0, ringHits = 0;
            for (var sy = 0; sy < Samples; sy++)
            for (var sx = 0; sx < Samples; sx++)
            {
                var x = px + (sx + 0.5f) / Samples;
                var y = py + (sy + 0.5f) / Samples;

                if (!connected)
                {
                    var d = (x - dotC) * (x - dotC) + (y - dotC) * (y - dotC);
                    if (d <= dotR * dotR) { dotHits++; continue; }
                    if (d <= (dotR + g.Stroke) * (dotR + g.Stroke)) { ringHits++; continue; }
                }

                if (!g.Inside(x, y, 0)) continue;
                if (!g.Inside(x, y, g.Stroke)) { outlineHits++; continue; }
                if (connected && g.Inside(x, y, g.Stroke + g.Gap) && (y >= fillTop || g.InBulb(x, y, g.Stroke + g.Gap)))
                    fillHits++;
            }

            // composite back to front: fill, outline, ring, dot (each sample belongs to one layer)
            float a = 0, r = 0, gr = 0, b = 0;
            void Add(int hits, (byte R, byte G, byte B) c)
            {
                if (hits == 0) return;
                var w = hits / (float)(Samples * Samples);
                r += c.R * w; gr += c.G * w; b += c.B * w; a += w;
            }
            Add(fillHits, fill);
            Add(outlineHits, outline);
            Add(ringHits, ((byte)25, (byte)25, (byte)25));
            Add(dotHits, Red);

            if (a <= 0) continue;
            // un-premultiply: the colour of the covered part, alpha = coverage
            var A = (uint)Math.Round(Math.Min(1f, a) * 255);
            pixels[py * size + px] = (A << 24) | ((uint)(r / a) << 16) | ((uint)(gr / a) << 8) | (uint)(b / a);
        }

        return pixels;
    }

    private static nint CreateIcon(uint[] pixels, int size)
    {
        var header = new Win32.BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(Win32.BITMAPINFOHEADER),
            biWidth = size,
            biHeight = -size, // top-down rows
            biPlanes = 1,
            biBitCount = 32
        };

        void* bits;
        var color = Win32.CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0) return 0;
        var mask = Win32.CreateBitmap(size, size, 1, 1, null);

        try
        {
            fixed (uint* src = pixels)
                Buffer.MemoryCopy(src, bits, pixels.Length * 4L, pixels.Length * 4L);

            var info = new Win32.ICONINFO { fIcon = 1, hbmMask = mask, hbmColor = color };
            return Win32.CreateIconIndirect(&info);
        }
        finally
        {
            // CreateIconIndirect copies both bitmaps
            Win32.DeleteObject(color);
            Win32.DeleteObject(mask);
        }
    }
}
