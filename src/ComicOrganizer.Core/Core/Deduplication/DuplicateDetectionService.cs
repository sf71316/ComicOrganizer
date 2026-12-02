using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ComicOrganizer.App.Models;
using FuzzySharp;

namespace ComicOrganizer.App.Core;

/// <summary>
/// 三層漏斗重複作品偵測服務：
/// - Tier 1（完全相同）：檔案大小分桶 + 內容雜湊（優先複用 <c>visual_index.db</c> 既有指紋，缺漏才計算 SHA-256）。
/// - Tier 2（視覺相似）：封面縮圖 64-bit dHash 漢明距離分群（可整合圖搜漫視覺橋接結果）。
/// - Tier 3（標題相似）：剝除括號與版本雜訊後比對正規化標題與作者，並防護不同話數／上下篇不誤報。
/// </summary>
public sealed class DuplicateDetectionService
{
    private static readonly Regex VolumeNumberRegex = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex BracketBlockRegex = new(@"[\[\(\{【（][^\]\)\}】）]*[\]\)\}】）]", RegexOptions.Compiled);
    private static readonly Regex NonWordNoiseRegex = new(@"[\s_\-\.\,\!\?\~\～\:\;\'""/\\|·・☆★♥♡♪♫]+", RegexOptions.Compiled);
    private static readonly string[] EditionNoiseWords =
    [
        "デジタル版", "digital", "dl版", "dl", "無修正", "无修正", "decensored", "uncensored",
        "中国翻訳", "中国翻译", "中文", "漢化", "汉化", "個人漢化", "个人汉化",
        "繁體", "繁体", "簡體", "简体", "english", "raw", "scan", "掃圖", "扫图",
    ];
    private static readonly string[] PartOrderTokens =
    [
        "前篇", "中篇", "後篇", "后篇", "上卷", "中卷", "下卷", "上篇", "下篇",
        "前編", "後編", "上編", "下編", "番外", "外傳", "外传",
    ];

    private readonly IAssetMetaStore _store;
    private readonly IThumbStore? _thumbStore;
    private readonly IVisualDuplicateIndexBridge? _visualBridge;

    public DuplicateDetectionService(
        IAssetMetaStore store,
        IThumbStore? thumbStore = null,
        IVisualDuplicateIndexBridge? visualBridge = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _thumbStore = thumbStore;
        _visualBridge = visualBridge;
    }

