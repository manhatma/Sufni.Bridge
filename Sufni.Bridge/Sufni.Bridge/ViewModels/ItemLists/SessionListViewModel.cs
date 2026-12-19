using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DynamicData;
using DynamicData.Binding;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Services;
using Sufni.Bridge.ViewModels.Items;

namespace Sufni.Bridge.ViewModels.ItemLists;

public partial class SetupFilterItem : ObservableObject
{
    public Guid? SetupId { get; }
    public string Name { get; }
    [ObservableProperty] private bool isChecked;

    public SetupFilterItem(Guid? setupId, string name, bool isChecked = true)
    {
        SetupId = setupId;
        Name = name;
        IsChecked = isChecked;
    }
}

public enum SetupParameterField
{
    SpringRate,
    VolumeSpacers,
    Hsc,
    Lsc,
    Hsr,
    Lsr,
    TirePressure
}

public enum SetupParameterSide
{
    Front,
    Rear,
    Any
}

public sealed record SetupParameterFieldOption(SetupParameterField Value, string Name);
public sealed record SetupParameterSideOption(SetupParameterSide Value, string Name);

public class SetupParameterFilterItem : ObservableObject
{
    private static readonly IReadOnlyList<SetupParameterFieldOption> AvailableFields =
    [
        new(SetupParameterField.SpringRate, "Spring rate"),
        new(SetupParameterField.VolumeSpacers, "Volume spacers"),
        new(SetupParameterField.Hsc, "HSC"),
        new(SetupParameterField.Lsc, "LSC"),
        new(SetupParameterField.Hsr, "HSR"),
        new(SetupParameterField.Lsr, "LSR"),
        new(SetupParameterField.TirePressure, "Tire pressure")
    ];

    private static readonly IReadOnlyList<SetupParameterSideOption> AvailableSides =
    [
        new(SetupParameterSide.Front, "Front"),
        new(SetupParameterSide.Rear, "Rear"),
        new(SetupParameterSide.Any, "Any")
    ];

    private SetupParameterField selectedField = SetupParameterField.SpringRate;
    private SetupParameterSide side = SetupParameterSide.Any;
    private string? valueText;
    private string? toleranceText = "5";

    public IReadOnlyList<SetupParameterFieldOption> FieldOptions => AvailableFields;
    public IReadOnlyList<SetupParameterSideOption> SideOptions => AvailableSides;

    public SetupParameterField Field
    {
        get => selectedField;
        set
        {
            if (!SetProperty(ref selectedField, value)) return;
            OnPropertyChanged(nameof(SelectedFieldOption));
            ToleranceText = DefaultTolerance(value).ToString(CultureInfo.InvariantCulture);
        }
    }

    public SetupParameterSide Side
    {
        get => side;
        set
        {
            if (!SetProperty(ref side, value)) return;
            OnPropertyChanged(nameof(SelectedSideOption));
        }
    }

    public SetupParameterFieldOption SelectedFieldOption
    {
        get => AvailableFields.First(option => option.Value == Field);
        set => Field = value.Value;
    }

    public SetupParameterSideOption SelectedSideOption
    {
        get => AvailableSides.First(option => option.Value == Side);
        set => Side = value.Value;
    }

