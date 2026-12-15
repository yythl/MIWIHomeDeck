// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MIWIHomeDeck.Services.Ai;

public sealed class AiKbBDocument
{
    public string File { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public List<string> DeviceModels { get; set; } = new();
    public string SourceName { get; set; } = "";
    public string SourceSha256 { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public string ImportedAt { get; set; } = "";
}

public sealed class AiKbBManifest
{
    public int SchemaVersion { get; set; } = 1;
    public List<AiKbBDocument> Documents { get; set; } = new();
}

public sealed record AiKbBSearchHit(string Title, string File, string Snippet, int Score);

/// <summary>一次导入的结果：新增条数与逐文件错误。</summary>
public sealed record AiKbBImportResult(int Added, List<string> Errors);

/// <summary>
/// 知识库 B：用户本地经验库。目录 %APPDATA%\Feiyu\MIWIHomeDeck\ai\kb-b，
/// .md/.txt 直接读原文；Word/PDF/PPT/Excel/图片交给 MinerU 云端解析成 Markdown。
/// 统一补 YAML front matter，按正文内容哈希去重，manifest.json 记录来源。
/// </summary>
public sealed class KnowledgeBaseB
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] AllowedExtensions =
    [
        ".md", ".txt", ".docx", ".doc", ".pdf", ".ppt", ".pptx", ".xls", ".xlsx",
        ".png", ".jpg", ".jpeg", ".jp2", ".webp", ".gif", ".bmp",
    ];

    private readonly string _root;

    public KnowledgeBaseB(string? root = null)
    {
        _root = root ?? Path.Combine(AppPaths.Dir, "ai", "kb-b");
    }

    public string Root => _root;

