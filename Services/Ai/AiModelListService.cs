// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>拉取 OpenAI 兼容厂商的可用模型（GET {baseUrl}/models）。</summary>
public static class AiModelListService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<List<string>> FetchAsync(string baseUrl, string apiKey, CancellationToken ct = default)
    {
        var url = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("请先填写 Base URL");
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("请先保存 API Key");

        using var request = new HttpRequestMessage(HttpMethod.Get, url + "/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"拉取失败（HTTP {(int)response.StatusCode}）：{Shorten(body)}");

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("返回格式不是 OpenAI 模型列表");

            return data.EnumerateArray()
                .Select(item => item.TryGetProperty("id", out var id) ? id.GetString() : null)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("返回内容不是 JSON：" + Shorten(body));
        }
    }

    private static string Shorten(string text) =>
        text.Length <= 200 ? text : text[..200] + "…";
}
