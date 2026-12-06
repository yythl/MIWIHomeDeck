// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace MIWIHomeDeck.Services;

/// <summary>
/// 用户上传到「内置图标」的自建图库：PNG 落进数据目录，清单记在 manifest.json。
/// 和 CustomIconStore 的区别：这里是「图库素材」，能被任意设备 / 房间 / 场景反复选用；
/// 选中应用时仍会复制一份到 CustomIconStore，删掉图库里的图标不影响已经用上的。
/// </summary>
public static class UserIconLibrary
{
    private static readonly string Dir = Path.Combine(AppPaths.Dir, "icons", "user");
    private static readonly string ManifestPath = Path.Combine(Dir, "manifest.json");
    private static readonly object Gate = new();

    /// <summary>图标用途，20 MB 足够；挡住误传的超大图。</summary>
    private const int MaxBytes = 20 * 1024 * 1024;

    private sealed class Record
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("file")] public string File { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>当前图库里的全部用户图标（按添加顺序）；文件缺失 / 解不开的跳过。</summary>
    public static List<BuiltinIcon> LoadAll()
    {
        List<Record> records;
        lock (Gate) records = ReadRecords();

        var result = new List<BuiltinIcon>(records.Count);
        foreach (var rec in records)
        {
            if (string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.File)) continue;
            var path = Path.Combine(Dir, rec.File);
            byte[] bytes;
            try
            {
                if (!File.Exists(path)) continue;
                bytes = File.ReadAllBytes(path);
            }
            catch
            {
                continue;
            }

            var image = Decode(bytes);
            if (image is null) continue;
            result.Add(new BuiltinIcon
            {
                UserId = rec.Id,
                Name = string.IsNullOrWhiteSpace(rec.Name) ? "自建图标" : rec.Name,
                Image = image,
                Bytes = bytes,
            });
        }
        return result;
    }

    /// <summary>保存一张 PNG 到图库；成功返回可直接铺格子的图标，失败返回 null 并给出原因。</summary>
    public static BuiltinIcon? Add(string? fileName, byte[] bytes, out string? error)
    {
        error = null;
        if (bytes is null || bytes.Length == 0)
        {
            error = "图片是空的";
            return null;
        }
        if (bytes.Length > MaxBytes)
        {
            error = "图片太大（超过 20 MB），换一张小一点的";
            return null;
        }

        var image = Decode(bytes);
        if (image is null)
        {
            error = "图片解析失败，确认是有效的 PNG";
            return null;
        }

        var id = Guid.NewGuid().ToString("N")[..12];
        var file = id + ".png";
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(Path.Combine(Dir, file), bytes);
        }
        catch (Exception ex)
        {
            error = "图片保存失败：" + ex.Message;
            return null;
        }

        var name = BuildName(fileName);
        lock (Gate)
        {
            var records = ReadRecords();
            records.Add(new Record { Id = id, Name = name, File = file });
            WriteRecords(records);
        }

        return new BuiltinIcon
        {
            UserId = id,
            Name = name,
            Image = image,
            Bytes = bytes,
        };
    }

    /// <summary>从图库删除一枚图标（只删图库素材，已应用到设备上的副本不受影响）。</summary>
    public static bool Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        Record? target;
        lock (Gate)
        {
            var records = ReadRecords();
            target = records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (target is null) return false;
            records.Remove(target);
            WriteRecords(records);
        }

        try { File.Delete(Path.Combine(Dir, target.File)); }
        catch { /* 文件删不掉不影响清单，下次覆盖 */ }
        return true;
    }

    private static List<Record> ReadRecords()
    {
        try
        {
            if (!File.Exists(ManifestPath)) return new List<Record>();
            return JsonSerializer.Deserialize<List<Record>>(File.ReadAllText(ManifestPath), Json)
                   ?? new List<Record>();
        }
        catch
        {
            // 清单损坏就当空图库，不让设置文件把应用拖住
            return new List<Record>();
        }
    }

    private static void WriteRecords(List<Record> records)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(records, Json));
        }
        catch
        {
            // 写盘失败不影响本次会话
        }
    }

    private static IImage? Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildName(string? fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName ?? "").Trim();
        return name.Length == 0 ? "自建图标" : name[..Math.Min(24, name.Length)];
    }
}
