// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 知识库 A 的 embedding 客户端：默认复用已配置的硅基流动 Key 和 bge-m3。
/// 没有 Key、断网或接口失败时由调用方降级为关键词检索，这里绝不落盘密钥。
/// </summary>
internal static class AiEmbeddingClient
{
    public const string DefaultModel = "BAAI/bge-m3";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static long _disabledUntilTicks;

    /// <summary>连续失败后短暂停用，避免每轮对话都等待超时。</summary>
    public static bool IsTemporarilyDisabled =>
        Interlocked.Read(ref _disabledUntilTicks) > DateTime.UtcNow.Ticks;

    public static void DisableFor(TimeSpan span) =>
        Interlocked.Exchange(ref _disabledUntilTicks, DateTime.UtcNow.Add(span).Ticks);

    /// <summary>找已保存 Key 的硅基流动配置；没有则返回 false，调用方直接走关键词。</summary>
    public static bool TryResolve(out string baseUrl, out string apiKey)
    {
        baseUrl = "";
        apiKey = "";
        try
        {
            var settings = AiSettingsStore.Load();
            var provider = settings.Providers.FirstOrDefault(p =>
                p.BaseUrl.Contains("siliconflow", StringComparison.OrdinalIgnoreCase));
            if (provider == null) return false;

            var key = AiSecretStore.Get(provider.Id);
            if (string.IsNullOrWhiteSpace(key)) return false;

            var url = provider.BaseUrl.Trim().TrimEnd('/');
            if (url.Length == 0) return false;

            baseUrl = url;
            apiKey = key;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<float[][]> EmbedAsync(string baseUrl, string apiKey, string model,
        IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) return [];

        var payload = JsonSerializer.Serialize(new
        {
            model,
            input = inputs,
            encoding_format = "float",
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/embeddings");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"embedding 接口返回 {(int)response.StatusCode}");

        var data = JsonNode.Parse(body)?["data"]?.AsArray()
                   ?? throw new InvalidOperationException("embedding 返回缺少 data");
        if (data.Count != inputs.Count)
            throw new InvalidOperationException("embedding 返回数量与输入不一致");

        var vectors = new float[inputs.Count][];
        for (var i = 0; i < data.Count; i++)
        {
            var item = data[i];
            var index = item?["index"]?.GetValue<int>() ?? i;
            if (index < 0 || index >= vectors.Length)
                throw new InvalidOperationException("embedding 返回的 index 越界");

            var array = item?["embedding"]?.AsArray()
                        ?? throw new InvalidOperationException("embedding 返回缺少向量");
            var vector = new float[array.Count];
            for (var j = 0; j < array.Count; j++) vector[j] = array[j]!.GetValue<float>();
            vectors[index] = vector;
        }

        if (vectors.Any(v => v == null || v.Length == 0))
            throw new InvalidOperationException("embedding 返回了空向量");
        return vectors;
    }
}
