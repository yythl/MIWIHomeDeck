// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Models.Ai;
using MIWIHomeDeck.Services;
using MIWIHomeDeck.Services.Ai;
using MIWIHomeDeck.Services.Ai.Tools;

namespace MIWIHomeDeck.ViewModels;

/// <summary>协议下拉项：ComboBox 里显示中文，回写时取 Value。</summary>
public sealed record AiProtocolOption(string Label, AiProtocol Value);

/// <summary>联网方式下拉项。</summary>
public sealed record AiWebModeOption(string Label, AiWebMode Value);

/// <summary>执行记录的结果分类，用于筛选。</summary>
public enum AiAuditResultKind
{
    Success,
    Failure,
    Cancelled,
}

/// <summary>执行记录的模式筛选项；Value 为空表示全部。</summary>
public sealed record AiAuditModeFilter(string Label, string Value);

/// <summary>执行记录的结果筛选项；Kind 为 null 表示全部。</summary>
public sealed record AiAuditResultFilter(string Label, AiAuditResultKind? Kind);

/// <summary>设置页「AI 执行记录」的一行：只做展示，不提供任何操作。</summary>
public sealed class AiAuditItemVm
{
    public AiAuditItemVm(AiAuditEntry entry)
    {
        TimeText = entry.At.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        ModeKey = entry.Mode ?? "";
        ModeText = ModeKey switch
        {
            "Control" => "设备控制",
            "Design" => "设计草稿",
            _ => string.IsNullOrWhiteSpace(ModeKey) ? "操作" : ModeKey,
        };

        var result = entry.Result ?? "";
        var kind = AiAuditResultKind.Success;
        if (result.StartsWith("not-found:", StringComparison.Ordinal))
        {
            ResultText = "未找到设备";
            Detail = result["not-found:".Length..];
            kind = AiAuditResultKind.Failure;
        }
        else if (result.StartsWith("denied:", StringComparison.Ordinal))
        {
            ResultText = "用户取消";
            Detail = result["denied:".Length..];
            kind = AiAuditResultKind.Cancelled;
        }
        else if (result == "failed")
        {
            ResultText = "失败";
            Detail = entry.ErrorCode ?? "";
            kind = AiAuditResultKind.Failure;
        }
        else if (result == "validation-failed")
        {
            ResultText = "校验未通过";
            Detail = entry.ValidationCodes ?? "";
            kind = AiAuditResultKind.Failure;
        }
        else if (result == "draft-opened")
        {
            ResultText = "已打开编辑器";
            Detail = "";
        }
        else
        {
            ResultText = string.IsNullOrWhiteSpace(result) ? "完成" : result;
            Detail = entry.ErrorCode ?? "";
        }

        Kind = kind;
        HasDetail = !string.IsNullOrWhiteSpace(Detail);
    }

    public string TimeText { get; }
    public string ModeKey { get; }
    public string ModeText { get; }
    public string ResultText { get; }
    public string Detail { get; }
    public bool HasDetail { get; }
    public AiAuditResultKind Kind { get; }
}

/// <summary>对话气泡：文本可变，流式回复时逐段刷新；卡片直接挂在消息上，作为对话的一部分保留。</summary>
public sealed partial class ChatMessageVm : ObservableObject
{
    public bool IsUser { get; init; }
    public bool IsAssistant => !IsUser;
    [ObservableProperty] private string _text = "";

    public bool ShowBubble => !string.IsNullOrWhiteSpace(Text);
    public bool ShowUserBubble => IsUser && ShowBubble;
    public bool ShowAssistantBubble => !IsUser && ShowBubble;
    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowBubble));
        OnPropertyChanged(nameof(ShowUserBubble));
        OnPropertyChanged(nameof(ShowAssistantBubble));
    }

    [ObservableProperty] private AiPendingWrite? _writeCard;
    [ObservableProperty] private AiPendingChoice? _choiceCard;
    [ObservableProperty] private AiPendingDraft? _draftCard;

    public bool HasWriteCard => WriteCard != null;
    public bool HasChoiceCard => ChoiceCard != null;
    public bool HasDraftCard => DraftCard != null;

    partial void OnWriteCardChanged(AiPendingWrite? value) => OnPropertyChanged(nameof(HasWriteCard));
    partial void OnChoiceCardChanged(AiPendingChoice? value) => OnPropertyChanged(nameof(HasChoiceCard));
    partial void OnDraftCardChanged(AiPendingDraft? value) => OnPropertyChanged(nameof(HasDraftCard));
}

/// <summary>等待用户确认的写操作；高风险设备需要连点两次确认。</summary>
public sealed partial class AiPendingWrite : ObservableObject
{
    public required string Summary { get; init; }
    public bool IsHighRisk { get; init; }
    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>高风险设备第一次点击只解除按钮，第二次才真正执行。</summary>
    [ObservableProperty] private bool _armed;

    [ObservableProperty] private bool _isResolved;
    [ObservableProperty] private string _status = "";
    public bool CanAct => !IsResolved;
    partial void OnIsResolvedChanged(bool value) => OnPropertyChanged(nameof(CanAct));
}

/// <summary>多候选时的一台疑似设备：勾选后随卡片一起下发。</summary>
public sealed partial class AiPendingChoiceItem : ObservableObject
{
    public required AiDeviceRef Device { get; init; }
    public string DisplayText => $"{Device.Name}（{Device.RoomText}）";
    [ObservableProperty] private bool _isSelected;
}

/// <summary>等待用户从多台疑似设备中选择；确认时取所有勾选项，取消返回 false。</summary>
public sealed partial class AiPendingChoice : ObservableObject
{
    public required string Summary { get; init; }
    public required IReadOnlyList<AiPendingChoiceItem> Items { get; init; }
    public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [ObservableProperty] private bool _isResolved;
    [ObservableProperty] private string _status = "";
    public bool CanAct => !IsResolved;
    partial void OnIsResolvedChanged(bool value) => OnPropertyChanged(nameof(CanAct));
}

/// <summary>
/// 设计模式的草稿预览：触发 / 条件 / 动作由本地生成，校验错误也由本地给出。
/// 用户点「打开编辑器」后才会映射成云端停用草稿并打开现有场景编辑器。
/// </summary>
public sealed partial class AiPendingDraft : ObservableObject
{
    /// <summary>历史记录可能来自旧版本而没有 IR，此时不能重开编辑器。</summary>
    public AutomationIr? Ir { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<string> Lines { get; init; }
    public required IReadOnlyList<string> Errors { get; init; }

    public bool HasErrors => Errors.Count > 0;

    /// <summary>IR 有效即可再次打开，已处理过的历史草稿也允许重开。</summary>
    public bool CanOpen => Ir != null && !HasErrors;
    public bool CanCancel => !IsResolved;

    [ObservableProperty] private bool _isOpening;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isResolved;

    partial void OnIsResolvedChanged(bool value) => OnPropertyChanged(nameof(CanCancel));
}

/// <summary>左侧会话栏的一行：标题、最后更新时间与当前选中状态。</summary>
public sealed partial class AiConversationVm : ObservableObject
{
    public required AiConversationRecord Record { get; init; }
    public string Id => Record.Id;
    public string Title => Record.Title;
    public string TimeText => Record.UpdatedAt.ToString("MM-dd HH:mm");

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editTitle = "";

    public void SetTitle(string title)
    {
        Record.Title = title;
        OnPropertyChanged(nameof(Title));
    }

    public void Touch()
    {
        Record.UpdatedAt = DateTime.Now;
        OnPropertyChanged(nameof(TimeText));
    }
}

/// <summary>
/// AI 助手的独立视图模型：页面、AI 页内设置弹窗、设置弹窗里的 AI 分页共用同一个实例。
/// 本轮只保存配置与展示「未接入模型」提示，不发起任何网络请求。
/// </summary>
public partial class AiAssistantVm : ObservableObject
{
    public ObservableCollection<AiProviderConfig> Providers { get; } = new();

    /// <summary>当前厂商可选的模型：保存 Key 后从 {baseUrl}/models 拉取。</summary>
    public ObservableCollection<string> ProviderModels { get; } = new();

    public ObservableCollection<ChatMessageVm> Messages { get; } = new();

    /// <summary>左侧历史会话，按最后更新时间倒序。</summary>
    public ObservableCollection<AiConversationVm> Conversations { get; } = new();

    [ObservableProperty] private AiConversationVm? _activeConversation;

    /// <summary>导出结果提示，几秒后自动消失。</summary>
    [ObservableProperty] private string _exportStatus = "";
    public bool HasExportStatus => !string.IsNullOrEmpty(ExportStatus);
    partial void OnExportStatusChanged(string value) => OnPropertyChanged(nameof(HasExportStatus));
    private DispatcherTimer? _exportToastTimer;

    /// <summary>加载历史时暂停自动保存，避免把空状态写回文件。</summary>
    private bool _loadingConversation;

    /// <summary>当前正在生成/确认的助手消息；卡片直接挂到它上面，成为对话的一部分。</summary>
    private ChatMessageVm? _currentCardHost;

    public IReadOnlyList<AiProtocolOption> ProtocolOptions { get; } =
    [
        new("OpenAI 兼容", AiProtocol.OpenAiCompatible),
        new("Anthropic", AiProtocol.Anthropic),
    ];

    public IReadOnlyList<AiWebModeOption> WebModeOptions { get; } =
    [
        new("原生联网", AiWebMode.Native),
        new("应用工具", AiWebMode.AppTool),
        new("不联网", AiWebMode.None),
    ];

    [ObservableProperty] private AiProviderConfig? _selectedProvider;
    [ObservableProperty] private AiProtocolOption? _selectedProtocol;
    [ObservableProperty] private AiWebModeOption? _selectedWebMode;
    [ObservableProperty] private string _temperatureText = "0.3";
    [ObservableProperty] private string _maxOutputTokensText = "1024";
    [ObservableProperty] private string _contextLengthText = "8192";
    [ObservableProperty] private string _apiKeyDraft = "";
    [ObservableProperty] private string _apiKeyMask = "";
    [ObservableProperty] private string _mineruTokenDraft = "";
    [ObservableProperty] private string _mineruTokenMask = "";
    [ObservableProperty] private string _settingsStatus = "";
    [ObservableProperty] private bool _isSettingsOpen;

