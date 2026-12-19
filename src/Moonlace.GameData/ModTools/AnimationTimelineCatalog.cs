using System.Text.RegularExpressions;
using Lumina.Excel.Sheets;

namespace Moonlace.GameData.ModTools;

/// <summary>
/// One animation timeline: the ActionTimeline key that names both the .tmb
/// (chara/action/{key}.tmb) and the race paps (…/bt_common/{key}.pap), with
/// a human-friendly label resolved from the Emote sheet.
/// </summary>
public sealed record AnimationTimeline(string Key, string DisplayName)
{
    public string Label => $"{DisplayName} · {Key}";
}

/// <summary>The part of an emote one timeline plays.</summary>
internal enum AnimationPart
{
    Main,
    Start,
    End,
    UpperBody,
    Additive,
    SittingJ,
    SittingS,
    Facial,
    Other,
}

/// <summary>
/// Lookup service over the ActionTimeline and Emote sheets: matches modded
/// game paths to the timeline key they belong to, labels keys with the
/// emote(s) that play them (or a friendly idle/sitting-pose name), and lists
/// the emote timelines a mod can be retargeted onto. Built lazily on first
/// use, after the game data is initialized.
/// </summary>
public sealed partial class AnimationTimelineCatalog
{
    /// <summary>Folders whose timelines are offered as retarget destinations even when no emote references them (idle and sitting poses live here).</summary>
    private static readonly string[] DestinationFolders = ["emote", "emote_sp", "emote_ajust"];

    private readonly LuminaGameDataService _gameData;
    private readonly Lock _gate = new();
    private Loaded? _loaded;

    private sealed record Loaded(
        HashSet<string> AllKeys,
        Dictionary<string, string> DisplayNames,
        Dictionary<string, AnimationPart> Parts,
        Dictionary<string, string[]> Siblings,
        IReadOnlyList<AnimationTimeline> Destinations);

    public AnimationTimelineCatalog(LuminaGameDataService gameData)
    {
        _gameData = gameData;
    }

    /// <summary>Every retargetable destination: emote-referenced timelines plus the emote folders, friendliest labels first.</summary>
    public IReadOnlyList<AnimationTimeline> Destinations => Load().Destinations;

    public bool IsKnownKey(string key) => Load().AllKeys.Contains(key);

    /// <summary>Timeline keys outside the curated destinations, for raw key searches.</summary>
    public IEnumerable<string> SearchRawKeys(string fragment) =>
        Load().AllKeys.Where(k => k.Contains(fragment, StringComparison.Ordinal)).Order(StringComparer.Ordinal);

    public AnimationTimeline Describe(string key) =>
        new(key, Load().DisplayNames.GetValueOrDefault(key) ?? FriendlyPoseName(key) ?? key);

