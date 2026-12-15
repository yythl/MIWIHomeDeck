// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MIWIHomeDeck.Models.Ai;

/// <summary>
/// 模型唯一被允许输出的自动化中间表示（IR）。
/// 只出现语义能力名，不出现 siid / piid / 云端报文；映射到米家报文由 SceneMapper 负责。
/// </summary>
public sealed class AutomationIr
{
    public string Kind { get; set; } = "automation";
    public string Name { get; set; } = "";
    public string HomeId { get; set; } = "";
    public bool Enabled { get; set; }

    public List<AutomationTriggerIr> Triggers { get; set; } = new();
    public List<AutomationConditionIr> Conditions { get; set; } = new();
    public List<AutomationActionIr> Actions { get; set; } = new();
    public List<AutomationActionIr>? ElseActions { get; set; }
    public AutomationTimeWindowIr? TimeWindow { get; set; }

    /// <summary>IR 里不允许出现未映射字段，校验时发现即拒绝。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class AutomationTriggerIr
{
    /// <summary>timer / deviceState / deviceEvent。</summary>
    public string Type { get; set; } = "";

    public int? Hour { get; set; }
    public int? Minute { get; set; }
    /// <summary>0=每天，8=工作日，9=周末，1–7=周一至周日。</summary>
    public int? Dow { get; set; }

    public string? Did { get; set; }
    public string? Capability { get; set; }
    /// <summary>eq / ne / gt / lt / between。</summary>
    public string? Operator { get; set; }
    public JsonNode? Value { get; set; }

    /// <summary>设备事件名（语义名，如 button-click）。</summary>
    public string? Event { get; set; }
    public List<AutomationEventFilterIr>? Filters { get; set; }
}

public sealed class AutomationConditionIr
{
    public string Did { get; set; } = "";
    public string Capability { get; set; } = "";
    public string Operator { get; set; } = "eq";
    public JsonNode? Value { get; set; }
}

public sealed class AutomationActionIr
{
    /// <summary>deviceProperty / runScene。</summary>
    public string Type { get; set; } = "";
    public string? Did { get; set; }
    public string? Capability { get; set; }
    public JsonNode? Value { get; set; }
    public string? SceneId { get; set; }
}

public sealed class AutomationEventFilterIr
{
    public string Capability { get; set; } = "";
    public JsonNode? Value { get; set; }
}

public sealed class AutomationTimeWindowIr
{
    /// <summary>7 段 cron：秒 分 时 日 月 周 年；为空表示不限。</summary>
    public string? From { get; set; }
    public string? To { get; set; }
    public string? TimeZone { get; set; }
}
