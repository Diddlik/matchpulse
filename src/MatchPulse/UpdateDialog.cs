using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace MatchPulse;

/// <summary>The Player's answer in the <see cref="UpdateDialog"/>; Withdrawn: closed by MatchPulse without an answer.</summary>
enum UpdateChoice { Later, Install, Withdrawn }

/// <summary>
/// The changelog dialog shows release notes as plain text, a link to the release page, and either Install / Later
/// for an offer or Close for an installed update. It is shown modeless (<see cref="Form.Show()"/>),
/// where button DialogResults do not close a form, so
/// both buttons set <see cref="Choice"/> and call <see cref="Form.Close"/> themselves. There is no AcceptButton and the
/// dialog opens with the focus on the release notes (read-only), so an Enter already on its way (a window that opened
/// unexpectedly) does nothing: Install needs a click or Tab to it first. Escape clicks Later (CancelButton) and the
/// window's close box leaves the choice at Later. Only the Install button gives <see cref="UpdateChoice.Install"/>.
/// <see cref="Withdraw"/> closes it without an answer. Never topmost: it only appears while the game is not running,
/// and the tray withdraws it when the game starts.
/// </summary>
sealed class UpdateDialog : Form
{
    /// <summary>The request this dialog answers, if it shows an offer.</summary>
    public UpdatePrompt? Prompt { get; }

    /// <summary>The answer, read when the dialog has closed.</summary>
    public UpdateChoice Choice { get; private set; } = UpdateChoice.Later;

    /// <summary>Closes the dialog without an answer: the offer no longer fits (a newer version, Silent switched on, the
    /// install started from the settings, the game started).</summary>
    public void Withdraw()
    {
        Choice = UpdateChoice.Withdrawn;
        Close();
    }

    public UpdateDialog(UpdatePrompt prompt, string language, Icon icon)
        : this(prompt.Current, prompt.Latest, prompt.Notes, prompt.ReleaseUrl, language, icon, prompt) { }

    public UpdateDialog(Version current, Changelog changelog, string releaseUrl, string language, Icon icon)
        : this(current, current, changelog, releaseUrl, language, icon, null) { }

    UpdateDialog(Version previous, Version current, Changelog changelog, string releaseUrl, string language, Icon icon, UpdatePrompt? prompt)
    {
        Prompt = prompt;
        string T(string key) => Ui.T(language, key);
        Text = T(prompt is null ? "AlreadyUpdatedTitle" : "UpdateTitle");
        Icon = icon;
        TopMost = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 420);
        MinimumSize = new Size(400, 300);
        Padding = new Padding(12);

        var versions = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.2f, FontStyle.Bold),
            Text = prompt is null ? string.Format(T("Updated"), current) : string.Format(T("UpdateVersions"), previous, current),
            Padding = new Padding(0, 0, 0, 8),
        };

        var notes = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BackColor = SystemColors.Window,
            Text = NotesText(changelog, T("UpdateNoNotes")),
        };

        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Padding = new Padding(0, 6, 0, 0),
            Text = T("UpdateNotesIncomplete"),
            Visible = changelog.Notes.Count > 0 && !changelog.Complete,
        };

        var link = new LinkLabel
        {
            AutoSize = true,
            Text = T("UpdateReleasePage"),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 8, 0, 0),
        };
        link.LinkClicked += (_, _) => OpenReleasePage(releaseUrl);

        var later = new Button { Text = T(prompt is null ? "UpdateClose" : "UpdateLater"), AutoSize = true, MinimumSize = new Size(100, 0) };
        later.Click += (_, _) => { Choice = UpdateChoice.Later; Close(); };
        CancelButton = later; // no AcceptButton: Enter never installs unless Install itself has the focus

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            WrapContents = false,
        };
        buttons.Controls.Add(later);
        if (prompt is not null)
        {
            var install = new Button { Text = T("UpdateInstall"), AutoSize = true, MinimumSize = new Size(100, 0), TabIndex = 1 };
            install.Click += (_, _) => { Choice = UpdateChoice.Install; Close(); };
            buttons.Controls.Add(install);
        }

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, 8, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.Controls.Add(link, 0, 0);
        bottom.Controls.Add(buttons, 1, 0);

        // Docked controls lay out in reverse order of adding: Fill first.
        Controls.Add(notes);
        Controls.Add(hint);
        Controls.Add(bottom);
        Controls.Add(versions);
        // Tab order: notes, Later, Install, link; the notes get the focus without selecting their text.
        notes.TabIndex = 0;
        bottom.TabIndex = 1;
        buttons.TabIndex = 0;
        later.TabIndex = 0;
        link.TabIndex = 2;
        ActiveControl = notes;
        Shown += (_, _) =>
        {
            notes.Focus();
            notes.Select(0, 0);
        };
    }

    /// <summary>The release notes as plain text, newest first; the markdown is shown as written.</summary>
    internal static string NotesText(Changelog changelog, string none)
    {
        if (changelog.Notes.Count == 0) return none;
        var text = new StringBuilder();
        foreach (var note in changelog.Notes)
        {
            if (text.Length > 0) text.Append("\r\n\r\n");
            var title = note.Name == $"v{note.Version}" || note.Name == note.Version.ToString() ? note.Name : $"{note.Name} (v{note.Version})";
            text.Append(title).Append("\r\n").Append(new string('—', Math.Min(title.Length, 40))).Append("\r\n");
            // TextBox needs CRLF; the body may use LF only.
            text.Append(note.Body.ReplaceLineEndings("\r\n").Trim());
        }
        return text.ToString();
    }

    static void OpenReleasePage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { }
    }
}
