using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Moonlace.Core.Penumbra;
using Moonlace.GameData.Export;
using Moonlace.GameData.Parsing;
using Moonlace.GameData.Resolution;

namespace Moonlace.GameData.ModTools;

public sealed class AnimationRetargetException(string message) : Exception(message);

/// <summary>
/// One retargetable animation found in a modpack: every file (race paps and
/// the optional timeline) that belongs to one ActionTimeline key.
/// </summary>
public sealed class AnimationBinding
{
    /// <summary>The ActionTimeline key, e.g. "emote/dance".</summary>
    public required string TimelineKey { get; init; }

    /// <summary>What plays this timeline: emote name(s) or a friendly pose name, the key itself as fallback.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The binding's game paths (lowercased), sorted.</summary>
    public required IReadOnlyList<string> GamePaths { get; init; }

    /// <summary>Race codes of the .pap files, e.g. ["0101", "0201"].</summary>
    public required IReadOnlyList<string> RaceCodes { get; init; }

    public bool HasTimelineFile => GamePaths.Any(p => p.EndsWith(".tmb", StringComparison.Ordinal));

    public string Label =>
        $"{DisplayName} · {TimelineKey} · {GamePaths.Count} file{(GamePaths.Count == 1 ? "" : "s")}";
}

/// <summary>One retarget decision: this animation's files move onto that timeline.</summary>
public sealed record AnimationRetargetAssignment(AnimationBinding Binding, AnimationTimeline Destination);

/// <summary>What happens to one modded animation when the whole mod moves onto a single target.</summary>
public enum AnimationRouteKind
{
    /// <summary>Its files land on <see cref="AnimationRoute.Destination"/>.</summary>
    Moved,

    /// <summary>It animates no character (a prop, a skill's effects, ...), so it stays where it is.</summary>
    Kept,

    /// <summary>The target has no free place for it, so the output goes without it.</summary>
    LeftOut,
}

/// <summary>
/// One modded animation's way onto the single target. <paramref name="Destination"/>
/// is set for moved animations, <paramref name="Reason"/> for left out ones.
/// </summary>
public sealed record AnimationRoute(
    AnimationBinding Binding, AnimationRouteKind Kind, AnimationTimeline? Destination = null, string Reason = "");

public sealed class AnimationRetargetAnalysis
{
    public required string ModName { get; init; }

    public required IReadOnlyList<AnimationBinding> Bindings { get; init; }

    /// <summary>Files that are not retargetable animation assets and would be carried unchanged.</summary>
    public required int CarriedFileCount { get; init; }

    public required IReadOnlyList<string> Notes { get; init; }
}

public sealed class AnimationRetargetReport
{
    public string ModName = "";

    public List<string> AssignmentLabels = [];

    public int FilesRewired;

    /// <summary>Race files written for races the mod reached only through the old animation's shared files.</summary>
    public int RacesFilledIn;

    public int PapsRenamed;

    public int TimelinesDropped;

    public int FilesCarried;

    public List<string> Warnings = [];

    public string Summary()
    {
        var parts = new List<string>
        {
            $"{FilesRewired} file{(FilesRewired == 1 ? "" : "s")} rewired: {string.Join("; ", AssignmentLabels)}",
        };
        if (RacesFilledIn > 0)
            parts.Add($"{RacesFilledIn} race file{(RacesFilledIn == 1 ? "" : "s")} added so every race the mod covers plays it");
        if (PapsRenamed > 0)
            parts.Add($"{PapsRenamed} animation container{(PapsRenamed == 1 ? "" : "s")} renamed to the destination's clip names");
        if (TimelinesDropped > 0)
            parts.Add($"{TimelinesDropped} unmodified timeline{(TimelinesDropped == 1 ? "" : "s")} dropped (the destination keeps its own)");
        if (FilesCarried > 0)
            parts.Add($"{FilesCarried} other file{(FilesCarried == 1 ? "" : "s")} carried unchanged");
        return string.Join(" · ", parts) + ".";
    }
}

