// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using MIWIHomeDeck.Controls;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Models.Ai;
using MIWIHomeDeck.Services.Ai.Tools;
using MIWIHomeDeck.ViewModels;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// AI 助手离线自检：不联网、不登录，只验证纯函数与内嵌资源。
/// 用法：MIWIHomeDeck.exe --ai-selftest
/// 输出：%APPDATA%\Feiyu\MIWIHomeDeck\ai-selftest\summary.txt，退出码 0 = 全通过。
/// </summary>
internal static class AiSelfTest
{
    public static int Run()
    {
        var report = new StringBuilder();
        var failures = 0;

        void Check(string name, bool pass, string note = "")
        {
            report.Append(pass ? "PASS " : "FAIL ").Append(name);
            if (!string.IsNullOrEmpty(note)) report.Append(" · ").Append(note);
            report.AppendLine();
            if (!pass) failures++;
        }

        var home = new AiHomeSnapshot
        {
            HomeId = "home-1",
            HomeName = "我的家",
            Devices =
            [
                new AiDeviceRef("home-1", "did-lamp", "客厅灯", "客厅", true, "yeelink.light.1", "light"),
                new AiDeviceRef("home-1", "did-ac", "卧室空调", "卧室", true, "xiaomi.aircondition.1", "aircondition"),
                new AiDeviceRef("home-1", "did-plug", "阳台插座", "阳台", false, "cuco.plug.1", "plug"),
            ],
        };

        // @ 过滤
        Check("mention-empty", AiMentionFilter.Filter(home.Devices, "").Count == 3);
        Check("mention-name", AiMentionFilter.Filter(home.Devices, "客厅灯").SingleOrDefault()?.Did == "did-lamp");
        Check("mention-room", AiMentionFilter.Filter(home.Devices, "卧室").All(d => d.RoomText == "卧室"));
        Check("mention-none", AiMentionFilter.Filter(home.Devices, "不存在").Count == 0);

        // 发送前校验：跨家庭 / 离线 / 正常
        var otherHome = new AiDeviceRef("home-2", "did-other", "别人家的灯", "客厅", true, "yeelink.light.1", "light");
        Check("guard-cross-home", AiDeviceGuard.Validate([otherHome], home)?.Contains("不属于当前家庭") == true);
        Check("guard-offline", AiDeviceGuard.Validate([home.Devices[2]], home)?.Contains("离线") == true);
        Check("guard-ok", AiDeviceGuard.Validate([home.Devices[0]], home) == null);
        Check("guard-empty", AiDeviceGuard.Validate([], home) == null);

        // 上下文预算：历史从旧到新丢弃，最新一条必须保留
        var history = Enumerable.Range(0, 20)
            .Select(i => new AiMessage(i % 2 == 0 ? "user" : "assistant", new string('测', 400)))
            .ToList();
        var context = AiContextBuilder.Build(new AiContextInput
        {
            Mode = AiMode.Inquiry,
            ContextLength = 2048,
            MaxTokens = 512,
            KnowledgeText = "测试知识",
            Home = home,
            SelectedDevices = [home.Devices[0]],
            History = history,
        });
        Check("context-trim", context.Messages.Count > 0 && context.Messages.Count < history.Count,
            $"kept={context.Messages.Count}, dropped={context.DroppedMessages}");
        Check("context-keep-last", ReferenceEquals(context.Messages[^1], history[^1]));
        Check("context-prompt", context.SystemPrompt.Contains("问询模式") && context.SystemPrompt.Contains("客厅灯"));
        Check("context-models", context.SystemPrompt.Contains("设备型号概览"));
        var summaryContext = AiContextBuilder.Build(new AiContextInput
        {
            Mode = AiMode.Inquiry,
            ContextLength = 2048,
            MaxTokens = 512,
            KnowledgeText = "测试知识",
            Home = home,
            History = [],
            Summary = "用户要买燃气报警器，已确认气源是天然气。",
        });
        Check("context-summary", summaryContext.SystemPrompt.Contains("较早对话摘要") &&
                                 summaryContext.SystemPrompt.Contains("燃气报警器"));
        Check("context-estimate", AiContextBuilder.EstimateTokens("客厅灯") > AiContextBuilder.EstimateTokens("abc"));

        // 知识库 A：schema v2，规则常驻 + 四领域条目检索
        var kb = KnowledgeBaseA.LoadCached();
        Check("kb-load", kb.LoadError == null, kb.LoadError ?? "");
        Check("kb-schema", kb.SchemaVersion == 2 && !string.IsNullOrWhiteSpace(kb.KbVersion));
        Check("kb-inquiry", kb.BuildPromptText(AiMode.Inquiry).Contains("只做只读查询"));
        Check("kb-control", kb.BuildPromptText(AiMode.Control).Contains("写操作"));
        Check("kb-redline", kb.BuildPromptText(AiMode.Inquiry).Contains("持证电工"));
        Check("kb-selection", kb.BuildPromptText(AiMode.Inquiry).Contains("原位替换"));
        Check("kb-web", kb.BuildPromptText(AiMode.Inquiry).Contains("web-fetch"));
        Check("kb-purchase", kb.BuildPromptText(AiMode.Inquiry).Contains("买得到") &&
                             kb.BuildPromptText(AiMode.Inquiry).Contains("稳定") &&
                             kb.BuildPromptText(AiMode.Inquiry).Contains("满足需求"));
        Check("kb-channels", kb.BuildPromptText(AiMode.Inquiry).Contains("小米商城") &&
                             kb.BuildPromptText(AiMode.Inquiry).Contains("小米有品") &&
                             kb.BuildPromptText(AiMode.Inquiry).Contains("官方旗舰店"));
        Check("kb-channel-tool", kb.BuildPromptText(AiMode.Inquiry).Contains("channel-search"));
        Check("kb-size", kb.Entries.Count >= 100, $"entries={kb.Entries.Count}");
        var kbDomains = kb.Entries.GroupBy(e => e.Domain).ToDictionary(g => g.Key, g => g.Count());
        Check("kb-domains", new[] { "electrical", "soft", "install", "xiaomi" }
                .All(d => kbDomains.TryGetValue(d, out var n) && n >= 20),
            string.Join(",", kbDomains.Select(p => $"{p.Key}={p.Value}")));
        Check("kb-source", kb.Entries.All(e => e.Source.Length > 0 && e.LastVerified.Length > 0));
        Check("kb-search-electrical",
            kb.SearchEntries("智能开关 零线", AiMode.Inquiry, 3).Any(e => e.Id == "ele-neutral-switch"));
        Check("kb-search-soft",
            kb.SearchEntries("窗帘盒 尺寸", AiMode.Inquiry, 3).Any(e => e.Id == "soft-curtain-box"));
        Check("kb-search-install",
            kb.SearchEntries("配网失败", AiMode.Inquiry, 3).Any(e => e.Id == "ins-pairing-fail"));
        Check("kb-search-xiaomi",
            kb.SearchEntries("门锁 远程开锁", AiMode.Inquiry, 3).Any(e => e.Id == "xiaomi-lock"));
        Check("kb-search-empty", kb.SearchEntries("今天天气怎么样", AiMode.Inquiry, 3).Count == 0);
        Check("kb-xiaoai", kb.BuildPromptText(AiMode.Control).Contains("小爱") &&
                          kb.BuildPromptText(AiMode.Design).Contains("小爱"));

        // 只读工具雏形
        Check("read-online", AiReadTools.ListDevices(home, onlineOnly: true).All(d => d.IsOnline));
        Check("read-room", AiReadTools.ListDevices(home, "卧室").All(d => d.RoomText == "卧室"));
        Check("read-summary", AiReadTools.RoomSummary(home).Contains("当前家庭"));
        Check("read-models", AiReadTools.ModelSummary(home).Contains("yeelink.light.1"));
        var busyHome = new AiHomeSnapshot
        {
            HomeId = "home-1",
            HomeName = "我的家",
            Devices = Enumerable.Range(0, 25)
                .Select(i => new AiDeviceRef("home-1", $"did-m{i}", $"设备{i}", "客厅", true, $"vendor.device.{i}", "light"))
                .Append(new AiDeviceRef("home-1", "did-gw", "中枢网关", "书房", true, "xiaomi.gateway.hub1", "gateway"))
                .ToList(),
        };
        Check("read-model-gateway", AiReadTools.ModelSummary(busyHome).Contains("xiaomi.gateway.hub1"));
        var pageHtml = AiWebFetch.HtmlToText(
            "<p>标题</p><img alt=\"正泰 Z5 三位智能开关\"><script>alert(1)</script>");
        Check("web-html", pageHtml.Contains("正泰 Z5 三位智能开关") && !pageHtml.Contains("alert(1)"));
        Check("web-private", AiWebFetch.IsPrivateHost("127.0.0.1") &&
                             AiWebFetch.IsPrivateHost("192.168.1.10") &&
                             !AiWebFetch.IsPrivateHost("home.miot-spec.com"));
        var channels = AiChannelSearch.Build("小米智能开关2");
        Check("channel-links", channels.Contains("www.mi.com") && channels.Contains("youpin.mi.com") &&
                               channels.Contains("tmall.com") && channels.Contains("search.jd.com"));
        Check("channel-no-price", !channels.Contains("¥"));
        Check("md-url", MarkdownView.TryMatchUrl("看看 https://www.mi.com/shop，谢谢", 3, out var mdUrl, out _) &&
                        mdUrl == "https://www.mi.com/shop");
        Check("md-url-cn", MarkdownView.TryMatchUrl("链接https://www.mi.com/shop）", 2, out var mdUrl2, out _) &&
                           mdUrl2 == "https://www.mi.com/shop");

        // 工具权限矩阵：由代码强制，不依赖模型
        Check("tools-unique", AiToolRegistry.All.Select(t => t.Name).Distinct().Count() == AiToolRegistry.All.Count);
        Check("perm-control-power", AiToolRegistry.IsAllowed("device.setPower", AiMode.Control));
        Check("perm-control-run", AiToolRegistry.IsAllowed("scene.run", AiMode.Control));
        Check("perm-control-speaker", AiToolRegistry.IsAllowed("speaker.command", AiMode.Control));
        Check("perm-design-no-speaker", !AiToolRegistry.IsAllowed("speaker.command", AiMode.Design));
        Check("perm-inquiry-web", AiToolRegistry.IsAllowed("web.fetch", AiMode.Inquiry));
        Check("perm-control-no-web", !AiToolRegistry.IsAllowed("web.fetch", AiMode.Control));
        Check("perm-inquiry-channel", AiToolRegistry.IsAllowed("channel.search", AiMode.Inquiry));
        Check("perm-control-no-channel", !AiToolRegistry.IsAllowed("channel.search", AiMode.Control));
        Check("wire-tool-name", OpenAiCompatibleProvider.ToWireName("device.setPower") == "device-setPower" &&
                                OpenAiCompatibleProvider.FromWireName("device-setPower") == "device.setPower");
        Check("perm-control-no-design", !AiToolRegistry.IsAllowed("scene.createDraft", AiMode.Control));
        Check("perm-design-draft", AiToolRegistry.IsAllowed("scene.createDraft", AiMode.Design));
        Check("perm-design-no-run", !AiToolRegistry.IsAllowed("scene.run", AiMode.Design));
        Check("perm-inquiry-read", AiToolRegistry.IsAllowed("device.read", AiMode.Inquiry));
        Check("perm-inquiry-no-write",
            !AiToolRegistry.IsAllowed("device.setPower", AiMode.Inquiry) &&
            !AiToolRegistry.IsAllowed("device.set", AiMode.Inquiry));
        Check("perm-dev-hidden", !AiToolRegistry.ForMode(AiMode.Control).Any(t => t.Kind == AiToolKind.Dev));
        Check("perm-dev-denied",
            !AiToolRegistry.Check("probe.run", AiMode.Control).Allowed &&
            AiToolRegistry.Check("probe.run", AiMode.Control, developerMode: true).Allowed);
        Check("perm-unknown", !AiToolRegistry.Check("not.a.tool", AiMode.Control).Allowed);

        // 写操作必须确认；门锁类再二次确认
        var lampDecision = AiToolRegistry.Check("device.setPower", AiMode.Control, home.Devices[0]);
        Check("write-confirm", lampDecision.Allowed && lampDecision.RequiresConfirmation && !lampDecision.RequiresSecondConfirm);
        var lockDevice = new AiDeviceRef("home-1", "did-lock", "门口门锁", "玄关", true, "loock.lock.1", "lock");
        var lockDecision = AiToolRegistry.Check("device.setPower", AiMode.Control, lockDevice);
        Check("high-risk", lockDecision.Allowed && lockDecision.IsHighRisk && lockDecision.RequiresSecondConfirm);
        Check("budget", AiToolRegistry.MaxWriteActionsPerRequest == 20 && AiToolRegistry.MaxDraftActionsPerRequest == 5);

        // 审计脱敏：日志里不能出现明文密钥
        Check("audit-redact", AiAuditLog.Redact("key=sk-abc12345 Bearer token123") == "key=*** ***");
        Check("audit-path", AiAuditLog.PathFor(new DateTime(2026, 12, 14)).EndsWith("202612.jsonl"));

        // 自动化 IR 校验 V1–V13：固定夹具，不依赖模型
        var validationContext = new AiValidationContext
        {
            HomeId = "home-1",
            Devices = home.Devices,
            Scenes = [new AiSceneRef("scene-1", "回家", false)],
            ExistingAutomationCount = 1,
        };

        AutomationIr ValidIr() => new()
        {
            Kind = "automation",
            Name = "客厅灯每天七点打开",
            HomeId = "home-1",
            Enabled = false,
            Triggers = [new AutomationTriggerIr { Type = "timer", Hour = 19, Minute = 0, Dow = 0 }],
            Actions =
            [
                new AutomationActionIr
                {
                    Type = "deviceProperty", Did = "did-lamp", Capability = "power", Value = JsonValue.Create(true),
                },
            ],
        };

        string Codes(AutomationIr ir, AiValidationContext? context = null) =>
            string.Join(",", AutomationValidator.Validate(ir, context ?? validationContext)
                .Errors.Select(e => e.Code).Distinct());

        Check("ir-valid", Codes(ValidIr()) == "");

        var unknownField = ValidIr();
        unknownField.Extra = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["siid"] = System.Text.Json.JsonDocument.Parse("2").RootElement,
        };
        Check("ir-V1-unknown-field", Codes(unknownField).Contains("V1"));

