using System.Reflection;
using Avalonia.Controls;
using ComicOrganizer.App.Core;
using ComicOrganizer.App.Models;
using ComicOrganizer.App.UI;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.Avalonia.ViewModels;
using ComicOrganizer.Avalonia.Views.Controls;
using SkiaSharp;
using Xunit;

namespace ComicOrganizer.Tests;

/// <summary>
/// 閱讀器雙頁封面偏移、橫向跨頁寬圖自動對齊與同目錄上下話接續之單元測試。
/// </summary>
public sealed class ReaderSpreadAndSiblingTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ComicOrg_ReaderFlow_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static void WritePng(string path, int width, int height)
    {
        using var bmp = new SKBitmap(width, height);
        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 80);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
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

    [Fact]
    public void DualPageSpreadPlanner_CoverStandaloneOffAndOn_ProducesExpectedSpreadsAndSteps()
    {
        // 1. 封面併排（coverStandalone = false），6 頁：(0,1), (2,3), (4,5)
        var normal = DualPageSpreadPlanner.BuildSpreads(6, coverStandalone: false);
        Assert.Equal(
            [new DualPageSpread(0, 1), new DualPageSpread(2, 3), new DualPageSpread(4, 5)],
            normal);

        Assert.Equal(new DualPageSpread(2, 3), DualPageSpreadPlanner.GetSpreadForPage(6, 3, coverStandalone: false));
        Assert.Equal(2, DualPageSpreadPlanner.GetNextSpreadStartPage(6, 0, coverStandalone: false));
        Assert.Equal(4, DualPageSpreadPlanner.GetNextSpreadStartPage(6, 3, coverStandalone: false));
        Assert.Null(DualPageSpreadPlanner.GetNextSpreadStartPage(6, 4, coverStandalone: false));
        Assert.Null(DualPageSpreadPlanner.GetPrevSpreadStartPage(6, 1, coverStandalone: false));
        Assert.Equal(0, DualPageSpreadPlanner.GetPrevSpreadStartPage(6, 2, coverStandalone: false));

        // 2. 封面獨立（coverStandalone = true），6 頁：(0), (1,2), (3,4), (5)
        var coverSolo = DualPageSpreadPlanner.BuildSpreads(6, coverStandalone: true);
        Assert.Equal(
            [new DualPageSpread(0, null), new DualPageSpread(1, 2), new DualPageSpread(3, 4), new DualPageSpread(5, null)],
            coverSolo);

        Assert.Equal(new DualPageSpread(0, null), DualPageSpreadPlanner.GetSpreadForPage(6, 0, coverStandalone: true));
        Assert.Equal(new DualPageSpread(1, 2), DualPageSpreadPlanner.GetSpreadForPage(6, 2, coverStandalone: true));
        Assert.Equal(1, DualPageSpreadPlanner.GetNextSpreadStartPage(6, 0, coverStandalone: true));
        Assert.Equal(3, DualPageSpreadPlanner.GetNextSpreadStartPage(6, 1, coverStandalone: true));
        Assert.Equal(5, DualPageSpreadPlanner.GetNextSpreadStartPage(6, 4, coverStandalone: true));
        Assert.Null(DualPageSpreadPlanner.GetNextSpreadStartPage(6, 5, coverStandalone: true));
        Assert.Equal(0, DualPageSpreadPlanner.GetPrevSpreadStartPage(6, 1, coverStandalone: true));
        Assert.Equal(3, DualPageSpreadPlanner.GetPrevSpreadStartPage(6, 5, coverStandalone: true));
    }

    [Fact]
    public void DualPageSpreadPlanner_WideSpreadInMiddle_DisplaysSoloAndRealignsFollowingPages()
    {
        // 寬圖門檻檢查
        Assert.True(DualPageSpreadPlanner.IsWidePage(1600, 1000));
        Assert.False(DualPageSpreadPlanner.IsWidePage(1000, 1400));
        Assert.False(DualPageSpreadPlanner.IsWidePage(1000, 1000));

        // 情境 A：封面獨立 + 第 4 頁（index 3）為寬圖 → (0), (1,2), (3), (4,5), (6)
        var spreadsA = DualPageSpreadPlanner.BuildSpreads(7, coverStandalone: true, i => i == 3);
        Assert.Equal(
            [
                new DualPageSpread(0, null),
                new DualPageSpread(1, 2),
                new DualPageSpread(3, null),
                new DualPageSpread(4, 5),
                new DualPageSpread(6, null),
            ],
            spreadsA);

        // 情境 B：封面獨立 + 第 3 頁（index 2）為寬圖 → index 1 不與寬圖擠在一起，自動拆單頁，寬圖後重新對齊
        // (0), (1), (2), (3,4), (5,6)
        var spreadsB = DualPageSpreadPlanner.BuildSpreads(7, coverStandalone: true, i => i == 2);
        Assert.Equal(
            [
                new DualPageSpread(0, null),
                new DualPageSpread(1, null),
                new DualPageSpread(2, null),
                new DualPageSpread(3, 4),
                new DualPageSpread(5, 6),
            ],
            spreadsB);

        Assert.Equal(2, DualPageSpreadPlanner.GetNextSpreadStartPage(7, 1, coverStandalone: true, i => i == 2));
        Assert.Equal(3, DualPageSpreadPlanner.GetNextSpreadStartPage(7, 2, coverStandalone: true, i => i == 2));
        Assert.Equal(2, DualPageSpreadPlanner.GetPrevSpreadStartPage(7, 4, coverStandalone: true, i => i == 2));
    }

    [Fact]
    public void ReaderViewModelAndViewport_HonorsDualPageSpreadFromCoverPreference_AndRealignsAroundWidePages()
    {
        var dataDir = CreateTempDir("Data");
        var comicDir = CreateTempDir("Comic");

        // 6 頁：0(直封面), 1(直), 2(直), 3(橫跨頁寬圖), 4(直), 5(直)
        WritePng(Path.Combine(comicDir, "01.png"), 700, 1000);
        WritePng(Path.Combine(comicDir, "02.png"), 700, 1000);
        WritePng(Path.Combine(comicDir, "03.png"), 700, 1000);
        WritePng(Path.Combine(comicDir, "04.png"), 1600, 1000);
        WritePng(Path.Combine(comicDir, "05.png"), 700, 1000);
        WritePng(Path.Combine(comicDir, "06.png"), 700, 1000);

        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        ctx.SavePreferences(new UserPreferences
        {
            DefaultReaderViewMode = "DualPage",
            DualPageSpreadFromCover = true,
            DefaultReadingDirection = "rtl",
        });

        using var vm = new ReaderViewModel(
            ctx,
            comicDir,
            runOnUiAsync: static action =>
            {
                action();
                return Task.CompletedTask;
            });

        Assert.Equal(ReaderViewMode.DualPage, vm.ViewMode);
        Assert.True(vm.IsDualPageCoverStandalone);
        Assert.True(vm.ShowDualPageCoverToggle);
        Assert.Equal("1 / 6", vm.PageCounterText);

        AvaloniaTestThread.Run(() =>
        {
            var viewport = new SkiaComicViewport
            {
                Pipeline = vm.Pipeline,
                ViewMode = vm.ViewMode,
                IsRightToLeft = vm.IsRightToLeft,
                IsDualPageCoverStandalone = vm.IsDualPageCoverStandalone,
            };
            viewport.CurrentPageChanged += p => vm.NotifyViewportPageChanged(p);
            viewport.GoToPage(vm.CurrentPageIndex);

            // 封面 (0) → (1,2) → 寬圖 (3) → (4,5)
            viewport.NextSpreadOrPage();
            Assert.Equal(1, viewport.CurrentPageIndex);
            Assert.Equal("2-3 / 6", vm.PageCounterText);

            viewport.NextSpreadOrPage();
            Assert.Equal(3, viewport.CurrentPageIndex);
            Assert.Equal("4 / 6", vm.PageCounterText);

            viewport.NextSpreadOrPage();
            Assert.Equal(4, viewport.CurrentPageIndex);
            Assert.Equal("5-6 / 6", vm.PageCounterText);

            // 已達末組再往後停留原處
            viewport.NextSpreadOrPage();
            Assert.Equal(4, viewport.CurrentPageIndex);

            // 往回精準步進：4 → 3 → 1 → 0
            viewport.PrevSpreadOrPage();
            Assert.Equal(3, viewport.CurrentPageIndex);
            viewport.PrevSpreadOrPage();
            Assert.Equal(1, viewport.CurrentPageIndex);
            viewport.PrevSpreadOrPage();
            Assert.Equal(0, viewport.CurrentPageIndex);

            // 切換關閉「封面獨立顯示」→ 封面與第 2 頁併排 (0,1)
            vm.ToggleDualPageCoverStandaloneCommand.Execute(null);
            viewport.IsDualPageCoverStandalone = vm.IsDualPageCoverStandalone;
            Assert.False(vm.IsDualPageCoverStandalone);
            Assert.Equal("1-2 / 6", vm.PageCounterText);

            // 往後：0(1-2) → 2(因第 4 頁 index 3 是寬圖，index 2 單獨顯示！) → 3(寬圖) → 4(5-6)
            viewport.NextSpreadOrPage();
            Assert.Equal(2, viewport.CurrentPageIndex);
            Assert.Equal("3 / 6", vm.PageCounterText);

            viewport.NextSpreadOrPage();
            Assert.Equal(3, viewport.CurrentPageIndex);
            Assert.Equal("4 / 6", vm.PageCounterText);
        });
    }

    [Fact]
    public void ReaderSiblingResolver_SortsNaturally_AndExcludesCoverOnlyContainerFolders()
    {
        var authorDir = CreateTempDir("AuthorSiblings");
        var ep1Zip = Path.Combine(authorDir, "第1話.cbz");
        var ep2Dir = Path.Combine(authorDir, "第2話");
        var ep10Zip = Path.Combine(authorDir, "第10話.zip");
        var coverOnlyContainer = Path.Combine(authorDir, "其他系列容器");
        var emptyContainer = Path.Combine(authorDir, "空資料夾");

        File.WriteAllBytes(ep1Zip, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        File.WriteAllBytes(ep10Zip, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Directory.CreateDirectory(ep2Dir);
        WritePng(Path.Combine(ep2Dir, "001.png"), 600, 900);
        Directory.CreateDirectory(coverOnlyContainer);
        WritePng(Path.Combine(coverOnlyContainer, "cover.jpg"), 400, 600);
        Directory.CreateDirectory(emptyContainer);

        var ctx = ReaderSiblingResolver.Resolve(ep2Dir);
        Assert.Equal(3, ctx.Items.Count);
        Assert.Equal(["第1話", "第2話", "第10話"], ctx.Items.Select(x => x.DisplayName).ToArray());
        Assert.Equal(1, ctx.CurrentIndex);
        Assert.Equal(ep1Zip, ctx.Previous?.Path);
        Assert.Equal(ep10Zip, ctx.Next?.Path);
    }

    [Fact]
    public void ReaderBoundaryNavigationGuard_RequiresTwoStepConfirm_AndHandlesTimeout()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var guard = new ReaderBoundaryNavigationGuard(
            confirmWindow: TimeSpan.FromSeconds(4),
            utcNowProvider: () => now);
        var nextWork = new ReaderSiblingWork(@"C:\Lib\Ep02.cbz", "Ep02");

        // 第 1 次按：顯示提示、不切換
        var first = guard.TryAdvance(ReaderBoundaryDirection.Next, nextWork);
        Assert.False(first.ShouldSwitch);
        Assert.Contains("Ep02", first.HintMessage);

        // 超過 4 秒後再按：重新進入第 1 次確認
        now = now.AddSeconds(5);
        var afterTimeout = guard.TryAdvance(ReaderBoundaryDirection.Next, nextWork);
        Assert.False(afterTimeout.ShouldSwitch);

        // 2 秒內再按第 2 次：立刻觸發切換
        now = now.AddSeconds(2);
        var confirmed = guard.TryAdvance(ReaderBoundaryDirection.Next, nextWork);
        Assert.True(confirmed.ShouldSwitch);
        Assert.Equal(nextWork, confirmed.TargetWork);

        // 無目標作品：不切換並提示已無下一本
        var noTarget = guard.TryAdvance(ReaderBoundaryDirection.Next, null);
        Assert.False(noTarget.ShouldSwitch);
        Assert.Contains("無下一本", noTarget.HintMessage);
    }

    [Fact]
    public void ReaderViewModel_TwoStepBoundarySwitch_PreservesSessionSnapshot()
    {
        var dataDir = CreateTempDir("SiblingData");
        var parentDir = CreateTempDir("SeriesFolder");
        var ch1Dir = Path.Combine(parentDir, "Ch01");
        var ch2Dir = Path.Combine(parentDir, "Ch02");
        Directory.CreateDirectory(ch1Dir);
        Directory.CreateDirectory(ch2Dir);
        WritePng(Path.Combine(ch1Dir, "01.png"), 700, 1000);
        WritePng(Path.Combine(ch1Dir, "02.png"), 700, 1000);
        WritePng(Path.Combine(ch2Dir, "01.png"), 700, 1000);

        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        using var vm1 = new ReaderViewModel(
            ctx,
            ch1Dir,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; },
            utcNowProvider: () => now);

        vm1.ViewMode = ReaderViewMode.DualPage;
        vm1.IsDualPageCoverStandalone = true;
        vm1.IsRightToLeft = false;
        vm1.ApplyEnhancementPresetCommand.Execute("NightEyeCare");

        string? requestedPath = null;
        int? requestedPage = null;
        vm1.SwitchWorkRequested += (p, idx) =>
        {
            requestedPath = p;
            requestedPage = idx;
        };

        Assert.True(vm1.HasNextSibling);
        Assert.False(vm1.HasPreviousSibling);

        // 首次邊界嘗試僅顯示提示，不切換
        Assert.False(vm1.HandleBoundaryTurnAttempt(isNext: true));
        Assert.True(vm1.HasBoundaryHint);
        Assert.Contains("Ch02", vm1.BoundaryHintText);
        Assert.Null(requestedPath);

        // 2 秒內第二次嘗試觸發切換
        now = now.AddSeconds(2);
        Assert.True(vm1.HandleBoundaryTurnAttempt(isNext: true));
        Assert.Equal(ch2Dir, requestedPath);
        Assert.Equal(0, requestedPage);

        // 繼承工作階段建立下一本 VM，驗證設定完整保留
        var snapshot = vm1.CaptureSessionSnapshot();
        using var vm2 = new ReaderViewModel(
            ctx,
            requestedPath!,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; },
            initialPageZeroBasedOverride: requestedPage,
            inheritSession: snapshot);

        Assert.Equal(ReaderViewMode.DualPage, vm2.ViewMode);
        Assert.True(vm2.IsDualPageCoverStandalone);
        Assert.False(vm2.IsRightToLeft);
        Assert.Equal(ReaderImageEnhancementPreset.NightEyeCare, vm2.ActiveEnhancementPreset);
        Assert.True(vm2.HasPreviousSibling);
        Assert.False(vm2.HasNextSibling);
    }

    [Fact]
    public void ReaderViewModel_AuthorInfo_ResolvesCopiesAndNavigatesMainWindowToAuthorGallery()
    {
        var dataDir = CreateTempDir("AuthorNavData");
        var comicDir = CreateTempDir("AuthorComic");
        var unindexedComicDir = Path.Combine(CreateTempDir("UnindexedParent"), "[Takeda Hiromitsu] Sample Book");
        Directory.CreateDirectory(unindexedComicDir);
        WritePng(Path.Combine(comicDir, "01.png"), 700, 1000);
        WritePng(Path.Combine(unindexedComicDir, "01.png"), 700, 1000);

        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        long authorId = ctx.MetaStore.UpsertAuthor("Flugel");
        ctx.MetaStore.AddAuthorAlias(authorId, "フリューゲル", "ja");
        ctx.MetaStore.Upsert(new AssetMeta { Path = comicDir, Name = Path.GetFileName(comicDir), IsFolder = true });
        long assetId = ctx.MetaStore.GetAssetId(comicDir)!.Value;
        ctx.MetaStore.UpsertMetadata(new AssetMetadata { AssetId = assetId, AuthorId = authorId, Title = "Indexed Work", PageCount = 1 });

        // 1. 已入庫作品：讀取作者、別名與館藏數，驗證複製與跨視窗導回主程式畫廊（含喚醒主視窗）
        using var mainVm = new MainWindowViewModel(ctx, deferStartupLoads: true);
        ViewModelBase? navigatedPage = null;
        bool activatedMain = false;
        mainVm.NavigateToPageRequested += page => navigatedPage = page;
        mainVm.ActivateMainWindowRequested += () => activatedMain = true;

        using var readerVm = new ReaderViewModel(
            ctx,
            comicDir,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; });

        Assert.True(readerVm.HasAuthorInfo);
        Assert.Equal("Flugel", readerVm.AuthorDisplayName);
        Assert.Contains("フリューゲル", readerVm.AuthorInfoTooltip);
        Assert.Contains("1 本", readerVm.AuthorInfoTooltip);

        string? copiedAuthor = null;
        readerVm.CopyAuthorNameRequested += name => copiedAuthor = name;
        readerVm.CopyAuthorNameCommand.Execute(null);
        Assert.Equal("Flugel", copiedAuthor);
        Assert.Contains("Flugel", readerVm.BoundaryHintText);

        readerVm.OpenAuthorInGalleryCommand.Execute(null);
        Assert.Same(mainVm.GalleryPage, navigatedPage);
        Assert.True(activatedMain);

        // 2. 未入庫作品：退回從資料夾／檔名解析含空白的作者名並正確加上引號 DSL
        using var fallbackVm = new ReaderViewModel(
            ctx,
            unindexedComicDir,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; });

        Assert.True(fallbackVm.HasAuthorInfo);
        Assert.Equal("Takeda Hiromitsu", fallbackVm.AuthorDisplayName);

        string? emittedDsl = null;
        ctx.OpenGalleryDslRequested += dsl => emittedDsl = dsl;
        fallbackVm.OpenAuthorInGalleryCommand.Execute(null);
        Assert.Equal("artist:\"Takeda Hiromitsu\"", emittedDsl);

        // 3. 驗證閱讀器畫布右鍵選單包含語系連動的複製與導回作者畫廊項目
        AvaloniaTestThread.Run(() =>
        {
            var viewport = new SkiaComicViewport { AuthorDisplayName = "Flugel" };
            var populate = typeof(SkiaComicViewport).GetMethod("PopulateContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var menu = new ContextMenu();

            UiLocalization.SetLanguage("zh-TW");
            populate.Invoke(viewport, [menu]);
            Assert.Contains(menu.Items.OfType<MenuItem>(), m => Equals(m.Header, "📋 複製作者名稱：Flugel"));
            Assert.Contains(menu.Items.OfType<MenuItem>(), m => Equals(m.Header, "🖼 主程式導回作者畫廊：Flugel"));

            UiLocalization.SetLanguage("en-US");
            populate.Invoke(viewport, [menu]);
            Assert.Contains(menu.Items.OfType<MenuItem>(), m => Equals(m.Header, "📋 Copy Author Name: Flugel"));
            Assert.Contains(menu.Items.OfType<MenuItem>(), m => Equals(m.Header, "🖼 Open Author in Gallery: Flugel"));

            UiLocalization.SetLanguage("zh-TW");
        });
    }
}
