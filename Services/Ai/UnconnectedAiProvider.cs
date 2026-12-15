// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 未接入模型时的占位实现：所有调用都直接抛出提示，不创建 HttpClient、不发任何网络请求。
/// 批次 8 接入真实厂商后，由 AiProviderFactory 换成对应实现。
/// </summary>
public sealed class UnconnectedAiProvider(string protocolName) : IAiProvider
{
    public AiCapabilities Capabilities { get; } = new()
    {
        SupportsTools = false,
        JsonMode = false,
        Streaming = false,
        MaxContext = 0,
    };

    private static string Message => "当前版本尚未接入模型厂商，无法生成回复。请先在「设置」中保存模型配置，接入能力会在后续版本开放。";

    public Task<AiResponse> ChatAsync(AiRequest request, CancellationToken cancellationToken) =>
        Task.FromException<AiResponse>(new AiNotConnectedException(Message));

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        throw new AiNotConnectedException(Message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    public Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<AiModelInfo>>(
            new AiNotConnectedException($"{protocolName}：本版本不拉取模型列表。"));
}
