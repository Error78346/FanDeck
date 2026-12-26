namespace FanDeck;

/// <summary>
/// Reads the themes TRCC saved (Data\USBLCD\Theme{size}\{name}: 00.png background, 01.png overlay,
/// config1.dc layout). The 0xDD layout was worked out from TRCC's own files.
/// </summary>
public static class TrccImport
{
    public static string? Folder() => DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed)
        .Select(d => Path.Combine(d.RootDirectory.FullName, "TRCCCAP", "Data", "USBLCD"))
        .FirstOrDefault(Directory.Exists);

    /// <summary>Import the user's own themes (not TRCC's five blank ones). A theme of the same name is replaced.</summary>
    public static int Run(LcdConfig lcd, Func<int, int, string?> sensor)
    {
        var root = Folder();
        if (root == null) return 0;
        var folders = Directory.GetDirectories(root, "Theme*")
            .SelectMany(Directory.GetDirectories)
            .Where(d => !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(d), @"^Theme\d+$")
                        && File.Exists(Path.Combine(d, "config1.dc")))
            .OrderBy(Directory.GetLastWriteTimeUtc)
            .ToList();
        int added = 0;
        foreach (var dir in folders)
        {
            try
            {
                if (Read(dir, lcd, sensor) is not { } theme) continue;
                int at = lcd.Themes.FindIndex(t => t.Name.Equals(theme.Name, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) { theme.Id = lcd.Themes[at].Id; lcd.Themes[at] = theme; }
                else lcd.Themes.Add(theme);
                lcd.ActiveThemeId = theme.Id; // newest last: what they were using
                added++;
            }
            catch { }
        }
        return added;
    }

    static LcdTheme? Read(string dir, LcdConfig lcd, Func<int, int, string?> sensor)
    {
        var bytes = File.ReadAllBytes(Path.Combine(dir, "config1.dc"));
        if (bytes.Length < 16 || bytes[0] != 0xDD) return null;
        using var r = new BinaryReader(new MemoryStream(bytes));
        r.ReadByte();
        r.ReadBoolean();
        int count = r.ReadInt32();
        if (count is < 0 or > 100) return null;

        var theme = new LcdTheme { Name = Path.GetFileName(dir), Shadow = false, Background = "#000000" };
        for (int i = 0; i < count; i++)
        {
            int mode = r.ReadInt32(), option = r.ReadInt32(), x = r.ReadInt32(), y = r.ReadInt32(), main = r.ReadInt32(), sub = r.ReadInt32();
            var family = r.ReadString();
            float size = r.ReadSingle();
            var style = (FontStyle)r.ReadByte();
            var unit = (GraphicsUnit)r.ReadByte();
            r.ReadByte(); // character set
            byte[] argb = r.ReadBytes(4);
            var text = r.ReadString();

            var e = new LcdElement
            {
                X = x, Y = y,
                Size = Math.Round(unit == GraphicsUnit.Point ? size * 96 / 72 : size, 1),
                // TRCC's default font becomes "the default", so one setting restyles the whole theme.
                Font = family == "Microsoft YaHei" ? null : family,
                Bold = style.HasFlag(FontStyle.Bold),
                Italic = style.HasFlag(FontStyle.Italic),
                Color = $"#{argb[1]:x2}{argb[2]:x2}{argb[3]:x2}",
            };
            switch (mode)
            {
                case 0: e.Type = "sensor"; e.Sensor = sensor(main, sub); e.ShowUnit = option != 0; break;
                case 1: e.Type = "time"; e.Format = option == 1 ? "h:mm" : "HH:mm"; break;
                case 2: e.Type = "weekday"; e.Format = "DDD"; break;
                case 3: e.Type = "date"; e.Format = option switch { 2 => "dd/MM/yyyy", 3 => "MM/dd", 4 => "dd/MM", _ => "yyyy/MM/dd" }; break;
                default: e.Type = "text"; e.Text = text; break;
            }
            theme.Elements.Add(e);
        }
        r.ReadBoolean(); r.ReadBoolean();
        int rotation = r.ReadInt32();
        if (rotation is 0 or 90 or 180 or 270) lcd.Rotate = rotation;
        if (theme.Elements.Count > 0 && lcd.DefaultFont == "Segoe UI") lcd.DefaultFont = "Microsoft YaHei";

        Directory.CreateDirectory(LcdAssets.Folder);
        string? Copy(string file, string kind)
        {
            var source = Path.Combine(dir, file);
            if (!File.Exists(source)) return null;
            var name = LcdAssets.NewName(kind, "img");
            File.Copy(source, LcdAssets.At(name));
            return name;
        }
        var video = Directory.GetFiles(dir, "*.gif").FirstOrDefault();
        theme.Image = video != null ? Copy(Path.GetFileName(video), "background") : Copy("00.png", "background");
        if (theme.Image != null)
            using (var img = Image.FromFile(LcdAssets.At(theme.Image))) { theme.Width = img.Width; theme.Height = img.Height; }

        theme.Mask = Copy("01.png", "mask");
        // The last nine bytes: overlay shown?, its centre.
        theme.MaskOn = theme.Mask != null && bytes[^9] != 0;
        theme.MaskX = BitConverter.ToInt32(bytes, bytes.Length - 8);
        theme.MaskY = BitConverter.ToInt32(bytes, bytes.Length - 4);
        return theme;
    }
}
