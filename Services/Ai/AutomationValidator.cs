// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using MIWIHomeDeck.Models.Ai;

namespace MIWIHomeDeck.Services.Ai;

public sealed record AiValidationError(string Code, string Message, string Path);

public sealed class AiValidationResult
{
    public List<AiValidationError> Errors { get; } = new();
    public bool IsValid => Errors.Count == 0;

    public void Add(string code, string message, string path) =>
        Errors.Add(new AiValidationError(code, message, path));
}

public sealed record AiSceneRef(string SceneId, string Name, bool IsAutomation);

public sealed class AiValidationContext
{
    public string HomeId { get; init; } = "";
    public IReadOnlyList<AiDeviceRef> Devices { get; init; } = Array.Empty<AiDeviceRef>();
    public IReadOnlyList<AiSceneRef> Scenes { get; init; } = Array.Empty<AiSceneRef>();
    public string? CurrentSceneId { get; init; }
    public int ExistingAutomationCount { get; init; }
    public bool CanWriteAutomation { get; init; } = true;
}

/// <summary>
/// V1–V13 校验：模型给出的 IR 先在本地过一遍，任何一条不过都不生成云端草稿。
/// 纯函数，不读界面也不联网，--ai-selftest 用固定夹具断言。
/// </summary>
public static class AutomationValidator
{
    private const int MaxWriteActions = 20;
    private const int MaxAutomationScenes = 500;

    public static AiValidationResult Validate(AutomationIr ir, AiValidationContext context)
    {
        var result = new AiValidationResult();

        // V1 Schema
        if (ir.Extra is { Count: > 0 })
            result.Add("V1", $"存在未支持字段：{string.Join(", ", ir.Extra.Keys)}", "$");
        if (!string.Equals(ir.Kind, "automation", StringComparison.Ordinal))
            result.Add("V1", "kind 必须是 automation", "kind");
        if (string.IsNullOrWhiteSpace(ir.Name))
            result.Add("V1", "名称不能为空", "name");
        if (ir.Enabled)
            result.Add("V1", "自动化草稿必须停用，保存后再由用户启用", "enabled");
        if (ir.Triggers.Count == 0)
            result.Add("V1", "至少需要一个触发条件", "triggers");
        if (ir.Actions.Count == 0)
            result.Add("V1", "至少需要一个动作", "actions");

        // V2 家庭
        if (!string.Equals(ir.HomeId, context.HomeId, StringComparison.Ordinal))
            result.Add("V2", "homeId 与当前家庭不一致", "homeId");

        // V13 共享家庭权限
        if (!context.CanWriteAutomation)
            result.Add("V13", "当前家庭没有创建自动化的权限", "$");

        // V10 名称重复
        if (!string.IsNullOrWhiteSpace(ir.Name) &&
            context.Scenes.Any(s => s.SceneId != context.CurrentSceneId &&
                                    string.Equals(s.Name.Trim(), ir.Name.Trim(), StringComparison.Ordinal)))
            result.Add("V10", $"已存在同名场景或自动化「{ir.Name}」", "name");

        // V11 数量预算
        var actionCount = ir.Actions.Count + (ir.ElseActions?.Count ?? 0);
        if (actionCount > MaxWriteActions)
            result.Add("V11", $"动作超过 {MaxWriteActions} 个", "actions");
        if (string.IsNullOrEmpty(context.CurrentSceneId) &&
            context.ExistingAutomationCount >= MaxAutomationScenes)
            result.Add("V11", $"当前家庭自动化已达到 {MaxAutomationScenes} 条上限", "$");

        // 触发
        for (var i = 0; i < ir.Triggers.Count; i++)
            ValidateTrigger(ir.Triggers[i], $"triggers[{i}]", context, result);

        // 条件（V7 只能是设备状态）
        for (var i = 0; i < ir.Conditions.Count; i++)
            ValidateCondition(ir.Conditions[i], $"conditions[{i}]", context, result);

        // 动作
        for (var i = 0; i < ir.Actions.Count; i++)
            ValidateAction(ir.Actions[i], $"actions[{i}]", context, result);
        if (ir.ElseActions is { Count: > 0 })
        {
            if (ir.Conditions.Count == 0)
                result.Add("V8", "否则分支必须配合状态条件使用", "elseActions");
            for (var i = 0; i < ir.ElseActions.Count; i++)
                ValidateAction(ir.ElseActions[i], $"elseActions[{i}]", context, result);
        }

        // V12 时间窗口
        if (ir.TimeWindow is { } window)
        {
            if (!IsCron7(window.From))
                result.Add("V12", "生效开始时间不是 7 段 cron", "timeWindow.from");
            if (!IsCron7(window.To))
                result.Add("V12", "生效结束时间不是 7 段 cron", "timeWindow.to");
            if (string.IsNullOrWhiteSpace(window.TimeZone))
                result.Add("V12", "生效时间窗口缺少时区", "timeWindow.timeZone");
        }

        return result;
    }

