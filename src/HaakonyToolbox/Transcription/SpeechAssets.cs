using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace HaakonyToolbox.Transcription;

internal readonly record struct DownloadProgress(string Stage, long Done, long Total);

/// <summary>
/// The speech runtime (Intel OpenVINO GenAI) and the Whisper models are too big to ship inside the exe,
/// so they are downloaded once, verified against pinned SHA-256 hashes, and kept under
/// %LOCALAPPDATA%\Haakony Toolbox\Speech.
/// </summary>
internal sealed class SpeechAssets(string root)
{
    public const string RuntimeVersion = "2026.4.1";
    private const string RuntimeArchive = "openvino_genai_windows_2026.4.1.0_x86_64.zip";
    private const string RuntimeUrl = "https://storage.openvinotoolkit.org/repositories/openvino_genai/packages/2026.4.1/windows/" + RuntimeArchive;
    private const string RuntimeSha256 = "437dc85e0fa60d2231b28f323c9b06ee27bc5eb4d3285fb266f9dd5fb012d0b8";
    public const long RuntimeDownloadBytes = 254_143_615;
    private const string Marker = "installed.txt";

    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Haakony Toolbox", "Speech");

    public string Root { get; } = root;
    public string RuntimeDir => Path.Combine(Root, "runtime", RuntimeVersion);
    public string CacheDir => Path.Combine(Root, "cache");
    public string ModelDir(SpeechModel model) => Path.Combine(Root, "models", model.FolderName);

    // Speaker recognition: WeSpeaker's CAM++ voice-fingerprint model (Apache-2.0), and OpenVINO's ONNX
    // reader, which the main runtime download leaves out. Both pinned by SHA-256.
    private const string SpeakerRepo = "Wespeaker/wespeaker-voxceleb-campplus-LM";
    private const string SpeakerRevision = "c5e01c6fcffcce160861e7e79782828320192b5c";
    private const string SpeakerFile = "voxceleb_CAM++_LM.onnx";
    private const string SpeakerSha256 = "1068e4ac3a76bb9c769e6816ef30bf89363f6e966f1d938210cb8ed4038f8e93";
    public const long SpeakerDownloadBytes = 29_292_449;
    private const string OnnxReader = "openvino_onnx_frontend.dll";
    private const string OnnxReaderEntry = "openvino_genai_windows_2026.4.1.0_x86_64/runtime/bin/intel64/Release/" + OnnxReader;
    private const string OnnxReaderSha256 = "b4c4eaeace4feafb8105674f956279cfc7b13e0df8843d93b8603abdcaaab565";
    public const long OnnxReaderDownloadBytes = 1_905_609; // compressed size inside the archive

    public string SpeakerModelPath => Path.Combine(Root, "speakers", "campplus-voxceleb-lm.onnx");
    public bool IsSpeakerRecognitionInstalled =>
        File.Exists(SpeakerModelPath) && new FileInfo(SpeakerModelPath).Length == SpeakerDownloadBytes
        && File.Exists(Path.Combine(RuntimeDir, OnnxReader));

