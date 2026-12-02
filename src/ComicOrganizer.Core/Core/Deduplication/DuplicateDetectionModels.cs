using ComicOrganizer.App.Models;

namespace ComicOrganizer.App.Core;

/// <summary>重複作品偵測層級。</summary>
public enum DuplicateMatchTier
{
    /// <summary>Tier 1：檔案大小與內容雜湊完全一致。</summary>
    ExactHash = 1,

    /// <summary>Tier 2：封面感知雜湊（dHash）或圖搜漫向量高度相似（不同畫質／語言／封裝版本）。</summary>
    VisualSimilar = 2,

    /// <summary>Tier 3：剝除括號雜訊後的正規化標題與作者高度相似。</summary>
    TitleSimilar = 3,
}

/// <summary>重複作品掃描選項（三層漏斗可各自開關）。</summary>
public sealed record DuplicateDetectionOptions(
    bool EnableExactHash = true,
    bool EnableVisualSimilar = true,
    bool EnableTitleSimilar = true,
    int VisualMaxHammingDistance = 8,
    int TitleMinSimilarity = 86,
    int MinNormalizedTitleLength = 3);

/// <summary>重複群組內的單筆作品候選資訊。</summary>
public sealed record DuplicateWorkCandidate(
    long AssetId,
    string Path,
    string Name,
    bool IsFolder,
    string FormatLabel,
    long FileSizeBytes,
    int? PageCount,
    int? CoverWidth,
    int? CoverHeight,
    string? CoverThumbKey,
    string? Title,
    string? AuthorName,
    string? Language,
    ReadStatus ReadStatus,
    int ReadCount,
    int BookmarkCount,
    int TagCount,
    bool ManuallyEdited,
    int QualityScore,
    bool IsRecommendedKeep,
    string RecommendReason);

/// <summary>單組重複作品偵測結果。</summary>
public sealed record DuplicateGroup(
    string GroupId,
    DuplicateMatchTier Tier,
    double ConfidenceScore,
    string MatchSummary,
    IReadOnlyList<DuplicateWorkCandidate> Works)
{
    public DuplicateWorkCandidate? RecommendedKeep
        => Works.FirstOrDefault(w => w.IsRecommendedKeep) ?? Works.FirstOrDefault();

    public long PotentialReclaimBytes
        => Works.Where(w => !w.IsRecommendedKeep).Sum(w => Math.Max(0L, w.FileSizeBytes));
}

/// <summary>重複作品掃描階段進度。</summary>
public sealed record DuplicateScanProgress(
    string Phase,
    int Processed,
    int Total,
    int GroupsFound);

/// <summary>完整重複偵測報告。</summary>
public sealed record DuplicateScanReport(
    int ScannedWorkCount,
    IReadOnlyList<DuplicateGroup> Groups,
    TimeSpan Elapsed)
{
    public int ExactGroupCount => Groups.Count(g => g.Tier == DuplicateMatchTier.ExactHash);
    public int VisualGroupCount => Groups.Count(g => g.Tier == DuplicateMatchTier.VisualSimilar);
    public int TitleGroupCount => Groups.Count(g => g.Tier == DuplicateMatchTier.TitleSimilar);
    public long TotalPotentialReclaimBytes => Groups.Sum(g => g.PotentialReclaimBytes);
}

/// <summary>
/// 讓純 Core 層在不直接相依 <c>ComicOrganizer.VisualSearch</c> 的情況下，
/// 選配性地讀取 <c>visual_index.db</c> 既有指紋、補充視覺相似配對，並於清理時同步刪除視覺索引記錄。
/// </summary>
public interface IVisualDuplicateIndexBridge
{
    /// <summary>讀取圖搜漫索引中已知的「正規化路徑 → XxHash3 指紋」對照表。</summary>
    IReadOnlyDictionary<string, string> LoadKnownFingerprints();

    /// <summary>依既有圖搜漫索引尋找高相似度之視覺重複作品配對（可回空清單）。</summary>
    IReadOnlyList<(string PathA, string PathB, double Similarity)> FindVisualDuplicates(
        IReadOnlyCollection<string> candidatePaths,
        CancellationToken ct);

    /// <summary>檔案被移除後同步將 <c>visual_index.db</c> 對應作品標記軟刪除。</summary>
    bool TrySoftDeleteWork(string workPath);
}
