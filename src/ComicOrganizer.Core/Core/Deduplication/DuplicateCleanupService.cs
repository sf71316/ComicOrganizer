using System.Runtime.InteropServices;
using ComicOrganizer.App.Models;

namespace ComicOrganizer.App.Core;

/// <summary>單筆待移除重複作品請求（可指明要繼承紀錄的保留目標路徑）。</summary>
public sealed record DuplicateRemovalItem(
    string RemovePath,
    string? KeepPath,
    bool IsFolder,
    long EstimatedBytes = 0);

/// <summary>重複作品安全移除結果摘要。</summary>
public sealed record DuplicateCleanupResult(
    int RemovedCount,
    int FailedCount,
    int MergedTagsCount,
    int MergedBookmarksCount,
    int VisualIndexRemovedCount,
    long ReclaimedBytes,
    IReadOnlyList<string> Errors);

/// <summary>安全刪除（移至作業系統資源回收筒）介面，便於測試隔離而不污染本機資源回收筒。</summary>
public interface IFileRecycleBinService
{
    void MoveToRecycleBin(string path, bool isDirectory);
}

/// <summary>
/// Windows 原生 <c>SHFileOperationW</c>（<c>FOF_ALLOWUNDO</c>）資源回收筒實作，不依賴 WinForms 或 VisualBasic 組件。
/// </summary>
public sealed class WindowsRecycleBinService : IFileRecycleBinService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT fileOp);

    public void MoveToRecycleBin(string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath = Path.GetFullPath(path);
        if (isDirectory ? !Directory.Exists(fullPath) : !File.Exists(fullPath))
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            if (isDirectory)
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else
            {
                File.Delete(fullPath);
            }

            return;
        }

        // SHFileOperationW 要求雙重 NUL 結尾
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = fullPath + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };

        int code = SHFileOperationW(ref op);
        if (code != 0 || op.fAnyOperationsAborted)
        {
            throw new IOException($"無法移至資源回收筒（Win32 錯誤碼 0x{code:X}）：{fullPath}");
        }
    }
}

/// <summary>
/// 重複作品安全清理服務：
/// 1. 移除前可將被刪本的標籤、書籤與閱讀紀錄合併移轉至保留本（只補不覆寫保留本既有欄位）。
/// 2. 實體檔案／資料夾一律移至 Windows 資源回收筒。
/// 3. 同步清除 <c>cache.db</c>、<c>thumbs/</c> 縮圖與 <c>visual_index.db</c> 向量標記。
/// </summary>
public sealed class DuplicateCleanupService
{
    private readonly IAssetMetaStore _store;
    private readonly IThumbStore? _thumbStore;
    private readonly IVisualDuplicateIndexBridge? _visualBridge;
    private readonly IFileRecycleBinService _recycleBin;
    private readonly bool _isReadOnlyDatabase;

