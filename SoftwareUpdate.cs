// Validates a staged software update (manifest, hashes, file inventory, executable header) and starts the external installer script.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyDot;

/// <summary>Verification and launch of staged application updates.</summary>
internal static class SoftwareUpdate
{
    /// <summary>Checks the staged release against data\updates\pending.json: location, project root, SHA-256 of every file, no extra files, no unmanaged files in the app folder, and a valid executable header. Returns the version; throws IOException on any failure.</summary>
    public static string Validate(string root, string manifest)
    {
        root = Path.GetFullPath(root);
        var expected = Path.Combine(root, "data", "updates", "pending.json");
        if (!string.Equals(Path.GetFullPath(manifest), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Update manifest is not in the application's update folder.");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var release = json.RootElement;
        if (!string.Equals(release.GetProperty("root").GetString(), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Update belongs to a different project.");
        var stage = Path.GetFullPath(release.GetProperty("stage").GetString()!);
        if (!string.Equals(Path.GetDirectoryName(stage), Path.GetDirectoryName(expected), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(stage).StartsWith("stage-", StringComparison.Ordinal) || !Directory.Exists(stage))
            throw new IOException("Invalid staged release folder.");
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in release.GetProperty("files").EnumerateArray())
        {
            var path = Path.GetFullPath(Path.Combine(stage, file.GetProperty("path").GetString()!));
            if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Update file escapes the staged release.");
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Staged release hash verification failed.");
            verified.Add(path);
        }
        if (!verified.Contains(Path.Combine(stage, "myDot.exe")) ||
            Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Any(path => !verified.Contains(path)))
            throw new IOException("Staged release has unverified or missing files.");
        var known = verified.Select(path => Path.GetRelativePath(stage, path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inventory = Path.Combine(root, "data", "updates", "installed-files.json");
        if (File.Exists(inventory))
        {
            using var installed = JsonDocument.Parse(File.ReadAllText(inventory));
            known = installed.RootElement.GetProperty("files").EnumerateArray()
                .Select(file => file.GetProperty("path").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var app = Path.Combine(root, "app");
        if (Directory.Exists(app) && Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories)
            .Any(path => !known.Contains(Path.GetRelativePath(app, path))))
            throw new IOException("The app folder contains unmanaged files. They will not be deleted or overwritten by an update.");
        using var executable = new BinaryReader(File.OpenRead(Path.Combine(stage, "myDot.exe")));
        if (executable.ReadUInt16() != 0x5A4D) throw new IOException("Staged application is not a Windows executable.");
        executable.BaseStream.Position = 0x3C;
        var offset = executable.ReadInt32();
        executable.BaseStream.Position = offset;
        if (executable.ReadUInt32() != 0x00004550) throw new IOException("Staged application has an invalid PE signature.");
        return release.GetProperty("version").GetString()!;
    }
    /// <summary>Validates the manifest, then starts runtime\apply-update.ps1 in a hidden PowerShell process that targets this process.</summary>
    public static void Launch(string root, string manifest)
    {
        Validate(root, manifest);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-File", Path.Combine(root, "runtime", "apply-update.ps1"),
            "-Root", root, "-TargetPid", Environment.ProcessId.ToString() }) info.ArgumentList.Add(argument);
        if (Process.Start(info) == null) throw new IOException("Unable to start the update installer.");
    }
}
