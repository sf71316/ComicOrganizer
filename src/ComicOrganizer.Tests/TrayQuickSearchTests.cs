using ComicOrganizer.App.Core;
using ComicOrganizer.App.Models;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.Avalonia.ViewModels;
using Microsoft.Win32;
using Xunit;

namespace ComicOrganizer.Tests;

/// <summary>
/// 系統匣常駐、Windows 開機自啟、單實例 NamedPipe IPC 與雙模快速搜尋（QuickSearch）之單元測試。
/// </summary>
public sealed class TrayQuickSearchTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ComicOrg_TrayQs_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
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

    private sealed class FakeReaderLauncher : IReaderWindowLauncher
    {
        public List<(string Path, int? Page)> Opened { get; } = [];

        public bool OpenInReader(string path, string? displayTitle, string? authorName, Action? onReaderClosed, out string? errorMessage)
        {
            Opened.Add((path, null));
            errorMessage = null;
            return true;
        }

        public bool OpenInReaderAtPage(
            string path,
            int pageIndexZeroBased,
            (float X, float Y, float W, float H)? highlightBox,
            string? displayTitle,
            string? authorName,
            Action? onReaderClosed,
            out string? errorMessage)
        {
            Opened.Add((path, pageIndexZeroBased));
            errorMessage = null;
            return true;
        }
    }

    private sealed class FakeExternalLauncher : IExternalLauncher
    {
        public List<string> Revealed { get; } = [];

        public bool OpenWithDefaultApp(string path, out string? errorMessage)
        {
            errorMessage = null;
            return true;
        }

        public bool RevealInFileExplorer(string path, out string? errorMessage)
        {
            Revealed.Add(path);
            errorMessage = null;
            return true;
        }
    }

    [Fact]
    public void WindowsStartupService_BuildsTrayCommand_AndRoundTripsIsolatedRegistryKey()
    {
        string cmd = WindowsStartupService.BuildStartupCommand(@"D:\Comic Organizer\app\ComicOrganizer.Avalonia.exe");
        Assert.Equal("\"D:\\Comic Organizer\\app\\ComicOrganizer.Avalonia.exe\" --tray", cmd);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string isolatedSubKey = $@"Software\ComicOrganizer_Test_{Guid.NewGuid():N}";
        try
        {
            var svc = new WindowsStartupService(isolatedSubKey, "ComicOrganizerTest");
            Assert.False(svc.IsEnabled());

            bool setOk = svc.TrySetEnabled(true, @"D:\ComicOrganizer\app\ComicOrganizer.Avalonia.exe", out var err1);
            Assert.True(setOk, err1);
            Assert.True(svc.IsEnabled());

            bool unsetOk = svc.TrySetEnabled(false, null, out var err2);
            Assert.True(unsetOk, err2);
            Assert.False(svc.IsEnabled());
        }
        finally
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(isolatedSubKey, throwOnMissingSubKey: false);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task SingleInstanceCoordinator_BlocksSecondInstance_AndDeliversIpcCommandsToPrimary()
    {
        string scope = $"test_scope_{Guid.NewGuid():N}";
        using var primary = new SingleInstanceCoordinator(scope);
        using var secondary = new SingleInstanceCoordinator(scope);

        var receivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.CommandReceived += cmd => receivedTcs.TrySetResult(cmd);

        Assert.True(primary.TryAcquirePrimary());
        Assert.False(secondary.TryAcquirePrimary());

        bool sent = secondary.TryNotifyPrimary(SingleInstanceCoordinator.CommandShowQuickSearch);
        Assert.True(sent);

        string received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SingleInstanceCoordinator.CommandShowQuickSearch, received);
    }

    [Fact]
    public async Task QuickSearchServiceAndViewModel_SearchesTextAliasTagsDsl_AndTriggersReaderAndAuthorGallery()
    {
        var temp = CreateTempDir("QuickSearch");
        var dataDir = Path.Combine(temp, "Data");
        Directory.CreateDirectory(dataDir);

        using var ctx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        using var coverService = new SkiaCoverService(ctx.ThumbStore);

        long aFlugel = ctx.MetaStore.UpsertAuthor("Flugel");
        ctx.MetaStore.AddAuthorAlias(aFlugel, "フリューゲル", "ja");
        long aHoshino = ctx.MetaStore.UpsertAuthor("星野アトリエ");

        long tMaid = ctx.MetaStore.UpsertTag("maid", "tag");
        ctx.MetaStore.UpsertTagTranslation(tMaid, "zh-TW", "女僕", "manual");
        long tSpace = ctx.MetaStore.UpsertTag("space", "tag");
        ctx.MetaStore.UpsertTagTranslation(tSpace, "zh-TW", "星空", "manual");

        string p1 = Path.Combine(temp, "Lib", "CafeMaid.cbz");
        string p2 = Path.Combine(temp, "Lib", "GalaxyNight.cbz");

        ctx.MetaStore.Upsert(new AssetMeta { Path = p1, Name = "CafeMaid.cbz", IsFolder = false });
        ctx.MetaStore.Upsert(new AssetMeta { Path = p2, Name = "GalaxyNight.cbz", IsFolder = false });

        long id1 = ctx.MetaStore.GetAssetId(p1)!.Value;
        long id2 = ctx.MetaStore.GetAssetId(p2)!.Value;
        ctx.MetaStore.AssociateTag(id1, tMaid);
        ctx.MetaStore.AssociateTag(id2, tSpace);

        ctx.MetaStore.UpsertMetadata(new AssetMetadata
        {
            AssetId = id1,
            AuthorId = aFlugel,
            Title = "星夜咖啡館",
            PageCount = 32,
            ReadStatus = ReadStatus.Reading,
            LastRead = 2000,
        });
        ctx.MetaStore.UpsertMetadata(new AssetMetadata
        {
            AssetId = id2,
            AuthorId = aHoshino,
            Title = "銀河鐵道誌",
            PageCount = 48,
            ReadStatus = ReadStatus.Unread,
            LastRead = 1000,
        });

        // 1. 驗證 QuickSearchService 空查詢、日文別名、中文標籤、DSL
        var service = new QuickSearchService(ctx.MetaStore, "zh-TW");
        var recent = service.Search(string.Empty);
        Assert.Equal(2, recent.Count);
        Assert.Equal(p1, recent[0].Path);

        var byAlias = service.Search("フリューゲル");
        Assert.Equal(p1, Assert.Single(byAlias).Path);

        var byZhTag = service.Search("女僕");
        Assert.Equal(p1, Assert.Single(byZhTag).Path);

        var byDsl = service.Search("artist:星野");
        Assert.Equal(p2, Assert.Single(byDsl).Path);

        // 2. 驗證 QuickSearchViewModel 搜尋、列表/縮圖切換、開閱讀器、導向作者畫廊與開檔案位置
        var fakeReader = new FakeReaderLauncher();
        var fakeExternal = new FakeExternalLauncher();
        string? emittedDsl = null;
        ctx.OpenGalleryDslRequested += dsl => emittedDsl = dsl;

        using var vm = new QuickSearchViewModel(
            ctx,
            coverService,
            readerLauncher: fakeReader,
            externalLauncher: fakeExternal,
            runOnUiAsync: static a => { a(); return Task.CompletedTask; });
        vm.TextSearchDebounceDelay = TimeSpan.FromMilliseconds(20);

        Assert.True(vm.IsListView);
        vm.SwitchToGridViewCommand.Execute(null);
        Assert.True(vm.IsGridView);
        vm.SwitchToListViewCommand.Execute(null);
        Assert.True(vm.IsListView);

        vm.QueryText = "星夜";
        await vm.ActiveSearchTask;
        var hit = Assert.Single(vm.Results);
        Assert.Equal("星夜咖啡館", hit.Title);
        Assert.Equal("Flugel", hit.AuthorName);

        hit.OpenInReaderCommand.Execute(null);
        Assert.Single(fakeReader.Opened);
        Assert.Equal(p1, fakeReader.Opened[0].Path);

        hit.OpenAuthorInGalleryCommand.Execute(null);
        Assert.Equal("artist:Flugel", emittedDsl);

        hit.RevealInExplorerCommand.Execute(null);
        Assert.Equal(p1, Assert.Single(fakeExternal.Revealed));

        // 3. 驗證設定頁系統匣偏好連動與持久化
        var settingsVm = new SettingsPageViewModel(ctx, deferHeavyInit: true);
        settingsVm.StartWithWindows = true;
        Assert.True(settingsVm.EnableTrayResident);
        settingsVm.MinimizeToTrayOnClose = true;
        settingsVm.SaveCommand.Execute(null);

        using var reloadedCtx = new AppDataContext(explicitDataDirectory: dataDir, forceReadOnlyDatabase: false);
        Assert.True(reloadedCtx.Preferences.EnableTrayResident);
        Assert.True(reloadedCtx.Preferences.StartWithWindows);
        Assert.True(reloadedCtx.Preferences.MinimizeToTrayOnClose);
    }
}
