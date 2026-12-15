// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MIWIHomeDeck.Models;

/// <summary>模型厂商协议：当前只做配置预留，两种协议都不会真的发请求。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AiProtocol>))]
public enum AiProtocol
{
    /// <summary>OpenAI Chat Completions 兼容接口。</summary>
    OpenAiCompatible,
    /// <summary>Anthropic Messages 接口。</summary>
    Anthropic,
}

/// <summary>AI 联网方式：原生联网 / 借助应用工具 / 不联网。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AiWebMode>))]
public enum AiWebMode
{
    Native,
    AppTool,
    None,
}

/// <summary>AI 助手工作模式：控制 / 设计 / 问询。</summary>
public enum AiMode
{
    Control,
    Design,
    Inquiry,
}

/// <summary>ai.json 的落盘结构：只放非敏感配置，API Key 走 AiSecretStore 单独加密。</summary>
public sealed class AiSettings
{
    public int Version { get; set; } = 2;
    public List<AiProviderConfig> Providers { get; set; } = new();
    public string ActiveProviderId { get; set; } = "";
    public double Temperature { get; set; } = 0.3;
    public int MaxOutputTokens { get; set; } = 1024;
    public int ContextLength { get; set; } = 8192;
    public AiWebMode WebMode { get; set; } = AiWebMode.None;

    /// <summary>知识库 B 的保存目录；空字符串表示用默认目录。</summary>
    public string KbBRoot { get; set; } = "";
}

/// <summary>单个模型厂商配置：界面直接编辑这份对象，保存时整体落盘。</summary>
public partial class AiProviderConfig : ObservableObject
{
    [ObservableProperty] private string _id = Guid.NewGuid().ToString("N");
    [ObservableProperty] private string _displayName = "新模型";
    [ObservableProperty] private AiProtocol _protocol = AiProtocol.OpenAiCompatible;
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _modelId = "";
    [ObservableProperty] private string _docsUrl = "";
    [ObservableProperty] private bool _enabled = true;
}
