using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Moonlace.App.ViewModels;
using Moonlace.Core.Penumbra;
using Moonlace.GameData.ModTools;
using Moonlace.GameData.Parsing;

namespace Moonlace.GameData.Tests;

/// <summary>
/// Animation retargeting: a modpack built from one emote's real game files is
/// rewired onto a different emote, saved as a new .pmp, with the pap clip
/// names patched to what the destination's timeline references. Real game
/// data, read-only.
/// </summary>
public sealed class AnimationRetargetTests : IDisposable
{
    private const string SourceKey = "emote/dance";
    private const string DestinationKey = "emote/cheer";

    private readonly LuminaGameDataService _service = new(NullLogger<LuminaGameDataService>.Instance);
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "moonlace-anim-retarget-tests-" + Guid.NewGuid().ToString("N"));

    private static string? FindGameDir()
    {
        var env = Environment.GetEnvironmentVariable("MOONLACE_TEST_GAME_DIR");
        if (env is not null && Directory.Exists(Path.Combine(env, "sqpack")))
            return env;
        const string local = "/mnt/games/pelit/installs/ffxiv/game";
        return Directory.Exists(Path.Combine(local, "sqpack")) ? local : null;
    }

    private bool TryInit()
    {
        var dir = FindGameDir();
        if (dir is null)
            return false;
        _service.InitializeAsync(dir).GetAwaiter().GetResult();
        return true;
    }

    public void Dispose()
    {
        _service.Dispose();
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private (AnimationTimelineCatalog Catalog, AnimationRetargeter Retargeter) CreateStack()
    {
        var catalog = new AnimationTimelineCatalog(_service);
        var link = new PenumbraLinkService(NullLogger<PenumbraLinkService>.Instance);
        return (catalog, new AnimationRetargeter(_service, catalog, link, NullLogger<AnimationRetargeter>.Instance));
    }

    private static string PapPath(string race, string key) =>
        $"chara/human/c{race}/animation/a0001/bt_common/{key}.pap";

    private static string TmbPath(string key) => $"chara/action/{key}.tmb";

    /// <summary>The emote's real c0101/c0201 paps and its timeline, straight from the game.</summary>
    private Dictionary<string, byte[]> CollectEmoteFiles(string key, bool includeTimeline)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var race in new[] { "0101", "0201" })
        {
            var path = PapPath(race, key);
            if (_service.Lumina.GetFile(path)?.Data is { } pap)
                files[path] = pap;
        }

        Assert.NotEmpty(files);
        if (includeTimeline)
            files[TmbPath(key)] = _service.Lumina.GetFile(TmbPath(key))!.Data;
        return files;
    }

    private string WritePmp(Dictionary<string, byte[]> files)
    {
        var modDir = Path.Combine(_tempRoot, "src-mod-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(modDir, "files"));
        var fileNodes = new JsonObject();
        var index = 0;
        foreach (var (gamePath, bytes) in files)
        {
            var rel = $"files/{index++}.dat";
            File.WriteAllBytes(Path.Combine(modDir, rel.Replace('/', Path.DirectorySeparatorChar)), bytes);
            fileNodes[gamePath] = rel.Replace('/', '\\');
        }

        File.WriteAllText(Path.Combine(modDir, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 3,
            ["Name"] = "Anim Retarget Source",
            ["Author"] = "",
            ["Description"] = "",
            ["Version"] = "1.0.0",
            ["Website"] = "",
        }.ToJsonString());
        File.WriteAllText(Path.Combine(modDir, "default_mod.json"), new JsonObject
        {
            ["Name"] = "",
            ["Priority"] = 0,
            ["Files"] = fileNodes,
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        }.ToJsonString());

        var pmpPath = modDir + ".pmp";
        ZipFile.CreateFromDirectory(modDir, pmpPath);
        return pmpPath;
    }

    private static Dictionary<string, byte[]> ReadPmp(string pmpPath)
    {
        using var zip = ZipFile.OpenRead(pmpPath);
        using var defaultMod = JsonDocument.Parse(
            new StreamReader(zip.GetEntry("default_mod.json")!.Open()).ReadToEnd());
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var property in defaultMod.RootElement.GetProperty("Files").EnumerateObject())
        {
            using var stream = zip.GetEntry(property.Value.GetString()!.Replace('\\', '/'))!.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            files[property.Name] = memory.ToArray();
        }

        return files;
    }

    [SkippableFact]
    public void PapClipNamesRoundTrip()
    {
        Skip.IfNot(TryInit());
        var pap = _service.Lumina.GetFile(PapPath("0101", SourceKey))!.Data;

        var names = PapAnimations.ReadNames(pap);
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.False(string.IsNullOrEmpty(n)));

        var renamed = PapAnimations.RenameAnimations(pap, _ => "cbem_moonlace_test");
        Assert.NotSame(pap, renamed);
        Assert.All(PapAnimations.ReadNames(renamed), n => Assert.Equal("cbem_moonlace_test", n));
        Assert.Equal(["cbem_moonlace_test"], TimelineMotions(renamed));

        // Untouched rename returns the same instance, and the motion data
        // between the names and the timelines is byte-identical.
        Assert.Same(pap, PapAnimations.RenameAnimations(pap, _ => null));
        Assert.Same(pap, PapAnimations.RenameAnimations(pap, n => n));
        var havok = BitConverter.ToInt32(pap, 0x12);
        var footer = BitConverter.ToInt32(pap, 0x16);
        Assert.Equal(pap[havok..footer], renamed[havok..footer]);
        Assert.Equal(names, TimelineMotions(PapAnimations.RenameAnimations(renamed, _ => names[0])));
    }

    /// <summary>The motion each embedded timeline plays (its C009 entry), read independently of the patcher.</summary>
    private static List<string> TimelineMotions(byte[] pap)
    {
        static string Text(byte[] data, int at) =>
            System.Text.Encoding.ASCII.GetString(data, at, Array.IndexOf(data, (byte)0, at) - at);

        var motions = new List<string>();
        var footer = BitConverter.ToInt32(pap, 0x16);
        var offset = footer;
        for (var clip = 0; clip < BitConverter.ToUInt16(pap, 0x08); clip++)
        {
            Assert.Equal("TMLB", System.Text.Encoding.ASCII.GetString(pap, offset, 4));
            var end = offset + BitConverter.ToInt32(pap, offset + 4);
            var entry = offset + 12;
            for (var i = BitConverter.ToInt32(pap, offset + 8); i > 0; i--)
            {
                if (System.Text.Encoding.ASCII.GetString(pap, entry, 4) == "C009")
                {
                    var at = entry + 8 + BitConverter.ToInt32(pap, entry + 0x14);
                    Assert.InRange(at, offset, end - 1);
                    motions.Add(Text(pap, at));
                }

                entry += BitConverter.ToInt32(pap, entry + 4);
            }

            offset = footer + (end - footer + 3) / 4 * 4;
        }

        Assert.InRange(pap.Length, offset - 3, offset);
        return motions;
    }

    [SkippableFact]
    public void RenamingReachesTheTimelineOfEveryClip()
    {
        Skip.IfNot(TryInit());
        // Miqo'te ♀ dance holds two clips (body and face), so two timelines that shift when the first grows.
        var pap = Vanilla(PapPath("0801", SourceKey));
        Assert.Equal(["cbem_dance", "cbep_e_dance"], TimelineMotions(pap));

        var renamed = PapAnimations.RenameAnimations(pap, n => n + "_moonlace");
        Assert.Equal(["cbem_dance_moonlace", "cbep_e_dance_moonlace"], PapAnimations.ReadNames(renamed));
        Assert.Equal(["cbem_dance_moonlace", "cbep_e_dance_moonlace"], TimelineMotions(renamed));

        // Renaming only one leaves the other alone.
        var half = PapAnimations.RenameAnimations(pap, n => n == "cbem_dance" ? "cbem_x" : null);
        Assert.Equal(["cbem_x", "cbep_e_dance"], TimelineMotions(half));
    }

    [SkippableFact]
    public void CatalogMatchesPathsAndLabelsEmotes()
    {
        Skip.IfNot(TryInit());
        var (catalog, _) = CreateStack();

        Assert.Equal(SourceKey, catalog.MatchKey(PapPath("0101", SourceKey)));
        Assert.Equal(SourceKey, catalog.MatchKey(TmbPath(SourceKey)));
        Assert.Null(catalog.MatchKey("chara/equipment/e0147/model/c0101e0147_top.mdl"));
        Assert.Null(catalog.MatchKey("chara/action/emote/definitely_not_a_real_key.tmb"));

        Assert.Contains("Dance", catalog.Describe(SourceKey).DisplayName);
        Assert.Equal("Chair sitting pose 3", catalog.Describe("emote/j_pose02_loop").DisplayName);
        Assert.Contains(catalog.Destinations, d => d.Key == DestinationKey);
    }

    [SkippableFact]
    public async Task AnalyzeFindsAnimationBinding()
    {
        Skip.IfNot(TryInit());
        var (_, retargeter) = CreateStack();
        var files = CollectEmoteFiles(SourceKey, includeTimeline: true);
        var pmp = WritePmp(files);

        var analysis = await retargeter.AnalyzeAsync(pmp);

        Assert.Equal("Anim Retarget Source", analysis.ModName);
        var binding = Assert.Single(analysis.Bindings);
        Assert.Equal(SourceKey, binding.TimelineKey);
        Assert.Contains("Dance", binding.DisplayName);
        Assert.Equal(files.Count, binding.GamePaths.Count);
        Assert.Contains("0101", binding.RaceCodes);
        Assert.True(binding.HasTimelineFile);
        Assert.Equal(0, analysis.CarriedFileCount);
    }

    [SkippableFact]
    public async Task RetargetMovesPapsAndPatchesClipNames()
    {
        Skip.IfNot(TryInit());
        var (catalog, retargeter) = CreateStack();
        var files = CollectEmoteFiles(SourceKey, includeTimeline: true);
        var pmp = WritePmp(files);
        var binding = Assert.Single((await retargeter.AnalyzeAsync(pmp)).Bindings);
        var destination = catalog.Destinations.Single(d => d.Key == DestinationKey);
        var output = Path.Combine(_tempRoot, "retargeted.pmp");

        var report = await retargeter.RetargetAsync(pmp, binding, destination, output);

        // The unmodified timeline is dropped; every pap moves.
        Assert.Equal(files.Count - 1, report.FilesRewired);
        Assert.Equal(1, report.TimelinesDropped);
        Assert.Equal(0, report.FilesCarried);
        Assert.True(report.PapsRenamed > 0, "the clip names must be patched for the destination");

        var outFiles = ReadPmp(output);
        Assert.All(outFiles.Keys, k => Assert.DoesNotContain(SourceKey, k));
        Assert.DoesNotContain(outFiles.Keys, k => k.EndsWith(".tmb", StringComparison.Ordinal));

        // Each pap sits on the destination's path for its race and carries
        // exactly the clip names the destination's vanilla pap declares.
        foreach (var race in binding.RaceCodes)
        {
            var moved = outFiles[PapPath(race, DestinationKey)];
            var vanilla = _service.Lumina.GetFile(PapPath(race, DestinationKey))!.Data;
            Assert.Equal(PapAnimations.ReadNames(vanilla), PapAnimations.ReadNames(moved));

            // The clip has to be found under that name from inside the pap
            // too, or the face changes while the body stands still.
            Assert.Equal(PapAnimations.ReadNames(moved), TimelineMotions(moved));
        }
    }

    [SkippableFact]
    public async Task EditedTimelineMovesAsIsAndPapsKeepTheirNames()
    {
        Skip.IfNot(TryInit());
        var (catalog, retargeter) = CreateStack();
        var files = CollectEmoteFiles(SourceKey, includeTimeline: true);

        // An edited timeline (one flipped byte at the end, where the string
        // table lives) must survive the retarget, and the paps must keep
        // their own clip names so the pair stays consistent.
        var timeline = (byte[])files[TmbPath(SourceKey)].Clone();
        timeline[^1] ^= 0xFF;
        files[TmbPath(SourceKey)] = timeline;

        var pmp = WritePmp(files);
        var binding = Assert.Single((await retargeter.AnalyzeAsync(pmp)).Bindings);
        var destination = catalog.Destinations.Single(d => d.Key == DestinationKey);
        var output = Path.Combine(_tempRoot, "retargeted-custom-tmb.pmp");

        var report = await retargeter.RetargetAsync(pmp, binding, destination, output);

        Assert.Equal(files.Count, report.FilesRewired);
        Assert.Equal(0, report.TimelinesDropped);
        Assert.Equal(0, report.PapsRenamed);
        Assert.Contains(report.Warnings, w => w.Contains("edited timeline"));

        var outFiles = ReadPmp(output);
        Assert.Equal(timeline, outFiles[TmbPath(DestinationKey)]);
        foreach (var race in binding.RaceCodes)
        {
            Assert.Equal(
                PapAnimations.ReadNames(files[PapPath(race, SourceKey)]),
                PapAnimations.ReadNames(outFiles[PapPath(race, DestinationKey)]));
        }
    }

    [SkippableFact]
    public async Task RetargetRefusesANoOpAssignment()
    {
        Skip.IfNot(TryInit());
        var (catalog, retargeter) = CreateStack();
        var pmp = WritePmp(CollectEmoteFiles(SourceKey, includeTimeline: false));
        var binding = Assert.Single((await retargeter.AnalyzeAsync(pmp)).Bindings);
        var same = catalog.Destinations.Single(d => d.Key == SourceKey);

        await Assert.ThrowsAsync<AnimationRetargetException>(
            () => retargeter.RetargetAsync(pmp, binding, same, Path.Combine(_tempRoot, "noop.pmp")));
    }

    // ---- one target for the whole mod, every race included ----

    private const string LoopKey = "emote/loop_emot24_loop"; // Wring Hands: only c0101, c0901 and c1101 have files
    private const string PairedLoopKey = "emote/loop_emot23_loop"; // has separate intro files, unlike Wring Hands
    private const string PairedStartKey = "emote/loop_emot23_start";

    private static readonly string[] PlayableRaces =
        Enumerable.Range(1, 18).Select(i => $"{i:D2}01").ToArray();

    private byte[] Vanilla(string path) => _service.Lumina.GetFile(path)!.Data;

    /// <summary>The header's model id: informational and never patched, so it can tell whose file went where.</summary>
    private const int MarkerOffset = 0x0a;

    /// <summary>The race's vanilla pap with a recognizable marker in it.</summary>
    private byte[] Marked(string race, string key, byte marker)
    {
        var bytes = (byte[])Vanilla(PapPath(race, key)).Clone();
        bytes[MarkerOffset] = marker;
        return bytes;
    }

    private async Task<(AnimationRetargetReport Report, Dictionary<string, byte[]> Files)> RetargetAll(
        Dictionary<string, byte[]> files, string destinationKey)
    {
        var (catalog, retargeter) = CreateStack();
        var pmp = WritePmp(files);
        var output = Path.Combine(_tempRoot, "all-" + Guid.NewGuid().ToString("N")[..8] + ".pmp");
        var report = await retargeter.RetargetAllAsync(
            pmp, (await retargeter.AnalyzeAsync(pmp)).Bindings, catalog.Describe(destinationKey), output);
        return (report, ReadPmp(output));
    }

    [SkippableFact]
    public void RaceFallbackMatchesTheGamesDeformerTree()
    {
        Skip.IfNot(TryInit());
        var data = Vanilla("chara/xls/boneDeformer/human.pbd");
        var count = BitConverter.ToInt32(data, 0);
        var entries = Enumerable.Range(0, count)
            .Select(i => (Race: BitConverter.ToUInt16(data, 4 + i * 12), Node: BitConverter.ToUInt16(data, 6 + i * 12)))
            .ToArray();
        int Link(int node, int field) => BitConverter.ToInt16(data, 4 + count * 12 + node * 8 + field * 2);

        foreach (var race in PlayableRaces)
        {
            var expected = new List<string>();
            for (int node = entries.Single(e => e.Race == int.Parse(race)).Node; node >= 0; node = Link(node, 0))
                expected.Add($"{entries[Link(node, 3)].Race:D4}");
            Assert.Equal(expected, AnimationRaces.FallbackChain(race));
        }
    }

    [SkippableFact]
    public async Task AModOnSharedRaceFilesReachesEveryRaceOfTheNewEmote()
    {
        Skip.IfNot(TryInit());
        var (report, files) = await RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("0101", LoopKey)] = Marked("0101", LoopKey, 1),
            [PapPath("0901", LoopKey)] = Marked("0901", LoopKey, 9),
            [PapPath("1101", LoopKey)] = Marked("1101", LoopKey, 11),
        }, SourceKey);

        // Dance has a file for all 18; before, 15 of them kept playing vanilla.
        Assert.Equal(PlayableRaces.Select(r => PapPath(r, SourceKey)), files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(15, report.RacesFilledIn);
        Assert.Empty(report.Warnings);

        foreach (var race in PlayableRaces)
        {
            // Roegadyn ♂ and Hrothgar ♂ share a body, so do the Lalafell.
            var expected = race is "0901" or "1501" ? 9 : race is "1101" or "1201" ? 11 : 1;
            var moved = files[PapPath(race, SourceKey)];
            Assert.Equal(expected, moved[MarkerOffset]);
            Assert.Equal(PapAnimations.ReadNames(Vanilla(PapPath(race, SourceKey)))[0], PapAnimations.ReadNames(moved)[0]);
            Assert.Equal(PapAnimations.ReadNames(moved), TimelineMotions(moved));
        }
    }

    [SkippableFact]
    public async Task RacesTheModNeverTouchedStayVanilla()
    {
        Skip.IfNot(TryInit());
        // Dance gives every race its own file, so a c1401 mod is for Au Ra ♀ only.
        var (report, files) = await RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("1401", SourceKey)] = Marked("1401", SourceKey, 14),
        }, DestinationKey);

        Assert.Equal(PapPath("1401", DestinationKey), Assert.Single(files.Keys));
        Assert.Contains(report.Warnings, w => w.Contains("only Au Ra ♀ will play the mod"));
    }

    [SkippableFact]
    public async Task ARaceWithoutItsOwnFileOnTheNewEmoteUsesTheSharedOne()
    {
        Skip.IfNot(TryInit());
        // Wring Hands has no c1401 file: Au Ra ♀ plays c0101, so that is the one to replace.
        var (report, files) = await RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("1401", SourceKey)] = Marked("1401", SourceKey, 14),
        }, LoopKey);

        Assert.Equal(14, files[PapPath("0101", LoopKey)][MarkerOffset]);
        Assert.DoesNotContain(PapPath("0901", LoopKey), files.Keys);
        Assert.Contains(report.Warnings, w => w.Contains("Midlander ♂") && w.Contains("will play the mod too"));
    }

    [SkippableFact]
    public async Task PartsOfTheSameEmoteFollowOntoTheMatchingParts()
    {
        Skip.IfNot(TryInit());
        var (_, files) = await RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("0101", PairedLoopKey)] = Marked("0101", PairedLoopKey, 1),
            [PapPath("0101", PairedStartKey)] = Marked("0101", PairedStartKey, 2),
        }, "emote/loop_emot08_loop");

        Assert.Equal(1, files[PapPath("0101", "emote/loop_emot08_loop")][MarkerOffset]);
        Assert.Equal(2, files[PapPath("0101", "emote/loop_emot08_start")][MarkerOffset]);
        Assert.DoesNotContain(files.Keys, k => k.Contains("emot23"));

        // Poses without an Emote row are paired by name.
        var (catalog, _) = CreateStack();
        Assert.Equal("emote/pose06_start", catalog.FindPart("emote/pose06_loop", AnimationPart.Start));
        Assert.Null(catalog.FindPart(DestinationKey, AnimationPart.Start));
    }

    [SkippableFact]
    public async Task UnrelatedAnimationsDoNotFightOverTheTarget()
    {
        Skip.IfNot(TryInit());
        const string target = "emote/bow";
        const string prop = "chara/weapon/w1911/animation/a0001/wp_common/resident/weapon.pap";
        var (report, files) = await RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("0101", DestinationKey)] = Marked("0101", DestinationKey, 1),
            [PapPath("0101", SourceKey)] = Marked("0101", SourceKey, 2),
            [prop] = [1, 2, 3],
        }, target);

        // Cheer comes first and takes the target, dance has no place left, the prop stays.
        Assert.Equal(1, files[PapPath("0101", target)][MarkerOffset]);
        Assert.DoesNotContain(files.Keys, k => k.EndsWith(SourceKey + ".pap", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Contains(SourceKey) && w.Contains("left out"));
        Assert.Equal([1, 2, 3], files[prop]);
    }

    [SkippableFact]
    public async Task OneAnimationForManyRacesIsPackagedOnce()
    {
        Skip.IfNot(TryInit());
        var (catalog, retargeter) = CreateStack();
        var pmp = WritePmp(new Dictionary<string, byte[]> { [PapPath("0101", LoopKey)] = Marked("0101", LoopKey, 1) });
        var output = Path.Combine(_tempRoot, "shared.pmp");
        await retargeter.RetargetAllAsync(
            pmp, (await retargeter.AnalyzeAsync(pmp)).Bindings, catalog.Describe(DestinationKey), output);

        Assert.True(ReadPmp(output).Count > 10);
        using var zip = ZipFile.OpenRead(output);
        Assert.Single(zip.Entries, e => e.FullName.StartsWith("files/", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task MovingTheWholeModOntoItsOwnEmoteIsRefused()
    {
        Skip.IfNot(TryInit());
        await Assert.ThrowsAsync<AnimationRetargetException>(() => RetargetAll(new Dictionary<string, byte[]>
        {
            [PapPath("0101", PairedLoopKey)] = Marked("0101", PairedLoopKey, 1),
            [PapPath("0101", PairedStartKey)] = Marked("0101", PairedStartKey, 2),
        }, PairedStartKey));
    }

    private sealed class FixedPicker(string open, string save) : Moonlace.App.Services.IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, string filterName, IReadOnlyList<string> patterns)
            => Task.FromResult<string?>(open);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string filterName, IReadOnlyList<string> patterns)
            => Task.FromResult<string?>(save);
    }

    [SkippableFact]
    public async Task PanelMovesTheWholeModWithASinglePick()
    {
        Skip.IfNot(TryInit());
        var (catalog, retargeter) = CreateStack();
        var pmp = WritePmp(new Dictionary<string, byte[]>
        {
            [PapPath("0101", DestinationKey)] = Marked("0101", DestinationKey, 1),
            [PapPath("0101", PairedLoopKey)] = Marked("0101", PairedLoopKey, 2),
            [PapPath("0101", PairedStartKey)] = Marked("0101", PairedStartKey, 3),
        });
        var output = Path.Combine(_tempRoot, "panel.pmp");
        var panel = new AnimationToolsViewModel(
            retargeter, catalog, new FixedPicker(pmp, output), NullLogger<AnimationToolsViewModel>.Instance);

        await panel.OpenRetargetCommand.ExecuteAsync(null);
        Assert.Equal(3, panel.Animations.Count);
        Assert.False(panel.SaveRetargetedCommand.CanExecute(null));

        // Leave cheer alone, send the rest away with one pick.
        var cheer = panel.Animations.Single(a => a.Binding.TimelineKey == DestinationKey);
        cheer.IsIncluded = false;
        panel.DestinationSearch = "loop_emot08_loop";
        panel.SelectedDestination = panel.DestinationChoices.Single(d => d.Key == "emote/loop_emot08_loop");

        // Searching for something else does not lose the pick.
        panel.DestinationSearch = "dance";
        Assert.Equal("emote/loop_emot08_loop", panel.Destination?.Key);
        Assert.Contains("stays", cheer.TargetLabel);
        Assert.Contains("loop_emot08_start",
            panel.Animations.Single(a => a.Binding.TimelineKey == PairedStartKey).TargetLabel);

        await panel.SaveRetargetedCommand.ExecuteAsync(null);
        Assert.Null(panel.ErrorText);
        var files = ReadPmp(output);
        Assert.Equal(1, files[PapPath("0101", DestinationKey)][MarkerOffset]);
        Assert.Equal(2, files[PapPath("0101", "emote/loop_emot08_loop")][MarkerOffset]);
        Assert.Equal(3, files[PapPath("0101", "emote/loop_emot08_start")][MarkerOffset]);
    }
}
