using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MIWIHomeDeck.Services;
using MIWIHomeDeck.ViewModels;

namespace MIWIHomeDeck.Views;

public partial class AiSettingsPanel : UserControl
{
    public AiSettingsPanel()
    {
        InitializeComponent();
    }

    /// <summary>厂商官网链接：用系统默认浏览器打开。</summary>
    private void OnOpenSiteClick(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TextBlock { Tag: string url }) return;
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            if (DataContext is AiAssistantVm vm) vm.SettingsStatus = "打开链接失败：" + ex.Message;
        }
    }

    private async void OnChangeKbBRoot(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AiAssistantVm vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var picked = await new FolderPickerWindow(vm.KbBRoot).ShowDialog<string?>(owner);
        if (string.IsNullOrWhiteSpace(picked)) return;
        vm.SetKbBFolder(picked);
    }

    private async void OnImportKbB(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AiAssistantVm vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择知识库 B 压缩包",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("ZIP 压缩包") { Patterns = ["*.zip"] }],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(path)) return;
        await vm.ImportKbBArchiveAsync(path);
    }

    private async void OnExportKbB(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AiAssistantVm vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出知识库 B",
            SuggestedFileName = $"kb-b-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            DefaultExtension = "zip",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("ZIP 压缩包") { Patterns = ["*.zip"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await vm.ExportKbBArchiveAsync(path);
    }

    private async void OnExportAudit(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AiAssistantVm vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        if (vm.AuditItems.Count == 0)
        {
            vm.AuditStatus = "当前筛选没有可导出的记录";
            return;
        }

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出 AI 执行记录",
            SuggestedFileName = $"ai-audit-{DateTime.Now:yyyyMMdd-HHmm}.txt",
            DefaultExtension = "txt",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("文本文件") { Patterns = ["*.txt"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        vm.ExportAudit(path);
    }
}
