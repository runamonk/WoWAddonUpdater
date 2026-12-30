using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WoWAddonUpdater;

// One line in the addon grid. Linked rows are CurseForge projects; the rest are folders it can't place.
public sealed class AddonRow : INotifyPropertyChanged
{
    private string _name = "", _installed = "", _latest = "", _status = "", _folders = "";
    private bool _updates = true, _isError, _isPart, _expanded, _hasPage, _hasMatches;
    private int _partCount;
    private DateTime? _updatedAt;

    internal AddonRow(string key, long? projectId)
    {
        Key = key;
        ProjectId = projectId;
    }

    internal string Key { get; }
    internal long? ProjectId { get; }
    internal string FirstFolder { get; set; } = "";
    // Set by the service; the checkbox calls it.
    internal Action<AddonRow, bool>? UpdatesChanged { get; set; }

    public bool Linked => ProjectId != null;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Installed { get => _installed; set => Set(ref _installed, value); }
    public string Latest { get => _latest; set => Set(ref _latest, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    // Every folder it covers, for the tooltip.
    public string Folders { get => _folders; set => Set(ref _folders, value); }
    public bool IsError { get => _isError; set => Set(ref _isError, value); }
    // Its installed version's own CurseForge page is known, so the version opens it.
    public bool HasPage { get => _hasPage; set => Set(ref _hasPage, value); }
    // Unlinked, and a CurseForge search found some it might be, so the status opens the choice.
    public bool HasMatches { get => _hasMatches; set => Set(ref _hasMatches, value); }

    // When it last changed on disk, shown short with the full date in the tooltip.
    public DateTime? UpdatedAt
    {
        get => _updatedAt;
        set
        {
            // Raised even when unchanged: "Today" goes stale after midnight, and each scan sets it again.
            Set(ref _updatedAt, value);
            Raise(nameof(UpdatedText), nameof(UpdatedTip));
        }
    }
    public string UpdatedText => _updatedAt is not { } at ? ""
        : at.Date == DateTime.Today ? "Today " + at.ToString("t")
        : at.Date == DateTime.Today.AddDays(-1) ? "Yesterday"
        : at.Year == DateTime.Today.Year ? at.ToString("MMM d") : at.ToString("d");
    public string? UpdatedTip => _updatedAt?.ToString("f");
    // A folder that comes with the addon above it, shown indented.
    public bool IsPart { get => _isPart; set => Set(ref _isPart, value); }

    // For an addon with folders under it: how many, and whether they're showing.
    public int PartCount
    {
        get => _partCount;
        set
        {
            if (!Set(ref _partCount, value)) return;
            Raise(nameof(HasParts), nameof(PartsText), nameof(PartsTip));
        }
    }
    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value)) return;
            Raise(nameof(Chevron), nameof(PartsTip));
        }
    }
    public bool HasParts => _partCount > 0;
    public string PartsText => "+" + _partCount;
    public string Chevron => _expanded ? "▾" : "▸";
    public string PartsTip => _expanded ? "Hide the folders that come with it"
        : $"Show the {_partCount} {(_partCount == 1 ? "folder" : "folders")} that come with it";

    public bool Updates
    {
        get => _updates;
        set
        {
            if (!Set(ref _updates, value)) return;
            UpdatesChanged?.Invoke(this, value);
        }
    }

    // For the service, so loading a saved pause doesn't count as a click.
    internal void LoadUpdates(bool on) => Set(ref _updates, on, nameof(Updates));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