    /// <summary>设置页的只读执行记录，打开设置时自动刷新。</summary>
    public ObservableCollection<AiAuditItemVm> AuditItems { get; } = new();
    [ObservableProperty] private string _auditStatus = "";

    public IReadOnlyList<AiAuditModeFilter> AuditModeFilters { get; } =
    [
        new("全部模式", ""),
        new("设备控制", "Control"),
        new("设计草稿", "Design"),
    ];

    public IReadOnlyList<AiAuditResultFilter> AuditResultFilters { get; } =
    [
        new("全部结果", null),
        new("成功", AiAuditResultKind.Success),
        new("失败", AiAuditResultKind.Failure),
        new("已取消", AiAuditResultKind.Cancelled),
    ];

    [ObservableProperty] private AiAuditModeFilter? _auditModeFilter;
    [ObservableProperty] private AiAuditResultFilter? _auditResultFilter;

    /// <summary>清空审计需要连点两次：第一次只切换按钮文案。</summary>
    [ObservableProperty] private bool _isAuditClearArmed;
    public string AuditClearText => IsAuditClearArmed ? "确认清空？" : "清空";
    partial void OnIsAuditClearArmedChanged(bool value) => OnPropertyChanged(nameof(AuditClearText));

    private readonly List<AiAuditItemVm> _auditItems = new();
    [ObservableProperty] private bool _isFetchingModels;
    [ObservableProperty] private bool _isSending;

    /// <summary>本轮发送的取消源；停止按钮只取消当前这一轮。</summary>
    private CancellationTokenSource? _sendCts;

    /// <summary>发送/等待确认期间不允许切换会话，避免旧会话的流程挂起。</summary>
    public bool CanSwitchConversation => !IsSending;

    /// <summary>最后一条是普通助手回复时，允许用同一条用户消息重新生成；带卡片的回复不在这里重试。</summary>
    public bool CanRegenerate => !IsSending &&
                                 Messages.Count > 0 &&
                                 Messages[^1].IsAssistant &&
                                 Messages[^1].WriteCard == null &&
                                 Messages[^1].ChoiceCard == null &&
                                 Messages[^1].DraftCard == null &&
                                 Messages.Any(m => m.IsUser);

