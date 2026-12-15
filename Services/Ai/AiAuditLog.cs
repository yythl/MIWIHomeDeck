// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>审计记录：只落脱敏后的结果，不含 API Key。</summary>
public sealed class AiAuditEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTime At { get; init; } = DateTime.Now;
    public string Mode { get; init; } = "";
    public string Provider { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string KbVersion { get; init; } = "";
    public string? IrJson { get; init; }
    public string? ValidationCodes { get; init; }
    public string? SceneId { get; init; }
    public string Result { get; init; } = "";
    public string? ErrorCode { get; init; }
    public string? OldRawHash { get; init; }
}

/// <summary>
/// AI 操作审计：按 yyyyMM.jsonl 追加写入 %APPDATA%\Feiyu\MIWIHomeDeck\ai\audit。
/// 写入前统一脱敏，任何异常都不影响主流程。
/// </summary>
public static class AiAuditLog
{
    private static readonly object WriteLock = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex SecretPattern = new(
        @"(sk-[A-Za-z0-9_\-]{4,}|Bearer\s+[A-Za-z0-9._\-]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Redact(string? text) =>
        string.IsNullOrEmpty(text) ? "" : SecretPattern.Replace(text, "***");

    public static string PathFor(DateTime at) =>
        Path.Combine(AppPaths.Dir, "ai", "audit", $"{at:yyyyMM}.jsonl");

    public static void Write(AiAuditEntry entry)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                id = entry.Id,
                at = entry.At.ToString("O"),
                mode = entry.Mode,
                provider = Redact(entry.Provider),
                modelId = Redact(entry.ModelId),
                kbVersion = entry.KbVersion,
                ir = Redact(entry.IrJson),
                validationCodes = Redact(entry.ValidationCodes),
                sceneId = entry.SceneId,
                result = Redact(entry.Result),
                errorCode = entry.ErrorCode,
                oldRawHash = entry.OldRawHash,
            }, Options);

            lock (WriteLock)
            {
                var path = PathFor(entry.At);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch
        {
            // 审计失败不阻断用户操作
        }
    }

    /// <summary>读取最近的审计记录，按时间倒序；坏行跳过，文件缺失或读取失败返回空列表。</summary>
    public static IReadOnlyList<AiAuditEntry> LoadRecent(int max = 100)
    {
        var entries = new List<AiAuditEntry>();
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "ai", "audit");
            if (!Directory.Exists(dir)) return entries;

            foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<AiAuditEntry>(line, ReadOptions);
                        if (entry != null) entries.Add(entry);
                    }
                    catch
                    {
                        // 单行损坏不影响其它记录
                    }
                }
            }
        }
        catch
        {
            return entries;
        }

        return entries.OrderByDescending(e => e.At).Take(max).ToList();
    }

    /// <summary>删除全部审计文件；失败不抛出，避免影响界面操作。</summary>
    public static void ClearAll()
    {
        try
        {
            var dir = Path.Combine(AppPaths.Dir, "ai", "audit");
            if (!Directory.Exists(dir)) return;

            foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // 清理失败时保留剩余文件
        }
    }
}