        var wrongHome = ValidIr();
        wrongHome.HomeId = "home-2";
        Check("ir-V2-home", Codes(wrongHome).Contains("V2"));

        var unknownDid = ValidIr();
        unknownDid.Actions[0].Did = "did-missing";
        Check("ir-V3-did", Codes(unknownDid).Contains("V3"));

        var unknownCapability = ValidIr();
        unknownCapability.Actions[0].Capability = "explode";
        Check("ir-V4-capability", Codes(unknownCapability).Contains("V4"));

        var badValue = ValidIr();
        badValue.Actions[0].Capability = "brightness";
        badValue.Actions[0].Value = JsonValue.Create(200);
        Check("ir-V5-value", Codes(badValue).Contains("V5"));

        var badTrigger = ValidIr();
        badTrigger.Triggers[0].Type = "webhook";
        Check("ir-V6-trigger", Codes(badTrigger).Contains("V6"));

        var badCondition = ValidIr();
        badCondition.Conditions.Add(new AutomationConditionIr
        {
            Did = "did-lamp", Capability = "explode", Value = JsonValue.Create(true),
        });
        Check("ir-V7-condition", Codes(badCondition).Contains("V7"));

        var elseWithoutCondition = ValidIr();
        elseWithoutCondition.ElseActions =
        [
            new AutomationActionIr { Type = "runScene", SceneId = "scene-1" },
        ];
        Check("ir-V8-else", Codes(elseWithoutCondition).Contains("V8"));

