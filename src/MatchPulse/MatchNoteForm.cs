using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MatchPulse;

/// <summary>
/// The Match Note on screen (see <see cref="MatchNote"/>): topmost, click-through, never takes the focus, no taskbar entry,
/// like <see cref="Overlay"/>. Slides in from the nearest free monitor edge, shows the result for about 10 s, then fades out.
/// As a preview (<c>Set position</c>) it can be dragged instead and reports where in <see cref="Moved"/>.
/// </summary>
sealed class MatchNoteForm : Form
{
    const int WsExTopmost = 0x8, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExLayered = 0x80000, WsExNoActivate = 0x08000000, WmNcHitTest = 0x84, HtCaption = 2;
    static readonly TimeSpan ResultShown = TimeSpan.FromSeconds(10);
    readonly bool _preview;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    MatchNoteView _view = null!;
    string _language = "en";
    bool _dark = true;
    Rectangle _monitor;
    Point _target;
    DateTime? _fadeAt;
    double _opacity;
    long _second;
    Font? _font;

    public MatchNoteForm(bool preview)
    {
        _preview = preview;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        // Click-through needs a layered window, which WinForms drops at Opacity 1 unless a transparency key is set.
        if (!preview) TransparencyKey = Color.FromArgb(1, 0, 1);
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>The preview was dragged: the monitor it is on (null: the one it was shown on) and the position as fractions of it.</summary>
    public event Action<string?, double, double>? Moved;

    /// <summary>Shows <paramref name="view"/> with <paramref name="config"/>'s Match Note settings, language and theme on <paramref name="monitor"/>.</summary>
    public void Show(MatchNoteView view, Config config, Rectangle monitor)
    {
        var settings = config.MatchNote;
        var newMatch = _view?.StartedAt != view.StartedAt;
        _view = view;
        _language = config.UiLanguage;
        _dark = config.Theme == "dark" || config.Theme == "system" && Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        var monitorChanged = _monitor != monitor;
        _monitor = monitor;
        _opacity = settings.Opacity;
        if (_font?.Size != settings.FontSize)
        {
            _font?.Dispose();
            Font = _font = new Font("Segoe UI", settings.FontSize);
        }
        var target = MatchNote.Place(monitor, new Size(settings.Width, Font.Height * 4), settings.X, settings.Y); // three lines and padding
        _target = target.Location;
        Size = target.Size;
        BackColor = _dark ? Color.FromArgb(22, 26, 32) : Color.FromArgb(248, 249, 251);
        _fadeAt = view.Result is null || _preview ? null : _fadeAt ?? DateTime.Now + ResultShown;
        if (!Visible || (newMatch || monitorChanged) && !_preview)
        {
            if (!Visible || newMatch || _fadeAt is null) Opacity = _opacity;
            Location = _preview ? _target : MatchNote.SlideFrom(monitor, target, [.. Screen.AllScreens.Select(s => s.Bounds).Where(b => b != monitor)]);
            if (!Visible) Show();
        }
        else if (_fadeAt is null) Opacity = _opacity; // a shown preview keeps where it was dragged
        _timer.Start();
        Invalidate();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= WsExTopmost | WsExToolWindow | WsExNoActivate | (_preview ? 0 : WsExTransparent | WsExLayered);
            return p;
        }
    }

    // The preview is dragged anywhere on it.
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (_preview && m.Msg == WmNcHitTest) m.Result = HtCaption;
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        var screen = Screen.FromRectangle(Bounds);
        var (x, y) = MatchNote.Fractions(screen.Bounds, Bounds);
        Moved?.Invoke(screen.Bounds == _monitor ? null : screen.DeviceName, x, y);
    }

    void Tick()
    {
        if (Location != _target && !_preview) // slide in, a fifth of the way each tick
            Location = new Point(Step(Left, _target.X), Step(Top, _target.Y));
        if (_fadeAt is { } at && DateTime.Now >= at)
        {
            Opacity -= 0.03;
            if (Opacity <= 0.05) Close();
        }
        if (Environment.TickCount64 / 1000 != _second) // the duration, once a second
        {
            _second = Environment.TickCount64 / 1000;
            Invalidate();
        }
    }

    static int Step(int from, int to) => from + (to - from) switch { 0 => 0, var d when Math.Abs(d) < 5 => d, var d => d / 5 };

    protected override void OnPaint(PaintEventArgs e)
    {
        string T(string key) => Ui.T(_language, key);
        var text = _dark ? Color.FromArgb(230, 237, 243) : Color.FromArgb(20, 24, 30);
        var muted = _dark ? Color.FromArgb(140, 150, 160) : Color.FromArgb(100, 108, 118);
        var accent = _view.Result switch { "victory" => Color.FromArgb(46, 160, 67), "defeat" => Color.FromArgb(218, 54, 51), null => Color.FromArgb(46, 160, 67), _ => muted };
        var pad = Font.Height / 2;
        var line = Font.Height;
        var width = Width - 2 * pad;
        using var bold = new Font(Font, FontStyle.Bold);
        using (var bar = new SolidBrush(accent)) e.Graphics.FillRectangle(bar, 0, 0, 4, Height);

        var status = _view.Result switch { null => T("MatchRunning"), "victory" => T("Victory"), "defeat" => T("Defeat"), _ => T("MatchEnded") };
        var duration = (_view.EndedAt ?? DateTimeOffset.Now) - _view.StartedAt;
        TextRenderer.DrawText(e.Graphics, status, bold, new Rectangle(pad, pad, width, line), accent, TextFormatFlags.Left | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(e.Graphics, duration.ToString(duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss"), Font, new Rectangle(pad, pad, width, line), muted,
            TextFormatFlags.Right | TextFormatFlags.NoPadding);
        var name = string.Join(" · ", new[] { _view.Mode, _view.Map }.Where(n => !string.IsNullOrWhiteSpace(n)));
        TextRenderer.DrawText(e.Graphics, name, Font, new Rectangle(pad, pad + line, width, line), text,
            TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(e.Graphics, $"{T("Kills")}: {_view.Kills}", bold, new Rectangle(pad, pad + 2 * line, width, line), text,
            TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _font?.Dispose();
        }
        base.Dispose(disposing);
    }
}
