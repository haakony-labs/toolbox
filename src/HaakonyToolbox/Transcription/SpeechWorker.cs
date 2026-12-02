namespace HaakonyToolbox.Transcription;

/// <summary>
/// Entry point of the speech worker: the same exe started with <see cref="Argument"/>. Running the
/// native speech runtime in its own process keeps the tray app alive if a driver or the runtime
/// crashes, and gives all its memory back when transcription stops.
/// </summary>
internal static class SpeechWorker
{
    public const string Argument = "--speech-worker";

    /// <summary>Devices to try, in order, for Automatic:
    /// <list type="bullet">
    /// <item>Preparing a large model for the NPU the first time can take the better part of an hour, so the NPU is
    /// only used once the model has been prepared for it (by choosing NPU in Settings once).</item>
    /// <item>The NPU build of Whisper can't take a prompt, and automatic language detection needs one to stay on
    /// the right language (see <see cref="SpeechPrompt"/>), so with detection the GPU is used.</item>
    /// </list></summary>
    public static string[] DevicesToTry(SpeechDevice device, bool npuPrepared, bool detectsLanguage) => device switch
    {
        SpeechDevice.Npu => ["NPU"],
        SpeechDevice.Gpu => ["GPU"],
        SpeechDevice.Cpu => ["CPU"],
        _ when npuPrepared && !detectsLanguage => ["NPU", "GPU", "CPU"],
        _ => ["GPU", "CPU"],
    };

    /// <summary>Written after a model loaded on the NPU, so its compiled copy is in the cache.</summary>
    public static string NpuMarker(string cacheDir, string modelDir) =>
        Path.Combine(cacheDir, "npu-ready-" + Path.GetFileName(Path.TrimEndingDirectorySeparator(modelDir)) + ".txt");

    /// <summary>args: runtime folder, model folder, device, cache folder, "detect" or "fixed" language,
    /// speaker model file ("" without speaker recognition).</summary>
    public static int Run(string[] args)
    {
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        using var input = new BinaryReader(Console.OpenStandardInput());
        if (args.Length != 6 || !Enum.TryParse<SpeechDevice>(args[2], ignoreCase: true, out var device))
        {
            WorkerProtocol.Write(output, WorkerMessage.Fatal("The speech worker was started with the wrong arguments."));
            return 2;
        }
        string runtimeDir = args[0], modelDir = args[1], cacheDir = args[3];
        bool detectsLanguage = args[4] == "detect";
        string speakerModel = args[5];
        SpeakerEmbedder? embedder = null;

        nint pipeline = 0;
        try
        {
            WhisperNative.UseRuntime(runtimeDir);
            Directory.CreateDirectory(cacheDir);
            var errors = new List<string>();
            string used = "";
            string npuMarker = NpuMarker(cacheDir, modelDir);
            foreach (string candidate in DevicesToTry(device, File.Exists(npuMarker), detectsLanguage))
            {
                WorkerProtocol.Write(output, WorkerMessage.Status(candidate switch
                {
                    "NPU" => "Preparing the speech model for the NPU (the first time can take half an hour or more)…",
                    "GPU" => "Preparing the speech model for the GPU (the first time takes a little longer)…",
                    _ => "Loading the speech model…",
                }));
                // CACHE_DIR keeps the compiled model, so later starts are quick.
                int status = WhisperNative.PipelineCreate(modelDir, candidate, 2, out pipeline, "CACHE_DIR", cacheDir);
                if (status == WhisperNative.OK)
                {
                    used = candidate;
                    if (candidate == "NPU") File.WriteAllText(npuMarker, DateTime.Now.ToString("O"));
                    break;
                }
                errors.Add($"{candidate}: status {status}");
                pipeline = 0;
            }
            if (pipeline == 0)
            {
                WorkerProtocol.Write(output, WorkerMessage.Fatal("Couldn't load the speech model (" + string.Join(", ", errors) + ")."));
                return 1;
            }
            WorkerProtocol.Write(output, WorkerMessage.Ready(used));

            bool promptsWork = true; // the NPU build of Whisper rejects prompts (status -17)
            while (WorkerProtocol.Read(input) is { } message)
            {
                if (message.Type == WorkerMessageType.Embed)
                {
                    try
                    {
                        embedder ??= speakerModel.Length > 0 ? new SpeakerEmbedder(speakerModel) : throw new SpeechEngineException("Speaker recognition isn't set up.");
                        WorkerProtocol.Write(output, WorkerMessage.Embedding(message.Id, embedder.Embed(message.Samples ?? [])));
                    }
                    catch (SpeechEngineException ex)
                    {
                        WorkerProtocol.Write(output, WorkerMessage.Failed(message.Id, ex.Message));
                    }
                    continue;
                }
                if (message.Type != WorkerMessageType.Transcribe) continue;
                try
                {
                    string prompt = promptsWork ? message.Prompt : "";
                    string text;
                    try
                    {
                        text = Transcribe(pipeline, message.Samples ?? [], message.Text, prompt);
                    }
                    catch (SpeechEngineException) when (prompt.Length > 0)
                    {
                        promptsWork = false; // retry without, and stop sending it
                        text = Transcribe(pipeline, message.Samples ?? [], message.Text, "");
                    }
                    WorkerProtocol.Write(output, WorkerMessage.Result(message.Id, text));
                }
                catch (SpeechEngineException ex)
                {
                    WorkerProtocol.Write(output, WorkerMessage.Failed(message.Id, ex.Message));
                }
            }
            return 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            WorkerProtocol.Write(output, WorkerMessage.Fatal("The speech runtime is missing or damaged: " + ex.Message));
            return 1;
        }
        catch (IOException)
        {
            return 0; // the app went away
        }
        finally
        {
            embedder?.Dispose();
            if (pipeline != 0) WhisperNative.PipelineFree(pipeline);
        }
    }

    private static unsafe string Transcribe(nint pipeline, float[] samples, string language, string prompt)
    {
        if (samples.Length == 0) return "";
        WhisperNative.Check(WhisperNative.PipelineGetGenerationConfig(pipeline, out nint config), "read the model settings");
        nint results = 0;
        try
        {
            WhisperNative.Check(WhisperNative.ConfigSetTask(config, "transcribe"), "set the task");
            WhisperNative.Check(WhisperNative.ConfigSetLanguage(config, ToLanguageToken(language)), "set the language");
            WhisperNative.Check(WhisperNative.ConfigSetInitialPrompt(config, prompt.Length > 0 ? prompt : null), "set the prompt");
            fixed (float* p = samples)
                WhisperNative.Check(WhisperNative.PipelineGenerate(pipeline, p, (nuint)samples.Length, config, out results), "transcribe");
            return WhisperNative.ReadResultText(results).Trim();
        }
        finally
        {
            if (results != 0) WhisperNative.ResultsFree(results);
            WhisperNative.ConfigFree(config);
        }
    }

    /// <summary>Whisper's language token, e.g. "no" → "&lt;|no|&gt;"; null lets the model detect it.</summary>
    public static string? ToLanguageToken(string language) =>
        string.IsNullOrWhiteSpace(language) || language == SpeechLanguage.Auto ? null : $"<|{language}|>";
}
