// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// IR 里的语义能力名：模型只说 power / brightness，这里负责校验并映射到 MIoT 属性短名。
/// 只覆盖常用可写能力，未知能力一律拒绝，避免模型编造。
/// </summary>
public static class AiCapabilityMap
{
    private static readonly Dictionary<string, string> PropertyNames = new(StringComparer.Ordinal)
    {
        ["power"] = "on",
        ["brightness"] = "brightness",
        ["color-temperature"] = "color-temperature",
        ["target-temperature"] = "target-temperature",
        ["mode"] = "mode",
        ["fan-level"] = "fan-level",
        ["position"] = "position",
    };

    public static bool TryGetPropertyName(string? capability, out string propertyName) =>
        PropertyNames.TryGetValue(capability ?? "", out propertyName!);

    public static bool IsKnown(string? capability) => PropertyNames.ContainsKey(capability ?? "");

    public static bool IsNumericOperator(string? op) => op is "gt" or "lt" or "between";

    public static bool IsKnownOperator(string? op) =>
        op is "eq" or "gt" or "lt" or "between";

    public static bool TryGetDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue json) return false;
        if (json.TryGetValue<double>(out value)) return true;
        if (json.TryGetValue<long>(out var l)) { value = l; return true; }
        if (json.TryGetValue<int>(out var i)) { value = i; return true; }
        return false;
    }

    public static string? ValidateValue(string? capability, JsonNode? value)
    {
        switch (capability)
        {
            case "power":
                return value is JsonValue b && b.TryGetValue<bool>(out _) ? null : "power 需要布尔值";
            case "brightness":
            case "fan-level":
            case "position":
                return InRange(value, 0, 100) ? null : $"{capability} 需要 0–100 的数值";
            case "color-temperature":
                return InRange(value, 1700, 6500) ? null : "色温需要 1700–6500 的数值";
            case "target-temperature":
                return InRange(value, 0, 50) ? null : "目标温度需要 0–50 的数值";
            case "mode":
                return value == null ? "mode 不能为空" : null;
            default:
                return "不支持的能力";
        }
    }

    /// <summary>数值比较允许 between 用 {min,max}，其余允许单个数值。</summary>
    public static string? ValidateNumericValue(string? capability, string? op, JsonNode? value)
    {
        if (op == "between")
        {
            if (value is not JsonObject obj ||
                !TryGetDouble(obj["min"], out var min) ||
                !TryGetDouble(obj["max"], out var max) || min > max)
                return "between 需要 {min,max} 且 min ≤ max";
            return ValidateValue(capability, JsonValue.Create(min)) ?? ValidateValue(capability, JsonValue.Create(max));
        }

        return TryGetDouble(value, out _) ? ValidateValue(capability, value) : $"{capability} 需要数值";
    }

    private static bool InRange(JsonNode? value, double min, double max) =>
        TryGetDouble(value, out var number) && number >= min && number <= max;

    public static string FormatNumber(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