    public DuplicateScanReport Scan(
        DuplicateDetectionOptions? options = null,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var opts = options ?? new DuplicateDetectionOptions();
        var sw = Stopwatch.StartNew();

        progress?.Report(new DuplicateScanProgress("正在讀取作品清冊…", 0, 0, 0));
        var works = CollectCandidateWorks(ct);
        if (works.Count < 2)
        {
            sw.Stop();
            progress?.Report(new DuplicateScanProgress("掃描完成", works.Count, works.Count, 0));
            return new DuplicateScanReport(works.Count, Array.Empty<DuplicateGroup>(), sw.Elapsed);
        }

        var groups = new List<DuplicateGroup>();
        var coveredPairs = new HashSet<(int, int)>();
        var exactRepresented = new HashSet<int>();

        // ── Tier 1：完全相同（檔案大小 + 內容雜湊／已知指紋）──
        if (opts.EnableExactHash)
        {
            ct.ThrowIfCancellationRequested();
            var exactGroups = DetectExactHashGroups(works, progress, ct);
            foreach (var memberIndices in exactGroups)
            {
                RecordPairs(coveredPairs, memberIndices);
                // 保留第一筆代表參與後續層級，避免完全相同的複本彼此又在 Tier 2/3 重複出現
                for (int k = 1; k < memberIndices.Count; k++)
                {
                    exactRepresented.Add(memberIndices[k]);
                }

                groups.Add(BuildFinalGroup(
                    DuplicateMatchTier.ExactHash,
                    confidence: 100.0,
                    matchSummary: $"完全相同內容（共 {memberIndices.Count} 份）",
                    works,
                    memberIndices,
                    ct));
            }
        }

        // ── Tier 2：視覺相似（封面 64-bit dHash + 選配視覺向量）──
        if (opts.EnableVisualSimilar)
        {
            ct.ThrowIfCancellationRequested();
            var visualGroups = DetectVisualSimilarGroups(
                works,
                exactRepresented,
                coveredPairs,
                opts,
                progress,
                groups.Count,
                ct);
            foreach (var (memberIndices, avgSimilarity, summary) in visualGroups)
            {
                RecordPairs(coveredPairs, memberIndices);
                groups.Add(BuildFinalGroup(
                    DuplicateMatchTier.VisualSimilar,
                    confidence: avgSimilarity,
                    matchSummary: summary,
                    works,
                    memberIndices,
                    ct));
            }
        }

        // ── Tier 3：標題與作者正規化相似 ──
        if (opts.EnableTitleSimilar)
        {
            ct.ThrowIfCancellationRequested();
            var titleGroups = DetectTitleSimilarGroups(
                works,
                exactRepresented,
                coveredPairs,
                opts,
                progress,
                groups.Count,
                ct);
            foreach (var (memberIndices, avgSimilarity) in titleGroups)
            {
                RecordPairs(coveredPairs, memberIndices);
                groups.Add(BuildFinalGroup(
                    DuplicateMatchTier.TitleSimilar,
                    confidence: avgSimilarity,
                    matchSummary: $"標題／作者相近（相似度 {avgSimilarity:F0}%）",
                    works,
                    memberIndices,
                    ct));
            }
        }

        groups.Sort((a, b) =>
        {
            int tierCmp = a.Tier.CompareTo(b.Tier);
            if (tierCmp != 0)
            {
                return tierCmp;
            }

            int reclaimCmp = b.PotentialReclaimBytes.CompareTo(a.PotentialReclaimBytes);
            if (reclaimCmp != 0)
            {
                return reclaimCmp;
            }

            return b.ConfidenceScore.CompareTo(a.ConfidenceScore);
        });

        sw.Stop();
        progress?.Report(new DuplicateScanProgress("掃描完成", works.Count, works.Count, groups.Count));
        return new DuplicateScanReport(works.Count, groups, sw.Elapsed);
    }