    private static void ValidateTrigger(AutomationTriggerIr trigger, string path, AiValidationContext context,
        AiValidationResult result)
    {
        // V6 触发白名单
        switch (trigger.Type)
        {
            case "timer":
                if (trigger.Hour is < 0 or > 23)
                    result.Add("V6", "小时必须在 0–23", path + ".hour");
                if (trigger.Minute is < 0 or > 59)
                    result.Add("V6", "分钟必须在 0–59", path + ".minute");
                if (trigger.Dow is < 0 or > 9)
                    result.Add("V6", "重复规则不在支持范围", path + ".dow");
                return;
            case "deviceState":
            case "deviceEvent":
                break;
            default:
                result.Add("V6", $"不支持的触发类型：{trigger.Type}", path + ".type");
                return;
        }

        var device = FindDevice(trigger.Did, context, path, "V3", result);
        if (device == null) return;

        if (trigger.Type == "deviceState")
        {
            if (string.IsNullOrWhiteSpace(trigger.Capability))
            {
                result.Add("V4", "deviceState 缺少 capability", path + ".capability");
                return;
            }
            if (!AiCapabilityMap.IsKnown(trigger.Capability))
            {
                result.Add("V4", $"不支持的能力：{trigger.Capability}", path + ".capability");
                return;
            }
            ValidateOperatorAndValue(trigger.Capability, trigger.Operator, trigger.Value, path, result);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(trigger.Event))
                result.Add("V4", "deviceEvent 缺少 event", path + ".event");
            if (trigger.Filters is { Count: > 0 })
            {
                for (var i = 0; i < trigger.Filters.Count; i++)
                {
                    var filter = trigger.Filters[i];
                    if (!AiCapabilityMap.IsKnown(filter.Capability))
                        result.Add("V4", $"事件筛选能力不支持：{filter.Capability}", $"{path}.filters[{i}].capability");
                }
            }
        }
    }

    private static void ValidateCondition(AutomationConditionIr condition, string path, AiValidationContext context,
        AiValidationResult result)
    {
        // V7 条件只能是设备状态
        var device = FindDevice(condition.Did, context, path, "V3", result);
        if (device == null) return;

        if (!AiCapabilityMap.IsKnown(condition.Capability))
        {
            result.Add("V7", $"状态条件能力不支持：{condition.Capability}", path + ".capability");
            return;
        }
        ValidateOperatorAndValue(condition.Capability, condition.Operator, condition.Value, path, result);
    }

    private static void ValidateAction(AutomationActionIr action, string path, AiValidationContext context,
        AiValidationResult result)
    {
        if (action.Type == "runScene")
        {
            if (string.IsNullOrWhiteSpace(action.SceneId))
            {
                result.Add("V9", "runScene 缺少 sceneId", path + ".sceneId");
                return;
            }
            if (string.Equals(action.SceneId, context.CurrentSceneId, StringComparison.Ordinal))
                result.Add("V9", "动作不能执行自身，避免自触发", path + ".sceneId");
            else if (context.Scenes.All(s => !string.Equals(s.SceneId, action.SceneId, StringComparison.Ordinal)))
                result.Add("V9", $"目标场景不存在：{action.SceneId}", path + ".sceneId");
            return;
        }

        if (action.Type != "deviceProperty")
        {
            result.Add("V1", $"不支持的动作类型：{action.Type}", path + ".type");
            return;
        }

        var device = FindDevice(action.Did, context, path, "V3", result);
        if (device == null) return;

        if (string.IsNullOrWhiteSpace(action.Capability) || !AiCapabilityMap.IsKnown(action.Capability))
        {
            result.Add("V4", $"动作能力不支持：{action.Capability}", path + ".capability");
            return;
        }
        var valueError = AiCapabilityMap.ValidateValue(action.Capability, action.Value);
        if (valueError != null)
            result.Add("V5", valueError, path + ".value");
    }

    private static AiDeviceRef? FindDevice(string? did, AiValidationContext context, string path, string code,
        AiValidationResult result)
    {
        if (string.IsNullOrWhiteSpace(did))
        {
            result.Add(code, "缺少设备 did", path + ".did");
            return null;
        }
        var device = context.Devices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
        if (device == null)
            result.Add(code, $"设备不在当前家庭：{did}", path + ".did");
        return device;
    }

    private static void ValidateOperatorAndValue(string capability, string? op, System.Text.Json.Nodes.JsonNode? value,
        string path, AiValidationResult result)
    {
        if (!AiCapabilityMap.IsKnownOperator(op))
        {
            result.Add("V5", $"不支持的比较方式：{op}", path + ".operator");
            return;
        }

        var error = AiCapabilityMap.IsNumericOperator(op)
            ? AiCapabilityMap.ValidateNumericValue(capability, op, value)
            : AiCapabilityMap.ValidateValue(capability, value);
        if (error != null) result.Add("V5", error, path + ".value");
    }

    private static bool IsCron7(string? cron)
    {
        if (string.IsNullOrWhiteSpace(cron)) return true;
        return cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 7;
    }
}
