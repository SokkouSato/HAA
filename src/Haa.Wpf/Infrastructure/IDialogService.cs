using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Haa.Core.Formation;
using Haa.Core.Update;
using Microsoft.Win32;

namespace Haa.Wpf.Infrastructure;

public sealed record CardPickResult<T>(bool Confirmed, bool Cleared, T? Selected);

public interface IDialogService
{
    string? PickFile(string title, string filter, string? initialDirectory = null);
    string? SaveFile(string title, string filter, string defaultFileName);
    bool Confirm(string title, string message);
    void Alert(string title, string message, bool isError = false);
    string? PromptText(string title, string label, string initialValue);
    void CopyToClipboard(string text);
    void ShowImagePreview(ImageSource image, string title);
    void OpenFolder(string path);

    CardPickResult<CharacterCardEntry> PickCharacterCard(FormationCatalog catalog, string title, bool allowClear = true)
        => new(false, false, null);

    CardPickResult<ArCardEntry> PickArCard(FormationCatalog catalog, string title, bool allowClear = true)
        => new(false, false, null);

    void ShowTeamShareDialog(TeamPresetDocument preset, string defaultFileName) { }

    TeamPresetDocument? ShowTeamImportDialog() => null;

    /// <summary>
    /// Shows a toast notification.
    /// durationSeconds: 0 = persistent until manually dismissed; null = default (3.0s normal / 4.5s error).
    /// </summary>
    void ShowToast(string title, string message, bool isError = false, bool systemNotify = true, double? durationSeconds = null) { }

    /// <summary>Returns true if user checked "下次更新前不再显示".</summary>
    bool ShowAnnouncement(AnnouncementDocument document, bool requireScrollToBottom = true, bool initialChecked = false) => false;
}

public sealed class WpfDialogService : IDialogService
{
    public string? PickFile(string title, string filter, string? initialDirectory = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            dlg.InitialDirectory = initialDirectory;
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? SaveFile(string title, string filter, string defaultFileName)
    {
        var dlg = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            FileName = defaultFileName,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public bool Confirm(string title, string message)
        => MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void Alert(string title, string message, bool isError = false)
        => MessageBox.Show(message, title, MessageBoxButton.OK, isError ? MessageBoxImage.Warning : MessageBoxImage.Information);

    public string? PromptText(string title, string label, string initialValue)
    {
        var win = new Views.RenameDialog(title, label, initialValue)
        {
            Owner = Application.Current?.MainWindow
        };
        return win.ShowDialog() == true ? win.ResultText : null;
    }

    public void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text ?? "");
        }
        catch
        {
            // Clipboard may be locked transiently by another process.
        }
    }

    public void ShowImagePreview(ImageSource image, string title)
    {
        var win = new Views.Controls.ImagePreviewDialog(image, title)
        {
            Owner = Application.Current?.MainWindow
        };
        win.ShowDialog();
    }

    public void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    public CardPickResult<CharacterCardEntry> PickCharacterCard(FormationCatalog catalog, string title, bool allowClear = true)
        => Views.Controls.CardPickerDialog.ShowCharacterPicker(catalog, title, allowClear, Application.Current?.MainWindow);

    public CardPickResult<ArCardEntry> PickArCard(FormationCatalog catalog, string title, bool allowClear = true)
        => Views.Controls.CardPickerDialog.ShowArPicker(catalog, title, allowClear, Application.Current?.MainWindow);

    public void ShowTeamShareDialog(TeamPresetDocument preset, string defaultFileName)
        => Views.Controls.TeamShareImportDialog.ShowShare(preset, defaultFileName, Application.Current?.MainWindow);

    public TeamPresetDocument? ShowTeamImportDialog()
        => Views.Controls.TeamShareImportDialog.ShowImport(Application.Current?.MainWindow);

    public void ShowToast(string title, string message, bool isError = false, bool systemNotify = true, double? durationSeconds = null)
    {
        if (Application.Current?.MainWindow is MainWindow mw)
            mw.ShowInAppToast(title, message, isError, durationSeconds);
        if (systemNotify)
            WindowsToastHelper.ShowSystemToast(title, message, isError);
    }

    public bool ShowAnnouncement(AnnouncementDocument document, bool requireScrollToBottom = true, bool initialChecked = false)
    {
        var win = new Views.AnnouncementWindow(document, requireScrollToBottom, initialChecked)
        {
            Owner = Application.Current?.MainWindow
        };
        win.ShowDialog();
        return win.DoNotShowAgain;
    }
}
