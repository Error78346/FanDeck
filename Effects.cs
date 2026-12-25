namespace FanDeck;

/// <summary>Linear RGB colour, 0..1 per channel.</summary>
public struct Rgb
{
    public double R, G, B;
    public Rgb(double r, double g, double b) { R = r; G = g; B = b; }
    public static readonly Rgb Black = new(0, 0, 0);
    public byte R8 => (byte)Math.Round(Math.Clamp(R, 0, 1) * 255);
    public byte G8 => (byte)Math.Round(Math.Clamp(G, 0, 1) * 255);
    public byte B8 => (byte)Math.Round(Math.Clamp(B, 0, 1) * 255);
    public static Rgb operator *(Rgb c, double k) => new(c.R * k, c.G * k, c.B * k);
    public static Rgb operator +(Rgb a, Rgb b) => new(a.R + b.R, a.G + b.G, a.B + b.B);
    public static Rgb Lerp(Rgb a, Rgb b, double t) => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
    public static Rgb Max(Rgb a, Rgb b) => new(Math.Max(a.R, b.R), Math.Max(a.G, b.G), Math.Max(a.B, b.B));
    public string Hex => $"#{R8:x2}{G8:x2}{B8:x2}";

    public static Rgb FromHex(string? s)
    {
        if (string.IsNullOrEmpty(s)) return Black;
        s = s.TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v)) return Black;
        return new(((v >> 16) & 255) / 255.0, ((v >> 8) & 255) / 255.0, (v & 255) / 255.0);
    }

    public static Rgb Hsv(double h, double s = 1, double v = 1)
    {
        h = ((h % 1) + 1) % 1 * 6;
        int i = (int)h; double f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return i switch { 0 => new(v, t, p), 1 => new(q, v, p), 2 => new(p, v, t), 3 => new(p, q, v), 4 => new(t, p, v), _ => new(v, p, q) };
    }
}

public record EffectOption(string Key, string Label, double Min, double Max, double Default, double Step = 1);

/// <summary>What the UI needs to show an effect: name, how many colours, extra sliders.</summary>
public record EffectSpec(string Id, string Name, string Group, int Colors, EffectOption[] Options, string? Hint = null);

/// <summary>Everything one effect needs to draw one zone for one frame.</summary>
public sealed class EffectCtx
{
    public required Rgb[] Leds;
    public required LightEffect E;
    public required Dictionary<string, object> State;
    public required Random Rng;
    /// <summary>This zone's painted colours, and whether the port is set to reverse.</summary>
    public List<string?>? Paint;
    public bool Reversed;
    /// <summary>Speed-scaled time in "beats": 1.0 per second at speed 50.</summary>
    public double T;
    /// <summary>Speed-scaled seconds since last frame.</summary>
    public double Dt;
    public int N => Leds.Length;
    public double X(int i) => (i + 0.5) / N;

    public double Opt(string key, double def) => E.Options != null && E.Options.TryGetValue(key, out var v) ? v : def;

    /// <summary>The i-th user colour (cycling), or a random colour per slot when "random colours" is on.</summary>
    public Rgb Col(int i)
    {
        if (E.RandomColors) return Rgb.Hsv(Hash(i * 7919 + E.Id.GetHashCode()));
        var cs = E.Colors;
        if (cs == null || cs.Count == 0) return Rgb.Hsv(i * 0.13);
        return Rgb.FromHex(cs[((i % cs.Count) + cs.Count) % cs.Count]);
    }
    public int ColorCount => E.RandomColors ? 8 : Math.Max(1, E.Colors?.Count ?? 1);

    /// <summary>Smooth gradient through all user colours, wrapping, p in [0,1).</summary>
    public Rgb Palette(double p)
    {
        int n = ColorCount;
        p = ((p % 1) + 1) % 1 * n;
        int a = (int)p;
        return Rgb.Lerp(Col(a), Col(a + 1), p - a);
    }

    public T0 Get<T0>(string key, Func<T0> make) where T0 : notnull
    {
        if (!State.TryGetValue(key, out var o) || o is not T0 v) { v = make(); State[key] = v; }
        return v;
    }

    public static double Hash(int n) { unchecked { uint x = (uint)n * 2654435761u; x ^= x >> 13; x *= 0x5bd1e995; x ^= x >> 15; return (x & 0xFFFFFF) / (double)0x1000000; } }
    public static double Tri(double t) { t = ((t % 1) + 1) % 1; return t < 0.5 ? t * 2 : 2 - t * 2; }
    public static double Smooth(double t) => t * t * (3 - 2 * t);
    public void Fill(Rgb c) { for (int i = 0; i < N; i++) Leds[i] = c; }
}

