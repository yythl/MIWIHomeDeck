// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Services.Ai.Tools;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>一次流式更新的内容：文本增量 / 工具调用提示 / 本轮最终响应。</summary>
public sealed record AiChatUpdate(string DeltaText, string? ToolNote, AiResponse? Final);

/// <summary>
/// 对话入口：界面只跟这里打交道。装配 Provider，负责「文本流 + 只读工具循环」：
/// 模型每轮可以调用只读工具，结果回传后再继续，直到给出最终文本或轮次用尽。
/// 写操作暂不下发给模型，等预览确认 UI 做好后再开放。
/// </summary>
public sealed class AiChatService
{
    private const int MaxToolRounds = 8;

    /// <summary>轮次用尽后允许软刷新的次数：压缩旧工具结果再续 8 轮。</summary>
    private const int MaxToolRefreshes = 2;

    /// <summary>已有本地执行器的只读工具；未接入的不下发给模型，避免它拿到「尚未接入」后乱猜。</summary>
    private static readonly HashSet<string> ImplementedReadTools = new(StringComparer.Ordinal)
    {
        "device.read", "scene.read", "kbB.search", "web.fetch", "channel.search",
    };

    /// <summary>设计模式的一次性调用：不开工具、流式关闭，只要模型返回完整 JSON。</summary>
    public async Task<AiResponse> ChatOnceAsync(AiProviderConfig? config, AiRequest request,
        CancellationToken cancellationToken)
    {
        if (config == null)
            throw new AiNotConnectedException("还没有可用的模型，请先在「设置」中添加并选择一个模型。");

        return await AiProviderFactory.Create(config).ChatAsync(request, cancellationToken);
    }

    public async IAsyncEnumerable<AiChatUpdate> StreamAsync(
        AiProviderConfig? config,
        AiRequest request,
        AiMode mode,
        Func<AiToolCall, CancellationToken, Task<string>> executeTool,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool includeTools = true)
    {
        if (config == null)
            throw new AiNotConnectedException("还没有可用的模型，请先在「设置」中添加并选择一个模型。");

        var provider = AiProviderFactory.Create(config);
        var messages = request.Messages.ToList();
        // 写工具目前只开放控制模式的单设备开关；场景运行等先不下发，避免无确认执行。
        var tools = includeTools
            ? AiToolRegistry.ForMode(mode)
                .Where(t => (t.Kind == AiToolKind.Read && ImplementedReadTools.Contains(t.Name)) ||
                            (mode == AiMode.Control && (t.Name == "device.setPower" || t.Name == "speaker.command")))
                .Select(t => new AiToolSchema(t.Name, t.Description, t.JsonSchema))
                .ToList()
            : new List<AiToolSchema>();

        var round = 0;
        var refreshes = 0;
        while (true)
        {
            if (round >= MaxToolRounds)
            {
                // 轮次用尽：压缩早先的工具结果，刷新轮次预算继续查；最多刷新 2 次
                if (refreshes >= MaxToolRefreshes) break;
                refreshes++;
                messages = CompactToolResults(messages);
                round = 0;
            }

            round++;
            var current = new AiRequest
            {
                Model = request.Model,
                SystemPrompt = request.SystemPrompt,
                Messages = messages,
                Tools = tools.Count > 0 ? tools : null,
                Temperature = request.Temperature,
                MaxTokens = request.MaxTokens,
                JsonMode = request.JsonMode,
            };

            AiResponse? turn = null;
            await foreach (var update in provider.StreamAsync(current, cancellationToken))
            {
                switch (update)
                {
                    case AiTextDelta delta:
                        yield return new AiChatUpdate(delta.Text, null, null);
                        break;
                    case AiTurnDone done:
                        turn = done.Response;
                        break;
                }
            }
            if (turn == null) yield break;

            if (turn.ToolCalls.Count == 0)
            {
                // 推理型模型可能把额度全用在思考上，导致没有正文；给用户明确提示
                if (string.IsNullOrWhiteSpace(turn.Text) && turn.FinishReason == "length")
                {
                    yield return new AiChatUpdate("", null, new AiResponse
                    {
                        Text = "模型输出被截断，没有留下正文，请重试或更换模型。",
                        FinishReason = "length",
                    });
                    yield break;
                }

                yield return new AiChatUpdate("", null, turn);
                yield break;
            }

            messages.Add(new AiMessage("assistant", turn.Text)
            {
                ToolCalls = turn.ToolCalls,
                ReasoningContent = turn.ReasoningContent,
            });
            foreach (var call in turn.ToolCalls)
            {
                var decision = AiToolRegistry.Check(call.Name, mode);
                string result;
                if (!decision.Allowed)
                {
                    result = "工具不可用：" + (decision.Reason ?? "未授权");
                }
                else
                {
                    try { result = await executeTool(call, cancellationToken); }
                    catch (Exception ex) { result = "工具执行失败：" + ex.Message; }
                }

                messages.Add(new AiMessage("tool", result) { ToolCallId = call.Id });
                yield return new AiChatUpdate("", $"已调用 {call.Name}", null);
            }
        }

        // 轮次用尽后再给模型一次不带工具的收尾机会，避免用户只拿到中止提示
        var closing = new AiRequest
        {
            Model = request.Model,
            SystemPrompt = request.SystemPrompt,
            Messages = messages,
            Tools = null,
            Temperature = request.Temperature,
            MaxTokens = request.MaxTokens,
            JsonMode = request.JsonMode,
        };

        AiResponse? closingTurn = null;
        await foreach (var update in provider.StreamAsync(closing, cancellationToken))
        {
            switch (update)
            {
                case AiTextDelta delta:
                    yield return new AiChatUpdate(delta.Text, null, null);
                    break;
                case AiTurnDone done:
                    closingTurn = done.Response;
                    break;
            }
        }

        if (closingTurn != null && !string.IsNullOrWhiteSpace(closingTurn.Text))
        {
            yield return new AiChatUpdate("", null, closingTurn);
            yield break;
        }

        yield return new AiChatUpdate("", null, new AiResponse
        {
            Text = "工具调用轮次过多，已停止。",
            FinishReason = "tool_limit",
        });
    }

    /// <summary>
    /// 软刷新前压缩工具结果：保留角色和 tool_call_id，只截短正文，
    /// 让对话序列仍然合法，同时给后续轮次腾出上下文空间。
    /// </summary>
    private static List<AiMessage> CompactToolResults(List<AiMessage> messages)
    {
        var toolIndexes = Enumerable.Range(0, messages.Count)
            .Where(i => messages[i].Role == "tool")
            .ToList();
        var keepFull = Math.Max(0, toolIndexes.Count - 3);

        var compacted = new List<AiMessage>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != "tool" || message.Content.Length <= 120) { compacted.Add(message); continue; }

            var limit = toolIndexes.IndexOf(i) >= keepFull ? 300 : 120;
            var head = message.Content[..Math.Min(limit, message.Content.Length)].ReplaceLineEndings(" ");
            compacted.Add(new AiMessage("tool", head + " …（较早工具结果已压缩）")
            {
                ToolCallId = message.ToolCallId,
            });
        }

        return compacted;
    }
}