    private sealed class WorkEntry
    {
        public int Index { get; init; }
        public long AssetId { get; init; }
        public string Path { get; init; } = string.Empty;
        public string NormalizedPath { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool IsFolder { get; init; }
        public string FormatLabel { get; init; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public int? PageCount { get; set; }
        public int? CoverWidth { get; set; }
        public int? CoverHeight { get; set; }
        public string? CoverThumbKey { get; init; }
        public string? Title { get; init; }
        public string? AuthorName { get; init; }
        public string? Language { get; init; }
        public ReadStatus ReadStatus { get; init; }
        public int ReadCount { get; init; }
        public int TagCount { get; init; }
        public bool ManuallyEdited { get; init; }
        public ulong? DHash { get; set; }
        public string NormalizedTitleKey { get; init; } = string.Empty;
        public string NormalizedAuthorKey { get; init; } = string.Empty;
        public string NumberSignature { get; init; } = string.Empty;
        public string PartSignature { get; init; } = string.Empty;
    }

    private List<WorkEntry> CollectCandidateWorks(CancellationToken ct)
    {
        var snapshot = _store.GetExploreCorpusSnapshot("zh-TW");
        var metaByPath = new Dictionary<string, ExploreWorkRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot.Works)
        {
            metaByPath[NormalizePath(item.Path)] = item;
        }

        var tagCountByAsset = new Dictionary<long, int>();
        foreach (var link in snapshot.AssetTags)
        {
            tagCountByAsset[link.AssetId] = tagCountByAsset.TryGetValue(link.AssetId, out int cur) ? cur + 1 : 1;
        }

        var result = new List<WorkEntry>();
        foreach (var asset in _store.ListAll())
        {
            ct.ThrowIfCancellationRequested();
            string normPath = NormalizePath(asset.Path);
            if (string.IsNullOrEmpty(normPath))
            {
                continue;
            }

            bool existsOnDisk = asset.IsFolder ? Directory.Exists(normPath) : File.Exists(normPath);
            if (!existsOnDisk)
            {
                continue;
            }

            if (!asset.IsFolder && !SupportedExtensions.BuiltInReader.Contains(Path.GetExtension(normPath)))
            {
                continue;
            }

            metaByPath.TryGetValue(normPath, out var exploreWork);
            if (asset.IsFolder)
            {
                bool hasPages = (exploreWork?.PageCount ?? 0) > 0 || ReaderSiblingResolver.IsReadableImageFolder(normPath);
                if (!hasPages)
                {
                    continue;
                }
            }

            long assetId = exploreWork?.AssetId ?? (_store.GetAssetId(asset.Path) ?? 0L);
            if (assetId <= 0)
            {
                continue;
            }

            long sizeBytes = asset.FileSize ?? 0L;
            if (!asset.IsFolder && sizeBytes <= 0)
            {
                try
                {
                    sizeBytes = new FileInfo(normPath).Length;
                }
                catch
                {
                    sizeBytes = 0;
                }
            }

            string formatLabel = asset.IsFolder
                ? "資料夾"
                : Path.GetExtension(normPath).TrimStart('.').ToUpperInvariant();

            var parsed = FilenameMetadataParser.ParseWorkName(asset.Name);
            string rawTitle = !string.IsNullOrWhiteSpace(exploreWork?.Title)
                ? exploreWork!.Title!
                : (!string.IsNullOrWhiteSpace(parsed.Title) ? parsed.Title : Path.GetFileNameWithoutExtension(asset.Name));
            string? rawAuthor = !string.IsNullOrWhiteSpace(exploreWork?.AuthorName)
                ? exploreWork!.AuthorName
                : parsed.AuthorMainName;
            string? rawLang = !string.IsNullOrWhiteSpace(exploreWork?.Language)
                ? exploreWork!.Language
                : parsed.Language;

            var workDetail = exploreWork == null ? _store.GetWorkDetail(asset.Path) : null;
            bool manuallyEdited = workDetail?.ManuallyEdited ?? false;
            var readStatus = exploreWork != null
                ? (ReadStatus)exploreWork.ReadStatus
                : (workDetail?.ReadStatus ?? ReadStatus.Unread);
            int tagCount = tagCountByAsset.TryGetValue(assetId, out int cnt)
                ? cnt
                : (workDetail?.Tags.Count ?? 0);

            result.Add(new WorkEntry
            {
                Index = result.Count,
                AssetId = assetId,
                Path = asset.Path,
                NormalizedPath = normPath,
                Name = asset.Name,
                IsFolder = asset.IsFolder,
                FormatLabel = formatLabel,
                FileSizeBytes = sizeBytes,
                PageCount = exploreWork?.PageCount ?? workDetail?.PageCount,
                CoverWidth = asset.CoverWidth,
                CoverHeight = asset.CoverHeight,
                CoverThumbKey = exploreWork?.CoverThumbKey ?? asset.CoverThumbKey,
                Title = rawTitle,
                AuthorName = rawAuthor,
                Language = rawLang,
                ReadStatus = readStatus,
                ReadCount = exploreWork?.ReadCount ?? workDetail?.ReadCount ?? 0,
                TagCount = tagCount,
                ManuallyEdited = manuallyEdited,
                NormalizedTitleKey = NormalizeTitleForDedup(rawTitle),
                NormalizedAuthorKey = FilenameMetadataParser.CanonicalizeMatchText(rawAuthor),
                NumberSignature = ExtractNumberSignature(rawTitle),
                PartSignature = ExtractPartSignature(rawTitle),
            });
        }

        return result;
    }

    private List<List<int>> DetectExactHashGroups(
        List<WorkEntry> works,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new DuplicateScanProgress("Tier 1：比對完全相同檔案雜湊…", 0, works.Count, 0));

        var knownFingerprints = _visualBridge?.LoadKnownFingerprints();
        var byHash = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var needLocalHash = new List<WorkEntry>();

