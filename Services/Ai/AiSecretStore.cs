// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MIWIHomeDeck.Services;

/// <summary>
/// AI 厂商 API Key 的加密落盘：%APPDATA%\Feiyu\MIWIHomeDeck\ai.secrets.json。
/// 值统一走 <see cref="SecretStore.Protect"/>（Windows DPAPI / macOS AES-GCM），
/// 保护失败时拒绝落盘，绝不退回明文。
/// </summary>
public static class AiSecretStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.Dir, "ai.secrets.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static readonly object IOLock = new();

    private static Dictionary<string, string> LoadAll()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Dictionary<string, string>(StringComparer.Ordinal);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath), Options);
            return map == null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void SaveAll(Dictionary<string, string> map)
    {
        lock (IOLock)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(map, Options));
                File.Move(tmp, FilePath, true);
            }
            catch
            {
                // 写盘失败不影响本次运行
            }
        }
    }

    /// <summary>保存密钥；本机保护不可用时返回 false，调用方必须提示保存失败。</summary>
    public static bool Set(string providerId, string plain)
    {
        if (string.IsNullOrEmpty(providerId) || string.IsNullOrEmpty(plain)) return false;
        var protectedText = SecretStore.Protect(plain);
        if (string.IsNullOrEmpty(protectedText)) return false;

        var map = LoadAll();
        map[providerId] = protectedText;
        SaveAll(map);
        return true;
    }

    public static void Remove(string providerId)
    {
        if (!string.IsNullOrEmpty(providerId))
        {
            var map = LoadAll();
            if (map.Remove(providerId)) SaveAll(map);
        }
    }

    /// <summary>读取明文密钥；没有配置或解密失败返回 null。只允许在组装请求时短暂使用。</summary>
    public static string? Get(string providerId)
    {
        if (string.IsNullOrEmpty(providerId)) return null;
        var map = LoadAll();
        return map.TryGetValue(providerId, out var text) ? SecretStore.Unprotect(text) : null;
    }

    /// <summary>界面上展示的掩码：只露后四位，没有配置时返回空字符串。</summary>
    public static string Mask(string providerId)
    {
        var key = Get(providerId);
        if (string.IsNullOrEmpty(key)) return "";
        return key.Length <= 4 ? "••••" : "••••" + key[^4..];
    }
}