    /// <summary>
    /// The timeline key a modded animation path belongs to, or null. Keys can
    /// contain slashes ("emote/dance"), so the longest known key that forms
    /// the path's tail wins: …/bt_common/emote/dance.pap and
    /// chara/action/emote/dance.tmb both match "emote/dance".
    /// </summary>
    public string? MatchKey(string gamePath)
    {
        var extension = Path.GetExtension(gamePath);
        if (extension is not (".pap" or ".tmb"))
            return null;

        var keys = Load().AllKeys;
        var segments = gamePath[..^extension.Length].Split('/');
        for (var take = Math.Min(4, segments.Length - 1); take >= 1; take--)
        {
            var candidate = string.Join('/', segments[^take..]);
            if (keys.Contains(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>Which part of its emote a timeline plays: the animation itself, the intro before it, a variant, ...</summary>
    internal AnimationPart PartOf(string key) =>
        Load().Parts.TryGetValue(key, out var part) ? part
        : key.EndsWith("_start", StringComparison.Ordinal) ? AnimationPart.Start
        : key.EndsWith("_end", StringComparison.Ordinal) ? AnimationPart.End
        : AnimationPart.Main;

    /// <summary>True when both timelines belong to the same emote or pose, e.g. its intro and its loop.</summary>
    internal bool IsSameAnimation(string key, string otherKey) =>
        key == otherKey
        || Stem(key) == Stem(otherKey)
        || (Load().Siblings.TryGetValue(key, out var siblings) && siblings.Contains(otherKey));

    /// <summary>
    /// The timeline that plays <paramref name="part"/> of the emote or pose
    /// <paramref name="key"/> belongs to, or null when it has no such part.
    /// </summary>
    internal string? FindPart(string key, AnimationPart part)
    {
        if (PartOf(key) == part)
            return key;
        if (Load().Siblings.TryGetValue(key, out var siblings)
            && siblings.FirstOrDefault(s => PartOf(s) == part) is { } sibling)
            return sibling;

        // Poses beyond the first few have no Emote row; only the key says what belongs together.
        string[] suffixes = part switch
        {
            AnimationPart.Main => ["_loop", ""],
            AnimationPart.Start => ["_start"],
            AnimationPart.End => ["_end"],
            _ => [],
        };
        return suffixes.Select(s => Stem(key) + s).FirstOrDefault(IsKnownKey);
    }

    private static string Stem(string key) => PhaseSuffixRegex().Replace(key, "");

    private Loaded Load()
    {
        if (_loaded is { } loaded)
            return loaded;
        lock (_gate)
            return _loaded ??= Build();
    }

    private Loaded Build()
    {
        var allKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var timeline in _gameData.Lumina.GetExcelSheet<ActionTimeline>()!)
        {
            var key = timeline.Key.ExtractText().ToLowerInvariant();
            if (key.Length > 0)
                allKeys.Add(key);
        }

        // Emote names per key; a key played by several emotes lists the first
        // and a count. Nameless emote rows (the /cpose families) contribute
        // nothing — those keys get their friendly pose names instead.
        var emoteNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var parts = new Dictionary<string, AnimationPart>(StringComparer.Ordinal);
        var siblings = new Dictionary<string, (int Slot, string[] Keys)>(StringComparer.Ordinal);
        foreach (var emote in _gameData.Lumina.GetExcelSheet<Emote>()!)
        {
            CollectParts(emote, parts, siblings);

            var name = emote.Name.ExtractText();
            if (string.IsNullOrEmpty(name))
                continue;
            if (emote.TextCommand is { RowId: not 0, IsValid: true } command)
            {
                var slash = command.Value.Command.ExtractText();
                if (!string.IsNullOrEmpty(slash))
                    name = $"{name} ({slash})";
            }

            foreach (var timeline in emote.ActionTimeline)
            {
                if (timeline.RowId == 0 || !timeline.IsValid)
                    continue;
                var key = timeline.Value.Key.ExtractText().ToLowerInvariant();
                if (key.Length == 0)
                    continue;
                if (!emoteNames.TryGetValue(key, out var names))
                    emoteNames[key] = names = [];
                if (!names.Contains(name))
                    names.Add(name);
            }
        }

        var displayNames = emoteNames.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Count == 1 ? kv.Value[0] : $"{kv.Value[0]} +{kv.Value.Count - 1}",
            StringComparer.Ordinal);

        var destinations = allKeys
            .Where(k => displayNames.ContainsKey(k)
                || DestinationFolders.Any(f => k.StartsWith(f + "/", StringComparison.Ordinal)))
            .Select(k => new AnimationTimeline(k, displayNames.GetValueOrDefault(k) ?? FriendlyPoseName(k) ?? k))
            .OrderBy(t => t.DisplayName == t.Key)
            .ThenBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => parts.GetValueOrDefault(t.Key)) // an emote's animation before its intro
            .ToArray();

        return new Loaded(
            allKeys, displayNames, parts,
            siblings.ToDictionary(kv => kv.Key, kv => kv.Value.Keys, StringComparer.Ordinal),
            destinations);
    }

    /// <summary>
    /// Records which part each of the emote's timelines plays. Slot 0 is the
    /// animation and slot 1 its intro; the later slots are variants for
    /// sitting, riding and the like, told apart by their key. Timelines
    /// shared by several emotes keep the emote that uses them most directly.
    /// </summary>
    private static void CollectParts(
        Emote emote, Dictionary<string, AnimationPart> parts, Dictionary<string, (int Slot, string[] Keys)> siblings)
    {
        var slots = emote.ActionTimeline
            .Select((timeline, slot) => (
                Slot: slot,
                Key: timeline.RowId != 0 && timeline.IsValid ? timeline.Value.Key.ExtractText().ToLowerInvariant() : ""))
            .Where(s => s.Key.Length > 0)
            .ToArray();
        var keys = slots.Select(s => s.Key).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var (slot, key) in slots)
        {
            if (siblings.TryGetValue(key, out var known) && known.Slot <= slot)
                continue;
            siblings[key] = (slot, keys);
            parts[key] = slot switch
            {
                0 => AnimationPart.Main,
                1 => AnimationPart.Start,
                _ => VariantOf(key),
            };
        }
    }

    private static AnimationPart VariantOf(string key)
    {
        if (key.StartsWith("facial/", StringComparison.Ordinal))
            return AnimationPart.Facial;
        var name = key[(key.LastIndexOf('/') + 1)..];
        return name.Split('_')[0] switch
        {
            "u" => AnimationPart.UpperBody,
            "add" => AnimationPart.Additive,
            "j" => AnimationPart.SittingJ,
            "s" => AnimationPart.SittingS,
            _ => AnimationPart.Other,
        };
    }

    /// <summary>"emote/j_pose02_loop" → "Chair sitting pose 3", matching how players number the /cpose cycles (1-based).</summary>
    internal static string? FriendlyPoseName(string key)
    {
        var match = PoseKeyRegex().Match(key);
        if (!match.Success)
            return null;

        var family = match.Groups[1].Value switch
        {
            "j_" => "Chair sitting pose",
            "s_" => "Ground sitting pose",
            "l_" => "Dozing pose",
            _ => "Standing idle pose",
        };
        var number = int.Parse(match.Groups[2].Value) + 1;
        var phase = match.Groups[3].Value is "loop" ? "" : $" ({match.Groups[3].Value})";
        return $"{family} {number}{phase}";
    }

    [GeneratedRegex(@"^emote/(j_|s_|l_)?pose(\d+)_(loop|start|end)$")]
    private static partial Regex PoseKeyRegex();

    [GeneratedRegex("_(loop|start|end)$")]
    private static partial Regex PhaseSuffixRegex();
}
