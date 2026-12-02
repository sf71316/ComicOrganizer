using System.Collections.ObjectModel;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ComicOrganizer.App.Core;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.VisualSearch;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SkiaSharp;

namespace ComicOrganizer.Avalonia.ViewModels;

public sealed partial class VisualSearchHitCardVm : ObservableObject, IDisposable
{
    private readonly Action<VisualSearchHitCardVm> _onOpenInReader;
    private readonly Action<VisualSearchHitCardVm> _onRevealInExplorer;
    private readonly Action<VisualSearchHitCardVm>? _onOpenInGallery;

    public VisualSearchHitCardVm(
        int rank,
        VisualSearchHit hit,
        string displayTitle,
        string? authorName,
        Action<VisualSearchHitCardVm> onOpenInReader,
        Action<VisualSearchHitCardVm> onRevealInExplorer,
        Action<VisualSearchHitCardVm>? onOpenInGallery = null)
    {
        Rank = rank;
        Similarity = hit.Similarity;
        Meta = hit.Meta;
        DisplayTitle = displayTitle;
        AuthorName = string.IsNullOrWhiteSpace(authorName) ? "未登錄作者" : authorName;
        _onOpenInReader = onOpenInReader;
        _onRevealInExplorer = onRevealInExplorer;
        _onOpenInGallery = onOpenInGallery;
    }

    public int Rank { get; }
    public float Similarity { get; }
    public VisualVectorMeta Meta { get; }
    public string DisplayTitle { get; }
    public string AuthorName { get; }

    public string SimilarityText => $"{Math.Clamp(Similarity * 100f, 0f, 100f):F1}%";

    public IBrush SimilarityBadgeBrush => Similarity switch
    {
        >= 0.85f => new SolidColorBrush(Color.Parse("#16A34A")),
        >= 0.70f => new SolidColorBrush(Color.Parse("#0284C7")),
        _ => new SolidColorBrush(Color.Parse("#D97706")),
    };

    public string MatchKindBadge => Meta.RegionKind switch
    {
        VisualRegionKind.Head => "👤 角色頭像命中",
        VisualRegionKind.Panel => "📐 分鏡裁切命中",
        _ => "🖼 整頁原圖",
    };
    public string PageBadgeText => $"第 {Meta.PageNo} 頁 · {Meta.EntryName}";

    [ObservableProperty]
    private Bitmap? _previewBitmap;

    public void LoadPreviewOnBackground()
    {
        _ = Task.Run(() =>
        {
            var jpeg = VisualSearchEngine.RenderHitPreviewJpeg(Meta, maxWidth: 340);
            if (jpeg is { Length: > 0 })
            {
                using var ms = new MemoryStream(jpeg, writable: false);
                var bmp = new Bitmap(ms);
                ExploreCardVmBase.DefaultRunOnUiAsync(() =>
                {
                    PreviewBitmap?.Dispose();
                    PreviewBitmap = bmp;
                });
            }
        });
    }

    [RelayCommand]
    private void OpenInReader() => _onOpenInReader(this);

    [RelayCommand]
    private void OpenInGallery() => _onOpenInGallery?.Invoke(this);

    [RelayCommand]
    private void RevealInExplorer() => _onRevealInExplorer(this);

    public void Dispose()
    {
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
    }
}

/// <summary>人物畫風相似命中卡片 ViewModel（Kaloscope 3.0）。</summary>
public sealed partial class VisualStyleHitCardVm : ObservableObject, IDisposable
{
    private readonly Func<string, byte[]?>? _loadThumbFallback;
    private readonly Action<VisualStyleHitCardVm> _onOpenInReader;
    private readonly Action<VisualStyleHitCardVm> _onOpenInGallery;
    private readonly Action<VisualStyleHitCardVm> _onFilterAuthorInGallery;
    private readonly Action<VisualStyleHitCardVm> _onRevealInExplorer;

    public VisualStyleHitCardVm(
        int rank,
        VisualStyleSearchHit hit,
        string displayTitle,
        string? authorName,
        int sameAuthorHitCount,
        Action<VisualStyleHitCardVm> onOpenInReader,
        Action<VisualStyleHitCardVm> onOpenInGallery,
        Action<VisualStyleHitCardVm> onFilterAuthorInGallery,
        Action<VisualStyleHitCardVm> onRevealInExplorer,
        Func<string, byte[]?>? loadThumbFallback = null)
    {
        Rank = rank;
        Similarity = hit.Similarity;
        Meta = hit.Meta;
        MatchedVariant = hit.MatchedVariant;
        DisplayTitle = displayTitle;
        AuthorName = string.IsNullOrWhiteSpace(authorName) ? "未登錄作者" : authorName;
        SameAuthorHitCount = Math.Max(1, sameAuthorHitCount);
        _onOpenInReader = onOpenInReader;
        _onOpenInGallery = onOpenInGallery;
        _onFilterAuthorInGallery = onFilterAuthorInGallery;
        _onRevealInExplorer = onRevealInExplorer;
        _loadThumbFallback = loadThumbFallback;
    }

