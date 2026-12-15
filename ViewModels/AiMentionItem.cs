// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using MIWIHomeDeck.Services.Ai;

namespace MIWIHomeDeck.ViewModels;

/// <summary>@ 弹层的一行：房间标题或设备行，键盘上下移动时只停在设备行。</summary>
public sealed partial class AiMentionItem : ObservableObject
{
    public string HeaderText { get; private init; } = "";
    public AiDeviceRef? Device { get; private init; }

    public bool IsHeader => Device is null;
    public bool IsSelectable => Device is not null;
    public string Name => Device?.Name ?? HeaderText;
    public string MetaText => Device?.MetaText ?? "";
    public bool IsOnline => Device?.IsOnline ?? false;

    [ObservableProperty] private bool _isActive;

    public static AiMentionItem Header(string room) =>
        new() { HeaderText = string.IsNullOrWhiteSpace(room) ? "未分配房间" : room };

    public static AiMentionItem Note(string text) => new() { HeaderText = text };

    public static AiMentionItem ForDevice(AiDeviceRef device) => new() { Device = device };
}