    partial void OnIsSendingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSwitchConversation));
        OnPropertyChanged(nameof(CanRegenerate));
        OnPropertyChanged(nameof(CanDeleteMessage));
    }

    /// <summary>发送中或等待卡片确认时不允许撤销单条对话，避免把挂起的任务删掉。</summary>
    public bool CanDeleteMessage => !IsSending && PendingWrite == null && PendingChoice == null && PendingDraft == null;

    /// <summary>当前等待用户确认的写操作；null 表示没有待确认卡片。</summary>
    [ObservableProperty] private AiPendingWrite? _pendingWrite;
    public bool HasPendingWrite => PendingWrite != null;
    partial void OnPendingWriteChanged(AiPendingWrite? value)
    {
        OnPropertyChanged(nameof(HasPendingWrite));
        OnPropertyChanged(nameof(CanDeleteMessage));
    }

    /// <summary>当前等待用户多选设备的卡片；null 表示没有选择卡片。</summary>
    [ObservableProperty] private AiPendingChoice? _pendingChoice;
    public bool HasPendingChoice => PendingChoice != null;
    partial void OnPendingChoiceChanged(AiPendingChoice? value)
    {
        OnPropertyChanged(nameof(HasPendingChoice));
        OnPropertyChanged(nameof(CanDeleteMessage));
    }

    /// <summary>当前设计模式生成的草稿预览；null 表示没有预览卡片。</summary>
    [ObservableProperty] private AiPendingDraft? _pendingDraft;
    public bool HasPendingDraft => PendingDraft != null;
    partial void OnPendingDraftChanged(AiPendingDraft? value)
    {
        OnPropertyChanged(nameof(HasPendingDraft));
        OnPropertyChanged(nameof(CanDeleteMessage));
    }

    /// <summary>输入框内容；Enter 发送、Shift+Enter 换行由 AiView 处理。</summary>
    [ObservableProperty] private string _inputText = "";

    /// <summary>0 = 问询 / 1 = 控制 / 2 = 设计。</summary>
    [ObservableProperty] private int _modeIndex = 0;

    /// <summary>@ 弹层是否展开。</summary>
    [ObservableProperty] private bool _isMentionOpen;

    /// <summary>已选设备 Chip 的可见性。</summary>
    [ObservableProperty] private bool _hasSelectedDevices;

    /// <summary>@ 弹层当前高亮行（只指向设备行）。</summary>
    [ObservableProperty] private int _mentionIndex = -1;

    /// <summary>当前家庭设备快照的提供者，由 MainViewModel 注入；AI VM 自己不认识 MijiaDevice。</summary>
    public Func<AiHomeSnapshot?>? HomeSnapshotProvider { get; set; }

    /// <summary>写通道：由 MainViewModel 注入单设备开关，AI VM 不直接持有 MijiaClient。</summary>
    public Func<string, bool, CancellationToken, Task<string>>? DevicePowerWriter { get; set; }

    /// <summary>写通道：向指定房间的小爱静默下发语音指令；参数依次为房间（可为空）与指令文本。</summary>
    public Func<string, string, CancellationToken, Task<string>>? SpeakerCommandSender { get; set; }

    /// <summary>场景 / 自动化只读快照的提供者，由 MainViewModel 注入。</summary>
    public Func<IReadOnlyList<AiSceneRef>>? SceneProvider { get; set; }

    /// <summary>把校验通过的 IR 映射成停用草稿并打开编辑器；由 MainViewModel 注入。</summary>
    public Func<AutomationIr, CancellationToken, Task<(bool Ok, string Message)>>? SceneDraftOpener { get; set; }

    /// <summary>已 @ 的设备，Chip 绑定 HomeId + Did。</summary>
    public ObservableCollection<AiDeviceRef> SelectedDevices { get; } = new();

    /// <summary>@ 弹层数据：房间标题与设备行混排。</summary>
    public ObservableCollection<AiMentionItem> MentionItems { get; } = new();

    public AiMode CurrentMode => ModeIndex switch
    {
        1 => AiMode.Control,
        2 => AiMode.Design,
        _ => AiMode.Inquiry,
    };

    private readonly List<AiMessage> _history = new();
    /// <summary>极端长会话的安全上限；正常情况下由超预算压缩摘要控制工作集大小。</summary>
    private const int MaxHistoryMessages = 5000;

    /// <summary>本轮是否调用过写工具；用于识别模型「只回文字就声称已执行」的谎报。</summary>
    private bool _writeAttempted;
    private static readonly Regex WriteClaimPattern =
        new(@"已(经)?(成功)?(为您|帮你)?(打开|关闭|开启|关掉)", RegexOptions.Compiled);

    private KnowledgeBaseB _kbB = new();

    /// <summary>MinerU Token 在 AiSecretStore 里的键名。</summary>
    private const string MineruSecretId = "mineru";

    /// <summary>知识库 B 的自定义保存目录，空字符串表示用默认目录。</summary>
    private string _kbBRoot = "";

    public string KbBRoot => _kbB.Root;

    [ObservableProperty] private int _kbBDocumentCount;
    [ObservableProperty] private string _kbBStatus = "";

    public AiAssistantVm()
    {
        var settings = AiSettingsStore.Load();
        _kbBRoot = settings.KbBRoot;
        _kbB = new KnowledgeBaseB(string.IsNullOrWhiteSpace(_kbBRoot) ? null : _kbBRoot);
        foreach (var provider in settings.Providers) Providers.Add(provider);
        if (Providers.Count == 0)
        {
            foreach (var provider in AiBuiltInProviders.CreateAll()) Providers.Add(provider);
        }

        SelectedProvider = Providers.FirstOrDefault(p => p.Id == settings.ActiveProviderId)
                           ?? Providers.FirstOrDefault();
        TemperatureText = settings.Temperature.ToString(CultureInfo.InvariantCulture);
        MaxOutputTokensText = settings.MaxOutputTokens.ToString(CultureInfo.InvariantCulture);
        ContextLengthText = settings.ContextLength.ToString(CultureInfo.InvariantCulture);
        SelectedWebMode = WebModeOptions.FirstOrDefault(o => o.Value == settings.WebMode) ?? WebModeOptions[2];
        AuditModeFilter = AuditModeFilters[0];
        AuditResultFilter = AuditResultFilters[0];
        RefreshMineruTokenMask();
        ReloadKbB();
        LoadConversations();
    }

    // ===== 设置区 =====

    public string ProviderDisplayName
    {
        get => SelectedProvider?.DisplayName ?? "";
        set
        {
            if (SelectedProvider is { } provider) provider.DisplayName = value;
        }
    }

    public string ProviderBaseUrl
    {
        get => SelectedProvider?.BaseUrl ?? "";
        set
        {
            if (SelectedProvider is { } provider) provider.BaseUrl = value;
        }
    }

    public string ProviderModelId
    {
        get => SelectedProvider?.ModelId ?? "";
        set
        {
            if (SelectedProvider is { } provider) provider.ModelId = value;
        }
    }

    public string ApiKeyMaskText => string.IsNullOrEmpty(ApiKeyMask) ? "未设置 API Key" : ApiKeyMask;

    public string ProviderDocsUrl => SelectedProvider?.DocsUrl ?? "";

    public bool HasProviderDocs => !string.IsNullOrWhiteSpace(ProviderDocsUrl);

    public string MineruTokenMaskText => string.IsNullOrEmpty(MineruTokenMask)
        ? "未设置 MinerU Token（导入时走免 Token 轻量解析）"
        : MineruTokenMask;

    public string ModeHint => ModeIndex switch
    {
        1 => "控制模式：可读写设备与场景，执行前必须确认",
        2 => "设计模式：只生成自动化草稿，不直接生效",
        _ => "问询模式：只做只读查询，不执行任何控制",
    };

    public bool HasMessages => Messages.Count > 0;
    public bool ShowEmpty => Messages.Count == 0;

    partial void OnSelectedProviderChanged(AiProviderConfig? value)
    {
        OnPropertyChanged(nameof(ProviderDisplayName));
        OnPropertyChanged(nameof(ProviderBaseUrl));
        OnPropertyChanged(nameof(ProviderModelId));
        OnPropertyChanged(nameof(ProviderDocsUrl));
        OnPropertyChanged(nameof(HasProviderDocs));
        SelectedProtocol = ProtocolOptions.FirstOrDefault(o => o.Value == (value?.Protocol ?? AiProtocol.OpenAiCompatible));
        ProviderModels.Clear();
        if (!string.IsNullOrWhiteSpace(value?.ModelId)) ProviderModels.Add(value.ModelId);
        RefreshKeyMask();
    }

    partial void OnSelectedProtocolChanged(AiProtocolOption? value)
    {
        if (SelectedProvider is { } provider && value != null) provider.Protocol = value.Value;
    }

    partial void OnModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ModeHint));
        OnPropertyChanged(nameof(CurrentMode));
        if (value != 2 && PendingDraft is { } draft)
        {
            draft.IsResolved = true;
            draft.Status = "已取消（切换模式）";
            PendingDraft = null;
            SaveActiveConversation();
        }
    }

    partial void OnInputTextChanged(string value) => UpdateMentionFilter(value);

    /// <summary>切换家庭时清掉旧的 @ 设备，避免跨家庭残留。</summary>
    public void NotifyHomeChanged(string homeId)
    {
        if (string.Equals(_lastHomeId, homeId, StringComparison.Ordinal)) return;
        _lastHomeId = homeId;
        if (SelectedDevices.Count > 0)
        {
            SelectedDevices.Clear();
            HasSelectedDevices = false;
        }
        CloseMention();
    }

    private string _lastHomeId = "";

    private void UpdateMentionFilter(string? text)
    {
        if (!TryGetMentionQuery(text ?? "", out var query))
        {
            CloseMention();
            return;
        }

        var home = HomeSnapshotProvider?.Invoke();
        var matches = AiMentionFilter.Filter(home?.Devices, query);
        MentionItems.Clear();

        if (matches.Count == 0)
        {
            MentionItems.Add(AiMentionItem.Note("没有匹配的设备"));
            MentionIndex = -1;
            IsMentionOpen = true;
            return;
        }

        string? room = null;
        foreach (var device in matches)
        {
            if (!string.Equals(room, device.RoomText, StringComparison.Ordinal))
            {
                room = device.RoomText;
                MentionItems.Add(AiMentionItem.Header(room));
            }
            MentionItems.Add(AiMentionItem.ForDevice(device));
        }

        IsMentionOpen = true;
        ActivateMention(FirstSelectableIndex());
    }

    /// <summary>只有最后一个 @ 到行尾之间没有空白时才视为提到一半。</summary>
    private static bool TryGetMentionQuery(string text, out string query)
    {
        query = "";
        var at = text.LastIndexOf('@');
        if (at < 0) return false;
        for (var i = at + 1; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i])) return false;
        }
        query = text[(at + 1)..];
        return true;
    }

    private int FirstSelectableIndex()
    {
        for (var i = 0; i < MentionItems.Count; i++)
        {
            if (MentionItems[i].IsSelectable) return i;
        }
        return -1;
    }

    private void ActivateMention(int index)
    {
        for (var i = 0; i < MentionItems.Count; i++) MentionItems[i].IsActive = i == index;
        MentionIndex = index;
    }

    public void MoveMention(int delta)
    {
        if (!IsMentionOpen || MentionItems.Count == 0) return;

        var index = MentionIndex;
        for (var step = 0; step < MentionItems.Count; step++)
        {
            index = index + delta;
            if (index < 0) index = MentionItems.Count - 1;
            if (index >= MentionItems.Count) index = 0;
            if (MentionItems[index].IsSelectable)
            {
                ActivateMention(index);
                return;
            }
        }
    }

    public void PickActiveMention()
    {
        if (MentionIndex >= 0 && MentionIndex < MentionItems.Count && MentionItems[MentionIndex].IsSelectable)
            PickMention(MentionItems[MentionIndex]);
    }

    public void CloseMention()
    {
        if (!IsMentionOpen && MentionIndex < 0) return;
        IsMentionOpen = false;
        MentionIndex = -1;
        foreach (var item in MentionItems) item.IsActive = false;
    }

    [RelayCommand]
    private void PickMention(AiMentionItem? item)
    {
        if (item?.Device is not { } device) return;

        if (!SelectedDevices.Any(d => string.Equals(d.Did, device.Did, StringComparison.Ordinal) &&
                                      string.Equals(d.HomeId, device.HomeId, StringComparison.Ordinal)))
        {
            SelectedDevices.Add(device);
            HasSelectedDevices = true;
        }

        var text = InputText ?? "";
        var at = text.LastIndexOf('@');
        if (at >= 0) InputText = text[..at] + "@" + device.Name + " ";
        CloseMention();
    }

    [RelayCommand]
    private void RemoveDevice(AiDeviceRef? device)
    {
        if (device == null) return;
        SelectedDevices.Remove(device);
        HasSelectedDevices = SelectedDevices.Count > 0;
    }

    private void RefreshKeyMask()
    {
        ApiKeyMask = SelectedProvider is { } provider ? AiSecretStore.Mask(provider.Id) : "";
        OnPropertyChanged(nameof(ApiKeyMaskText));
    }

    private void RefreshMineruTokenMask()
    {
        MineruTokenMask = AiSecretStore.Mask(MineruSecretId);
        OnPropertyChanged(nameof(MineruTokenMaskText));
    }

    [RelayCommand]
    private void OpenSettings() => IsSettingsOpen = true;

    [RelayCommand]
    private void CloseSettings()
    {
        IsAuditClearArmed = false;
        IsSettingsOpen = false;
    }

    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (value) RefreshAudit();
    }

    partial void OnAuditModeFilterChanged(AiAuditModeFilter? value) => ApplyAuditFilter();

    partial void OnAuditResultFilterChanged(AiAuditResultFilter? value) => ApplyAuditFilter();

    [RelayCommand]
    private void RefreshAudit()
    {
        _auditItems.Clear();
        foreach (var entry in AiAuditLog.LoadRecent()) _auditItems.Add(new AiAuditItemVm(entry));
        ApplyAuditFilter();
    }

    private void ApplyAuditFilter()
    {
        var mode = AuditModeFilter?.Value ?? "";
        var kind = AuditResultFilter?.Kind;

        AuditItems.Clear();
        foreach (var item in _auditItems)
        {
            if (mode.Length > 0 && !string.Equals(item.ModeKey, mode, StringComparison.Ordinal)) continue;
            if (kind != null && item.Kind != kind) continue;
            AuditItems.Add(item);
        }

        AuditStatus = _auditItems.Count == 0
            ? "暂无执行记录"
            : AuditItems.Count == _auditItems.Count
                ? $"共 {AuditItems.Count} 条，记录只保存在本机"
                : $"共 {_auditItems.Count} 条，当前显示 {AuditItems.Count} 条";
    }

    [RelayCommand]
    private void ClearAudit()
    {
        if (!IsAuditClearArmed)
        {
            IsAuditClearArmed = true;
            return;
        }

        AiAuditLog.ClearAll();
        IsAuditClearArmed = false;
        RefreshAudit();
    }

    /// <summary>把当前筛选结果导出为文本，状态栏反馈结果。</summary>
    public void ExportAudit(string path)
    {
        var lines = new List<string> { $"AI 执行记录 · 导出时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };
        foreach (var item in AuditItems)
        {
            lines.Add($"{item.TimeText}\t{item.ModeText}\t{item.ResultText}\t{item.Detail}");
        }

        try
        {
            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            AuditStatus = $"已导出 {AuditItems.Count} 条到 {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            AuditStatus = "导出失败：" + ex.Message;
        }
    }

    /// <summary>把当前对话导出为 Markdown。</summary>
    public void ExportConversation(string path)
    {
        var title = ActiveConversation?.Title ?? "新对话";
        var markdown = BuildConversationMarkdown(title, Messages);
        try
        {
            File.WriteAllText(path, markdown);
            ShowExportStatus("已导出 " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            ShowExportStatus("导出失败：" + ex.Message);
        }
    }

    /// <summary>纯文本构建，便于自检；卡片只导出摘要，不写复杂控件。</summary>
    public static string BuildConversationMarkdown(string title, IReadOnlyList<ChatMessageVm> messages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + title);
        sb.AppendLine();
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine();

        foreach (var message in messages)
        {
            var hasCard = message.WriteCard != null || message.ChoiceCard != null || message.DraftCard != null;
            if (!message.ShowBubble && !hasCard) continue;

            sb.AppendLine(message.IsUser ? "## 我" : "## AI 助手");
            sb.AppendLine();

            if (message.ShowBubble)
            {
                sb.AppendLine(message.Text);
                sb.AppendLine();
            }

            if (message.WriteCard is { } write)
            {
                sb.AppendLine(string.IsNullOrEmpty(write.Status)
                    ? $"> 待确认写操作：{write.Summary}"
                    : $"> 待确认写操作：{write.Summary}（{write.Status}）");
                sb.AppendLine();
            }

            if (message.ChoiceCard is { } choice)
            {
                sb.AppendLine($"> 设备选择：{choice.Summary}");
                foreach (var item in choice.Items)
                {
                    sb.AppendLine($"> - [{(item.IsSelected ? "x" : " ")}] {item.DisplayText}");
                }
                sb.AppendLine();
            }

            if (message.DraftCard is { } draft)
            {
                sb.AppendLine($"> 自动化草稿：{draft.Name}");
                foreach (var line in draft.Lines) sb.AppendLine("> " + line);
                foreach (var error in draft.Errors) sb.AppendLine("> 错误：" + error);
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private void ShowExportStatus(string text)
    {
        ExportStatus = text;
        _exportToastTimer?.Stop();
        _exportToastTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            _exportToastTimer?.Stop();
            ExportStatus = "";
        });
        _exportToastTimer.Start();
    }

    [RelayCommand]
    private void AddProvider()
    {
        var provider = new AiProviderConfig { DisplayName = $"模型 {Providers.Count + 1}" };
        Providers.Add(provider);
        SelectedProvider = provider;
        SettingsStatus = "已添加，记得保存配置";
    }

    [RelayCommand]
    private void RemoveProvider()
    {
        if (SelectedProvider is not { } provider) return;
        var index = Providers.IndexOf(provider);
        Providers.Remove(provider);
        AiSecretStore.Remove(provider.Id);
        SelectedProvider = Providers.Count == 0 ? null : Providers[Math.Min(index, Providers.Count - 1)];
        SettingsStatus = "已删除，记得保存配置";
    }

    [RelayCommand]
    private void SaveApiKey()
    {
        if (SelectedProvider is not { } provider)
        {
            SettingsStatus = "请先选择一个模型";
            return;
        }
        if (string.IsNullOrWhiteSpace(ApiKeyDraft))
        {
            SettingsStatus = "请输入 API Key";
            return;
        }
        if (!AiSecretStore.Set(provider.Id, ApiKeyDraft.Trim()))
        {
            SettingsStatus = "密钥保护失败，未保存";
            return;
        }
        ApiKeyDraft = "";
        RefreshKeyMask();
        SettingsStatus = "密钥已加密保存";
    }

    [RelayCommand]
    private void SaveMineruToken()
    {
        if (string.IsNullOrWhiteSpace(MineruTokenDraft))
        {
            KbBStatus = "请输入 MinerU Token";
            return;
        }
        if (!AiSecretStore.Set(MineruSecretId, MineruTokenDraft.Trim()))
        {
            KbBStatus = "Token 保护失败，未保存";
            return;
        }
        MineruTokenDraft = "";
        RefreshMineruTokenMask();
        KbBStatus = "MinerU Token 已加密保存，后续导入走精准解析";
    }

    [RelayCommand]
    private void ClearMineruToken()
    {
        AiSecretStore.Remove(MineruSecretId);
        RefreshMineruTokenMask();
        KbBStatus = "已清除 MinerU Token，后续导入走免 Token 轻量解析";
    }

    /// <summary>保存 Key 后拉取厂商的模型列表，选中项写回当前厂商配置。</summary>
    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        if (SelectedProvider is not { } provider)
        {
            SettingsStatus = "请先选择一个模型厂商";
            return;
        }
        if (string.IsNullOrWhiteSpace(AiSecretStore.Get(provider.Id)))
        {
            SettingsStatus = "请先保存 API Key，再拉取模型列表";
            return;
        }

        IsFetchingModels = true;
        SettingsStatus = "正在拉取模型列表…";
        try
        {
            var models = (await AiProviderFactory.Create(provider).ListModelsAsync(CancellationToken.None))
                .Select(m => m.Id).ToList();
            ProviderModels.Clear();
            foreach (var id in models) ProviderModels.Add(id);

            if (models.Count == 0)
            {
                SettingsStatus = "厂商没有返回可用模型";
                return;
            }
            if (!models.Contains(provider.ModelId)) provider.ModelId = models[0];
            OnPropertyChanged(nameof(ProviderModelId));
            SettingsStatus = $"已拉取 {models.Count} 个模型，保存配置后生效";
        }
        catch (Exception ex)
        {
            SettingsStatus = ex.Message;
        }
        finally
        {
            IsFetchingModels = false;
        }
    }

    [RelayCommand]
    private void ClearApiKey()
    {
        if (SelectedProvider is not { } provider) return;
        AiSecretStore.Remove(provider.Id);
        RefreshKeyMask();
        SettingsStatus = "密钥已清除";
    }

    [RelayCommand]
    private void SaveSettings()
    {
        if (SelectedProvider is { } provider && string.IsNullOrWhiteSpace(provider.DisplayName))
            provider.DisplayName = "未命名模型";

        var settings = new AiSettings
        {
            Providers = Providers.ToList(),
            ActiveProviderId = SelectedProvider?.Id ?? "",
            Temperature = ParseDouble(TemperatureText, 0.3, 0, 2),
            MaxOutputTokens = (int)ParseDouble(MaxOutputTokensText, 1024, 64, 32768),
            ContextLength = (int)ParseDouble(ContextLengthText, 8192, 1024, 131072),
            WebMode = SelectedWebMode?.Value ?? AiWebMode.None,
            KbBRoot = _kbBRoot,
        };
        AiSettingsStore.Save(settings);
        SettingsStatus = $"已保存 · {DateTime.Now:HH:mm:ss}";
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (SelectedProvider is not { } provider)
        {
            SettingsStatus = "请先选择一个模型厂商";
            return;
        }

        IsFetchingModels = true;
        SettingsStatus = "正在测试连接…";
        try
        {
            var models = await AiProviderFactory.Create(provider).ListModelsAsync(CancellationToken.None);
            SettingsStatus = $"连接正常，可用模型 {models.Count} 个";
        }
        catch (AiNotConnectedException ex)
        {
            SettingsStatus = ex.Message;
        }
        catch (Exception ex)
        {
            SettingsStatus = "连接失败：" + ex.Message;
        }
        finally
        {
            IsFetchingModels = false;
        }
    }

    private static double ParseDouble(string? text, double fallback, double min, double max) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    // ===== 会话历史 =====

    private void LoadConversations()
    {
        var records = AiConversationStore.Load();
        if (records.Count == 0) records.Add(new AiConversationRecord());

        foreach (var record in records)
            Conversations.Add(new AiConversationVm { Record = record });

        SetActiveConversation(Conversations[0]);
    }

    private void SetActiveConversation(AiConversationVm conversation, bool loadMessages = true)
    {
        // 切换会话时放弃未完成的卡片，避免旧会话的等待任务永远挂起。
        if (PendingWrite is { } write)
        {
            write.IsResolved = true;
            write.Status = "已取消（切换会话）";
            write.Completion.TrySetResult(false);
            PendingWrite = null;
        }
        if (PendingChoice is { } choice)
        {
            choice.IsResolved = true;
            choice.Status = "已取消（切换会话）";
            choice.Completion.TrySetResult(false);
            PendingChoice = null;
        }
        if (PendingDraft is { } draft)
        {
            draft.IsResolved = true;
            draft.Status = "已取消（切换会话）";
            PendingDraft = null;
        }

        // 把旧会话里刚被取消的卡片状态写回再切换
        SaveActiveConversation();

        foreach (var item in Conversations) item.IsActive = ReferenceEquals(item, conversation);
        ActiveConversation = conversation;
        if (loadMessages) LoadMessages(conversation.Record);
    }

    private void LoadMessages(AiConversationRecord record)
    {
        _loadingConversation = true;
        try
        {
            Messages.Clear();
            _history.Clear();
            PendingWrite = null;
            PendingChoice = null;
            PendingDraft = null;

            foreach (var message in record.Messages)
            {
                var vm = new ChatMessageVm { IsUser = message.IsUser, Text = message.Text ?? "" };
                if (message.Card is { } card)
                {
                    var historyStatus = string.IsNullOrWhiteSpace(card.Status)
                        ? "历史记录（未完成）"
                        : card.Status;
                    switch (card.Type)
                    {
                        case "write":
                            vm.WriteCard = new AiPendingWrite
                            {
                                Summary = card.Lines.FirstOrDefault() ?? card.Title,
                                IsResolved = true,
                                Status = historyStatus,
                            };
                            break;
                        case "choice":
                            vm.ChoiceCard = new AiPendingChoice
                            {
                                Summary = card.Lines.FirstOrDefault() ?? card.Title,
                                Items = Array.Empty<AiPendingChoiceItem>(),
                                Lines = card.Lines.Skip(1).ToList(),
                                IsResolved = true,
                                Status = historyStatus,
                            };
                            break;
                        case "draft":
                            var draftStatus = card.Ir == null
                                ? "历史记录（缺少自动化数据，无法再次打开）"
                                : historyStatus;
                            vm.DraftCard = new AiPendingDraft
                            {
                                Ir = card.Ir,
                                Name = card.Lines.FirstOrDefault() ?? card.Title,
                                Lines = card.Lines.Skip(1).ToList(),
                                Errors = card.Errors,
                                IsResolved = true,
                                Status = draftStatus,
                            };
                            break;
                    }
                }

                Messages.Add(vm);
            }

            RebuildHistoryFromRecord(record);
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(CanRegenerate));
        }
        finally
        {
            _loadingConversation = false;
        }
    }

    private void SaveActiveConversation()
    {
        if (_loadingConversation || ActiveConversation is not { } conversation) return;

        conversation.Record.Messages = Messages.Select(ToMessageRecord).ToList();
        if (string.IsNullOrWhiteSpace(conversation.Record.Title) || conversation.Record.Title == "新对话")
        {
            var firstUser = Messages.FirstOrDefault(m => m.IsUser && !string.IsNullOrWhiteSpace(m.Text));
            if (firstUser != null)
            {
                var title = firstUser.Text.Trim().Replace('\n', ' ');
                conversation.SetTitle(title.Length > 18 ? title[..18] : title);
            }
        }

        conversation.Touch();
        var index = Conversations.IndexOf(conversation);
        if (index > 0) Conversations.Move(index, 0);
        SaveAllConversations();
    }

    private void SaveAllConversations() =>
        AiConversationStore.Save(Conversations.Select(c => c.Record));

    private static AiMessageRecord ToMessageRecord(ChatMessageVm message)
    {
        var record = new AiMessageRecord { IsUser = message.IsUser, Text = message.Text };
        if (message.WriteCard is { } write)
        {
            record.Card = new AiCardRecord
            {
                Type = "write",
                Title = "待确认操作",
                Lines = [write.Summary],
                Status = write.Status,
                IsResolved = write.IsResolved,
            };
        }
        else if (message.ChoiceCard is { } choice)
        {
            var lines = new List<string> { choice.Summary };
            lines.AddRange(choice.Items.Count > 0
                ? choice.Items.Select(i => i.DisplayText)
                : choice.Lines);
            record.Card = new AiCardRecord
            {
                Type = "choice",
                Title = "选择设备",
                Lines = lines,
                Status = choice.Status,
                IsResolved = choice.IsResolved,
            };
        }
        else if (message.DraftCard is { } draft)
        {
            record.Card = new AiCardRecord
            {
                Type = "draft",
                Title = "自动化草稿预览",
                Lines = [draft.Name, ..draft.Lines],
                Errors = draft.Errors.ToList(),
                Status = draft.Status,
                IsResolved = draft.IsResolved,
                Ir = draft.Ir,
            };
        }
        return record;
    }

    [RelayCommand]
    private void NewConversation()
    {
        if (IsSending) return;
        SaveActiveConversation();
        var conversation = new AiConversationVm { Record = new AiConversationRecord() };
        Conversations.Insert(0, conversation);
        SetActiveConversation(conversation);
        SaveAllConversations();
    }

    [RelayCommand]
    private void BeginRename(AiConversationVm? conversation)
    {
        if (IsSending || conversation == null) return;
        foreach (var item in Conversations) item.IsEditing = false;
        conversation.EditTitle = conversation.Title;
        conversation.IsEditing = true;
    }

    [RelayCommand]
    private void CommitRename(AiConversationVm? conversation)
    {
        if (conversation == null || !conversation.IsEditing) return;
        var title = (conversation.EditTitle ?? "").Trim();
        if (title.Length == 0) title = "新对话";
        if (title.Length > 40) title = title[..40];
        conversation.SetTitle(title);
        conversation.IsEditing = false;
        SaveAllConversations();
    }

    [RelayCommand]
    private void CancelRename(AiConversationVm? conversation)
    {
        if (conversation == null) return;
        conversation.IsEditing = false;
    }

    [RelayCommand]
    private void ClearConversation()
    {
        if (IsSending || ActiveConversation is not { } conversation) return;
        if (conversation.Record.Messages.Count == 0) return;
        conversation.Record.Messages.Clear();
        conversation.Record.Summary = "";
        conversation.Record.SummaryCovered = 0;
        conversation.SetTitle("新对话");
        conversation.Touch();
        LoadMessages(conversation.Record);
        SaveAllConversations();
    }

    [RelayCommand]
    private void SelectConversation(AiConversationVm? conversation)
    {
        if (IsSending || conversation == null || ReferenceEquals(conversation, ActiveConversation)) return;
        SaveActiveConversation();
        SetActiveConversation(conversation);
    }

    [RelayCommand]
    private void DeleteConversation(AiConversationVm? conversation)
    {
        if (IsSending || conversation == null) return;
        var wasActive = ReferenceEquals(conversation, ActiveConversation);
        Conversations.Remove(conversation);

        if (Conversations.Count == 0)
        {
            var replacement = new AiConversationVm { Record = new AiConversationRecord() };
            Conversations.Add(replacement);
            SetActiveConversation(replacement);
        }
        else if (wasActive)
        {
            SetActiveConversation(Conversations[0]);
        }

        SaveAllConversations();
    }

    // ===== 会话区 =====

    private readonly AiChatService _chat = new();

    private CancellationTokenSource BeginSend()
    {
        _sendCts?.Cancel();
        _sendCts?.Dispose();
        _sendCts = new CancellationTokenSource();
        return _sendCts;
    }

    private void EndSend(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_sendCts, cts)) _sendCts = null;
        cts.Dispose();
    }

    /// <summary>停止当前这一轮生成；已输出的部分文本会保留。</summary>
    [RelayCommand]
    private void StopSending() => _sendCts?.Cancel();

    /// <summary>丢掉最后一条助手回复，用同一条用户消息重新走一遍发送流程。</summary>
    [RelayCommand]
    private async Task RegenerateAsync()
    {
        if (!CanRegenerate) return;
        var last = Messages[^1];
        var user = Messages.LastOrDefault(m => m.IsUser);
        if (user == null) return;

        Messages.Remove(last);
        Messages.Remove(user);
        RemoveLastHistory("assistant", last.Text);
        RemoveLastHistory("user", user.Text);
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(CanRegenerate));
        InputText = user.Text;
        SaveActiveConversation();
        await SendAsync();
    }

    private void RemoveLastHistory(string role, string content)
    {
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            if (_history[i].Role == role && _history[i].Content == content)
            {
                _history.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>撤销一条对话：删除该条消息；删的是用户提问时，紧随其后的 AI 回复一并撤销。</summary>
    [RelayCommand]
    private void DeleteMessage(ChatMessageVm? message)
    {
        if (!CanDeleteMessage || message == null) return;
        var index = Messages.IndexOf(message);
        if (index < 0) return;

        Messages.RemoveAt(index);
        if (message.IsUser && index < Messages.Count && Messages[index].IsAssistant)
            Messages.RemoveAt(index);

        RebuildHistory();
        SaveActiveConversation();
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(CanRegenerate));
    }

    /// <summary>按当前消息列表重建上下文：撤销后摘要下标会错位，一并清空，超长时再重新压缩。</summary>
    private void RebuildHistory()
    {
        if (ActiveConversation is { } conversation)
        {
            conversation.Record.Summary = "";
            conversation.Record.SummaryCovered = 0;
        }

        _history.Clear();
        foreach (var message in Messages)
        {
            if (!string.IsNullOrWhiteSpace(message.Text))
                _history.Add(new AiMessage(message.IsUser ? "user" : "assistant", message.Text));
        }
        TrimHistory();
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (IsSending) return;
        var text = InputText?.Trim();
        if (string.IsNullOrEmpty(text)) return;

        var home = HomeSnapshotProvider?.Invoke();
        var selected = SelectedDevices.ToList();
        var validation = AiDeviceGuard.Validate(selected, home);
        if (validation != null)
        {
            AddAssistantMessage(validation);
            SaveActiveConversation();
            return;
        }

        AddMessage(new ChatMessageVm { IsUser = true, Text = text });
        InputText = "";
        _history.Add(new AiMessage("user", text));
        TrimHistory();
        SaveActiveConversation();

        var mode = CurrentMode;

        // 控制模式先走本地确定性解析：模型有时只回一句「已打开」却不调工具，这里直接进卡片。
        // 命中多台时弹多选卡片，用户选完再执行。
        if (mode == AiMode.Control &&
            AiPowerCommand.TryParse(text, home?.Devices, out var turnOn, out var targets))
        {
            var confirmBubble = new ChatMessageVm
            {
                IsUser = false,
                Text = targets.Count == 1
                    ? $"请确认：{(turnOn ? "打开" : "关闭")}「{targets[0].Name}」（{targets[0].RoomText}）。"
                    : $"找到 {targets.Count} 台疑似设备，请选择要{(turnOn ? "打开" : "关闭")}的设备。",
            };
            AddMessage(confirmBubble);
            _currentCardHost = confirmBubble;
            IsSending = true;
            var cts = BeginSend();
            try
            {
                var result = await RunPowerCommandAsync(targets, turnOn, cts.Token);
                if (cts.IsCancellationRequested) result = "已停止。";
                confirmBubble.Text = result;
                _history.Add(new AiMessage("assistant", result));
                TrimHistory();
            }
            catch (OperationCanceledException)
            {
                confirmBubble.Text = "已停止。";
            }
            finally
            {
                EndSend(cts);
                _currentCardHost = null;
                IsSending = false;
                SaveActiveConversation();
            }
            return;
        }

        if (mode == AiMode.Design)
        {
            var cts = BeginSend();
            try
            {
                await SendDesignAsync(text, home, selected, cts.Token);
            }
            finally
            {
                EndSend(cts);
            }
            return;
        }

        var bubble = new ChatMessageVm { IsUser = false };
        AddMessage(bubble);
        _currentCardHost = bubble;
        IsSending = true;
        var sendCts = BeginSend();
        _writeAttempted = false;
        var buffer = new StringBuilder();
        AiResponse? final = null;
        try
        {
            var knowledge = KnowledgeBaseA.LoadCached();
            var knowledgeText = await knowledge.BuildKnowledgeTextAsync(
                mode, BuildKnowledgeQuery(text, selected), sendCts.Token);
            var context = await BuildContextAsync(mode, knowledgeText, home, selected, sendCts.Token);

            var request = new AiRequest
            {
                Model = SelectedProvider?.ModelId ?? "",
                SystemPrompt = context.SystemPrompt,
                Messages = context.Messages,
                Temperature = ParseDouble(TemperatureText, 0.3, 0, 2),
                MaxTokens = (int)ParseDouble(MaxOutputTokensText, 1024, 64, 32768),
            };
            await foreach (var update in _chat.StreamAsync(
                               SelectedProvider, request, mode, ExecuteToolAsync, sendCts.Token))
            {
                if (update.DeltaText.Length > 0)
                {
                    buffer.Append(update.DeltaText);
                    bubble.Text = buffer.ToString();
                }
                if (update.Final != null) final = update.Final;
            }

            var answer = final?.Text?.Trim() ?? "";
            if (answer.Length == 0) answer = buffer.ToString().Trim();

            // 控制模式下没调用写工具却声称「已打开 / 已关闭」，一律按谎报处理，不做成功展示
            if (mode == AiMode.Control && !_writeAttempted && WriteClaimPattern.IsMatch(answer))
                answer = "⚠ 这次没有真正执行：模型只回了文字，没有调用控制工具。请再发送一次，我会弹出确认卡片。";

            bubble.Text = answer.Length == 0 ? "（模型没有返回内容）" : answer;

            if (answer.Length > 0)
            {
                _history.Add(new AiMessage("assistant", answer));
                TrimHistory();
            }
        }
        catch (OperationCanceledException)
        {
            var partial = buffer.ToString().Trim();
            var stopped = partial.Length > 0 ? partial + "\n\n（已停止）" : "已停止。";
            bubble.Text = stopped;
            if (partial.Length > 0)
            {
                _history.Add(new AiMessage("assistant", stopped));
                TrimHistory();
            }
        }
        catch (AiNotConnectedException ex)
        {
            bubble.Text = ex.Message;
        }
        catch (Exception ex)
        {
            bubble.Text = "请求失败：" + ex.Message;
        }
        finally
        {
            EndSend(sendCts);
            _currentCardHost = null;
            IsSending = false;
            SaveActiveConversation();
        }
    }

    /// <summary>检索词带上本轮 @ 的设备名与型号，便于命中对应品类的施工知识。</summary>
    private static string BuildKnowledgeQuery(string text, IReadOnlyList<AiDeviceRef> selected)
    {
        if (selected.Count == 0) return text;
        return text + "\n" + string.Join("、", selected.Select(d => $"{d.Name} {d.Model}"));
    }

    /// <summary>
    /// 设计模式不走工具循环：要求模型一次输出 AutomationIr JSON，本地解析、校验并生成预览。
    /// 模型只负责「听懂」，是否合法、能否生成草稿全部由本地决定。
    /// </summary>
    private async Task SendDesignAsync(string text, AiHomeSnapshot? home, IReadOnlyList<AiDeviceRef> selected,
        CancellationToken cancellationToken)
    {
        var bubble = new ChatMessageVm { IsUser = false, Text = "正在生成自动化草稿…" };
        AddMessage(bubble);
        _currentCardHost = bubble;
        IsSending = true;
        try
        {
            if (home == null || string.IsNullOrEmpty(home.HomeId))
            {
                bubble.Text = "当前没有选中家庭，无法设计自动化。";
                return;
            }

            var scenes = SceneProvider?.Invoke() ?? Array.Empty<AiSceneRef>();
            var knowledge = await KnowledgeBaseA.LoadCached()
                .BuildKnowledgeTextAsync(AiMode.Design, text, cancellationToken);
            var request = new AiRequest
            {
                Model = SelectedProvider?.ModelId ?? "",
                SystemPrompt = AiDesignPrompt.Build(home, selected, scenes, knowledge),
                Messages = [new AiMessage("user", text)],
                Temperature = 0.1,
                MaxTokens = (int)ParseDouble(MaxOutputTokensText, 1024, 64, 32768),
                JsonMode = true,
            };

            // 草稿 JSON 也走流式：边生成边显示进度，避免长时间只有一句「正在生成」。
            // 少数厂商不支持流式 JSON，在收到任何内容前失败时退回一次性调用。
            var buffer = new StringBuilder();
            var shown = 0;
            try
            {
                await foreach (var update in _chat.StreamAsync(SelectedProvider, request, AiMode.Design,
                                   (_, _) => Task.FromResult(""), cancellationToken, includeTools: false))
                {
                    if (update.DeltaText.Length == 0) continue;
                    buffer.Append(update.DeltaText);
                    if (buffer.Length - shown < 40) continue;
                    shown = buffer.Length;
                    bubble.Text = $"正在生成自动化草稿…已接收 {buffer.Length} 字";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && buffer.Length == 0)
            {
                // 例如厂商拒绝 stream + json_object：不提示这次失败，直接用非流式重试
            }

            var json = buffer.ToString();
            if (string.IsNullOrWhiteSpace(json))
                json = (await _chat.ChatOnceAsync(SelectedProvider, request, cancellationToken)).Text;

            if (!AutomationIrParser.TryParse(json, out var ir, out var parseError))
            {
                bubble.Text = "模型没有返回可解析的自动化 JSON：" + parseError + "\n可以再描述一次，或换一个模型。";
                return;
            }

            // 这几个字段由本地强制，避免模型为了「看起来完整」把草稿改成直接生效。
            ir.Kind = "automation";
            ir.Enabled = false;
            ir.HomeId = home.HomeId;
            ApplyRoomHint(ir, text, home.Devices);
            ir.Name = EnsureUniqueDraftName(ir.Name, text, scenes);

            var validation = AutomationValidator.Validate(ir, new AiValidationContext
            {
                HomeId = home.HomeId,
                Devices = home.Devices,
                Scenes = scenes,
                ExistingAutomationCount = scenes.Count(s => s.IsAutomation),
                CanWriteAutomation = true,
            });

            PendingDraft = new AiPendingDraft
            {
                Ir = ir,
                Name = ir.Name,
                Lines = DescribeDraft(ir, home, scenes),
                Errors = validation.Errors.Select(e => $"[{e.Code}] {e.Message}").ToList(),
            };
            AttachDraftCard(PendingDraft);

            bubble.Text = validation.IsValid
                ? "已生成自动化草稿预览。请检查触发、条件与动作，确认无误后点「打开编辑器」，保存后才会生效。"
                : "草稿还有校验问题，暂时不能打开编辑器。可以补充描述后重新生成。";
            _history.Add(new AiMessage("assistant", bubble.Text));
            TrimHistory();
        }
        catch (OperationCanceledException)
        {
            bubble.Text = "已停止生成草稿。";
        }
        catch (AiNotConnectedException ex)
        {
            bubble.Text = ex.Message;
        }
        catch (Exception ex)
        {
            bubble.Text = "设计自动化失败：" + ex.Message;
        }
        finally
        {
            _currentCardHost = null;
            IsSending = false;
            SaveActiveConversation();
        }
    }

    /// <summary>
    /// 模型偶尔会挑到同名但别的房间的设备（例如「主灯」）。用户原话里点明了房间时，
    /// 只在 «同名 + 该房间唯一» 的情况下纠正 did，其余情况保持模型结果交给预览确认。
    /// </summary>
    private static void ApplyRoomHint(AutomationIr ir, string text, IReadOnlyList<AiDeviceRef> devices)
    {
        var rooms = devices.Select(d => d.RoomText)
            .Distinct()
            .Where(room => room.Length > 0 && text.Contains(room, StringComparison.Ordinal))
            .ToList();
        if (rooms.Count == 0) return;

        string Fix(string? did)
        {
            var device = devices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
            if (device == null || rooms.Contains(device.RoomText)) return did ?? "";

            var matches = devices
                .Where(d => rooms.Contains(d.RoomText) &&
                            string.Equals(d.Name, device.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return matches.Count == 1 ? matches[0].Did : did ?? "";
        }

        foreach (var trigger in ir.Triggers)
            if (!string.IsNullOrEmpty(trigger.Did)) trigger.Did = Fix(trigger.Did);
        foreach (var condition in ir.Conditions) condition.Did = Fix(condition.Did);
        foreach (var action in ir.Actions)
            if (!string.IsNullOrEmpty(action.Did)) action.Did = Fix(action.Did);
        if (ir.ElseActions != null)
            foreach (var action in ir.ElseActions)
                if (!string.IsNullOrEmpty(action.Did)) action.Did = Fix(action.Did);
    }

    /// <summary>名称重复时自动加序号，避免 V10 校验把草稿卡死；用户仍可在编辑器里改名。</summary>
    private static string EnsureUniqueDraftName(string? name, string fallback, IReadOnlyList<AiSceneRef> scenes)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? fallback.Trim() : name.Trim();
        if (baseName.Length == 0) baseName = "AI 自动化";
        if (baseName.Length > 40) baseName = baseName[..40];

        if (scenes.All(s => !string.Equals(s.Name.Trim(), baseName, StringComparison.Ordinal))) return baseName;

        for (var i = 2; i <= 99; i++)
        {
            var candidate = $"{baseName}（{i}）";
            if (scenes.All(s => !string.Equals(s.Name.Trim(), candidate, StringComparison.Ordinal)))
                return candidate;
        }
        return baseName + "（AI）";
    }

    /// <summary>把 IR 翻成人类可读的预览行；这里只做展示，不做任何校验。</summary>
    private static List<string> DescribeDraft(AutomationIr ir, AiHomeSnapshot home, IReadOnlyList<AiSceneRef> scenes)
    {
        string DeviceName(string? did)
        {
            var device = home.Devices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
            return device == null ? did ?? "未知设备" : $"{device.Name}（{device.RoomText}）";
        }

        string Capability(string? capability) => capability switch
        {
            "power" => "开关",
            "brightness" => "亮度",
            "color-temperature" => "色温",
            "target-temperature" => "目标温度",
            "mode" => "模式",
            "fan-level" => "风速",
            "position" => "开合度",
            _ => capability ?? "能力",
        };

        string Operator(string? op) => op switch
        {
            "gt" => ">",
            "lt" => "<",
            "between" => "介于",
            _ => "=",
        };

        string Value(JsonNode? node)
        {
            if (node is JsonObject range && range["min"] != null && range["max"] != null)
                return $"{range["min"]}–{range["max"]}";
            if (node is not JsonValue value) return "";
            if (value.TryGetValue<bool>(out var b)) return b ? "开" : "关";
            if (value.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<double>(out var d)) return AiCapabilityMap.FormatNumber(d);
            if (value.TryGetValue<string>(out var s)) return s;
            return "";
        }

        string DayOfWeek(int? dow) => dow switch
        {
            1 => "周一",
            2 => "周二",
            3 => "周三",
            4 => "周四",
            5 => "周五",
            6 => "周六",
            7 => "周日",
            8 => "工作日",
            9 => "周末",
            _ => "每天",
        };

        string SceneName(string? sceneId) =>
            scenes.FirstOrDefault(s => string.Equals(s.SceneId, sceneId, StringComparison.Ordinal))?.Name
            ?? sceneId ?? "未知场景";

        var lines = new List<string>();
        foreach (var trigger in ir.Triggers)
        {
            lines.Add(trigger.Type switch
            {
                "timer" => $"触发：{DayOfWeek(trigger.Dow)} {(trigger.Hour ?? 0):00}:{(trigger.Minute ?? 0):00}",
                "deviceState" => $"触发：{DeviceName(trigger.Did)} {Capability(trigger.Capability)} " +
                                 $"{Operator(trigger.Operator)} {Value(trigger.Value)}",
                "deviceEvent" => $"触发：{DeviceName(trigger.Did)} 事件 {trigger.Event}",
                _ => $"触发：{trigger.Type}",
            });
        }

        foreach (var condition in ir.Conditions)
            lines.Add($"条件：{DeviceName(condition.Did)} {Capability(condition.Capability)} " +
                      $"{Operator(condition.Operator)} {Value(condition.Value)}");

        void AddActions(IReadOnlyList<AutomationActionIr> actions, string prefix)
        {
            foreach (var action in actions)
            {
                lines.Add(action.Type == "runScene"
                    ? $"{prefix}：执行场景「{SceneName(action.SceneId)}」"
                    : $"{prefix}：{DeviceName(action.Did)} {Capability(action.Capability)} 设为 {Value(action.Value)}");
            }
        }

        AddActions(ir.Actions, "动作");
        if (ir.ElseActions is { Count: > 0 }) AddActions(ir.ElseActions, "否则");

        if (ir.TimeWindow is { } window && !string.IsNullOrWhiteSpace(window.From))
            lines.Add($"生效时段：{window.From} 至 {window.To}");

        return lines;
    }

    /// <summary>本地工具执行器：只读工具直接执行；写工具先弹确认卡片，高风险设备二次确认。</summary>
    private Task<string> ExecuteToolAsync(AiToolCall call, CancellationToken cancellationToken)
    {
        switch (call.Name)
        {
            case "device.read":
            {
                var room = ReadStringArg(call.ArgumentsJson, "room");
                var query = ReadStringArg(call.ArgumentsJson, "query");
                var devices = (HomeSnapshotProvider?.Invoke()?.Devices ?? Array.Empty<AiDeviceRef>())
                    .Where(d => string.IsNullOrWhiteSpace(room) ||
                                string.Equals(d.RoomText, room, StringComparison.OrdinalIgnoreCase))
                    .Where(d => string.IsNullOrWhiteSpace(query) ||
                                d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                d.Model.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                d.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (devices.Count == 0)
                    return Task.FromResult("没有匹配的设备，请换一个房间、名称或型号关键词。");

                // 大家庭可能有几百台设备，全量返回会挤爆上下文
                const int maxListed = 60;
                var listed = devices.Count > maxListed ? devices.Take(maxListed).ToList() : devices;
                var text = string.Join("\n", listed.Select(d =>
                    $"- did={d.Did} | {d.Name} | {d.RoomText} | {d.StateText} | {d.Model}{(d.Did.StartsWith("group.", StringComparison.Ordinal) ? " | 灯组" : "")}"));
                if (devices.Count > maxListed)
                    text += $"\n（共 {devices.Count} 台，已截断；请按房间或关键词继续筛选）";
                return Task.FromResult(text);
            }
            case "scene.read":
            {
                var scenes = SceneProvider?.Invoke() ?? Array.Empty<AiSceneRef>();
                if (scenes.Count == 0) return Task.FromResult("当前家庭没有场景或自动化。");
                return Task.FromResult(string.Join("\n", scenes.Select(s =>
                    $"- {s.Name}（{(s.IsAutomation ? "自动化" : "手动场景")}）")));
            }
            case "device.setPower":
            {
                _writeAttempted = true;
                var did = ReadStringArg(call.ArgumentsJson, "did");
                var name = ReadStringArg(call.ArgumentsJson, "name");
                var on = ReadBoolArg(call.ArgumentsJson, "on");
                var devices = HomeSnapshotProvider?.Invoke()?.Devices ?? Array.Empty<AiDeviceRef>();

                AiDeviceRef? device = null;
                if (!string.IsNullOrEmpty(did))
                    device = devices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));

                // 模型常常直接给名称（尤其是灯组），did 没命中时按名称精确匹配
                if (device == null && !string.IsNullOrWhiteSpace(name))
                {
                    var matches = devices
                        .Where(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (matches.Count == 1) device = matches[0];
                    else if (matches.Count > 1)
                        return Task.FromResult($"有 {matches.Count} 台设备名为「{name}」，请改用 did 指定。");
                }

                if (device == null)
                {
                    AiAuditLog.Write(new AiAuditEntry
                    {
                        Mode = "Control",
                        Result = "not-found:" + (string.IsNullOrWhiteSpace(name) ? did : name),
                    });
                    return Task.FromResult("当前家庭快照里没有这台设备，请先调用 device-read 获取准确的 did 或名称。");
                }

                return ConfirmAndWritePowerAsync(device, on, cancellationToken);
            }
            case "speaker.command":
            {
                _writeAttempted = true;
                var room = ReadStringArg(call.ArgumentsJson, "room");
                var text = ReadStringArg(call.ArgumentsJson, "text");
                if (string.IsNullOrWhiteSpace(text)) return Task.FromResult("缺少要下发的语音指令。");

                var summary = string.IsNullOrWhiteSpace(room)
                    ? $"让小爱静默执行「{text}」"
                    : $"让{room}的小爱静默执行「{text}」";
                return ConfirmAndSendSpeakerCommandAsync(room, text, summary, cancellationToken);
            }
            case "kbB.search":
            {
                var query = ReadStringArg(call.ArgumentsJson, "query");
                if (string.IsNullOrWhiteSpace(query)) return Task.FromResult("缺少检索关键词。");

                var hits = _kbB.Search(query, 5);
                return Task.FromResult(hits.Count == 0
                    ? $"知识库 B 没有匹配「{query}」的内容。"
                    : string.Join("\n\n", hits.Select(h => $"[{h.Title}] {h.Snippet}")));
            }
            case "web.fetch":
            {
                var url = ReadStringArg(call.ArgumentsJson, "url");
                if (string.IsNullOrWhiteSpace(url)) return Task.FromResult("请提供要读取的网址。");
                return AiWebFetch.FetchAsync(url, cancellationToken);
            }
            case "channel.search":
            {
                var keyword = ReadStringArg(call.ArgumentsJson, "keyword");
                return Task.FromResult(AiChannelSearch.Build(keyword));
            }
            default:
                return Task.FromResult($"工具 {call.Name} 尚未接入本地数据源。");
        }
    }

    private static string ReadStringArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }
        catch
        {
            return "";
        }
    }

    private static bool ReadBoolArg(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>本地解析出的开关指令：单台走原确认卡片；多台先弹多选卡片，勾选后直接执行。</summary>
    private async Task<string> RunPowerCommandAsync(IReadOnlyList<AiDeviceRef> targets, bool on,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 1)
            return await ConfirmAndWritePowerAsync(targets[0], on, cancellationToken);

        var selected = await ConfirmChoiceAsync(targets, on, cancellationToken);
        if (selected.Count == 0) return "已取消。";
        if (DevicePowerWriter == null) return "当前界面未接入设备控制。";

        var results = new List<string>();
        foreach (var device in selected)
        {
            try
            {
                var result = await DevicePowerWriter(device.Did, on, cancellationToken);
                AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = result });
                results.Add(result);
            }
            catch (Exception ex)
            {
                AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = "failed", ErrorCode = ex.GetType().Name });
                results.Add($"「{device.Name}」控制失败：{ex.Message}");
            }
        }
        return string.Join("\n", results);
    }

    /// <summary>把多台疑似设备挂成多选卡片，等待用户勾选；取消或超时返回空列表。</summary>
    private async Task<IReadOnlyList<AiDeviceRef>> ConfirmChoiceAsync(IReadOnlyList<AiDeviceRef> targets,
        bool on, CancellationToken cancellationToken)
    {
        var pending = new AiPendingChoice
        {
            Summary = $"{(on ? "打开" : "关闭")}：勾选后点「执行」",
            Items = targets.Select(d => new AiPendingChoiceItem { Device = d }).ToList(),
            Lines = targets.Select(d => $"{d.Name}（{d.RoomText}）").ToList(),
        };
        PendingChoice = pending;
        AttachChoiceCard(pending);
        await using var registration = cancellationToken.Register(() => pending.Completion.TrySetResult(false));
        try
        {
            var confirmed = await pending.Completion.Task;
            if (!confirmed && cancellationToken.IsCancellationRequested)
            {
                pending.IsResolved = true;
                pending.Status = "已停止";
            }
            if (!confirmed) return Array.Empty<AiDeviceRef>();
            return pending.Items.Where(i => i.IsSelected).Select(i => i.Device).ToList();
        }
        finally
        {
            if (ReferenceEquals(PendingChoice, pending)) PendingChoice = null;
        }
    }

    private async Task<string> ConfirmAndWritePowerAsync(AiDeviceRef device, bool on, CancellationToken cancellationToken)
    {
        var summary = $"{(on ? "打开" : "关闭")}「{device.Name}」（{device.RoomText}）";
        var highRisk = AiRiskPolicy.IsHighRisk(device);

        if (!await ConfirmWriteAsync(summary, highRisk, cancellationToken))
        {
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = "denied:" + summary });
            return "用户取消了该操作。";
        }
        if (DevicePowerWriter == null) return "当前界面未接入设备控制。";

        try
        {
            var result = await DevicePowerWriter(device.Did, on, cancellationToken);
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = result });
            return result;
        }
        catch (Exception ex)
        {
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = "failed", ErrorCode = ex.GetType().Name });
            return "控制失败：" + ex.Message;
        }
    }

    /// <summary>小爱语音指令同样走确认卡片，用户看到完整指令文本后才会真正下发。</summary>
    private async Task<string> ConfirmAndSendSpeakerCommandAsync(string room, string text, string summary,
        CancellationToken cancellationToken)
    {
        if (!await ConfirmWriteAsync(summary, highRisk: false, cancellationToken))
        {
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = "denied:" + summary });
            return "用户取消了该操作。";
        }
        if (SpeakerCommandSender == null) return "当前界面未接入小爱音箱。";

        try
        {
            var result = await SpeakerCommandSender(room, text, cancellationToken);
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = result });
            return result;
        }
        catch (Exception ex)
        {
            AiAuditLog.Write(new AiAuditEntry { Mode = "Control", Result = "failed", ErrorCode = ex.GetType().Name });
            return "小爱指令下发失败：" + ex.Message;
        }
    }

    /// <summary>把写操作挂到界面上的确认卡片，等待用户点击；取消或超时都按拒绝处理。</summary>
    private async Task<bool> ConfirmWriteAsync(string summary, bool highRisk, CancellationToken cancellationToken)
    {
        var pending = new AiPendingWrite { Summary = summary, IsHighRisk = highRisk };
        PendingWrite = pending;
        AttachWriteCard(pending);
        await using var registration = cancellationToken.Register(() => pending.Completion.TrySetResult(false));        try
        {
            var confirmed = await pending.Completion.Task;
            if (!confirmed && cancellationToken.IsCancellationRequested)
            {
                pending.IsResolved = true;
                pending.Status = "已停止";
            }
            return confirmed;
        }
        finally
        {
            if (ReferenceEquals(PendingWrite, pending)) PendingWrite = null;
        }
    }

    [RelayCommand]
    private void ConfirmPendingWrite()
    {
        if (PendingWrite is not { } pending) return;
        // 高风险设备：第一次点击只解除按钮，第二次才执行
        if (pending.IsHighRisk && !pending.Armed)
        {
            pending.Armed = true;
            return;
        }
        PendingWrite = null;
        pending.IsResolved = true;
        pending.Status = "已确认执行";
        pending.Completion.TrySetResult(true);
        SaveActiveConversation();
    }

    [RelayCommand]
    private void CancelPendingWrite()
    {
        if (PendingWrite is not { } pending) return;
        PendingWrite = null;
        pending.IsResolved = true;
        pending.Status = "已取消";
        pending.Completion.TrySetResult(false);
        SaveActiveConversation();
    }

    [RelayCommand]
    private void ConfirmPendingChoice()
    {
        if (PendingChoice is not { } pending) return;
        if (!pending.Items.Any(i => i.IsSelected)) return;
        PendingChoice = null;
        pending.IsResolved = true;
        pending.Status = "已执行";
        pending.Completion.TrySetResult(true);
        SaveActiveConversation();
    }

    [RelayCommand]
    private void CancelPendingChoice()
    {
        if (PendingChoice is not { } pending) return;
        PendingChoice = null;
        pending.IsResolved = true;
        pending.Status = "已取消";
        pending.Completion.TrySetResult(false);
        SaveActiveConversation();
    }

    /// <summary>放弃预览，不生成任何云端草稿；卡片保留在对话里作为历史。</summary>
    [RelayCommand]
    private void CancelPendingDraft(AiPendingDraft? pending)
    {
        if (pending == null || pending.IsResolved) return;
        if (ReferenceEquals(PendingDraft, pending)) PendingDraft = null;
        pending.IsResolved = true;
        pending.Status = "已取消";
        SaveActiveConversation();
    }

    /// <summary>用户确认预览后，才把 IR 映射成停用草稿并打开现有场景编辑器；历史草稿也允许重开。</summary>
    [RelayCommand]
    private async Task OpenPendingDraftAsync(AiPendingDraft? pending)
    {
        if (pending == null || pending.HasErrors || pending.IsOpening || pending.Ir is not { } ir) return;
        if (SceneDraftOpener == null)
        {
            pending.Status = "当前界面未接入场景编辑器。";
            return;
        }

        pending.IsOpening = true;
        pending.Status = "正在生成云端草稿…";
        try
        {
            var (ok, message) = await SceneDraftOpener(ir, CancellationToken.None);
            if (ok)
            {
                if (ReferenceEquals(PendingDraft, pending)) PendingDraft = null;
                pending.IsResolved = true;
                pending.Status = "已打开编辑器（未保存）";
                AddAssistantMessage(message);
                _history.Add(new AiMessage("assistant", message));
                TrimHistory();
            }
            else
            {
                pending.Status = message;
            }
        }
        catch (Exception ex)
        {
            pending.Status = "生成草稿失败：" + ex.Message;
        }
        finally
        {
            pending.IsOpening = false;
            SaveActiveConversation();
        }
    }

    private void AttachWriteCard(AiPendingWrite card) => AttachCard(message => message.WriteCard = card);

    private void AttachChoiceCard(AiPendingChoice card) => AttachCard(message => message.ChoiceCard = card);

    private void AttachDraftCard(AiPendingDraft card) => AttachCard(message => message.DraftCard = card);

    /// <summary>卡片挂到当前助手消息上；没有宿主时单独补一条消息，保证它一定出现在对话流里。</summary>
    private void AttachCard(Action<ChatMessageVm> attach)
    {
        if (_currentCardHost is { } host)
        {
            attach(host);
            return;
        }

        var message = new ChatMessageVm { IsUser = false };
        attach(message);
        AddMessage(message);
    }

    private void AddMessage(ChatMessageVm message)
    {
        Messages.Add(message);
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(CanRegenerate));
    }

    private void AddAssistantMessage(string text) =>
        AddMessage(new ChatMessageVm { IsUser = false, Text = text });

    private void TrimHistory()
    {
        while (_history.Count > MaxHistoryMessages) _history.RemoveAt(0);
    }

    /// <summary>
    /// 拼装上下文：历史超出预算时，先把会被截断的旧消息压缩成摘要再重试，避免整段丢失。
    /// </summary>
    private async Task<AiContext> BuildContextAsync(AiMode mode, string knowledgeText,
        AiHomeSnapshot? home, IReadOnlyList<AiDeviceRef> selected, CancellationToken cancellationToken)
    {
        var contextLength = (int)ParseDouble(ContextLengthText, 8192, 1024, 131072);
        var maxTokens = (int)ParseDouble(MaxOutputTokensText, 1024, 64, 32768);
        var record = ActiveConversation?.Record;

        AiContextInput Input(string summary) => new()
        {
            Mode = mode,
            ContextLength = contextLength,
            MaxTokens = maxTokens,
            KnowledgeText = knowledgeText,
            Home = home,
            SelectedDevices = selected,
            History = _history,
            Summary = summary,
        };

        var context = AiContextBuilder.Build(Input(record?.Summary ?? ""));
        for (var attempt = 0; attempt < 2 && context.DroppedMessages > 0 && record != null; attempt++)
        {
            var dropped = Math.Min(context.DroppedMessages, _history.Count);
            if (dropped <= 0) break;

            var summary = await SummarizeHistoryAsync(
                BuildDigest(_history.Take(dropped), record.Summary), cancellationToken);
            if (string.IsNullOrWhiteSpace(summary)) break;

            record.Summary = summary;
            record.SummaryCovered = AdvanceCovered(record, dropped);
            RebuildHistoryFromRecord(record);
            SaveActiveConversation();

            context = AiContextBuilder.Build(Input(summary));
        }

        return context;
    }

    /// <summary>让模型把一段较早对话压成要点；失败时返回 null，继续用原截断结果。</summary>
    private async Task<string?> SummarizeHistoryAsync(string digest, CancellationToken cancellationToken)
    {
        if (SelectedProvider == null || string.IsNullOrWhiteSpace(digest)) return null;

        try
        {
            var response = await _chat.ChatOnceAsync(SelectedProvider, new AiRequest
            {
                Model = SelectedProvider.ModelId,
                SystemPrompt =
                    "你是对话压缩器。把给定的较早对话压缩成要点，保留：用户目标与约束、已确认的事实、" +
                    "已给出的结论、型号与购买渠道链接、未完成事项。不要新增内容，不要回答问题，不要寒暄；" +
                    "控制在 400 字以内。",
                Messages = [new AiMessage("user", digest)],
                Temperature = 0.2,
                MaxTokens = 512,
            }, cancellationToken);

            return response.Text.Trim();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 压缩失败不阻断本轮对话，退回原来的截断行为
            return null;
        }
    }

    private static string BuildDigest(IEnumerable<AiMessage> messages, string? previousSummary)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            sb.AppendLine("已有摘要：");
            sb.AppendLine(previousSummary.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("新增的较早对话：");
        foreach (var message in messages)
            sb.AppendLine((message.Role == "user" ? "用户：" : "助手：") + message.Content.Trim());

        var text = sb.ToString();
        return text.Length > 12000 ? text[..12000] : text;
    }

    /// <summary>把「_history 里被丢弃的消息数」换算成 Messages 中已覆盖到的下标。</summary>
    private static int AdvanceCovered(AiConversationRecord record, int droppedHistoryCount)
    {
        var covered = Math.Clamp(record.SummaryCovered, 0, record.Messages.Count);
        var seen = 0;
        for (var i = covered; i < record.Messages.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(record.Messages[i].Text)) continue;
            seen++;
            if (seen >= droppedHistoryCount) return i + 1;
        }

        return record.Messages.Count;
    }

    /// <summary>用会话记录重建上下文，跳过已被摘要覆盖的前缀。</summary>
    private void RebuildHistoryFromRecord(AiConversationRecord record)
    {
        _history.Clear();
        var skip = Math.Clamp(record.SummaryCovered, 0, record.Messages.Count);
        foreach (var message in record.Messages.Skip(skip))
        {
            if (!string.IsNullOrWhiteSpace(message.Text))
                _history.Add(new AiMessage(message.IsUser ? "user" : "assistant", message.Text));
        }

        TrimHistory();
    }

    [RelayCommand]
    private void SetMode(string? index)
    {
        if (int.TryParse(index, out var value)) ModeIndex = Math.Clamp(value, 0, 2);
    }

    // ===== 知识库 B =====

    private void ReloadKbB()
    {
        KbBDocumentCount = _kbB.LoadManifest().Documents.Count;
    }

    /// <summary>更改知识库 B 的保存目录：立即写入 ai.json，后续导入都落到这里。</summary>
    public void SetKbBFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            Directory.CreateDirectory(folder);
            _kbBRoot = Path.GetFullPath(folder);
        }
        catch (Exception ex)
        {
            KbBStatus = "无法使用该文件夹：" + ex.Message;
            return;
        }

        _kbB = new KnowledgeBaseB(_kbBRoot);
        ReloadKbB();
        OnPropertyChanged(nameof(KbBRoot));
        KbBStatus = "保存位置已改为 " + _kbBRoot;

        var settings = AiSettingsStore.Load();
        settings.KbBRoot = _kbBRoot;
        AiSettingsStore.Save(settings);
    }

    public async Task ImportKbBArchiveAsync(string zipPath)
    {
        KbBStatus = "正在导入…";
        try
        {
            var token = AiSecretStore.Get(MineruSecretId);
            var progress = new Progress<string>(text => KbBStatus = text);
            var result = await _kbB.ImportArchiveAsync(zipPath, token, progress);
            ReloadKbB();
            KbBStatus = result.Added > 0
                ? $"已导入 {result.Added} 条"
                : result.Errors.Count > 0
                    ? "导入失败：" + string.Join("；", result.Errors)
                    : "没有新文档（内容重复或格式不支持）";
        }
        catch (Exception ex)
        {
            KbBStatus = "导入失败：" + ex.Message;
        }
    }

    public async Task ExportKbBArchiveAsync(string zipPath)
    {
        KbBStatus = "正在导出…";
        try
        {
            var count = await Task.Run(() => _kbB.ExportArchive(zipPath));
            KbBStatus = $"已导出 {count} 条到 {zipPath}";
        }
        catch (Exception ex)
        {
            KbBStatus = "导出失败：" + ex.Message;
        }
    }
}
