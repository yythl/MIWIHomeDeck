// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai.Tools;

public enum AiToolKind
{
    Read,
    Write,
    Dev,
}

/// <summary>暴露给模型的领域工具声明：模型只输出调用意图，执行权留在本地注册表。</summary>
public sealed record AiToolDefinition(
    string Name,
    string Description,
    string JsonSchema,
    AiToolKind Kind,
    IReadOnlyList<AiMode> Modes);

/// <summary>一次工具调用的权限结论。写操作一律要求预览确认，高风险设备再二次确认。</summary>
public sealed record AiToolDecision(
    bool Allowed,
    AiToolDefinition? Tool,
    string? Reason,
    bool RequiresConfirmation,
    bool RequiresSecondConfirm,
    bool IsHighRisk);

/// <summary>门锁、燃气、加热类设备：只按类别 / 型号 / 名称做保守匹配，交给用户二次确认。</summary>
public static class AiRiskPolicy
{
    private static readonly string[] Keywords =
    [
        "lock", "door", "gas", "heater", "heating", "thermostat", "waterheater",
        "门锁", "燃气", "加热", "取暖", "热水器",
    ];

    public static bool IsHighRisk(AiDeviceRef? device)
    {
        if (device == null) return false;
        var text = $"{device.CategoryName} {device.Model} {device.Name}".ToLowerInvariant();
        return Keywords.Any(text.Contains);
    }
}

/// <summary>
/// 三种模式的工具权限矩阵：由代码强制，提示词只负责说明。
/// 写操作由本地执行器先弹确认卡片，高风险设备再二次确认。
/// </summary>
public static class AiToolRegistry
{
    public const int MaxWriteActionsPerRequest = 20;
    public const int MaxDraftActionsPerRequest = 5;

    private const string NoArgsSchema = """{"type":"object","properties":{},"additionalProperties":false}""";
    private const string DeviceArgsSchema = """
        {"type":"object","properties":{"did":{"type":"string"},"room":{"type":"string"}},"required":["did"],"additionalProperties":false}
        """;
    private const string ReadDevicesSchema = """
        {"type":"object","properties":{"room":{"type":"string","description":"按房间名筛选"},"query":{"type":"string","description":"按设备名关键词筛选"}},"additionalProperties":false}
        """;
    private const string SetPowerSchema = """
        {"type":"object","properties":{"did":{"type":"string","description":"设备 did，优先使用 device-read 返回的值"},"name":{"type":"string","description":"设备或灯组的准确名称，did 未知时填写"},"on":{"type":"boolean","description":"true 打开，false 关闭"}},"required":["on"],"additionalProperties":false}
        """;
    private const string SearchSchema = """
        {"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}
        """;
    private const string SpeakerCommandSchema = """
        {"type":"object","properties":{"room":{"type":"string","description":"小爱所在房间，如客厅、主卧"},"text":{"type":"string","description":"要让小爱静默执行的语音指令，如：打开卧室空调"}},"required":["text"],"additionalProperties":false}
        """;
    private const string WebFetchSchema = """
        {"type":"object","properties":{"url":{"type":"string","description":"要读取的 http/https 网址"}},"required":["url"],"additionalProperties":false}
        """;
    private const string ChannelSearchSchema = """
        {"type":"object","properties":{"keyword":{"type":"string","description":"品牌+品类或型号，如：小米智能开关2、领普 Q3 三键、Aqara H1"}},"required":["keyword"],"additionalProperties":false}
        """;

    private static readonly AiMode[] AllModes = [AiMode.Control, AiMode.Design, AiMode.Inquiry];

    public static IReadOnlyList<AiToolDefinition> All { get; } =
    [
        new("device.read", "读取当前家庭设备清单，可按房间或名称关键词筛选；控制设备前先用它拿到 did", ReadDevicesSchema, AiToolKind.Read, AllModes),
        new("scene.read", "读取场景与自动化摘要", NoArgsSchema, AiToolKind.Read, AllModes),
        new("deviceSpec.read", "读取指定设备的规格与能力", DeviceArgsSchema, AiToolKind.Read, AllModes),
        new("device.setPower", "打开或关闭一台设备（控制模式）", SetPowerSchema, AiToolKind.Write, [AiMode.Control]),
        new("speaker.command", "向指定房间的小爱同学静默下发一条语音指令（控制模式）；优先直接控制设备，仅在设备没有直接通道或用户点名小爱时使用", SpeakerCommandSchema, AiToolKind.Write, [AiMode.Control]),
        new("web.fetch", "读取一个网页的正文（只读）；用户给出网址或要求检索商品/资料时先调用它", WebFetchSchema, AiToolKind.Read, [AiMode.Inquiry]),
        new("channel.search", "生成小米商城、小米有品、天猫/京东官方旗舰店的搜索入口；不返回价格，是否在售需打开确认", ChannelSearchSchema, AiToolKind.Read, [AiMode.Inquiry]),
        new("scene.run", "运行一个已有场景（控制模式）", DeviceArgsSchema, AiToolKind.Write, [AiMode.Control]),
        new("device.set", "设置单台设备参数（设计模式）", DeviceArgsSchema, AiToolKind.Write, [AiMode.Design]),
        new("scene.createDraft", "创建一个停用的自动化草稿", DeviceArgsSchema, AiToolKind.Write, [AiMode.Design]),
        new("scene.updateDraft", "修改一个自动化草稿", DeviceArgsSchema, AiToolKind.Write, [AiMode.Design]),
        new("scene.enable", "启用或停用一个已有自动化", DeviceArgsSchema, AiToolKind.Write, [AiMode.Design]),
        new("product.search", "检索 MIoT 产品资料（只读）", SearchSchema, AiToolKind.Read, [AiMode.Design, AiMode.Inquiry]),
        new("product.read", "读取指定型号的产品资料（只读）", SearchSchema, AiToolKind.Read, [AiMode.Design, AiMode.Inquiry]),
        new("kbB.search", "检索本地经验库 B（只读）", SearchSchema, AiToolKind.Read, [AiMode.Inquiry]),
        new("probe.run", "运行预定义探针（仅开发自检）", NoArgsSchema, AiToolKind.Dev, []),
    ];

    public static IReadOnlyList<AiToolDefinition> ForMode(AiMode mode) =>
        All.Where(t => t.Kind != AiToolKind.Dev && t.Modes.Contains(mode)).ToList();

    public static AiToolDefinition? Find(string name) =>
        All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    public static bool IsAllowed(string name, AiMode mode) => ForMode(mode).Any(t => t.Name == name);

    public static AiToolDecision Check(string name, AiMode mode, AiDeviceRef? target = null,
        bool developerMode = false)
    {
        var tool = Find(name);
        if (tool == null)
            return new AiToolDecision(false, null, $"未知工具：{name}", false, false, false);

        if (tool.Kind == AiToolKind.Dev)
        {
            return developerMode
                ? new AiToolDecision(true, tool, null, true, false, false)
                : new AiToolDecision(false, tool, "开发工具只能在自检模式使用", false, false, false);
        }

        if (!tool.Modes.Contains(mode))
            return new AiToolDecision(false, tool, $"当前模式不允许使用 {name}", false, false, false);

        var highRisk = tool.Kind == AiToolKind.Write && AiRiskPolicy.IsHighRisk(target);
        var write = tool.Kind == AiToolKind.Write;
        return new AiToolDecision(true, tool, null, write, highRisk, highRisk);
    }
}
