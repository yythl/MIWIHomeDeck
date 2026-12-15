// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Models.Ai;
using MIWIHomeDeck.Services;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// IR → 米家云端草稿的唯一出口：触发 / 条件 / 动作 / 否则 / 时间窗口都只在这里接触原始报文。
/// 生成的草稿强制停用（enable=false、enable_push=false），保存前仍走现有场景编辑器。
/// </summary>
public sealed class SceneMapper
{
    private readonly MijiaHome _home;
    private readonly Func<string, MijiaDevice?> _findDevice;
    private readonly Func<string, MijiaScene?> _findScene;
    private readonly Func<MijiaDevice, Task<DeviceSpec?>> _getSpec;

    public SceneMapper(
        MijiaHome home,
        Func<string, MijiaDevice?> findDevice,
        Func<string, MijiaScene?> findScene,
        Func<MijiaDevice, Task<DeviceSpec?>> getSpec)
    {
        _home = home;
        _findDevice = findDevice;
        _findScene = findScene;
        _getSpec = getSpec;
    }

    public async Task<(MijiaScene? Draft, AiValidationResult Validation)> BuildDraftAsync(
        AutomationIr ir, AiValidationContext context, CancellationToken cancellationToken = default)
    {
        var validation = AutomationValidator.Validate(ir, context);
        if (!validation.IsValid) return (null, validation);

        var scene = SceneDraftFactory.CreateBlank(_home, automation: true, ir.Name.Trim());
        scene.Enable = false;
        var raw = scene.Raw!;
        raw["enable"] = false;
        raw["enable_push"] = false;

        var specCache = new Dictionary<string, DeviceSpec?>(StringComparer.Ordinal);

        // 触发
        var triggers = new JsonArray();
        var order = 1;
        foreach (var trigger in ir.Triggers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (trigger.Type == "timer")
            {
                triggers.Add(SceneTriggerCatalog.BuildTimerNode(
                    trigger.Hour ?? 8, trigger.Minute ?? 0, trigger.Dow ?? 0, order));
                order++;
                continue;
            }

            var device = _findDevice(trigger.Did ?? "");
            if (device == null)
            {
                validation.Add("V3", $"设备不存在：{trigger.Did}", "triggers.did");
                continue;
            }
            var spec = await GetSpecAsync(device, specCache, cancellationToken);
            if (spec == null)
            {
                validation.Add("V4", $"无法读取设备规格：{device.Name}", "triggers.spec");
                continue;
            }

            if (trigger.Type == "deviceState")
            {
                var prop = ResolveProp(spec, trigger.Capability);
                if (prop == null)
                {
                    validation.Add("V4", $"设备没有能力：{trigger.Capability}", "triggers.capability");
                    continue;
                }
                triggers.Add(BuildStateNode(device, prop, trigger.Operator, trigger.Value, order));
            }
            else
            {
                var evt = ResolveEvent(spec, trigger.Event);
                if (evt == null)
                {
                    validation.Add("V4", $"设备没有事件：{trigger.Event}", "triggers.event");
                    continue;
                }

                var option = new TriggerOption
                {
                    Key = evt.Key,
                    Title = evt.Desc,
                    SubTitle = $"事件 · {evt.ServiceDesc}",
                    Axis = TriggerAxis.Event,
                    Siid = evt.Siid,
                    RefId = evt.Eiid,
                    Event = evt,
                };
                var groups = new List<TriggerArgGroup>();
                if (trigger.Filters != null)
                {
                    foreach (var filter in trigger.Filters)
                    {
                        var argProp = ResolveProp(spec, filter.Capability);
                        if (argProp == null) continue;
                        groups.Add(BuildArgGroup(argProp, ToClr(filter.Value)));
                    }
                }
                triggers.Add(SceneTriggerCatalog.BuildNode(device, option, groups, order));
            }
            order++;
        }
        raw["scene_trigger"] = new JsonObject { ["express"] = 1, ["triggers"] = triggers };

        // 条件
        var conditions = new JsonArray();
        order = 1;
        foreach (var condition in ir.Conditions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var device = _findDevice(condition.Did);
            if (device == null)
            {
                validation.Add("V3", $"设备不存在：{condition.Did}", "conditions.did");
                continue;
            }
            var spec = await GetSpecAsync(device, specCache, cancellationToken);
            var prop = spec == null ? null : ResolveProp(spec, condition.Capability);
            if (spec == null || prop == null)
            {
                validation.Add("V7", $"条件设备没有能力：{condition.Capability}", "conditions.capability");
                continue;
            }
            conditions.Add(BuildStateNode(device, prop, condition.Operator, condition.Value, order));
            order++;
        }
        raw["scene_condition"] = new JsonObject
        {
            ["express"] = 1,
            ["conditions"] = conditions,
        };

        // 动作
        var actions = await BuildActionsAsync(ir.Actions, "actions", specCache, validation, cancellationToken);
        raw["scene_action"] = new JsonObject { ["mode"] = 1, ["actions"] = actions };

        if (ir.ElseActions is { Count: > 0 })
        {
            var elseActions = await BuildActionsAsync(ir.ElseActions, "elseActions", specCache, validation,
                cancellationToken);
            raw["scene_else_action"] = new JsonObject { ["mode"] = 1, ["actions"] = elseActions };
        }
        else
        {
            raw["scene_else_action"] = null;
        }

        // 时间窗口
        if (ir.TimeWindow is { } window)
        {
            raw["timewindow"] = new JsonObject
            {
                ["from"] = string.IsNullOrWhiteSpace(window.From) ? "0 0 0 * * * *" : window.From,
                ["to"] = string.IsNullOrWhiteSpace(window.To) ? "0 0 0 * * * *" : window.To,
                ["filter"] = "",
                ["extra"] = "",
                ["time_zone"] = string.IsNullOrWhiteSpace(window.TimeZone)
                    ? SceneDraftFactory.TimeZoneId()
                    : window.TimeZone,
            };
        }

        return validation.IsValid ? (scene, validation) : (null, validation);
    }

