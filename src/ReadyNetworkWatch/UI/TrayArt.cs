using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ReadyNetworkWatch.UI;

/// <summary>
/// Draws the app's mark, a gold disk with black up and down arrows that fills its whole square
/// (design/icons/set-2/5-up-down.svg, on a 64-unit grid), and the live tray icon made from it.
/// </summary>
internal static class TrayArt
{
    private static readonly Color Black = Color.FromArgb(0x0d, 0x0d, 0x0f);
    private static readonly Color Amber = Color.FromArgb(0xfb, 0xb3, 0x15);

    public static Bitmap Mark(int size) => Draw(size, g => Arrows(g, size, 1f, 1f));

    private static Bitmap Draw(int size, Action<Graphics> inside)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using (var gold = new LinearGradientBrush(new RectangleF(0, -0.5f, size, size + 1f), Color.Black, Color.Black, LinearGradientMode.Vertical))
        {
            gold.InterpolationColors = new ColorBlend
            {
                Colors = new[] { Color.FromArgb(0xf7, 0xdb, 0x84), Color.FromArgb(0xd6, 0xa9, 0x3c), Color.FromArgb(0xa8, 0x79, 0x1f) },
                Positions = new[] { 0f, 0.55f, 1f },
            };
            g.FillEllipse(gold, 0, 0, size, size);
        }
        inside(g);
        return bmp;
    }

    /// <summary>
    /// The up arrow (left) and down arrow (right), each drawn with its own opacity. Shafts and bases are snapped to
    /// whole pixels, with each head centred on its shaft, so the arrows stay sharp at 16, 20, 24 and 32 px.
    /// </summary>
    private static void Arrows(Graphics g, int size, float upInk, float downInk)
    {
        float k = size / 64f;
        float Y(float units) => MathF.Round(units * k);
        int shaft = Math.Max(1, (int)MathF.Round(8 * k)), half = Math.Max(2, (int)MathF.Round(12 * k));
        PointF[] Arrow(float cxUnits, float tip, float headBase, float tail)
        {
            float left = MathF.Round(cxUnits * k - shaft / 2f), cx = left + shaft / 2f;
            return new[]
            {
                new PointF(cx, Y(tip)), new PointF(cx + half, Y(headBase)), new PointF(left + shaft, Y(headBase)),
                new PointF(left + shaft, Y(tail)), new PointF(left, Y(tail)), new PointF(left, Y(headBase)), new PointF(cx - half, Y(headBase)),
            };
        }
        using (var b = new SolidBrush(Color.FromArgb((int)(255 * Math.Clamp(upInk, 0, 1)), Black))) g.FillPolygon(b, Arrow(20, 12, 28, 52));
        using (var b = new SolidBrush(Color.FromArgb((int)(255 * Math.Clamp(downInk, 0, 1)), Black))) g.FillPolygon(b, Arrow(44, 52, 36, 12));
    }

    /// <summary>
    /// Window icons: the multi-size Assets\app.ico next to the exe, so Windows picks a sharp size for the title bar,
    /// taskbar and Alt+Tab. Drawn at <paramref name="size"/> if the file is missing.
    /// </summary>
    public static Icon AppIcon(int size = 32)
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(file)) return new Icon(file);
        }
        catch { }
        using var bmp = Mark(size);
        return ToIcon(bmp);
    }

    /// <summary>The size Windows shows tray icons at (16 px at 100 % scaling, 20 at 125 %, 24 at 150 %, 32 at 200 %).</summary>
    private static int TraySize => Math.Clamp(SystemInformation.SmallIconSize.Width, 16, 64);

    /// <summary>How dark an arrow is for a speed: faint when idle, solid black from about 100 KB/s.</summary>
    private static float Ink(double bytesPerSec) =>
        bytesPerSec < 1024 ? 0.4f : (float)Math.Clamp(0.55 + 0.45 * Math.Log10(bytesPerSec / 1024) / 2, 0.55, 1);

    /// <summary>
    /// Tray icon: the full-size mark, drawn at the tray's own pixel size so Windows doesn't scale it. Each arrow
    /// darkens with traffic in its direction (up = sending, down = receiving). Paused shows a pause sign instead;
    /// limited mode adds an amber dot at the top left.
    /// </summary>
    public static Icon Tray(double down, double up, bool paused, bool limited)
    {
        using var bmp = TrayBitmap(down, up, paused, limited, TraySize);
        return ToIcon(bmp);
    }

    public static Bitmap TrayBitmap(double down, double up, bool paused, bool limited, int s)
    {
        return Draw(s, g =>
        {
            if (paused)
            {
                float k = s / 64f;
                int w = Math.Max(2, (int)MathF.Round(8 * k));
                float top = MathF.Round(16 * k), h = MathF.Round(48 * k) - top;
                using var b = new SolidBrush(Black);
                g.FillRectangle(b, MathF.Round(32 * k) - w - MathF.Max(1, MathF.Round(3 * k)), top, w, h);
                g.FillRectangle(b, MathF.Round(32 * k) + MathF.Max(1, MathF.Round(3 * k)), top, w, h);
            }
            else Arrows(g, s, Ink(up), Ink(down));
            if (limited)
            {
                float d = MathF.Max(5, MathF.Round(s * 0.36f));
                using var ring = new SolidBrush(Black);
                g.FillEllipse(ring, 0, 0, d, d);
                using var dot = new SolidBrush(Amber);
                g.FillEllipse(dot, 1, 1, d - 2, d - 2);
            }
        });
    }

    private static Icon ToIcon(Bitmap bmp)
    {
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        NativeWin.DestroyIcon(h);
        return icon;
    }
}

