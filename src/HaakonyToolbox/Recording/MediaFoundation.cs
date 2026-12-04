using System.Runtime.InteropServices;

namespace HaakonyToolbox.Recording;

/// <summary>
/// The small part of Windows Media Foundation the recorder needs: the sink writer (encode H.264 video and
/// AAC audio into an MP4) and the source reader (decode an MP4's frames, for GIFs). COM methods are called
/// through their vtable slots; slot numbers follow the interface order in mfobjects.h / mfreadwrite.h.
/// </summary>
internal static unsafe partial class Mf
{
    // ---- GUIDs ----
    public static readonly Guid MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    public static readonly Guid MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    public static readonly Guid MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    public static readonly Guid MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    public static readonly Guid MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    public static readonly Guid MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    public static readonly Guid MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-9538-4d61-acda-ea29c8c14456");
    public static readonly Guid MediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid MediaType_Audio = new("73647561-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    public static readonly Guid AudioFormat_AAC = new("00001610-0000-0010-8000-00aa00389b71");
    public static readonly Guid AudioFormat_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");
    public static readonly Guid SINK_WRITER_DISABLE_THROTTLING = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    public static readonly Guid SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");

    public const uint SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    public const uint SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    public const uint SOURCE_READERF_ENDOFSTREAM = 0x2;
    public const uint VideoInterlace_Progressive = 2;

    // ---- functions ----
    [LibraryImport("mfplat.dll")] private static partial int MFCreateAttributes(out nint attributes, uint initialSize);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMediaType(out nint mediaType);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateSample(out nint sample);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMemoryBuffer(uint maxLength, out nint buffer);
    [LibraryImport("mfreadwrite.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSinkWriterFromURL(string url, nint byteStream, nint attributes, out nint sinkWriter);
    [LibraryImport("mfreadwrite.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSourceReaderFromURL(string url, nint attributes, out nint sourceReader);

    public static void Startup() => NAudio.MediaFoundation.MediaFoundationApi.Startup();

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"Couldn't {what} (0x{hr:X8}).", hr);
    }

    private static nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    public static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
    }

    // ---- IMFAttributes (also IMFMediaType, IMFSample) ----
    public static nint CreateAttributes(uint size = 4) { Check(MFCreateAttributes(out var a, size), "create attributes"); return a; }
    public static nint CreateMediaType() { Check(MFCreateMediaType(out var t), "create a media type"); return t; }

    public static void SetUInt32(nint attrs, Guid key, uint value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(attrs, 21))(attrs, &key, value), "set a media attribute");

    public static void SetUInt64(nint attrs, Guid key, ulong value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(attrs, 22))(attrs, &key, value), "set a media attribute");

    public static void SetGuid(nint attrs, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(attrs, 24))(attrs, &key, &value), "set a media attribute");

    public static ulong GetUInt64(nint attrs, Guid key)
    {
        ulong value;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Slot(attrs, 8))(attrs, &key, &value), "read a media attribute");
        return value;
    }

    public static bool TryGetUInt32(nint attrs, Guid key, out uint value)
    {
        uint v;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(attrs, 7))(attrs, &key, &v);
        value = v;
        return hr >= 0;
    }

    public static void SetSize(nint attrs, Guid key, uint high, uint low) => SetUInt64(attrs, key, ((ulong)high << 32) | low);

    // ---- IMFSample ----
    public static nint CreateSample() { Check(MFCreateSample(out var s), "create a sample"); return s; }
    public static void SetSampleTime(nint sample, long time) =>
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 36))(sample, time), "time a sample");
    public static void SetSampleDuration(nint sample, long duration) =>
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(sample, 38))(sample, duration), "time a sample");
    public static void AddBuffer(nint sample, nint buffer) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(sample, 42))(sample, buffer), "fill a sample");
    public static nint ConvertToContiguousBuffer(nint sample)
    {
        nint buffer;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(sample, 41))(sample, &buffer), "read a sample");
        return buffer;
    }

    // ---- IMFMediaBuffer ----
    public static nint CreateBuffer(int length) { Check(MFCreateMemoryBuffer((uint)length, out var b), "create a buffer"); return b; }
    public static byte* Lock(nint buffer, out int length)
    {
        byte* data;
        uint max, current;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, &data, &max, &current), "lock a buffer");
        length = (int)current;
        return data;
    }
    public static void Unlock(nint buffer) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(buffer, 4))(buffer);
    public static void SetCurrentLength(nint buffer, int length) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(buffer, 6))(buffer, (uint)length), "size a buffer");

    // ---- IMFSinkWriter ----
    public static nint CreateSinkWriter(string path, nint attributes)
    {
        Check(MFCreateSinkWriterFromURL(path, 0, attributes, out var writer), "start the video file");
        return writer;
    }
    public static uint AddStream(nint writer, nint mediaType)
    {
        uint index;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Slot(writer, 3))(writer, mediaType, &index), "add a stream to the video file");
        return index;
    }
    public static void SetInputMediaType(nint writer, uint stream, nint mediaType) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Slot(writer, 4))(writer, stream, mediaType, 0), "set the recording format");
    public static void BeginWriting(nint writer) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(writer, 5))(writer), "start writing the video file");
    public static void WriteSample(nint writer, uint stream, nint sample) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)Slot(writer, 6))(writer, stream, sample), "write to the video file");
    public static void FinalizeWriter(nint writer) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(writer, 11))(writer), "finish the video file");

    // ---- IMFSourceReader ----
    public static nint CreateSourceReader(string path, nint attributes)
    {
        Check(MFCreateSourceReaderFromURL(path, attributes, out var reader), "open the video");
        return reader;
    }
    public static void SetStreamSelection(nint reader, uint stream, bool selected) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, int, int>)Slot(reader, 4))(reader, stream, selected ? 1 : 0), "select a video stream");
    public static nint GetCurrentMediaType(nint reader, uint stream)
    {
        nint type;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(reader, 6))(reader, stream, &type), "read the video format");
        return type;
    }
    public static void SetCurrentMediaType(nint reader, uint stream, nint mediaType) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint*, nint, int>)Slot(reader, 7))(reader, stream, null, mediaType), "set the video format");
    /// <summary>The next sample (0 when none this time), its time in 100 ns units, and whether the stream has ended.</summary>
    public static nint ReadSample(nint reader, uint stream, out long time, out bool ended)
    {
        uint actual, flags;
        long timestamp;
        nint sample;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)Slot(reader, 9))(
            reader, stream, 0, &actual, &flags, &timestamp, &sample), "read the video");
        time = timestamp;
        ended = (flags & SOURCE_READERF_ENDOFSTREAM) != 0;
        return sample;
    }
}
