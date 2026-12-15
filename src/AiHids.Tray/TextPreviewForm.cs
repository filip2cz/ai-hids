using System.Drawing;
using System.Windows.Forms;
using AiHids.Core.Snapshots;

namespace AiHids.Tray;

public sealed class TextPreviewForm : Form
{
    private readonly TextBox _textBox;

    public TextPreviewForm(string title, string content, string? defaultSaveFileName = null)
    {
        Text = title;
        Size = new Size(920, 680);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(640, 420);

        _textBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font("Consolas", 9.5f),
            Dock = DockStyle.Fill,
            Text = content.Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
            BackColor = SystemColors.Window
        };

        var bottomPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 44,
            Padding = new Padding(8)
        };

        var closeBtn = new Button { Text = "Zavřít", Width = 100, Height = 28 };
        closeBtn.Click += (_, _) => Close();
        bottomPanel.Controls.Add(closeBtn);

        if (!string.IsNullOrWhiteSpace(defaultSaveFileName))
        {
            var saveBtn = new Button { Text = "Uložit jako...", Width = 120, Height = 28 };
            saveBtn.Click += (_, _) =>
            {
                using var sfd = new SaveFileDialog
                {
                    FileName = defaultSaveFileName,
                    Filter = "Markdown/Text (*.md;*.txt)|*.md;*.txt|All files (*.*)|*.*"
                };
                if (sfd.ShowDialog(this) == DialogResult.OK)
                {
                    File.WriteAllText(sfd.FileName, content, HashingHelper.Utf8NoBom);
                    MessageBox.Show(this, "Soubor byl uložen.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };
            bottomPanel.Controls.Add(saveBtn);
        }

        Controls.Add(_textBox);
        Controls.Add(bottomPanel);
    }
}
