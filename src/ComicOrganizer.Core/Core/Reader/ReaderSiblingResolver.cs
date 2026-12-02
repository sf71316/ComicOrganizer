namespace ComicOrganizer.App.Core;

/// <summary>同目錄相鄰可讀作品項目。</summary>
public sealed record ReaderSiblingWork(string Path, string DisplayName);

/// <summary>同父目錄可讀作品清單與目前作品位置。</summary>
public sealed record ReaderSiblingContext(
    IReadOnlyList<ReaderSiblingWork> Items,
    int CurrentIndex)
{
    public static ReaderSiblingContext Empty { get; } = new(Array.Empty<ReaderSiblingWork>(), -1);

    public ReaderSiblingWork? Previous => CurrentIndex > 0 && CurrentIndex < Items.Count
        ? Items[CurrentIndex - 1]
        : null;

    public ReaderSiblingWork? Next => CurrentIndex >= 0 && CurrentIndex + 1 < Items.Count
        ? Items[CurrentIndex + 1]
        : null;

    public bool HasSiblings => Items.Count > 1 && CurrentIndex >= 0;
}

/// <summary>
/// 解析目前閱讀作品所在父資料夾內的所有相鄰可讀作品（支援壓縮檔、PDF 與直接含圖子資料夾），
/// 依 <see cref="NaturalStringComparer"/> 自然排序定位上一本與下一本。
/// </summary>
public static class ReaderSiblingResolver
{
    public static ReaderSiblingContext Resolve(string? currentSourcePath)
    {
        if (string.IsNullOrWhiteSpace(currentSourcePath))
        {
            return ReaderSiblingContext.Empty;
        }

        string normalizedCurrent = NormalizePath(currentSourcePath);
        string? parentDir = Path.GetDirectoryName(normalizedCurrent);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return ReaderSiblingContext.Empty;
        }

        var candidates = new List<ReaderSiblingWork>();

        try
        {
            foreach (string file in Directory.EnumerateFiles(parentDir))
            {
                if (!SupportedExtensions.BuiltInReader.Contains(Path.GetExtension(file)))
                {
                    continue;
                }

                string norm = NormalizePath(file);
                string displayName = Path.GetFileNameWithoutExtension(norm);
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = Path.GetFileName(norm);
                }

                candidates.Add(new ReaderSiblingWork(norm, displayName));
            }
        }
        catch
        {
        }

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(parentDir))
            {
                string norm = NormalizePath(dir);
                string dirName = Path.GetFileName(norm);
                if (string.IsNullOrWhiteSpace(dirName)
                    || dirName.StartsWith('.')
                    || string.Equals(dirName, "thumbs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isCurrent = string.Equals(norm, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
                if (isCurrent || IsReadableImageFolder(norm))
                {
                    candidates.Add(new ReaderSiblingWork(norm, dirName));
                }
            }
        }
        catch
        {
        }

        if (candidates.Count == 0)
        {
            return ReaderSiblingContext.Empty;
        }

        candidates.Sort((a, b) =>
        {
            int cmp = NaturalStringComparer.Instance.Compare(a.DisplayName, b.DisplayName);
            if (cmp != 0)
            {
                return cmp;
            }

            return NaturalStringComparer.Instance.Compare(a.Path, b.Path);
        });

        int currentIdx = candidates.FindIndex(c =>
            string.Equals(c.Path, normalizedCurrent, StringComparison.OrdinalIgnoreCase));

        return new ReaderSiblingContext(candidates, currentIdx);
    }

    /// <summary>
    /// 判斷資料夾是否直接內含漫畫頁面圖片（排除只有單張 cover.* 的分類／作者容器夾）。
    /// </summary>
    internal static bool IsReadableImageFolder(string folderPath)
    {
        try
        {
            int imageCount = 0;
            bool hasNonCoverImage = false;
            foreach (string file in Directory.EnumerateFiles(folderPath))
            {
                if (!SupportedExtensions.IsImage(file))
                {
                    continue;
                }

                imageCount++;
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!string.Equals(stem, "cover", StringComparison.OrdinalIgnoreCase))
                {
                    hasNonCoverImage = true;
                }

                if (imageCount >= 2 || hasNonCoverImage)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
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

public enum ReaderBoundaryDirection
{
    Previous,
    Next
}

public readonly record struct ReaderBoundaryAttemptResult(
    bool ShouldSwitch,
    ReaderSiblingWork? TargetWork,
    string? HintMessage);

/// <summary>
/// 閱讀器末頁／首頁跨本翻頁之兩段確認狀態機：
/// 首次到達邊界時顯示浮動提示，於確認視窗內再次同方向翻頁才執行切換。
/// </summary>
public sealed class ReaderBoundaryNavigationGuard
{
    private readonly TimeSpan _confirmWindow;
    private readonly Func<DateTime> _utcNowProvider;

    private ReaderBoundaryDirection? _pendingDirection;
    private DateTime _pendingAtUtc;

    public ReaderBoundaryNavigationGuard(
        TimeSpan? confirmWindow = null,
        Func<DateTime>? utcNowProvider = null)
    {
        _confirmWindow = confirmWindow ?? TimeSpan.FromSeconds(4);
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public ReaderBoundaryAttemptResult TryAdvance(
        ReaderBoundaryDirection direction,
        ReaderSiblingWork? targetWork)
    {
        DateTime now = _utcNowProvider();
        if (targetWork == null)
        {
            Reset();
            string msg = direction == ReaderBoundaryDirection.Next
                ? "已達最後一頁（同目錄無下一本）"
                : "已達第一頁（同目錄無上一本）";
            return new ReaderBoundaryAttemptResult(false, null, msg);
        }

        if (_pendingDirection == direction && (now - _pendingAtUtc) <= _confirmWindow)
        {
            Reset();
            return new ReaderBoundaryAttemptResult(true, targetWork, null);
        }

        _pendingDirection = direction;
        _pendingAtUtc = now;
        string prompt = direction == ReaderBoundaryDirection.Next
            ? $"已達最後一頁，再按一次切至下一本：《{targetWork.DisplayName}》"
            : $"已達第一頁，再按一次切至上一本：《{targetWork.DisplayName}》";
        return new ReaderBoundaryAttemptResult(false, targetWork, prompt);
    }

    public void Reset()
    {
        _pendingDirection = null;
        _pendingAtUtc = DateTime.MinValue;
    }
}
