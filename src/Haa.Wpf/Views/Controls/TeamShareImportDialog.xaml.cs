using System.Windows;
using System.Windows.Controls;
using Haa.Core.Formation;
using Microsoft.Win32;

namespace Haa.Wpf.Views.Controls;

public partial class TeamShareImportDialog : Window
{
    private readonly bool _isShareMode;
    private readonly TeamPresetDocument? _sharePreset;
    private readonly string _defaultFileName;

    public TeamPresetDocument? ImportedPreset { get; private set; }

    private TeamShareImportDialog(bool isShareMode, TeamPresetDocument? sharePreset, string defaultFileName)
    {
        InitializeComponent();
        _isShareMode = isShareMode;
        _sharePreset = sharePreset;
        _defaultFileName = defaultFileName;

        if (isShareMode && sharePreset is not null)
        {
            Title = "分享配队";
            HeaderText.Text = $"分享「{sharePreset.Name}」";
            PayloadBox.IsReadOnly = true;
            PayloadBox.Text = TeamShareCodec.Encode(sharePreset);
            SecondaryFileButton.Content = "导出 JSON";
            PrimaryActionButton.Content = "复制分享码";
            StatusText.Text = $"长度 {PayloadBox.Text.Length} 字符";
        }
        else
        {
            Title = "导入配队";
            HeaderText.Text = "粘贴分享码或 JSON";
            PayloadBox.IsReadOnly = false;
            SecondaryFileButton.Content = "导入 JSON 文件";
            PrimaryActionButton.Content = "导入";
            PrimaryActionButton.IsEnabled = false;
            StatusText.Text = "";
            PreviewBanner.Visibility = Visibility.Collapsed;

            try
            {
                if (Clipboard.ContainsText())
                {
                    var clip = Clipboard.GetText().Trim();
                    if (clip.StartsWith(TeamShareCodec.Prefix, StringComparison.OrdinalIgnoreCase) || clip.StartsWith("{", StringComparison.Ordinal))
                        PayloadBox.Text = clip;
                }
            }
            catch { }
        }
    }

    public static void ShowShare(TeamPresetDocument preset, string defaultFileName, Window? owner)
    {
        var win = new TeamShareImportDialog(true, preset, defaultFileName) { Owner = owner };
        win.ShowDialog();
    }

    public static TeamPresetDocument? ShowImport(Window? owner)
    {
        var win = new TeamShareImportDialog(false, null, "") { Owner = owner };
        return win.ShowDialog() == true ? win.ImportedPreset : null;
    }

    private void OnPayloadChanged(object sender, TextChangedEventArgs e)
    {
        if (_isShareMode) return;
        var raw = PayloadBox.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            ImportedPreset = null;
            PrimaryActionButton.IsEnabled = false;
            StatusText.Text = "";
            PreviewBanner.Visibility = Visibility.Collapsed;
            return;
        }

        PreviewBanner.Visibility = Visibility.Visible;
        try
        {
            var doc = TeamShareCodec.Decode(raw);
            ImportedPreset = doc;
            PrimaryActionButton.IsEnabled = true;
            var charCount = doc.Slots.Count(s => s.HasCharacter);
            var supPos = doc.Slots.FirstOrDefault(s => s.IsSupport)?.Position ?? 4;
            StatusText.Text = $"「{doc.Name}」 / 角色 {charCount} / 助战 #{supPos} / 条件 {doc.SupportRule.Filters.Count}";
        }
        catch (Exception ex)
        {
            ImportedPreset = null;
            PrimaryActionButton.IsEnabled = false;
            StatusText.Text = $"解析失败：{ex.Message}";
        }
    }

    private void OnSecondaryFileClick(object sender, RoutedEventArgs e)
    {
        if (_isShareMode && _sharePreset is not null)
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出配队 JSON 文件",
                Filter = "JSON 配置文件 (*.json)|*.json",
                FileName = TeamPresetDocument.SanitizePresetFileName(_defaultFileName),
            };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllText(dlg.FileName, _sharePreset.ToJson(indented: true));
                StatusText.Text = $"已导出至：{dlg.FileName}";
            }
        }
        else
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要导入的配队 JSON 文件",
                Filter = "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var text = File.ReadAllText(dlg.FileName);
                    var doc = TeamPresetDocument.FromJson(text, Path.GetFileNameWithoutExtension(dlg.FileName));
                    PayloadBox.Text = doc.ToJson(indented: true);
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"读取文件失败：{ex.Message}";
                }
            }
        }
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_isShareMode)
        {
            try
            {
                Clipboard.SetText(PayloadBox.Text);
                StatusText.Text = "已复制分享码到剪贴板！";
            }
            catch
            {
                StatusText.Text = "剪贴板暂时被占用，请手动全选上方内容复制。";
            }
        }
        else if (ImportedPreset is not null)
        {
            DialogResult = true;
        }
    }
}
