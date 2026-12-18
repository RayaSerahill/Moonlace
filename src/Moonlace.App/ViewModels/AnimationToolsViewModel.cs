using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Moonlace.App.Services;
using Moonlace.GameData.ModTools;
using Moonlace.GameData.Upgrade;

namespace Moonlace.App.ViewModels;

/// <summary>
/// One row of the animation retarget panel's left column: a modded animation
/// and what the picked target means for it.
/// </summary>
public partial class AnimationRowViewModel : ObservableObject
{
    private readonly Action _inclusionChanged;

    public AnimationRowViewModel(AnimationBinding binding, Action inclusionChanged)
    {
        Binding = binding;
        _inclusionChanged = inclusionChanged;
    }

    public AnimationBinding Binding { get; }

    public string BindingLabel => Binding.Label;

    /// <summary>Unticked animations are not moved; the saved mod keeps them on their own emote.</summary>
    [ObservableProperty]
    private bool _isIncluded = true;

    [ObservableProperty]
    private string _targetLabel = "";

    partial void OnIsIncludedChanged(bool value) => _inclusionChanged();
}

/// <summary>
/// "Retarget animation…" in the Mod tools menu: analyzes which emotes and
/// animations a modpack replaces and moves all of them onto the one
/// emote/animation the user picks, saved as a new standalone .pmp. The input
/// modpack is never modified.
/// </summary>
public partial class AnimationToolsViewModel : ViewModelBase
{
    private const int MaxDestinationChoices = 60;

    private readonly AnimationRetargeter _retargeter;
    private readonly AnimationTimelineCatalog _catalog;
    private readonly IFilePickerService _files;
    private readonly ILogger<AnimationToolsViewModel> _logger;

    private string? _modpackPath;
    private bool _syncingSelection;

    [ObservableProperty]
    private bool _isRetargetPanelOpen;

    [ObservableProperty]
    private string _modName = "";

    /// <summary>Left column: every modded animation and where it ends up.</summary>
    public ObservableCollection<AnimationRowViewModel> Animations { get; } = [];

    [ObservableProperty]
    private bool _hasBindings;

    /// <summary>The one target for the whole mod; stays picked while the search hides it from the list.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveRetargetedCommand))]
    private AnimationTimeline? _destination;

    [ObservableProperty]
    private string _destinationSearch = "";

    public ObservableCollection<AnimationTimeline> DestinationChoices { get; } = [];

    [ObservableProperty]
    private AnimationTimeline? _selectedDestination;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveRetargetedCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = "";

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private string? _resultText;

    [ObservableProperty]
    private string? _warningsText;

    public AnimationToolsViewModel(
        AnimationRetargeter retargeter,
        AnimationTimelineCatalog catalog,
        IFilePickerService files,
        ILogger<AnimationToolsViewModel> logger)
    {
        _retargeter = retargeter;
        _catalog = catalog;
        _files = files;
        _logger = logger;
    }

    [RelayCommand]
    private async Task OpenRetargetAsync()
    {
        ErrorText = null;
        var modpack = await _files.OpenFileAsync(
            "Select an animation mod to retarget", "Modpacks", ModpackFile.PickerPatterns);
        if (modpack is null)
            return;

        await AnalyzeAsync(modpack);
    }

