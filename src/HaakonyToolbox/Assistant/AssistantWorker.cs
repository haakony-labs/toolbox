using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using HaakonyToolbox.Transcription;

namespace HaakonyToolbox.Assistant;

/// <summary>
/// Entry point of the assistant worker: the same exe started with <see cref="Argument"/>, running the
/// local language model with OpenVINO GenAI's LLM pipeline. Like the speech worker it is its own process,
/// so a driver crash can't take the app down and its memory is given back when the call ends.
/// </summary>
internal static class AssistantWorker
{
    public const string Argument = "--assistant-worker";
    private const int MaxNewTokens = 900;

    /// <summary>args: runtime folder, model folder, cache folder.</summary>
    public static int Run(string[] args)
    {
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        using var input = new BinaryReader(Console.OpenStandardInput());
        if (args.Length != 3)
        {
            WorkerProtocol.Write(output, WorkerMessage.Fatal("The assistant worker was started with the wrong arguments."));
            return 2;
        }
        string runtimeDir = args[0], modelDir = args[1], cacheDir = args[2];
        nint pipeline = 0;
        try
        {
            WhisperNative.UseRuntime(runtimeDir);
            Directory.CreateDirectory(cacheDir);
            var errors = new List<string>();
            string used = "";
            // The GPU first: quick enough to keep up with a call. The NPU would need a model built for it.
            foreach (string device in new[] { "GPU", "CPU" })
            {
                WorkerProtocol.Write(output, WorkerMessage.Status(device == "GPU"
                    ? "Loading the assistant model on the GPU (the first time takes a minute or two)…"
                    : "Loading the assistant model on the CPU…"));
                int status = LlmNative.PipelineCreate(modelDir, device, 2, out pipeline, "CACHE_DIR", cacheDir);
                if (status == WhisperNative.OK)
                {
                    used = device;
                    break;
                }
                errors.Add($"{device}: status {status}");
                pipeline = 0;
            }
            if (pipeline == 0)
            {
                WorkerProtocol.Write(output, WorkerMessage.Fatal("Couldn't load the assistant model (" + string.Join(", ", errors) + ")."));
                return 1;
            }
            WorkerProtocol.Write(output, WorkerMessage.Ready(used));

            while (WorkerProtocol.Read(input) is { } message)
            {
                if (message.Type != WorkerMessageType.Generate) continue;
                try
                {
                    WorkerProtocol.Write(output, WorkerMessage.Result(message.Id, Generate(pipeline, message.Text)));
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
            WorkerProtocol.Write(output, WorkerMessage.Fatal("The OpenVINO runtime is missing or damaged: " + ex.Message));
            return 1;
        }
        catch (IOException)
        {
            return 0; // the app went away
        }
        finally
        {
            if (pipeline != 0) LlmNative.PipelineFree(pipeline);
        }
    }

    private static unsafe string Generate(nint pipeline, string prompt)
    {
        WhisperNative.Check(LlmNative.PipelineGetGenerationConfig(pipeline, out nint config), "read the model settings");
        nint results = 0;
        try
        {
            WhisperNative.Check(LlmNative.ConfigSetMaxNewTokens(config, MaxNewTokens), "set the answer length");
            WhisperNative.Check(LlmNative.PipelineGenerate(pipeline, prompt, config, 0, out results), "generate an answer");
            return ReadResultText(results).Trim();
        }
        finally
        {
            if (results != 0) LlmNative.ResultsFree(results);
            LlmNative.ConfigFree(config);
        }
    }

    private static unsafe string ReadResultText(nint results)
    {
        nuint size = 0;
        WhisperNative.Check(LlmNative.ResultsGetString(results, null, ref size), "read the answer");
        if (size == 0) return "";
        var buffer = new byte[(int)size];
        fixed (byte* p = buffer)
            WhisperNative.Check(LlmNative.ResultsGetString(results, p, ref size), "read the answer");
        int length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
    }
}

/// <summary>P/Invoke into OpenVINO GenAI's LLM pipeline C API (openvino_genai_c.dll, resolved from the
/// runtime folder by <see cref="WhisperNative.UseRuntime"/>).</summary>
internal static partial class LlmNative
{
    // ov_genai_llm_pipeline_create is variadic; see the note in WhisperNative.
    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_llm_pipeline_create", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int PipelineCreate(string modelsPath, string device, nuint propertyArgsSize, out nint pipeline,
                                             string key1, string value1);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_llm_pipeline_free")]
    public static partial void PipelineFree(nint pipeline);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_llm_pipeline_get_generation_config")]
    public static partial int PipelineGetGenerationConfig(nint pipeline, out nint config);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_llm_pipeline_generate", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int PipelineGenerate(nint pipeline, string inputs, nint config, nint streamer, out nint results);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_generation_config_set_max_new_tokens")]
    public static partial int ConfigSetMaxNewTokens(nint config, nuint value);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_generation_config_free")]
    public static partial void ConfigFree(nint config);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_decoded_results_get_string")]
    public static unsafe partial int ResultsGetString(nint results, byte* output, ref nuint outputSize);

    [LibraryImport(WhisperNative.Library, EntryPoint = "ov_genai_decoded_results_free")]
    public static partial void ResultsFree(nint results);
}