        var selfRun = ValidIr();
        selfRun.Conditions.Add(new AutomationConditionIr
        {
            Did = "did-lamp", Capability = "power", Value = JsonValue.Create(true),
        });
        selfRun.ElseActions = [new AutomationActionIr { Type = "runScene", SceneId = "scene-1" }];
        var selfContext = new AiValidationContext
        {
            HomeId = "home-1",
            Devices = home.Devices,
            Scenes = [new AiSceneRef("scene-1", "回家", false)],
            CurrentSceneId = "scene-1",
            ExistingAutomationCount = 1,
        };
        Check("ir-V9-self", Codes(selfRun, selfContext).Contains("V9"));

        var duplicateName = ValidIr();
        duplicateName.Name = "回家";
        Check("ir-V10-name", Codes(duplicateName).Contains("V10"));

        var tooManyActions = ValidIr();
        for (var i = 0; i < 21; i++)
            tooManyActions.Actions.Add(new AutomationActionIr
            {
                Type = "deviceProperty", Did = "did-lamp", Capability = "power", Value = JsonValue.Create(true),
            });
        Check("ir-V11-budget", Codes(tooManyActions).Contains("V11"));

        var fullAutomations = new AiValidationContext
        {
            HomeId = "home-1",
            Devices = home.Devices,
            ExistingAutomationCount = 500,
        };
        Check("ir-V11-count", Codes(ValidIr(), fullAutomations).Contains("V11"));

