using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyDot;

// Parakeet-TDT-0.6B-v2 (int8, NVIDIA, CC-BY-4.0) packaged by k2-fsa/sherpa-onnx. Downloaded on first use into data\speech\sherpa.
internal static class SherpaModel
{
    public const string Id = "parakeet-tdt-0.6b-v2-int8";
    public const string FolderName = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8";
    public const string Url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2";
    public const long ArchiveBytes = 482440461;
    public const string ArchiveSha256 = "6FC4426B54AA549A0019B8A75B8DEA59164E71790A37AC56A045AD57F915F714";
    public const string License = "CC-BY-4.0";
    public const string Attribution = "Speech recognition model: NVIDIA Parakeet-TDT-0.6B-v2 (CC-BY-4.0, https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2), converted to ONNX int8 by the k2-fsa/sherpa-onnx project (Apache-2.0). Runtime: sherpa-onnx (Apache-2.0).";

    // Names spoken to wake the assistant; fed to the decoder as contextual-biasing hotwords.
    public static readonly string[] Hotwords = ["Cortana", "Court Anna", "myDot"];

    public static string SherpaDirectory(string root) => Path.Combine(root, "data", "speech", "sherpa");
    public static string ModelDirectory(string root) => Path.Combine(SherpaDirectory(root), FolderName);
    public static string RecordPath(string root) => Path.Combine(SherpaDirectory(root), "models.json");
    public static string HotwordsPath(string root) => Path.Combine(ModelDirectory(root), "hotwords.txt");
    public static string BpeVocabPath(string root) => Path.Combine(ModelDirectory(root), "bpe.vocab");

    public static readonly string[] RequiredFiles = ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"];

    public static bool IsInstalled(string root)
    {
        var dir = ModelDirectory(root);
        return RequiredFiles.All(f => File.Exists(Path.Combine(dir, f)));
    }

    public static string HotwordsText() => string.Join("\n", Hotwords) + "\n";

    // The release ships no bpe.vocab; one derived from tokens.txt with equal scores makes the hotword encoder a longest-match.
    public static string BpeVocabText(string tokensText) =>
        string.Join("\n", tokensText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(l => l.Split(' ')[0] + "\t-1.0")) + "\n";

    public static void WriteSupportFiles(string root)
    {
        var dir = ModelDirectory(root);
        File.WriteAllText(HotwordsPath(root), HotwordsText());
        File.WriteAllText(BpeVocabPath(root), BpeVocabText(File.ReadAllText(Path.Combine(dir, "tokens.txt"))));
    }

    public static string? RecordedSha256(string root)
    {
        try
        {
            if (!File.Exists(RecordPath(root))) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(RecordPath(root)));
            return doc.RootElement.TryGetProperty("archiveSha256", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    public static async Task EnsureAsync(string root, Action<string> progress, CancellationToken token)
    {
        if (IsInstalled(root))
        {
            WriteSupportFiles(root);
            return;
        }
        var home = SherpaDirectory(root);
        Directory.CreateDirectory(home);
        var archive = Path.Combine(home, "parakeet-v2-int8.tar.bz2");
        var partial = archive + ".partial";
        string hash;
        if (File.Exists(archive) && new FileInfo(archive).Length == ArchiveBytes && (hash = await HashFileAsync(archive, token)).Equals(ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            progress("Using the downloaded Parakeet archive...");
        }
        else
        {
            try { File.Delete(archive); } catch { }
            progress("Downloading the Parakeet speech model (about 460 MB, one time)...");
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
            using var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? ArchiveBytes;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                var lastReport = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    hasher.AppendData(buffer, 0, read);
                    done += read;
                    var percent = (int)(done * 100 / Math.Max(1, total));
                    if (percent / 10 != lastReport / 10) { lastReport = percent; progress($"Downloading the Parakeet speech model: {percent}%"); }
                }
            }
            hash = Convert.ToHexString(hasher.GetHashAndReset());
            if (!hash.Equals(ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(partial); } catch { }
                throw new InvalidOperationException($"The downloaded Parakeet archive failed its SHA-256 check (got {hash}).");
            }
            File.Move(partial, archive, true);
        }
        progress("Unpacking the Parakeet speech model...");
        var staging = Path.Combine(home, "extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            var start = new ProcessStartInfo(tar) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            start.ArgumentList.Add("-xjf"); start.ArgumentList.Add(archive); start.ArgumentList.Add("-C"); start.ArgumentList.Add(staging);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("tar.exe could not be started.");
            var error = await process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException("Unpacking the speech model failed: " + error.Trim());
            var source = Path.Combine(staging, FolderName);
            if (!RequiredFiles.All(f => File.Exists(Path.Combine(source, f)))) throw new InvalidOperationException("The speech model archive is missing expected files.");
            var target = ModelDirectory(root);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(source, target);
        }
        finally { try { Directory.Delete(staging, true); } catch { } }
        WriteSupportFiles(root);
        File.WriteAllText(RecordPath(root), JsonSerializer.Serialize(new
        {
            model = Id, license = License, url = Url, archiveBytes = ArchiveBytes, archiveSha256 = hash,
            files = RequiredFiles.Select(f => new { name = f, bytes = new FileInfo(Path.Combine(ModelDirectory(root), f)).Length }),
            downloadedUtc = DateTime.UtcNow.ToString("o"), attribution = Attribution
        }, new JsonSerializerOptions { WriteIndented = true }));
        try { File.Delete(archive); } catch { }
        progress("Parakeet speech model installed.");
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }
}
