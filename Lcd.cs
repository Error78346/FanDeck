using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace FanDeck;

/// <summary>One number the cooler screen can show.</summary>
public record LcdReading(string Id, string Label, string Unit, float? Value, float Max);

/// <summary>The pictures themes use. All file names are ours: nothing from outside is ever a path.</summary>
public static class LcdAssets
{
    const int MaxImageBytes = 8 * 1024 * 1024, MaxFrames = 120;
    static readonly List<byte[]> Incoming = new();

    public static string Folder => Path.Combine(AppConfig.FolderPath, "lcd");

    /// <summary>A stored asset's full path; only the file name of what we're given is used.</summary>
    public static string At(string name) => Path.Combine(Folder, Path.GetFileName(name));

    public static string NewName(string kind, string ext) => $"{kind}-{Guid.NewGuid().ToString("N")[..10]}.{ext}";

    public static string? SaveImage(string base64, bool mask, LcdConfig cfg)
    {
        if (base64.Length > MaxImageBytes * 4L / 3 + 16) return null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            string ext;
            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms))
                ext = img.RawFormat.Guid == ImageFormat.Gif.Guid ? "gif" : "img";
            Directory.CreateDirectory(Folder);
            Prune(cfg);
            var name = NewName(mask ? "mask" : "background", ext);
            File.WriteAllBytes(At(name), bytes);
            return name;
        }
        catch { return null; }
    }

    /// <summary>Video arrives from the window frame by frame (the browser can decode it, we can't). Returns the name once complete.</summary>
    public static string? AddFrame(int index, int total, int delayMs, string base64, LcdConfig cfg)
    {
        try
        {
            if (index == 0) Incoming.Clear();
            if (total is < 1 or > MaxFrames || index != Incoming.Count || base64.Length > 700_000) return null;
            Incoming.Add(Convert.FromBase64String(base64));
            if (Incoming.Count < total) return null;
            Prune(cfg);
            var name = NewName("video", "seq");
            Directory.CreateDirectory(At(name));
            for (int i = 0; i < Incoming.Count; i++) File.WriteAllBytes(Path.Combine(At(name), $"{i:000}.jpg"), Incoming[i]);
            File.WriteAllText(Path.Combine(At(name), "delay.txt"), Math.Clamp(delayMs, 40, 1000).ToString());
            Incoming.Clear();
            return name;
        }
        catch { Incoming.Clear(); return null; }
    }

    /// <summary>Delete pictures no theme uses any more.</summary>
    static void Prune(LcdConfig cfg)
    {
        try
        {
            var used = cfg.Themes.SelectMany(t => new[] { t.Image, t.Mask }).Where(n => n != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(Folder)) if (!used.Contains(Path.GetFileName(f))) File.Delete(f);
            foreach (var d in Directory.GetDirectories(Folder)) if (!used.Contains(Path.GetFileName(d))) Directory.Delete(d, true);
        }
        catch { }
    }

    /// <summary>The first frame of a background, small enough to send to the window for cropping.</summary>
    public static (string Data, int Width, int Height)? Source(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        try
        {
            var path = At(name);
            if (Directory.Exists(path)) path = Path.Combine(path, "000.jpg");
            using var ms = new MemoryStream(File.ReadAllBytes(path));
            using var img = Image.FromStream(ms);
            double k = Math.Min(1, 1000.0 / Math.Max(img.Width, img.Height));
            using var small = new Bitmap(img, Math.Max(1, (int)(img.Width * k)), Math.Max(1, (int)(img.Height * k)));
            using var output = new MemoryStream();
            small.Save(output, ImageFormat.Jpeg);
            return ("data:image/jpeg;base64," + Convert.ToBase64String(output.ToArray()), img.Width, img.Height);
        }
        catch { return null; }
    }
}

/// <summary>Draws the cooler screen and keeps it fed: the panel drops to its logo if frames stop.</summary>
public sealed class LcdEngine : IDisposable
{
    const int MaxFrames = 90;

    readonly Func<LcdConfig> _cfg;
    readonly Func<List<LcdReading>> _readings;
    readonly Func<bool> _watched;
    readonly Action<string, int, int, Dictionary<string, float[]>> _preview;
    readonly AutoResetEvent _wake = new(false);
    readonly LcdPanel _panel = new();
    readonly Thread _thread;
    volatile bool _stop, _reinit;

    // Background picture, scaled once per image and canvas size.
    readonly List<(Bitmap Image, int Ms)> _bg = new();
    string _bgKey = "";
    int _bgFrame;
    DateTime _bgDue;

    public string Status { get; private set; } = "starting";
    public bool Connected { get; private set; }
    public bool TrccRunning { get; private set; }
    public int Width => _panel.Width;
    public int Height => _panel.Height;
    public int Pm => _panel.Pm;
    public int Sub => _panel.Sub;