/// <summary>
/// Retargets a distributable animation modpack (.pmp / .ttmp2 / .ttmp) onto a
/// different emote or animation: the whole mod onto one target, or one
/// assignment per modded timeline key. The .pap and .tmb game paths are
/// remapped onto the destination key for every race the mod reaches, and
/// pap animation clip names are patched (fixed-width header fields) to the
/// names the destination's vanilla timeline references, so the motion
/// actually plays on the new emote. Timelines the mod ships unmodified are
/// dropped in favor of the destination's own. The output is a new standalone
/// .pmp; the input modpack and the FFXIV installation are never modified.
/// </summary>
public sealed partial class AnimationRetargeter
{
    private readonly LuminaGameDataService _gameData;
    private readonly AnimationTimelineCatalog _catalog;
    private readonly IPenumbraLinkService _link;
    private readonly ILogger<AnimationRetargeter> _logger;

    public AnimationRetargeter(
        LuminaGameDataService gameData,
        AnimationTimelineCatalog catalog,
        IPenumbraLinkService link,
        ILogger<AnimationRetargeter> logger)
    {
        _gameData = gameData;
        _catalog = catalog;
        _link = link;
        _logger = logger;
    }

    /// <summary>Which animation timelines the modpack's effective files (default option selection) affect.</summary>
    public Task<AnimationRetargetAnalysis> AnalyzeAsync(string modpackPath, CancellationToken ct = default)
        => Task.Run(() => Analyze(modpackPath, ct), ct);

