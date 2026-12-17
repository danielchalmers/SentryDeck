using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SentryDeck;

public sealed partial class ClipFiltersViewModel : ObservableObject
{
    private bool _clearing;

    internal event Action Changed;

    public ClipFiltersViewModel()
    {
        Events =
        [
            Event(ClipDisplay.ReasonSentry),
            Event(ClipDisplay.ReasonHonk),
            Event(ClipDisplay.ReasonAlert),
            Event(ClipDisplay.ReasonSaved),
            Event(ClipDisplay.ReasonRecent),
        ];
        Folders =
        [
            Folder(CamSourceFolder.SavedClips),
            Folder(CamSourceFolder.SentryClips),
            Folder(CamSourceFolder.RecentClips),
            Folder(CamSourceFolder.Other),
        ];

        ClipFilterOption Event(string key) => new(ClipDisplay.LabelFor(key), clip => ClipDisplay.ReasonKey(clip) == key, NotifyChanged);
        ClipFilterOption Folder(CamSourceFolder folder) => new(folder.ToString(), clip => clip.SourceFolder == folder, NotifyChanged);
    }

    public IReadOnlyList<ClipFilterOption> Events { get; }
    public IReadOnlyList<ClipFilterOption> Folders { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLocations))]
    private IReadOnlyList<ClipFilterOption> _locations = [];

    public bool ShowLocations => Locations.Count > 1;

    [ObservableProperty]
    private DateTime? _from;

    [ObservableProperty]
    private DateTime? _through;

    public bool IsActive => From.HasValue || Through.HasValue || Events.Concat(Folders).Concat(Locations).Any(option => option.IsSelected);

    partial void OnFromChanged(DateTime? value)
    {
        if (value > Through)
            Through = value;
        else
            NotifyChanged();
    }

    partial void OnThroughChanged(DateTime? value)
    {
        if (value < From)
            From = value;
        else
            NotifyChanged();
    }

    internal void SetLocations(IEnumerable<string> roots)
    {
        var paths = roots.ToArray();
        if (paths.SequenceEqual(Locations.Select(option => option.Label), StringComparer.OrdinalIgnoreCase))
            return;

        // A single remaining drive must never be excluded by a selection the user can no longer see.
        var selected = Locations.Where(option => option.IsSelected).Select(option => option.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Locations = paths.Select(path => new ClipFilterOption(path,
            clip => string.Equals(clip.FullPath, path, StringComparison.OrdinalIgnoreCase) || ClipLibraryViewModel.IsInside(clip.FullPath, path),
            NotifyChanged, paths.Length > 1 && selected.Contains(path))).ToArray();
        OnPropertyChanged(nameof(IsActive));
    }

    internal bool Matches(CamClip clip)
    {
        var day = clip.Timestamp.Date;
        if (day < From || day > Through)
            return false;

        return MatchesAny(Events, clip)
            && MatchesAny(Folders, clip)
            && MatchesAny(Locations, clip);
    }

    // An untouched group leaves every clip eligible.
    private static bool MatchesAny(IReadOnlyList<ClipFilterOption> options, CamClip clip)
    {
        var restricted = false;
        foreach (var option in options)
        {
            if (!option.IsSelected)
                continue;

            if (option.Matches(clip))
                return true;

            restricted = true;
        }

        return !restricted;
    }

    private void NotifyChanged()
    {
        if (_clearing)
            return;

        OnPropertyChanged(nameof(IsActive));
        Changed?.Invoke();
    }

    [RelayCommand]
    private void Clear()
    {
        _clearing = true;
        try
        {
            From = Through = null;
            foreach (var option in Events.Concat(Folders).Concat(Locations))
                option.IsSelected = false;
        }
        finally
        {
            _clearing = false;
        }

        NotifyChanged();
    }
}

public sealed partial class ClipFilterOption(string label, Func<CamClip, bool> matches, Action changed, bool selected = false) : ObservableObject
{
    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isSelected = selected;

    internal bool Matches(CamClip clip) => matches(clip);

    partial void OnIsSelectedChanged(bool value) => changed();
}