    public int Rank { get; }
    public float Similarity { get; }
    public VisualStyleVectorMeta Meta { get; }
    public VisualStyleVariant MatchedVariant { get; }
    public string DisplayTitle { get; }
    public string AuthorName { get; }
    public int SameAuthorHitCount { get; }

    public bool HasKnownAuthor => !string.IsNullOrWhiteSpace(AuthorName) && !string.Equals(AuthorName, "未登錄作者", StringComparison.Ordinal);

    public string SimilarityText => $"{Math.Clamp(Similarity * 100f, 0f, 100f):F1}%";

    public IBrush SimilarityBadgeBrush => Similarity switch
    {
        >= 0.78f => new SolidColorBrush(Color.Parse("#16A34A")),
        >= 0.62f => new SolidColorBrush(Color.Parse("#0284C7")),
        _ => new SolidColorBrush(Color.Parse("#D97706")),
    };

    public string MatchKindBadge => MatchedVariant == VisualStyleVariant.Grayscale
        ? "🖋 灰階線條比對"
        : "🎨 彩圖畫風比對";

    public string AuthorBadgeText => HasKnownAuthor && SameAuthorHitCount > 1
        ? $"{AuthorName}（此作者共命中 {SameAuthorHitCount} 本）"
        : AuthorName;

    [ObservableProperty]
    private Bitmap? _previewBitmap;

    public void LoadPreviewOnBackground()
    {
        _ = Task.Run(() =>
        {
            byte[]? jpeg = _loadThumbFallback?.Invoke(Meta.MangaPath);
            if (jpeg is not { Length: > 0 })
            {
                jpeg = VisualSearchEngine.RenderCoverPreviewJpeg(Meta.MangaPath, maxWidth: 340);
            }
            if (jpeg is { Length: > 0 })
            {
                using var ms = new MemoryStream(jpeg, writable: false);
                var bmp = new Bitmap(ms);
                ExploreCardVmBase.DefaultRunOnUiAsync(() =>
                {
                    PreviewBitmap?.Dispose();
                    PreviewBitmap = bmp;
                });
            }
        });
    }

    [RelayCommand]
    private void OpenInReader() => _onOpenInReader(this);

    [RelayCommand]
    private void OpenInGallery() => _onOpenInGallery(this);

    [RelayCommand]
    private void FilterAuthorInGallery() => _onFilterAuthorInGallery(this);

    [RelayCommand]
    private void RevealInExplorer() => _onRevealInExplorer(this);

    public void Dispose()
    {
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
    }
}

/// <summary>
/// 「🔎 圖搜漫」頁面 ViewModel：
/// - 支援 Ctrl+V 貼上截圖、拖曳圖片檔與選檔一次查詢（純 CPU + MMap 同時比對原頁分鏡與 Kaloscope 人物畫風，0 VRAM）。
/// - 透過獨立 --visual-index-worker 子行程進行 GPU 建庫與增量同步（含新作者發現、搬移零重算、刪除清理、中斷續建與人頭/畫風增量補建）。
/// </summary>
public sealed partial class VisualSearchPageViewModel : ViewModelBase, IDisposable
{
    private readonly AppDataContext _dataContext;
    private readonly VisualIndexHostService _hostService;
    private readonly IExternalLauncher _externalLauncher;
    private readonly IReaderWindowLauncher _readerLauncher;
    private readonly Func<Action, Task> _runOnUiAsync;
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly List<(VisualStyleSearchHit Hit, string DisplayTitle, string? AuthorName)> _rawStyleHits = [];

    private VisualSearchEngine? _searchEngine;
    private bool _disposed;

    private bool _heavyInitialized;

    public VisualSearchPageViewModel(
        AppDataContext dataContext,
        IExternalLauncher? externalLauncher = null,
        IReaderWindowLauncher? readerLauncher = null,
        Func<Action, Task>? runOnUiAsync = null,
        bool deferHeavyInit = false)
    {
        _dataContext = dataContext ?? throw new ArgumentNullException(nameof(dataContext));
        _hostService = dataContext.VisualIndexHost;
        _externalLauncher = externalLauncher ?? new SystemExternalLauncher();
        _readerLauncher = readerLauncher ?? new AvaloniaReaderWindowLauncher(dataContext);
        _runOnUiAsync = runOnUiAsync ?? ExploreCardVmBase.DefaultRunOnUiAsync;

        _isFeatureEnabled = dataContext.Config.EnableVisualSearch;
        _enableMultiCropRerank = dataContext.Config.VisualSearchEnableMultiCropRerank;

        _hostService.ProgressReceived += OnHostProgress;
        _hostService.Completed += OnHostCompleted;
        _hostService.ErrorReceived += OnHostError;
        _hostService.RunningStateChanged += OnHostRunningChanged;

        if (!deferHeavyInit)
        {
            RefreshStatus();
        }
    }

    public void EnsureHeavyInitialized()
    {
        if (_heavyInitialized)
        {
            return;
        }

        RefreshStatus();
    }

