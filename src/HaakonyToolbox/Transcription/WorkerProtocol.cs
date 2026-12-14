using System.Runtime.InteropServices;

namespace HaakonyToolbox.Transcription;

internal enum WorkerMessageType : byte
{
    // app -> worker
    Transcribe = 1,
    Embed = 2,
    Generate = 3, // assistant worker: Text is the prompt; answered with Result

    // worker -> app
    Ready = 10,
    Result = 11,
    Failed = 12,
    Fatal = 13,
    Status = 14,
    Embedding = 15,
}

/// <summary>A message between the app and the speech worker process. Unused fields are empty.</summary>
/// <remarks>For Transcribe, Text is the language and Prompt the text that goes before the audio (see <see cref="SpeechPrompt"/>).</remarks>
internal sealed record WorkerMessage(WorkerMessageType Type, int Id = 0, string Text = "", float[]? Samples = null, string Prompt = "")
{
    public static WorkerMessage Transcribe(int id, string language, string prompt, float[] samples) => new(WorkerMessageType.Transcribe, id, language, samples, prompt);
    public static WorkerMessage Embed(int id, float[] samples) => new(WorkerMessageType.Embed, id, "", samples);
    public static WorkerMessage Generate(int id, string prompt) => new(WorkerMessageType.Generate, id, prompt);
    public static WorkerMessage Embedding(int id, float[] vector) => new(WorkerMessageType.Embedding, id, "", vector);
    public static WorkerMessage Ready(string device) => new(WorkerMessageType.Ready, 0, device);
    public static WorkerMessage Result(int id, string text) => new(WorkerMessageType.Result, id, text);
    public static WorkerMessage Failed(int id, string message) => new(WorkerMessageType.Failed, id, message);
    public static WorkerMessage Fatal(string message) => new(WorkerMessageType.Fatal, 0, message);
    public static WorkerMessage Status(string text) => new(WorkerMessageType.Status, 0, text);
}

/// <summary>Binary framing over the worker's stdin/stdout: type byte, id, UTF-8 text, then samples.</summary>
internal static class WorkerProtocol
{
    private const int MaxSamples = 16_000 * 60 * 5; // 5 minutes; chunks are at most ~30 s

    public static void Write(BinaryWriter writer, WorkerMessage message)
    {
        writer.Write((byte)message.Type);
        writer.Write(message.Id);
        writer.Write(message.Text);
        writer.Write(message.Prompt);
        var samples = message.Samples ?? [];
        writer.Write(samples.Length);
        writer.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        writer.Flush();
    }

    /// <summary>Null at a clean end of stream.</summary>
    public static WorkerMessage? Read(BinaryReader reader)
    {
        int type = reader.BaseStream.ReadByte();
        if (type < 0) return null;
        int id = reader.ReadInt32();
        string text = reader.ReadString();
        string prompt = reader.ReadString();
        int count = reader.ReadInt32();
        if (count is < 0 or > MaxSamples) throw new InvalidDataException($"Bad sample count {count}.");
        var samples = count == 0 ? null : new float[count];
        if (samples != null) reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
        return new WorkerMessage((WorkerMessageType)type, id, text, samples, prompt);
    }
}