/// <summary>
/// Software effects, named after the OpenRGB Effects plugin's so profiles import one-to-one.
/// Each runs per zone on a 1-D strip (2-D effects are sampled along the strip).
/// </summary>
public static class Effects
{
    static EffectOption O(string k, string l, double min, double max, double def, double step = 1) => new(k, l, min, max, def, step);

    /// <summary>
    /// The "Paint" effect: the user's per-LED colours, optionally moving. "motion" picks the movement;
    /// "ring" splits the port into rings (fans) of that many LEDs which each move on their own.
    /// </summary>
    static void Painted(EffectCtx c)
    {
        int n = c.N, motion = (int)c.Opt("motion", 0), ring = (int)c.Opt("ring", 0);
        int size = ring > 1 && ring < n ? ring : n;
        double t = c.T;
        Rgb Src(int led) => Rgb.FromHex(c.Paint != null && led < c.Paint.Count ? c.Paint[led] : null);

        for (int led = 0; led < n; led++)
        {
            int start = led / size * size, len = Math.Min(size, n - start), pos = led - start;
            // The painted colour at a fractional position in this ring, so movement is smooth.
            Rgb At(double p)
            {
                p = ((p % len) + len) % len;
                int a = (int)p;
                return Rgb.Lerp(Src(start + a % len), Src(start + (a + 1) % len), p - a);
            }

            var col = Src(led);
            switch (motion)
            {
                case 1: col = At(pos - t * 8); break;                                   // circle
                case 2: col = At(pos + t * 8); break;                                   // circle, other way
                case 3: col = At(pos - EffectCtx.Tri(t * 4 / len) * len); break;        // swing back and forth
                case 4: col *= 0.5 - 0.5 * Math.Cos(t * Math.PI); break;                // fade in and out
                case 5: if (((t % 1) + 1) % 1 >= 0.5) col = Rgb.Black; break;           // blink
                case 6: col *= 0.55 + 0.45 * Math.Cos(2 * Math.PI * (pos / 8.0 - t)); break; // wave
                case 7:                                                                 // twinkle
                {
                    double v = EffectCtx.Tri(t * 0.5 + EffectCtx.Hash(led * 131 + 7));
                    col *= 0.15 + 0.85 * v * v * v;
                    break;
                }
                case 8:                                                                 // wipe on, wipe off
                {
                    double head = (t * 8) % (2 * len);
                    if (!(head < len ? pos <= head : pos > head - len)) col = Rgb.Black;
                    break;
                }
                case 9: if (((pos - (long)Math.Floor(t * 6)) % 3 + 3) % 3 != 0) col = Rgb.Black; break; // chase
                case 10:                                                                // cycle the painted colours
                {
                    var used = Enumerable.Range(start, len)
                        .Select(k => c.Paint != null && k < c.Paint.Count ? c.Paint[k] : null)
                        .Where(h => h != null).Distinct().ToList();
                    if (used.Count == 0) break;
                    double p = (t * 0.5 % used.Count + used.Count) % used.Count;
                    int a = (int)p;
                    col = Rgb.Lerp(Rgb.FromHex(used[a % used.Count]), Rgb.FromHex(used[(a + 1) % used.Count]), p - a);
                    break;
                }
            }
            // Positions are physical, so undo the port's "reverse" that is applied afterwards.
            c.Leds[c.Reversed ? n - 1 - led : led] = col;
        }
    }

