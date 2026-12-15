// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using MIWIHomeDeck.Models.Ai;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 从模型回复里提取 AutomationIr：优先整段 JSON，其次截取首个 { 到末个 }，
/// 兼容模型偶尔套的 Markdown 代码围栏。解析失败只返回错误文本，不生成草稿。
/// </summary>
public static class AutomationIrParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static bool TryParse(string? text, out AutomationIr ir, out string error)
    {
        ir = new AutomationIr();
        error = "";

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "模型返回为空";
            return false;
        }

        var json = ExtractJson(text);
        if (json == null)
        {
            error = "回复里没有 JSON 对象";
            return false;
        }

        AutomationIr? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<AutomationIr>(json, Options);
        }
        catch (JsonException ex)
        {
            error = "JSON 解析失败：" + ex.Message;
            return false;
        }

        if (parsed == null)
        {
            error = "JSON 内容为空";
            return false;
        }

        parsed.Triggers ??= new List<AutomationTriggerIr>();
        parsed.Conditions ??= new List<AutomationConditionIr>();
        parsed.Actions ??= new List<AutomationActionIr>();
        ir = parsed;
        return true;
    }

    private static string? ExtractJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }
}