    public ObservableCollection<VisualSearchHitCardVm> SearchHits { get; } = new();

    public ObservableCollection<VisualStyleHitCardVm> StyleHits { get; } = new();

    public event Action? OpenSettingsRequested;
    public event Action<string, string?>? OpenFolderInGalleryRequested;
    public event Action<string>? OpenInGalleryRequested;

    [ObservableProperty]
    private bool _isFeatureEnabled;

    [ObservableProperty]
    private bool _areModelsReady;

    [ObservableProperty]
    private string _modelsBannerText = string.Empty;

    [ObservableProperty]
    private string _indexSummaryText = "尚未建立視覺索引";

    [ObservableProperty]
    private string _shardsSummaryText = string.Empty;

    [ObservableProperty]
    private bool _isIndexing;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _progressStatusText = "待機中（0 VRAM）";

    [ObservableProperty]
    private bool _needsCompactionHint;

    [ObservableProperty]
    private bool _confirmRebuildPending;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private bool _enableMultiCropRerank = true;

    [ObservableProperty]
    private Bitmap? _queryPreviewBitmap;

    [ObservableProperty]
    private bool _hasQueryImage;

    [ObservableProperty]
    private string _querySourceInfo = "按 Ctrl+V 貼上截圖、拖曳圖片至此，或點擊上方選擇截圖";

