// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MIWIHomeDeck.Models.Ai;

/// <summary>对话历史文件根节点：带版本号，后续结构变化时可以迁移。</summary>
public sealed class AiConversationFile
{
    public int Version { get; set; } = 1;
    public List<AiConversationRecord> Conversations { get; set; } = new();
}

/// <summary>一次会话：标题、更新时间和消息列表，卡片随消息一起保存。</summary>
public sealed class AiConversationRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "新对话";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public List<AiMessageRecord> Messages { get; set; } = new();

    /// <summary>较早对话的压缩摘要，用于长会话续接上下文。</summary>
    public string Summary { get; set; } = "";

    /// <summary>Messages 中前多少条已包含在 Summary 里，发给模型时不再重复。</summary>
    public int SummaryCovered { get; set; }
}

/// <summary>一条消息：文本气泡 + 可选的卡片快照（确认、多选、草稿预览）。</summary>
public sealed class AiMessageRecord
{
    public bool IsUser { get; set; }
    public string Text { get; set; } = "";
    public AiCardRecord? Card { get; set; }
}

/// <summary>卡片的历史快照：展示文本、最终状态与草稿 IR；IR 用于历史草稿再次打开编辑器。</summary>
public sealed class AiCardRecord
{
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Lines { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public string Status { get; set; } = "";
    public bool IsResolved { get; set; }

    /// <summary>仅草稿卡使用；设备仍按 did 在打开时实时解析，不在这里存设备快照。</summary>
    public AutomationIr? Ir { get; set; }
}
