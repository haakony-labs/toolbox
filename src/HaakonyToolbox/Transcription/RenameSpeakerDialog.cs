using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Transcription;

/// <summary>Asks for a speaker's name ("Person 2" → "Kari").</summary>
internal sealed class RenameSpeakerDialog : Form
{
    private readonly TextBox _name = new() { Width = 260 };

    public RenameSpeakerDialog(string speakerId, string currentName)
    {
        Text = "Rename speaker";
        Theme.Apply(this);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(LogicalToDeviceUnits(20));

        _name.Text = currentName;
        _name.Width = LogicalToDeviceUnits(260);
        var hint = speakerId == currentName ? $"Name for {speakerId}:" : $"Name for {speakerId} (now \"{currentName}\"):";
        var ok = new ModernButton("Rename", ButtonKind.Accent);
        var cancel = new ModernButton("Cancel");
        ok.Click += (_, _) => { DialogResult = DialogResult.OK; };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; };

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, LogicalToDeviceUnits(12), 0, 0) };
        buttons.Controls.AddRange([cancel, ok]);
        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Padding.Left, Padding.Top) };
        layout.Controls.Add(new Label { Text = hint, AutoSize = true, Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(6)) });
        layout.Controls.Add(_name);
        layout.Controls.Add(new Label
        {
            Text = "Every line from this speaker is renamed, in the window and the saved file. Leave empty to go back to \"" + speakerId + "\".",
            AutoSize = true,
            MaximumSize = new Size(LogicalToDeviceUnits(300), 0),
            ForeColor = Theme.Colors.SubtleText,
            Margin = new Padding(0, LogicalToDeviceUnits(6), 0, 0),
        });
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        ActiveControl = _name;
        _name.SelectAll();
    }

    public string SpeakerName => _name.Text.Trim();
}
