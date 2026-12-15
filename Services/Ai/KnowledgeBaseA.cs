// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;

namespace MIWIHomeDeck.Services.Ai;

public sealed class AiKbEntry
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Domain { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AiMode> Modes { get; init; } = Array.Empty<AiMode>();
    public string SafetyLevel { get; init; } = "info";
    public string Source { get; init; } = "";
    public string LastVerified { get; init; } = "";
    public string Content { get; init; } = "";

    public string DomainLabel => Domain switch
    {
        "electrical" => "强弱电与布线",
        "soft" => "软装协同",
        "install" => "安装调试",
        "xiaomi" => "小米产品与协议",
        _ => Domain,
    };
}

/// <summary>
/// 知识库 A：规则层随程序内嵌、全量注入；领域知识按本轮问题检索后注入。
/// 检索优先用 embedding（复用硅基流动 Key），失败或未配置时自动降级为关键词匹配。
/// </summary>
public sealed class KnowledgeBaseA
{
    private const string ResourceName = "MIWIHomeDeck.ai.kb.default.zh-CN.json";
    private const int EmbeddingBatchSize = 16;
    private const int DefaultTopK = 6;
    private const int MaxPerDomain = 3;
    private const double MinVectorScore = 0.32;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions CacheOptions = new() { WriteIndented = false };

    private static readonly object LoadLock = new();
    private static readonly SemaphoreSlim EmbeddingGate = new(1, 1);
    private static KnowledgeBaseA? _cached;

    /// <summary>条目向量常驻内存，避免每轮对话都重新解析 1.4MB 缓存文件。</summary>
    private Dictionary<string, float[]>? _memoryVectors;

    public int SchemaVersion { get; private init; }
    public string KbVersion { get; private init; } = "";
    public string EmbeddingModel { get; private init; } = AiEmbeddingClient.DefaultModel;
    public IReadOnlyList<AiKbEntry> Rules { get; private init; } = Array.Empty<AiKbEntry>();
    public IReadOnlyList<AiKbEntry> Entries { get; private init; } = Array.Empty<AiKbEntry>();
    public string? LoadError { get; private init; }

    public static KnowledgeBaseA LoadCached()
    {
        lock (LoadLock) return _cached ??= Load();
    }

