using System.Security.Cryptography;
using System.Text.Json;

namespace MyDot;

internal sealed record SpeechProfile(string Id, string Label, string Model, string? FileName = null,
    long Size = 0, string? Sha256 = null)
{
    public bool IsFoundry => FileName == null;
    public override string ToString() => Label;
}

internal static class SpeechProfiles
{
    public const string DefaultId = "foundry-small";
    private const string Revision = "5359861c739e955e79d9a303bcbc70fb988958b1";
    public static IReadOnlyList<SpeechProfile> All { get; } = Array.AsReadOnly(new[]
    {
        new SpeechProfile("whisper-small-en", "Open-source Whisper Small - English", "small.en",
            "ggml-small.en.bin", 487614201, "c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d"),
        new SpeechProfile("whisper-medium-en", "Open-source Whisper Medium - English", "medium.en",
            "ggml-medium.en.bin", 1533774781, "cc37e93478338ec7700281a7ac30a10128929eb8f427dda2e865faa8f6da4356"),
        new SpeechProfile("foundry-small", "Microsoft Foundry - Whisper Small", "whisper-small"),
        new SpeechProfile("foundry-tiny", "Original Foundry - Whisper Tiny", "whisper-tiny")
    });

    public static SpeechProfile Get(string id) =>
        All.FirstOrDefault(profile => profile.Id == id) ?? throw new ArgumentException($"Unknown speech option: {id}");

    public static SpeechProfile Load(string root)
    {
        var path = Path.Combine(root, "data", "speech-settings.json");
        try
        {
            if (File.Exists(path))
            {
                using var settings = JsonDocument.Parse(File.ReadAllText(path));
                if (settings.RootElement.TryGetProperty("profile", out var value) && value.ValueKind == JsonValueKind.String)
                    return All.FirstOrDefault(profile => profile.Id == value.GetString()) ?? Get(DefaultId);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return Get(DefaultId);
    }

    public static void Save(string root, SpeechProfile profile)
    {
        var path = Path.Combine(root, "data", "speech-settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { profile = Get(profile.Id).Id }));
        File.Move(path + ".tmp", path, true);
    }

    public static async Task<string> EnsureModelAsync(string root, SpeechProfile profile, Action<string> progress,
        CancellationToken token)
    {
        profile = Get(profile.Id);
        if (profile.IsFoundry) throw new ArgumentException("Foundry manages its own model cache.");
        var directory = Path.Combine(root, "data", "speech", "ggml");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, profile.FileName!);
        if (File.Exists(path) && new FileInfo(path).Length == profile.Size)
        {
            progress($"Checking {profile.Label}...");
            await using var cached = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(cached, token));
            if (hash.Equals(profile.Sha256, StringComparison.OrdinalIgnoreCase)) return path;
        }
        var partial = path + $".{Environment.ProcessId}.part";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using var response = await client.GetAsync(
                $"https://huggingface.co/ggerganov/whisper.cpp/resolve/{Revision}/{profile.FileName}",
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var lastPercent = -1;
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None,
                131072, FileOptions.Asynchronous))
            {
                var buffer = new byte[131072];
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > profile.Size) throw new InvalidDataException("Model exceeds its expected download size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    var percent = (int)(100 * total / profile.Size);
                    if (percent / 5 != lastPercent / 5 || lastPercent < 0)
                    {
                        progress($"Downloading {profile.Label}: {percent}%");
                        lastPercent = percent;
                    }
                }
            }
            if (total != profile.Size ||
                !Convert.ToHexString(hash.GetHashAndReset()).Equals(profile.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Model size or SHA-256 verification failed.");
            token.ThrowIfCancellationRequested();
            File.Move(partial, path, true);
            return path;
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
}
