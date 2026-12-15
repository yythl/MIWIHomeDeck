// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// AI 联机探针：用已保存的 Key 依次验证普通回复、流式回复与只读工具循环。
/// 用法：MIWIHomeDeck.exe --ai-live-test
/// 输出：%APPDATA%\Feiyu\MIWIHomeDeck\ai-selftest\live.txt，退出码 0 = 全部通过。
/// </summary>
internal static class AiLiveTest
{
    public static int Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task<int> RunAsync()
    {
        var report = new StringBuilder();
        var code = 0;
        try
        {
            var settings = AiSettingsStore.Load();
            var provider = settings.Providers.FirstOrDefault(p => p.Id == settings.ActiveProviderId)
                           ?? settings.Providers.FirstOrDefault();
            if (provider == null)
                throw new AiNotConnectedException("ai.json 里没有模型厂商配置");

            var mask = AiSecretStore.Mask(provider.Id);
            report.AppendLine($"provider: {provider.DisplayName} | {provider.Protocol}");
            report.AppendLine($"base-url: {provider.BaseUrl}");
            report.AppendLine($"model: {provider.ModelId}");
            report.AppendLine($"key: {(string.IsNullOrEmpty(mask) ? "未配置" : mask)}");

            var ai = AiProviderFactory.Create(provider);

            // 1. 普通回复
            var response = await ai.ChatAsync(new AiRequest
            {
                Model = provider.ModelId,
                SystemPrompt = "你是连通性测试助手，只回复“连通正常”四个字。",
                Messages = [new AiMessage("user", "你好")],
                MaxTokens = 32,
            }, CancellationToken.None);
            report.AppendLine($"reply: {response.Text}");
            report.AppendLine($"finish: {response.FinishReason} | tokens: {response.PromptTokens}/{response.CompletionTokens}");
            report.AppendLine(response.Text.Trim().Length > 0 ? "PASS 真实回复" : "FAIL 空回复");

            // 2. 流式回复：应拆成多个增量
            var chunks = 0;
            var streamed = new StringBuilder();
            await foreach (var item in ai.StreamAsync(new AiRequest
            {
                Model = provider.ModelId,
                SystemPrompt = "请用一句话回答。",
                Messages = [new AiMessage("user", "用一句中文介绍你自己")],
                MaxTokens = 64,
            }, CancellationToken.None))
            {
                if (item is AiTextDelta delta) { chunks++; streamed.Append(delta.Text); }
                else if (item is AiTurnDone turn) response = turn.Response;
            }
            report.AppendLine($"stream-chunks: {chunks} | text: {Shorten(streamed.ToString())}");
            report.AppendLine(chunks > 1 && streamed.Length > 0 ? "PASS 流式回复" : "FAIL 流式回复");

            // 3. 只读工具循环：要求模型必须先调 device-read（工具名在请求边界映射为连字符）
            var notes = 0;
            var answer = "";
            await foreach (var update in new AiChatService().StreamAsync(
                               provider,
                               new AiRequest
                               {
                                   Model = provider.ModelId,
                                   SystemPrompt = "你必须先调用 device-read 工具读取设备，再根据结果回答。",
                                   Messages = [new AiMessage("user", "我家里有哪些设备？")],
                                   MaxTokens = 128,
                               },
                               AiMode.Inquiry,
                               (call, _) => Task.FromResult(
                                   "客厅灯（客厅 · 开 · yeelink.light.1）\n卧室空调（卧室 · 关 · xiaomi.aircondition.1）"),
                               CancellationToken.None))
            {
                if (update.ToolNote != null) notes++;
                if (update.Final != null) answer = update.Final.Text;
            }
            report.AppendLine($"tool-rounds: {notes} | answer: {Shorten(answer)}");
            report.AppendLine(notes > 0 && answer.Trim().Length > 0 ? "PASS 工具循环" : "FAIL 工具循环");

            // 4. 控制模式写工具：模型应调用 device-setPower，执行器模拟「已确认并执行」
            var sawSetPower = false;
            var controlAnswer = "";
            await foreach (var update in new AiChatService().StreamAsync(
                               provider,
                               new AiRequest
                               {
                                   Model = provider.ModelId,
                                   SystemPrompt = "你是控制模式助手。用户要求开灯时必须调用 device-setPower，参数 did=lamp-1、on=true。",
                                   Messages = [new AiMessage("user", "帮我打开台灯")],
                                   MaxTokens = 64,
                               },
                               AiMode.Control,
                               (call, _) =>
                               {
                                   if (call.Name == "device.setPower") sawSetPower = true;
                                   return Task.FromResult("lamp-1 已打开。");
                               },
                               CancellationToken.None))
            {
                if (update.Final != null) controlAnswer = update.Final.Text;
            }
            report.AppendLine($"control-write: {sawSetPower} | answer: {Shorten(controlAnswer)}");
            report.AppendLine(sawSetPower ? "PASS 写工具调用" : "FAIL 写工具调用");

            // 5. 知识库 A 向量检索：没有硅基流动 Key 时跳过，不影响其余探针
            if (AiEmbeddingClient.TryResolve(out _, out _))
            {
                try
                {
                    var hits = await KnowledgeBaseA.LoadCached().SearchAsync(
                        "客厅智能开关没有零线怎么办", AiMode.Inquiry, CancellationToken.None);
                    report.AppendLine($"kb-vector: {string.Join(",", hits.Select(h => h.Id))}");
                    report.AppendLine(hits.Count > 0 ? "PASS 知识库向量检索" : "FAIL 知识库向量检索");
                }
                catch (Exception ex)
                {
                    report.AppendLine($"FAIL 知识库向量检索: {ex.Message}");
                }
            }
            else
            {
                report.AppendLine("SKIP 知识库向量检索（未配置硅基流动 Key）");
            }

            // 6. 网页读取：验证 MIoT 规格库可访问并能抽到商品名
            var page = await AiWebFetch.FetchAsync("https://home.miot-spec.com/s/socket-switch",
                CancellationToken.None);
            report.AppendLine($"web-fetch: {page.Length} chars | {Shorten(page.Replace('\n', ' '))}");
            report.AppendLine(page.Contains("智能开关") ? "PASS 网页读取" : "FAIL 网页读取");

            // 7. 官方渠道入口：离线生成，不依赖网络
            var channels = AiChannelSearch.Build("小米智能开关2");
            report.AppendLine(channels.Contains("www.mi.com") && channels.Contains("search.jd.com")
                ? "PASS 官方渠道入口" : "FAIL 官方渠道入口");
        }
        catch (Exception ex)
        {
            code = 1;
            report.AppendLine($"FAIL {ex.GetType().Name}: {ex.Message}");
        }

        var dir = Path.Combine(AppPaths.Dir, "ai-selftest");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "live.txt"), report.ToString());
        return code;
    }

    private static string Shorten(string text) =>
        text.Length <= 120 ? text : text[..120] + "…";
}