    /// <summary>
    /// 导入文件夹（含子目录）：.md/.txt 本地读取，其余格式交给 MinerU 解析；重复内容自动跳过。
    /// </summary>
    public async Task<AiKbBImportResult> ImportFolderAsync(
        string folder, string? mineruToken, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (!Directory.Exists(folder))
        {
            errors.Add("文件夹不存在：" + folder);
            return new AiKbBImportResult(0, errors);
        }

        Directory.CreateDirectory(_root);
        var manifest = LoadManifest();
        var known = new HashSet<string>(manifest.Documents.Select(d => d.ContentSha256), StringComparer.Ordinal);
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(path => AllowedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .ToList();
        var added = 0;

        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var path = files[i];
            try
            {
                var extension = Path.GetExtension(path);
                var isPlainText = extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                                  || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);

                var meta = new FrontMatter();
                string content;
                string sourceHash;
                if (isPlainText)
                {
                    var raw = File.ReadAllText(path);
                    var parsed = ParseFrontMatter(raw);
                    meta = parsed.Meta;
                    content = parsed.Body.Trim();
                    sourceHash = Sha256(raw);
                }
                else
                {
                    progress?.Report($"正在解析 {Path.GetFileName(path)}（{i + 1}/{files.Count}）…");
                    content = (await MineruClient.ParseAsync(path, mineruToken, progress, ct)).Trim();
                    sourceHash = Sha256File(path);
                    if (content.Length == 0)
                    {
                        errors.Add($"{Path.GetFileName(path)}：MinerU 未返回文本");
                        continue;
                    }
                }

                if (content.Length == 0) continue;

                var contentHash = Sha256(content);
                if (!known.Add(contentHash)) continue;

                var title = string.IsNullOrWhiteSpace(meta.Title)
                    ? Path.GetFileNameWithoutExtension(path)
                    : meta.Title;
                var fileName = $"{contentHash[..8]}-{SafeName(Path.GetFileNameWithoutExtension(path))}.md";
                var document = new AiKbBDocument
                {
                    File = fileName,
                    Title = title,
                    Tags = meta.Tags,
                    DeviceModels = meta.DeviceModels,
                    SourceName = Path.GetFileName(path),
                    SourceSha256 = sourceHash,
                    ContentSha256 = contentHash,
                    ImportedAt = DateTime.Now.ToString("O"),
                };

                AtomicWrite(Path.Combine(_root, fileName), Render(document, content));
                manifest.Documents.Add(document);
                added++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}：{ex.Message}");
            }
        }

        if (added > 0) SaveManifest(manifest);
        return new AiKbBImportResult(added, errors);
    }

    /// <summary>从 zip 压缩包导入；重复内容自动跳过。</summary>
    public async Task<AiKbBImportResult> ImportArchiveAsync(
        string zipPath, string? mineruToken, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (!File.Exists(zipPath))
        {
            errors.Add("压缩包不存在：" + zipPath);
            return new AiKbBImportResult(0, errors);
        }

        var temp = Path.Combine(Path.GetTempPath(), "MIWIHomeDeck-kb-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(zipPath, temp);
            return await ImportFolderAsync(temp, mineruToken, progress, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add("读取压缩包失败：" + ex.Message);
            return new AiKbBImportResult(0, errors);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    /// <summary>导出全部文档与 manifest 为 zip 压缩包，方便备份或迁移。</summary>
    public int ExportArchive(string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var manifest = LoadManifest();
        var tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);

        var count = 0;
        using (var archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var document in manifest.Documents)
            {
                var source = Path.Combine(_root, document.File);
                if (!File.Exists(source)) continue;
                archive.CreateEntryFromFile(source, document.File);
                count++;
            }

            var entry = archive.CreateEntry("manifest.json");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(JsonSerializer.Serialize(manifest, Options));
        }

        File.Move(tmp, zipPath, overwrite: true);
        return count;
    }

    /// <summary>简单全文检索：按查询词出现次数打分，返回标题与命中片段。</summary>
    public IReadOnlyList<AiKbBSearchHit> Search(string? query, int limit = 5)
    {
        var terms = (query ?? "").Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length == 0 || limit <= 0) return Array.Empty<AiKbBSearchHit>();

        var hits = new List<AiKbBSearchHit>();
        foreach (var document in LoadManifest().Documents)
        {
            var path = Path.Combine(_root, document.File);
            if (!File.Exists(path)) continue;

            var text = File.ReadAllText(path);
            var (_, body) = ParseFrontMatter(text);
            var score = terms.Sum(term => CountOccurrences(body, term));
            if (score == 0) continue;

            var index = body.IndexOf(terms[0], StringComparison.OrdinalIgnoreCase);
            var start = Math.Max(0, index - 40);
            var length = Math.Min(120, body.Length - start);
            hits.Add(new AiKbBSearchHit(document.Title, document.File,
                body.Substring(start, length).ReplaceLineEndings(" "), score));
        }

        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Title, StringComparer.Ordinal).Take(limit).ToList();
    }

    public AiKbBManifest LoadManifest()
    {
        var path = Path.Combine(_root, "manifest.json");
        if (!File.Exists(path)) return new AiKbBManifest();
        try
        {
            return JsonSerializer.Deserialize<AiKbBManifest>(File.ReadAllText(path), Options)
                   ?? new AiKbBManifest();
        }
        catch
        {
            return new AiKbBManifest();
        }
    }

    private void SaveManifest(AiKbBManifest manifest) =>
        AtomicWrite(Path.Combine(_root, "manifest.json"), JsonSerializer.Serialize(manifest, Options));

    private static string Render(AiKbBDocument document, string content)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine("title: " + document.Title);
        sb.AppendLine("tags: " + string.Join(", ", document.Tags));
        sb.AppendLine("deviceModels: " + string.Join(", ", document.DeviceModels));
        sb.AppendLine("sourceName: " + document.SourceName);
        sb.AppendLine("sourceSha256: " + document.SourceSha256);
        sb.AppendLine("contentSha256: " + document.ContentSha256);
        sb.AppendLine("---");
        sb.AppendLine(content);
        return sb.ToString();
    }

    private sealed class FrontMatter
    {
        public string Title { get; init; } = "";
        public List<string> Tags { get; init; } = new();
        public List<string> DeviceModels { get; init; } = new();
    }

    private static (FrontMatter Meta, string Body) ParseFrontMatter(string text)
    {
        if (!text.StartsWith("---", StringComparison.Ordinal))
            return (new FrontMatter(), text);

        var firstBreak = text.IndexOf('\n');
        if (firstBreak < 0) return (new FrontMatter(), text);
        var close = text.IndexOf("\n---", firstBreak, StringComparison.Ordinal);
        if (close < 0) return (new FrontMatter(), text);

        var header = text[(firstBreak + 1)..close];
        var body = text[(close + 4)..].TrimStart('\r', '\n');
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in header.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            map[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        return (new FrontMatter
        {
            Title = map.GetValueOrDefault("title", ""),
            Tags = SplitList(map.GetValueOrDefault("tags", "")),
            DeviceModels = SplitList(map.GetValueOrDefault("deviceModels", "")),
        }, body);
    }

    private static List<string> SplitList(string value) =>
        value.Trim('[', ']')
            .Split([',', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().Trim('"', '\''))
            .Where(s => s.Length > 0)
            .ToList();

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "note" : cleaned;
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static int CountOccurrences(string text, string term)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += term.Length;
        }
        return count;
    }

    private static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }
}