    public static KnowledgeBaseA Load()
    {
        try
        {
            using var stream = typeof(KnowledgeBaseA).Assembly.GetManifestResourceStream(ResourceName)
                               ?? throw new InvalidDataException($"找不到知识库资源：{ResourceName}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var file = JsonSerializer.Deserialize<KbFile>(reader.ReadToEnd(), Options)
                       ?? throw new InvalidDataException("知识库为空");

            if (file.SchemaVersion != 2)
                throw new InvalidDataException($"不支持的 knowledge schemaVersion：{file.SchemaVersion}");
            if (string.IsNullOrWhiteSpace(file.KbVersion))
                throw new InvalidDataException("知识库缺少 kbVersion");
            if (file.Rules.Count == 0)
                throw new InvalidDataException("知识库没有任何规则");
            if (file.Entries.Count == 0)
                throw new InvalidDataException("知识库没有任何领域条目");

            var all = file.Rules.Concat(file.Entries).Select(ToEntry).ToList();
            var duplicate = all.GroupBy(e => e.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                throw new InvalidDataException($"知识库条目 id 重复：{duplicate.Key}");
            foreach (var entry in all.Where(entry =>
                         entry.Id.Length == 0 || entry.Title.Length == 0 || entry.Content.Length == 0))
                throw new InvalidDataException($"知识库条目缺少 id / title / content：{entry.Id}");

            return new KnowledgeBaseA
            {
                SchemaVersion = file.SchemaVersion,
                KbVersion = file.KbVersion,
                EmbeddingModel = string.IsNullOrWhiteSpace(file.EmbeddingModel)
                    ? AiEmbeddingClient.DefaultModel
                    : file.EmbeddingModel.Trim(),
                Rules = file.Rules.Select(ToEntry).ToList(),
                Entries = file.Entries.Select(ToEntry).ToList(),
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeBaseA { LoadError = ex.Message };
        }
    }

    /// <summary>规则层：常驻系统提示，不参与检索，也不受 token 预算裁剪。</summary>
    public string BuildPromptText(AiMode mode)
    {
        var sb = new StringBuilder();
        foreach (var entry in Rules.Where(e => e.Modes.Count == 0 || e.Modes.Contains(mode)))
        {
            sb.Append("【").Append(entry.Title).AppendLine("】");
            sb.AppendLine(entry.Content.Trim());
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 规则层 + 本轮检索到的领域知识。检索失败只降级，不抛异常，保证对话不被知识库阻塞。
    /// </summary>
    public async Task<string> BuildKnowledgeTextAsync(AiMode mode, string query,
        CancellationToken cancellationToken, int entryTokenBudget = 900)
    {
        var sb = new StringBuilder();
        var rules = BuildPromptText(mode);
        if (rules.Length > 0) sb.AppendLine(rules);

        IReadOnlyList<AiKbEntry> picked = Array.Empty<AiKbEntry>();
        if (!string.IsNullOrWhiteSpace(query))
        {
            if (!AiEmbeddingClient.IsTemporarilyDisabled)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    picked = await SearchAsync(query, mode, timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    AiEmbeddingClient.DisableFor(TimeSpan.FromMinutes(10));
                    picked = Array.Empty<AiKbEntry>();
                }
                catch
                {
                    AiEmbeddingClient.DisableFor(TimeSpan.FromMinutes(10));
                    picked = Array.Empty<AiKbEntry>();
                }
            }

            if (picked.Count == 0) picked = SearchEntries(query, mode, DefaultTopK);
        }

        var used = 0;
        foreach (var entry in picked)
        {
            var block = $"【{entry.DomainLabel}｜{entry.Title}】\n{entry.Content.Trim()}";
            var cost = AiContextBuilder.EstimateTokens(block) + 8;
            if (used + cost > entryTokenBudget) break;
            sb.AppendLine(block);
            used += cost;
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>关键词检索：无 Key、断网或 embedding 失败时使用，供自检离线验证。</summary>
    public IReadOnlyList<AiKbEntry> SearchEntries(string? query, AiMode mode, int max)
    {
        var text = query?.Trim() ?? "";
        if (text.Length == 0 || max <= 0) return Array.Empty<AiKbEntry>();

        var scored = new List<(AiKbEntry Entry, int Score)>();
        foreach (var entry in Eligible(mode))
        {
            var score = 0;
            foreach (var keyword in entry.Keywords)
                if (keyword.Length >= 2 && text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    score += 3;
            foreach (var tag in entry.Tags)
                if (tag.Length >= 2 && text.Contains(tag, StringComparison.OrdinalIgnoreCase))
                    score += 2;
            if (entry.Title.Length >= 2 &&
                (text.Contains(entry.Title, StringComparison.OrdinalIgnoreCase) ||
                 entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase)))
                score += 2;

            if (score > 0) scored.Add((entry, score));
        }

        return Diversify(scored.OrderByDescending(x => x.Score).Select(x => x.Entry), max);
    }

    /// <summary>向量检索：条目向量按 kbVersion + 模型缓存，查询向量每轮现算。</summary>
    public async Task<IReadOnlyList<AiKbEntry>> SearchAsync(string query, AiMode mode,
        CancellationToken cancellationToken)
    {
        var candidates = Eligible(mode);
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(query)) return Array.Empty<AiKbEntry>();
        if (!AiEmbeddingClient.TryResolve(out var baseUrl, out var apiKey)) return Array.Empty<AiKbEntry>();

        var vectors = await GetEntryVectorsAsync(baseUrl, apiKey, cancellationToken);
        if (vectors.Count == 0) return Array.Empty<AiKbEntry>();

        var queryVector = (await AiEmbeddingClient.EmbedAsync(baseUrl, apiKey, EmbeddingModel, [query],
            cancellationToken))[0];

        var scored = new List<(AiKbEntry Entry, double Score)>();
        foreach (var entry in candidates)
        {
            if (!vectors.TryGetValue(entry.Id, out var vector) || vector.Length != queryVector.Length) continue;
            var score = Cosine(vector, queryVector);
            if (score >= MinVectorScore) scored.Add((entry, score));
        }

        return Diversify(scored.OrderByDescending(x => x.Score).Select(x => x.Entry), DefaultTopK);
    }

    private IReadOnlyList<AiKbEntry> Eligible(AiMode mode) =>
        Entries.Where(e => e.Modes.Count == 0 || e.Modes.Contains(mode)).ToList();

    /// <summary>同一领域最多取 3 条，避免一次问题被同类条目占满；不足时再放宽补齐。</summary>
    private static IReadOnlyList<AiKbEntry> Diversify(IEnumerable<AiKbEntry> ranked, int max)
    {
        var ordered = ranked.ToList();
        var result = new List<AiKbEntry>(max);
        var perDomain = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in ordered)
        {
            perDomain.TryGetValue(entry.Domain, out var count);
            if (count >= MaxPerDomain) continue;
            result.Add(entry);
            perDomain[entry.Domain] = count + 1;
            if (result.Count >= max) return result;
        }

        if (result.Count >= max) return result;
        foreach (var entry in ordered)
        {
            if (result.Contains(entry)) continue;
            result.Add(entry);
            if (result.Count >= max) break;
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<string, float[]>> GetEntryVectorsAsync(string baseUrl, string apiKey,
        CancellationToken cancellationToken)
    {
        if (_memoryVectors is { } ready && Entries.All(e => ready.ContainsKey(e.Id))) return ready;

        await EmbeddingGate.WaitAsync(cancellationToken);
        try
        {
            // 等锁期间可能已有另一轮请求算完，再判断一次
            var cached = _memoryVectors;
            if (cached != null && Entries.All(e => cached.ContainsKey(e.Id))) return cached;

            var vectors = cached ?? LoadVectorCache();
            var missing = Entries.Where(e => !vectors.ContainsKey(e.Id)).ToList();
            if (missing.Count == 0)
            {
                _memoryVectors = vectors;
                return vectors;
            }

            // 只发布完整的字典：先复制一份再补算，避免其他线程读到写了一半的缓存
            var full = new Dictionary<string, float[]>(vectors, StringComparer.Ordinal);
            foreach (var chunk in Chunk(missing, EmbeddingBatchSize))
            {
                var inputs = chunk.Select(BuildEmbeddingText).ToList();
                var batch = await AiEmbeddingClient.EmbedAsync(baseUrl, apiKey, EmbeddingModel, inputs,
                    cancellationToken);
                if (batch.Length != chunk.Count)
                    throw new InvalidOperationException("embedding 返回数量与条目数不一致");
                for (var i = 0; i < chunk.Count; i++) full[chunk[i].Id] = batch[i];
            }

            SaveVectorCache(full);
            _memoryVectors = full;
            return full;
        }
        finally
        {
            EmbeddingGate.Release();
        }
    }

    private static string BuildEmbeddingText(AiKbEntry entry) =>
        entry.Title + "\n" + string.Join(" ", entry.Keywords) + "\n" + entry.Content;

    private static IEnumerable<List<T>> Chunk<T>(List<T> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
            yield return source.GetRange(i, Math.Min(size, source.Count - i));
    }

    private static double Cosine(float[] left, float[] right)
    {
        var dot = 0d;
        var leftNorm = 0d;
        var rightNorm = 0d;
        for (var i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        if (leftNorm <= 0 || rightNorm <= 0) return 0;
        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private string VectorCachePath()
    {
        static string Safe(string value) =>
            string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_'));

        return Path.Combine(AppPaths.Dir, "ai", "kb-a",
            $"embeddings-{Safe(KbVersion)}-{Safe(EmbeddingModel)}.json");
    }

    private Dictionary<string, float[]> LoadVectorCache()
    {
        var empty = new Dictionary<string, float[]>(StringComparer.Ordinal);
        try
        {
            var path = VectorCachePath();
            if (!File.Exists(path)) return empty;
            var file = JsonSerializer.Deserialize<VectorCacheFile>(File.ReadAllText(path), CacheOptions);
            if (file == null || file.Model != EmbeddingModel || file.KbVersion != KbVersion) return empty;
            foreach (var pair in file.Vectors)
                if (pair.Value is { Length: > 0 }) empty[pair.Key] = pair.Value;
            return empty;
        }
        catch
        {
            return empty;
        }
    }

    private void SaveVectorCache(Dictionary<string, float[]> vectors)
    {
        try
        {
            var path = VectorCachePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = JsonSerializer.Serialize(new VectorCacheFile
            {
                Model = EmbeddingModel,
                KbVersion = KbVersion,
                Vectors = vectors,
            }, CacheOptions);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, payload);
            File.Move(tmp, path, true);
        }
        catch
        {
            // 缓存写不进去只影响下次启动的首轮耗时，不影响本次回答
        }
    }

    private static AiKbEntry ToEntry(KbFileEntry entry) => new()
    {
        Id = entry.Id.Trim(),
        Title = entry.Title.Trim(),
        Domain = entry.Domain.Trim(),
        Tags = entry.Tags,
        Keywords = entry.Keywords,
        Modes = entry.Modes,
        SafetyLevel = string.IsNullOrWhiteSpace(entry.SafetyLevel) ? "info" : entry.SafetyLevel.Trim(),
        Source = entry.Source?.Trim() ?? "",
        LastVerified = entry.LastVerified?.Trim() ?? "",
        Content = entry.Content.Trim(),
    };

    private sealed class VectorCacheFile
    {
        public string Model { get; set; } = "";
        public string KbVersion { get; set; } = "";
        public Dictionary<string, float[]> Vectors { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class KbFile
    {
        public int SchemaVersion { get; set; }
        public string KbVersion { get; set; } = "";
        public string EmbeddingModel { get; set; } = "";
        public List<KbFileEntry> Rules { get; set; } = new();
        public List<KbFileEntry> Entries { get; set; } = new();
    }

    private sealed class KbFileEntry
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Domain { get; set; } = "";
        public List<string> Tags { get; set; } = new();
        public List<string> Keywords { get; set; } = new();
        public List<AiMode> Modes { get; set; } = new();
        public string SafetyLevel { get; set; } = "info";
        public string Source { get; set; } = "";
        public string LastVerified { get; set; } = "";
        public string Content { get; set; } = "";
    }
}