    public static readonly EffectSpec[] Specs =
    {
        new("Paint", "Custom (paint each LED)", "Static", 0, Array.Empty<EffectOption>(), "Give every LED its own colour"),
        new("Fill", "Fill", "Static", 1, Array.Empty<EffectOption>(), "One solid colour"),
        new("Breathing", "Breathing", "Basic", 2, Array.Empty<EffectOption>(), "Fades in and out, next colour each breath"),
        new("SpectrumCycling", "Spectrum cycling", "Basic", 0, Array.Empty<EffectOption>(), "Whole zone slowly cycles the rainbow"),
        new("Sequence", "Sequence", "Basic", 3, Array.Empty<EffectOption>(), "Smoothly fades through your colours"),
        new("SmoothBlink", "Smooth blink", "Basic", 2, Array.Empty<EffectOption>()),
        new("CustomBlink", "Custom blink", "Basic", 3, Array.Empty<EffectOption>()),
        new("Lightning", "Lightning", "Basic", 1, new[] { O("rate", "Strikes", 1, 20, 6) }),
        new("Sunrise", "Sunrise", "Basic", 0, Array.Empty<EffectOption>()),

        new("RainbowWave", "Rainbow wave", "Waves", 0, new[] { O("width", "Rainbows across zone", 0.25, 4, 1, 0.25) }),
        new("GradientWave", "Gradient wave", "Waves", 2, new[] { O("spread", "Waves across zone", 0.25, 4, 1, 0.25) }),
        new("CustomGradientWave", "Custom gradient wave", "Waves", 6, new[] { O("spread", "Gradients across zone", 0.25, 4, 1, 0.25), O("reverse", "Reverse", 0, 1, 0) }),
        new("Wavy", "Wavy", "Waves", 2, new[] { O("waves", "Waves", 1, 10, 2) }),
        new("RotatingRainbow", "Rotating rainbow", "Waves", 0, Array.Empty<EffectOption>()),
        new("DoubleRotatingRainbow", "Double rotating rainbow", "Waves", 0, Array.Empty<EffectOption>()),
        new("RadialRainbow", "Radial rainbow", "Waves", 0, new[] { O("width", "Rings", 0.5, 6, 2, 0.5) }),
        new("ColorWheel", "Colour wheel", "Waves", 0, Array.Empty<EffectOption>()),
        new("Spiral", "Spiral", "Waves", 0, Array.Empty<EffectOption>()),
        new("Hypnotoad", "Hypnotoad", "Waves", 0, new[] { O("bands", "Bands", 1, 8, 3) }),
        new("FractalMotion", "Fractal motion", "Waves", 2, Array.Empty<EffectOption>()),
        new("NoiseMap", "Noise map", "Waves", 0, new[] { O("scale", "Detail", 1, 10, 3) }),
        new("MovingPanes", "Moving panes", "Waves", 2, new[] { O("panes", "Panes", 2, 12, 4) }),

        new("Visor", "Visor", "Motion", 2, new[] { O("width", "Beam width", 5, 50, 15) }),
        new("Comet", "Comet", "Motion", 1, new[] { O("tail", "Tail length", 5, 80, 30) }),
        new("Marquee", "Marquee", "Motion", 1, new[] { O("size", "Lit LEDs", 1, 8, 2), O("spacing", "Spacing", 2, 16, 4) }),
        new("CustomMarquee", "Custom marquee", "Motion", 3, new[] { O("size", "LEDs per colour", 1, 10, 3) }),
        new("MotionPoint", "Motion point", "Motion", 1, Array.Empty<EffectOption>()),
        new("MotionPoints", "Motion points", "Motion", 0, new[] { O("count", "Points", 1, 10, 4) }),
        new("CrossingBeams", "Crossing beams", "Motion", 2, Array.Empty<EffectOption>()),
        new("BouncingBall", "Bouncing ball", "Motion", 3, new[] { O("count", "Balls", 1, 5, 2) }),
        new("ZigZag", "Zig zag", "Motion", 0, Array.Empty<EffectOption>()),
        new("Stack", "Stack", "Motion", 3, Array.Empty<EffectOption>()),
        new("Swap", "Swap", "Motion", 2, Array.Empty<EffectOption>()),

        new("Rain", "Rain", "Particles", 0, new[] { O("drops", "Drops", 1, 20, 6) }),
        new("StarryNight", "Starry night", "Particles", 3, new[] { O("stars", "Stars", 1, 30, 8) }),
        new("Bubbles", "Bubbles", "Particles", 0, new[] { O("count", "Bubbles", 1, 10, 3) }),
        new("Bloom", "Bloom", "Particles", 0, Array.Empty<EffectOption>()),
        new("Mosaic", "Mosaic", "Particles", 0, new[] { O("tile", "Tile size", 1, 10, 3) }),
        new("BreathingCircle", "Breathing circle", "Particles", 2, Array.Empty<EffectOption>()),

        new("Clock", "Clock", "Other", 3, Array.Empty<EffectOption>(), "Hour, minute and second as dots along the strip"),
    };