    [ObservableProperty]
    private string _queryMetricsText = "等待查詢截圖…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyResults))]
    [NotifyPropertyChangedFor(nameof(IsPanelPrimary))]
    [NotifyPropertyChangedFor(nameof(PanelSectionRow))]
    [NotifyPropertyChangedFor(nameof(StyleSectionRow))]
    [NotifyPropertyChangedFor(nameof(ShowPanelCollapseToggle))]
    [NotifyPropertyChangedFor(nameof(PanelSectionToggleText))]
    private bool _hasSearchResults;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyResults))]
    [NotifyPropertyChangedFor(nameof(IsPanelPrimary))]
    [NotifyPropertyChangedFor(nameof(PanelSectionRow))]
    [NotifyPropertyChangedFor(nameof(StyleSectionRow))]
    [NotifyPropertyChangedFor(nameof(ShowPanelCollapseToggle))]
    [NotifyPropertyChangedFor(nameof(PanelSectionToggleText))]
    private bool _hasStyleResults;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelPrimary))]
    [NotifyPropertyChangedFor(nameof(PanelSectionRow))]
    [NotifyPropertyChangedFor(nameof(StyleSectionRow))]
    [NotifyPropertyChangedFor(nameof(ShowPanelCollapseToggle))]
    [NotifyPropertyChangedFor(nameof(PanelSectionToggleText))]
    private float _topPanelSimilarity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSectionToggleText))]
    private bool _isPanelSectionExpanded = true;

    [ObservableProperty]
    private bool _groupStyleByAuthor = true;

    [ObservableProperty]
    private string _styleSectionSummaryText = string.Empty;

    [ObservableProperty]
    private string _panelSectionHeaderText = "🎯 原頁／分鏡命中";

    public bool HasAnyResults => HasSearchResults || HasStyleResults;

    public bool IsPanelPrimary => HasSearchResults && (!HasStyleResults || TopPanelSimilarity >= 0.70f);

    public int PanelSectionRow => IsPanelPrimary ? 0 : 1;

    public int StyleSectionRow => IsPanelPrimary ? 1 : 0;

    public bool ShowPanelCollapseToggle => HasSearchResults && HasStyleResults && TopPanelSimilarity < 0.70f;

    public string PanelSectionToggleText => IsPanelSectionExpanded
        ? "▼ 收合原頁低信心候選"
        : $"▶ 展開原頁低信心候選（{SearchHits.Count} 筆 · 最高 {Math.Clamp(TopPanelSimilarity * 100f, 0f, 100f):F1}%）";

    public string StyleGroupModeToggleText => GroupStyleByAuthor ? "👤 已依作者合併代表作" : "📚 已展開全部作品";

    partial void OnGroupStyleByAuthorChanged(bool value)
    {
        OnPropertyChanged(nameof(StyleGroupModeToggleText));
        RebuildStyleCardsFromRaw();
    }

    [RelayCommand]
    private void TogglePanelSectionExpanded() => IsPanelSectionExpanded = !IsPanelSectionExpanded;

    [RelayCommand]
    private void ToggleGroupStyleByAuthor() => GroupStyleByAuthor = !GroupStyleByAuthor;

    public string SyncButtonText => IsIndexing ? "⏹ 停止建庫" : "⚡ 增量更新索引";
    public string RebuildButtonText => ConfirmRebuildPending ? "⚠️ 再次點擊確認清空重建" : "🗑️ 全部重建";

    partial void OnIsIndexingChanged(bool value) => OnPropertyChanged(nameof(SyncButtonText));
    partial void OnConfirmRebuildPendingChanged(bool value) => OnPropertyChanged(nameof(RebuildButtonText));

    [RelayCommand]
    public void RefreshStatus()
    {
        _heavyInitialized = true;
        var cfg = _dataContext.Config;
        IsFeatureEnabled = cfg.EnableVisualSearch;
        EnableMultiCropRerank = cfg.VisualSearchEnableMultiCropRerank;

        var paths = new VisualSearchPaths(_dataContext.DataDirectory);
        AreModelsReady = paths.AreModelsReady();
        ModelsBannerText = AreModelsReady
            ? $"ONNX 模型已就緒：{paths.ModelsDirectory}"
            : $"⚠️ 尚未安裝 ONNX 模型（需下載／匯入 {VisualSearchPaths.PanelModelFileName} 與 {VisualSearchPaths.EmbedModelFileName}）。";

        ConfirmRebuildPending = false;
        RefreshIndexOverview(paths);
    }

    private void RefreshIndexOverview(VisualSearchPaths paths)
    {
        if (!File.Exists(paths.DatabasePath))
        {
            IndexSummaryText = "尚未建立視覺索引（點擊右側「⚡ 增量更新索引」開始首次掃描）";
            ShardsSummaryText = $"目標漫畫庫：{(_dataContext.Config.RootDirectory is { Length: > 0 } r ? r : "尚未設定")}";
            NeedsCompactionHint = false;
            return;
        }

        try
        {
            using var db = new VisualIndexDatabase(paths.DatabasePath, readOnly: true);
            var ov = db.GetOverview();
            long diskBytes = paths.GetTotalDiskUsageBytes();
            double diskMb = diskBytes / (1024.0 * 1024.0);
            string updatedText = ov.LastUpdatedUnixSec > 0
                ? DateTimeOffset.FromUnixTimeSeconds(ov.LastUpdatedUnixSec).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
                : "-";

            IndexSummaryText =
                $"已索引 {ov.MangaCount:N0} 本 · {ov.TotalPages:N0} 頁 · {ov.ActiveVectorCount:N0} 筆分鏡向量" +
                (ov.HeadVectorCount > 0 ? $"（含頭像 {ov.HeadVectorCount:N0}）" : "") +
                (ov.StyleVectorCount > 0 ? $" · 畫風 {ov.StyleIndexedMangaCount:N0} 本（{ov.StyleVectorCount:N0} 筆）" : "") +
                $" · 佔用 {diskMb:F1} MB（更新：{updatedText}）";

            int pendingHeadBackfill = _dataContext.Config.VisualSearchEnableHeadIndex && paths.IsHeadModelReady()
                ? Math.Max(0, ov.MangaCount - ov.HeadIndexedMangaCount)
                : 0;
            string headHint = pendingHeadBackfill > 0
                ? $" · 尚有 {pendingHeadBackfill:N0} 本待增量補建頭像索引"
                : (_dataContext.Config.VisualSearchEnableHeadIndex && !paths.IsHeadModelReady()
                    ? " · 已開啟頭像索引（尚缺 head_detector.onnx）"
                    : "");

            int pendingStyleBackfill = _dataContext.Config.VisualSearchEnableStyleIndex && paths.IsStyleModelReady()
                ? Math.Max(0, ov.MangaCount - ov.StyleIndexedMangaCount)
                : 0;
            string styleHint = pendingStyleBackfill > 0
                ? $" · 尚有 {pendingStyleBackfill:N0} 本待增量補建畫風索引"
                : (_dataContext.Config.VisualSearchEnableStyleIndex && !paths.IsStyleModelReady()
                    ? " · 已開啟畫風索引（尚缺 style_encoder.onnx）"
                    : "");

            ShardsSummaryText = (ov.Shards.Count == 0
                ? "尚無向量分片"
                : $"向量分片：分鏡 {ov.Shards.Count} 個" + (ov.StyleShards is { Count: > 0 } ? $" / 畫風 {ov.StyleShards.Count} 個" : "") + $" · 待回收刪除紀錄：{ov.DeletedVectorCount:N0} 筆") + headHint + styleHint;

            NeedsCompactionHint = ov.Shards.Any(s => s.DeletedCount > 0 && s.DeletedRatio >= 0.15)
                || (ov.StyleShards != null && ov.StyleShards.Any(s => s.DeletedCount > 0 && s.DeletedRatio >= 0.15));
        }
        catch (Exception ex)
        {
            IndexSummaryText = $"讀取視覺索引狀態失敗：{ex.Message}";
        }
    }

    [RelayCommand]
    private void GoToSettings() => OpenSettingsRequested?.Invoke();

    // 允許建庫執行期間再次點擊同顆按鈕以觸發「⏹ 停止建庫」（底層 _hostService 已有 _runGate 防重入）
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task StartOrStopIncrementalSyncAsync()
    {
        if (IsIndexing)
        {
            ProgressStatusText = "正在安全停止建庫並保存已完成作品…";
            _hostService.RequestStopGracefully();
            return;
        }

        await RunWorkerSyncAsync(rebuild: false);
    }

    [RelayCommand]
    public async Task RebuildIndexAsync()
    {
        if (IsIndexing) return;
        if (!ConfirmRebuildPending)
        {
            ConfirmRebuildPending = true;
            _dataContext.TryShowToast("確認全部重建", "再次點擊「全部重建」將清空現有視覺索引並從頭掃描。", NotificationType.Warning);
            return;
        }

        ConfirmRebuildPending = false;
        await RunWorkerSyncAsync(rebuild: true);
    }

    private async Task RunWorkerSyncAsync(bool rebuild)
    {
        var cfg = _dataContext.Config;
        if (string.IsNullOrWhiteSpace(cfg.RootDirectory) || !Directory.Exists(cfg.RootDirectory))
        {
            _dataContext.TryShowToast("找不到漫畫庫目錄", "請先至系統設定配置有效的漫畫庫根目錄 (RootDirectory)。", NotificationType.Warning);
            return;
        }

        var paths = new VisualSearchPaths(_dataContext.DataDirectory);
        if (!paths.AreModelsReady())
        {
            _dataContext.TryShowToast("模型尚未就緒", "請先至系統設定下載或匯入 ONNX 模型。", NotificationType.Warning);
            return;
        }

        bool enableHeadIndex = cfg.VisualSearchEnableHeadIndex;
        if (enableHeadIndex && !paths.IsHeadModelReady())
        {
            _dataContext.TryShowToast(
                "尚未匯入頭像偵測模型",
                $"已開啟角色頭像索引但找不到 {VisualSearchPaths.HeadModelFileName}，本次僅同步整頁與分鏡。",
                NotificationType.Warning,
                5);
        }

        bool enableStyleIndex = cfg.VisualSearchEnableStyleIndex;
        if (enableStyleIndex && !paths.IsStyleModelReady())
        {
            _dataContext.TryShowToast(
                "尚未匯入人物畫風模型",
                $"已開啟人物畫風索引但找不到 {VisualSearchPaths.StyleModelFileName}，本次略過畫風建庫。",
                NotificationType.Warning,
                5);
        }

        // 先釋放查詢 MMap 句柄，防止 Windows 鎖檔衝突
        DisposeSearchEngine();
        ProgressPercent = 0;
        ProgressStatusText = rebuild ? "準備清空並全部重建索引…" : "正在啟動 GPU 增量建庫子行程…";

        await _hostService.RunSyncWorkerAsync(
            cfg.RootDirectory,
            specificPaths: null,
            rebuild: rebuild,
            enableHeadIndex: enableHeadIndex,
            enableStyleIndex: enableStyleIndex).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task CompactShardsAsync()
    {
        if (IsIndexing) return;
        var paths = new VisualSearchPaths(_dataContext.DataDirectory);
        if (!File.Exists(paths.DatabasePath)) return;

        DisposeSearchEngine();
        ProgressStatusText = "正在壓縮向量分片與回收空間…";
        try
        {
            int count = await Task.Run(() => VisualIndexingPipeline.CompactShards(paths, minDeletedRatio: 0.01)).ConfigureAwait(false);
            await _runOnUiAsync(() =>
            {
                RefreshIndexOverview(paths);
                ProgressStatusText = $"分片重整完成（已壓縮 {count} 個分片，0 VRAM）";
                _dataContext.TryShowToast("空間已回收", $"已完成 {count} 個向量分片壓縮重整。", NotificationType.Success);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _runOnUiAsync(() =>
            {
                ProgressStatusText = $"重整失敗：{ex.Message}";
                _dataContext.TryShowToast("重整分片失敗", ex.Message, NotificationType.Error, 4);
            }).ConfigureAwait(false);
        }
    }

    public async Task SearchFromImageBytesAsync(byte[] encodedBytes, string sourceLabel)
    {
        SKBitmap? bmp = null;
        try
        {
            bmp = SKBitmap.Decode(encodedBytes);
        }
        catch { }

        if (bmp == null)
        {
            _dataContext.TryShowToast("無法讀取圖片", $"格式不支援或圖片損毀：{sourceLabel}", NotificationType.Warning);
            return;
        }

        using (bmp)
        {
            await SearchWithBitmapAsync(bmp, sourceLabel).ConfigureAwait(false);
        }
    }

    public async Task SearchWithBitmapAsync(SKBitmap queryBitmap, string sourceLabel)
    {
        var paths = new VisualSearchPaths(_dataContext.DataDirectory);
        if (!paths.AreModelsReady())
        {
            _dataContext.TryShowToast("模型尚未就緒", "請先於系統設定頁下載或匯入 ONNX 模型。", NotificationType.Warning);
            return;
        }
        if (!File.Exists(paths.DatabasePath))
        {
            _dataContext.TryShowToast("尚未建立索引", "請先點擊「⚡ 增量更新索引」建立漫畫庫視覺索引。", NotificationType.Warning);
            return;
        }

        // 先於 UI 更新查詢截圖預覽
        using var previewImg = SKImage.FromBitmap(queryBitmap);
        using var previewEncoded = previewImg.Encode(SKEncodedImageFormat.Png, 90);
        byte[] previewBytes = previewEncoded.ToArray();
        int qW = queryBitmap.Width;
        int qH = queryBitmap.Height;

        await _runOnUiAsync(() =>
        {
            using var ms = new MemoryStream(previewBytes, writable: false);
            QueryPreviewBitmap?.Dispose();
            QueryPreviewBitmap = new Bitmap(ms);
            HasQueryImage = true;
            QuerySourceInfo = $"{sourceLabel}（{qW} × {qH}）";
            IsSearching = true;
            QueryMetricsText = "正在以純 CPU + MMap 搜尋…";
        }).ConfigureAwait(false);

        using var bitmapCopy = queryBitmap.Copy();

        await _searchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool includeStyleSearch = paths.IsStyleModelReady() && paths.HasAnyStyleShard();
            var unifiedReport = await Task.Run(() =>
            {
                _searchEngine ??= new VisualSearchEngine(paths);
                return _searchEngine.SearchUnified(
                    bitmapCopy,
                    panelTopK: 12,
                    styleTopK: 40,
                    trimBorders: true,
                    enableMultiCropRerank: EnableMultiCropRerank,
                    includeStyleSearch: includeStyleSearch);
            }).ConfigureAwait(false);

            var panelReport = unifiedReport.PanelReport;

            // 嘗試從主庫 cache.db 補齊作者與正式標題（唯讀快速查詢）
            var cards = new List<VisualSearchHitCardVm>(panelReport.Hits.Count);
            for (int i = 0; i < panelReport.Hits.Count; i++)
            {
                var hit = panelReport.Hits[i];
                var (title, author) = TryResolveWorkInfoFromMainStore(hit.Meta.MangaPath, hit.Meta.MangaTitle);
                var card = new VisualSearchHitCardVm(i + 1, hit, title, author, OnOpenHitInReader, OnRevealHitInExplorer, OnOpenHitInGallery);
                card.LoadPreviewOnBackground();
                cards.Add(card);
            }

            var resolvedStyles = new List<(VisualStyleSearchHit Hit, string DisplayTitle, string? AuthorName)>(unifiedReport.StyleHits.Count);
            foreach (var styleHit in unifiedReport.StyleHits)
            {
                var (title, author) = TryResolveWorkInfoFromMainStore(styleHit.Meta.MangaPath, styleHit.Meta.MangaTitle);
                resolvedStyles.Add((styleHit, title, author));
            }

            float topPanelSim = panelReport.Hits.Count > 0 ? panelReport.Hits[0].Similarity : 0f;

            await _runOnUiAsync(() =>
            {
                ClearHitCards();
                foreach (var c in cards) SearchHits.Add(c);
                TopPanelSimilarity = topPanelSim;
                HasSearchResults = SearchHits.Count > 0;
                ApplyRawStyleHits(resolvedStyles);

                // 當分鏡未達高信心（< 70%）且有畫風結果時，自動收合原頁候選並優先置頂展示人物畫風
                IsPanelSectionExpanded = !HasStyleResults || topPanelSim >= 0.70f;
                PanelSectionHeaderText = $"🎯 原頁／分鏡命中（{SearchHits.Count} 筆）";

                if (unifiedReport.StyleSearchExecuted)
                {
                    QueryMetricsText =
                        $"原頁 {SearchHits.Count} 筆 · 畫風 {StyleHits.Count} 項（原候選 {_rawStyleHits.Count} 本）· 總計 {unifiedReport.TotalMs:F1} ms" +
                        $"（SSCD {panelReport.TotalMs:F1} + 畫風 {unifiedReport.StyleEmbedMs + unifiedReport.StyleSearchMs:F1} ms · 0 VRAM）";
                }
                else
                {
                    QueryMetricsText =
                        $"命中 {SearchHits.Count} 筆 · 總計 {panelReport.TotalMs:F1} ms" +
                        $"（前處理 {panelReport.PreprocessMs:F1} + CPU推論 {panelReport.EmbedMs:F1} + MMap {panelReport.VectorSearchMs:F1} ms" +
                        (panelReport.RerankTriggered ? $" + Multi-Crop精排 {panelReport.RerankMs:F1} ms" : "") +
                        " · 0 VRAM）";
                }
                IsSearching = false;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string detail = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
            await _runOnUiAsync(() =>
            {
                IsSearching = false;
                QueryMetricsText = $"搜尋失敗：{detail}";
                _dataContext.TryShowToast("圖搜漫失敗", detail, NotificationType.Error, 5);
            }).ConfigureAwait(false);
        }
        finally
        {
            _searchGate.Release();
        }
    }

    private (string Title, string? Author) TryResolveWorkInfoFromMainStore(string mangaPath, string fallbackTitle)
    {
        try
        {
            var view = _dataContext.MetaStore.GetWorkDetail(mangaPath);
            if (view != null)
            {
                return (
                    string.IsNullOrWhiteSpace(view.Title) ? fallbackTitle : view.Title,
                    view.AuthorMainName);
            }
        }
        catch
        {
        }
        return (fallbackTitle, null);
    }

    [RelayCommand]
    public void ClearQuery()
    {
        QueryPreviewBitmap?.Dispose();
        QueryPreviewBitmap = null;
        HasQueryImage = false;
        QuerySourceInfo = "按 Ctrl+V 貼上截圖、拖曳圖片至此，或點擊上方選擇截圖";
        QueryMetricsText = "等待查詢截圖…";
        ClearHitCards();
        _rawStyleHits.Clear();
        ClearStyleCards();
        HasSearchResults = false;
        HasStyleResults = false;
        TopPanelSimilarity = 0f;
        IsPanelSectionExpanded = true;
        StyleSectionSummaryText = string.Empty;
    }

    internal void ApplyRawStyleHits(IEnumerable<(VisualStyleSearchHit Hit, string DisplayTitle, string? AuthorName)> items, bool loadPreviews = true)
    {
        _rawStyleHits.Clear();
        _rawStyleHits.AddRange(items.OrderByDescending(x => x.Hit.Similarity));
        RebuildStyleCardsFromRaw(loadPreviews);
    }

    private void RebuildStyleCardsFromRaw(bool loadPreviews = true)
    {
        ClearStyleCards();
        if (_rawStyleHits.Count == 0)
        {
            HasStyleResults = false;
            StyleSectionSummaryText = string.Empty;
            return;
        }

        // 先統計每位已知作者於本次命中清單中的總本數
        var authorCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _rawStyleHits)
        {
            if (!string.IsNullOrWhiteSpace(item.AuthorName) &&
                !string.Equals(item.AuthorName, "未登錄作者", StringComparison.Ordinal))
            {
                authorCounts[item.AuthorName] = authorCounts.GetValueOrDefault(item.AuthorName, 0) + 1;
            }
        }

        IEnumerable<(VisualStyleSearchHit Hit, string DisplayTitle, string? AuthorName)> selected;
        if (GroupStyleByAuthor)
        {
            var seenAuthors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<(VisualStyleSearchHit Hit, string DisplayTitle, string? AuthorName)>();
            foreach (var item in _rawStyleHits)
            {
                bool hasKnownAuthor = !string.IsNullOrWhiteSpace(item.AuthorName)
                    && !string.Equals(item.AuthorName, "未登錄作者", StringComparison.Ordinal);
                if (!hasKnownAuthor || seenAuthors.Add(item.AuthorName!))
                {
                    list.Add(item);
                }
            }
            selected = list.Take(16);
        }
        else
        {
            selected = _rawStyleHits.Take(24);
        }

        int rank = 1;
        foreach (var (hit, title, author) in selected)
        {
            int sameCount = !string.IsNullOrWhiteSpace(author) && authorCounts.TryGetValue(author, out int c) ? c : 1;
            var card = new VisualStyleHitCardVm(
                rank++,
                hit,
                title,
                author,
                sameCount,
                OnOpenStyleHitInReader,
                OnOpenStyleHitInGallery,
                OnFilterStyleAuthorInGallery,
                OnRevealStyleHitInExplorer);
            if (loadPreviews)
            {
                card.LoadPreviewOnBackground();
            }
            StyleHits.Add(card);
        }

        HasStyleResults = StyleHits.Count > 0;
        StyleSectionSummaryText = GroupStyleByAuthor
            ? $"依作者彙整 {StyleHits.Count} 位代表作（共命中 {_rawStyleHits.Count} 本）"
            : $"顯示全部 {StyleHits.Count} 本相似畫風作品";
    }

    private void ClearHitCards()
    {
        foreach (var card in SearchHits) card.Dispose();
        SearchHits.Clear();
    }

    private void ClearStyleCards()
    {
        foreach (var card in StyleHits) card.Dispose();
        StyleHits.Clear();
    }

    private void OnOpenHitInReader(VisualSearchHitCardVm card)
    {
        (float X, float Y, float W, float H)? highlight = card.Meta.IsFullPage
            ? null
            : (card.Meta.X, card.Meta.Y, card.Meta.W, card.Meta.H);

        if (!_readerLauncher.OpenInReaderAtPage(
                card.Meta.MangaPath,
                Math.Max(0, card.Meta.PageNo - 1),
                highlight,
                card.DisplayTitle,
                card.AuthorName == "未登錄作者" ? null : card.AuthorName,
                onReaderClosed: null,
                out var error))
        {
            _dataContext.TryShowToast("無法開啟閱讀器", error ?? card.Meta.MangaPath, NotificationType.Warning);
        }
    }

    private void OnOpenStyleHitInReader(VisualStyleHitCardVm card)
    {
        if (!_readerLauncher.OpenInReaderAtPage(
                card.Meta.MangaPath,
                0,
                highlightBox: null,
                card.DisplayTitle,
                card.AuthorName == "未登錄作者" ? null : card.AuthorName,
                onReaderClosed: null,
                out var error))
        {
            _dataContext.TryShowToast("無法開啟閱讀器", error ?? card.Meta.MangaPath, NotificationType.Warning);
        }
    }

    internal void OnOpenHitInGallery(VisualSearchHitCardVm card)
        => NavigateToWorkOrAuthorInGallery(card.Meta.MangaPath, card.AuthorName);

    private void OnOpenStyleHitInGallery(VisualStyleHitCardVm card)
        => NavigateToWorkOrAuthorInGallery(card.Meta.MangaPath, card.AuthorName);

    private void OnFilterStyleAuthorInGallery(VisualStyleHitCardVm card)
    {
        if (_disposed) return;
        if (!string.IsNullOrWhiteSpace(card.AuthorName) &&
            !string.Equals(card.AuthorName, "未登錄作者", StringComparison.Ordinal))
        {
            var escaped = card.AuthorName.Replace("\"", "\\\"");
            OpenInGalleryRequested?.Invoke($"artist:\"{escaped}\"");
            return;
        }
        NavigateToWorkOrAuthorInGallery(card.Meta.MangaPath, card.AuthorName);
    }

    private void NavigateToWorkOrAuthorInGallery(string mangaPath, string? authorName)
    {
        if (_disposed)
        {
            return;
        }

        var parentDir = Path.GetDirectoryName(mangaPath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            OpenFolderInGalleryRequested?.Invoke(parentDir, mangaPath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(authorName) &&
            !string.Equals(authorName, "未登錄作者", StringComparison.Ordinal))
        {
            var escaped = authorName.Replace("\"", "\\\"");
            OpenInGalleryRequested?.Invoke($"artist:\"{escaped}\"");
            return;
        }

        _dataContext.TryShowToast("無法定位作品集", mangaPath, NotificationType.Warning);
    }

    private void OnRevealHitInExplorer(VisualSearchHitCardVm card)
        => RevealPathInExplorer(card.Meta.MangaPath);

    private void OnRevealStyleHitInExplorer(VisualStyleHitCardVm card)
        => RevealPathInExplorer(card.Meta.MangaPath);

    private void RevealPathInExplorer(string path)
    {
        if (!_externalLauncher.RevealInFileExplorer(path, out var error))
        {
            _dataContext.TryShowToast("無法開啟檔案總管", error ?? path, NotificationType.Warning);
        }
    }

    private void OnHostProgress(VisualIndexProgress prog)
    {
        _ = _runOnUiAsync(() =>
        {
            double pct = prog.TotalComics > 0
                ? Math.Clamp(100.0 * prog.DoneComics / prog.TotalComics, 0, 100)
                : 0;
            ProgressPercent = pct;
            ProgressStatusText = prog.TotalComics > 0
                ? $"{prog.Phase} {prog.DoneComics}/{prog.TotalComics} 本（{prog.DonePages:N0} 頁 / +{prog.AddedVectors:N0} 向量）· {prog.CurrentTitle}"
                : prog.Phase;
        });
    }

    private void OnHostCompleted(VisualSyncSummary summary)
    {
        _ = _runOnUiAsync(() =>
        {
            RefreshIndexOverview(new VisualSearchPaths(_dataContext.DataDirectory));
            ProgressPercent = 100;
            string statusPrefix = summary.WasCancelled ? "已安全中斷續建" : "增量同步完成";
            string headPart = summary.HeadBackfilledComics > 0
                ? $" · 補建頭像 {summary.HeadBackfilledComics} 本"
                : "";
            string stylePart = summary.StyleBackfilledComics > 0
                ? $" · 補建畫風 {summary.StyleBackfilledComics} 本"
                : "";
            ProgressStatusText =
                $"{statusPrefix}：新增 {summary.IndexedComics} 本{headPart}{stylePart}（{summary.TotalPages:N0} 頁 / +{summary.TotalVectorsAdded:N0} 向量）· " +
                $"搬移 {summary.MovedComics} · 清理 {summary.DeletedComics} · 略過 {summary.SkippedUnchanged} · {summary.ElapsedSeconds:F1}s（VRAM 已歸零）";

            _dataContext.TryShowToast(
                statusPrefix,
                ProgressStatusText,
                summary.WasCancelled ? NotificationType.Warning : NotificationType.Success);
        });
    }

    private void OnHostError(string error)
    {
        _ = _runOnUiAsync(() =>
        {
            ProgressStatusText = $"⚠️ {error}";
            _dataContext.TryShowToast("視覺索引作業訊息", error, NotificationType.Error, 5);
        });
    }

    private void OnHostRunningChanged(bool isRunning)
    {
        _ = _runOnUiAsync(() => IsIndexing = isRunning);
    }

    public void DisposeSearchEngine()
    {
        _searchGate.Wait();
        try
        {
            _searchEngine?.Dispose();
            _searchEngine = null;
        }
        finally
        {
            _searchGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hostService.ProgressReceived -= OnHostProgress;
        _hostService.Completed -= OnHostCompleted;
        _hostService.ErrorReceived -= OnHostError;
        _hostService.RunningStateChanged -= OnHostRunningChanged;
        DisposeSearchEngine();
        ClearHitCards();
        _rawStyleHits.Clear();
        ClearStyleCards();
        QueryPreviewBitmap?.Dispose();
        QueryPreviewBitmap = null;
        _searchGate.Dispose();
    }
}
