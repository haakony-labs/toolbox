using HaakonyToolbox.Ui;

namespace HaakonyToolbox.Transcription;

/// <summary>One-time download of the speech runtime and the chosen model, with progress.</summary>
internal sealed class SpeechSetupForm : Form
{
    private readonly SpeechAssets _assets;
    private readonly SpeechModel _model;
    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
    private readonly ProgressBar _progress = new() { Width = 420, Height = 18, Margin = new Padding(3, 6, 3, 3) };
    private readonly ModernButton _download = new("Download", ButtonKind.Accent, Glyphs.Download);
    private readonly ModernButton _cancel = new("Cancel");
    private readonly bool _speakers;
    private readonly SpeechModel? _extraModel; // Best accuracy's model for finished sentences
    private CancellationTokenSource? _cts;

    public SpeechSetupForm(SpeechAssets assets, SpeechModel model, Icon icon, bool includeSpeakers = false, SpeechModel? extraModel = null)
    {
        _assets = assets;
        _model = model;
        _speakers = includeSpeakers && !assets.IsSpeakerRecognitionInstalled;
        _extraModel = extraModel != null && !assets.IsModelInstalled(extraModel) ? extraModel : null;
        bool assistant = model == Assistant.AssistantBackends.LocalModel;
        Text = assistant ? "Set up the call assistant" : "Set up transcription";
        Icon = icon;
        Theme.Apply(this);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(LogicalToDeviceUnits(20));
        ShowInTaskbar = true;

        long mb = (assets.IsRuntimeInstalled ? 0 : SpeechAssets.RuntimeDownloadBytes / 1_000_000) + (assets.IsModelInstalled(model) ? 0 : model.SizeMB);
        var items = new List<string>();
        if (!assets.IsRuntimeInstalled) items.Add($"• Intel OpenVINO speech runtime ({SpeechAssets.RuntimeDownloadBytes / 1_000_000} MB, unpacks to about 220 MB)");
        if (!assets.IsModelInstalled(model))
            items.Add(assistant ? $"• {model.Name} language model, from Alibaba's Qwen team in Intel's OpenVINO format ({model.SizeMB:N0} MB)"
                                : $"• Whisper {model.Name} speech model ({model.SizeMB} MB)");
        if (_speakers)
        {
            mb += (SpeechAssets.SpeakerDownloadBytes + SpeechAssets.OnnxReaderDownloadBytes) / 1_000_000;
            items.Add($"• Speaker recognition: WeSpeaker voice model and OpenVINO's ONNX reader ({(SpeechAssets.SpeakerDownloadBytes + SpeechAssets.OnnxReaderDownloadBytes) / 1_000_000} MB)");
        }
        if (_extraModel != null)
        {
            mb += _extraModel.SizeMB;
            items.Add($"• Best accuracy: Whisper {_extraModel.Name} for the finished sentences ({_extraModel.SizeMB:N0} MB)");
        }

        var intro = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(LogicalToDeviceUnits(460), 0),
            Text = (assistant
                       ? "With \"On this PC\" the call assistant's language model runs on this PC, on its graphics chip. Nothing from your calls is sent anywhere.\n\n"
                       : "Transcription runs entirely on this PC, on its graphics chip (or NPU, if you choose it in Settings). Nothing you record is sent anywhere.\n\n") +
                   $"It needs a one-time download of about {mb:N0} MB:\n{string.Join("\n", items)}\n\n" +
                   $"Files are checked against their published checksums and kept in {assets.Root}.",
        };

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 10, 0, 0),
        };
        buttons.Controls.AddRange([_cancel, _download]);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Padding.Left, Padding.Top) };
        layout.Controls.AddRange([intro, _status, _progress, buttons]);
        Controls.Add(layout);
        _progress.Visible = false;

        AcceptButton = _download;
        CancelButton = _cancel;
        _download.Click += async (_, _) => await DownloadAsync();
        _cancel.Click += (_, _) =>
        {
            if (_cts != null) _cts.Cancel();
            else Close();
        };
    }

    private async Task DownloadAsync()
    {
        _download.Enabled = false;
        _progress.Visible = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            if (p.Total > 0)
            {
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = (int)Math.Clamp(p.Done * 1000 / p.Total, 0, 1000);
                _status.Text = $"{p.Stage}: {p.Done / 1_000_000:N0} of {p.Total / 1_000_000:N0} MB";
            }
            else
            {
                _progress.Style = ProgressBarStyle.Marquee;
                _status.Text = p.Stage + "…";
            }
        });
        _progress.Maximum = 1000;
        DialogResult result;
        try
        {
            using var http = SpeechAssets.CreateHttpClient();
            await _assets.InstallRuntimeAsync(http, progress, _cts.Token);
            await _assets.InstallModelAsync(http, _model, progress, _cts.Token);
            if (_speakers) await _assets.InstallSpeakerRecognitionAsync(http, progress, _cts.Token);
            if (_extraModel != null) await _assets.InstallModelAsync(http, _extraModel, progress, _cts.Token);
            result = DialogResult.OK;
        }
        catch (OperationCanceledException)
        {
            result = DialogResult.Cancel;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _status.ForeColor = Theme.Colors.Danger;
            _status.Text = "Download failed: " + ex.Message;
            _progress.Visible = false;
            _download.Text = "Try again";
            _download.Enabled = true;
            return;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
        }
        DialogResult = result; // closes the dialog
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_cts != null)
        {
            // Stop the download first; DownloadAsync closes the form once it has.
            _cts.Cancel();
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }
}
