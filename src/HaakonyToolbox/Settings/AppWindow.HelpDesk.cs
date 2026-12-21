using HaakonyToolbox.Config;
using HaakonyToolbox.HelpDesk;
using HaakonyToolbox.Transcription;
using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Settings;

/// <summary>The HelpDesk page: linking this PC to HelpDesk, and the phone or headset calls go through.
/// Connect, Forget key and Test act at once; the switches and devices are saved with Save like the rest.</summary>
internal sealed partial class AppWindow
{
    public const string HelpDeskPage = "HelpDesk";

    private readonly HelpDeskService _helpDesk;
    private readonly CheckBox _helpDeskFeatures = new ToggleSwitch("Activate HelpDesk features");
    private readonly CheckBox _helpDeskEnabled = new ToggleSwitch("Send calls to HelpDesk");
    private readonly TextBox _helpDeskTarget = new() { Width = 300, Anchor = AnchorStyles.Left, PlaceholderText = "helpdesk.example or 192.168.1.10:8700" };
    private readonly ModernButton _helpDeskConnect = new("Connect", ButtonKind.Accent) { Anchor = AnchorStyles.Left };
    private readonly Label _helpDeskWho = NoteLabel(20);
    private readonly FlowLayoutPanel _helpDeskPairRow = Row(20);
    private readonly Label _helpDeskCode = new() { AutoSize = true, MaximumSize = new Size(330, 0), Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) };
    private readonly ModernButton _helpDeskCancel = new("Cancel") { Anchor = AnchorStyles.Left };
    private readonly LinkLabel _helpDeskReopen = new()
    {
        Text = "Open the page again",
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(8, 8, 3, 3),
        LinkColor = Theme.Colors.Accent,
        ActiveLinkColor = Theme.Colors.Accent,
        VisitedLinkColor = Theme.Colors.Accent,
    };
    private readonly Label _helpDeskWarning = NoteLabel(20);
    private readonly Label _helpDeskKey = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) };
    private readonly ModernButton _helpDeskForget = new("Forget key", ButtonKind.Standard, Glyphs.Delete) { Anchor = AnchorStyles.Left };
    private readonly ModernButton _helpDeskTest = new("Test connection") { Anchor = AnchorStyles.Left };
    private readonly Label _helpDeskTestResult = new() { AutoSize = true, MaximumSize = new Size(320, 0), Anchor = AnchorStyles.Left, Margin = new Padding(8, 6, 3, 0) };
    private readonly Label _helpDeskStatus = NoteLabel(20);
    private readonly ComboBox _phoneDevice = NewCombo(300);
    private readonly ModernButton _findPhones = new("Find", ButtonKind.Standard, Glyphs.Refresh) { Anchor = AnchorStyles.Left };
    private readonly ComboBox _computerAudioDevice = NewCombo(300);
    private PairingCode? _pairingCode;
    private string _shownBase = "";
    private bool _syncingPhone;

    private static readonly PhoneDevice WindowsDefaults = new("Windows default microphone and speakers", "", "");
    private static readonly PhoneDevice AsOnTranscriptionPage = new("As chosen on the Transcription page", "\0", "\0");

    private static Label NoteLabel(int indent) => new()
    {
        AutoSize = true,
        MaximumSize = new Size(470 - indent, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(indent, 2, 3, 6),
    };

    private Control BuildHelpDesk()
    {
        var stack = NewStack();
        stack.Controls.Add(Hint("Links this PC to your team's HelpDesk. While you transcribe a call, what's said goes to HelpDesk as text, sentence by sentence: your microphone as the agent and the computer's sound as the caller. Suggested answers, solutions and the chat are in HelpDesk. Audio is never sent."));
        stack.Controls.Add(_helpDeskEnabled);

        stack.Controls.Add(Heading("Connection", indent: 20));
        var connectRow = Labelled("Address or key:", _helpDeskTarget);
        connectRow.Controls.Add(_helpDeskConnect);
        stack.Controls.Add(connectRow);
        stack.Controls.Add(_helpDeskWho);
        _helpDeskPairRow.Controls.AddRange([_helpDeskCode, _helpDeskCancel, _helpDeskReopen]);
        _helpDeskPairRow.Visible = false;
        stack.Controls.Add(_helpDeskPairRow);
        _helpDeskWarning.ForeColor = Theme.Colors.Danger;
        stack.Controls.Add(_helpDeskWarning);
        stack.Controls.Add(Hint("Enter the HelpDesk address and press Connect. HelpDesk opens in the browser, where you sign in and approve this PC. An admin can instead give you a key line from HelpDesk's settings to paste here.", indent: 20));
        var keyRow = Row(20);
        keyRow.Controls.AddRange([_helpDeskKey, _helpDeskForget]);
        stack.Controls.Add(keyRow);
        var testRow = Row(20);
        testRow.Controls.AddRange([_helpDeskTest, _helpDeskTestResult]);
        stack.Controls.Add(testRow);
        stack.Controls.Add(_helpDeskStatus);

        stack.Controls.Add(Heading("Phone or headset", indent: 20));
        var phoneRow = Labelled("Calls go through:", _phoneDevice);
        phoneRow.Controls.Add(_findPhones);
        stack.Controls.Add(phoneRow);
        stack.Controls.Add(Hint("The headset or phone adapter you take calls with: its microphone is you, and what it plays is the caller. Choosing one sets the microphone and the computer's sound on the Transcription page; Save keeps it.", indent: 36));

        stack.Controls.Add(Heading("In a call", indent: 20));
        stack.Controls.Add(Hint("The transcription window shows whether HelpDesk is connected, opens the call in HelpDesk, and has Pause AI: HelpDesk then still shows what's said but doesn't send it to its language model, for example while the caller gives personal details.", indent: 20));
        return stack;
    }

    private void WireHelpDesk()
    {
        _helpDeskFeatures.CheckedChanged += (_, _) => UpdateHelpDeskPage();
        _helpDeskConnect.Click += async (_, _) => await ConnectHelpDeskAsync();
        _helpDeskTarget.Enter += (_, _) => UpdateFooter();
        _helpDeskTarget.Leave += (_, _) => UpdateFooter();
        _helpDeskCancel.Click += (_, _) => _helpDesk.CancelPairing();
        _helpDeskReopen.LinkClicked += (_, _) =>
        {
            try
            {
                if (_pairingCode != null)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_pairingCode.Url) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                ShowStatus("Couldn't open the browser: " + ex.Message + " Go to " + _pairingCode?.Url, error: true);
            }
        };
        _helpDeskForget.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Delete this PC's HelpDesk key? Nothing is sent to HelpDesk until you connect again.", "HelpDesk",
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _helpDesk.ForgetKey();
            UpdateHelpDeskPage();
        };
        _helpDeskTest.Click += async (_, _) => await TestHelpDeskAsync();
        _findPhones.Click += (_, _) =>
        {
            LoadPhones();
            int found = _phoneDevice.Items.OfType<PhoneDevice>().Count(p => p.MicrophoneId.Length > 0 && p != AsOnTranscriptionPage);
            ShowStatus(found > 0 ? $"Found {found} {(found == 1 ? "device" : "devices")} with both a microphone and sound out." : "No device with both a microphone and sound out is connected.", error: false);
        };
        _phoneDevice.SelectedIndexChanged += (_, _) => PhonePicked();
        _microphone.SelectedIndexChanged += (_, _) => SyncPhone();
        _computerAudioDevice.SelectedIndexChanged += (_, _) => SyncPhone();
        _computerAudio.CheckedChanged += (_, _) => SyncPhone();
        _helpDesk.Changed += OnHelpDeskChanged;
        _helpDesk.PairingChanged += OnPairingChanged;
    }

    private void UnwireHelpDesk()
    {
        _helpDesk.Changed -= OnHelpDeskChanged;
        _helpDesk.PairingChanged -= OnPairingChanged;
    }

    private void OnHelpDeskChanged()
    {
        if (!IsDisposed) UpdateHelpDeskPage();
    }

    private void OnPairingChanged(PairingCode? code)
    {
        _pairingCode = code;
        if (!IsDisposed) UpdateHelpDeskPage();
    }

    /// <summary>Connect saved a key and turned HelpDesk on, or HelpDesk told who the key belongs to: show it,
    /// and count it as saved (it is).</summary>
    public void HelpDeskSaved(AppConfig saved)
    {
        _base.HelpDeskFeatures = saved.HelpDeskFeatures;
        _base.HelpDeskEnabled = saved.HelpDeskEnabled;
        _base.HelpDeskUrl = saved.HelpDeskUrl;
        _base.HelpDeskAgent = saved.HelpDeskAgent;
        _base.HelpDeskName = saved.HelpDeskName;
        _helpDeskFeatures.Checked = saved.HelpDeskFeatures;
        _helpDeskEnabled.Checked = saved.HelpDeskEnabled;
        UpdateHelpDeskPage();
    }

    private void UpdateHelpDeskPage()
    {
        _nav.SetPageVisible(HelpDeskPage, _helpDeskFeatures.Checked, "General");
        string baseUrl = _helpDesk.Base;
        // Refill the field only when the saved address changes, so a failed Connect keeps what was typed.
        if (baseUrl != _shownBase && !_helpDeskTarget.Focused) _helpDeskTarget.Text = _shownBase = baseUrl;
        // Nothing saved yet: offer the team's HelpDesk, so Connect is all it takes.
        if (baseUrl.Length == 0 && _helpDeskTarget.Text.Length == 0 && !_helpDeskTarget.Focused) _helpDeskTarget.Text = HelpDeskService.SuggestedAddress;
        _helpDeskEnabled.Enabled = baseUrl.Length > 0;
        _helpDeskWho.Text = _helpDesk.Who();
        string warning = _helpDesk.Warning;
        _helpDeskWarning.Text = warning;
        _helpDeskWarning.Visible = warning.Length > 0;
        bool key = _helpDesk.HasKey;
        _helpDeskKey.Text = key ? "Key: saved in Windows Credential Manager" : "Key: not saved";
        _helpDeskForget.Visible = key;
        _helpDeskTest.Enabled = key && baseUrl.Length > 0;
        _helpDeskPairRow.Visible = _pairingCode != null;
        _helpDeskCode.Text = _pairingCode != null
            ? $"Code {_pairingCode.Code}: approve it in the browser window that opened. Sign in there first if HelpDesk asks."
            : "";
        _helpDeskConnect.Enabled = !_helpDesk.IsPairing;

        var status = _helpDesk.Status;
        string state = status.State switch
        {
            HelpDeskState.Connected => "connected",
            HelpDeskState.Connecting => "connecting…",
            HelpDeskState.Disconnected => "disconnected",
            _ => "off",
        };
        var parts = new List<string> { status.State == HelpDeskState.Off ? "Off. Nothing is sent." : "Link " + state };
        if (status.Error.Length > 0) parts.Add(status.Error);
        if (status.Pending > 0) parts.Add($"{status.Pending} waiting");
        _helpDeskStatus.Text = "Status: " + string.Join(" · ", parts);
        _helpDeskStatus.ForeColor = status.State == HelpDeskState.Disconnected || (status.Error.Length > 0 && status.State == HelpDeskState.Off && _helpDeskEnabled.Checked)
            ? Theme.Colors.Danger : SystemColors.GrayText;
    }

    private async Task ConnectHelpDeskAsync()
    {
        string value = _helpDeskTarget.Text.Trim();
        if (!_helpDeskConnect.Enabled) return;
        if (value.Length == 0)
        {
            ShowStatus("Enter the HelpDesk address first.", error: true);
            return;
        }
        _helpDeskConnect.Enabled = false;
        ShowStatus("", error: false);
        try
        {
            if (!await _helpDesk.ConnectAsync(value))
            {
                ShowStatus("Connecting was cancelled.", error: false);
                return;
            }
            _helpDeskTarget.Text = _shownBase = _helpDesk.Base;
            _helpDeskTestResult.Text = "";
            ShowStatus(_base.HelpDeskAgent.Length > 0
                ? "Connected as " + (_base.HelpDeskName.Length > 0 ? _base.HelpDeskName : _base.HelpDeskAgent) + "."
                : "Key saved. Connecting…", error: false);
        }
        catch (Exception ex) when (ex is HelpDeskException or IOException)
        {
            ShowStatus(ex.Message, error: true);
        }
        finally
        {
            _pairingCode = null;
            UpdateHelpDeskPage();
        }
    }

    private async Task TestHelpDeskAsync()
    {
        _helpDeskTest.Enabled = false;
        _helpDeskTestResult.ForeColor = SystemColors.GrayText;
        _helpDeskTestResult.Text = "Connecting…";
        try
        {
            string agent = await _helpDesk.TestAsync();
            _helpDeskTestResult.Text = "✓ Connected as " + agent;
        }
        catch (HelpDeskException ex)
        {
            _helpDeskTestResult.ForeColor = Theme.Colors.Danger;
            _helpDeskTestResult.Text = ex.Message;
        }
        finally
        {
            _helpDeskTest.Enabled = true;
        }
    }

    // ---- phone or headset ----

    private void LoadPhones()
    {
        _syncingPhone = true;
        try
        {
            _phoneDevice.Items.Clear();
            _phoneDevice.Items.Add(WindowsDefaults);
            foreach (var phone in AudioSource.ListPhones()) _phoneDevice.Items.Add(phone);
        }
        finally
        {
            _syncingPhone = false;
        }
        SyncPhone();
    }

    /// <summary>Shows which phone the Transcription page's microphone and sound match, if any.</summary>
    private void SyncPhone()
    {
        if (_syncingPhone) return;
        _syncingPhone = true;
        try
        {
            string mic = (_microphone.SelectedItem as MicItem)?.Id ?? "";
            string output = _computerAudio.Checked ? (_computerAudioDevice.SelectedItem as MicItem)?.Id ?? "" : "\0";
            var match = _phoneDevice.Items.OfType<PhoneDevice>().FirstOrDefault(p => p != AsOnTranscriptionPage && p.MicrophoneId == mic && p.OutputId == output);
            if (match == null)
            {
                if (!_phoneDevice.Items.Contains(AsOnTranscriptionPage)) _phoneDevice.Items.Add(AsOnTranscriptionPage);
                match = AsOnTranscriptionPage;
            }
            else _phoneDevice.Items.Remove(AsOnTranscriptionPage);
            _phoneDevice.SelectedItem = match;
        }
        finally
        {
            _syncingPhone = false;
        }
    }

    private void PhonePicked()
    {
        if (_syncingPhone || _phoneDevice.SelectedItem is not PhoneDevice phone || phone == AsOnTranscriptionPage) return;
        _syncingPhone = true;
        try
        {
            SelectDevice(_microphone, phone.MicrophoneId);
            SelectDevice(_computerAudioDevice, phone.OutputId);
            _computerAudio.Checked = true;
        }
        finally
        {
            _syncingPhone = false;
        }
        SyncPhone();
        ShowStatus(phone == WindowsDefaults
            ? "Calls use the Windows default microphone and speakers. Press Save to keep it."
            : $"The microphone and the computer's sound now come from {phone.Name}. Press Save to keep it.", error: false);
    }
}
