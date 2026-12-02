using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;

namespace HaakonyToolbox.Transcription;

/// <summary>P/Invoke into Intel's OpenVINO GenAI C API (openvino_genai_c.dll). Only loaded by the
/// speech worker process; the DLL is resolved from the downloaded runtime folder.</summary>
internal static partial class WhisperNative
{
    public const string Library = "openvino_genai_c";
    private const string CoreLibrary = "openvino_c";
    public const int OK = 0;

    // ov_genai_whisper_pipeline_create is variadic (key/value property strings). On x64 Windows,
    // variadic pointer arguments are passed exactly like fixed ones, so fixed-arity imports work.
    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_pipeline_create", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int PipelineCreate(string modelsPath, string device, nuint propertyArgsSize, out nint pipeline);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_pipeline_create", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int PipelineCreate(string modelsPath, string device, nuint propertyArgsSize, out nint pipeline,
                                             string key1, string value1);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_pipeline_free")]
    public static partial void PipelineFree(nint pipeline);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_pipeline_get_generation_config")]
    public static partial int PipelineGetGenerationConfig(nint pipeline, out nint config);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_pipeline_generate")]
    public static unsafe partial int PipelineGenerate(nint pipeline, float* rawSpeech, nuint rawSpeechSize, nint config, out nint results);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_generation_config_free")]
    public static partial void ConfigFree(nint config);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_generation_config_set_language", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ConfigSetLanguage(nint config, string? language);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_generation_config_set_initial_prompt", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ConfigSetInitialPrompt(nint config, string? prompt);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_generation_config_set_task", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ConfigSetTask(nint config, string task);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_decoded_results_get_string")]
    public static unsafe partial int ResultsGetString(nint results, byte* output, ref nuint outputSize);

    [LibraryImport(Library, EntryPoint = "ov_genai_whisper_decoded_results_free")]
    public static partial void ResultsFree(nint results);

    [LibraryImport(CoreLibrary, EntryPoint = "ov_get_last_err_msg")]
    private static partial nint GetLastErrorMessage();

    [LibraryImport("kernel32.dll", EntryPoint = "SetDllDirectoryW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDllDirectory(string path);

    /// <summary>Points the native loader at the runtime folder so openvino_genai_c.dll and its
    /// dependencies (openvino.dll, tbb12.dll, the device plugins…) all load from there.</summary>
    public static void UseRuntime(string runtimeDir)
    {
        SetDllDirectory(runtimeDir);
        NativeLibrary.SetDllImportResolver(typeof(WhisperNative).Assembly, (name, _, _) =>
            name is Library or CoreLibrary
                ? NativeLibrary.Load(Path.Combine(runtimeDir, name + ".dll"))
                : 0);
    }

    public static unsafe string ReadResultText(nint results)
    {
        nuint size = 0;
        Check(ResultsGetString(results, null, ref size), "read the transcription");
        if (size == 0) return "";
        var buffer = new byte[(int)size];
        fixed (byte* p = buffer)
            Check(ResultsGetString(results, p, ref size), "read the transcription");
        int length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
    }

    public static void Check(int status, string what)
    {
        if (status == OK) return;
        string detail = "";
        try
        {
            nint message = GetLastErrorMessage();
            if (message != 0) detail = Marshal.PtrToStringUTF8(message) ?? "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // older runtimes don't have it
        }
        throw new SpeechEngineException($"Couldn't {what} (OpenVINO status {status}){(detail.Length > 0 ? ": " + detail.Trim() : ".")}");
    }
}

internal sealed class SpeechEngineException(string message) : Exception(message);
