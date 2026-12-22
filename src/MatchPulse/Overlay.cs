using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MatchPulse;

/// <summary>
/// A short notice at the top of the screen, above all windows: it never takes the focus, lets clicks through and fades
/// out by itself. Shown on the screen under the mouse pointer (the game's screen while playing). Windows shows no other
/// window above a game in exclusive fullscreen; borderless and windowed modes work.
/// <see cref="ShowStaying"/> keeps one notice at the top left of a monitor until <see cref="CloseStaying"/> closes it,
/// for a problem that lasts (a source without a picture); a repeated notice reuses the window, so nothing flickers.
/// </summary>
sealed class Overlay : Form
{
    const int WsExTopmost = 0x8, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    const int Margin = 24;
    static Overlay? _current, _staying;
    readonly string _text;
    readonly Color _accent;
    readonly Rectangle _area;
    readonly System.Windows.Forms.Timer? _timer;
    readonly int _visibleTicks;
    int _ticks;

    /// <param name="visible">null: stays on screen until <see cref="CloseStaying"/> closes it.</param>
    /// <param name="screen">null: the screen under the mouse pointer, at the top middle.</param>
    Overlay(string text, Color accent, TimeSpan? visible, Screen? screen = null)
    {
        _text = text;
        _accent = accent;
        _visibleTicks = visible is { } time ? (int)(time.TotalMilliseconds / OverlayTimerInterval) : 0;
        _timer = visible is null ? null : new System.Windows.Forms.Timer { Interval = OverlayTimerInterval };
        if (_timer is { } timer) timer.Tick += (_, _) => Fade();
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(22, 26, 32);
        Font = new Font("Segoe UI Semibold", 15f);
        DoubleBuffered = true;
        var textSize = TextRenderer.MeasureText(text, Font);
        Size = new Size(textSize.Width + 76, 56);
        var area = (screen ?? Screen.FromPoint(Cursor.Position)).Bounds;
        _area = area;
        Location = screen is null
            ? new Point(area.Left + (area.Width - Width) / 2, area.Top + area.Height / 12)
            : new Point(area.Left + Margin, area.Top + Margin);
        Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 18, 18));
        Opacity = 0.94;
    }

    const int OverlayTimerInterval = 30;

    /// <summary>The text on screen and the monitor it is on, so a repeated notice can be recognised.</summary>
    public string NoticeText => _text;
    public Rectangle Area => _area;

    /// <summary>Shows the notice for <paramref name="visible"/> (default 1.5 s), replacing one still on screen.</summary>
    public static void Show(string text, Color accent, TimeSpan? visible = null)
    {
        _current?.Close();
        _current = new Overlay(text, accent, visible ?? TimeSpan.FromSeconds(1.5));
        _current.Show();
        _current._timer?.Start();
    }

    /// <summary>Shows the notice at the top left of <paramref name="screen"/> and keeps it until <see cref="CloseStaying"/>;
    /// it does not fade out and does not replace a notice of <see cref="Show"/>. Showing the same text on the same monitor again
    /// keeps the window, so a problem that is reported over and over does not make it flicker; another monitor moves it.</summary>
    public static void ShowStaying(string text, Color accent, Screen screen)
    {
        if (_staying is { IsDisposed: false } shown && shown.NoticeText == text && shown.Area == screen.Bounds) return;
        CloseStaying();
        _staying = new Overlay(text, accent, visible: null, screen);
        _staying.Show();
    }

    /// <summary>Closes the notice of <see cref="ShowStaying"/>, if one is on screen.</summary>
    public static void CloseStaying() => _staying?.Close();

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= WsExTopmost | WsExTransparent | WsExToolWindow | WsExNoActivate;
            return p;
        }
    }

    // Visible, then fades out over about 0.4 s.
    void Fade()
    {
        if (_timer is null) return; // stays until CloseStaying
        if (++_ticks < _visibleTicks) return;
        Opacity -= 0.07;
        if (Opacity > 0.05) return;
        _timer.Stop();
        Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var border = new Pen(Color.FromArgb(70, _accent), 2))
            g.DrawPath(border, Rounded(new Rectangle(1, 1, Width - 3, Height - 3), 9));
        using (var dot = new SolidBrush(_accent))
            g.FillEllipse(dot, 22, Height / 2 - 7, 14, 14);
        TextRenderer.DrawText(g, _text, Font, new Rectangle(48, 0, Width - 56, Height), Color.FromArgb(230, 237, 243),
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer?.Dispose();
            if (_current == this) _current = null;
            if (_staying == this) _staying = null;
        }
        base.Dispose(disposing);
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
}