    public LcdEngine(Func<LcdConfig> cfg, Func<List<LcdReading>> readings, Func<bool> watched,
        Action<string, int, int, Dictionary<string, float[]>> preview)
    {
        _cfg = cfg; _readings = readings; _watched = watched; _preview = preview;
        _thread = new Thread(Run) { IsBackground = true, Name = "FanDeck screen" };
    }

    public void Start() => _thread.Start();

    /// <summary>Back from sleep/hibernation: the screen lost power, so open it again.</summary>
    public void Reinit() => _reinit = true;

    /// <summary>Something changed: draw it now rather than on the next beat.</summary>
    public void Poke() { _resend = true; _wake.Set(); }
    volatile bool _resend;

    public static string[] Fonts()
    {
        try { using var installed = new InstalledFontCollection(); return installed.Families.Select(f => f.Name).ToArray(); }
        catch { return new[] { "Segoe UI" }; }
    }

    void Run()
    {
        var lastOpen = DateTime.MinValue;
        var lastPreview = "";
        var lastPreviewAt = DateTime.MinValue;
        while (!_stop)
        {
            int wait = 500;
            try
            {
                var c = _cfg();
                if (_reinit) { _reinit = false; _panel.Close(); Thread.Sleep(2000); lastOpen = DateTime.MinValue; }

                if (!c.Enabled) { _panel.Close(); Connected = false; Status = "off"; }
                else if (!_panel.IsOpen && DateTime.UtcNow - lastOpen > TimeSpan.FromSeconds(3))
                {
                    lastOpen = DateTime.UtcNow;
                    TrccRunning = Process.GetProcesses().Any(p => p.ProcessName is "TRCC" or "USBLCD" or "USBLCDNEW");
                    if (!_panel.Open()) { Connected = false; Status = _panel.Error ?? "not connected"; }
                    else TrccRunning = false;
                }

                if (c.Active is { } theme && (_panel.IsOpen || _watched()))
                {
                    int w = _panel.Width > 0 ? _panel.Width : 854, h = _panel.Height > 0 ? _panel.Height : 480;
                    using var frame = Render(c, theme, w, h, out int? animationMs, out var boxes);
                    if (animationMs is int ms) wait = ms;

                    // The window gets the upright picture, only when it differs, a few times a second at most.
                    if (_watched() && (_resend || DateTime.UtcNow - lastPreviewAt > TimeSpan.FromMilliseconds(400)))
                    {
                        using var out_ = new MemoryStream();
                        frame.Save(out_, ImageFormat.Jpeg);
                        var data = "data:image/jpeg;base64," + Convert.ToBase64String(out_.ToArray());
                        if (_resend || data != lastPreview || DateTime.UtcNow - lastPreviewAt > TimeSpan.FromSeconds(3))
                        {
                            _resend = false;
                            lastPreview = data; lastPreviewAt = DateTime.UtcNow;
                            _preview(data, frame.Width, frame.Height, boxes);
                        }
                    }
                    if (_panel.IsOpen)
                    {
                        // Rotation is for how the cooler is mounted, so the preview stays upright.
                        frame.RotateFlip(c.Rotate switch { 90 => RotateFlipType.Rotate90FlipNone, 180 => RotateFlipType.Rotate180FlipNone, 270 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone });
                        if (_panel.Send(frame)) { Connected = true; Status = "running"; }
                        else { Connected = false; Status = "reconnecting"; _panel.Close(); }
                    }
                }
            }
            catch (Exception ex) { Connected = false; Status = "error: " + ex.Message; _panel.Close(); wait = 1000; }
            _wake.WaitOne(wait);
        }
    }

    // --- drawing -------------------------------------------------------------------

    static Color Hex(string? s, Color fallback)
    {
        try { return string.IsNullOrEmpty(s) ? fallback : ColorTranslator.FromHtml(s); }
        catch { return fallback; }
    }

    Bitmap Render(LcdConfig c, LcdTheme theme, int panelW, int panelH, out int? animationMs, out Dictionary<string, float[]> boxes)
    {
        bool sideways = c.Rotate is 90 or 270;
        int w = sideways ? panelH : panelW, h = sideways ? panelW : panelH;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Hex(theme.Background, Color.Black));
        animationMs = DrawBackground(g, theme, w, h);

        // A theme designed for another size is scaled to fit, centred.
        float k = Math.Min(w / (float)Math.Max(1, theme.Width), h / (float)Math.Max(1, theme.Height));
        float ox = (w - theme.Width * k) / 2, oy = (h - theme.Height * k) / 2;
        g.TranslateTransform(ox, oy);
        g.ScaleTransform(k, k);