        // 1. 優先複用圖搜漫既有的 XxHash3 指紋（免重新讀檔）
        foreach (var work in works)
        {
            ct.ThrowIfCancellationRequested();
            if (knownFingerprints != null
                && knownFingerprints.TryGetValue(work.NormalizedPath, out var fp)
                && !string.IsNullOrWhiteSpace(fp))
            {
                string key = "fp:" + fp;
                if (!byHash.TryGetValue(key, out var list))
                {
                    list = [];
                    byHash[key] = list;
                }
                list.Add(work.Index);
            }
            else if (!work.IsFolder && work.FileSizeBytes > 0)
            {
                needLocalHash.Add(work);
            }
        }

        // 2. 對未建圖搜漫指紋的實體檔案：先依大小分桶，僅對同大小 >= 2 筆的桶計算 SHA-256
        var sameSizeBuckets = needLocalHash
            .GroupBy(w => w.FileSizeBytes)
            .Where(g => g.Count() >= 2)
            .ToList();

        int totalToHash = sameSizeBuckets.Sum(g => g.Count());
        int hashed = 0;
        foreach (var bucket in sameSizeBuckets)
        {
            foreach (var work in bucket)
            {
                ct.ThrowIfCancellationRequested();
                string? sha = TryComputeFileSha256(work.NormalizedPath, ct);
                hashed++;
                if (hashed % 8 == 0 || hashed == totalToHash)
                {
                    progress?.Report(new DuplicateScanProgress("Tier 1：計算相同大小檔案雜湊…", hashed, totalToHash, 0));
                }

                if (!string.IsNullOrEmpty(sha))
                {
                    string key = "sha256:" + sha;
                    if (!byHash.TryGetValue(key, out var list))
                    {
                        list = [];
                        byHash[key] = list;
                    }
                    list.Add(work.Index);
                }
            }
        }

        return byHash.Values
            .Where(list => list.Count >= 2)
            .ToList();
    }

