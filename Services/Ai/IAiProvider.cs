// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>一条对话消息：role 用 OpenAI 的 user / assistant / system / tool 命名。</summary>
public sealed record AiMessage(string Role, string Content)
{
    /// <summary>assistant 消息携带的工具调用；工具循环回传给厂商时必需。</summary>
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }

    /// <summary>role = tool 时对应的调用 ID。</summary>
    public string? ToolCallId { get; init; }

    /// <summary>思考模式返回的思维链；带工具调用时需原样回传，普通消息不回传。</summary>
    public string? ReasoningContent { get; init; }
}

/// <summary>暴露给模型的工具声明：参数用 JSON Schema 描述，执行权仍在本地工具注册表。</summary>
public sealed record AiToolSchema(string Name, string Description, string JsonSchema);

/// <summary>模型请求的工具调用结果。</summary>
public sealed record AiToolCall(string Name, string ArgumentsJson, string Id = "");

/// <summary>一次对话请求；字段按厂商无关方式描述，由各 Provider 自行映射。</summary>
public sealed class AiRequest
{
    public string Model { get; init; } = "";
    public string SystemPrompt { get; init; } = "";
    public IReadOnlyList<AiMessage> Messages { get; init; } = Array.Empty<AiMessage>();
    public IReadOnlyList<AiToolSchema>? Tools { get; init; }
    public double Temperature { get; init; } = 0.3;
    public int MaxTokens { get; init; } = 1024;
    public bool JsonMode { get; init; }
}

public sealed class AiResponse
{
    public string Text { get; init; } = "";
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = Array.Empty<AiToolCall>();
    public string FinishReason { get; init; } = "";
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }

    /// <summary>思考模式的思维链，不展示给用户，仅在工具循环回传。</summary>
    public string ReasoningContent { get; init; } = "";
}

/// <summary>流式事件：文本增量逐段上屏，一轮结束时带回完整响应（含工具调用）。</summary>
public abstract record AiStreamEvent;
public sealed record AiTextDelta(string Text) : AiStreamEvent;
public sealed record AiTurnDone(AiResponse Response) : AiStreamEvent;

public sealed class AiCapabilities
{
    public bool SupportsTools { get; init; }
    public bool JsonMode { get; init; }
    public bool Streaming { get; init; }
    public int MaxContext { get; init; }
}

public sealed record AiModelInfo(string Id, string DisplayName);

/// <summary>模型厂商抽象。实现内部自行管理 HTTP，本地 UI 不直接拼请求。</summary>
public interface IAiProvider
{
    AiCapabilities Capabilities { get; }

    Task<AiResponse> ChatAsync(AiRequest request, CancellationToken cancellationToken);

    IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(CancellationToken cancellationToken);
}

/// <summary>模型未接入或配置不全时抛出；消息可直接展示给用户。</summary>
public sealed class AiNotConnectedException(string message) : Exception(message);
