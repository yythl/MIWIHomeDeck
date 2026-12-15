using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MIWIHomeDeck.ViewModels;

namespace MIWIHomeDeck.Views;

public partial class AiView : UserControl
{
    public AiView()
    {
        InitializeComponent();
        // TextBox 会在自己的 KeyDown 里吃掉 Enter，这里连已处理事件一起监听
        AiInputBox.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Bubble,
            handledEventsToo: true);

        // 聊天区自动跟随新消息；用户向上翻看时暂停跟随
        DataContextChanged += (_, _) => AttachChatAutoScroll();
        AttachedToVisualTree += (_, _) => AttachChatAutoScroll();
    }

    private ScrollViewer? _chatScrollHooked;
    private INotifyCollectionChanged? _chatMessagesHooked;
    private bool _stickToChatBottom = true;

    private void AttachChatAutoScroll()
    {
        if (!ReferenceEquals(_chatScrollHooked, ChatScroll))
        {
            if (_chatScrollHooked != null) _chatScrollHooked.ScrollChanged -= OnChatScrollChanged;
            _chatScrollHooked = ChatScroll;
            _chatScrollHooked.ScrollChanged += OnChatScrollChanged;

            Dispatcher.UIThread.Post(() =>
            {
                _stickToChatBottom = true;
                ChatScroll.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        }

        if (DataContext is MainViewModel vm && !ReferenceEquals(_chatMessagesHooked, vm.Ai.Messages))
        {
            if (_chatMessagesHooked != null) _chatMessagesHooked.CollectionChanged -= OnChatMessagesChanged;
            _chatMessagesHooked = vm.Ai.Messages;
            _chatMessagesHooked.CollectionChanged += OnChatMessagesChanged;
        }
    }

    private void OnChatMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 新消息或切换会话时回到底部
        _stickToChatBottom = true;
        Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;

        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0)
        {
            // 内容变高（流式输出中）且用户仍在底部时继续跟随
            if (_stickToChatBottom) sv.ScrollToEnd();
            return;
        }

        if (e.OffsetDelta.Y != 0)
            _stickToChatBottom = sv.Offset.Y + sv.Viewport.Height >= sv.Extent.Height - 24;
    }

    /// <summary>@ 弹层打开时优先处理 ↑/↓/Enter/Esc；否则 Enter 发送、Shift+Enter 换行。</summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var ai = vm.Ai;

        if (ai.IsMentionOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    ai.MoveMention(1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    ai.MoveMention(-1);
                    e.Handled = true;
                    return;
                case Key.Enter:
                    ai.PickActiveMention();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    ai.CloseMention();
                    e.Handled = true;
                    return;
            }
        }

        // Avalonia 的 Key.Enter 与 Key.Return 是同一个值，这里统一按回车处理
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;

        if (string.IsNullOrWhiteSpace(ai.InputText))
        {
            // TextBox 可能已先插入换行，空输入时清掉，避免光标停在新行
            ai.InputText = "";
        }
        else
        {
            vm.Ai.SendCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void OnMentionRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Control { Tag: AiMentionItem item }) return;

        vm.Ai.PickMentionCommand.Execute(item);
        AiInputBox.Focus();
        AiInputBox.CaretIndex = AiInputBox.Text?.Length ?? 0;
        e.Handled = true;
    }

    /// <summary>从「⋯」菜单进入重命名，并把焦点交给当前行刚显示出来的输入框。</summary>
    private void OnRenameConversationClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Control control || control.DataContext is not AiConversationVm conversation) return;

        vm.Ai.BeginRenameCommand.Execute(conversation);
        Dispatcher.UIThread.Post(() =>
        {
            var box = ConversationList.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => ReferenceEquals(t.DataContext, conversation) && t.IsVisible);
            if (box == null) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>「⋯」菜单里的删除，删除整段会话。</summary>
    private void OnDeleteConversationMenuClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not Control control || control.DataContext is not AiConversationVm conversation) return;

        vm.Ai.DeleteConversationCommand.Execute(conversation);
    }

    private void OnConversationTitleKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not TextBox box || box.DataContext is not AiConversationVm conversation) return;

        if (e.Key == Key.Enter)
        {
            vm.Ai.CommitRenameCommand.Execute(conversation);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.Ai.CancelRenameCommand.Execute(conversation);
            e.Handled = true;
        }
    }

    private void OnConversationTitleLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not TextBox box || box.DataContext is not AiConversationVm conversation) return;
        if (conversation.IsEditing) vm.Ai.CommitRenameCommand.Execute(conversation);
    }

    /// <summary>把当前对话导出为 Markdown；文件名沿用会话标题，去掉路径非法字符。</summary>
    private async void OnExportConversation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var title = vm.Ai.ActiveConversation?.Title ?? "";
        var name = new string(title.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "ai-conversation";

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出 AI 对话",
            SuggestedFileName = $"{name}-{DateTime.Now:yyyyMMdd-HHmm}.md",
            DefaultExtension = "md",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        vm.Ai.ExportConversation(path);
    }
}
