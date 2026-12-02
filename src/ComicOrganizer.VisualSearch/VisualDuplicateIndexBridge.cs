using ComicOrganizer.App.Core;

namespace ComicOrganizer.VisualSearch;

/// <summary>
/// 連結 <see cref="VisualIndexDatabase"/> 與 Core 去重服務之橋接實作：
/// - 掃描階段以唯讀模式直讀 <c>visual_index.db</c> 的既有 <c>XxHash3</c> 指紋，免重複讀檔。
/// - 清理階段將被刪除作品於 <c>visual_index.db</c> 對應的分鏡／整頁／畫風向量標記軟刪除。
/// </summary>
public sealed class VisualDuplicateIndexBridge : IVisualDuplicateIndexBridge
{
    private readonly VisualSearchPaths _paths;

    public VisualDuplicateIndexBridge(string dataDirectory)
    {
        _paths = new VisualSearchPaths(dataDirectory);
    }

    public IReadOnlyDictionary<string, string> LoadKnownFingerprints()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_paths.DatabasePath))
        {
            return map;
        }

        try
        {
            using var db = new VisualIndexDatabase(_paths.DatabasePath, readOnly: true);
            foreach (var manga in db.ListAllMangas())
            {
                if (!string.IsNullOrWhiteSpace(manga.Path) && !string.IsNullOrWhiteSpace(manga.Fingerprint))
                {
                    map[NormalizePath(manga.Path)] = manga.Fingerprint;
                }
            }
        }
        catch
        {
        }

        return map;
    }

    public IReadOnlyList<(string PathA, string PathB, double Similarity)> FindVisualDuplicates(
        IReadOnlyCollection<string> candidatePaths,
        CancellationToken ct)
    {
        // 目前由封面 64-bit dHash 提供免 VRAM 毫秒級全庫比對，避免掃描期間觸發 USearch/DirectML 顯卡載入。
        return Array.Empty<(string, string, double)>();
    }

    public bool TrySoftDeleteWork(string workPath)
    {
        if (string.IsNullOrWhiteSpace(workPath) || !File.Exists(_paths.DatabasePath))
        {
            return false;
        }

        try
        {
            using var db = new VisualIndexDatabase(_paths.DatabasePath, readOnly: false);
            var manga = db.GetMangaByPath(workPath);
            if (manga == null)
            {
                string norm = NormalizePath(workPath);
                manga = db.ListAllMangas().FirstOrDefault(m =>
                    string.Equals(NormalizePath(m.Path), norm, StringComparison.OrdinalIgnoreCase));
            }

            if (manga == null)
            {
                return false;
            }

            db.MarkMangaStyleVectorsDeleted(manga.Id, removeRows: true);
            db.MarkMangaVectorsDeleted(manga.Id, removeMangaRow: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
    {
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
}
