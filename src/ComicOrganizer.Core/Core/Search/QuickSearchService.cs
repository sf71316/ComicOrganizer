using ComicOrganizer.App.Models;

namespace ComicOrganizer.App.Core;

/// <summary>常駐快速搜尋單筆文字／DSL 命中結果。</summary>
public sealed record QuickSearchHit(
    long AssetId,
    string Path,
    string Title,
    string FileName,
    string AuthorName,
    string FormatLabel,
    int? PageCount,
    string? CoverThumbKey,
    ReadStatus ReadStatus,
    IReadOnlyList<string> DisplayTags,
    int Score);

/// <summary>
/// 常駐快速搜尋引擎（支援純關鍵字多詞模糊比對與完整 DSL 語法）：
/// - 空查詢時優先呈現最近閱讀／最近加入作品，開啟搜尋窗即可快速續讀。
/// - 純關鍵字比對標題、檔名、作者主名、作者別名與中英文標籤。
/// - 偵測到欄位前綴（artist:/tag:/read: 等）或否定詞時自動交由 <see cref="SearchExecutor"/> 精準檢索。
/// </summary>
public sealed class QuickSearchService
{
    private readonly IAssetMetaStore _store;
    private readonly string _language;
    private readonly object _snapshotLock = new();
    private ExploreCorpusSnapshot? _cachedSnapshot;