    /// <summary>Downloads what speaker recognition needs (about 31 MB), after the runtime is installed.</summary>
    public async Task InstallSpeakerRecognitionAsync(HttpClient http, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        string reader = Path.Combine(RuntimeDir, OnnxReader);
        if (!File.Exists(reader))
        {
            progress.Report(new DownloadProgress("Speaker recognition: ONNX reader", 0, 0));
            byte[] bytes;
            try
            {
                var url = new Uri(RuntimeUrl);
                var entries = await RemoteZip.ReadDirectoryAsync(http, url, RuntimeDownloadBytes, ct);
                if (!entries.TryGetValue(OnnxReaderEntry, out var entry))
                    throw new InvalidDataException("The ONNX reader isn't in the runtime archive.");
                bytes = await RemoteZip.ReadEntryAsync(http, url, entry, ct);
            }
            catch (NotSupportedException)
            {
                // The server won't send parts: take it from the whole archive instead.
                bytes = await ExtractFromFullArchiveAsync(http, OnnxReaderEntry, progress, ct);
            }
            if (!Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(OnnxReaderSha256, StringComparison.Ordinal))
                throw new InvalidDataException("The ONNX reader didn't match its expected checksum, so it wasn't used.");
            await File.WriteAllBytesAsync(reader, bytes, ct);
        }
        if (!File.Exists(SpeakerModelPath) || new FileInfo(SpeakerModelPath).Length != SpeakerDownloadBytes
            || !await HashMatchesAsync(SpeakerModelPath, SpeakerSha256, ct))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SpeakerModelPath)!);
            var url = new Uri($"https://huggingface.co/{SpeakerRepo}/resolve/{SpeakerRevision}/{Uri.EscapeDataString(SpeakerFile)}");
            await DownloadFileAsync(http, url, SpeakerModelPath, SpeakerSha256, SpeakerDownloadBytes, "Speaker recognition model", progress, ct);
        }
    }

    private async Task<byte[]> ExtractFromFullArchiveAsync(HttpClient http, string entryName, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        string archive = Path.Combine(Root, "downloads", RuntimeArchive);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        if (!File.Exists(archive) || !await HashMatchesAsync(archive, RuntimeSha256, ct))
            await DownloadFileAsync(http, new Uri(RuntimeUrl), archive, RuntimeSha256, RuntimeDownloadBytes, "Speech runtime (Intel OpenVINO)", progress, ct);
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var entry = zip.GetEntry(entryName) ?? throw new InvalidDataException($"{Path.GetFileName(entryName)} isn't in the runtime archive.");
            await using var stream = entry.Open();
            var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            return buffer.ToArray();
        }
        finally
        {
            File.Delete(archive);
        }
    }

    public bool IsRuntimeInstalled => File.Exists(Path.Combine(RuntimeDir, Marker));
    public bool IsModelInstalled(SpeechModel model) => File.Exists(Path.Combine(ModelDir(model), Marker));
    public bool IsReady(SpeechModel model) => IsRuntimeInstalled && IsModelInstalled(model);

    /// <summary>Space used by everything downloaded, in bytes.</summary>
    public long SizeOnDisk()
    {
        try
        {
            return Directory.Exists(Root)
                ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public void RemoveModel(SpeechModel model)
    {
        string dir = ModelDir(model);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        // Compiled copies of the model (NPU/GPU cache) are rebuilt on demand; clear them too.
        if (Directory.Exists(CacheDir)) Directory.Delete(CacheDir, recursive: true);
    }

    /// <summary>Deletes the runtime, all models and caches.</summary>
    public void RemoveAll()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    /// <summary>Which files of the runtime archive are kept, and under what name. Only the release
    /// build of the core, GenAI, tokenizers, the CPU/GPU/NPU plugins and TBB are needed; the debug
    /// build and the model-import frontends (ONNX, TensorFlow, PyTorch…) are skipped.</summary>
    public static string? RuntimeEntryTarget(string entryPath)
    {
        string path = entryPath.Replace('\\', '/');
        string name = Path.GetFileName(path);
        if (name.Length == 0) return null;

        if (path.Contains("/runtime/bin/intel64/Release/", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Equals("cache.json", StringComparison.OrdinalIgnoreCase)) return name; // GPU kernel tuning
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return null;
            // IR is the speech model's format; ONNX is the speaker model's.
            bool unusedFrontend = name.Contains("_frontend", StringComparison.OrdinalIgnoreCase)
                                  && !name.Equals("openvino_ir_frontend.dll", StringComparison.OrdinalIgnoreCase)
                                  && !name.Equals(OnnxReader, StringComparison.OrdinalIgnoreCase);
            return unusedFrontend ? null : name;
        }
        if (path.Contains("/runtime/3rdparty/tbb/bin/", StringComparison.OrdinalIgnoreCase))
        {
            bool wanted = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                          && !name.Contains("_debug", StringComparison.OrdinalIgnoreCase)
                          && !name.Contains("proxy", StringComparison.OrdinalIgnoreCase);
            return wanted ? name : null;
        }
        return null;
    }

    public async Task InstallRuntimeAsync(HttpClient http, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        if (IsRuntimeInstalled) return;
        string downloads = Path.Combine(Root, "downloads");
        Directory.CreateDirectory(downloads);
        string archive = Path.Combine(downloads, RuntimeArchive);

        const string stage = "Speech runtime (Intel OpenVINO)";
        if (!File.Exists(archive) || !await HashMatchesAsync(archive, RuntimeSha256, ct))
            await DownloadFileAsync(http, new Uri(RuntimeUrl), archive, RuntimeSha256, RuntimeDownloadBytes, stage, progress, ct);

        progress.Report(new DownloadProgress("Unpacking the speech runtime", 0, 0));
        Directory.CreateDirectory(RuntimeDir);
        await Task.Run(() =>
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (RuntimeEntryTarget(entry.FullName) is { } target)
                    entry.ExtractToFile(Path.Combine(RuntimeDir, target), overwrite: true);
            }
        }, ct);
        await File.WriteAllTextAsync(Path.Combine(RuntimeDir, Marker), RuntimeArchive, ct);
        File.Delete(archive);
    }

    public async Task InstallModelAsync(HttpClient http, SpeechModel model, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        if (IsModelInstalled(model)) return;
        string dir = ModelDir(model);
        Directory.CreateDirectory(dir);

        var files = await ListModelFilesAsync(http, model, ct);
        long total = files.Sum(f => f.Size);
        long before = 0;
        string stage = model == Assistant.AssistantBackends.LocalModel ? $"Assistant model ({model.Name})" : $"Speech model ({model.Name})";
        foreach (var file in files)
        {
            string target = Path.Combine(dir, file.Path);
            if (!IsComplete(target, file) || (file.Sha256 != null && !await HashMatchesAsync(target, file.Sha256, ct)))
            {
                var url = new Uri($"https://huggingface.co/{model.Repo}/resolve/{model.Revision}/{file.Path}");
                await DownloadFileAsync(http, url, target, file.Sha256, file.Size, stage, new OffsetProgress(before, total, progress), ct);
            }
            before += file.Size;
            progress.Report(new DownloadProgress(stage, before, total));
        }
        await File.WriteAllTextAsync(Path.Combine(dir, Marker), $"{model.Repo}@{model.Revision}", ct);
    }

    internal sealed record ModelFile(string Path, long Size, string? Sha256);

    private static bool IsComplete(string path, ModelFile file) => File.Exists(path) && new FileInfo(path).Length == file.Size;

    /// <summary>The file list of the pinned model revision; big files come with their SHA-256 (Git LFS id).</summary>
    private static async Task<List<ModelFile>> ListModelFilesAsync(HttpClient http, SpeechModel model, CancellationToken ct)
    {
        var url = new Uri($"https://huggingface.co/api/models/{model.Repo}/tree/{model.Revision}");
        await using var stream = await http.GetStreamAsync(url, ct);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseModelFiles(json.RootElement);
    }

    internal static List<ModelFile> ParseModelFiles(JsonElement tree)
    {
        var files = new List<ModelFile>();
        foreach (var item in tree.EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "file") continue;
            string path = item.GetProperty("path").GetString() ?? "";
            // Skip repo housekeeping, and anything that could escape the model folder.
            if (path is ".gitattributes" or "README.md" || path.Contains('/') || path.Contains('\\') || path.Contains("..")) continue;
            string? sha = item.TryGetProperty("lfs", out var lfs) && lfs.TryGetProperty("oid", out var oid) ? oid.GetString() : null;
            files.Add(new ModelFile(path, item.GetProperty("size").GetInt64(), sha));
        }
        return files;
    }

    private static async Task DownloadFileAsync(HttpClient http, Uri url, string target, string? sha256, long expectedSize,
                                                string stage, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        string partial = target + ".partial";
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? expectedSize;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                long lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    hash.AppendData(buffer, 0, read);
                    done += read;
                    if (done - lastReport > 512 * 1024 || done == total)
                    {
                        progress.Report(new DownloadProgress(stage, done, total));
                        lastReport = done;
                    }
                }
            }
            string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (sha256 != null && !actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                throw new InvalidDataException($"{Path.GetFileName(target)} didn't match its published checksum, so it wasn't used. Try again.");
            }
        }
        File.Move(partial, target, overwrite: true);
    }

    private static async Task<bool> HashMatchesAsync(string path, string sha256, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HaakonyToolbox",
            typeof(SpeechAssets).Assembly.GetName().Version?.ToString(3) ?? "1.0"));
        return http;
    }

    /// <summary>Maps one file's progress onto the progress of the whole model.</summary>
    private sealed class OffsetProgress(long offset, long total, IProgress<DownloadProgress> overall) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => overall.Report(value with { Done = offset + value.Done, Total = total });
    }
}
