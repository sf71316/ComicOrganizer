using System.Collections.ObjectModel;
using Avalonia.Controls.Notifications;
using Avalonia.Media.Imaging;
using ComicOrganizer.App.Core;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.VisualSearch;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SkiaSharp;

namespace ComicOrganizer.Avalonia.ViewModels;

public sealed partial class QuickSearchResultItemVm : ObservableObject
{
    private readonly Action<QuickSearchResultItemVm> _onOpenReader;
    private readonly Action<QuickSearchResultItemVm> _onOpenAuthorGallery;
    private readonly Action<QuickSearchResultItemVm> _onRevealLocation;

    public QuickSearchResultItemVm(
        string path,
        string title,
        string authorName,
        string formatLabel,
        int? pageCount,
        string? coverThumbKey,
        IReadOnlyList<string> displayTags,
        string? similarityBadge,
        string? matchKindText,
        int? hitPageZeroBased,
        (float X, float Y, float W, float H)? highlightBox,
        Action<QuickSearchResultItemVm> onOpenReader,
        Action<QuickSearchResultItemVm> onOpenAuthorGallery,
        Action<QuickSearchResultItemVm> onRevealLocation)
    {
        Path = path;
        Title = title;
        AuthorName = authorName;
        FormatLabel = formatLabel;
        PageCount = pageCount;
        CoverThumbKey = coverThumbKey;
        DisplayTags = displayTags;
        SimilarityBadge = similarityBadge ?? string.Empty;
        MatchKindText = matchKindText ?? string.Empty;
        HitPageZeroBased = hitPageZeroBased;
        HighlightBox = highlightBox;
        _onOpenReader = onOpenReader;
        _onOpenAuthorGallery = onOpenAuthorGallery;
        _onRevealLocation = onRevealLocation;
    }

    public string Path { get; }
    public string Title { get; }
    public string AuthorName { get; }
    public bool HasAuthor => !string.IsNullOrWhiteSpace(AuthorName);
    public string FormatLabel { get; }
    public int? PageCount { get; }
    public string? CoverThumbKey { get; }
    public IReadOnlyList<string> DisplayTags { get; }
    public string SimilarityBadge { get; }
    public bool HasSimilarityBadge => !string.IsNullOrWhiteSpace(SimilarityBadge);
    public string MatchKindText { get; }
    public bool HasMatchKind => !string.IsNullOrWhiteSpace(MatchKindText);
    public int? HitPageZeroBased { get; }
    public (float X, float Y, float W, float H)? HighlightBox { get; }

    public string SpecsText
    {
        get
        {
            var parts = new List<string>();
            if (HasAuthor)
            {
                parts.Add($"👤 {AuthorName}");
            }
            if (!string.IsNullOrWhiteSpace(FormatLabel))
            {
                parts.Add(FormatLabel);
            }
            if (PageCount is > 0)
            {
                parts.Add($"{PageCount} 頁");
            }
            return string.Join(" · ", parts);
        }
    }

    public string TagsSummary => DisplayTags.Count == 0
        ? string.Empty
        : string.Join(" ", DisplayTags.Take(4).Select(t => $"#{t}"));

    public bool HasTagsSummary => !string.IsNullOrWhiteSpace(TagsSummary);

    [ObservableProperty]
    private Bitmap? _coverBitmap;

    [RelayCommand]
    private void OpenInReader() => _onOpenReader(this);

    [RelayCommand]
    private void OpenAuthorInGallery() => _onOpenAuthorGallery(this);

    [RelayCommand]
    private void RevealInExplorer() => _onRevealLocation(this);
}

/// <summary>
/// 系統匣常駐快速搜尋 ViewModel：
/// - 支援 180ms 防抖文字／DSL 即時檢索。
/// - 支援剪貼簿貼圖、拖放與選檔的圖搜漫聯合反查（分鏡 + 整頁 + 畫風），閒置 60 秒或隱藏視窗後自動釋放顯存維持 0 VRAM。
/// - 支援列表／縮圖雙檢視切換，單擊以內建閱讀器開啟，並提供導向主程式作者畫廊與開啟檔案位置。
/// </summary>
public sealed partial class QuickSearchViewModel : ViewModelBase, IDisposable
{
    private readonly AppDataContext _dataContext;
    private readonly SkiaCoverService _coverService;
    private readonly QuickSearchService _textSearchService;
    private readonly IReaderWindowLauncher _readerLauncher;
    private readonly IExternalLauncher _externalLauncher;
    private readonly Func<Action, Task> _runOnUiAsync;
    private readonly SemaphoreSlim _visualSearchGate = new(1, 1);

