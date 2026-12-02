using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace HaakonyToolbox.Transcription;

/// <summary>
/// Turns a stretch of speech into a voice fingerprint (a 512-number vector; the same voice gives
/// similar vectors) with WeSpeaker's CAM++ model on the CPU through OpenVINO's C API. Runs in the
/// speech worker process.
/// </summary>
internal sealed partial class SpeakerEmbedder : IDisposable
{
    private const string Lib = "openvino_c";
    private const int F32 = 4; // ov_element_type_e: DYNAMIC, BOOLEAN, BF16, F16, F32, …

    [StructLayout(LayoutKind.Sequential)]
    private struct OvShape
    {
        public long Rank;
        public nint Dims;
    }

    [LibraryImport(Lib)] private static partial int ov_core_create(out nint core);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int ov_core_read_model(nint core, string modelPath, string? binPath, out nint model);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int ov_core_compile_model(nint core, nint model, string device, nuint propertyArgsSize, out nint compiled);
    [LibraryImport(Lib)] private static partial int ov_compiled_model_create_infer_request(nint compiled, out nint request);
    [LibraryImport(Lib)] private static partial int ov_tensor_create_from_host_ptr(int type, OvShape shape, nint hostPtr, out nint tensor);
    [LibraryImport(Lib)] private static partial int ov_infer_request_set_input_tensor_by_index(nint request, nuint index, nint tensor);
    [LibraryImport(Lib)] private static partial int ov_infer_request_infer(nint request);
    [LibraryImport(Lib)] private static partial int ov_infer_request_get_output_tensor_by_index(nint request, nuint index, out nint tensor);
    [LibraryImport(Lib)] private static partial int ov_tensor_data(nint tensor, out nint data);
    [LibraryImport(Lib)] private static partial int ov_tensor_get_size(nint tensor, out nuint size);
    [LibraryImport(Lib)] private static partial void ov_tensor_free(nint tensor);
    [LibraryImport(Lib)] private static partial void ov_infer_request_free(nint request);
    [LibraryImport(Lib)] private static partial void ov_compiled_model_free(nint compiled);
    [LibraryImport(Lib)] private static partial void ov_model_free(nint model);
    [LibraryImport(Lib)] private static partial void ov_core_free(nint core);

    private readonly nint _core;
    private readonly nint _model;
    private readonly nint _compiled;
    private readonly nint _request;

    /// <summary>Less speech than this gives an unreliable fingerprint; such pieces aren't fingerprinted.</summary>
    public const double MinSeconds = 0.8;

    public SpeakerEmbedder(string modelPath)
    {
        try
        {
            WhisperNative.Check(ov_core_create(out _core), "start OpenVINO");
            WhisperNative.Check(ov_core_read_model(_core, modelPath, null, out _model), "read the speaker model");
            WhisperNative.Check(ov_core_compile_model(_core, _model, "CPU", 0, out _compiled), "prepare the speaker model");
            WhisperNative.Check(ov_compiled_model_create_infer_request(_compiled, out _request), "prepare the speaker model");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The fingerprint of 16 kHz mono speech, scaled to length 1; empty if it's too short.</summary>
    public unsafe float[] Embed(float[] samples)
    {
        if (samples.Length < MinSeconds * Resampler.TargetRate) return [];
        float[] features = Fbank.Compute(RepeatToLength(samples, ModelMinSamples), out int frames);
        if (frames == 0) return [];

        long* dims = stackalloc long[] { 1, frames, Fbank.Bins };
        nint input = 0, output = 0;
        fixed (float* data = features)
        {
            try
            {
                WhisperNative.Check(ov_tensor_create_from_host_ptr(F32, new OvShape { Rank = 3, Dims = (nint)dims }, (nint)data, out input), "prepare the audio");
                WhisperNative.Check(ov_infer_request_set_input_tensor_by_index(_request, 0, input), "prepare the audio");
                WhisperNative.Check(ov_infer_request_infer(_request), "recognise the speaker");
                WhisperNative.Check(ov_infer_request_get_output_tensor_by_index(_request, 0, out output), "recognise the speaker");
                WhisperNative.Check(ov_tensor_get_size(output, out nuint size), "recognise the speaker");
                WhisperNative.Check(ov_tensor_data(output, out nint values), "recognise the speaker");
                var embedding = new ReadOnlySpan<float>((void*)values, (int)size).ToArray();
                return Normalize(embedding);
            }
            finally
            {
                if (output != 0) ov_tensor_free(output);
                if (input != 0) ov_tensor_free(input);
            }
        }
    }

    /// <summary>The model pools over about 2 s (200 feature frames), so shorter speech fails; repeating
    /// it to that length, as WeSpeaker does, gives a usable fingerprint.</summary>
    private const int ModelMinSamples = Resampler.TargetRate * 21 / 10; // 2.1 s

    internal static float[] RepeatToLength(float[] samples, int length)
    {
        if (samples.Length >= length || samples.Length == 0) return samples;
        var result = new float[length];
        for (int i = 0; i < length; i += samples.Length)
            Array.Copy(samples, 0, result, i, Math.Min(samples.Length, length - i));
        return result;
    }

    internal static float[] Normalize(float[] v)
    {
        double norm = Math.Sqrt(v.Sum(x => (double)x * x));
        if (norm > 0)
            for (int i = 0; i < v.Length; i++) v[i] = (float)(v[i] / norm);
        return v;
    }

    public void Dispose()
    {
        if (_request != 0) ov_infer_request_free(_request);
        if (_compiled != 0) ov_compiled_model_free(_compiled);
        if (_model != 0) ov_model_free(_model);
        if (_core != 0) ov_core_free(_core);
    }
}
