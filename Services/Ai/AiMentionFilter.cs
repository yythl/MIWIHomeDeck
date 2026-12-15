// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// @设备过滤：按名称或房间匹配，按房间 → 名称排序。
/// 纯函数，界面与 --ai-selftest 共用同一套规则。
/// </summary>
public static class AiMentionFilter
{
    public static IReadOnlyList<AiDeviceRef> Filter(IEnumerable<AiDeviceRef>? devices, string? query)
    {
        var keyword = (query ?? "").Trim();
        var matched = (devices ?? Array.Empty<AiDeviceRef>()).Where(d =>
            !string.IsNullOrEmpty(d.Did) &&
            (keyword.Length == 0 ||
             d.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             d.RoomText.Contains(keyword, StringComparison.OrdinalIgnoreCase)));

        return matched
            .OrderBy(d => d.RoomText, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Did, StringComparer.Ordinal)
            .ToList();
    }
}
