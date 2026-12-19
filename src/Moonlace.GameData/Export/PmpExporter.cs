using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moonlace.Core.Session;

namespace Moonlace.GameData.Export;

public sealed class PmpMetadata
{
    public string Name { get; set; } = "Moonlace Export";

    public string Author { get; set; } = "";

    public string Version { get; set; } = "1.0.0";

    public string Description { get; set; } = "";
}

public sealed class PmpExportException(string message) : Exception(message);

/// <summary>
/// Packages the active session's modified assets as a Penumbra Mod Package
/// (.pmp): a zip containing meta.json, default_mod.json and the modified
/// files, keyed by their logical game paths, plus the session's metadata
/// manipulations (e.g. EQDP entries sending a race to its base model).
/// Exports strictly from the session manifest — the live game files are
/// never consulted for content, and only changed assets are included.
/// </summary>
public static class PmpExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Export(
        ISessionService session,
        PmpMetadata metadata,
        string outputPath)
    {
        var entries = session.Entries;
        if (entries.Count == 0)
            throw new PmpExportException("The current session has no changes — there is nothing to export.");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var bytes = session.TryReadAsset(entry.GamePath)
                ?? throw new PmpExportException(
                    $"Session data for \"{entry.GamePath}\" is missing. Discard the session and redo the change.");
            files[entry.GamePath] = bytes;
        }

        Export(files, metadata, outputPath, session.Manipulations);
    }

    /// <summary>Packages an explicit game-path → bytes map (and optional manipulations) as a .pmp.</summary>
    public static void Export(
        IReadOnlyDictionary<string, byte[]> files,
        PmpMetadata metadata,
        string outputPath,
        IReadOnlyList<JsonObject>? manipulations = null)
    {
        if (files.Count == 0)
            throw new PmpExportException("There are no files to package.");
        if (string.IsNullOrWhiteSpace(metadata.Name))
            throw new PmpExportException("The mod needs a name.");

        var meta = new Dictionary<string, object>
        {
            ["FileVersion"] = 3,
            ["Name"] = metadata.Name.Trim(),
            ["Author"] = metadata.Author.Trim(),
            ["Description"] = metadata.Description.Trim(),
            ["Version"] = string.IsNullOrWhiteSpace(metadata.Version) ? "1.0.0" : metadata.Version.Trim(),
            ["Website"] = "",
        };

        // Files with the same content are packaged once and shared by every
        // game path that uses them (one animation often serves many races).
        var fileMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var packaged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var nameByContent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (gamePath, bytes) in files)
        {
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!nameByContent.TryGetValue(hash, out var name))
            {
                name = nameByContent[hash] = "files/" + gamePath.Replace('/', '_');
                packaged[name] = bytes;
            }

            fileMap[gamePath] = name;
        }

        var manipulationList = new JsonArray();
        foreach (var manipulation in manipulations ?? [])
            Moonlace.Core.Penumbra.ModManipulations.Upsert(manipulationList, manipulation);

        var defaultMod = new Dictionary<string, object>
        {
            ["Name"] = "",
            ["Priority"] = 0,
            ["Files"] = fileMap,
            ["FileSwaps"] = new Dictionary<string, string>(),
            ["Manipulations"] = manipulationList,
        };

        // Write to a temp file first so a failed export never leaves a broken .pmp.
        var tmpPath = outputPath + ".tmp";
        try
        {
            using (var zipStream = File.Create(tmpPath))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                WriteJsonEntry(zip, "meta.json", meta);
                WriteJsonEntry(zip, "default_mod.json", defaultMod);
                foreach (var (name, bytes) in packaged)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var stream = entry.Open();
                    stream.Write(bytes);
                }
            }

            File.Move(tmpPath, outputPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tmpPath);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    private static void WriteJsonEntry(ZipArchive zip, string name, object payload)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