        var badWindow = ValidIr();
        badWindow.TimeWindow = new AutomationTimeWindowIr { From = "bad", To = "0 0 22 * * * *", TimeZone = "" };
        Check("ir-V12-window", Codes(badWindow).Contains("V12"));

        var noPermission = new AiValidationContext
        {
            HomeId = "home-1",
            Devices = home.Devices,
            CanWriteAutomation = false,
        };
        Check("ir-V13-permission", Codes(ValidIr(), noPermission).Contains("V13"));

        // 映射器不需要联网：用不存在的设备时应在校验阶段直接拒绝，不产生草稿
        var mapper = new SceneMapper(
            new MijiaHome { Id = "home-1", Name = "我的家" },
            _ => null,
            _ => null,
            _ => Task.FromResult<DeviceSpec?>(null));
        var missingDeviceIr = ValidIr();
        missingDeviceIr.Actions[0].Did = "did-missing";
        var mapped = mapper.BuildDraftAsync(missingDeviceIr, validationContext).GetAwaiter().GetResult();
        Check("mapper-invalid-no-draft", mapped.Draft == null && !mapped.Validation.IsValid);

        // 知识库 B：导入去重、检索、manifest、导出
        var tempRoot = Path.Combine(Path.GetTempPath(), "miwi-ai-selftest-" + Guid.NewGuid().ToString("N"));
        var importDir = Path.Combine(tempRoot, "import");
        try
        {
            Directory.CreateDirectory(importDir);
            File.WriteAllText(Path.Combine(importDir, "客厅灯.md"),
                "---\ntitle: 客厅灯调试\ntags: 灯光, 调试\ndeviceModels: yeelink.light.1\n---\n客厅灯闪烁时先检查网关。");
            File.WriteAllText(Path.Combine(importDir, "copy.txt"), "客厅灯闪烁时先检查网关。");
            File.WriteAllText(Path.Combine(importDir, "ignore.rtf"), "不支持");

            var kbB = new KnowledgeBaseB(Path.Combine(tempRoot, "kb"));
            var imported = kbB.ImportFolderAsync(importDir, null).GetAwaiter().GetResult();
            Check("kbb-import-dedupe", imported.Added == 1 && imported.Errors.Count == 0,
                $"added={imported.Added}");
            Check("kbb-search", kbB.Search("网关").Count == 1);
            Check("kbb-manifest", kbB.LoadManifest().Documents.Count == 1);
            var zipPath = Path.Combine(tempRoot, "kb.zip");
            Check("kbb-export", kbB.ExportArchive(zipPath) == 1 && File.Exists(zipPath));
            var kbB2 = new KnowledgeBaseB(Path.Combine(tempRoot, "kb2"));
            var reimported = kbB2.ImportArchiveAsync(zipPath, null).GetAwaiter().GetResult();
            Check("kbb-import-archive", reimported.Added == 1 && reimported.Errors.Count == 0,
                $"added={reimported.Added}");

            // MinerU 结果包：从 zip 中取 full.md
            using (var resultZip = new MemoryStream())
            {
                using (var archive = new ZipArchive(resultZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var writer = new StreamWriter(archive.CreateEntry("full.md").Open(), new UTF8Encoding(false));
                    writer.Write("# 空调\n滤网每季度清洗一次。");
                }
                var mineruMarkdown = MineruClient.ReadFullMarkdown(resultZip.ToArray());
                Check("mineru-zip-markdown", mineruMarkdown.Contains("滤网"));
            }
        }
        catch (Exception ex)
        {
            Check("kbb-run", false, ex.Message);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        // 对话导出：纯文本构建，含角色、正文与草稿卡片摘要
        var exportMessages = new List<ChatMessageVm>
        {
            new() { IsUser = true, Text = "打开客厅主灯" },
            new() { IsUser = false, Text = "正在为你打开。" },
            new()
            {
                IsUser = false,
                DraftCard = new AiPendingDraft
                {
                    Name = "回家模式",
                    Lines = ["触发：每天 19:00", "动作：打开客厅主灯"],
                    Errors = [],
                },
            },
        };
        var markdown = AiAssistantVm.BuildConversationMarkdown("导出测试", exportMessages);
        Check("export-title", markdown.StartsWith("# 导出测试"));
        Check("export-roles", markdown.Contains("## 我") && markdown.Contains("## AI 助手"));
        Check("export-draft", markdown.Contains("> 自动化草稿：回家模式") && markdown.Contains("> 触发：每天 19:00"));

        var summary = report.ToString();
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "ai-selftest");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "summary.txt"), summary);
        }
        catch
        {
            // 落盘失败不影响退出码
        }

        Console.WriteLine(summary);
        return failures == 0 ? 0 : 1;
    }
}
