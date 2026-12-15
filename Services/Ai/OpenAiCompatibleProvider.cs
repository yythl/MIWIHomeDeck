// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>OpenAI Chat Completions 兼容厂商（硅基流动、DeepSeek、OpenAI 等）。</summary>
public sealed class OpenAiCompatibleProvider(AiProviderConfig config) : IAiProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    public AiCapabilities Capabilities { get; } = new()
    {
        SupportsTools = true,
        JsonMode = true,
        Streaming = true,
        MaxContext = 0,
    };

    public async Task<AiResponse> ChatAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var payload = BuildPayload(request, stream: false);
        var body = await PostAsync("chat/completions", payload, cancellationToken);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("模型没有返回任何回复");

        var choice = choices[0];
        var message = choice.GetProperty("message");
        var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? ""
            : "";
        var reasoning = message.TryGetProperty("reasoning_content", out var reasoningNode) &&
                        reasoningNode.ValueKind == JsonValueKind.String
            ? reasoningNode.GetString() ?? ""
            : "";

        var calls = new List<AiToolCall>();
        if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in toolCalls.EnumerateArray())
            {
                if (!item.TryGetProperty("function", out var function)) continue;
                calls.Add(new AiToolCall(
                    function.TryGetProperty("name", out var name) ? FromWireName(name.GetString() ?? "") : "",
                    function.TryGetProperty("arguments", out var args) ? args.GetString() ?? "{}" : "{}",
                    item.TryGetProperty("id", out var id) ? id.GetString() ?? "" : ""));
            }
        }

        var prompt = 0;
        var completion = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            prompt = usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0;
            completion = usage.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : 0;
        }

        var finishReason = choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String
            ? finish.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(text) && calls.Count == 0 && finishReason == "length")
            throw new InvalidOperationException(
                "模型输出被截断，没有留下回答，请重试或更换模型。");

        return new AiResponse
        {
            Text = text,
            ToolCalls = calls,
            FinishReason = finishReason,
            PromptTokens = prompt,
            CompletionTokens = completion,
            ReasoningContent = reasoning,
        };
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var payload = BuildPayload(request, stream: true);
        using var response = await SendAsync("chat/completions", payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(FriendlyError(response.StatusCode, body));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new SortedDictionary<int, ToolCallAccumulator>();
        var finish = "";
        var promptTokens = 0;
        var completionTokens = 0;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;

            JsonDocument? chunk = null;
            try { chunk = JsonDocument.Parse(data); } catch { continue; }
            using (chunk)
            {
                var root = chunk.RootElement;
                if (root.TryGetProperty("usage", out var usage))
                {
                    promptTokens = usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : promptTokens;
                    completionTokens = usage.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : completionTokens;
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;

                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                    finish = reason.GetString() ?? "";
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;

                if (delta.TryGetProperty("reasoning_content", out var reasoningDelta) &&
                    reasoningDelta.ValueKind == JsonValueKind.String)
                {
                    reasoning.Append(reasoningDelta.GetString());
                }

                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var piece = content.GetString() ?? "";
                    if (piece.Length > 0)
                    {
                        text.Append(piece);
                        yield return new AiTextDelta(piece);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var toolDeltas) && toolDeltas.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in toolDeltas.EnumerateArray())
                    {
                        var index = item.TryGetProperty("index", out var idx) && idx.ValueKind == JsonValueKind.Number
                            ? idx.GetInt32()
                            : 0;
                        if (!calls.TryGetValue(index, out var acc))
                            calls[index] = acc = new ToolCallAccumulator();
                        if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                            acc.Id = id.GetString() ?? acc.Id;
                        if (!item.TryGetProperty("function", out var function)) continue;
                        if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                            acc.Name += name.GetString();
                        if (function.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                            acc.Arguments.Append(args.GetString());
                    }
                }
            }
        }

        yield return new AiTurnDone(new AiResponse
        {
            Text = text.ToString(),
            ToolCalls = calls.Values.Select(a => new AiToolCall(FromWireName(a.Name), a.Arguments.ToString(), a.Id)).ToList(),
            FinishReason = finish,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            ReasoningContent = reasoning.ToString(),
        });
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
    }

    public async Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var ids = await AiModelListService.FetchAsync(config.BaseUrl, RequireKey(), cancellationToken);
        return ids.Select(id => new AiModelInfo(id, id)).ToList();
    }

    private JsonObject BuildPayload(AiRequest request, bool stream)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt });
        foreach (var message in request.Messages)
        {
            if (message.Role == "assistant" && message.ToolCalls is { Count: > 0 })
            {
                var calls = new JsonArray();
                foreach (var call in message.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = string.IsNullOrEmpty(call.Id) ? "call_" + Guid.NewGuid().ToString("N") : call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = ToWireName(call.Name), ["arguments"] = call.ArgumentsJson },
                    });
                }
                var assistant = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = message.Content,
                    ["tool_calls"] = calls,
                };
                // DeepSeek 思考模式下带工具调用时，必须把上一轮思维链一并回传，否则 400。
                if (!string.IsNullOrEmpty(message.ReasoningContent))
                    assistant["reasoning_content"] = message.ReasoningContent;
                messages.Add(assistant);
            }
            else if (message.Role == "tool")
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = message.ToolCallId ?? "",
                    ["content"] = message.Content,
                });
            }
            else
            {
                messages.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content });
            }
        }

        var payload = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["temperature"] = request.Temperature,
            ["stream"] = stream,
        };

        if (request.JsonMode)
            payload["response_format"] = new JsonObject { ["type"] = "json_object" };

        if (request.Tools is { Count: > 0 })
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                JsonNode? parameters = null;
                try { parameters = JsonNode.Parse(tool.JsonSchema); } catch { }
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = ToWireName(tool.Name),
                        ["description"] = tool.Description,
                        ["parameters"] = parameters ?? new JsonObject { ["type"] = "object" },
                    },
                });
            }
            payload["tools"] = tools;
        }

        return payload;
    }

    private Task<string> PostAsync(string path, JsonObject payload, CancellationToken cancellationToken) =>
        SendAndReadAsync(path, payload, cancellationToken);

    private async Task<string> SendAndReadAsync(string path, JsonObject payload, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(path, payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(FriendlyError(response.StatusCode, body));
        return body;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, JsonObject payload, CancellationToken cancellationToken)
    {
        var url = (config.BaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(url))
            throw new AiNotConnectedException("请先在设置里填写 Base URL。");

        var request = new HttpRequestMessage(HttpMethod.Post, url + "/" + path)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RequireKey());
        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private string RequireKey()
    {
        var key = AiSecretStore.Get(config.Id);
        if (string.IsNullOrWhiteSpace(key))
            throw new AiNotConnectedException("请先在设置里保存 API Key。");
        return key;
    }

    // DeepSeek 等厂商要求 function name 只含字母、数字和连字符。
    // 内部工具名沿用 device.read 这种点号写法，仅在请求/响应边界做映射。
    internal static string ToWireName(string name) => name.Replace('.', '-');

    internal static string FromWireName(string name) => name.Replace('-', '.');

    private static string FriendlyError(HttpStatusCode status, string body)
    {
        var detail = body.Length <= 300 ? body : body[..300] + "…";
        return (int)status switch
        {
            401 or 403 => "API Key 无效或没有权限：" + detail,
            429 => "请求过于频繁或额度不足：" + detail,
            _ => $"请求失败（HTTP {(int)status}）：{detail}",
        };
    }
}
