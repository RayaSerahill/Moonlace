using Moonlace.GameData.Resolution;

namespace Moonlace.GameData.ModTools;

/// <summary>
/// Which body an animation comes from when a race has no .pap of its own. The
/// game then plays the file of the race's parent skeleton, e.g. Lalafell ♀
/// borrows from Lalafell ♂ and Hrothgar ♂ from Roegadyn ♂. The parents mirror
/// the game's bone deformer tree (chara/xls/boneDeformer/human.pbd).
/// </summary>
internal static class AnimationRaces
{
    private const string Root = "0101";

    /// <summary>Every playable race/gender code, in the order the rest of the app lists them.</summary>
    public static IReadOnlyList<string> Playable { get; } =
        AssetPathResolver.RaceTable.Select(r => r.Code).ToArray();

    /// <summary>The races whose files can play for <paramref name="raceCode"/>, nearest first, itself included.</summary>
    public static IReadOnlyList<string> FallbackChain(string raceCode)
    {
        var chain = new List<string> { raceCode };
        while (Parent(chain[^1]) is { } parent)
            chain.Add(parent);
        return chain;
    }

    /// <summary>"Lalafell ♀" for "1201"; the bare code for anything that is not a playable race.</summary>
    public static string Label(string raceCode) =>
        AssetPathResolver.RaceTable.FirstOrDefault(r => r.Code == raceCode).Label ?? $"c{raceCode}";

    private static string? Parent(string raceCode) => raceCode switch
    {
        Root => null,
        "0401" or "0601" or "0801" or "1001" or "1401" or "1601" or "1801" => "0201",
        "1201" => "1101",
        "1501" => "0901",
        _ => Root,
    };
}