    public string? ValueText
    {
        get => valueText;
        set
        {
            if (!SetProperty(ref valueText, value)) return;
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(ParsedValue));
        }
    }

    public string? ToleranceText
    {
        get => toleranceText;
        set
        {
            if (!SetProperty(ref toleranceText, value)) return;
            OnPropertyChanged(nameof(ParsedTolerance));
        }
    }

    public double? ParsedValue => NumberParser.TryParseFirst(ValueText, out var value) ? value : null;
    public double ParsedTolerance => NumberParser.TryParseFirst(ToleranceText, out var tolerance) ? tolerance : 0;
    public bool IsActive => ParsedValue.HasValue;

    public bool Matches(Session session)
    {
        if (ParsedValue is not { } target) return true;

        (double? front, double? rear) = Field switch
        {
            SetupParameterField.SpringRate =>
                (NumberParser.ParseFirstOrNull(session.FrontSpringRate),
                    NumberParser.ParseFirstOrNull(session.RearSpringRate)),
            SetupParameterField.VolumeSpacers => (session.FrontVolSpc, session.RearVolSpc),
            SetupParameterField.Hsc =>
                (session.FrontHighSpeedCompression, session.RearHighSpeedCompression),
            SetupParameterField.Lsc =>
                (session.FrontLowSpeedCompression, session.RearLowSpeedCompression),
            SetupParameterField.Hsr =>
                (session.FrontHighSpeedRebound, session.RearHighSpeedRebound),
            SetupParameterField.Lsr =>
                (session.FrontLowSpeedRebound, session.RearLowSpeedRebound),
            SetupParameterField.TirePressure =>
                (session.FrontTirePressure, session.RearTirePressure),
            _ => (null, null)
        };

        bool MatchesValue(double? sessionValue) =>
            sessionValue.HasValue && Math.Abs(sessionValue.Value - target) <= ParsedTolerance;

        return Side switch
        {
            SetupParameterSide.Front => MatchesValue(front),
            SetupParameterSide.Rear => MatchesValue(rear),
            SetupParameterSide.Any => MatchesValue(front) || MatchesValue(rear),
            _ => false
        };
    }

    private static double DefaultTolerance(SetupParameterField parameterField) => parameterField switch
    {
        SetupParameterField.SpringRate => 5,
        SetupParameterField.VolumeSpacers => 0.5,
        SetupParameterField.Hsc or SetupParameterField.Lsc or
            SetupParameterField.Hsr or SetupParameterField.Lsr => 1,
        SetupParameterField.TirePressure => 5,
        _ => 0
    };
}

internal static partial class NumberParser
{
    [GeneratedRegex(@"[-+]?(?:\d+(?:[.,]\d*)?|[.,]\d+)")]
    private static partial Regex FirstNumberRegex();