        if (theme.MaskOn && Mask(theme.Mask) is { } mask)
            g.DrawImage(mask, (float)theme.MaskX - mask.Width / 2f, (float)theme.MaskY - mask.Height / 2f, mask.Width, mask.Height);

        boxes = new();
        var readings = _readings().ToDictionary(r => r.Id);
        foreach (var e in theme.Elements)
        {
            var size = DrawElement(g, c, theme, e, readings);
            boxes[e.Id] = new[] { (ox + (float)(e.X - size.Width / 2) * k) / w, (oy + (float)(e.Y - size.Height / 2) * k) / h, size.Width * k / w, size.Height * k / h };
        }

        g.ResetTransform();
        if (c.Brightness < 100)
        {
            using var shade = new SolidBrush(Color.FromArgb((int)(255 * (100 - Math.Clamp(c.Brightness, 0, 100)) / 100), Color.Black));
            g.FillRectangle(shade, 0, 0, w, h);
        }
        return bmp;
    }

    static string Number(LcdReading? r) => r?.Value is float v ? Math.Round(v).ToString("0") : "–";

    static string Time(string? format, string fallback)
    {
        var f = string.IsNullOrWhiteSpace(format) ? fallback : format;
        bool upper = f == "DDD";
        try
        {
            var text = DateTime.Now.ToString(upper ? "ddd" : f, CultureInfo.InvariantCulture);
            return upper ? text.ToUpperInvariant() : text;
        }
        catch (FormatException) { return "?"; }
    }

    static SizeF DrawElement(Graphics g, LcdConfig c, LcdTheme theme, LcdElement e, Dictionary<string, LcdReading> readings)
    {
        var color = Hex(e.Color, Color.White);
        float x = (float)e.X, y = (float)e.Y, size = (float)Math.Clamp(e.Size, 4, 2000);
        LcdReading? r = e.Sensor != null && readings.TryGetValue(e.Sensor, out var found) ? found : null;
        float part = r == null ? 0 : Math.Clamp((r.Value ?? 0) / r.Max, 0, 1);
        switch (e.Type)
        {
            case "gauge":
            {
                float stroke = Math.Max(4, size * 0.08f), d = size - stroke;
                using var track = new Pen(Color.FromArgb(70, color), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var fill = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(track, x - d / 2, y - d / 2, d, d, 135, 270);
                if (part > 0) g.DrawArc(fill, x - d / 2, y - d / 2, d, d, 135, 270 * part);
                return new SizeF(size, size);
            }
            case "bar":
            {
                float height = Math.Max(4, size / 14);
                using var back = new SolidBrush(Color.FromArgb(70, color));
                using var front = new SolidBrush(color);
                g.FillRectangle(back, x - size / 2, y - height / 2, size, height);
                g.FillRectangle(front, x - size / 2, y - height / 2, size * part, height);
                return new SizeF(size, height);
            }
        }

        var text = e.Type switch
        {
            "sensor" => Number(r) + (e.ShowUnit && r != null ? (r.Unit is "%" or "°C" or "MB" ? r.Unit : " " + r.Unit) : ""),
            "time" => Time(e.Format, "HH:mm"),
            "date" => Time(e.Format, "yyyy/MM/dd"),
            "weekday" => Time(e.Format, "DDD"),
            _ => e.Text ?? "",
        };
        if (text.Length == 0) return new SizeF(size, size);
        var style = (e.Bold ? FontStyle.Bold : 0) | (e.Italic ? FontStyle.Italic : 0);
        using var font = MakeFont(e.Font ?? c.DefaultFont, size, style);
        using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip };
        if (theme.Shadow)
        {
            using var shadow = new SolidBrush(Color.FromArgb(150, Color.Black));
            g.DrawString(text, font, shadow, x + 2, y + 2, format);
        }
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, x, y, format);
        return g.MeasureString(text, font, int.MaxValue, format);
    }

    static Font MakeFont(string family, float pixels, FontStyle style)
    {
        try { return new Font(family, pixels, style, GraphicsUnit.Pixel); }
        catch (ArgumentException) { return new Font("Segoe UI", pixels, style, GraphicsUnit.Pixel); } // the family lacks that style
    }

    // --- pictures ------------------------------------------------------------------

    Bitmap? _mask;
    string? _maskName;

    Bitmap? Mask(string? name)
    {
        if (name == _maskName) return _mask;
        _mask?.Dispose(); _mask = null; _maskName = name;
        if (string.IsNullOrEmpty(name)) return null;
        try
        {
            using var ms = new MemoryStream(File.ReadAllBytes(LcdAssets.At(name)));
            using var img = Image.FromStream(ms);
            _mask = new Bitmap(img);
        }
        catch { }
        return _mask;
    }

    int? DrawBackground(Graphics g, LcdTheme theme, int w, int h)
    {
        var key = $"{theme.Image}|{w}x{h}|{theme.CropX},{theme.CropY},{theme.CropW},{theme.CropH}|{theme.Dim}";
        if (key != _bgKey) LoadBackground(theme, w, h, key);
        if (_bg.Count == 0) return null;
        if (_bg.Count > 1 && DateTime.UtcNow >= _bgDue)
        {
            _bgFrame = (_bgFrame + 1) % _bg.Count;
            _bgDue = DateTime.UtcNow.AddMilliseconds(_bg[_bgFrame].Ms);
        }
        g.DrawImageUnscaled(_bg[_bgFrame % _bg.Count].Image, 0, 0);
        return _bg.Count > 1 ? Math.Clamp(_bg[_bgFrame % _bg.Count].Ms, 40, 500) : null;
    }

    /// <summary>The chosen part of the picture, scaled to the screen.</summary>
    static Bitmap Scale(Image src, LcdTheme t, int w, int h)
    {
        RectangleF from;
        if (t.CropW > 0 && t.CropH > 0)
            from = new RectangleF((float)t.CropX * src.Width, (float)t.CropY * src.Height, (float)t.CropW * src.Width, (float)t.CropH * src.Height);
        else
        {
            float k = Math.Max(w / (float)src.Width, h / (float)src.Height); // fill, cropping the overflow
            from = new RectangleF((src.Width - w / k) / 2, (src.Height - h / k) / 2, w / k, h / k);
        }
        var scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(scaled);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // Place the whole picture so that "from" lands on the screen. Where the crop reaches past the
        // picture (zoomed out) nothing is drawn, and the theme's background colour shows through.
        float sx = w / from.Width, sy = h / from.Height;
        var to = Rectangle.Round(new RectangleF(-from.X * sx, -from.Y * sy, src.Width * sx, src.Height * sy));
        using var edges = new ImageAttributes();
        edges.SetWrapMode(WrapMode.TileFlipXY); // no faded border
        // Darken (or, below zero, lighten) the picture only: the background colour stays as picked.
        float d = (float)Math.Clamp(t.Dim / 100, -1, 1), keep = 1 - Math.Abs(d), lift = Math.Max(0, -d);
        edges.SetColorMatrix(new ColorMatrix { Matrix00 = keep, Matrix11 = keep, Matrix22 = keep, Matrix40 = lift, Matrix41 = lift, Matrix42 = lift });
        g.DrawImage(src, to, 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, edges);
        return scaled;
    }

    void LoadBackground(LcdTheme theme, int w, int h, string key)
    {
        foreach (var (img, _) in _bg) img.Dispose();
        _bg.Clear(); _bgFrame = 0; _bgKey = key; _bgDue = DateTime.MinValue;
        if (string.IsNullOrEmpty(theme.Image)) return;
        try
        {
            var path = LcdAssets.At(theme.Image);
            if (Directory.Exists(path)) // video frames
            {
                var files = Directory.GetFiles(path, "*.jpg").OrderBy(f => f).ToList();
                int delay = int.TryParse(File.ReadAllText(Path.Combine(path, "delay.txt")), out var d) ? d : 83;
                int skip = Math.Max(1, (int)Math.Ceiling(files.Count / (double)MaxFrames));
                for (int i = 0; i < files.Count; i += skip)
                {
                    using var frame = Image.FromFile(files[i]);
                    _bg.Add((Scale(frame, theme, w, h), delay * skip));
                }
                return;
            }
            using var ms = new MemoryStream(File.ReadAllBytes(path));
            using var src = Image.FromStream(ms);
            var dim = src.FrameDimensionsList.Length > 0 ? new FrameDimension(src.FrameDimensionsList[0]) : null;
            int frames = dim == null ? 1 : src.GetFrameCount(dim);
            var delays = src.PropertyIdList.Contains(0x5100) ? src.GetPropertyItem(0x5100)!.Value : null;
            int step = Math.Max(1, (int)Math.Ceiling(frames / (double)MaxFrames));
            for (int i = 0; i < frames; i += step)
            {
                if (dim != null && frames > 1) src.SelectActiveFrame(dim, i);
                int delay = delays != null && delays.Length >= (i + 1) * 4 ? BitConverter.ToInt32(delays, i * 4) * 10 : 100;
                _bg.Add((Scale(src, theme, w, h), Math.Max(20, delay) * step));
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        try { _thread.Join(1500); } catch { }
        _panel.Dispose();
        _mask?.Dispose();
        foreach (var (img, _) in _bg) img.Dispose();
        _bg.Clear();
    }
}
