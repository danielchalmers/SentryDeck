using System.IO;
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

        ClipFilterOption Event(string key) => new(ClipDisplay.LabelFor(key), key, NotifyChanged);
    }

    public IReadOnlyList<ClipFilterOption> Events { get; }

    [ObservableProperty]
    private IReadOnlyList<ClipFilterOption> _folders = [];

    private readonly HashSet<string> _selectedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedEvents = [];

    [ObservableProperty]
    private DateTime? _from;

    [ObservableProperty]
    private DateTime? _through;

    internal bool HasFolderSelection => _selectedFolders.Count > 0;

    public bool IsActive => From.HasValue || Through.HasValue || _selectedEvents.Count > 0 || HasFolderSelection;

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

    internal void SetFolders(IEnumerable<CamClip> clips)
    {
        var paths = clips.Select(clip => clip.SourceDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.SequenceEqual(Folders.Select(option => option.Value), StringComparer.OrdinalIgnoreCase))
            return;

        // Only omit the shared prefix. Identically named folders on different drives need their drive letters.
        var parent = paths.Length == 0 ? null : Path.GetDirectoryName(paths[0]);
        while (parent is not null && !paths.All(path => ClipLibraryViewModel.IsInside(path, parent)))
            parent = Path.GetDirectoryName(parent);

        _selectedFolders.IntersectWith(paths);
        Folders = paths.Select(path => new ClipFilterOption(
            parent is null ? path : Path.GetRelativePath(parent, path),
            path, NotifyChanged, _selectedFolders.Contains(path))).ToArray();
        OnPropertyChanged(nameof(IsActive));
    }

    internal bool Matches(CamClip clip)
    {
        var day = clip.Timestamp.Date;
        if (day < From || day > Through)
            return false;

        return (_selectedEvents.Count == 0 || _selectedEvents.Contains(ClipDisplay.ReasonKey(clip)))
            && (_selectedFolders.Count == 0 || _selectedFolders.Contains(clip.SourceDirectory));
    }

    private void NotifyChanged()
    {
        if (_clearing)
            return;

        _selectedEvents.Clear();
        _selectedFolders.Clear();
        foreach (var option in Events.Where(option => option.IsSelected))
            _selectedEvents.Add(option.Value);
        foreach (var option in Folders.Where(option => option.IsSelected))
            _selectedFolders.Add(option.Value);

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
            foreach (var option in Events.Concat(Folders))
                option.IsSelected = false;
        }
        finally
        {
            _clearing = false;
        }

        NotifyChanged();
    }
}

public sealed partial class ClipFilterOption(string label, string value, Action changed, bool selected = false) : ObservableObject
{
    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isSelected = selected;

    public string Value { get; } = value;

    partial void OnIsSelectedChanged(bool value) => changed();
}
