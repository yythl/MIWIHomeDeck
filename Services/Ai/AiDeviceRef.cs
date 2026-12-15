// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>当前家庭的一台设备快照：AI 只认这份只读数据，不直接碰 MijiaDevice。</summary>
public sealed record AiDeviceRef(
    string HomeId,
    string Did,
    string Name,
    string RoomName,
    bool IsOnline,
    string Model,
    string CategoryName,
    bool? IsOn = null,
    int? Brightness = null)
{
    public string RoomText => string.IsNullOrWhiteSpace(RoomName) ? "未分配房间" : RoomName;

    /// <summary>在线状态 + 开关/亮度；没有电源能力的设备 IsOn 为 null，只说在线。</summary>
    public string StateText => !IsOnline
        ? "离线"
        : IsOn switch
        {
            true when Brightness is { } b => $"在线 · 已开启 · 亮度 {b}%",
            true => "在线 · 已开启",
            false => "在线 · 已关闭",
            _ => "在线",
        };

    public string MetaText => $"{RoomText} · {StateText}";
}

/// <summary>当前家庭与设备清单的快照，每次发送前由主视图模型重新生成。</summary>
public sealed class AiHomeSnapshot
{
    public string HomeId { get; init; } = "";
    public string HomeName { get; init; } = "";
    public IReadOnlyList<AiDeviceRef> Devices { get; init; } = Array.Empty<AiDeviceRef>();
}

/// <summary>
/// 发送前校验已 @ 的设备：必须仍存在、在线、且属于当前家庭。
/// 做成纯函数，方便 --ai-selftest 断言，不依赖界面状态。
/// </summary>
public static class AiDeviceGuard
{
    public static string? Validate(IReadOnlyList<AiDeviceRef>? selected, AiHomeSnapshot? home)
    {
        if (selected is not { Count: > 0 }) return null;
        if (home == null || string.IsNullOrEmpty(home.HomeId))
            return "当前没有选中家庭，无法确认设备归属。";

        foreach (var item in selected)
        {
            if (!string.Equals(item.HomeId, home.HomeId, StringComparison.Ordinal))
                return $"「{item.Name}」不属于当前家庭，请切换回原来的家庭后再试。";

            var live = home.Devices.FirstOrDefault(d => string.Equals(d.Did, item.Did, StringComparison.Ordinal));
            if (live == null)
                return $"「{item.Name}」已不在当前家庭，请重新选择设备。";
            if (!live.IsOnline)
                return $"「{item.Name}」当前离线，暂时无法控制。";
        }

        return null;
    }
}
