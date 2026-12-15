// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 问询模式的只读取数雏形：只读当前家庭快照，不发任何网络请求。
/// 后续工具注册表会把这些函数包装成模型可调用的读工具。
/// </summary>
public static class AiReadTools
{
    public static IReadOnlyList<AiDeviceRef> ListDevices(AiHomeSnapshot? home, string? room = null,
        bool onlineOnly = false)
    {
        var devices = home?.Devices ?? Array.Empty<AiDeviceRef>();
        return devices
            .Where(d => (!onlineOnly || d.IsOnline) &&
                        (string.IsNullOrWhiteSpace(room) ||
                         string.Equals(d.RoomText, room, StringComparison.Ordinal)))
            .OrderBy(d => d.RoomText, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>家庭设备概览：只给房间与数量，避免把整份设备清单塞进上下文。</summary>
    public static string RoomSummary(AiHomeSnapshot? home)
    {
        var devices = home?.Devices ?? Array.Empty<AiDeviceRef>();
        if (devices.Count == 0) return "当前家庭暂无设备。";

        var lines = devices
            .GroupBy(d => d.RoomText)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"- {g.Key}：{g.Count()} 台（在线 {g.Count(d => d.IsOnline)}）");

        return $"当前家庭「{home!.HomeName}」共 {devices.Count} 台设备，在线 {devices.Count(d => d.IsOnline)} 台。\n" +
               string.Join("\n", lines);
    }

    /// <summary>
    /// 按型号归并的概览：让模型知道现有开关系列、网关等基础设施，
    /// 又不会把几百条设备明细塞进上下文。网关/中枢优先保留。
    /// </summary>
    public static string ModelSummary(AiHomeSnapshot? home)
    {
        var devices = home?.Devices ?? Array.Empty<AiDeviceRef>();
        if (devices.Count == 0) return "";

        var groups = devices
            .GroupBy(d => string.IsNullOrWhiteSpace(d.Model) ? d.CategoryName : d.Model,
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lines = groups
            .OrderByDescending(g => IsInfrastructure(g.Key) ? 1 : 0)
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .Select(g =>
            {
                var label = g.Select(d => d.CategoryName)
                    .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
                var sample = g.Select(d => d.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Take(2)
                    .ToList();
                var head = string.IsNullOrWhiteSpace(label) || label == g.Key
                    ? $"型号 {g.Key}"
                    : $"{label} · 型号 {g.Key}";
                var suffix = sample.Count == 0 ? "" : $"（如 {string.Join("、", sample)}）";
                return $"- {head}：{g.Count()} 台{suffix}";
            });

        return "设备型号概览（按型号归并，选型/替换问题先看这里）：\n" + string.Join("\n", lines);
    }

    private static bool IsInfrastructure(string key) =>
        key.Contains("gateway", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("hub", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("网关", StringComparison.Ordinal) ||
        key.Contains("中枢", StringComparison.Ordinal);

    public static string Describe(IReadOnlyList<AiDeviceRef> devices)
    {
        if (devices.Count == 0) return "未选择设备。";
        return string.Join("\n", devices.Select(d => $"- {d.Name}（{d.RoomText} · {d.StateText} · {d.Model}）"));
    }
}
