using System.Collections.ObjectModel;
using System.Windows.Input;

namespace SiteWindows.App.ViewModels;

public sealed record MiniPanelEntry(string ItemId, string KindText, string Summary, string TimeText, bool IsUrgent);

public sealed class MiniPanelItemViewModel
{
    public MiniPanelItemViewModel(MiniPanelEntry entry, Func<string, Task> open)
    {
        Entry = entry;
        OpenCommand = new RelayCommand(async _ => await open(entry.ItemId));
    }

    public MiniPanelEntry Entry { get; }
    public string KindText => Entry.KindText;
    public string Summary => Entry.Summary;
    public string TimeText => Entry.TimeText;
    public bool IsUrgent => Entry.IsUrgent;
    public ICommand OpenCommand { get; }
}

public sealed class MiniPanelViewModel
{
    public MiniPanelViewModel(
        IReadOnlyList<MiniPanelEntry> entries,
        Func<string, Task> openItem,
        Action openMain)
    {
        Items = new ObservableCollection<MiniPanelItemViewModel>(
            entries.Select(entry => new MiniPanelItemViewModel(entry, openItem)));
        OpenMainCommand = new RelayCommand(_ => openMain());
    }

    public ObservableCollection<MiniPanelItemViewModel> Items { get; }
    public bool IsEmpty => Items.Count == 0;
    public ICommand OpenMainCommand { get; }
}