    private async Task AnalyzeAsync(string modpack)
    {
        IsBusy = true;
        BusyText = "Analyzing mod…";
        try
        {
            var analysis = await _retargeter.AnalyzeAsync(modpack);
            _modpackPath = modpack;
            ModName = analysis.ModName;
            ResultText = null;
            WarningsText = analysis.Notes.Count == 0 ? null : string.Join("\n", analysis.Notes);

            Animations.Clear();
            foreach (var binding in analysis.Bindings)
                Animations.Add(new AnimationRowViewModel(binding, UpdateRoutes));
            HasBindings = Animations.Count > 0;
            Destination = null;
            _syncingSelection = true;
            DestinationSearch = "";
            _syncingSelection = false;
            RefreshDestinations();
            UpdateRoutes();
            IsRetargetPanelOpen = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Animation modpack analysis failed for {Modpack}", modpack);
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnDestinationSearchChanged(string value)
    {
        if (!_syncingSelection)
            RefreshDestinations();
    }

    /// <summary>Picking a destination on the right applies to the whole mod.</summary>
    partial void OnSelectedDestinationChanged(AnimationTimeline? value)
    {
        if (!_syncingSelection)
            Destination = value;
    }

    partial void OnDestinationChanged(AnimationTimeline? value) => UpdateRoutes();

    private AnimationBinding[] IncludedBindings =>
        Animations.Where(a => a.IsIncluded).Select(a => a.Binding).ToArray();

    /// <summary>Shows on every row what the picked target does with it.</summary>
    private void UpdateRoutes()
    {
        var routes = Destination is { } destination
            ? _retargeter.RouteOnto(IncludedBindings, destination).ToDictionary(r => r.Binding)
            : [];
        foreach (var row in Animations)
        {
            row.TargetLabel = !row.IsIncluded ? "stays on its own emote"
                : !routes.TryGetValue(row.Binding, out var route) ? "→ pick a target on the right"
                : route.Kind switch
                {
                    AnimationRouteKind.Kept => "stays as it is (not a character animation)",
                    AnimationRouteKind.LeftOut => $"left out: {route.Reason}",
                    _ => $"→ {route.Destination!.Label}",
                };
        }

        SaveRetargetedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Emotes and animations the mod can move onto, filtered by the
    /// search text. A search containing "/" also matches raw timeline keys
    /// (battle animations, facials, …) beyond the curated emote list.
    /// </summary>
    private void RefreshDestinations()
    {
        var search = DestinationSearch.Trim();
        var matches = _catalog.Destinations
            .Where(d => search.Length == 0
                || d.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || d.Key.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Take(MaxDestinationChoices)
            .ToList();
        if (search.Contains('/') && matches.Count < MaxDestinationChoices)
        {
            var seen = matches.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            matches.AddRange(_catalog.SearchRawKeys(search.ToLowerInvariant())
                .Where(k => !seen.Contains(k))
                .Take(MaxDestinationChoices - matches.Count)
                .Select(_catalog.Describe));
        }

        _syncingSelection = true;
        DestinationChoices.Clear();
        foreach (var choice in matches)
            DestinationChoices.Add(choice);

        // Keep the picked target selected, even when the filter hides it.
        if (Destination is { } picked)
        {
            var match = DestinationChoices.FirstOrDefault(c => c.Key == picked.Key);
            if (match is null)
                DestinationChoices.Insert(0, picked);
            SelectedDestination = match ?? picked;
        }
        else
        {
            SelectedDestination = null;
        }

        _syncingSelection = false;
    }

    /// <summary>
    /// A destination's display name as a file name fragment: the slash
    /// command parenthetical goes ("Dance (/dance)" → "Dance"), and any
    /// slashes a raw timeline key carries become hyphens.
    /// </summary>
    internal static string FileNameSafeDestination(string displayName)
    {
        var parenthetical = displayName.IndexOf(" (/", StringComparison.Ordinal);
        if (parenthetical > 0 && displayName.EndsWith(')'))
            displayName = displayName[..parenthetical];
        return displayName.Replace('/', '-');
    }

    private bool CanSaveRetargeted => !IsBusy && Destination is not null && Animations.Any(a => a.IsIncluded);

    [RelayCommand(CanExecute = nameof(CanSaveRetargeted))]
    private async Task SaveRetargetedAsync()
    {
        if (_modpackPath is null || Destination is not { } destination)
            return;

        ErrorText = null;
        var suggestedName = $"{ModName} - {FileNameSafeDestination(destination.DisplayName)}.pmp";
        var output = await _files.SaveFileAsync(
            "Save retargeted modpack", suggestedName, "Penumbra Mod Package", ["*.pmp"]);
        if (output is null)
            return;

        IsBusy = true;
        BusyText = "Retargeting animations…";
        try
        {
            var report = await _retargeter.RetargetAllAsync(_modpackPath, IncludedBindings, destination, output);
            ResultText = report.Summary() + $"\nSaved to {output}";
            WarningsText = report.Warnings.Count == 0 ? null : string.Join("\n", report.Warnings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Animation retarget failed for {Modpack}", _modpackPath);
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CloseRetargetPanel() => IsRetargetPanelOpen = false;

    /// <summary>
    /// Dev/testing hook: runs the whole flow headlessly from a spec
    /// "modpack|destination key or display name|output path".
    /// </summary>
    public async Task RetargetHeadlessAsync(string spec)
    {
        var parts = spec.Split('|');
        if (parts.Length != 3)
        {
            ErrorText = "MOONLACE_AUTORETARGETANIM needs \"modpack|destination key or name|output path\".";
            return;
        }

        await AnalyzeAsync(parts[0]);
        if (!HasBindings)
        {
            ErrorText ??= "The modpack has no retargetable animations.";
            return;
        }

        try
        {
            var destination = _catalog.Destinations.FirstOrDefault(d => d.Key == parts[1])
                ?? _catalog.Destinations.First(d =>
                    d.DisplayName.Contains(parts[1], StringComparison.OrdinalIgnoreCase));
            Destination = destination;
            RefreshDestinations();
            var report = await _retargeter.RetargetAllAsync(parts[0], IncludedBindings, destination, parts[2]);
            ResultText = report.Summary() + $"\nSaved to {parts[2]}";
            WarningsText = report.Warnings.Count == 0 ? null : string.Join("\n", report.Warnings);
            _logger.LogInformation("Headless animation retarget: {Summary}", report.Summary());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Headless animation retarget failed");
            ErrorText = ex.Message;
        }
    }
}