    private AnimationRetargetAnalysis Analyze(string modpackPath, CancellationToken ct)
    {
        var notes = new List<string>();
        return ModpackExtraction.RunExtracted(_link, _logger, modpackPath, notes, (info, effective, root) =>
        {
            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var carried = 0;
            var unmatchedAnimations = 0;

            foreach (var rawPath in effective.Keys)
            {
                ct.ThrowIfCancellationRequested();
                if (!ModPaths.LooksLikeGamePath(rawPath))
                    continue; // Penumbra pseudo-key for an unused file, not effective content

                var path = rawPath.ToLowerInvariant();
                var key = _catalog.MatchKey(path);
                if (key is not null)
                {
                    if (!groups.TryGetValue(key, out var list))
                        groups[key] = list = [];
                    list.Add(path);
                    continue;
                }

                carried++;
                if (path.EndsWith(".pap", StringComparison.Ordinal) || path.EndsWith(".tmb", StringComparison.Ordinal))
                    unmatchedAnimations++;
            }

            var bindings = groups
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new AnimationBinding
                {
                    TimelineKey = g.Key,
                    DisplayName = _catalog.Describe(g.Key).DisplayName,
                    GamePaths = g.Value.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    RaceCodes = g.Value
                        .Where(p => p.EndsWith(".pap", StringComparison.Ordinal))
                        .Select(p => RaceDirRegex().Match(p))
                        .Where(m => m.Success)
                        .Select(m => m.Groups[1].Value)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                        .ToArray(),
                })
                .ToArray();

            if (unmatchedAnimations > 0)
                notes.Add($"{unmatchedAnimations} animation file{(unmatchedAnimations == 1 ? "" : "s")} did not match any known animation timeline and would be carried unchanged.");
            if (carried > unmatchedAnimations)
                notes.Add($"{carried - unmatchedAnimations} file{(carried - unmatchedAnimations == 1 ? " is" : "s are")} not animation assets (sounds, VFX, gear, ...) and would be carried unchanged.");

            _logger.LogInformation("Analyzed modpack \"{Mod}\": {Bindings} animation binding(s), {Carried} carried",
                info.Name, bindings.Length, carried);
            return new AnimationRetargetAnalysis
            {
                ModName = info.Name,
                Bindings = bindings,
                CarriedFileCount = carried,
                Notes = notes,
            };
        });
    }

    /// <summary>
    /// Decides where each animation goes when all of them move onto one
    /// target. One animation leads and takes the target itself; parts of the
    /// same emote (its intro, upper-body version, ...) follow onto the
    /// target's matching parts. Only one animation can play on the target, so
    /// unrelated ones are left out.
    /// </summary>
    public IReadOnlyList<AnimationRoute> RouteOnto(
        IReadOnlyList<AnimationBinding> bindings, AnimationTimeline destination)
    {
        if (bindings.Count == 0)
            return [];

        var targetPart = _catalog.PartOf(destination.Key);
        var lead = bindings
            .OrderBy(b => b.RaceCodes.Count == 0)
            .ThenBy(b => _catalog.PartOf(b.TimelineKey) != targetPart)
            .ThenBy(b => b.TimelineKey == destination.Key)
            .ThenBy(b => _catalog.PartOf(b.TimelineKey))
            .First();

        var taken = new HashSet<string>(StringComparer.Ordinal) { destination.Key };
        return bindings.Select(Route).ToArray();

        AnimationRoute Route(AnimationBinding binding)
        {
            if (binding == lead)
                return new AnimationRoute(binding, AnimationRouteKind.Moved, destination);
            if (!_catalog.IsSameAnimation(lead.TimelineKey, binding.TimelineKey))
            {
                return binding.RaceCodes.Count == 0 && lead.RaceCodes.Count > 0
                    ? new AnimationRoute(binding, AnimationRouteKind.Kept)
                    : new AnimationRoute(binding, AnimationRouteKind.LeftOut,
                        Reason: $"{lead.DisplayName} ({lead.TimelineKey}) already plays there");
            }

            return _catalog.FindPart(destination.Key, _catalog.PartOf(binding.TimelineKey)) is { } key && taken.Add(key)
                ? new AnimationRoute(binding, AnimationRouteKind.Moved, _catalog.Describe(key))
                : new AnimationRoute(binding, AnimationRouteKind.LeftOut,
                    Reason: $"{destination.DisplayName} has no matching part");
        }
    }

    /// <summary>
    /// Moves all of <paramref name="bindings"/> onto one target (see
    /// <see cref="RouteOnto"/>) and writes the result as a new .pmp. Anything
    /// else in the modpack is carried through unchanged.
    /// </summary>
    public Task<AnimationRetargetReport> RetargetAllAsync(
        string modpackPath,
        IReadOnlyList<AnimationBinding> bindings,
        AnimationTimeline destination,
        string outputPath,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var routes = RouteOnto(bindings, destination);
            var assignments = routes
                .Where(r => r.Kind == AnimationRouteKind.Moved && r.Destination!.Key != r.Binding.TimelineKey)
                .Select(r => new AnimationRetargetAssignment(r.Binding, r.Destination!))
                .ToArray();
            if (bindings.Count > 0 && assignments.Length == 0)
                throw new AnimationRetargetException($"The mod already targets {destination.Label}; nothing to change.");
            return Retarget(
                modpackPath, assignments, routes.Where(r => r.Kind == AnimationRouteKind.LeftOut).ToArray(),
                [destination.DisplayName], outputPath, ct);
        }, ct);
    }

    /// <summary>Convenience overload for a single assignment.</summary>
    public Task<AnimationRetargetReport> RetargetAsync(
        string modpackPath,
        AnimationBinding binding,
        AnimationTimeline destination,
        string outputPath,
        CancellationToken ct = default)
        => RetargetAsync(modpackPath, [new AnimationRetargetAssignment(binding, destination)], outputPath, ct);

    /// <summary>
    /// Rewires each assigned animation of the modpack onto its own destination
    /// timeline and writes the combined result as a new .pmp at
    /// <paramref name="outputPath"/>. Bindings without an assignment and all
    /// other files are carried through unchanged.
    /// </summary>
    public Task<AnimationRetargetReport> RetargetAsync(
        string modpackPath,
        IReadOnlyList<AnimationRetargetAssignment> assignments,
        string outputPath,
        CancellationToken ct = default)
    {
        return Task.Run(() => Retarget(
            modpackPath, assignments, [],
            assignments.Select(a => a.Destination.DisplayName).Distinct().ToArray(), outputPath, ct), ct);
    }

    private AnimationRetargetReport Retarget(
        string modpackPath,
        IReadOnlyList<AnimationRetargetAssignment> assignments,
        IReadOnlyList<AnimationRoute> leftOut,
        IReadOnlyList<string> destinationNames,
        string outputPath,
        CancellationToken ct)
    {
        if (assignments.Count == 0)
            throw new AnimationRetargetException("Assign at least one modded animation a new target.");
        if (assignments.Select(a => a.Binding).Distinct().Count() != assignments.Count)
            throw new AnimationRetargetException("Each modded animation can only have one new target.");
        foreach (var assignment in assignments)
        {
            if (assignment.Destination.Key == assignment.Binding.TimelineKey)
                throw new AnimationRetargetException(
                    $"{assignment.Binding.DisplayName} already targets {assignment.Destination.Key}; nothing to change.");
        }

        var report = new AnimationRetargetReport();
        return ModpackExtraction.RunExtracted(_link, _logger, modpackPath, report.Warnings, (info, effective, root) =>
        {
            report.ModName = info.Name;
            foreach (var route in leftOut)
                report.Warnings.Add($"{route.Binding.DisplayName} ({route.Binding.TimelineKey}) was left out: {route.Reason}.");

            var relByPath = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (rawPath, rel) in effective)
            {
                if (ModPaths.LooksLikeGamePath(rawPath)) // skips Penumbra's pseudo-keys for unused files
                    relByPath.TryAdd(rawPath.ToLowerInvariant(), rel);
            }

            // One source file can serve many races, so reads are cached.
            var contents = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            byte[]? Read(string path)
            {
                if (!contents.TryGetValue(path, out var bytes))
                {
                    contents[path] = bytes = relByPath.TryGetValue(path, out var rel)
                        ? ModpackExtraction.ReadModFile(root, rel, path, report.Warnings)
                        : null;
                }

                return bytes;
            }

            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var assignment in assignments)
            {
                ct.ThrowIfCancellationRequested();
                MoveBinding(assignment, Read, files, report);
            }

            if (report.FilesRewired == 0)
                throw new AnimationRetargetException("None of the mod's files matched the assigned animations; nothing to retarget.");

            var handled = assignments.Select(a => a.Binding).Concat(leftOut.Select(r => r.Binding))
                .SelectMany(b => b.GamePaths)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var path in relByPath.Keys.Where(p => !handled.Contains(p)).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (Read(path) is not { } bytes)
                    continue;
                if (files.TryAdd(path, bytes))
                    report.FilesCarried++;
                else
                    report.Warnings.Add($"A retargeted file replaces the mod's own {path}.");
            }

            PmpExporter.Export(files, new PmpMetadata
            {
                Name = $"{info.Name} → {string.Join(" + ", destinationNames)}",
                Description = $"Retargeted by Moonlace: {string.Join("; ", report.AssignmentLabels)}.",
            }, outputPath);

            _logger.LogInformation("Retargeted \"{Mod}\": {Summary} → {Out}", info.Name, report.Summary(), outputPath);
            return report;
        });
    }

    /// <summary>Writes one assignment's files onto its destination paths.</summary>
    private void MoveBinding(
        AnimationRetargetAssignment assignment,
        Func<string, byte[]?> read,
        Dictionary<string, byte[]> files,
        AnimationRetargetReport report)
    {
        var (binding, destination) = assignment;
        report.AssignmentLabels.Add(
            $"{binding.DisplayName} ({binding.TimelineKey}) → {destination.DisplayName} ({destination.Key})");

        var present = binding.GamePaths.Where(p => read(p) is not null).ToArray();
        var timelines = present.Where(p => p.EndsWith(".tmb", StringComparison.Ordinal)).ToArray();
        var paps = present.Where(p => p.EndsWith(".pap", StringComparison.Ordinal)).ToArray();

        // An unmodified timeline is redundant after the retarget (the
        // destination's own vanilla .tmb takes over), while an edited one is
        // moved as-is and keeps referencing the mod's own clip names. The
        // paps then stay untouched so the pair remains consistent.
        var hasCustomTimeline = timelines.Any(p => !IsVanillaTimeline(p, read(p)!));
        if (hasCustomTimeline)
        {
            report.Warnings.Add(paps.Length == 0
                ? $"{binding.DisplayName}: the mod ships an edited timeline but no animation file; " +
                  "the moved timeline still references the original animation clips and may not play correctly " +
                  $"on {destination.DisplayName}."
                : $"{binding.DisplayName}: the mod's edited timeline is moved as-is; its internal references " +
                  "keep the mod's own animation clip names.");
            foreach (var path in timelines)
                Store(ReplaceKeyTail(path, binding.TimelineKey, destination.Key), read(path)!);
        }
        else
        {
            report.TimelinesDropped += timelines.Length;
        }

        foreach (var (target, source) in PlanPaps(assignment, paps, hasCustomTimeline, read, report))
        {
            // The destination's vanilla timeline picks clips by name, so the
            // pap's fixed-width name fields are patched to the names the
            // destination expects (read from its vanilla pap).
            var bytes = read(source)!;
            Store(target, hasCustomTimeline ? bytes : RenameToDestinationClips(source, target, bytes, destination, report));
        }

        void Store(string path, byte[] bytes)
        {
            if (files.ContainsKey(path))
                report.Warnings.Add($"Two mod files map onto {path}; the later one wins.");
            files[path] = bytes;
            report.FilesRewired++;
        }
    }

    /// <summary>
    /// Which mod file goes onto which destination path. Every pap keeps its
    /// own race, and the races the mod reaches through fallback (it replaces
    /// c0101 and the old animation has nothing closer for them) get a file
    /// too wherever the destination has one of its own, which would
    /// otherwise keep playing the vanilla animation.
    /// </summary>
    private SortedDictionary<string, string> PlanPaps(
        AnimationRetargetAssignment assignment,
        IReadOnlyList<string> paps,
        bool hasCustomTimeline,
        Func<string, byte[]?> read,
        AnimationRetargetReport report)
    {
        var (binding, destination) = assignment;
        var sourceByTarget = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paps)
            sourceByTarget[ReplaceKeyTail(path, binding.TimelineKey, destination.Key)] = path;

        // Paths that only differ in their race belong together: "…/c*/…".
        foreach (var group in paps.Where(p => RaceDirRegex().IsMatch(p)).GroupBy(p => RaceDirRegex().Replace(p, "/c*/")))
        {
            var targetPattern = ReplaceKeyTail(group.Key, binding.TimelineKey, destination.Key);
            string SourcePath(string race) => group.Key.Replace("*", race);
            string TargetPath(string race) => targetPattern.Replace("*", race);

            var modded = group.Select(p => RaceDirRegex().Match(p).Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            var races = AnimationRaces.Playable
                .Select(race =>
                {
                    var chain = AnimationRaces.FallbackChain(race);
                    // The first file that exists is the one that plays, whether it is the mod's or the game's.
                    var source = chain.FirstOrDefault(r => modded.Contains(r) || GameHas(SourcePath(r)));
                    return (
                        Race: race,
                        Source: source is not null && modded.Contains(source) ? SourcePath(source) : null,
                        Target: chain.FirstOrDefault(r => GameHas(TargetPath(r))) is { } target ? TargetPath(target) : null,
                        Distance: chain.TakeWhile(r => !GameHas(TargetPath(r))).Count());
                })
                .Where(r => r.Target is not null)
                .ToArray();

            foreach (var sharing in races.Where(r => r.Source is not null).GroupBy(r => r.Target!))
            {
                if (sourceByTarget.TryAdd(sharing.Key, sharing.MinBy(r => r.Distance).Source!))
                    report.RacesFilledIn++;
            }

            var playing = races.Where(r => sourceByTarget.ContainsKey(r.Target!)).ToArray();
            WarnAboutRaces(
                destination, hasCustomTimeline, report,
                playing: playing.Select(r => r.Race).ToArray(),
                untouched: races.Except(playing).Select(r => r.Race).ToArray(),
                dragged: playing.Where(r => r.Source is null).Select(r => r.Race).ToArray(),
                borrowed: playing
                    .Where(r => r.Source is not null && !read(r.Source)!.AsSpan().SequenceEqual(read(sourceByTarget[r.Target!])))
                    .Select(r => r.Race).ToArray());
        }

        return sourceByTarget;
    }

    /// <summary>Says which races the retargeted animation does not serve exactly like the original mod did.</summary>
    private static void WarnAboutRaces(
        AnimationTimeline destination,
        bool hasCustomTimeline,
        AnimationRetargetReport report,
        string[] playing,
        string[] untouched,
        string[] dragged,
        string[] borrowed)
    {
        static string List(string[] races) => string.Join(", ", races.Select(AnimationRaces.Label));

        if (untouched.Length > 0)
        {
            var who = playing.Length < untouched.Length
                ? $"only {List(playing)} will play the mod. It has nothing for the other races, which"
                : $"the mod has nothing for {List(untouched)}, which";
            report.Warnings.Add($"{destination.Label}: {who} " + (hasCustomTimeline
                ? "may not animate at all, because the mod's edited timeline looks for its own clips."
                : "keep the game's own animation."));
        }

        if (dragged.Length > 0)
            report.Warnings.Add(
                $"{destination.Label}: {List(dragged)} will play the mod too, because the game has them share " +
                "a file with a race the mod covers.");
        if (borrowed.Length > 0)
            report.Warnings.Add(
                $"{destination.Label}: the game has no separate file for {List(borrowed)}, so they play " +
                "the mod's version for another race.");
    }

    private bool GameHas(string path) => _gameData.Lumina.FileExists(path);

    private byte[] RenameToDestinationClips(
        string source, string target, byte[] bytes, AnimationTimeline destination, AnimationRetargetReport report)
    {
        var destNames = ReadVanillaClipNames(target);
        if (destNames.Count == 0)
        {
            WarnOnce(
                $"The game ships no {destination.Key} animation matching {source}; " +
                "the file keeps its original clip names and may not play.");
            return bytes;
        }

        try
        {
            var index = -1;
            var renamed = PapAnimations.RenameAnimations(bytes, name =>
            {
                index++;
                if (index >= destNames.Count)
                    return null;
                return destNames[index] == name ? null : destNames[index];
            });
            if (!ReferenceEquals(renamed, bytes))
                report.PapsRenamed++;
            if (index + 1 > destNames.Count)
                WarnOnce(
                    $"{source} holds {index + 1} animation clips but {destination.Key} only names {destNames.Count}; " +
                    "the extra clips keep their names.");
            return renamed;
        }
        catch (PapParseException ex)
        {
            WarnOnce($"{source} could not be patched ({ex.Message}): clip names kept as-is.");
            return bytes;
        }

        // One source can land on many races; saying it once is enough.
        void WarnOnce(string warning)
        {
            if (!report.Warnings.Contains(warning))
                report.Warnings.Add(warning);
        }
    }

    /// <summary>
    /// The clip names of the game's own pap for this path, with a c0101
    /// fallback for races the game ships no file for (names are identical
    /// across races).
    /// </summary>
    private IReadOnlyList<string> ReadVanillaClipNames(string papPath)
    {
        foreach (var candidate in new[] { papPath, RaceDirRegex().Replace(papPath, "/c0101/") }.Distinct())
        {
            if (_gameData.Lumina.GetFile(candidate)?.Data is not { } data)
                continue;
            try
            {
                return PapAnimations.ReadNames(data);
            }
            catch (PapParseException)
            {
            }
        }

        return [];
    }

    private bool IsVanillaTimeline(string path, byte[] modBytes)
    {
        var vanilla = _gameData.Lumina.GetFile(path)?.Data;
        return vanilla is not null && vanilla.AsSpan().SequenceEqual(modBytes);
    }

    /// <summary>chara/…/bt_common/emote/dance.pap + "emote/dance" → "emote/sway" ⇒ chara/…/bt_common/emote/sway.pap.</summary>
    internal static string ReplaceKeyTail(string path, string sourceKey, string destinationKey)
    {
        var extension = Path.GetExtension(path);
        var tail = "/" + sourceKey + extension;
        if (!path.EndsWith(tail, StringComparison.Ordinal))
            throw new AnimationRetargetException($"{path} does not belong to the {sourceKey} timeline.");
        return path[..^tail.Length] + "/" + destinationKey + extension;
    }

    [GeneratedRegex(@"/c(\d{4})/")]
    private static partial Regex RaceDirRegex();
}
