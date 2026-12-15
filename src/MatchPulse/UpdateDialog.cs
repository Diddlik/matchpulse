using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace MatchPulse;

/// <summary>
/// The changelog dialog for an offered update (see <see cref="UpdateService.PromptRequested"/>): the versions, the release
/// notes as plain text (they are untrusted markdown and never rendered as HTML), a link to the release page, and
/// Install / Later. <see cref="DialogResult.OK"/> means Install; anything else (Later, closing) means Later.
/// Never topmost: it only appears while the game is not running.
/// </summary>
sealed class UpdateDialog : Form
{
    public UpdateDialog(UpdatePrompt prompt, string language, Icon icon)
    {
        string T(string key) => Ui.T(language, key);
        Text = T("UpdateTitle");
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
            Text = string.Format(T("UpdateVersions"), prompt.Current, prompt.Latest),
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
            Text = NotesText(prompt.Notes, T("UpdateNoNotes")),
        };

        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Padding = new Padding(0, 6, 0, 0),
            Text = T("UpdateNotesIncomplete"),
            Visible = prompt.Notes.Notes.Count > 0 && !prompt.Notes.Complete,
        };

        var link = new LinkLabel
        {
            AutoSize = true,
            Text = T("UpdateReleasePage"),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 8, 0, 0),
        };
        link.LinkClicked += (_, _) => OpenReleasePage(prompt.ReleaseUrl);

        var install = new Button { Text = T("UpdateInstall"), DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 0) };
        var later = new Button { Text = T("UpdateLater"), DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(100, 0) };
        AcceptButton = install;
        CancelButton = later;

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            WrapContents = false,
        };
        buttons.Controls.Add(later);
        buttons.Controls.Add(install);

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
        Shown += (_, _) => install.Focus();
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