    private async Task<JsonArray> BuildActionsAsync(
        IReadOnlyList<AutomationActionIr> source,
        string pathRoot,
        Dictionary<string, DeviceSpec?> specCache,
        AiValidationResult validation,
        CancellationToken cancellationToken)
    {
        var actions = new JsonArray();
        var order = 1;
        foreach (var action in source)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (action.Type == "runScene")
            {
                var target = _findScene(action.SceneId ?? "");
                if (target == null)
                {
                    validation.Add("V9", $"目标场景不存在：{action.SceneId}", pathRoot + ".sceneId");
                    continue;
                }
                actions.Add(SceneDraftFactory.BuildRunSceneAction(target, order));
                order++;
                continue;
            }

            var device = _findDevice(action.Did ?? "");
            if (device == null)
            {
                validation.Add("V3", $"设备不存在：{action.Did}", pathRoot + ".did");
                continue;
            }
            var spec = await GetSpecAsync(device, specCache, cancellationToken);
            var prop = spec == null ? null : ResolveProp(spec, action.Capability, writable: true);
            if (spec == null || prop == null)
            {
                validation.Add("V4", $"动作设备没有可写能力：{action.Capability}", pathRoot + ".capability");
                continue;
            }

            var write = new JsonObject
            {
                ["did"] = device.Did,
                ["siid"] = prop.Siid,
                ["piid"] = prop.Piid,
                ["value"] = JsonValue.Create(ToCloudValue(action.Value, prop)),
            };
            actions.Add(SceneDraftFactory.BuildDevicePropAction(device, prop, write, order));
            order++;
        }
        return actions;
    }

    private async Task<DeviceSpec?> GetSpecAsync(MijiaDevice device, Dictionary<string, DeviceSpec?> cache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cache.TryGetValue(device.Did, out var cached)) return cached;

        DeviceSpec? spec = null;
        try { spec = await _getSpec(device); }
        catch { }
        cache[device.Did] = spec;
        return spec;
    }

    private static SpecPropertyDef? ResolveProp(DeviceSpec spec, string? capability, bool writable = false)
    {
        if (!AiCapabilityMap.TryGetPropertyName(capability, out var name)) return null;
        return spec.Properties.FirstOrDefault(p => p.Name == name && (!writable || p.Writable));
    }

    private static SpecEventDef? ResolveEvent(DeviceSpec spec, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : spec.Events.FirstOrDefault(e => e.Name == name)
              ?? spec.Events.FirstOrDefault(e => e.Desc == name);

    /// <summary>设备状态 / 条件节点：布尔与枚举走 BuildNode，数值比较走 BuildNumericNode。</summary>
    private static JsonObject BuildStateNode(MijiaDevice device, SpecPropertyDef prop, string? op, JsonNode? value,
        int order)
    {
        var option = new TriggerOption
        {
            Key = $"prop.{prop.Siid}.{prop.Piid}",
            Title = prop.Desc,
            SubTitle = $"状态 · {prop.ServiceDesc}",
            Axis = TriggerAxis.Property,
            Siid = prop.Siid,
            RefId = prop.Piid,
            Prop = prop,
        };

        if (AiCapabilityMap.IsNumericOperator(op) && prop.IsNumeric && !prop.IsBool && prop.Options.Count == 0)
        {
            var scale = prop.ValueScale == 0 ? 1 : prop.ValueScale;
            double raw1 = 0, raw2 = 0;
            if (op == "between" && value is JsonObject range)
            {
                AiCapabilityMap.TryGetDouble(range["min"], out raw1);
                AiCapabilityMap.TryGetDouble(range["max"], out raw2);
            }
            else if (AiCapabilityMap.TryGetDouble(value, out var raw))
            {
                raw1 = raw;
                raw2 = raw;
            }
            return SceneTriggerCatalog.BuildNumericNode(device, option, op!, raw1 / scale, raw2 / scale, order);
        }

        var group = BuildArgGroup(prop, ToClr(value));
        return SceneTriggerCatalog.BuildNode(device, option, [group], order);
    }

    private static TriggerArgGroup BuildArgGroup(SpecPropertyDef prop, object? value)
    {
        var group = new TriggerArgGroup { Piid = prop.Piid, Name = prop.Desc };
        var chip = new TriggerValueChip
        {
            Label = value?.ToString() ?? "任意",
            Value = value,
            Owner = group,
        };
        group.Chips.Add(chip);
        group.Pick(chip);
        return group;
    }

    private static object? ToClr(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<bool>(out var b)) return b;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<double>(out var d)) return d;
        if (value.TryGetValue<string>(out var s)) return s;
        return null;
    }

    /// <summary>IR 用展示值（如 30%），云端写原始值（除以 ValueScale）。</summary>
    private static object? ToCloudValue(JsonNode? node, SpecPropertyDef prop)
    {
        var clr = ToClr(node);
        var scale = prop.ValueScale == 0 ? 1 : prop.ValueScale;
        if (scale == 1) return clr;

        return clr switch
        {
            double d => d / scale,
            int i => i / scale,
            long l => l / scale,
            _ => clr,
        };
    }
}
