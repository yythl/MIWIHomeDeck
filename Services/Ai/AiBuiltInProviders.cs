// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 内置模型厂商预设：统一走 OpenAI Chat Completions 兼容协议。
/// Base URL、模型与文档链接都可在设置页继续修改。
/// </summary>
public static class AiBuiltInProviders
{
    public static IReadOnlyList<AiProviderConfig> CreateAll() =>
    [
        Create("硅基流动", "https://api.siliconflow.cn/v1", "deepseek-ai/DeepSeek-V4-Flash",
            "https://cloud.siliconflow.cn/i/tyNkWQeb"),
        Create("Kimi", "https://api.moonshot.cn/v1", "kimi-latest",
            "https://platform.kimi.com/docs/get-api-key"),
        Create("DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat",
            "https://api-docs.deepseek.com/zh-cn/"),
        Create("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash",
            "https://aistudio.google.com/docs/get-started?hl=zh-cn"),
        Create("MiniMax", "https://api.minimax.chat/v1", "MiniMax-M2",
            "https://platform.minimax.cn/docs/guides/models-intro"),
        Create("OpenAI（ChatGPT）", "https://api.openai.com/v1", "gpt-4o-mini",
            "https://developers.openai.com/api/reference/overview?translationFallback=zh-Hans"),
    ];

    /// <summary>旧配置升级：按 Base URL 去重补齐缺少的内置厂商，只执行一次。</summary>
    public static bool Ensure(AiSettings settings)
    {
        if (settings.Version >= 2) return false;

        foreach (var provider in CreateAll())
        {
            if (settings.Providers.Any(p => SameBaseUrl(p.BaseUrl, provider.BaseUrl))) continue;
            settings.Providers.Add(provider);
        }

        settings.Version = 2;
        return true;
    }

    private static bool SameBaseUrl(string left, string right) =>
        string.Equals((left ?? "").Trim().TrimEnd('/'), (right ?? "").Trim().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static AiProviderConfig Create(string name, string baseUrl, string modelId, string docsUrl) => new()
    {
        DisplayName = name,
        Protocol = AiProtocol.OpenAiCompatible,
        BaseUrl = baseUrl,
        ModelId = modelId,
        DocsUrl = docsUrl,
    };
}