    /// <summary>Plugin effects FanDeck can't do from a background service.</summary>
    public static readonly string[] NotAvailable =
        { "Ambient", "AudioBubbles", "AudioParty", "AudioSine", "AudioStar", "AudioSync", "AudioVisualizer", "SwirlCirclesAudio", "GifPlayer", "Shaders", "Layers", "Mask" };

    public static bool Known(string id) => Specs.Any(s => s.Id == id);

    public static void Render(EffectCtx c)
    {
        int n = c.N; if (n == 0) return;
        double T = c.T;
        switch (c.E.Effect)
        {
            case "Fill": c.Fill(c.Col(0)); break;

            case "Paint":
                Painted(c);
                break;

            case "Breathing":
            {
                double cyc = T / 2.5; int k = (int)Math.Floor(cyc);
                c.Fill(c.Col(k) * ((1 - Math.Cos(2 * Math.PI * cyc)) / 2));
                break;
            }
            case "SpectrumCycling": c.Fill(Rgb.Hsv(T * 0.08)); break;
            case "Sequence":
            {
                double s = T * 0.4; int k = (int)Math.Floor(s);
                c.Fill(Rgb.Lerp(c.Col(k), c.Col(k + 1), EffectCtx.Smooth(s - k)));
                break;
            }
            case "SmoothBlink":
            {
                double v = Math.Max(0, Math.Sin(2 * Math.PI * T * 0.5)); v *= v;
                c.Fill(Rgb.Lerp(c.Col(1), c.Col(0), v));
                break;
            }
            case "CustomBlink":
            {
                int k = (int)Math.Floor(T * 2);
                c.Fill(k % 2 == 0 ? c.Col(k / 2) : Rgb.Black);
                break;
            }
            case "Lightning":
            {
                var lvl = c.Get("lvl", () => new double[1]);
                if (c.Rng.NextDouble() < c.Opt("rate", 6) * c.Dt * 0.25) lvl[0] = 1;
                lvl[0] *= Math.Exp(-c.Dt * 5);
                c.Fill(c.Col(0) * lvl[0]);
                break;
            }
            case "Sunrise":
            {
                double p = EffectCtx.Tri(T * 0.03);
                for (int i = 0; i < n; i++)
                {
                    double d = Math.Abs(c.X(i) - 0.5) * 2, v = Math.Clamp(p * 1.6 - d * 0.6, 0, 1);
                    c.Leds[i] = v < 0.33 ? Rgb.Lerp(Rgb.Black, new(0.6, 0.05, 0), v / 0.33)
                        : v < 0.66 ? Rgb.Lerp(new(0.6, 0.05, 0), new(1, 0.55, 0.05), (v - 0.33) / 0.33)
                        : Rgb.Lerp(new(1, 0.55, 0.05), new(1, 0.95, 0.8), (v - 0.66) / 0.34);
                }
                break;
            }

            case "RainbowWave":
                for (int i = 0; i < n; i++) c.Leds[i] = Rgb.Hsv(c.X(i) * c.Opt("width", 1) - T * 0.2);
                break;
            case "GradientWave":
                for (int i = 0; i < n; i++)
                    c.Leds[i] = Rgb.Lerp(c.Col(0), c.Col(1), 0.5 + 0.5 * Math.Sin(2 * Math.PI * (c.X(i) * c.Opt("spread", 1) - T * 0.25)));
                break;
            case "CustomGradientWave":
            {
                double dir = c.Opt("reverse", 0) >= 0.5 ? -1 : 1;
                for (int i = 0; i < n; i++) c.Leds[i] = c.Palette(c.X(i) * c.Opt("spread", 1) - dir * T * 0.15);
                break;
            }
            case "Wavy":
            {
                double w = c.Opt("waves", 2), osc = Math.Sin(2 * Math.PI * T * 0.4);
                for (int i = 0; i < n; i++)
                {
                    double v = Math.Sin(2 * Math.PI * c.X(i) * w) * osc;
                    c.Leds[i] = v >= 0 ? c.Col(0) * v : c.Col(1) * -v;
                }
                break;
            }
            case "RotatingRainbow":
            {
                double k = Math.Cos(T * 0.4);
                for (int i = 0; i < n; i++) c.Leds[i] = Rgb.Hsv((c.X(i) - 0.5) * k + T * 0.1);
                break;
            }
            case "DoubleRotatingRainbow":
            {
                double k = Math.Cos(T * 0.4);
                for (int i = 0; i < n; i++)
                    c.Leds[i] = Rgb.Lerp(Rgb.Hsv((c.X(i) - 0.5) * k + T * 0.1), Rgb.Hsv(-(c.X(i) - 0.5) * k + T * 0.1 + 0.5), 0.5) * 1.4;
                break;
            }
            case "RadialRainbow":
                for (int i = 0; i < n; i++) c.Leds[i] = Rgb.Hsv(Math.Abs(c.X(i) - 0.5) * c.Opt("width", 2) - T * 0.2);
                break;
            case "ColorWheel":
                for (int i = 0; i < n; i++) c.Leds[i] = Rgb.Hsv(c.X(i) + T * 0.1);
                break;
            case "Spiral":
                for (int i = 0; i < n; i++)
                {
                    double x = c.X(i) - 0.5;
                    c.Leds[i] = Rgb.Hsv(Math.Abs(x) * 3 + (x < 0 ? 0.25 : 0) - T * 0.2);
                }
                break;
            case "Hypnotoad":
                for (int i = 0; i < n; i++)
                {
                    double d = Math.Abs(c.X(i) - 0.5);
                    double band = 0.5 + 0.5 * Math.Cos(2 * Math.PI * (d * c.Opt("bands", 3) - T * 0.5));
                    c.Leds[i] = Rgb.Hsv(T * 0.05 + d) * band;
                }
                break;
            case "FractalMotion":
                for (int i = 0; i < n; i++)
                {
                    double x = c.X(i);
                    double v = 0.5 + 0.25 * Math.Sin(2 * Math.PI * (x * 3 + T * 0.3)) + 0.25 * Math.Sin(2 * Math.PI * (x * 5.3 - T * 0.17));
                    c.Leds[i] = Rgb.Lerp(c.Col(0), c.Col(1), Math.Clamp(v, 0, 1));
                }
                break;
            case "NoiseMap":
            {
                double sc = c.Opt("scale", 3);
                for (int i = 0; i < n; i++) c.Leds[i] = Rgb.Hsv(Noise(c.X(i) * sc + T * 0.15, 11) * 1.5 + T * 0.02);
                break;
            }
            case "MovingPanes":
            {
                double panes = c.Opt("panes", 4);
                for (int i = 0; i < n; i++)
                {
                    double x = c.X(i), dir = x < 0.5 ? 1 : -1;
                    int k = (int)Math.Floor(x * panes + dir * T * 0.5);
                    c.Leds[i] = (k & 1) == 0 ? c.Col(0) : c.Col(1);
                }
                break;
            }

            case "Visor":
            {
                double ph = T * 0.35, p = EffectCtx.Tri(ph), w = c.Opt("width", 15) / 100.0;
                var col = (((ph % 1) + 1) % 1) < 0.5 ? c.Col(0) : c.Col(1);
                for (int i = 0; i < n; i++) { double d = (c.X(i) - p) / w; c.Leds[i] = col * Math.Exp(-d * d); }
                break;
            }
            case "Comet":
            {
                double head = ((T * 0.3) % 1 + 1) % 1, tail = c.Opt("tail", 30) / 100.0;
                for (int i = 0; i < n; i++)
                {
                    double d = ((head - c.X(i)) % 1 + 1) % 1;
                    var col = c.E.RandomColors ? Rgb.Hsv(T * 0.05 + d) : c.Col(0);
                    c.Leds[i] = d < tail ? col * Math.Pow(1 - d / tail, 2) : Rgb.Black;
                }
                break;
            }
            case "Marquee":
            {
                int size = (int)c.Opt("size", 2), sp = Math.Max(size + 1, (int)c.Opt("spacing", 4)), off = (int)Math.Floor(T * 6);
                for (int i = 0; i < n; i++)
                    c.Leds[i] = (((i + off) % sp) + sp) % sp < size ? (c.E.RandomColors ? Rgb.Hsv(T * 0.05) : c.Col(0)) : Rgb.Black;
                break;
            }
            case "CustomMarquee":
            {
                int size = Math.Max(1, (int)c.Opt("size", 3)), off = (int)Math.Floor(T * 6);
                for (int i = 0; i < n; i++) c.Leds[i] = c.Col((int)Math.Floor((i + off) / (double)size));
                break;
            }
            case "MotionPoint":
            {
                double p = EffectCtx.Tri(T * 0.3);
                for (int i = 0; i < n; i++) { double d = (c.X(i) - p) * n / 1.5; c.Leds[i] = c.Col(0) * Math.Exp(-d * d); }
                break;
            }
            case "MotionPoints":
            {
                int k = (int)c.Opt("count", 4);
                c.Fill(Rgb.Black);
                for (int j = 0; j < k; j++)
                {
                    double p = EffectCtx.Tri(T * (0.15 + 0.3 * EffectCtx.Hash(j * 31 + 1)) + EffectCtx.Hash(j * 17 + 5));
                    var col = Rgb.Hsv(EffectCtx.Hash(j * 101 + 7) + T * 0.02);
                    for (int i = 0; i < n; i++) { double d = (c.X(i) - p) * n / 1.2; c.Leds[i] = Rgb.Max(c.Leds[i], col * Math.Exp(-d * d)); }
                }
                break;
            }
            case "CrossingBeams":
            {
                double p = EffectCtx.Tri(T * 0.3);
                for (int i = 0; i < n; i++)
                {
                    double d1 = (c.X(i) - p) * 6, d2 = (c.X(i) - (1 - p)) * 6;
                    c.Leds[i] = c.Col(0) * Math.Exp(-d1 * d1) + c.Col(1) * Math.Exp(-d2 * d2);
                }
                break;
            }
            case "BouncingBall":
            {
                int k = (int)c.Opt("count", 2);
                c.Fill(Rgb.Black);
                for (int j = 0; j < k; j++)
                {
                    double ph = ((T * (0.45 + 0.1 * j) + j * 0.37) % 1 + 1) % 1;
                    double h = 1 - Math.Pow(2 * ph - 1, 2); // parabola: floor at 0, peak at 1
                    for (int i = 0; i < n; i++) { double d = (c.X(i) - h) * n / 1.5; c.Leds[i] = Rgb.Max(c.Leds[i], c.Col(j) * Math.Exp(-d * d)); }
                }
                break;
            }
            case "ZigZag":
            {
                double p = EffectCtx.Tri(T * 0.25);
                for (int i = 0; i < n; i++)
                {
                    double d = Math.Abs(c.X(i) - p);
                    c.Leds[i] = d < 0.3 ? Rgb.Hsv(T * 0.1 + d) * Math.Pow(1 - d / 0.3, 2) : Rgb.Black;
                }
                break;
            }
            case "Stack":
            {
                var s = c.Get("stack", () => new double[3]); // [stacked, falling pos, round]
                s[1] += c.Dt * n * 0.8;
                int top = n - 1 - (int)s[0];
                if (s[1] >= top) { s[0]++; s[1] = 0; if (s[0] >= n) { s[0] = 0; s[2]++; } }
                var col = c.Col((int)s[2]);
                for (int i = 0; i < n; i++) c.Leds[i] = i > n - 1 - (int)s[0] ? col : Rgb.Black;
                int f = (int)s[1]; if (f >= 0 && f < n) c.Leds[f] = col;
                break;
            }
            case "Swap":
            {
                double s = T * 0.25; int k = (int)Math.Floor(s); double p = s - k;
                for (int i = 0; i < n; i++) c.Leds[i] = c.X(i) < p ? c.Col(k + 1) : c.Col(k);
                break;
            }

            case "Rain":
            {
                var drops = c.Get("drops", () => new List<double[]>()); // [pos, speed, hue]
                if (drops.Count < c.Opt("drops", 6) && c.Rng.NextDouble() < c.Dt * 2)
                    drops.Add(new[] { 0.0, 0.4 + c.Rng.NextDouble() * 0.6, c.Rng.NextDouble() });
                c.Fill(Rgb.Black);
                foreach (var d in drops)
                {
                    d[0] += d[1] * c.Dt * 0.6;
                    for (int i = 0; i < n; i++)
                    {
                        double back = d[0] - c.X(i);
                        if (back >= 0 && back < 0.15) c.Leds[i] = Rgb.Max(c.Leds[i], Rgb.Hsv(d[2]) * (1 - back / 0.15));
                    }
                }
                drops.RemoveAll(d => d[0] > 1.15);
                break;
            }
            case "StarryNight":
            {
                var st = c.Get("stars", () => new double[n * 2]); // [life, colour idx] per LED
                if (st.Length != n * 2) { st = new double[n * 2]; c.State["stars"] = st; }
                int lit = 0; for (int i = 0; i < n; i++) if (st[i * 2] > 0) lit++;
                if (lit < c.Opt("stars", 8) && c.Rng.NextDouble() < c.Dt * 4)
                {
                    int i = c.Rng.Next(n); if (st[i * 2] <= 0) { st[i * 2] = 1e-6; st[i * 2 + 1] = c.Rng.Next(16); }
                }
                for (int i = 0; i < n; i++)
                {
                    ref double life = ref st[i * 2];
                    if (life > 0) { life += c.Dt * 0.5; if (life >= 1) life = 0; }
                    c.Leds[i] = life > 0 ? c.Col((int)st[i * 2 + 1]) * Math.Sin(Math.PI * life) : Rgb.Black;
                }
                break;
            }
            case "Bubbles":
            case "Bloom":
            {
                bool bloom = c.E.Effect == "Bloom";
                var bs = c.Get("bubbles", () => new List<double[]>()); // [centre, radius, hue]
                if (bs.Count < (bloom ? 4 : c.Opt("count", 3)) && c.Rng.NextDouble() < c.Dt * 1.5)
                    bs.Add(new[] { c.Rng.NextDouble(), 0.0, c.Rng.NextDouble() });
                c.Fill(Rgb.Black);
                foreach (var b in bs)
                {
                    b[1] += c.Dt * 0.25;
                    double fade = Math.Max(0, 1 - b[1] / 0.6);
                    for (int i = 0; i < n; i++)
                    {
                        double d = Math.Abs(c.X(i) - b[0]);
                        double v = bloom ? (d < b[1] ? 1 - d / Math.Max(b[1], 1e-3) : 0) : Math.Exp(-Math.Pow((d - b[1]) / 0.04, 2));
                        c.Leds[i] = Rgb.Max(c.Leds[i], Rgb.Hsv(b[2]) * (v * fade));
                    }
                }
                bs.RemoveAll(b => b[1] > 0.6);
                break;
            }
            case "Mosaic":
            {
                int tile = Math.Max(1, (int)c.Opt("tile", 3)), tiles = (n + tile - 1) / tile;
                var m = c.Get("mosaic", () => new double[tiles * 3]); // [from hue, to hue, progress]
                if (m.Length != tiles * 3) { m = new double[tiles * 3]; c.State["mosaic"] = m; }
                for (int t = 0; t < tiles; t++)
                {
                    if (m[t * 3 + 2] >= 1 && c.Rng.NextDouble() < c.Dt * 0.6) { m[t * 3] = m[t * 3 + 1]; m[t * 3 + 1] = c.Rng.NextDouble(); m[t * 3 + 2] = 0; }
                    m[t * 3 + 2] = Math.Min(1, m[t * 3 + 2] + c.Dt);
                }
                for (int i = 0; i < n; i++)
                {
                    int t = i / tile;
                    c.Leds[i] = Rgb.Lerp(Rgb.Hsv(m[t * 3]), Rgb.Hsv(m[t * 3 + 1]), m[t * 3 + 2]);
                }
                break;
            }
            case "BreathingCircle":
            {
                double cyc = T * 0.3; int k = (int)Math.Floor(cyc);
                double r = 0.5 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * cyc));
                for (int i = 0; i < n; i++)
                {
                    double d = Math.Abs(c.X(i) - 0.5) - r;
                    c.Leds[i] = c.Col(k) * Math.Exp(-d * d / 0.01);
                }
                break;
            }
            case "Clock":
            {
                var now = DateTime.Now;
                double[] pos = { (now.Hour % 12 + now.Minute / 60.0) / 12, (now.Minute + now.Second / 60.0) / 60, (now.Second + now.Millisecond / 1000.0) / 60 };
                c.Fill(Rgb.Black);
                for (int j = 0; j < 3; j++)
                    for (int i = 0; i < n; i++) { double d = (c.X(i) - pos[j]) * n; c.Leds[i] = Rgb.Max(c.Leds[i], c.Col(j) * Math.Exp(-d * d)); }
                break;
            }
            default: c.Fill(Rgb.Black); break;
        }
    }

    /// <summary>Smooth 1-D value noise in [0,1].</summary>
    static double Noise(double x, int seed)
    {
        int i = (int)Math.Floor(x); double f = x - i;
        double a = EffectCtx.Hash(i * 374761393 + seed), b = EffectCtx.Hash((i + 1) * 374761393 + seed);
        return a + (b - a) * EffectCtx.Smooth(f);
    }
}
