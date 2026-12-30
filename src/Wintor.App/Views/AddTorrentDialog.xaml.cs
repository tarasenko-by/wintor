using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wintor.App.Services;
using Wintor.Core;

namespace Wintor.App.Views;

public sealed partial class AddDialogFile(int index, string path, long size) : ObservableObject
{
    public int Index { get; } = index;

    public string Path { get; } = path;

    public long Size { get; } = size;

    public string SizeText => Formatting.Bytes(Size);

    /// <summary>The priority box's name for screen readers.</summary>
    public string PriorityName => Strings.Format("AddDialog_PriorityOf", Path);

    /// <summary>Ticked: it will be downloaded, so its priority means something.</summary>
    [ObservableProperty]
    public partial bool IsChosen { get; set; }

    /// <summary>ComboBox index: 0 low, 1 normal, 2 high.</summary>
    [ObservableProperty]
    public partial int PriorityIndex { get; set; } = 1;

    public FilePriority Priority => !IsChosen ? FilePriority.Skip : (FilePriority)(PriorityIndex + 1);
}

/// <summary>
/// Confirms a torrent before it is added: the magnet link (or the .torrent's name and size), the folder to save
/// to and, for .torrent files, which files to download and their priorities.
/// </summary>
public sealed partial class AddTorrentDialog : ContentDialog
{
    private readonly List<AddDialogFile> _files = [];
    private bool _syncingSelection;

    private AddTorrentDialog(string folder)
    {
        InitializeComponent();
        Folder = folder;
        FolderText.Text = folder;
        ToolTipService.SetToolTip(FolderText, folder);
    }

    public string Folder { get; private set; }

    public string MagnetLink => MagnetBox.Text.Trim();

    /// <summary>The files that are not simply downloaded, by index: unticked ones and those with another priority.</summary>
    public IReadOnlyDictionary<int, FilePriority> Priorities =>
        _files.Where(f => f.Priority != FilePriority.Normal).ToDictionary(f => f.Index, f => f.Priority);

    public static AddTorrentDialog ForMagnet(string folder, string? magnetLink)
    {
        var dialog = new AddTorrentDialog(folder) { Title = Strings.Get("AddDialog_MagnetTitle") };
        dialog.MagnetBox.Visibility = Visibility.Visible;
        dialog.MagnetBox.Text = magnetLink ?? "";
        dialog.IsPrimaryButtonEnabled = TorrentInput.IsMagnetLink(magnetLink);
        dialog.Loaded += (_, _) => dialog.MagnetBox.Focus(FocusState.Programmatic);
        return dialog;
    }

    public static AddTorrentDialog ForTorrentFile(string folder, TorrentMetadata metadata)
    {
        var dialog = new AddTorrentDialog(folder) { Title = Strings.Get("AddDialog_FileTitle") };
        dialog.TorrentHeader.Visibility = Visibility.Visible;
        dialog.TorrentName.Text = metadata.Name;
        ToolTipService.SetToolTip(dialog.TorrentName, metadata.Name);
        dialog.TorrentSize.Text = Strings.Format(
            metadata.Files.Count == 1 ? "AddDialog_OneFile" : "AddDialog_Files",
            metadata.Files.Count,
            Formatting.Bytes(metadata.TotalSize));

        // A single file needs no choice.
        if (metadata.Files.Count > 1)
        {
            dialog._files.AddRange(metadata.Files
                .OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new AddDialogFile(f.Index, f.Path, f.Size)));
            dialog.FilesList.ItemsSource = dialog._files;
            dialog.FilesPanel.Visibility = Visibility.Visible;
            dialog.Loaded += (_, _) =>
            {
                dialog.FilesList.SelectAll();
                dialog.UpdateSelection();
            };
        }

        return dialog;
    }

    private void MagnetBox_TextChanged(object sender, TextChangedEventArgs e) =>
        IsPrimaryButtonEnabled = TorrentInput.IsMagnetLink(MagnetBox.Text);

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await Shell.PickFolderAsync() is { } picked)
        {
            Folder = picked;
            FolderText.Text = picked;
            ToolTipService.SetToolTip(FolderText, picked);
            UpdateSpaceWarning();
        }
    }

    /// <summary>Warns before adding, not halfway through the download, when the files will not fit on the drive.</summary>
    private void UpdateSpaceWarning()
    {
        long needed = FilesList.SelectedItems.OfType<AddDialogFile>().Sum(f => f.Size);
        long? free = null;
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(Folder)) is { Length: > 0 } root)
            {
                free = new DriveInfo(root).AvailableFreeSpace;
            }
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Unknown drive (e.g. a disconnected network share): nothing to warn about yet.
        }

        if (free is { } available && needed > available)
        {
            SpaceWarning.Text = Strings.Format("AddDialog_NotEnoughSpace", Formatting.Bytes(available), Formatting.Bytes(needed));
            SpaceWarning.Visibility = Visibility.Visible;
        }
        else
        {
            SpaceWarning.Visibility = Visibility.Collapsed;
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        _syncingSelection = true;
        if (SelectAllBox.IsChecked == true)
        {
            FilesList.SelectAll();
        }
        else
        {
            FilesList.DeselectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(0, (uint)_files.Count));
        }

        _syncingSelection = false;
        UpdateSelection();
    }

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingSelection)
        {
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        HashSet<AddDialogFile> chosen = FilesList.SelectedItems.OfType<AddDialogFile>().ToHashSet();
        foreach (AddDialogFile file in _files)
        {
            file.IsChosen = chosen.Contains(file);
        }

        int selected = chosen.Count;
        long size = chosen.Sum(f => f.Size);
        SelectionSummary.Text = Strings.Format("AddDialog_Selection", selected, _files.Count, Formatting.Bytes(size));
        SelectAllBox.IsChecked = selected == _files.Count ? true : selected == 0 ? false : null;
        IsPrimaryButtonEnabled = selected > 0;
        UpdateSpaceWarning();
    }
}