/// <summary>Dark context menus for the tray and widget.</summary>
internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color Bg = Color.FromArgb(0x20, 0x22, 0x27), Hover = Color.FromArgb(0x30, 0x33, 0x3a),
        Fg = Color.FromArgb(0xef, 0xef, 0xef), Border = Color.FromArgb(0x3a, 0x3d, 0x45);

    public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Fg : Color.FromArgb(0x80, 0x80, 0x80);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Fg;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = new Rectangle(e.ImageRectangle.X - 2, e.ImageRectangle.Y - 2, e.ImageRectangle.Width + 4, e.ImageRectangle.Height + 4);
        using var b = new SolidBrush(Color.FromArgb(0x1b, 0x64, 0xbe));
        e.Graphics.FillRectangle(b, r);
        using var p = new Pen(Fg, 2);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawLines(p, new[] { new PointF(r.X + 4, r.Y + r.Height / 2f), new PointF(r.X + r.Width * 0.42f, r.Bottom - 5), new PointF(r.Right - 4, r.Y + 4) });
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
        public override Color CheckBackground => Hover;
        public override Color CheckSelectedBackground => Hover;
    }
}

/// <summary>Writes the app icon as a multi-size .ico (PNG-compressed entries); used by tools/make_icon.</summary>
internal static class IconWriter
{
    /// <summary>Development aid (--render-tray &lt;folder&gt;): tray icon states at each tray size, as PNGs.</summary>
    public static void RenderTray(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var size in new[] { 16, 20, 24, 32 })
            foreach (var (name, down, up, paused, limited) in new[]
            {
                ("idle", 0d, 0d, false, false), ("down", 5e6, 0d, false, false), ("up", 0d, 3e3, false, false),
                ("both", 2e5, 2e5, false, false), ("paused", 0d, 0d, true, false), ("limited", 0d, 0d, false, true),
            })
            {
                using var bmp = TrayArt.TrayBitmap(down, up, paused, limited, size);
                bmp.Save(Path.Combine(dir, $"tray-{size}-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
    }

    public static void Write(string path)
    {
        var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = sizes.Select(s =>
        {
            using var bmp = TrayArt.Mark(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }).ToList();
        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
            w.Write(pngs[i].Length); w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }
}
