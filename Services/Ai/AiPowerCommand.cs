// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// 控制模式下「打开 / 关闭某台设备」的本地解析。
/// 模型有时只回一句话就声称成功、并不调用工具，这里把最常见的开关表达确定地解析成设备集合：
/// 同房间+名称精确命中优先；否则按名称包含匹配全屋，命中多台交给界面弹多选卡片。
/// 一句话里既开又关、疑问句、解析不到设备时仍交给模型。
/// </summary>
public static class AiPowerCommand
{
    private static readonly string[] OnWords = ["打开", "开启", "开灯", "开一下"];
    private static readonly string[] OffWords = ["关闭", "关掉", "关上", "关灯", "关一下"];
    private static readonly string[] QuestionWords = ["吗", "？", "?", "为什么", "怎么", "如何", "能不能", "可不可以", "是否"];

    public static bool TryParse(string? text, IReadOnlyList<AiDeviceRef>? devices,
        out bool on, out IReadOnlyList<AiDeviceRef> candidates)
    {
        on = false;
        candidates = Array.Empty<AiDeviceRef>();
        if (string.IsNullOrWhiteSpace(text) || devices is not { Count: > 0 }) return false;

        var trimmed = text.Trim();
        // 疑问句不是控制指令，留给模型解释
        if (QuestionWords.Any(q => trimmed.Contains(q, StringComparison.Ordinal))) return false;

        var onWord = OnWords.FirstOrDefault(w => trimmed.Contains(w, StringComparison.Ordinal));
        var offWord = OffWords.FirstOrDefault(w => trimmed.Contains(w, StringComparison.Ordinal));
        if (onWord == null && offWord == null) return false;
        if (onWord != null && offWord != null) return false;

        var phrase = Normalize(trimmed.Replace(onWord ?? offWord!, "", StringComparison.Ordinal));
        if (phrase.Length == 0) return false;

        // 离线设备不下发，也不列进候选
        var online = devices.Where(d => d.IsOnline).ToList();

        // 同房间优先：房间 + 名称，或纯名称精确命中
        var exact = online.Where(d => EqualsName(phrase, d) || EqualsRoomName(phrase, d)).ToList();
        var matched = exact.Count > 0
            ? exact
            : online.Where(d => ContainsName(phrase, d)).ToList();

        var unique = matched.GroupBy(d => d.Did, StringComparer.Ordinal).Select(g => g.First()).ToList();
        if (unique.Count == 0) return false;

        on = onWord != null;
        candidates = unique;
        return true;
    }

    /// <summary>去掉标点、空白、语气词与「的」，让「把男孩房的桌灯关掉」和「男孩房桌灯」等价。</summary>
    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch == '的' || ch == '，' || ch == '。' || ch == '！' || ch == '!') continue;
            sb.Append(ch);
        }

        var value = sb.ToString();
        foreach (var prefix in new[] { "请", "帮我", "帮忙", "麻烦", "给我", "把", "将", "一下" })
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal)) value = value[prefix.Length..];
        }
        foreach (var suffix in new[] { "吧", "了", "呗", "谢谢", "一下" })
        {
            if (value.EndsWith(suffix, StringComparison.Ordinal)) value = value[..^suffix.Length];
        }
        return value;
    }

    private static bool EqualsName(string phrase, AiDeviceRef device) =>
        string.Equals(phrase, Normalize(device.Name), StringComparison.OrdinalIgnoreCase);

    private static bool EqualsRoomName(string phrase, AiDeviceRef device)
    {
        var room = Normalize(device.RoomName);
        return room.Length > 0 &&
               string.Equals(phrase, room + Normalize(device.Name), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>全屋包含：名称含短语，或短语里含完整名称（如「主灯」命中「主灯开关」）。</summary>
    private static bool ContainsName(string phrase, AiDeviceRef device)
    {
        var name = Normalize(device.Name);
        if (name.Length == 0) return false;
        return name.Contains(phrase, StringComparison.OrdinalIgnoreCase) ||
               phrase.Contains(name, StringComparison.OrdinalIgnoreCase);
    }
}
