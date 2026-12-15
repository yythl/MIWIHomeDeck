// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// MinerU 文档解析：配置了 Token 走精准解析（≤200MB，支持批量），否则走免 Token 的轻量解析（≤10MB/20 页）。
/// 两条链路都是「申请上传链接 → PUT 上传 → 轮询 → 下载 Markdown」，结果都归一成 Markdown 文本。
/// </summary>
internal static class MineruClient
{
    private const string BaseUrl = "https://mineru.net";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(15);

    public static Task<string> ParseAsync(
        string path, string? token, IProgress<string>? progress, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(token)
            ? ParseByAgentAsync(path, progress, ct)
            : ParseByPreciseAsync(path, token.Trim(), progress, ct);

    /// <summary>精准解析：需要 Token，单文件走批量上传接口（一个文件也是一批）。</summary>
    private static async Task<string> ParseByPreciseAsync(
        string path, string token, IProgress<string>? progress, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var applyBody = JsonSerializer.Serialize(new
        {
            files = new[]
            {
                new { name, data_id = Guid.NewGuid().ToString("N"), is_ocr = true },
            },
            model_version = "vlm",
        });

        var apply = await PostJsonAsync("/api/v4/file-urls/batch", applyBody, token, ct);
        RequireOk(apply, "申请上传链接");
        var data = apply["data"] as JsonObject;
        var batchId = Str(data, "batch_id") ?? throw new InvalidOperationException("MinerU 未返回 batch_id");
        var uploadUrl = data?["file_urls"]?[0]?.GetValue<string>()
                        ?? throw new InvalidOperationException("MinerU 未返回上传链接");

        await UploadAsync(uploadUrl, path, ct);
        progress?.Report($"{name} 已上传，等待 MinerU 解析…");

        var deadline = DateTime.UtcNow + PollTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, ct);

            var poll = await GetJsonAsync($"/api/v4/extract-results/batch/{batchId}", token, ct);
            RequireOk(poll, "查询解析进度");
            var result = poll["data"]?["extract_result"] switch
            {
                JsonArray array => array.FirstOrDefault() as JsonObject,
                JsonObject single => single,
                _ => null,
            };
            var state = Str(result, "state") ?? "";

            switch (state)
            {
                case "done":
                    var zipUrl = Str(result, "full_zip_url")
                                 ?? throw new InvalidOperationException("MinerU 未返回解析结果");
                    var zipBytes = await Http.GetByteArrayAsync(zipUrl, ct);
                    return ReadFullMarkdown(zipBytes);
                case "failed":
                    throw new InvalidOperationException(
                        "MinerU 解析失败：" + (Str(result, "err_msg") ?? "未知原因"));
                default:
                    progress?.Report($"{name}：{StateText(state)}");
                    break;
            }
        }

        throw new TimeoutException("MinerU 解析超时（15 分钟）");
    }

    /// <summary>轻量解析：免 Token，单文件 ≤10MB、≤20 页，仅返回 Markdown。</summary>
    private static async Task<string> ParseByAgentAsync(
        string path, IProgress<string>? progress, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var applyBody = JsonSerializer.Serialize(new
        {
            file_name = name,
            language = "ch",
            enable_table = true,
            enable_formula = true,
            is_ocr = true,
        });

        var apply = await PostJsonAsync("/api/v1/agent/parse/file", applyBody, null, ct);
        RequireOk(apply, "提交解析任务");
        var data = apply["data"] as JsonObject;
        var taskId = Str(data, "task_id") ?? throw new InvalidOperationException("MinerU 未返回 task_id");
        var uploadUrl = Str(data, "file_url")
                        ?? throw new InvalidOperationException("MinerU 未返回上传链接");

        await UploadAsync(uploadUrl, path, ct);
        progress?.Report($"{name} 已上传，等待 MinerU 解析…");

        var deadline = DateTime.UtcNow + PollTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, ct);

            var poll = await GetJsonAsync($"/api/v1/agent/parse/{taskId}", null, ct);
            RequireOk(poll, "查询解析进度");
            data = poll["data"] as JsonObject;
            var state = Str(data, "state") ?? "";

            switch (state)
            {
                case "done":
                    var markdownUrl = Str(data, "markdown_url")
                                      ?? throw new InvalidOperationException("MinerU 未返回 Markdown 链接");
                    return await Http.GetStringAsync(markdownUrl, ct);
                case "failed":
                    throw new InvalidOperationException(
                        "MinerU 解析失败：" + (Str(data, "err_msg") ?? "未知原因"));
                default:
                    progress?.Report($"{name}：{StateText(state)}");
                    break;
            }
        }

        throw new TimeoutException("MinerU 解析超时（15 分钟）");
    }

    private static string StateText(string state) => state switch
    {
        "waiting-file" => "等待文件上传",
        "pending" => "排队中",
        "running" or "converting" => "正在解析",
        _ => "正在解析",
    };

    private static async Task<JsonObject> PostJsonAsync(
        string path, string json, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SendJsonAsync(request, ct);
    }

    private static async Task<JsonObject> GetJsonAsync(string path, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await SendJsonAsync(request, ct);
    }

    private static async Task<JsonObject> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await Http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("MinerU 请求过于频繁（IP 限频），请稍后再试");
            throw new InvalidOperationException($"MinerU 请求失败：HTTP {(int)response.StatusCode} {Truncate(text)}");
        }

        return JsonNode.Parse(text) as JsonObject
               ?? throw new InvalidOperationException("MinerU 返回了无法解析的响应");
    }

    private static async Task UploadAsync(string url, string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var content = new StreamContent(stream);
        using var response = await Http.PutAsync(url, content, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"上传文件失败：HTTP {(int)response.StatusCode}");
    }

    private static void RequireOk(JsonObject root, string action)
    {
        var code = root["code"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : -1;
        if (code != 0)
            throw new InvalidOperationException($"MinerU {action}失败：{Str(root, "msg") ?? "code=" + code}");
    }

    private static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Truncate(string text) =>
        text.Length <= 200 ? text : text[..200];

    /// <summary>从结果 zip 中取 full.md（目录层级不定，优先根目录）。</summary>
    internal static string ReadFullMarkdown(byte[] zipBytes)
    {
        using var stream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(e =>
                        e.FullName.Equals("full.md", StringComparison.OrdinalIgnoreCase))
                    ?? archive.Entries.FirstOrDefault(e =>
                        e.FullName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !e.FullName.Contains('/'))
                    ?? archive.Entries.FirstOrDefault(e =>
                        e.FullName.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        if (entry == null) throw new InvalidDataException("MinerU 结果中缺少 full.md");

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
