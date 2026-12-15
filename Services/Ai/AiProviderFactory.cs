// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>按协议创建 Provider；Anthropic 尚未实现，先给可读的未接入提示。</summary>
public static class AiProviderFactory
{
    public static IAiProvider Create(AiProviderConfig config) => config.Protocol switch
    {
        AiProtocol.Anthropic => new UnconnectedAiProvider("Anthropic"),
        _ => new OpenAiCompatibleProvider(config),
    };
}
