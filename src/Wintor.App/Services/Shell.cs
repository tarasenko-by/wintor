using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>Small helpers that talk to Windows: Explorer, the clipboard, dialogs.</summary>
public static class Shell
{
    /// <summary>Opens a folder in File Explorer; a missing folder opens its nearest existing parent.</summary>
    public static void OpenFolder(string path)
    {
        string? folder = path;
        while (folder is not null && !Directory.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder);
        }

        if (folder is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Explorer not available (restricted environments): nothing else to do.
        }
    }

    // The pickers host Explorer's dialog and its shell extensions (cloud drives, archivers); one of them crashing or
    // hanging fails the call with an RPC error. That reads as "nothing picked", logged, not as the end of Wintor.
    public static async Task<string?> PickFolderAsync()
    {
        Log.Action("folder picker");
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads,
            };
            return (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("picker", "The folder picker stopped answering", ex);
            return null;
        }
    }

    public static async Task<IReadOnlyList<string>> PickTorrentFilesAsync()
    {
        Log.Action("file picker");
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add(".torrent");
            return (await picker.PickMultipleFilesAsync())?.Select(f => f.Path).ToList() ?? [];
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("picker", "The file picker stopped answering", ex);
            return [];
        }
    }

    /// <summary>Any one file, to make a torrent of.</summary>
    public static async Task<string?> PickFileAsync()
    {
        Log.Action("file picker");
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
            picker.FileTypeFilter.Add("*");
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("picker", "The file picker stopped answering", ex);
            return null;
        }
    }

    /// <summary>Where to save a .torrent; Windows asks before a file is replaced.</summary>
    public static async Task<string?> PickTorrentToSaveAsync(string suggestedPath)
    {
        Log.Action("save picker");
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedPath),
                DefaultFileExtension = ".torrent",
            };
            picker.FileTypeChoices.Add("Torrent", [".torrent"]);
            return (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("picker", "The save picker stopped answering", ex);
            return null;
        }
    }

    /// <summary>Puts text on the clipboard; false while another app holds it open or its owner stopped answering.</summary>
    public static bool CopyText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (RemoteFailure.IsClipboardUnavailable(ex))
        {
            Log.Write("clipboard", "Could not copy to the clipboard", ex);
            return false;
        }
    }
}
