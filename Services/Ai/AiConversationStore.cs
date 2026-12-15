// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MIWIHomeDeck.Models.Ai;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>
/// AI 对话历史落盘：%APPDATA%\Feiyu\MIWIHomeDeck\ai\conversations.json。
/// 与配置一样先写 .tmp 再替换；文件损坏时按空历史启动。
/// </summary>
public static class AiConversationStore
{
    private static readonly string FilePath =
        Path.Combine(AppPaths.Dir, "ai", "conversations.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static readonly object IOLock = new();

    public static List<AiConversationRecord> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<AiConversationRecord>();
            var file = JsonSerializer.Deserialize<AiConversationFile>(File.ReadAllText(FilePath), Options);
            if (file?.Conversations == null) return new List<AiConversationRecord>();

            var conversations = file.Conversations.Where(c => c != null).ToList();
            foreach (var conversation in conversations)
            {
                conversation.Messages ??= new List<AiMessageRecord>();
                conversation.Messages = conversation.Messages.Where(m => m != null).ToList();
                if (string.IsNullOrWhiteSpace(conversation.Id)) conversation.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(conversation.Title)) conversation.Title = "新对话";
            }

            return conversations
                .OrderByDescending(c => c.UpdatedAt)
                .ToList();
        }
        catch
        {
            return new List<AiConversationRecord>();
        }
    }

    public static void Save(IEnumerable<AiConversationRecord> conversations)
    {
        try
        {
            var file = new AiConversationFile { Conversations = conversations.ToList() };
            var payload = JsonSerializer.Serialize(file, Options);
            lock (IOLock)
            {
                var dir = Path.GetDirectoryName(FilePath)!;
                Directory.CreateDirectory(dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, payload);
                File.Move(tmp, FilePath, true);
            }
        }
        catch
        {
            // 历史写入失败不影响当前对话
        }
    }
}