    private List<(List<int> Members, double AvgSimilarity, string Summary)> DetectVisualSimilarGroups(
        List<WorkEntry> works,
        HashSet<int> exactRepresented,
        HashSet<(int, int)> coveredPairs,
        DuplicateDetectionOptions opts,
        IProgress<DuplicateScanProgress>? progress,
        int existingGroups,
        CancellationToken ct)
    {
        var active = works.Where(w => !exactRepresented.Contains(w.Index)).ToList();
        var hashedWorks = new List<WorkEntry>(active.Count);

        for (int i = 0; i < active.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var w = active[i];
            w.DHash = TryComputeCoverDHash(w);
            if (w.DHash.HasValue && ImagePerceptualHash.HasSufficientEntropy(w.DHash.Value))
            {
                hashedWorks.Add(w);
            }

            if ((i + 1) % 32 == 0 || i + 1 == active.Count)
            {
                progress?.Report(new DuplicateScanProgress("Tier 2：計算封面感知雜湊…", i + 1, active.Count, existingGroups));
            }
        }

        var uf = new DisjointSet(works.Count);
        var edgeSims = new List<(int A, int B, double Sim, bool FromVector)>();
        int maxDist = Math.Clamp(opts.VisualMaxHammingDistance, 0, 24);

        for (int i = 0; i < hashedWorks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ulong ha = hashedWorks[i].DHash!.Value;
            int idxA = hashedWorks[i].Index;
            for (int j = i + 1; j < hashedWorks.Count; j++)
            {
                int idxB = hashedWorks[j].Index;
                if (IsPairCovered(coveredPairs, idxA, idxB))
                {
                    continue;
                }

                int dist = ImagePerceptualHash.HammingDistance(ha, hashedWorks[j].DHash!.Value);
                if (dist <= maxDist)
                {
                    double sim = ImagePerceptualHash.SimilarityPercent(ha, hashedWorks[j].DHash!.Value);
                    uf.Union(idxA, idxB);
                    edgeSims.Add((idxA, idxB, sim, false));
                }
            }
        }

        // 若有圖搜漫索引橋接，額外補入高相似度視覺配對
        if (_visualBridge != null)
        {
            var indexByPath = active.ToDictionary(w => w.NormalizedPath, w => w.Index, StringComparer.OrdinalIgnoreCase);
            var bridgePairs = _visualBridge.FindVisualDuplicates(indexByPath.Keys, ct);
            foreach (var (pathA, pathB, sim) in bridgePairs)
            {
                if (indexByPath.TryGetValue(NormalizePath(pathA), out int idxA)
                    && indexByPath.TryGetValue(NormalizePath(pathB), out int idxB)
                    && idxA != idxB
                    && !IsPairCovered(coveredPairs, idxA, idxB))
                {
                    uf.Union(idxA, idxB);
                    edgeSims.Add((idxA, idxB, Math.Clamp(sim * 100.0, 0, 100), true));
                }
            }
        }

        var clusters = new Dictionary<int, (List<int> Members, List<double> Sims, bool HasVector)>();
        foreach (var edge in edgeSims)
        {
            int root = uf.Find(edge.A);
            if (!clusters.TryGetValue(root, out var entry))
            {
                entry = ([], [], false);
                clusters[root] = entry;
            }
            if (!entry.Members.Contains(edge.A))
            {
                entry.Members.Add(edge.A);
            }
            if (!entry.Members.Contains(edge.B))
            {
                entry.Members.Add(edge.B);
            }
            entry.Sims.Add(edge.Sim);
            if (edge.FromVector)
            {
                clusters[root] = (entry.Members, entry.Sims, true);
            }
        }

        var result = new List<(List<int>, double, string)>();
        foreach (var (_, (members, sims, hasVector)) in clusters)
        {
            if (members.Count < 2)
            {
                continue;
            }

            double avg = sims.Count > 0 ? Math.Round(sims.Average(), 1) : 90.0;
            string summary = hasVector
                ? $"封面與內頁視覺相似（相似度 {avg:F0}%）"
                : $"封面視覺相似（dHash 相似度 {avg:F0}%）";
            result.Add((members, avg, summary));
        }

        return result;
    }

    private List<(List<int> Members, double AvgSimilarity)> DetectTitleSimilarGroups(
        List<WorkEntry> works,
        HashSet<int> exactRepresented,
        HashSet<(int, int)> coveredPairs,
        DuplicateDetectionOptions opts,
        IProgress<DuplicateScanProgress>? progress,
        int existingGroups,
        CancellationToken ct)
    {
        var eligible = works
            .Where(w => !exactRepresented.Contains(w.Index)
                        && w.NormalizedTitleKey.Length >= opts.MinNormalizedTitleLength)
            .ToList();

        progress?.Report(new DuplicateScanProgress("Tier 3：比對正規化標題與作者…", 0, eligible.Count, existingGroups));

        var uf = new DisjointSet(works.Count);
        var edges = new List<(int A, int B, double Sim)>();

        for (int i = 0; i < eligible.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var a = eligible[i];
            for (int j = i + 1; j < eligible.Count; j++)
            {
                var b = eligible[j];
                if (IsPairCovered(coveredPairs, a.Index, b.Index))
                {
                    continue;
                }

                // 話數／卷數或上下篇標記不同（例如 Vol.1 vs Vol.2、前篇 vs 後篇）絕不誤判為重複
                if (!string.Equals(a.NumberSignature, b.NumberSignature, StringComparison.Ordinal)
                    || !string.Equals(a.PartSignature, b.PartSignature, StringComparison.Ordinal))
                {
                    continue;
                }

                // 兩者皆有作者名且作者差異明顯 → 略過（不同作者的同名作品）
                if (!string.IsNullOrEmpty(a.NormalizedAuthorKey)
                    && !string.IsNullOrEmpty(b.NormalizedAuthorKey)
                    && !string.Equals(a.NormalizedAuthorKey, b.NormalizedAuthorKey, StringComparison.Ordinal)
                    && Fuzz.Ratio(a.NormalizedAuthorKey, b.NormalizedAuthorKey) < 65)
                {
                    continue;
                }

                int score = string.Equals(a.NormalizedTitleKey, b.NormalizedTitleKey, StringComparison.Ordinal)
                    ? 100
                    : Fuzz.Ratio(a.NormalizedTitleKey, b.NormalizedTitleKey);

                if (score >= opts.TitleMinSimilarity)
                {
                    uf.Union(a.Index, b.Index);
                    edges.Add((a.Index, b.Index, score));
                }
            }

            if ((i + 1) % 64 == 0 || i + 1 == eligible.Count)
            {
                progress?.Report(new DuplicateScanProgress("Tier 3：比對正規化標題與作者…", i + 1, eligible.Count, existingGroups));
            }
        }

        var clusters = new Dictionary<int, (List<int> Members, List<double> Sims)>();
        foreach (var edge in edges)
        {
            int root = uf.Find(edge.A);
            if (!clusters.TryGetValue(root, out var entry))
            {
                entry = ([], []);
                clusters[root] = entry;
            }
            if (!entry.Members.Contains(edge.A))
            {
                entry.Members.Add(edge.A);
            }
            if (!entry.Members.Contains(edge.B))
            {
                entry.Members.Add(edge.B);
            }
            entry.Sims.Add(edge.Sim);
        }

        return clusters.Values
            .Where(c => c.Members.Count >= 2)
            .Select(c => (c.Members, Math.Round(c.Sims.Average(), 1)))
            .ToList();
    }