    private VisualSearchEngine? _visualEngine;
    private CancellationTokenSource? _textSearchCts;
    private CancellationTokenSource? _coverLoadCts;
    private CancellationTokenSource? _vramIdleReleaseCts;
    private int _searchVersion;
    private bool _disposed;

    internal TimeSpan TextSearchDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(180);
    internal Task ActiveSearchTask { get; private set; } = Task.CompletedTask;

    public QuickSearchViewModel(
        AppDataContext dataContext,
        SkiaCoverService coverService,
        IReaderWindowLauncher? readerLauncher = null,
        IExternalLauncher? externalLauncher = null,
        Func<Action, Task>? runOnUiAsync = null)
    {
        _dataContext = dataContext ?? throw new ArgumentNullException(nameof(dataContext));
        _coverService = coverService ?? throw new ArgumentNullException(nameof(coverService));
        _textSearchService = new QuickSearchService(_dataContext.MetaStore, _dataContext.Preferences.Language);
        _readerLauncher = readerLauncher ?? new AvaloniaReaderWindowLauncher(_dataContext);
        _externalLauncher = externalLauncher ?? new SystemExternalLauncher();
        _runOnUiAsync = runOnUiAsync ?? ExploreCardVmBase.DefaultRunOnUiAsync;
    }

    public ObservableCollection<QuickSearchResultItemVm> Results { get; } = new();