    public QuickSearchService(IAssetMetaStore store, string language = "zh-TW")
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _language = string.IsNullOrWhiteSpace(language) ? "zh-TW" : language;
    }

    public void InvalidateCache()
    {
        lock (_snapshotLock)
        {
            _cachedSnapshot = null;
        }
    }

    public IReadOnlyList<QuickSearchHit> Search(string? queryText, int maxResults = 50, CancellationToken ct = default)
    {
        int cap = Math.Clamp(maxResults, 1, 200);
        var snapshot = GetOrLoadSnapshot();
        if (snapshot.Works.Count == 0)
        {
            return Array.Empty<QuickSearchHit>();
        }

        // 建立輔助索引：作者別名、標籤名稱與作品標籤關聯
        var authorAliasesMap = BuildAuthorAliasMap(snapshot);
        var tagDisplayMap = BuildTagDisplayMap(snapshot);
        var workTagsMap = BuildWorkTagsMap(snapshot);

        string trimmed = queryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return snapshot.Works
                .OrderByDescending(w => w.LastRead ?? 0L)
                .ThenByDescending(w => w.AddedAt)
                .Take(Math.Min(cap, 24))
                .Select(w => ToHit(w, workTagsMap, tagDisplayMap, score: 50))
                .ToList();
        }

        // 若輸入含 DSL 欄位語法或否定語法，走正式 SearchExecutor
        if (IsStructuredDsl(trimmed))
        {
            ct.ThrowIfCancellationRequested();
            var parsed = SearchQueryParser.Parse(trimmed);
            if (!parsed.IsEmpty)
            {
                var executor = new SearchExecutor(_store, _language);
                var matchedPaths = executor.Execute(parsed);
                var workByPath = snapshot.Works.ToDictionary(w => NormalizePath(w.Path), w => w, StringComparer.OrdinalIgnoreCase);

                var dslHits = new List<QuickSearchHit>(Math.Min(cap, matchedPaths.Count));
                foreach (string path in matchedPaths)
                {
                    ct.ThrowIfCancellationRequested();
                    if (workByPath.TryGetValue(NormalizePath(path), out var row))
                    {
                        dslHits.Add(ToHit(row, workTagsMap, tagDisplayMap, score: 100));
                        if (dslHits.Count >= cap)
                        {
                            break;
                        }
                    }
                }

                return dslHits;
            }
        }

        // 純文字多詞搜尋（空格分隔，所有詞皆需命中標題／檔名／作者／別名／標籤其一）
        string[] tokens = trimmed.Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return Array.Empty<QuickSearchHit>();
        }

        var scored = new List<(ExploreWorkRow Row, int Score)>();
        foreach (var work in snapshot.Works)
        {
            ct.ThrowIfCancellationRequested();
            int totalScore = ScoreWorkAgainstTokens(work, tokens, authorAliasesMap, workTagsMap, tagDisplayMap);
            if (totalScore > 0)
            {
                scored.Add((work, totalScore));
            }
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Row.LastRead ?? 0L)
            .ThenByDescending(x => x.Row.AddedAt)
            .Take(cap)
            .Select(x => ToHit(x.Row, workTagsMap, tagDisplayMap, x.Score))
            .ToList();
    }

    private ExploreCorpusSnapshot GetOrLoadSnapshot()
    {
        lock (_snapshotLock)
        {
            _cachedSnapshot ??= _store.GetExploreCorpusSnapshot(_language);
            return _cachedSnapshot;
        }
    }

    private static bool IsStructuredDsl(string input)
    {
        if (input.Contains(':', StringComparison.Ordinal))
        {
            string lower = input.ToLowerInvariant();
            if (lower.Contains("artist:") || lower.Contains("author:")
                || lower.Contains("tag:") || lower.Contains("lang:") || lower.Contains("language:")
                || lower.Contains("read:") || lower.Contains("status:")
                || lower.Contains("series:") || lower.Contains("group:"))
            {
                return true;
            }
        }

        return input.StartsWith('-') && input.Length > 1;
    }

    private static int ScoreWorkAgainstTokens(
        ExploreWorkRow work,
        string[] tokens,
        Dictionary<long, List<string>> authorAliasesMap,
        Dictionary<long, List<long>> workTagsMap,
        Dictionary<long, (string RawName, string DisplayName)> tagDisplayMap)
    {
        string title = work.Title ?? string.Empty;
        string fileName = work.FileName ?? string.Empty;
        string authorName = work.AuthorName ?? string.Empty;

        List<string>? aliases = work.AuthorId.HasValue && authorAliasesMap.TryGetValue(work.AuthorId.Value, out var al)
            ? al
            : null;
        List<long>? tagIds = workTagsMap.TryGetValue(work.AssetId, out var tids)
            ? tids
            : null;

        int sumScore = 0;
        foreach (string token in tokens)
        {
            int bestTokenScore = 0;

            if (!string.IsNullOrEmpty(title))
            {
                if (string.Equals(title, token, StringComparison.OrdinalIgnoreCase))
                {
                    bestTokenScore = Math.Max(bestTokenScore, 110);
                }
                else if (title.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                {
                    bestTokenScore = Math.Max(bestTokenScore, 95);
                }
                else if (title.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    bestTokenScore = Math.Max(bestTokenScore, 80);
                }
            }

            if (!string.IsNullOrEmpty(authorName))
            {
                if (string.Equals(authorName, token, StringComparison.OrdinalIgnoreCase))
                {
                    bestTokenScore = Math.Max(bestTokenScore, 100);
                }
                else if (authorName.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    bestTokenScore = Math.Max(bestTokenScore, 75);
                }
            }

            if (aliases != null)
            {
                foreach (string alias in aliases)
                {
                    if (alias.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        bestTokenScore = Math.Max(bestTokenScore, 70);
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(fileName) && fileName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                bestTokenScore = Math.Max(bestTokenScore, 60);
            }

            if (tagIds != null)
            {
                foreach (long tid in tagIds)
                {
                    if (!tagDisplayMap.TryGetValue(tid, out var tagPair))
                    {
                        continue;
                    }

                    if (tagPair.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase)
                        || tagPair.RawName.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        bestTokenScore = Math.Max(bestTokenScore, 65);
                        break;
                    }
                }
            }

            if (bestTokenScore == 0)
            {
                return 0;
            }

            sumScore += bestTokenScore;
        }

        return sumScore;
    }

    private static QuickSearchHit ToHit(
        ExploreWorkRow row,
        Dictionary<long, List<long>> workTagsMap,
        Dictionary<long, (string RawName, string DisplayName)> tagDisplayMap,
        int score)
    {
        string displayTitle = !string.IsNullOrWhiteSpace(row.Title)
            ? row.Title!
            : Path.GetFileNameWithoutExtension(row.FileName);
        if (string.IsNullOrWhiteSpace(displayTitle))
        {
            displayTitle = row.FileName;
        }

        string ext = Path.GetExtension(row.Path);
        string format = string.IsNullOrWhiteSpace(ext)
            ? "資料夾"
            : ext.TrimStart('.').ToUpperInvariant();

        var tags = new List<string>();
        if (workTagsMap.TryGetValue(row.AssetId, out var tids))
        {
            foreach (long tid in tids.Take(5))
            {
                if (tagDisplayMap.TryGetValue(tid, out var pair))
                {
                    tags.Add(pair.DisplayName);
                }
            }
        }

        string author = !string.IsNullOrWhiteSpace(row.AuthorName)
            ? row.AuthorName!
            : (FilenameMetadataParser.ParseWorkName(row.FileName).AuthorMainName ?? string.Empty);

        return new QuickSearchHit(
            AssetId: row.AssetId,
            Path: row.Path,
            Title: displayTitle,
            FileName: row.FileName,
            AuthorName: author,
            FormatLabel: format,
            PageCount: row.PageCount,
            CoverThumbKey: row.CoverThumbKey,
            ReadStatus: (ReadStatus)row.ReadStatus,
            DisplayTags: tags,
            Score: score);
    }

    private static Dictionary<long, List<string>> BuildAuthorAliasMap(ExploreCorpusSnapshot snapshot)
    {
        var map = new Dictionary<long, List<string>>();
        foreach (var alias in snapshot.AuthorAliases)
        {
            if (string.IsNullOrWhiteSpace(alias.Name))
            {
                continue;
            }

            if (!map.TryGetValue(alias.AuthorId, out var list))
            {
                list = [];
                map[alias.AuthorId] = list;
            }
            list.Add(alias.Name);
        }

        return map;
    }

    private static Dictionary<long, (string RawName, string DisplayName)> BuildTagDisplayMap(ExploreCorpusSnapshot snapshot)
    {
        var map = new Dictionary<long, (string, string)>(snapshot.Tags.Count);
        foreach (var tag in snapshot.Tags)
        {
            string display = !string.IsNullOrWhiteSpace(tag.TranslatedName) ? tag.TranslatedName! : tag.Name;
            map[tag.Id] = (tag.Name, display);
        }

        return map;
    }

    private static Dictionary<long, List<long>> BuildWorkTagsMap(ExploreCorpusSnapshot snapshot)
    {
        var map = new Dictionary<long, List<long>>();
        foreach (var link in snapshot.AssetTags)
        {
            if (!map.TryGetValue(link.AssetId, out var list))
            {
                list = [];
                map[link.AssetId] = list;
            }
            list.Add(link.TagId);
        }

        return map;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
