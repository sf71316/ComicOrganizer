using System.ComponentModel;
using Avalonia.Media;
using ComicOrganizer.App.Core;
using ComicOrganizer.Avalonia.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SukiUI.Toasts;

namespace ComicOrganizer.Avalonia.ViewModels;

public sealed partial class AccentThemeChoice : ObservableObject
{
    private readonly Action<string> _onSelect;

    public AccentThemeChoice(string name, string displayName, IBrush swatchBrush, bool isSelected, Action<string> onSelect)
    {
        Name = name;
        DisplayName = displayName;
        SwatchBrush = swatchBrush;
        _isSelected = isSelected;
        _onSelect = onSelect;
    }

    public string Name { get; }

    public string DisplayName { get; }

    public IBrush SwatchBrush { get; }

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => _onSelect(Name);
}

/// <summary>
/// 主視窗殼層 ViewModel：負責 6 大分頁導覽、頂部主題／強調色／全域搜尋預留與共用資料目錄狀態。
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private static readonly Dictionary<string, string> AccentLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Blue"] = "蔚藍",
        ["Purple"] = "紫韻",
        ["Rose"] = "玫瑰",
        ["Emerald"] = "翡翠",
        ["Amber"] = "琥珀",
        ["SlateBlue"] = "霧霾藍灰",
        ["Sage"] = "鼠尾草綠",
        ["Mauve"] = "煙燻藕紫",
        ["Sand"] = "暖沙棕灰",
    };

    private readonly AppDataContext _dataContext;
    private readonly SkiaCoverService _coverService;
    // 一般模式下，現場解出的封面在背景寫回縮圖；唯讀模式為 null
    private readonly ThumbWriteBackQueue? _thumbWriteBack;
    private bool _isSyncingSearch;
    private bool _deferredInitStarted;
    private bool _disposed;
    private readonly bool _deferStartupLoads;

    /// <summary>主視窗回報螢幕縮放比例，供封面依顯示大小解碼（只升不降，見 <see cref="SkiaCoverService.ReportDisplayScale"/>）。</summary>
    public void ReportDisplayScale(double scale) => _coverService.ReportDisplayScale(scale);

    public MainWindowViewModel(AppDataContext dataContext, bool deferStartupLoads = false)
    {
        _dataContext = dataContext;
        _deferStartupLoads = deferStartupLoads;
        _thumbWriteBack = dataContext.CreateThumbWriteBack();
        _coverService = new SkiaCoverService(dataContext.ThumbStore, writeBack: _thumbWriteBack);

        _isDarkTheme = dataContext.IsDarkTheme;
        _currentAccentName = dataContext.CurrentAccentName;
        _currentAccentBrush = new SolidColorBrush(AppDataContext.GetAccentPreviewColor(_currentAccentName));

        AccentOptions = dataContext.AvailableAccentNames
            .Select(name => new AccentThemeChoice(
                name,
                FormatAccentLabel(name),
                new SolidColorBrush(AppDataContext.GetAccentPreviewColor(name)),
                string.Equals(name, _currentAccentName, StringComparison.OrdinalIgnoreCase),
                SelectAccent))
            .ToList();

        WorkBasket = new WorkBasketViewModel(dataContext, _coverService);
        WorkBasket.VirtualLibrarySaved += OnWorkBasketLibrarySaved;

        ExplorePage = new ExplorePageViewModel(dataContext, _coverService, autoLoad: !deferStartupLoads, workBasket: WorkBasket);
        ExplorePage.PropertyChanged += OnExplorePagePropertyChanged;
        ExplorePage.OpenInGalleryRequested += OnOpenInGalleryRequested;

        GalleryPage = new GalleryPageViewModel(dataContext, _coverService, autoLoad: false, workBasket: WorkBasket);
        ReadingTrackPage = new ReadingTrackPageViewModel(dataContext, _coverService, autoLoad: false);
        ReadingTrackPage.OpenInGalleryRequested += OnOpenInGalleryRequested;
        ReadingTrackPage.OpenFolderInGalleryRequested += OnVisualSearchOpenFolderInGalleryRequested;
        VisualSearchPage = new VisualSearchPageViewModel(dataContext, deferHeavyInit: deferStartupLoads);
        VisualSearchPage.OpenSettingsRequested += OnVisualSearchOpenSettingsRequested;
        VisualSearchPage.OpenFolderInGalleryRequested += OnVisualSearchOpenFolderInGalleryRequested;
        VisualSearchPage.OpenInGalleryRequested += OnOpenInGalleryRequested;
        AutoArchivePage = new AutoArchivePageViewModel(dataContext, deferConfigLoad: deferStartupLoads);
        DataManagementPage = new DataManagementPageViewModel(dataContext, _coverService, autoLoad: false, workBasket: WorkBasket);
        DataManagementPage.OpenInGalleryRequested += OnOpenInGalleryRequested;
        SettingsPage = new SettingsPageViewModel(dataContext, deferHeavyInit: deferStartupLoads);
        SettingsPage.OpenVisualSearchRequested += OnSettingsOpenVisualSearchRequested;

        _dataContext.ThemeChanged += OnDataContextThemeChanged;
        _dataContext.SettingsChanged += OnDataContextSettingsChanged;
        _dataContext.OpenGalleryDslRequested += OnExternalOpenGalleryDslRequested;
    }

    public ISukiToastManager ToastManager => _dataContext.ToastManager;

    public event Action<ViewModelBase>? NavigateToPageRequested;

    /// <summary>請求將主程式視窗從最小化還原並帶到前景（不關閉既有獨立閱讀器視窗）。</summary>
    public event Action? ActivateMainWindowRequested;

    public IReadOnlyList<AccentThemeChoice> AccentOptions { get; }

    public WorkBasketViewModel WorkBasket { get; }

    public ExplorePageViewModel ExplorePage { get; }

    public GalleryPageViewModel GalleryPage { get; }

    public ReadingTrackPageViewModel ReadingTrackPage { get; }

    public VisualSearchPageViewModel VisualSearchPage { get; }

    public AutoArchivePageViewModel AutoArchivePage { get; }

    public DataManagementPageViewModel DataManagementPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public bool IsVisualSearchEnabled => _dataContext.Config.EnableVisualSearch;

    [ObservableProperty]
    private bool _isSideMenuExpanded = true;

    [ObservableProperty]
    private string _globalSearchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleLabel))]
    private bool _isDarkTheme;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentAccentShortLabel))]
    private string _currentAccentName;

    [ObservableProperty]
    private IBrush _currentAccentBrush;

    public string ThemeToggleLabel => IsDarkTheme ? "🌙 深色" : "☀️ 淺色";

    public string CurrentAccentShortLabel => AccentLabels.TryGetValue(CurrentAccentName, out var label)
        ? label
        : CurrentAccentName;

    /// <summary>唯讀模式時才在標題列顯示 🔒 提示；一般模式不顯示資料目錄標籤。</summary>
    public bool IsReadOnlyDatabase => _dataContext.IsReadOnlyDatabase;

    public string ReadOnlyBadgeTooltip =>
        $"資料目錄：{_dataContext.DataDirectory}\n模式：唯讀預覽（不寫入或遷移既有 cache.db；僅於系統設定按下儲存時寫入設定檔）";

    [RelayCommand]
    private void ToggleTheme()
    {
        _dataContext.ApplyAndSaveTheme(!_dataContext.IsDarkTheme, _dataContext.CurrentAccentName);
    }

    [RelayCommand]
    private void SelectAccent(string? accentName)
    {
        if (string.IsNullOrWhiteSpace(accentName))
        {
            return;
        }

        _dataContext.ApplyAndSaveTheme(_dataContext.IsDarkTheme, accentName);
    }

    partial void OnGlobalSearchTextChanged(string value)
    {
        if (_isSyncingSearch || _disposed)
        {
            return;
        }

        _isSyncingSearch = true;
        try
        {
            ExplorePage.SearchKeyword = value ?? string.Empty;
        }
        finally
        {
            _isSyncingSearch = false;
        }
    }

    private void OnOpenInGalleryRequested(string dsl)
    {
        if (_disposed)
        {
            return;
        }

        _ = GalleryPage.ApplyExternalDslQueryAsync(dsl);
        NavigateToPageRequested?.Invoke(GalleryPage);
    }

    internal void OpenGalleryDslFromExternal(string dsl)
    {
        OnExternalOpenGalleryDslRequested(dsl);
    }

    private void OnExternalOpenGalleryDslRequested(string dsl)
    {
        if (_disposed || string.IsNullOrWhiteSpace(dsl))
        {
            return;
        }

        OnOpenInGalleryRequested(dsl);
        ActivateMainWindowRequested?.Invoke();
    }

    private void OnVisualSearchOpenFolderInGalleryRequested(string folderPath, string? workPath)
    {
        if (_disposed)
        {
            return;
        }

        _ = GalleryPage.NavigateToFolderAndSelectWorkAsync(folderPath, workPath);
        NavigateToPageRequested?.Invoke(GalleryPage);
    }

    private void OnExplorePagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isSyncingSearch || _disposed || e.PropertyName != nameof(ExplorePageViewModel.SearchKeyword))
        {
            return;
        }

        var next = ExplorePage.SearchKeyword ?? string.Empty;
        if (string.Equals(GlobalSearchText, next, StringComparison.Ordinal))
        {
            return;
        }

        _isSyncingSearch = true;
        try
        {
            GlobalSearchText = next;
        }
        finally
        {
            _isSyncingSearch = false;
        }
    }

    [RelayCommand]
    private async Task ExecuteGlobalSearchAsync()
    {
        if (_disposed)
        {
            return;
        }

        var query = GlobalSearchText ?? string.Empty;
        ExplorePage.SearchKeyword = query;
        await Task.WhenAll(
            ExplorePage.ApplySearchImmediateAsync(),
            GalleryPage.ApplyExternalDslQueryAsync(query));
    }

    private void OnDataContextThemeChanged()
    {
        IsDarkTheme = _dataContext.IsDarkTheme;
        CurrentAccentName = _dataContext.CurrentAccentName;
        CurrentAccentBrush = new SolidColorBrush(AppDataContext.GetAccentPreviewColor(_dataContext.CurrentAccentName));

        foreach (var option in AccentOptions)
        {
            option.IsSelected = string.Equals(option.Name, _dataContext.CurrentAccentName, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void NotifyPageShown(object? pageViewModel)
    {
        if (ReferenceEquals(pageViewModel, SettingsPage))
        {
            SettingsPage.EnsureHeavyInitialized();
        }
        else if (ReferenceEquals(pageViewModel, VisualSearchPage))
        {
            VisualSearchPage.EnsureHeavyInitialized();
        }
        else if (ReferenceEquals(pageViewModel, AutoArchivePage))
        {
            AutoArchivePage.EnsureInitialized();
        }
        else if (ReferenceEquals(pageViewModel, DataManagementPage))
        {
            _ = DataManagementPage.EnsureLoadedAsync();
        }
    }

    public void StartDeferredInitialization()
    {
        if (_deferredInitStarted || _disposed) return;
        _deferredInitStarted = true;

        // 視窗出現後再非同步載入首頁探索牆與次要分頁，消除啟動時主執行緒阻塞與資料庫搶鎖
        _ = Task.Run(async () =>
        {
            if (_deferStartupLoads)
            {
                await ExplorePage.ReloadAllAsync(invalidateCache: false).ConfigureAwait(false);
            }

            await Task.WhenAll(
                GalleryPage.RefreshAsync(),
                ReadingTrackPage.RefreshAsync()).ConfigureAwait(false);
            await DataManagementPage.EnsureLoadedAsync().ConfigureAwait(false);
        });
    }

    private void OnVisualSearchOpenSettingsRequested()
    {
        NavigateToPageRequested?.Invoke(SettingsPage);
    }

    private void OnSettingsOpenVisualSearchRequested()
    {
        NavigateToPageRequested?.Invoke(VisualSearchPage);
    }

    private void OnWorkBasketLibrarySaved()
    {
        if (_disposed)
        {
            return;
        }

        if (GalleryPage.IsMyLibrariesSidebarMode)
        {
            _ = GalleryPage.RefreshAsync();
        }
    }

    private void OnDataContextSettingsChanged()
    {
        OnPropertyChanged(nameof(IsVisualSearchEnabled));
        WorkBasket.RefreshSaveTargets();
        _ = ExplorePage.RefreshCommand.ExecuteAsync(null);
        _ = GalleryPage.RefreshAsync();
        _ = ReadingTrackPage.RefreshAsync();
        VisualSearchPage.RefreshStatus();
        AutoArchivePage.RefreshConfigSummary();
        DataManagementPage.RefreshAll();
    }

    private static string FormatAccentLabel(string name)
    {
        return AccentLabels.TryGetValue(name, out var zh) ? $"{zh} {name}" : name;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dataContext.ThemeChanged -= OnDataContextThemeChanged;
        _dataContext.SettingsChanged -= OnDataContextSettingsChanged;
        _dataContext.OpenGalleryDslRequested -= OnExternalOpenGalleryDslRequested;
        ExplorePage.PropertyChanged -= OnExplorePagePropertyChanged;
        ExplorePage.OpenInGalleryRequested -= OnOpenInGalleryRequested;
        ExplorePage.Dispose();
        GalleryPage.Dispose();
        ReadingTrackPage.OpenInGalleryRequested -= OnOpenInGalleryRequested;
        ReadingTrackPage.OpenFolderInGalleryRequested -= OnVisualSearchOpenFolderInGalleryRequested;
        ReadingTrackPage.Dispose();
        VisualSearchPage.OpenSettingsRequested -= OnVisualSearchOpenSettingsRequested;
        VisualSearchPage.OpenFolderInGalleryRequested -= OnVisualSearchOpenFolderInGalleryRequested;
        VisualSearchPage.OpenInGalleryRequested -= OnOpenInGalleryRequested;
        VisualSearchPage.Dispose();
        SettingsPage.OpenVisualSearchRequested -= OnSettingsOpenVisualSearchRequested;
        DataManagementPage.OpenInGalleryRequested -= OnOpenInGalleryRequested;
        DataManagementPage.Dispose();
        WorkBasket.VirtualLibrarySaved -= OnWorkBasketLibrarySaved;
        WorkBasket.Dispose();
        _coverService.Dispose();
        // 封面服務停了之後再收尾寫回佇列（寫完剩下的縮圖），必須早於 AppDataContext 關閉 cache.db
        _thumbWriteBack?.Dispose();
    }
}