    private DuplicateGroup BuildFinalGroup(
        DuplicateMatchTier tier,
        double confidence,
        string matchSummary,
        List<WorkEntry> allWorks,
        List<int> memberIndices,
        CancellationToken ct)
    {
        var enriched = new List<(WorkEntry Entry, int Bookmarks, long SizeBytes, int? PageCount, int? Width, int? Height, bool ManuallyEdited)>();

        foreach (int idx in memberIndices)
        {
            ct.ThrowIfCancellationRequested();
            var entry = allWorks[idx];

            long sizeBytes = entry.FileSizeBytes;
            if (entry.IsFolder && sizeBytes <= 0)
            {
                sizeBytes = ComputeFolderSizeSafe(entry.NormalizedPath);
                entry.FileSizeBytes = sizeBytes;
            }

            int bookmarkCount = 0;
            bool manuallyEdited = entry.ManuallyEdited;
            try
            {
                bookmarkCount = _store.ListBookmarks(entry.AssetId).Count;
                if (!manuallyEdited)
                {
                    manuallyEdited = _store.GetMetadata(entry.AssetId)?.ManuallyEdited ?? false;
                }
            }
            catch
            {
            }

            int? width = entry.CoverWidth;
            int? height = entry.CoverHeight;
            int? pageCount = entry.PageCount;
            if ((!width.HasValue || !height.HasValue || !pageCount.HasValue))
            {
                TryProbeWorkQuickStats(entry.NormalizedPath, ref pageCount, ref width, ref height);
                entry.PageCount = pageCount;
                entry.CoverWidth = width;
                entry.CoverHeight = height;
            }

            enriched.Add((entry, bookmarkCount, sizeBytes, pageCount, width, height, manuallyEdited));
        }

        long maxPixels = enriched.Max(x => (long)(x.Width ?? 0) * (x.Height ?? 0));
        int maxPages = enriched.Max(x => x.PageCount ?? 0);
        long maxSize = enriched.Max(x => x.SizeBytes);

        var scored = new List<(WorkEntry Entry, int Bookmarks, long SizeBytes, int? PageCount, int? Width, int? Height, bool ManuallyEdited, int Score, List<string> Reasons)>();
        foreach (var item in enriched)
        {
            int score = 0;
            var reasons = new List<string>();

            if (item.ManuallyEdited)
            {
                score += 25;
                reasons.Add("手動編輯保護");
            }

            if (item.Bookmarks > 0)
            {
                score += 15;
                reasons.Add($"含 {item.Bookmarks} 個書籤");
            }

            if (item.Entry.ReadCount > 0)
            {
                score += Math.Min(10, item.Entry.ReadCount * 2);
            }

            int langBonus = ComputeLanguagePriority(item.Entry.Language, item.Entry.Name);
            if (langBonus >= 30)
            {
                score += 30;
                reasons.Add("繁中優先");
            }
            else if (langBonus >= 20)
            {
                score += 20;
                reasons.Add("中文譯本");
            }

            long pixels = (long)(item.Width ?? 0) * (item.Height ?? 0);
            if (maxPixels > 0 && pixels > 0)
            {
                int resScore = (int)Math.Round(35.0 * pixels / maxPixels);
                score += resScore;
                if (pixels == maxPixels && enriched.Any(o => (long)(o.Width ?? 0) * (o.Height ?? 0) < maxPixels))
                {
                    reasons.Add("較高解析度");
                }
            }

            if (maxPages > 0 && (item.PageCount ?? 0) > 0)
            {
                int pageScore = (int)Math.Round(25.0 * item.PageCount!.Value / maxPages);
                score += pageScore;
                if (item.PageCount.Value == maxPages && enriched.Any(o => (o.PageCount ?? 0) < maxPages))
                {
                    reasons.Add("頁數較完整");
                }
            }

            if (maxSize > 0 && item.SizeBytes > 0)
            {
                int sizeScore = (int)Math.Round(15.0 * item.SizeBytes / maxSize);
                score += sizeScore;
                if (item.SizeBytes == maxSize && enriched.Any(o => o.SizeBytes < maxSize))
                {
                    reasons.Add("檔案較大");
                }
            }

            scored.Add((item.Entry, item.Bookmarks, item.SizeBytes, item.PageCount, item.Width, item.Height, item.ManuallyEdited, score, reasons));
        }

        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.SizeBytes)
            .ThenBy(x => x.Entry.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var candidates = new List<DuplicateWorkCandidate>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            bool isKeep = i == 0;
            string reasonText = isKeep
                ? (item.Reasons.Count > 0 ? $"推薦保留：{string.Join(" · ", item.Reasons.Take(3))}" : "推薦保留")
                : string.Empty;

            candidates.Add(new DuplicateWorkCandidate(
                AssetId: item.Entry.AssetId,
                Path: item.Entry.Path,
                Name: item.Entry.Name,
                IsFolder: item.Entry.IsFolder,
                FormatLabel: item.Entry.FormatLabel,
                FileSizeBytes: item.SizeBytes,
                PageCount: item.PageCount,
                CoverWidth: item.Width,
                CoverHeight: item.Height,
                CoverThumbKey: item.Entry.CoverThumbKey,
                Title: item.Entry.Title,
                AuthorName: item.Entry.AuthorName,
                Language: item.Entry.Language,
                ReadStatus: item.Entry.ReadStatus,
                ReadCount: item.Entry.ReadCount,
                BookmarkCount: item.Bookmarks,
                TagCount: item.Entry.TagCount,
                ManuallyEdited: item.ManuallyEdited,
                QualityScore: item.Score,
                IsRecommendedKeep: isKeep,
                RecommendReason: reasonText));
        }

