// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Services.Ai;

namespace MIWIHomeDeck.Services;

/// <summary>
/// AI 助手配置落盘：%APPDATA%\Feiyu\MIWIHomeDeck\ai.json。
/// 与 TimerStore 一样先写 .tmp 再替换，避免断电留下半截 JSON。
/// 这里只存非敏感配置；API Key 由 <see cref="AiSecretStore"/> 单独加密保存。
/// </summary>
public static class AiSettingsStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.Dir, "ai.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object IOLock = new();

    public static AiSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AiSettings();
            var settings = JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(FilePath), Options)
                           ?? new AiSettings();
            settings.Providers ??= new List<AiProviderConfig>();
            foreach (var provider in settings.Providers)
            {
                if (provider == null) continue;
                if (string.IsNullOrWhiteSpace(provider.Id)) provider.Id = Guid.NewGuid().ToString("N");
                provider.DisplayName ??= "";
                provider.BaseUrl ??= "";
                provider.ModelId ??= "";
                provider.DocsUrl ??= "";
            }

            settings.Providers = settings.Providers.Where(p => p != null).ToList();
            var migrated = AiBuiltInProviders.Ensure(settings);
            if (settings.Providers.All(p => p.Id != settings.ActiveProviderId))
                settings.ActiveProviderId = settings.Providers.FirstOrDefault()?.Id ?? "";
            settings.Temperature = Math.Clamp(settings.Temperature, 0, 2);
            settings.MaxOutputTokens = Math.Clamp(settings.MaxOutputTokens, 64, 32768);
            settings.ContextLength = Math.Clamp(settings.ContextLength, 1024, 131072);
            settings.KbBRoot ??= "";
            if (migrated) Save(settings);
            return settings;
        }
        catch
        {
            // 文件损坏时按空配置启动，不影响主要功能
            return new AiSettings();
        }
    }

    public static void Save(AiSettings settings)
    {
        try
        {
            var payload = JsonSerializer.Serialize(settings, Options);
            lock (IOLock)
            {
                Directory.CreateDirectory(AppPaths.Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, payload);
                File.Move(tmp, FilePath, true);
            }
        }
        catch
        {
            // 写入失败不影响本次运行，下次改动会再写
        }
    }
}
