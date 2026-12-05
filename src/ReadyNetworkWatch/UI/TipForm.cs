using System.Globalization;
using System.Text.Json;

namespace ReadyNetworkWatch.UI;

/// <summary>
/// The widget map's hover card. It is a separate little window placed beside the widget (to the right, else the
/// left, else below or above), so it never covers the map you are looking at. It never takes focus or the mouse.
/// </summary>
internal sealed class TipForm : Form
{
    private string _title = "", _sub = "", _foot = "", _warn = "";
    private List<(string key, string value)> _rows = new();
    private Color _fg = Color.White, _dim = Color.Gray, _warnColor = Color.Orange, _borderColor = Color.DimGray;
    private float _k = 1;
    private Font? _titleFont, _font, _smallFont;
    private int _keyW, _lineH;

    public TipForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(0x23, 0x23, 0x23);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // tool window (no taskbar / Alt+Tab), never activated, always on top, clicks pass through
            cp.ExStyle |= 0x80 | 0x08000000 | 0x8 | 0x20;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeWin.RoundCorners(Handle);
    }

    /// <summary>Shows the card for the page's message {title, sub, rows:[[key, value]], foot, warn, theme:{bg, fg, dim, border, warn}}
    /// next to <paramref name="widget"/> (screen pixels), lined up with <paramref name="anchor"/> (the hovered dot).</summary>
    public void ShowFor(JsonElement d, Rectangle widget, Point anchor, float scale)
    {
        string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        _title = S(d, "title"); _sub = S(d, "sub"); _foot = S(d, "foot"); _warn = S(d, "warn");
        _rows = d.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 2)
                .Select(r => (r[0].GetString() ?? "", r[1].GetString() ?? "")).ToList()
            : new();
        if (d.TryGetProperty("theme", out var t))
        {
            var bg = ParseColor(S(t, "bg"), Color.FromArgb(0x23, 0x23, 0x23), null);
            BackColor = bg;
            _fg = ParseColor(S(t, "fg"), Color.White, bg);
            _dim = ParseColor(S(t, "dim"), Color.Gray, bg);
            _warnColor = ParseColor(S(t, "warn"), Color.Orange, bg);
            _borderColor = ParseColor(S(t, "border"), Color.DimGray, bg);
        }

        if (Math.Abs(scale - _k) > 0.01f || _font == null) SetScale(scale);
        var size = ComputeSize();

        // Beside the widget, on the same screen: right, left, below, above.
        var wa = Screen.FromRectangle(widget).WorkingArea;
        int gap = (int)(8 * _k), w = size.Width, h = size.Height;
        int ClampX(int x) => Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - w));
        int ClampY(int y) => Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
        Point p;
        if (widget.Right + gap + w <= wa.Right) p = new(widget.Right + gap, ClampY(anchor.Y - (int)(22 * _k)));
        else if (widget.Left - gap - w >= wa.Left) p = new(widget.Left - gap - w, ClampY(anchor.Y - (int)(22 * _k)));
        else if (widget.Bottom + gap + h <= wa.Bottom) p = new(ClampX(anchor.X - w / 2), widget.Bottom + gap);
        else if (widget.Top - gap - h >= wa.Top) p = new(ClampX(anchor.X - w / 2), widget.Top - gap - h);
        else p = new(ClampX(wa.Right - w), ClampY(anchor.Y));      // the widget fills the screen: use a corner

        Bounds = new Rectangle(p, size);
        if (IsHandleCreated) NativeWin.BorderColor(Handle, _borderColor.R | (_borderColor.G << 8) | (_borderColor.B << 16));
        if (!Visible) Show();
        NativeWin.SetWindowPos(Handle, NativeWin.HWND_TOPMOST, 0, 0, 0, 0, NativeWin.SWP_NOMOVE | NativeWin.SWP_NOSIZE | NativeWin.SWP_NOACTIVATE);
        Invalidate();
    }

    public void HideTip() { if (Visible) Hide(); }

    private void SetScale(float k)
    {
        _k = k;
        _titleFont?.Dispose(); _font?.Dispose(); _smallFont?.Dispose();
        _titleFont = new Font("Segoe UI Semibold", 13 * k, GraphicsUnit.Pixel);
        _font = new Font("Segoe UI", 12 * k, GraphicsUnit.Pixel);
        _smallFont = new Font("Segoe UI", 11 * k, GraphicsUnit.Pixel);
    }

    private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
    // Measuring must not ellipsize: with EndEllipsis and no width to fit, Windows measures only the "…".
    private const TextFormatFlags MeasureFlags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    private static readonly Size Unbounded = new(int.MaxValue, int.MaxValue);
    private int Pad => (int)(12 * _k);
    private int MaxW => (int)(330 * _k);

    private Size ComputeSize()
    {
        _lineH = (int)(18 * _k);
        int Measure(string s, Font f) => string.IsNullOrEmpty(s) ? 0 : TextRenderer.MeasureText(s, f, Unbounded, MeasureFlags).Width;
        _keyW = _rows.Count == 0 ? 0 : _rows.Max(r => Measure(r.key, _font!)) + (int)(12 * _k);
        int content = new[]
        {
            Measure(_title, _titleFont!), Measure(_sub, _font!), Measure(_foot, _smallFont!), Measure(_warn, _smallFont!),
            _rows.Count == 0 ? 0 : _keyW + _rows.Max(r => Measure(r.value, _font!)),
        }.Max();
        int w = Math.Clamp(content + 2 * Pad + 2, (int)(180 * _k), MaxW);
        int h = Pad + (int)(19 * _k);                                        // title
        if (_sub.Length > 0) h += (int)(18 * _k);
        if (_rows.Count > 0) h += (int)(6 * _k) + _rows.Count * _lineH;
        if (_warn.Length > 0) h += (int)(20 * _k);
        if (_foot.Length > 0) h += (int)(20 * _k);
        h += Pad - (int)(2 * _k);
        return new Size(w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int x = Pad, y = Pad - (int)(2 * _k), inner = Width - 2 * Pad;
        TextRenderer.DrawText(g, _title, _titleFont, new Rectangle(x, y, inner, (int)(19 * _k)), _fg, Flags);
        y += (int)(19 * _k);
        if (_sub.Length > 0)
        {
            TextRenderer.DrawText(g, _sub, _font, new Rectangle(x, y, inner, (int)(18 * _k)), _dim, Flags);
            y += (int)(18 * _k);
        }
        if (_rows.Count > 0)
        {
            y += (int)(6 * _k);
            foreach (var (key, value) in _rows)
            {
                TextRenderer.DrawText(g, key, _font, new Rectangle(x, y, _keyW, _lineH), _dim, Flags);
                TextRenderer.DrawText(g, value, _font, new Rectangle(x + _keyW, y, inner - _keyW, _lineH), _fg, Flags);
                y += _lineH;
            }
        }
        if (_warn.Length > 0)
        {
            y += (int)(4 * _k);
            TextRenderer.DrawText(g, _warn, _smallFont, new Rectangle(x, y, inner, (int)(16 * _k)), _warnColor, Flags);
            y += (int)(16 * _k);
        }
        if (_foot.Length > 0)
        {
            y += (int)(4 * _k);
            TextRenderer.DrawText(g, _foot, _smallFont, new Rectangle(x, y, inner, (int)(16 * _k)), _dim, Flags);
        }
    }

    /// <summary>Parses CSS "rgb(r, g, b)", "rgba(r, g, b, a)" or "#rrggbb"; translucent colours are blended onto <paramref name="over"/>.</summary>
    private static Color ParseColor(string css, Color fallback, Color? over)
    {
        try
        {
            css = css.Trim();
            if (css.StartsWith('#') && css.Length == 7)
                return Color.FromArgb(Convert.ToInt32(css[1..3], 16), Convert.ToInt32(css[3..5], 16), Convert.ToInt32(css[5..7], 16));
            var open = css.IndexOf('(');
            if (open < 0) return fallback;
            var parts = css[(open + 1)..css.IndexOf(')')].Split(new[] { ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            double a = parts.Length > 3 ? parts[3] : 1;
            var bg = over ?? Color.Black;
            int Mix(double c, int b) => (int)Math.Round(c * a + b * (1 - a));
            return Color.FromArgb(Mix(parts[0], bg.R), Mix(parts[1], bg.G), Mix(parts[2], bg.B));
        }
        catch { return fallback; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _titleFont?.Dispose(); _font?.Dispose(); _smallFont?.Dispose(); }
        base.Dispose(disposing);
    }
}
