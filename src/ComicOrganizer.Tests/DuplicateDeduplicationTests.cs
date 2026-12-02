using System.IO.Compression;
using ComicOrganizer.App.Core;
using ComicOrganizer.App.Models;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.Avalonia.ViewModels;
using ComicOrganizer.Avalonia.Views;
using ComicOrganizer.VisualSearch;
using SkiaSharp;
using Xunit;

namespace ComicOrganizer.Tests;

/// <summary>
/// 重複作品三層漏斗偵測引擎、智慧推薦保留、安全資源回收筒移除與 Metadata 合併之單元測試。
/// </summary>
public sealed class DuplicateDeduplicationTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ComicOrg_Dedup_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static byte[] CreatePatternPngBytes(int width, int height, int variantSeed)
    {
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(245, 240, 232));

        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(width, height),
            variantSeed == 0
                ? [new SKColor(30, 58, 138), new SKColor(234, 179, 8)]
                : [new SKColor(153, 27, 27), new SKColor(20, 184, 166)],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(new SKRect(width * 0.1f, height * 0.1f, width * 0.9f, height * 0.55f), paint);

        using var shapePaint = new SKPaint
        {
            Color = variantSeed == 0 ? new SKColor(15, 23, 42) : new SKColor(250, 204, 21),
            IsAntialias = true
        };
        if (variantSeed == 0)
        {
            canvas.DrawCircle(width * 0.35f, height * 0.75f, width * 0.18f, shapePaint);
            canvas.DrawRect(new SKRect(width * 0.58f, height * 0.62f, width * 0.85f, height * 0.9f), shapePaint);
        }
        else
        {
            canvas.DrawRect(new SKRect(width * 0.12f, height * 0.65f, width * 0.45f, height * 0.92f), shapePaint);
            canvas.DrawCircle(width * 0.72f, height * 0.78f, width * 0.15f, shapePaint);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 90);
        return encoded.ToArray();
    }

    private static string CreateZipComic(string zipPath, params (string Name, byte[] Bytes)[] pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, bytes) in pages)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
            using var s = entry.Open();
            s.Write(bytes, 0, bytes.Length);
        }

        return zipPath;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class FakeRecycleBinService : IFileRecycleBinService
    {
        public List<(string Path, bool IsDirectory)> Recycled { get; } = [];

        public void MoveToRecycleBin(string path, bool isDirectory)
        {
            Recycled.Add((path, isDirectory));
            if (isDirectory && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (!isDirectory && File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void DuplicateDetection_ThreeTierFunnel_DetectsExactVisualAndTitle_WithoutVolumeFalsePositives()
    {
        var temp = CreateTempDir("ThreeTier");
        var libDir = Path.Combine(temp, "Lib");
        using var store = new SqliteAssetMetaStore(Path.Combine(temp, "cache.db"));
        var thumbStore = new FileSystemThumbStore(Path.Combine(temp, "thumbs"));

        // ── Tier 1：完全相同 ZIP 兩份 ──
        var imgA = CreatePatternPngBytes(600, 840, 0);
        var exact1 = CreateZipComic(Path.Combine(libDir, "FolderA", "ExactWork.cbz"), ("01.png", imgA));
        var exact2 = Path.Combine(libDir, "FolderB", "ExactWork_Copy.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(exact2)!);
        File.Copy(exact1, exact2);

        // ── Tier 2：同封面不同解析度與語言版本（生肉小圖 vs 繁中大圖）──
        var coverLow = CreatePatternPngBytes(400, 560, 1);
        var coverHigh = CreatePatternPngBytes(1200, 1680, 1);
        var visRaw = CreateZipComic(Path.Combine(libDir, "AuthorV", "[AuthorV] VisualEdition [RAW].cbz"), ("01.png", coverLow));
        var visTw = CreateZipComic(Path.Combine(libDir, "AuthorV", "[AuthorV] VisualEdition [繁體中文].cbz"), ("01.png", coverHigh), ("02.png", coverHigh));

        // ── Tier 3：封面不同但正規化標題＋作者一致，以及不同集數不應誤報（各自含不同內頁避免觸發 Tier 1）──
        var titleA = CreateZipComic(Path.Combine(libDir, "AuthorT", "[AuthorT] 星空冒險物語 [DL版].cbz"), ("01.png", CreatePatternPngBytes(500, 700, 0)), ("02.png", CreatePatternPngBytes(510, 700, 0)));
        var titleB = CreateZipComic(Path.Combine(libDir, "AuthorT", "[AuthorT] 星空冒險物語 [中国翻訳].cbz"), ("01.png", CreatePatternPngBytes(500, 700, 1)), ("02.png", CreatePatternPngBytes(512, 700, 1)));
        var vol1 = CreateZipComic(Path.Combine(libDir, "AuthorS", "[AuthorS] 銀河系列 Vol.1.cbz"), ("01.png", CreatePatternPngBytes(500, 700, 0)), ("02.png", CreatePatternPngBytes(514, 700, 0)));
        var vol2 = CreateZipComic(Path.Combine(libDir, "AuthorS", "[AuthorS] 銀河系列 Vol.2.cbz"), ("01.png", CreatePatternPngBytes(500, 700, 1)), ("02.png", CreatePatternPngBytes(516, 700, 1)));
        var part1 = CreateZipComic(Path.Combine(libDir, "AuthorS", "[AuthorS] 夜幕章節 前篇.cbz"), ("01.png", CreatePatternPngBytes(500, 700, 0)), ("02.png", CreatePatternPngBytes(518, 700, 0)));
        var part2 = CreateZipComic(Path.Combine(libDir, "AuthorS", "[AuthorS] 夜幕章節 後篇.cbz"), ("01.png", CreatePatternPngBytes(500, 700, 1)), ("02.png", CreatePatternPngBytes(520, 700, 1)));

        void Seed(string path, string title, string author, string? lang, int pages, int w, int h, string? thumbKey = null, byte[]? thumbBytes = null)
        {
            if (thumbKey != null && thumbBytes != null)
            {
                thumbStore.Write(thumbKey, thumbBytes);
            }

            store.Upsert(new AssetMeta
            {
                Path = path,
                Name = Path.GetFileName(path),
                IsFolder = false,
                FileSize = new FileInfo(path).Length,
                Mtime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                CoverThumbKey = thumbKey,
                CoverWidth = w,
                CoverHeight = h,
            });
            long assetId = store.GetAssetId(path)!.Value;
            long authorId = store.UpsertAuthor(author);
            store.UpsertMetadata(new AssetMetadata
            {
                AssetId = assetId,
                AuthorId = authorId,
                Title = title,
                Language = lang,
                PageCount = pages,
            });
        }

        Seed(exact1, "ExactWork", "AuthorE", "ja", 1, 600, 840);
        Seed(exact2, "ExactWork", "AuthorE", "ja", 1, 600, 840);
        Seed(visRaw, "VisualEdition Raw", "AuthorV", "ja", 1, 400, 560, "vis_raw_key", coverLow);
        Seed(visTw, "VisualEdition 繁中版", "AuthorV", "zh-TW", 2, 1200, 1680, "vis_tw_key", coverHigh);
        Seed(titleA, "星空冒險物語 [DL版]", "AuthorT", "ja", 1, 500, 700);
        Seed(titleB, "星空冒險物語 [中国翻訳]", "AuthorT", "zh-CN", 1, 500, 700);
        Seed(vol1, "銀河系列 Vol.1", "AuthorS", "ja", 1, 500, 700);
        Seed(vol2, "銀河系列 Vol.2", "AuthorS", "ja", 1, 500, 700);
        Seed(part1, "夜幕章節 前篇", "AuthorS", "ja", 1, 500, 700);
        Seed(part2, "夜幕章節 後篇", "AuthorS", "ja", 1, 500, 700);

        var service = new DuplicateDetectionService(store, thumbStore);

        // 1. 驗證 Tier 1 單獨開啟
        var exactOnly = service.Scan(new DuplicateDetectionOptions(EnableExactHash: true, EnableVisualSimilar: false, EnableTitleSimilar: false));
        var exactGroup = Assert.Single(exactOnly.Groups);
        Assert.Equal(DuplicateMatchTier.ExactHash, exactGroup.Tier);
        Assert.Equal(100.0, exactGroup.ConfidenceScore);
        Assert.Equal(2, exactGroup.Works.Count);

        // 2. 驗證 Tier 2 視覺相似偵測與智慧推薦（推薦保留繁中高畫質版）
        var visualOnly = service.Scan(new DuplicateDetectionOptions(EnableExactHash: false, EnableVisualSimilar: true, EnableTitleSimilar: false));
        var visualGroup = Assert.Single(visualOnly.Groups, g => g.Works.Any(w => w.Path == visTw) && g.Works.Any(w => w.Path == visRaw));
        Assert.Equal(DuplicateMatchTier.VisualSimilar, visualGroup.Tier);
        Assert.Equal(visTw, visualGroup.RecommendedKeep?.Path);
        Assert.Contains("繁中優先", visualGroup.RecommendedKeep!.RecommendReason);

        // 3. 驗證 Tier 3 標題相似偵測，且不同卷數 (Vol.1/Vol.2) 與前後篇不誤報
        var titleOnly = service.Scan(new DuplicateDetectionOptions(EnableExactHash: false, EnableVisualSimilar: false, EnableTitleSimilar: true));
        Assert.Contains(titleOnly.Groups, g => g.Works.Any(w => w.Path == titleA) && g.Works.Any(w => w.Path == titleB));
        Assert.DoesNotContain(titleOnly.Groups, g => g.Works.Any(w => w.Path == vol1) && g.Works.Any(w => w.Path == vol2));
        Assert.DoesNotContain(titleOnly.Groups, g => g.Works.Any(w => w.Path == part1) && g.Works.Any(w => w.Path == part2));
    }

    [Fact]
    public void DuplicateCleanupService_RecyclesFile_MergesMetadata_AndCleansCacheThumbsAndVisualIndex()
    {
        var temp = CreateTempDir("Cleanup");
        var dataDir = Path.Combine(temp, "Data");
        Directory.CreateDirectory(dataDir);

        using var store = new SqliteAssetMetaStore(Path.Combine(dataDir, "cache.db"));
        var thumbStore = new FileSystemThumbStore(Path.Combine(dataDir, "thumbs"));
        var visualPaths = new VisualSearchPaths(dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(visualPaths.DatabasePath)!);

        var bytesLow = CreatePatternPngBytes(400, 560, 0);
        var bytesHigh = CreatePatternPngBytes(900, 1260, 0);
        var oldPath = CreateZipComic(Path.Combine(temp, "Lib", "OldRaw.cbz"), ("01.png", bytesLow));
        var keepPath = CreateZipComic(Path.Combine(temp, "Lib", "NewTw.cbz"), ("01.png", bytesHigh));

        thumbStore.Write("old_thumb_key", bytesLow);
        thumbStore.Write("keep_thumb_key", bytesHigh);

        store.Upsert(new AssetMeta { Path = oldPath, Name = "OldRaw.cbz", IsFolder = false, FileSize = new FileInfo(oldPath).Length, CoverThumbKey = "old_thumb_key" });
        store.Upsert(new AssetMeta { Path = keepPath, Name = "NewTw.cbz", IsFolder = false, FileSize = new FileInfo(keepPath).Length, CoverThumbKey = "keep_thumb_key" });

        long oldId = store.GetAssetId(oldPath)!.Value;
        long keepId = store.GetAssetId(keepPath)!.Value;
        long authorId = store.UpsertAuthor("TestArtist");
        long tagKeep = store.UpsertTag("maid");
        long tagOldOnly = store.UpsertTag("schoolgirl");

        store.AssociateTag(keepId, tagKeep);
        store.AssociateTag(oldId, tagKeep);
        store.AssociateTag(oldId, tagOldOnly);
        store.AddBookmark(keepId, 2, "既有書籤");
        store.AddBookmark(oldId, 2, "重複頁書籤");
        store.AddBookmark(oldId, 9, "舊版精華頁");

        store.UpsertMetadata(new AssetMetadata
        {
            AssetId = oldId,
            AuthorId = authorId,
            Title = "Old Title",
            Rating = 5,
            ReadStatus = ReadStatus.Completed,
            ReadCount = 3,
            LastRead = 2000,
            LastPage = 12,
        });
        store.UpsertMetadata(new AssetMetadata
        {
            AssetId = keepId,
            AuthorId = authorId,
            Title = "Keep Title",
            ReadStatus = ReadStatus.Unread,
            ReadCount = 1,
            LastRead = 1000,
        });

        // 在 visual_index.db 建立舊版索引紀錄，確認清理時會同步移除
        using (var vdb = new VisualIndexDatabase(visualPaths.DatabasePath, readOnly: false))
        {
            long mangaId = vdb.UpsertManga(oldPath, "OldRaw", "fp_old_123", 1);
            vdb.InsertStyleVectorsBatch(mangaId, 0, [(VisualStyleVariant)0]);
        }

        var bridge = new VisualDuplicateIndexBridge(dataDir);
        Assert.True(bridge.LoadKnownFingerprints().ContainsKey(Path.GetFullPath(oldPath)));

        // 1. 唯讀模式保護：拒絕刪除且不改動任何檔案或資料庫
        var fakeBin = new FakeRecycleBinService();
        var roCleanup = new DuplicateCleanupService(store, thumbStore, bridge, fakeBin, isReadOnlyDatabase: true);
        var roResult = roCleanup.RemoveDuplicates([new DuplicateRemovalItem(oldPath, keepPath, IsFolder: false)]);
        Assert.Equal(0, roResult.RemovedCount);
        Assert.Equal(1, roResult.FailedCount);
        Assert.Empty(fakeBin.Recycled);
        Assert.True(File.Exists(oldPath));

        // 2. 正常模式安全清理 + Metadata 合併
        var cleanup = new DuplicateCleanupService(store, thumbStore, bridge, fakeBin, isReadOnlyDatabase: false);
        var result = cleanup.RemoveDuplicates([new DuplicateRemovalItem(oldPath, keepPath, IsFolder: false)], mergeMetadataToKeep: true);

        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(1, result.MergedTagsCount);
        Assert.Equal(1, result.MergedBookmarksCount);
        Assert.Equal(1, result.VisualIndexRemovedCount);
        Assert.Single(fakeBin.Recycled);
        Assert.False(File.Exists(oldPath));
        Assert.Null(store.Get(oldPath));
        Assert.Null(thumbStore.OpenRead("old_thumb_key"));

        // 確認保留本已繼承標籤、書籤與閱讀次數/狀態，且未覆寫既有 Title
        var keepTags = store.ListTagsForAsset(keepId).Select(t => t.Name).ToHashSet();
        Assert.Contains("maid", keepTags);
        Assert.Contains("schoolgirl", keepTags);

        var keepBookmarks = store.ListBookmarks(keepId);
        Assert.Equal(2, keepBookmarks.Count);
        Assert.Contains(keepBookmarks, b => b.PageIndex == 9 && b.Label == "舊版精華頁");

        var keepMeta = store.GetMetadata(keepId)!;
        Assert.Equal("Keep Title", keepMeta.Title);
        Assert.Equal(5, keepMeta.Rating);
        Assert.Equal(ReadStatus.Completed, keepMeta.ReadStatus);
        Assert.Equal(4, keepMeta.ReadCount);
        Assert.Equal(2000, keepMeta.LastRead);
        Assert.Equal(12, keepMeta.LastPage);

        // 確認 visual_index.db 已移除舊版記錄
        Assert.False(bridge.LoadKnownFingerprints().ContainsKey(Path.GetFullPath(oldPath)));
    }

    [Fact]
    public async Task DataManagementPageViewModel_DeduplicationTab_ScansFiltersMarksAndRemovesSafely()
    {
        var temp = CreateTempDir("DmDedupVm");
        var dataDir = Path.Combine(temp, "Data");
        Directory.CreateDirectory(dataDir);

        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        using var coverService = new SkiaCoverService(ctx.ThumbStore);

        var bytesA = CreatePatternPngBytes(640, 900, 0);
        var path1 = CreateZipComic(Path.Combine(temp, "Lib", "A", "DuplicateBook [RAW].cbz"), ("01.png", bytesA));
        var path2 = Path.Combine(temp, "Lib", "B", "DuplicateBook [繁體中文].cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path2)!);
        File.Copy(path1, path2);

        ctx.MetaStore.Upsert(new AssetMeta { Path = path1, Name = Path.GetFileName(path1), IsFolder = false, FileSize = new FileInfo(path1).Length });
        ctx.MetaStore.Upsert(new AssetMeta { Path = path2, Name = Path.GetFileName(path2), IsFolder = false, FileSize = new FileInfo(path2).Length });

        long id1 = ctx.MetaStore.GetAssetId(path1)!.Value;
        long id2 = ctx.MetaStore.GetAssetId(path2)!.Value;
        long tagId = ctx.MetaStore.UpsertTag("dedup_keep_tag");
        ctx.MetaStore.AssociateTag(id1, tagId);
        ctx.MetaStore.UpsertMetadata(new AssetMetadata { AssetId = id1, Title = "DuplicateBook", Language = "ja", PageCount = 1 });
        ctx.MetaStore.UpsertMetadata(new AssetMetadata { AssetId = id2, Title = "DuplicateBook", Language = "zh-TW", PageCount = 1 });

        using var vm = new DataManagementPageViewModel(
            ctx,
            coverService,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; },
            autoLoad: false);

        // 1. 執行三層掃描並確認檢出 1 組完全相同重複
        await vm.ScanDuplicatesAsync();
        var group = Assert.Single(vm.VisibleDuplicateGroups);
        Assert.Equal(DuplicateMatchTier.ExactHash, group.Tier);
        Assert.Equal(2, group.Works.Count);

        // 篩選至「視覺相似」時隱藏，切回「全部」恢復
        vm.SetDedupTierFilterCommand.Execute("2");
        Assert.Empty(vm.VisibleDuplicateGroups);
        vm.SetDedupTierFilterCommand.Execute("0");
        Assert.Single(vm.VisibleDuplicateGroups);

        // 2. 一鍵勾選非推薦版本（會勾選日文版 path1，保留繁中版 path2）
        vm.MarkAllNonRecommendedDuplicatesCommand.Execute(null);
        Assert.Equal(1, vm.SelectedDedupRemovalCount);
        Assert.True(vm.CanRunDedupRemoval);

        // 3. 觸發二次確認並使用測試替身執行清理
        vm.RequestRemoveSelectedDuplicatesCommand.Execute(null);
        Assert.True(vm.IsDedupConfirmPending);

        var fakeBin = new FakeRecycleBinService();
        var result = await vm.ExecuteSelectedDuplicateRemovalsAsync(fakeBin);
        Assert.NotNull(result);
        Assert.Equal(1, result!.RemovedCount);
        Assert.Equal(1, result.MergedTagsCount);
        Assert.False(vm.IsDedupConfirmPending);
        Assert.Empty(vm.VisibleDuplicateGroups);
        Assert.False(File.Exists(path1));
        Assert.True(File.Exists(path2));
        Assert.Contains(ctx.MetaStore.ListTagsForAsset(id2), t => t.Name == "dedup_keep_tag");
        Assert.Equal(0, vm.SelectedDedupRemovalCount);
        Assert.False(vm.HasDuplicateGroups);
    }
}