    public static bool TryParseFirst(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var match = FirstNumberRegex().Match(text);
        return match.Success && double.TryParse(match.Value.Replace(',', '.'),
            NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public static double? ParseFirstOrNull(string? text) =>
        TryParseFirst(text, out var value) ? value : null;
}

public partial class SessionListViewModel : ItemListViewModelBase
{
    [ObservableProperty] private bool isCompareMode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompareSelection))]
    [NotifyPropertyChangedFor(nameof(HasEnoughCompareSelections))]
    private int compareSelectionCount;
    [ObservableProperty] private bool isFilterMenuOpen;
    [ObservableProperty] private bool isFilterActive;
    [ObservableProperty] private bool isCombineMode;
    [ObservableProperty] private int combineSelectionCount;
    [ObservableProperty] private bool combineSetupMismatch;
    [ObservableProperty] private bool combineDepthExceeded;
    [ObservableProperty] private bool isCombining;
    [ObservableProperty] private bool isDeleteMode;
    [ObservableProperty] private int deleteSelectionCount;
    public bool HasCompareSelection => CompareSelectionCount > 0;
    public bool HasEnoughCompareSelections => CompareSelectionCount >= 2;
    public string DeleteConfirmLabel => HasSelectedCombinedSessions ? "Uncombine" : "Delete";

    public ObservableCollection<SetupFilterItem> SetupFilters { get; } = [];
    public ObservableCollection<SetupParameterFilterItem> ParameterFilters { get; } = [];
    public bool HasParameterFilters => ParameterFilters.Count > 0;

    // Track which setup IDs are currently allowed (null = no filter active / all)
    private HashSet<Guid?>? _allowedSetupIds;

    // Remember previously selected session IDs across mode toggles
    private readonly HashSet<Guid> _lastCompareSelection = [];
    private readonly HashSet<Guid> _lastCombineSelection = [];

    // Track combined session IDs for marking
    private HashSet<Guid> _combinedIds = [];
    private readonly Dictionary<DateOnly, bool> _expandState = new();
    private bool _noDateExpanded;

    // User-defined day-group labels, keyed by calendar day. Loaded once per LoadFromDatabase
    // and kept in sync by PersistDayLabelAsync; RebuildDayGroups re-applies them because it
    // recreates every group VM on each source change.
    private readonly Dictionary<DateOnly, string> _dayLabels = new();
    private bool HasSelectedCombinedSessions
    {
        get
        {
            var selected = Items
                .Where(i => i.IsSelectedForCompare)
                .OfType<SessionViewModel>()
                .ToList();
            return selected.Count > 0 && selected.All(s => s.IsCombinedSession);
        }
    }

    public ObservableCollection<SessionDayGroupViewModel> DayGroups { get; } = [];

    // ---- Compare-selection tree helpers -----------------------------------------------------
    //
    // Sub-sessions of a combined session live only inside their parent's SubSessions collection,
    // never in Items/Source/DayGroups. Compare-mode selection (count/restore/gather/mutual
    // exclusion) must therefore walk the whole tree, not just the top-level Items.

    // All sessions reachable from Items: each top-level session plus every sub-session nested
    // beneath it, at any depth.
    private IEnumerable<SessionViewModel> AllSessionsFlat() =>
        Items.OfType<SessionViewModel>().SelectMany(s => new[] { s }.Concat(Descendants(s)));

    private static IEnumerable<SessionViewModel> Descendants(SessionViewModel node) =>
        node.SubSessions.SelectMany(s => new[] { s }.Concat(Descendants(s)));

    // The chain of combined-session ancestors of target, from some top-level session down to
    // (but excluding) target itself. Empty if target is a top-level session or not found.
    private IEnumerable<SessionViewModel> Ancestors(SessionViewModel target)
    {
        foreach (var top in Items.OfType<SessionViewModel>())
        {
            if (top == target) yield break;

            var chain = new List<SessionViewModel>();
            if (CollectAncestorChain(top, target, chain))
            {
                foreach (var a in chain)
                    yield return a;
                yield break;
            }
        }
    }

    private static bool CollectAncestorChain(SessionViewModel node, SessionViewModel target, List<SessionViewModel> chain)
    {
        foreach (var child in node.SubSessions)
        {
            if (child == target)
            {
                chain.Add(node);
                return true;
            }
            if (CollectAncestorChain(child, target, chain))
            {
                chain.Add(node);
                return true;
            }
        }
        return false;
    }

    private void RebuildDayGroups()
    {
        // Save expand states
        foreach (var g in DayGroups)
        {
            if (g.Date.HasValue)
                _expandState[g.Date.Value] = g.IsExpanded;
            else
                _noDateExpanded = g.IsExpanded;
        }

        DayGroups.Clear();

        var groups = items
            .OfType<SessionViewModel>()
            .GroupBy(s => s.Timestamp.HasValue ? DateOnly.FromDateTime(s.Timestamp.Value) : (DateOnly?)null)
            .OrderByDescending(g => g.Key);

        bool isFirst = true;
        foreach (var g in groups)
        {
            bool expanded;
            if (g.Key.HasValue)
                expanded = _expandState.TryGetValue(g.Key.Value, out var saved) ? saved : isFirst;
            else
                expanded = _noDateExpanded;

            var dayGroup = new SessionDayGroupViewModel(g.Key, expanded);
            if (g.Key.HasValue && _dayLabels.TryGetValue(g.Key.Value, out var label))
                dayGroup.Label = label;
            dayGroup.PersistLabel = PersistDayLabelAsync;
            foreach (var s in g.OrderByDescending(s => s.Timestamp))
                dayGroup.Sessions.Add(s);
            DayGroups.Add(dayGroup);
            isFirst = false;
        }
    }

    public override void ConnectSource()
    {
        Source.Connect()
            .Filter(vm => string.IsNullOrEmpty(SearchText) ||
                           (vm.Name is not null &&
                            vm.Name!.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase)) ||
                           (vm is SessionViewModel svm &&
                            svm.Description is not null &&
                            svm.Description!.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase)))
            .Filter(svm => (DateFilterFrom is null || svm.Timestamp >= DateFilterFrom) &&
                           (DateFilterTo is null || svm.Timestamp <= DateFilterTo))
            .Filter(vm => _allowedSetupIds is null ||
                          (vm is SessionViewModel svm && _allowedSetupIds.Contains(svm.SessionModel.Setup)))
            .Filter(vm => vm is not SessionViewModel svm ||
                          ParameterFilters.Where(filter => filter.IsActive)
                              .All(filter => filter.Matches(svm.SessionModel)))
            .SortAndBind(out items, SortExpressionComparer<ItemViewModelBase>.Descending(svm => svm.Timestamp!))
            .DisposeMany()
            .Subscribe(_ => RebuildDayGroups());
    }

    protected override async Task DeleteImplementation(ItemViewModelBase vm)
    {
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");
        await databaseService.DeleteSessionAsync(vm.Id);
    }

    private async Task LoadSessionsAsync()
    {
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");

        try
        {
            // Day labels must be in place before sessions hit Source: every Source change
            // triggers RebuildDayGroups, which reads them.
            _dayLabels.Clear();
            foreach (var dayLabel in await databaseService.GetDayLabelsAsync())
            {
                if (DateOnly.TryParseExact(dayLabel.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date))
                    _dayLabels[date] = dayLabel.Label;
            }

            var sessionList = await databaseService.GetSessionsAsync();
            _combinedIds = await databaseService.GetAllCombinedIdsAsync();

            // Build all ViewModels
            var sessionMap = new Dictionary<Guid, SessionViewModel>();
            foreach (var session in sessionList)
            {
                var svm = new SessionViewModel(session, true);
                if (_combinedIds.Contains(session.Id))
                    svm.IsCombinedSession = true;
                sessionMap[session.Id] = svm;
            }

            // Populate SubSessions for combined sessions and collect all source IDs.
            // Sub-sessions are listed newest-first to match the global session list order.
            var allSourceIds = new HashSet<Guid>();
            foreach (var combinedId in _combinedIds)
            {
                if (!sessionMap.TryGetValue(combinedId, out var combinedVm)) continue;
                var sourceIds = await databaseService.GetCombinedSourcesAsync(combinedId);
                var sourceVms = new List<SessionViewModel>();
                foreach (var sourceId in sourceIds)
                {
                    allSourceIds.Add(sourceId);
                    if (sessionMap.TryGetValue(sourceId, out var sourceVm))
                        sourceVms.Add(sourceVm);
                }
                foreach (var sourceVm in sourceVms.OrderByDescending(s => s.Timestamp ?? DateTime.MinValue))
                    combinedVm.SubSessions.Add(sourceVm);
            }

            // Add only non-source sessions to the main list in a single batch so DynamicData
            // rebuilds DayGroups once instead of once per session (O(N^2) on cold start).
            Source.Edit(updater =>
            {
                foreach (var (id, svm) in sessionMap)
                {
                    if (!allSourceIds.Contains(id))
                        updater.AddOrUpdate(svm);
                }
            });
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"Could not load Sessions: {e.Message}");
        }
    }

    // Invoked by a day group when the user commits a label edit; writes through to the DB
    // and keeps the lookup used by RebuildDayGroups in sync. An empty label deletes the row.
    private async Task PersistDayLabelAsync(SessionDayGroupViewModel group)
    {
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");
        if (group.Date is not { } date) return;

        try
        {
            var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(group.Label))
            {
                _dayLabels.Remove(date);
                await databaseService.DeleteDayLabelAsync(key);
            }
            else
            {
                _dayLabels[date] = group.Label;
                await databaseService.PutDayLabelAsync(new DayLabel { Date = key, Label = group.Label });
            }
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"Could not save day label: {e.Message}");
        }
    }

    public override async Task LoadFromDatabase()
    {
        Source.Clear();
        await LoadSessionsAsync();
        await LoadSetupFiltersAsync();

        // Backfill duration for sessions imported before duration tracking was added
        _ = Task.Run(async () =>
        {
            try { await databaseService!.BackfillDurationAsync(); }
            catch { /* non-critical */ }
        });
    }

    [RelayCommand]
    private async Task ImportGpx()
    {
        var filesService = App.Current?.Services?.GetService<IFilesService>();
        if (filesService is null) return;
        try
        {
            var file = await filesService.OpenGpxFileAsync();
            if (file is null) return;
            await using var stream = await file.OpenReadAsync();
            await ImportGpxStreamAsync(stream, file.Name);
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"GPX import failed: {e.Message}");
        }
    }

    public async Task ImportGpxFromPathAsync(string path)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            await ImportGpxStreamAsync(stream, Path.GetFileName(path));
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"GPX import failed: {e.Message}");
        }
    }

    private async Task ImportGpxStreamAsync(Stream stream, string fileName)
    {
        var importService = App.Current?.Services?.GetService<IGpxImportService>();
        Debug.Assert(importService != null, nameof(importService) + " != null");
        var result = await importService.ImportAsync(stream, fileName);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!result.Success)
            {
                ErrorMessages.Add(result.Error ?? "GPX import failed");
                return;
            }

            foreach (var svm in AllSessionsFlat())
            {
                if (result.AssignedSessionIds.Contains(svm.Id))
                    svm.ApplyTrackId(result.TrackId);
            }

            var start = DateTimeOffset.FromUnixTimeMilliseconds(result.StartTimeMs).UtcDateTime;
            var end = DateTimeOffset.FromUnixTimeMilliseconds(result.EndTimeMs).UtcDateTime;
            var range = $"{start:HH:mm}–{end:HH:mm} UTC";
            var offsetNote = result.TimeOffsetEstimated
                ? $" GPS offset: {result.TimeOffsetMs / 1000.0:+0.0;-0.0;0.0} s"
                : "";
            if (result.AssignedSessionNames.Count == 0)
            {
                Notifications.Add($"Imported \"{result.TrackName}\" ({range}). No matching sessions.{offsetNote}");
                return;
            }

            Notifications.Add(
                $"Imported \"{result.TrackName}\" ({range}). Assigned to: {string.Join(", ", result.AssignedSessionNames)}.{offsetNote}");
        });
    }

    private async Task LoadSetupFiltersAsync()
    {
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");

        try
        {
            var setups = await databaseService.GetSetupsAsync();
            SetupFilters.Clear();
            SetupFilters.Add(new SetupFilterItem(null, "All", true) { });
            foreach (var setup in setups.OrderBy(s => s.Name))
            {
                var item = new SetupFilterItem(setup.Id, setup.Name);
                SetupFilters.Add(item);
            }
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"Could not load Setups for filter: {e.Message}");
        }
    }

    [RelayCommand]
    private void ToggleFilterMenu()
    {
        IsFilterMenuOpen = !IsFilterMenuOpen;
    }

    [RelayCommand]
    private void ToggleSetupFilter(SetupFilterItem filterItem)
    {
        if (filterItem.Name == "All")
        {
            // "All" toggles all items
            var newState = !filterItem.IsChecked;
            foreach (var item in SetupFilters)
                item.IsChecked = newState;
        }
        else
        {
            filterItem.IsChecked = !filterItem.IsChecked;

            // Update "All" state: checked if all individual items are checked
            var allItem = SetupFilters.FirstOrDefault(f => f.Name == "All");
            if (allItem != null)
                allItem.IsChecked = SetupFilters.Where(f => f.Name != "All").All(f => f.IsChecked);
        }

        // Rebuild allowed set
        var allChecked = SetupFilters.Where(f => f.Name != "All").All(f => f.IsChecked);
        var noneChecked = SetupFilters.Where(f => f.Name != "All").All(f => !f.IsChecked);

        if (allChecked || noneChecked)
        {
            _allowedSetupIds = null; // No filter = show all
        }
        else
        {
            _allowedSetupIds = SetupFilters
                .Where(f => f.Name != "All" && f.IsChecked)
                .Select(f => (Guid?)f.SetupId)
                .ToHashSet();
        }

        UpdateFilterActive();
        Source.Refresh();
    }

    [RelayCommand]
    private void AddParameterFilter()
    {
        var filter = new SetupParameterFilterItem();
        filter.PropertyChanged += OnParameterFilterChanged;
        ParameterFilters.Add(filter);
        OnPropertyChanged(nameof(HasParameterFilters));
        UpdateFilterActive();
        Source.Refresh();
    }

    [RelayCommand]
    private void RemoveParameterFilter(SetupParameterFilterItem filter)
    {
        if (!ParameterFilters.Remove(filter)) return;

        filter.PropertyChanged -= OnParameterFilterChanged;
        OnPropertyChanged(nameof(HasParameterFilters));
        UpdateFilterActive();
        Source.Refresh();
    }

    [RelayCommand]
    private void ClearParameterFilters()
    {
        foreach (var filter in ParameterFilters)
            filter.PropertyChanged -= OnParameterFilterChanged;

        ParameterFilters.Clear();
        OnPropertyChanged(nameof(HasParameterFilters));
        UpdateFilterActive();
        Source.Refresh();
    }

    private void OnParameterFilterChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateFilterActive();
        Source.Refresh();
    }

    private void UpdateFilterActive()
    {
        IsFilterActive = _allowedSetupIds is not null || ParameterFilters.Any(filter => filter.IsActive);
    }

    private void ClearSelectionMode()
    {
        // Clear sub-session selections too — otherwise a stale compare-mode selection on a
        // sub-session (invisible in combine/delete mode) would linger and corrupt counts.
        // AllSessionsFlat() already covers every top-level item plus its sub-sessions.
        foreach (var item in AllSessionsFlat())
            item.IsSelectedForCompare = false;
        CompareSelectionCount = 0;
        CombineSelectionCount = 0;
        CombineSetupMismatch = false;
        CombineDepthExceeded = false;
        DeleteSelectionCount = 0;
        OnPropertyChanged(nameof(DeleteConfirmLabel));
    }

    [RelayCommand]
    private void ToggleCompareMode()
    {
        IsCompareMode = !IsCompareMode;

        if (IsCompareMode)
        {
            IsCombineMode = false;
            IsDeleteMode = false;
            ClearSelectionMode();

            // Restore previous selection (may include sub-session ids)
            var count = 0;
            foreach (var item in AllSessionsFlat())
            {
                if (_lastCompareSelection.Contains(item.Id))
                {
                    item.IsSelectedForCompare = true;
                    count++;
                }
            }
            CompareSelectionCount = count;
        }
        else
        {
            _lastCompareSelection.Clear();
            foreach (var item in AllSessionsFlat())
            {
                if (item.IsSelectedForCompare)
                    _lastCompareSelection.Add(item.Id);
                item.IsSelectedForCompare = false;
            }
            CompareSelectionCount = 0;
        }
    }

    [RelayCommand]
    private void ToggleCompareSelection(ItemViewModelBase item)
    {
        if (item.IsSelectedForCompare)
        {
            item.IsSelectedForCompare = false;
            CompareSelectionCount--;
            return;
        }

        // A combined session and any of its own sub-sessions (ancestors or descendants,
        // recursively) are mutually exclusive as compare candidates: selecting one deselects
        // any already-selected relative first. Unrelated sessions — including sub-sessions of
        // a *different* combined session — are unaffected.
        if (item is SessionViewModel svm)
        {
            var conflicts = Ancestors(svm).Concat(Descendants(svm)).Where(c => c.IsSelectedForCompare).ToList();
            foreach (var conflict in conflicts)
            {
                conflict.IsSelectedForCompare = false;
                CompareSelectionCount--;
            }
        }

        if (CompareSelectionCount >= 3) return;

        item.IsSelectedForCompare = true;
        CompareSelectionCount++;
    }

    [RelayCommand]
    private void ClearCompareSelection()
    {
        foreach (var item in AllSessionsFlat())
            item.IsSelectedForCompare = false;
        CompareSelectionCount = 0;
    }

    [RelayCommand]
    private void OpenComparison()
    {
        var selected = AllSessionsFlat()
            .Where(s => s.IsSelectedForCompare)
            .ToList();

        if (selected.Count < 2) return;

        // Remember selection for next time
        _lastCompareSelection.Clear();
        foreach (var item in selected)
            _lastCompareSelection.Add(item.Id);

        var mainViewModel = App.Current?.Services?.GetService<MainViewModel>();
        Debug.Assert(mainViewModel != null, nameof(mainViewModel) + " != null");

        var compareVm = new CompareSessionsViewModel(selected);
        mainViewModel.OpenView(compareVm);

        // Reset compare mode UI
        IsCompareMode = false;
        foreach (var item in AllSessionsFlat())
        {
            item.IsSelectedForCompare = false;
        }
        CompareSelectionCount = 0;
    }

    [RelayCommand]
    private void ToggleCombineMode()
    {
        IsCombineMode = !IsCombineMode;

        if (IsCombineMode)
        {
            IsCompareMode = false;
            IsDeleteMode = false;
            ClearSelectionMode();

            var count = 0;
            foreach (var item in Items)
            {
                if (_lastCombineSelection.Contains(item.Id))
                {
                    item.IsSelectedForCompare = true;
                    count++;
                }
            }
            CombineSelectionCount = count;
            CheckCombineCompatibility();
        }
        else
        {
            _lastCombineSelection.Clear();
            foreach (var item in Items)
            {
                if (item.IsSelectedForCompare)
                    _lastCombineSelection.Add(item.Id);
                item.IsSelectedForCompare = false;
            }
            CombineSelectionCount = 0;
            CombineSetupMismatch = false;
            CombineDepthExceeded = false;
        }
    }

    [RelayCommand]
    private void ToggleCombineSelection(ItemViewModelBase item)
    {
        if (item.IsSelectedForCompare)
        {
            item.IsSelectedForCompare = false;
            CombineSelectionCount--;
        }
        else
        {
            item.IsSelectedForCompare = true;
            CombineSelectionCount++;
        }
        CheckCombineCompatibility();
    }

    private void CheckCombineCompatibility()
    {
        var selected = Items
            .Where(i => i.IsSelectedForCompare)
            .OfType<SessionViewModel>()
            .ToList();

        if (selected.Count < 2)
        {
            CombineSetupMismatch = false;
            CombineDepthExceeded = false;
            return;
        }

        var firstSetup = selected[0].SessionModel.Setup;
        CombineSetupMismatch = selected.Any(s => s.SessionModel.Setup != firstSetup);

        // Max nesting depth is 3: result depth = max(sub-depths) + 1 ≤ 3
        var maxDepth = selected.Max(s => s.NestingDepth);
        CombineDepthExceeded = maxDepth + 1 > 3;
    }

    [RelayCommand]
    private async Task CombineSessions()
    {
        var databaseService = App.Current?.Services?.GetService<IDatabaseService>();
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");

        var selected = Items
            .Where(i => i.IsSelectedForCompare)
            .OfType<SessionViewModel>()
            .OrderBy(s => s.Timestamp)
            .ToList();

        if (selected.Count < 2) return;

        IsCombining = true;
        try
        {
            // Load telemetry data for all selected sessions
            var telemetryDataList = new List<TelemetryData>();
            foreach (var svm in selected)
            {
                var td = await databaseService.GetSessionPsstAsync(svm.Id);
                if (td is null)
                {
                    ErrorMessages.Add($"Could not load telemetry for '{svm.Name}'");
                    return;
                }
                // Apply crop if set — combine uses the cropped slice, not the full session
                if (svm.SessionModel.CropStartSample.HasValue && svm.SessionModel.CropEndSample.HasValue)
                    td = td.CreateCroppedCopy(svm.SessionModel.CropStartSample.Value, svm.SessionModel.CropEndSample.Value);
                telemetryDataList.Add(td);
            }

            // Build combined name — session names + shared date in parentheses if all on same day
            // Strip any existing date suffix "(dd.MM.yyyy)" or "(dd/MM/yyyy)" so re-combining doesn't duplicate it
            var sessionNames = selected.Select(s =>
            {
                var trimmed = s.Name?.TrimStart('0') ?? "";
                trimmed = System.Text.RegularExpressions.Regex.Replace(trimmed, @"\s*\(\d{2}[./]\d{2}[./]\d{4}\)\s*$", "").TrimEnd();
                return trimmed.Length == 0 ? "0" : trimmed;
            }).ToList();
            var namesPart = string.Join(" + ", sessionNames);

            var dates = selected
                .Where(s => s.Timestamp.HasValue)
                .Select(s => s.Timestamp!.Value.Date)
                .Distinct()
                .ToList();
            var datePart = dates.Count == 1 ? $" ({dates[0]:dd/MM/yyyy})" : "";

            var combinedName = namesPart + datePart;
            if (combinedName.Length > 80)
                combinedName = combinedName[..77] + "...";
            // No text prefix — chain icon is shown in the list

            // Combine telemetry
            var combined = TelemetryData.CombineSessions(telemetryDataList, combinedName);
            var serialized = MessagePackSerializer.Serialize(combined);

            // Compute combined duration
            var combinedSampleCount = Math.Max(combined.Front.Travel?.Length ?? 0, combined.Rear.Travel?.Length ?? 0);
            var combinedDuration = combined.SampleRate > 0 ? combinedSampleCount / combined.SampleRate : 0;

            // Create session record
            var firstSession = selected[0].SessionModel;
            var firstTimestamp = selected
                .Where(s => s.SessionModel.Timestamp.HasValue)
                .Min(s => s.SessionModel.Timestamp)
                ?? firstSession.Timestamp
                ?? (int)DateTimeOffset.Now.ToUnixTimeSeconds();
            var newSession = new Session(
                id: Guid.NewGuid(),
                name: combinedName,
                description: $"Combined from {selected.Count} sessions",
                setup: firstSession.Setup,
                timestamp: firstTimestamp)
            {
                ProcessedData = serialized,
                FrontSpringRate = firstSession.FrontSpringRate,
                RearSpringRate = firstSession.RearSpringRate,
                FrontVolSpc = firstSession.FrontVolSpc,
                RearVolSpc = firstSession.RearVolSpc,
                FrontHighSpeedCompression = firstSession.FrontHighSpeedCompression,
                FrontLowSpeedCompression = firstSession.FrontLowSpeedCompression,
                FrontLowSpeedRebound = firstSession.FrontLowSpeedRebound,
                FrontHighSpeedRebound = firstSession.FrontHighSpeedRebound,
                RearHighSpeedCompression = firstSession.RearHighSpeedCompression,
                RearLowSpeedCompression = firstSession.RearLowSpeedCompression,
                RearLowSpeedRebound = firstSession.RearLowSpeedRebound,
                RearHighSpeedRebound = firstSession.RearHighSpeedRebound,
                DurationSeconds = combinedDuration
            };

            // Persist
            await databaseService.PutSessionAsync(newSession);
            await databaseService.PutCombinedSourcesAsync(newSession.Id, selected.Select(s => s.Id).ToList());

            // Add to UI — move source sessions from main list into SubSessions.
            // List sub-sessions newest-first so the order matches the global session list.
            var newVm = new SessionViewModel(newSession, true) { IsCombinedSession = true, IsExpanded = true };
            Source.Edit(updater =>
            {
                foreach (var svm in selected.OrderByDescending(s => s.Timestamp ?? DateTime.MinValue))
                {
                    newVm.SubSessions.Add(svm);
                    updater.Remove(svm);
                }
                updater.AddOrUpdate(newVm);
            });
            _combinedIds.Add(newSession.Id);

            // Reset combine mode
            IsCombineMode = false;
            CombineSelectionCount = 0;
        }
        catch (Exception e)
        {
            ErrorMessages.Add($"Could not combine sessions: {e.Message}");
        }
        finally
        {
            IsCombining = false;
        }
    }

    [RelayCommand]
    private void ToggleDeleteMode()
    {
        IsDeleteMode = !IsDeleteMode;

        if (IsDeleteMode)
        {
            IsCompareMode = false;
            IsCombineMode = false;
            ClearSelectionMode();
        }
        else
        {
            foreach (var item in Items)
                item.IsSelectedForCompare = false;
            DeleteSelectionCount = 0;
        }
        OnPropertyChanged(nameof(DeleteConfirmLabel));
    }

    [RelayCommand]
    private void ToggleDeleteSelection(ItemViewModelBase item)
    {
        if (item.IsSelectedForCompare)
        {
            item.IsSelectedForCompare = false;
            DeleteSelectionCount--;
        }
        else
        {
            item.IsSelectedForCompare = true;
            DeleteSelectionCount++;
        }
        OnPropertyChanged(nameof(DeleteConfirmLabel));
    }

    [RelayCommand]
    private async Task DeleteSelectedSessions()
    {
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");

        var selected = Items
            .Where(i => i.IsSelectedForCompare)
            .ToList();

        if (selected.Count == 0) return;

        var toRestore = new List<SessionViewModel>();
        var toRemove = new List<ItemViewModelBase>();
        foreach (var item in selected)
        {
            if (item is SessionViewModel { IsCombinedSession: true } combinedVm)
            {
                // Dissolve combined session: delete grouping, restore sub-sessions to main list
                await databaseService.DeleteCombinedSourcesAsync(combinedVm.Id);
                await databaseService.DeleteSessionAsync(combinedVm.Id);
                _combinedIds.Remove(combinedVm.Id);

                toRestore.AddRange(combinedVm.SubSessions);
                toRemove.Add(combinedVm);
            }
            else
            {
                toRemove.Add(item);
                await databaseService.DeleteSessionAsync(item.Id);
            }
        }

        Source.Edit(updater =>
        {
            foreach (var sub in toRestore)
                updater.AddOrUpdate(sub);
            foreach (var item in toRemove)
                updater.Remove(item);
        });

        // Reset delete mode
        IsDeleteMode = false;
        DeleteSelectionCount = 0;
        OnPropertyChanged(nameof(DeleteConfirmLabel));
    }
}