    public DuplicateCleanupService(
        IAssetMetaStore store,
        IThumbStore? thumbStore = null,
        IVisualDuplicateIndexBridge? visualBridge = null,
        IFileRecycleBinService? recycleBin = null,
        bool isReadOnlyDatabase = false)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _thumbStore = thumbStore;
        _visualBridge = visualBridge;
        _recycleBin = recycleBin ?? new WindowsRecycleBinService();
        _isReadOnlyDatabase = isReadOnlyDatabase;
    }

    public DuplicateCleanupResult RemoveDuplicates(
        IReadOnlyList<DuplicateRemovalItem> items,
        bool mergeMetadataToKeep = true,
        IProgress<(int Done, int Total, string CurrentName)>? progress = null,
        CancellationToken ct = default)
    {
        if (_isReadOnlyDatabase)
        {
            return new DuplicateCleanupResult(
                0,
                items.Count,
                0,
                0,
                0,
                0,
                ["共用資料庫目前為唯讀模式，已攔截重複作品移除操作。"]);
        }

        int removed = 0;
        int failed = 0;
        int mergedTags = 0;
        int mergedBookmarks = 0;
        int visualRemoved = 0;
        long reclaimedBytes = 0;
        var errors = new List<string>();

        // 去重待刪路徑，並禁止同時刪除保留目標
        var uniqueItems = items
            .Where(x => !string.IsNullOrWhiteSpace(x.RemovePath))
            .GroupBy(x => NormalizePath(x.RemovePath), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        for (int i = 0; i < uniqueItems.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = uniqueItems[i];
            string displayName = Path.GetFileName(item.RemovePath);
            progress?.Report((i + 1, uniqueItems.Count, displayName));

            if (!string.IsNullOrWhiteSpace(item.KeepPath)
                && string.Equals(NormalizePath(item.RemovePath), NormalizePath(item.KeepPath), StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                errors.Add($"略過無效操作（移除路徑與保留路徑相同）：{item.RemovePath}");
                continue;
            }

            try
            {
                var removeAsset = _store.Get(item.RemovePath);
                string? thumbKeyToDelete = removeAsset?.CoverThumbKey;
                long actualBytes = MeasureBytesBeforeDelete(item.RemovePath, item.IsFolder, item.EstimatedBytes);

                // 1. 先進行標籤、書籤與閱讀紀錄合併（失敗不刪檔，避免遺失紀錄）
                if (mergeMetadataToKeep && !string.IsNullOrWhiteSpace(item.KeepPath))
                {
                    var (tCount, bCount) = MergeMetadataToKeepWork(item.RemovePath, item.KeepPath);
                    mergedTags += tCount;
                    mergedBookmarks += bCount;
                }

                // 2. 將實體檔案或資料夾移至 Windows 資源回收筒
                _recycleBin.MoveToRecycleBin(item.RemovePath, item.IsFolder);

                // 3. 同步清除 cache.db（ON DELETE CASCADE 會清 meta / tags / bookmarks / thumb row）
                _store.Delete(item.RemovePath);

                // 4. 清除縮圖快取檔
                if (_thumbStore != null && !string.IsNullOrWhiteSpace(thumbKeyToDelete))
                {
                    try
                    {
                        _thumbStore.Delete(thumbKeyToDelete);
                    }
                    catch
                    {
                    }
                }

                // 5. 同步標記刪除 visual_index.db 對應向量
                if (_visualBridge != null && _visualBridge.TrySoftDeleteWork(item.RemovePath))
                {
                    visualRemoved++;
                }

                removed++;
                reclaimedBytes += actualBytes;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{displayName}：{ex.Message}");
            }
        }

        return new DuplicateCleanupResult(
            removed,
            failed,
            mergedTags,
            mergedBookmarks,
            visualRemoved,
            reclaimedBytes,
            errors);
    }

    private (int MergedTags, int MergedBookmarks) MergeMetadataToKeepWork(string removePath, string keepPath)
    {
        long? srcAssetId = _store.GetAssetId(removePath);
        long? keepAssetId = _store.GetAssetId(keepPath);
        if (!srcAssetId.HasValue || !keepAssetId.HasValue || srcAssetId.Value == keepAssetId.Value)
        {
            return (0, 0);
        }

        int addedTags = 0;
        int addedBookmarks = 0;

        _store.RunInTransaction(() =>
        {
            // 1. 標籤聯集合併
            var keepTags = _store.ListTagsForAsset(keepAssetId.Value)
                .Select(t => t.Id)
                .ToHashSet();
            foreach (var tag in _store.ListTagsForAsset(srcAssetId.Value))
            {
                if (keepTags.Add(tag.Id))
                {
                    _store.AssociateTag(keepAssetId.Value, tag.Id);
                    addedTags++;
                }
            }

            // 2. 書籤合併（以頁碼去重）
            var keepBookmarkPages = _store.ListBookmarks(keepAssetId.Value)
                .Select(b => b.PageIndex)
                .ToHashSet();
            foreach (var bookmark in _store.ListBookmarks(srcAssetId.Value))
            {
                if (keepBookmarkPages.Add(bookmark.PageIndex))
                {
                    _store.AddBookmark(keepAssetId.Value, bookmark.PageIndex, bookmark.Label);
                    addedBookmarks++;
                }
            }

            // 3. 閱讀紀錄與缺漏欄位合併（不覆寫保留本已有值）
            var srcMeta = _store.GetMetadata(srcAssetId.Value);
            var keepMeta = _store.GetMetadata(keepAssetId.Value);
            if (srcMeta != null)
            {
                var merged = new AssetMetadata
                {
                    AssetId = keepAssetId.Value,
                    AuthorId = keepMeta?.AuthorId ?? srcMeta.AuthorId,
                    Title = !string.IsNullOrWhiteSpace(keepMeta?.Title) ? keepMeta!.Title : srcMeta.Title,
                    Series = !string.IsNullOrWhiteSpace(keepMeta?.Series) ? keepMeta!.Series : srcMeta.Series,
                    ChapterNo = !string.IsNullOrWhiteSpace(keepMeta?.ChapterNo) ? keepMeta!.ChapterNo : srcMeta.ChapterNo,
                    Language = !string.IsNullOrWhiteSpace(keepMeta?.Language) ? keepMeta!.Language : srcMeta.Language,
                    TranslationGroup = !string.IsNullOrWhiteSpace(keepMeta?.TranslationGroup) ? keepMeta!.TranslationGroup : srcMeta.TranslationGroup,
                    PageCount = keepMeta?.PageCount ?? srcMeta.PageCount,
                    Rating = keepMeta?.Rating ?? srcMeta.Rating,
                    ReadStatus = MergeReadStatus(keepMeta?.ReadStatus ?? ReadStatus.Unread, srcMeta.ReadStatus),
                    ReadCount = (keepMeta?.ReadCount ?? 0) + srcMeta.ReadCount,
                    LastRead = MaxNullable(keepMeta?.LastRead, srcMeta.LastRead),
                    ExternalId = !string.IsNullOrWhiteSpace(keepMeta?.ExternalId) ? keepMeta!.ExternalId : srcMeta.ExternalId,
                    ParsedAt = keepMeta?.ParsedAt ?? srcMeta.ParsedAt,
                    LastPage = keepMeta?.LastPage ?? srcMeta.LastPage,
                    ManuallyEdited = (keepMeta?.ManuallyEdited ?? false) || srcMeta.ManuallyEdited,
                };
                _store.UpsertMetadata(merged);
            }
        });

        return (addedTags, addedBookmarks);
    }

    private static ReadStatus MergeReadStatus(ReadStatus keep, ReadStatus removed)
    {
        if (keep == ReadStatus.Completed || removed == ReadStatus.Completed)
        {
            return ReadStatus.Completed;
        }

        if (keep == ReadStatus.Reading || removed == ReadStatus.Reading)
        {
            return ReadStatus.Reading;
        }

        if (keep != ReadStatus.Unread)
        {
            return keep;
        }

        return removed;
    }

    private static long? MaxNullable(long? a, long? b)
    {
        if (!a.HasValue) return b;
        if (!b.HasValue) return a;
        return Math.Max(a.Value, b.Value);
    }

    private static long MeasureBytesBeforeDelete(string path, bool isFolder, long fallbackBytes)
    {
        try
        {
            if (isFolder && Directory.Exists(path))
            {
                long sum = 0;
                foreach (var fi in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    sum += fi.Length;
                }

                return sum;
            }

            if (!isFolder && File.Exists(path))
            {
                return new FileInfo(path).Length;
            }
        }
        catch
        {
        }

        return Math.Max(0L, fallbackBytes);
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