        string groupId = $"{(int)tier}_{candidates[0].AssetId}_{candidates.Count}";
        return new DuplicateGroup(groupId, tier, confidence, matchSummary, candidates);
    }

    private ulong? TryComputeCoverDHash(WorkEntry work)
    {
        if (_thumbStore != null && !string.IsNullOrWhiteSpace(work.CoverThumbKey))
        {
            try
            {
                using var thumbStream = _thumbStore.OpenRead(work.CoverThumbKey);
                if (thumbStream != null)
                {
                    var hash = ImagePerceptualHash.ComputeDHash(thumbStream);
                    if (hash.HasValue)
                    {
                        return hash;
                    }
                }
            }
            catch
            {
            }
        }

        // 退回從作品本身讀取第 1 頁封面
        try
        {
            using var source = ReaderSourceFactory.Open(work.NormalizedPath, out _);
            if (source.PageCount <= 0)
            {
                return null;
            }

            if (source is ISkiaBitmapSource skiaSource)
            {
                using var bmp = skiaSource.OpenPageBitmap(0);
                return bmp != null ? ImagePerceptualHash.ComputeDHash(bmp) : null;
            }

            using var pageStream = source.OpenPage(0);
            if (pageStream.CanSeek)
            {
                return ImagePerceptualHash.ComputeDHash(pageStream);
            }

            using var ms = new MemoryStream();
            pageStream.CopyTo(ms);
            ms.Position = 0;
            return ImagePerceptualHash.ComputeDHash(ms);
        }
        catch
        {
            return null;
        }
    }

    private static void TryProbeWorkQuickStats(string path, ref int? pageCount, ref int? width, ref int? height)
    {
        try
        {
            using var source = ReaderSourceFactory.Open(path, out _);
            if (!pageCount.HasValue && source.PageCount > 0)
            {
                pageCount = source.PageCount;
            }

            if ((!width.HasValue || !height.HasValue) && source.PageCount > 0)
            {
                var dims = SkiaPageRenderer.TryProbePageDimensions(source, 0);
                if (dims is { } d)
                {
                    width = d.Width;
                    height = d.Height;
                }
            }
        }
        catch
        {
        }
    }

    private static string? TryComputeFileSha256(string filePath, CancellationToken ct)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[131072];
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
            }

            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static long ComputeFolderSizeSafe(string folderPath)
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(folderPath).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                total += file.Length;
            }
        }
        catch
        {
        }

        return total;
    }

    internal static string NormalizeTitleForDedup(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        string text = BracketBlockRegex.Replace(rawTitle, " ");
        text = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        foreach (string noise in EditionNoiseWords)
        {
            text = text.Replace(noise, " ", StringComparison.OrdinalIgnoreCase);
        }

        text = NonWordNoiseRegex.Replace(text, string.Empty);
        return text.Trim();
    }

    private static string ExtractNumberSignature(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        string stripped = BracketBlockRegex.Replace(rawTitle, " ");
        var nums = VolumeNumberRegex.Matches(stripped)
            .Select(m => m.Value.TrimStart('0'))
            .Select(v => string.IsNullOrEmpty(v) ? "0" : v)
            .ToArray();
        return string.Join(",", nums);
    }

    private static string ExtractPartSignature(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        var found = new List<string>();
        foreach (string token in PartOrderTokens)
        {
            if (rawTitle.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(token);
            }
        }

        return string.Join("|", found);
    }

    private static int ComputeLanguagePriority(string? lang, string fileName)
    {
        string combined = $"{lang} {fileName}";
        if (combined.Contains("zh-tw", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("zh-hant", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("繁體", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("繁体", StringComparison.OrdinalIgnoreCase))
        {
            return 30;
        }

        if (combined.Contains("zh", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("中文", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("漢化", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("汉化", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("中国翻訳", StringComparison.OrdinalIgnoreCase))
        {
            return 20;
        }

        return 0;
    }

    private static void RecordPairs(HashSet<(int, int)> covered, List<int> members)
    {
        for (int i = 0; i < members.Count; i++)
        {
            for (int j = i + 1; j < members.Count; j++)
            {
                int a = Math.Min(members[i], members[j]);
                int b = Math.Max(members[i], members[j]);
                covered.Add((a, b));
            }
        }
    }

    private static bool IsPairCovered(HashSet<(int, int)> covered, int a, int b)
    {
        int lo = Math.Min(a, b);
        int hi = Math.Max(a, b);
        return covered.Contains((lo, hi));
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private sealed class DisjointSet
    {
        private readonly int[] _parent;

        public DisjointSet(int size)
        {
            _parent = new int[size];
            for (int i = 0; i < size; i++)
            {
                _parent[i] = i;
            }
        }

        public int Find(int x)
        {
            while (_parent[x] != x)
            {
                _parent[x] = _parent[_parent[x]];
                x = _parent[x];
            }

            return x;
        }

        public void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb)
            {
                _parent[rb] = ra;
            }
        }
    }
}
