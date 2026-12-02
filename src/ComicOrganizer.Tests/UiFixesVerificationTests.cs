using System.Globalization;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using ComicOrganizer.App.Core;
using ComicOrganizer.App.Models;
using ComicOrganizer.App.UI;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.Avalonia.ViewModels;
using ComicOrganizer.Avalonia.Views;
using ComicOrganizer.Avalonia.Views.Controls;
using SkiaSharp;
using Xunit;

namespace ComicOrganizer.Tests;

/// <summary>
/// 右鍵選單語系連動、畫廊目錄樹過濾快取與閱讀器長型視窗計算之驗證測試。
/// </summary>
public sealed class UiFixesVerificationTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ComicOrg_UiFix_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        UiLocalization.SetLanguage("zh-TW");
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void ContextMenuLocalization_FollowsAppLanguage_AcrossCustomMenusAndTextBoxMenus()
    {
        var dataDir = CreateTempDir("LangData");
        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);

        // 1. 驗證預設繁中與切換英文時 CultureInfo 與 UiLocalization 同步更新
        Assert.Equal("zh-TW", UiLocalization.CurrentLanguage);
        Assert.Equal("zh-TW", CultureInfo.DefaultThreadCurrentUICulture?.Name);

        var enPrefs = new UserPreferences { Language = "en-US" };
        ctx.SavePreferences(enPrefs);
        Assert.Equal("en-US", UiLocalization.CurrentLanguage);
        Assert.Equal("en-US", CultureInfo.DefaultThreadCurrentUICulture?.Name);

        // 2. 驗證 TextBox MenuFlyout 與自訂 ContextMenu 在 Avalonia UI 執行緒切換語系
        AvaloniaTestThread.Run(() =>
        {
            UiLocalization.InstallContextMenuLocalization();

            var textFlyout = new MenuFlyout();
            var cut = new MenuItem { Header = "Cut" };
            var copy = new MenuItem { Header = "Copy" };
            var paste = new MenuItem { Header = "Paste" };
            var selectAll = new MenuItem { Header = "Select All" };
            textFlyout.Items.Add(cut);
            textFlyout.Items.Add(copy);
            textFlyout.Items.Add(paste);
            textFlyout.Items.Add(selectAll);

            var tb = new TextBox { ContextFlyout = textFlyout };

            // 切換回繁體中文並模擬右鍵 ContextRequested
            UiLocalization.SetLanguage("zh-TW");
            UiLocalization.OnControlContextRequested(tb, new ContextRequestedEventArgs());
            Assert.Equal("剪下", cut.Header);
            Assert.Equal("複製", copy.Header);
            Assert.Equal("貼上", paste.Header);
            Assert.Equal("全選", selectAll.Header);

            // 切換英文並模擬右鍵 ContextRequested
            UiLocalization.SetLanguage("en-US");
            UiLocalization.OnControlContextRequested(tb, new ContextRequestedEventArgs());
            Assert.Equal("Cut", cut.Header);
            Assert.Equal("Copy", copy.Header);
            Assert.Equal("Paste", paste.Header);
            Assert.Equal("Select All", selectAll.Header);

            // 2b. 驗證 SukiUI DefaultTextBoxContextFlyout（Header 初始為 null、僅有 x:Name）
            var sukiFlyout = new MenuFlyout();
            var sukiCut = new MenuItem { Name = "TextBoxContextFlyoutCutItem" };
            var sukiCopy = new MenuItem { Name = "TextBoxContextFlyoutCopyItem" };
            var sukiPaste = new MenuItem { Name = "TextBoxContextFlyoutPasteItem" };
            sukiFlyout.Items.Add(sukiCut);
            sukiFlyout.Items.Add(sukiCopy);
            sukiFlyout.Items.Add(sukiPaste);
            var sukiTb = new TextBox { ContextFlyout = sukiFlyout };

            UiLocalization.SetLanguage("zh-TW");
            UiLocalization.OnControlContextRequested(sukiTb, new ContextRequestedEventArgs());
            Assert.Equal("剪下", sukiCut.Header);
            Assert.Equal("複製", sukiCopy.Header);
            Assert.Equal("貼上", sukiPaste.Header);

            UiLocalization.SetLanguage("en-US");
            UiLocalization.OnControlContextRequested(sukiTb, new ContextRequestedEventArgs());
            Assert.Equal("Cut", sukiCut.Header);
            Assert.Equal("Copy", sukiCopy.Header);
            Assert.Equal("Paste", sukiPaste.Header);

            // 3. 驗證畫廊卡片與列表列 ContextMenu + 待挑書籃項目
            var card = new GalleryCardControl();
            var cardRoot = card.FindControl<SukiUI.Controls.GlassCard>("RootCard")!;
            UiLocalization.SetLanguage("en-US");
            UiLocalization.LocalizeMenuItems(cardRoot.ContextMenu!.Items);
            Assert.Contains(cardRoot.ContextMenu.Items.OfType<MenuItem>(), m => Equals(m.Header, "📖 Open in Built-in Reader"));

            var row = new GalleryListRowControl();
            var rowRoot = row.FindControl<SukiUI.Controls.GlassCard>("RootCard")!;
            UiLocalization.SetLanguage("zh-TW");
            UiLocalization.LocalizeMenuItems(rowRoot.ContextMenu!.Items);
            Assert.Contains(rowRoot.ContextMenu.Items.OfType<MenuItem>(), m => Equals(m.Header, "📖 以內建閱讀器開啟"));

            // 4. 驗證閱讀器畫布右鍵選單跟隨設定語系
            var viewport = new SkiaComicViewport();
            var populate = typeof(SkiaComicViewport).GetMethod("PopulateContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var readerMenu = new ContextMenu();

            UiLocalization.SetLanguage("en-US");
            populate.Invoke(viewport, [readerMenu]);
            Assert.Contains(readerMenu.Items.OfType<MenuItem>(), m => Equals(m.Header, "🌐 AI Comic Translation (T)"));

            UiLocalization.SetLanguage("zh-TW");
            populate.Invoke(viewport, [readerMenu]);
            Assert.Contains(readerMenu.Items.OfType<MenuItem>(), m => Equals(m.Header, "🌐 AI 漫畫翻譯 (T)"));

            // 5. 驗證探索牆卡片書籃動態標題
            var work = new ExploreWorkItem(1, "C:\\a\\b.zip", "b.zip", "T", 1, "Author", "ja", null, 10, ReadStatus.Unread, 0, null, 1, null, null, []);
            var exploreVm = new ExploreWorkCardVm(work, _ => { }, _ => { });
            UiLocalization.SetLanguage("en-US");
            Assert.Equal("📌 Add to Basket", exploreVm.BasketMenuHeader);
            exploreVm.IsInBasket = true;
            Assert.Equal("✓ Remove from Basket", exploreVm.BasketMenuHeader);
            UiLocalization.SetLanguage("zh-TW");
            Assert.Equal("✓ 移出待挑書籃", exploreVm.BasketMenuHeader);
        });
    }

    public class CountingStoreProxy : DispatchProxy
    {
        private IAssetMetaStore _inner = null!;
        private Action<string>? _onCall;

        public static IAssetMetaStore Wrap(IAssetMetaStore inner, Action<string> onCall)
        {
            var proxy = Create<IAssetMetaStore, CountingStoreProxy>();
            var typed = (CountingStoreProxy)(object)proxy;
            typed._inner = inner;
            typed._onCall = onCall;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod != null)
            {
                _onCall?.Invoke(targetMethod.Name);
                return targetMethod.Invoke(_inner, args);
            }

            return null;
        }
    }

    [Fact]
    public async Task FolderTreeFilter_UsesInMemoryIndexCache_AndDebouncesRapidTyping()
    {
        var tempDir = CreateTempDir("TreeFilter");
        var rootLibDir = Path.Combine(tempDir, "Library");
        Directory.CreateDirectory(rootLibDir);

        // 建立多個分類與深層子目錄，確保未快取時遍歷需要走多層資料夾
        for (int i = 0; i < 8; i++)
        {
            var cat = Path.Combine(rootLibDir, $"Category_{i}");
            var author = Path.Combine(cat, $"Author_{i}");
            var leaf = Path.Combine(author, $"ComicLeaf_{i}");
            Directory.CreateDirectory(leaf);
        }

        var targetDir = Path.Combine(rootLibDir, "Category_3", "Author_3", "UniqueTargetFolder");
        Directory.CreateDirectory(targetDir);

        using var store = new SqliteAssetMetaStore(Path.Combine(tempDir, "cache.db"));
        var thumbStore = new FileSystemThumbStore(Path.Combine(tempDir, "thumbs"));
        using var coverService = new SkiaCoverService(thumbStore);

        int listChildrenCalls = 0;
        var countingStore = CountingStoreProxy.Wrap(store, methodName =>
        {
            if (methodName == nameof(IAssetMetaStore.ListChildren))
            {
                Interlocked.Increment(ref listChildrenCalls);
            }
        });

        using var vm = new GalleryPageViewModel(
            countingStore,
            coverService,
            rootDirectory: rootLibDir,
            externalLauncher: new SystemExternalLauncher(),
            runOnUiAsync: static action => { action(); return Task.CompletedTask; },
            autoLoad: false);

        await vm.ReloadAllAsync();
        await vm.ActiveFolderIndexWarmupTask;

        // 索引預熱完成後歸零計數，驗證之後連續過濾不會再重複觸發 SQLite ListChildren
        Interlocked.Exchange(ref listChildrenCalls, 0);

        // 模擬使用者快速連打：防抖應取消前面中介過濾，只完成最後一次結果
        vm.SidebarFilterText = "C";
        var firstTask = vm.ActiveSidebarFilterTask;
        vm.SidebarFilterText = "Ca";
        vm.SidebarFilterText = "UniqueTarget";
        await vm.ActiveSidebarFilterTask;

        Assert.True(firstTask.IsCanceled || firstTask.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref listChildrenCalls));

        var filteredRoot = Assert.Single(vm.VisibleFolderTreeRoots);
        var cat3 = Assert.Single(filteredRoot.Children);
        Assert.Equal("Category_3", cat3.Name);
        var author3 = Assert.Single(cat3.Children);
        Assert.Equal("Author_3", author3.Name);
        var leafTarget = Assert.Single(author3.Children);
        Assert.Equal("UniqueTargetFolder", leafTarget.Name);

        // 清空關鍵字應立即還原完整目錄樹，且一樣零資料庫查詢
        vm.SidebarFilterText = string.Empty;
        Assert.Equal(8, Assert.Single(vm.VisibleFolderTreeRoots).Children.Count);
        Assert.Equal(0, Volatile.Read(ref listChildrenCalls));
    }

    [Fact]
    public void ReaderWindowInitialBounds_FitsPortraitPage_HandlesDualAndLandscape_AndRemembersManualBounds()
    {
        // 1. 直式漫畫單頁 (1000x1420)、無手動紀錄 → 計算為長型直式視窗 (Height > Width)
        var portrait = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1000,
            imageHeight: 1420,
            viewMode: ReaderViewMode.SinglePage,
            savedWidth: null,
            savedHeight: null,
            savedMaximized: false,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.Equal(WindowState.Normal, portrait.InitialState);
        Assert.True(portrait.Height > portrait.Width, $"Expected portrait window Height ({portrait.Height}) > Width ({portrait.Width})");
        Assert.InRange(portrait.Width, 540, 760);
        Assert.InRange(portrait.Height, 800, 1016);

        // 2. 同張直式頁切換為雙頁對開 → 自動改為橫型寬視窗 (Width > Height)
        var dual = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1000,
            imageHeight: 1420,
            viewMode: ReaderViewMode.DualPage,
            savedWidth: null,
            savedHeight: null,
            savedMaximized: false,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.Equal(WindowState.Normal, dual.InitialState);
        Assert.True(dual.Width > dual.Height, $"Expected dual-page window Width ({dual.Width}) > Height ({dual.Height})");

        // 3. 橫式跨頁圖片 → 計算為橫型視窗
        var landscape = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1800,
            imageHeight: 1000,
            viewMode: ReaderViewMode.SinglePage,
            savedWidth: null,
            savedHeight: null,
            savedMaximized: false,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.True(landscape.Width > landscape.Height);

        // 4. 若使用者先前手動縮放過 → 優先套用記憶尺寸，並安全限制於目前螢幕工作區內
        var manualRemembered = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1000,
            imageHeight: 1420,
            viewMode: ReaderViewMode.SinglePage,
            savedWidth: 1120,
            savedHeight: 740,
            savedMaximized: false,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.Equal(1120, manualRemembered.Width);
        Assert.Equal(740, manualRemembered.Height);
        Assert.Equal(WindowState.Normal, manualRemembered.InitialState);

        var clampedManual = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1000,
            imageHeight: 1420,
            viewMode: ReaderViewMode.SinglePage,
            savedWidth: 1600,
            savedHeight: 950,
            savedMaximized: false,
            workAreaWidth: 1366,
            workAreaHeight: 728);

        Assert.Equal(1342, clampedManual.Width);
        Assert.Equal(704, clampedManual.Height);

        // 5. 若使用者曾最大化 → 恢復為 Maximized
        var maximized = ReaderWindow.ComputeInitialWindowBounds(
            imageWidth: 1000,
            imageHeight: 1420,
            viewMode: ReaderViewMode.SinglePage,
            savedWidth: 620,
            savedHeight: 900,
            savedMaximized: true,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.Equal(WindowState.Maximized, maximized.InitialState);
        Assert.Equal(620, maximized.Width);
        Assert.Equal(900, maximized.Height);

        // 6. 驗證 SkiaPageRenderer.TryProbePageDimensions 可正確讀取直式圖片寬高
        var comicDir = CreateTempDir("ReaderProbe");
        var pagePath = Path.Combine(comicDir, "001.png");
        using (var bmp = new SKBitmap(900, 1400))
        using (var img = SKImage.FromBitmap(bmp))
        using (var encoded = img.Encode(SKEncodedImageFormat.Png, 90))
        using (var fs = File.Create(pagePath))
        {
            encoded.SaveTo(fs);
        }

        using (var source = new FolderReaderSource(comicDir))
        {
            var dims = SkiaPageRenderer.TryProbePageDimensions(source, 0);
            Assert.NotNull(dims);
            Assert.Equal((900, 1400), dims!.Value);
        }

        // 7. 驗證 AppDataContext.TrySaveReaderWindowBounds 持久化與唯讀保護
        var dataDir = CreateTempDir("ReaderPrefs");
        using (var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false))
        {
            ctx.TrySaveReaderWindowBounds(640, 910, isMaximized: false);
            Assert.Equal(640, ctx.Preferences.ReaderWindowWidth);
            Assert.Equal(910, ctx.Preferences.ReaderWindowHeight);
            Assert.False(ctx.Preferences.ReaderWindowMaximized);
        }

        using (var reloadedCtx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false))
        {
            Assert.Equal(640, reloadedCtx.Preferences.ReaderWindowWidth);
            Assert.Equal(910, reloadedCtx.Preferences.ReaderWindowHeight);
            Assert.False(reloadedCtx.Preferences.ReaderWindowMaximized);
        }

        using (var readOnlyCtx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: true))
        {
            readOnlyCtx.TrySaveReaderWindowBounds(1200, 800, isMaximized: true);
        }

        using (var verifyNotOverwrittenCtx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false))
        {
            Assert.Equal(640, verifyNotOverwrittenCtx.Preferences.ReaderWindowWidth);
            Assert.Equal(910, verifyNotOverwrittenCtx.Preferences.ReaderWindowHeight);
            Assert.False(verifyNotOverwrittenCtx.Preferences.ReaderWindowMaximized);
        }
    }
}