    public event Action? RequestHideWindow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueryText))]
    private string _queryText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView))]
    private bool _isGridView;

    [ObservableProperty]
    private bool _isImageSearchMode;

    [ObservableProperty]
    private Bitmap? _queryImagePreview;

    [ObservableProperty]
    private string _queryImageSourceLabel = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _resultCountText = "輸入關鍵字或貼上圖片開始搜尋";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _vramStatusText = "GPU 待機：0 VRAM";

    public bool IsListView => !IsGridView;
    public bool HasQueryText => !string.IsNullOrWhiteSpace(QueryText);
    public bool HasResults => Results.Count > 0;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    partial void OnQueryTextChanged(string value)
    {
        if (_disposed)
        {
            return;
        }

        if (IsImageSearchMode && !string.IsNullOrWhiteSpace(value))
        {
            ClearImageSearchStateOnly();
        }

        ScheduleTextSearch(useDebounce: true);
    }

    partial void OnStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatusMessage));
    }

    public void RefreshOnWindowShown()
    {
        if (_disposed)
        {
            return;
        }

        _textSearchService.InvalidateCache();
        if (!IsImageSearchMode)
        {
            ScheduleTextSearch(useDebounce: false);
        }
    }

    public void NotifyWindowHidden()
    {
        CancelCoverLoading();
        ReleaseVisualEngineImmediately();
    }

    [RelayCommand]
    private void SwitchToListView() => IsGridView = false;

    [RelayCommand]
    private void SwitchToGridView() => IsGridView = true;

    [RelayCommand]
    private void ClearQueryText()
    {
        QueryText = string.Empty;
        StatusMessage = string.Empty;
        if (!IsImageSearchMode)
        {
            ScheduleTextSearch(useDebounce: false);
        }
    }

    [RelayCommand]
    private void ExitImageSearchMode()
    {
        ClearImageSearchStateOnly();
        ReleaseVisualEngineImmediately();
        ScheduleTextSearch(useDebounce: false);
    }

    [RelayCommand]
    private void HideWindow()
    {
        RequestHideWindow?.Invoke();
    }

    private void ClearImageSearchStateOnly()
    {
        IsImageSearchMode = false;
        QueryImageSourceLabel = string.Empty;
        var oldPreview = QueryImagePreview;
        QueryImagePreview = null;
        oldPreview?.Dispose();
    }

    private void ScheduleTextSearch(bool useDebounce)
    {
        _textSearchCts?.Cancel();
        _textSearchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _textSearchCts = cts;
        int version = Interlocked.Increment(ref _searchVersion);
        string querySnapshot = QueryText ?? string.Empty;
        TimeSpan delay = useDebounce ? TextSearchDebounceDelay : TimeSpan.Zero;

        ActiveSearchTask = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                }

                cts.Token.ThrowIfCancellationRequested();
                var hits = _textSearchService.Search(querySnapshot, maxResults: 50, cts.Token);
                cts.Token.ThrowIfCancellationRequested();

                var items = hits.Select(h => new QuickSearchResultItemVm(
                    path: h.Path,
                    title: h.Title,
                    authorName: h.AuthorName,
                    formatLabel: h.FormatLabel,
                    pageCount: h.PageCount,
                    coverThumbKey: h.CoverThumbKey,
                    displayTags: h.DisplayTags,
                    similarityBadge: null,
                    matchKindText: null,
                    hitPageZeroBased: null,
                    highlightBox: null,
                    onOpenReader: OpenResultInReader,
                    onOpenAuthorGallery: OpenResultAuthorInGallery,
                    onRevealLocation: RevealResultInExplorer)).ToList();

                await _runOnUiAsync(() =>
                {
                    if (_disposed || cts.IsCancellationRequested || version != Volatile.Read(ref _searchVersion))
                    {
                        return;
                    }

                    ApplyResultItemsOnUi(
                        items,
                        string.IsNullOrWhiteSpace(querySnapshot)
                            ? $"最近閱讀／入庫作品（顯示 {items.Count} 筆）"
                            : $"找到 {items.Count} 筆相符作品");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await _runOnUiAsync(() =>
                {
                    if (!_disposed && version == Volatile.Read(ref _searchVersion))
                    {
                        StatusMessage = $"搜尋發生錯誤：{ex.Message}";
                    }
                }).ConfigureAwait(false);
            }
        }, cts.Token);
    }

    public async Task SearchFromImageBytesAsync(byte[] encodedBytes, string sourceLabel)
    {
        if (_disposed || encodedBytes == null || encodedBytes.Length == 0)
        {
            return;
        }

        _textSearchCts?.Cancel();
        int version = Interlocked.Increment(ref _searchVersion);

        SKBitmap? decoded = null;
        try
        {
            decoded = SKBitmap.Decode(encodedBytes);
        }
        catch
        {
            decoded = null;
        }

        if (decoded == null)
        {
            await _runOnUiAsync(() => StatusMessage = "無法解析貼上或選取的圖片內容。").ConfigureAwait(false);
            return;
        }

        using var skBitmap = decoded;
        Bitmap? previewBmp = null;
        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            previewBmp = new Bitmap(ms);
        }
        catch
        {
        }

        await _runOnUiAsync(() =>
        {
            IsImageSearchMode = true;
            QueryImageSourceLabel = sourceLabel;
            var old = QueryImagePreview;
            QueryImagePreview = previewBmp;
            old?.Dispose();
            IsSearching = true;
            StatusMessage = "正在進行圖搜漫比對（CPU + MMap）…";
            VramStatusText = "圖搜漫查詢中…";
        }).ConfigureAwait(false);

        var paths = new VisualSearchPaths(_dataContext.DataDirectory);
        if (!paths.AreModelsReady() || !File.Exists(paths.DatabasePath))
        {
            await _runOnUiAsync(() =>
            {
                IsSearching = false;
                StatusMessage = "尚未建置圖搜漫模型或索引，請先於主程式「圖搜漫」與「系統設定」完成模型下載與建庫。";
                VramStatusText = "GPU 待機：0 VRAM";
            }).ConfigureAwait(false);
            return;
        }

        await _visualSearchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var copy = skBitmap.Copy();
            bool includeStyle = paths.IsStyleModelReady() && paths.HasAnyStyleShard();
            bool enableMultiCrop = _dataContext.Config.VisualSearchEnableMultiCropRerank;

            var report = await Task.Run(() =>
            {
                _visualEngine ??= new VisualSearchEngine(paths);
                return _visualEngine.SearchUnified(
                    copy,
                    panelTopK: 15,
                    styleTopK: 30,
                    trimBorders: true,
                    enableMultiCropRerank: enableMultiCrop,
                    includeStyleSearch: includeStyle);
            }).ConfigureAwait(false);

            if (_disposed || version != Volatile.Read(ref _searchVersion))
            {
                return;
            }

            var items = BuildVisualResultItems(report);
            string countSummary = report.StyleSearchExecuted
                ? $"圖片反查命中 {items.Count} 筆（含畫風比對 · {report.TotalMs:F0} ms）"
                : $"圖片反查命中 {items.Count} 筆（{report.TotalMs:F0} ms）";

            await _runOnUiAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _searchVersion))
                {
                    return;
                }

                IsSearching = false;
                StatusMessage = string.Empty;
                VramStatusText = "圖搜漫就緒 · 隱藏或閒置 60s 自動釋放";
                ApplyResultItemsOnUi(items, countSummary);
            }).ConfigureAwait(false);

            ScheduleVisualEngineIdleRelease();
        }
        catch (Exception ex)
        {
            await _runOnUiAsync(() =>
            {
                IsSearching = false;
                StatusMessage = $"圖片反查失敗：{ex.Message}";
                VramStatusText = "GPU 待機：0 VRAM";
            }).ConfigureAwait(false);
        }
        finally
        {
            _visualSearchGate.Release();
        }
    }

    private List<QuickSearchResultItemVm> BuildVisualResultItems(VisualUnifiedSearchReport report)
    {
        var items = new List<QuickSearchResultItemVm>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in report.PanelReport.Hits)
        {
            string path = hit.Meta.MangaPath;
            if (!seenPaths.Add(path))
            {
                continue;
            }

            var detail = TryGetWorkDetail(path);
            string title = !string.IsNullOrWhiteSpace(detail?.Title) ? detail!.Title! : hit.Meta.MangaTitle;
            string author = !string.IsNullOrWhiteSpace(detail?.AuthorMainName)
                ? detail!.AuthorMainName!
                : (FilenameMetadataParser.ParseWorkName(Path.GetFileName(path)).AuthorMainName ?? string.Empty);
            string ext = Path.GetExtension(path);
            string fmt = string.IsNullOrWhiteSpace(ext) ? "資料夾" : ext.TrimStart('.').ToUpperInvariant();

            string simText = $"{hit.Similarity * 100f:F1}%";
            string kind = hit.Meta.IsFullPage
                ? $"整頁命中 · 第 {hit.Meta.PageNo + 1} 頁"
                : $"分鏡命中 · 第 {hit.Meta.PageNo + 1} 頁";
            (float X, float Y, float W, float H)? box = !hit.Meta.IsFullPage && hit.Meta.W > 0 && hit.Meta.H > 0
                ? (hit.Meta.X, hit.Meta.Y, hit.Meta.W, hit.Meta.H)
                : null;

            items.Add(new QuickSearchResultItemVm(
                path: path,
                title: title,
                authorName: author,
                formatLabel: fmt,
                pageCount: detail?.PageCount,
                coverThumbKey: TryGetCoverThumbKey(path),
                displayTags: detail?.Tags.Select(t => t.Name).Take(4).ToList() ?? [],
                similarityBadge: simText,
                matchKindText: kind,
                hitPageZeroBased: hit.Meta.PageNo,
                highlightBox: box,
                onOpenReader: OpenResultInReader,
                onOpenAuthorGallery: OpenResultAuthorInGallery,
                onRevealLocation: RevealResultInExplorer));
        }

        foreach (var styleHit in report.StyleHits)
        {
            string path = styleHit.Meta.MangaPath;
            if (!seenPaths.Add(path))
            {
                continue;
            }

            var detail = TryGetWorkDetail(path);
            string title = !string.IsNullOrWhiteSpace(detail?.Title) ? detail!.Title! : styleHit.Meta.MangaTitle;
            string author = !string.IsNullOrWhiteSpace(detail?.AuthorMainName)
                ? detail!.AuthorMainName!
                : (FilenameMetadataParser.ParseWorkName(Path.GetFileName(path)).AuthorMainName ?? string.Empty);
            string ext = Path.GetExtension(path);
            string fmt = string.IsNullOrWhiteSpace(ext) ? "資料夾" : ext.TrimStart('.').ToUpperInvariant();

            items.Add(new QuickSearchResultItemVm(
                path: path,
                title: title,
                authorName: author,
                formatLabel: fmt,
                pageCount: detail?.PageCount,
                coverThumbKey: TryGetCoverThumbKey(path),
                displayTags: detail?.Tags.Select(t => t.Name).Take(4).ToList() ?? [],
                similarityBadge: $"{styleHit.Similarity * 100f:F1}%",
                matchKindText: "畫風相似 (Kaloscope)",
                hitPageZeroBased: null,
                highlightBox: null,
                onOpenReader: OpenResultInReader,
                onOpenAuthorGallery: OpenResultAuthorInGallery,
                onRevealLocation: RevealResultInExplorer));

            if (items.Count >= 40)
            {
                break;
            }
        }

        return items;
    }

    private WorkDetail? TryGetWorkDetail(string path)
    {
        try
        {
            return _dataContext.MetaStore.GetWorkDetail(path);
        }
        catch
        {
            return null;
        }
    }

    private string? TryGetCoverThumbKey(string path)
    {
        try
        {
            return _dataContext.MetaStore.Get(path)?.CoverThumbKey;
        }
        catch
        {
            return null;
        }
    }

    private void ApplyResultItemsOnUi(List<QuickSearchResultItemVm> items, string countText)
    {
        CancelCoverLoading();
        Results.Clear();
        foreach (var item in items)
        {
            Results.Add(item);
        }

        ResultCountText = countText;
        OnPropertyChanged(nameof(HasResults));

        var coverCts = new CancellationTokenSource();
        _coverLoadCts = coverCts;
        _ = LoadCoversAsync(items, coverCts.Token);
    }

    private async Task LoadCoversAsync(List<QuickSearchResultItemVm> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested || _disposed)
            {
                return;
            }

            try
            {
                var bmp = await _coverService.LoadOrExtractCoverAsync(
                    item.Path,
                    item.CoverThumbKey,
                    ct: ct,
                    decodeSize: _coverService.ToDecodeSize(140, 196)).ConfigureAwait(false);
                if (bmp != null && !ct.IsCancellationRequested && !_disposed)
                {
                    await _runOnUiAsync(() => item.CoverBitmap = bmp).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
        }
    }

    private void OpenResultInReader(QuickSearchResultItemVm item)
    {
        bool ok;
        string? err;
        if (item.HitPageZeroBased.HasValue)
        {
            ok = _readerLauncher.OpenInReaderAtPage(
                item.Path,
                item.HitPageZeroBased.Value,
                item.HighlightBox,
                item.Title,
                item.AuthorName,
                onReaderClosed: null,
                out err);
        }
        else
        {
            ok = _readerLauncher.OpenInReader(
                item.Path,
                item.Title,
                item.AuthorName,
                onReaderClosed: null,
                out err);
        }

        if (!ok && !string.IsNullOrWhiteSpace(err))
        {
            StatusMessage = err;
        }
    }

    private void OpenResultAuthorInGallery(QuickSearchResultItemVm item)
    {
        if (!item.HasAuthor)
        {
            StatusMessage = "此作品尚未標記作者名稱。";
            return;
        }

        string dsl = SearchQueryParser.BuildFieldToken("artist", item.AuthorName);
        if (!string.IsNullOrWhiteSpace(dsl))
        {
            _dataContext.RequestOpenGalleryDsl(dsl);
            StatusMessage = $"🖼 已喚醒主程式並導向作者：《{item.AuthorName}》";
        }
    }

    private void RevealResultInExplorer(QuickSearchResultItemVm item)
    {
        if (!_externalLauncher.RevealInFileExplorer(item.Path, out var err) && !string.IsNullOrWhiteSpace(err))
        {
            StatusMessage = err;
        }
    }

    private void ScheduleVisualEngineIdleRelease()
    {
        _vramIdleReleaseCts?.Cancel();
        _vramIdleReleaseCts?.Dispose();
        var cts = new CancellationTokenSource();
        _vramIdleReleaseCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested && !_disposed)
                {
                    ReleaseVisualEngineImmediately();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cts.Token);
    }

    public void ReleaseVisualEngineImmediately()
    {
        _vramIdleReleaseCts?.Cancel();
        _vramIdleReleaseCts?.Dispose();
        _vramIdleReleaseCts = null;

        if (_visualEngine == null)
        {
            return;
        }

        _visualSearchGate.Wait();
        try
        {
            _visualEngine?.Dispose();
            _visualEngine = null;
        }
        finally
        {
            _visualSearchGate.Release();
        }

        if (!_disposed)
        {
            _ = _runOnUiAsync(() => VramStatusText = "GPU 待機：0 VRAM");
        }
    }

    private void CancelCoverLoading()
    {
        _coverLoadCts?.Cancel();
        _coverLoadCts?.Dispose();
        _coverLoadCts = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _textSearchCts?.Cancel();
        _textSearchCts?.Dispose();
        _textSearchCts = null;
        CancelCoverLoading();
        ReleaseVisualEngineImmediately();
        QueryImagePreview?.Dispose();
        QueryImagePreview = null;
        _visualSearchGate.Dispose();
    }
}
