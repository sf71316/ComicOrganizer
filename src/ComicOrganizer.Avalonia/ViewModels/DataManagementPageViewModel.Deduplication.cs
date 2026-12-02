using System.Collections.ObjectModel;
using Avalonia.Controls.Notifications;
using Avalonia.Media.Imaging;
using ComicOrganizer.App.Core;
using ComicOrganizer.App.Models;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.VisualSearch;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SukiUI.Toasts;

namespace ComicOrganizer.Avalonia.ViewModels;

public sealed partial class DuplicateCandidateItemVm : ObservableObject
{
    private readonly Action<DuplicateCandidateItemVm> _onSelectionChanged;
    private readonly Action<DuplicateCandidateItemVm> _onPreview;
    private readonly Action<DuplicateCandidateItemVm> _onOpenReader;
    private readonly Action<DuplicateCandidateItemVm> _onReveal;

    public DuplicateCandidateItemVm(
        DuplicateWorkCandidate model,
        Action<DuplicateCandidateItemVm> onSelectionChanged,
        Action<DuplicateCandidateItemVm> onPreview,
        Action<DuplicateCandidateItemVm> onOpenReader,
        Action<DuplicateCandidateItemVm> onReveal)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _onPreview = onPreview;
        _onOpenReader = onOpenReader;
        _onReveal = onReveal;
    }

    public DuplicateWorkCandidate Model { get; }

    public long AssetId => Model.AssetId;
    public string Path => Model.Path;
    public string Name => Model.Name;
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Model.Title) ? Model.Title! : Model.Name;
    public bool IsFolder => Model.IsFolder;
    public string FormatLabel => Model.FormatLabel;
    public long FileSizeBytes => Model.FileSizeBytes;
    public bool IsRecommendedKeep => Model.IsRecommendedKeep;
    public string RecommendReason => Model.RecommendReason;
    public string? CoverThumbKey => Model.CoverThumbKey;

    public string SizeText => FormatBytes(Model.FileSizeBytes);
    public string ResolutionText => Model.CoverWidth is > 0 && Model.CoverHeight is > 0
        ? $"{Model.CoverWidth}×{Model.CoverHeight}"
        : "解析度未知";
    public string PageCountText => Model.PageCount is > 0 ? $"{Model.PageCount} 頁" : "頁數未知";
    public string LanguageText => string.IsNullOrWhiteSpace(Model.Language) ? "語系未標" : Model.Language!;
    public string SpecsLine => $"{FormatLabel} · {SizeText} · {PageCountText} · {ResolutionText}";

    public string MetaBadgesText
    {
        get
        {
            var parts = new List<string> { LanguageText };
            if (Model.TagCount > 0)
            {
                parts.Add($"🏷️ {Model.TagCount}");
            }
            if (Model.BookmarkCount > 0)
            {
                parts.Add($"🔖 {Model.BookmarkCount}");
            }
            if (Model.ReadCount > 0)
            {
                parts.Add($"📖 讀過 {Model.ReadCount} 次");
            }
            if (Model.ManuallyEdited)
            {
                parts.Add("✏️ 手動保護");
            }
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    private bool _isMarkedForRemoval;

    [ObservableProperty]
    private Bitmap? _coverBitmap;

    partial void OnIsMarkedForRemovalChanged(bool value)
    {
        _onSelectionChanged(this);
    }

    [RelayCommand]
    private void Preview() => _onPreview(this);

    [RelayCommand]
    private void OpenInReader() => _onOpenReader(this);

    [RelayCommand]
    private void RevealInExplorer() => _onReveal(this);

    internal static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }

        return idx == 0 ? $"{val:F0} {units[idx]}" : $"{val:F1} {units[idx]}";
    }
}

public sealed partial class DuplicateGroupItemVm : ObservableObject
{
    public DuplicateGroupItemVm(
        DuplicateGroup model,
        Action<DuplicateCandidateItemVm> onCandidateSelectionChanged,
        Action<DuplicateCandidateItemVm> onPreview,
        Action<DuplicateCandidateItemVm> onOpenReader,
        Action<DuplicateCandidateItemVm> onReveal)
    {
        Model = model;
        Works = new ObservableCollection<DuplicateCandidateItemVm>(
            model.Works.Select(w => new DuplicateCandidateItemVm(
                w,
                onCandidateSelectionChanged,
                onPreview,
                onOpenReader,
                onReveal)));
    }

    public DuplicateGroup Model { get; }
    public string GroupId => Model.GroupId;
    public DuplicateMatchTier Tier => Model.Tier;
    public string MatchSummary => Model.MatchSummary;
    public ObservableCollection<DuplicateCandidateItemVm> Works { get; }

    public string TierBadgeText => Tier switch
    {
        DuplicateMatchTier.ExactHash => "💯 完全相同",
        DuplicateMatchTier.VisualSimilar => "🖼️ 視覺相似",
        _ => "📝 標題相似",
    };

    public string TierBadgeBackground => Tier switch
    {
        DuplicateMatchTier.ExactHash => "#33EF4444",
        DuplicateMatchTier.VisualSimilar => "#33F59E0B",
        _ => "#333B82F6",
    };

    public string PotentialReclaimText
        => $"預估可釋放 {DuplicateCandidateItemVm.FormatBytes(Works.Where(w => !w.IsRecommendedKeep).Sum(w => Math.Max(0L, w.FileSizeBytes)))}";

    [RelayCommand]
    private void MarkNonRecommended()
    {
        foreach (var work in Works)
        {
            work.IsMarkedForRemoval = !work.IsRecommendedKeep;
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var work in Works)
        {
            work.IsMarkedForRemoval = false;
        }
    }
}

public sealed partial class DataManagementPageViewModel
{
    private readonly List<DuplicateGroupItemVm> _allDuplicateGroups = [];
    private CancellationTokenSource? _dedupCts;
    private CancellationTokenSource? _dedupCoverCts;
    private Task _dedupCoverLoadTask = Task.CompletedTask;
    private IReaderWindowLauncher? _dedupReaderLauncher;
    private IWorkPreviewLauncher? _dedupPreviewLauncher;
    private IExternalLauncher? _dedupExternalLauncher;

    public ObservableCollection<DuplicateGroupItemVm> VisibleDuplicateGroups { get; } = new();

    [ObservableProperty]
    private bool _dedupEnableExactHash = true;

    [ObservableProperty]
    private bool _dedupEnableVisualSimilar = true;

    [ObservableProperty]
    private bool _dedupEnableTitleSimilar = true;

    [ObservableProperty]
    private bool _dedupMergeMetadataToKeep = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDedupFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsDedupFilterExact))]
    [NotifyPropertyChangedFor(nameof(IsDedupFilterVisual))]
    [NotifyPropertyChangedFor(nameof(IsDedupFilterTitle))]
    private int _dedupTierFilterIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartDedupScan))]
    [NotifyPropertyChangedFor(nameof(CanRunDedupRemoval))]
    private bool _isDedupScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartDedupScan))]
    [NotifyPropertyChangedFor(nameof(CanRunDedupRemoval))]
    private bool _isDedupCleaning;

    [ObservableProperty]
    private string _dedupPhaseText = "選擇偵測層級後點擊「開始掃描重複作品」";

    [ObservableProperty]
    private double _dedupProgressPercent;

    [ObservableProperty]
    private string _dedupSummaryText = "尚未執行重複作品掃描";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDedupRemovals))]
    [NotifyPropertyChangedFor(nameof(CanRunDedupRemoval))]
    private int _selectedDedupRemovalCount;

    [ObservableProperty]
    private long _selectedDedupReclaimBytes;

    [ObservableProperty]
    private string _selectedDedupSummaryText = "尚未勾選待移除作品";

    [ObservableProperty]
    private bool _hasAllRemovedGroupWarning;

    [ObservableProperty]
    private bool _isDedupConfirmPending;

    [ObservableProperty]
    private string _dedupConfirmPromptText = string.Empty;

    public bool IsDedupFilterAll => DedupTierFilterIndex == 0;
    public bool IsDedupFilterExact => DedupTierFilterIndex == 1;
    public bool IsDedupFilterVisual => DedupTierFilterIndex == 2;
    public bool IsDedupFilterTitle => DedupTierFilterIndex == 3;
    public bool HasDuplicateGroups => VisibleDuplicateGroups.Count > 0;
    public bool HasSelectedDedupRemovals => SelectedDedupRemovalCount > 0;
    public bool CanStartDedupScan => !IsDedupScanning && !IsDedupCleaning;
    public bool CanRunDedupRemoval => IsWritable && HasSelectedDedupRemovals && !IsDedupScanning && !IsDedupCleaning;

    partial void OnDedupTierFilterIndexChanged(int value)
    {
        ApplyDuplicateGroupFilterOnUi();
    }

    [RelayCommand]
    private void SetDedupTierFilter(string filterIndexText)
    {
        if (int.TryParse(filterIndexText, out int idx))
        {
            DedupTierFilterIndex = Math.Clamp(idx, 0, 3);
        }
    }

    [RelayCommand]
    public async Task ScanDuplicatesAsync()
    {
        if (IsDedupScanning || IsDedupCleaning)
        {
            return;
        }

        if (!DedupEnableExactHash && !DedupEnableVisualSimilar && !DedupEnableTitleSimilar)
        {
            ShowToast("請至少勾選一層偵測", "請勾選完全相同、視覺相似或標題相似其中至少一項。", NotificationType.Warning);
            return;
        }

        _dedupCts?.Cancel();
        _dedupCts?.Dispose();
        var cts = new CancellationTokenSource();
        _dedupCts = cts;

        var options = new DuplicateDetectionOptions(
            EnableExactHash: DedupEnableExactHash,
            EnableVisualSimilar: DedupEnableVisualSimilar,
            EnableTitleSimilar: DedupEnableTitleSimilar);

        await _runOnUiAsync(() =>
        {
            IsDedupScanning = true;
            IsDedupConfirmPending = false;
            DedupProgressPercent = 0;
            DedupPhaseText = "正在掃描全庫作品…";
        }).ConfigureAwait(false);

        try
        {
            var bridge = new VisualDuplicateIndexBridge(_dataContext.DataDirectory);
            var service = new DuplicateDetectionService(_store, _thumbStore, bridge);
            var progress = new Progress<DuplicateScanProgress>(p =>
            {
                _ = _runOnUiAsync(() =>
                {
                    if (_disposed || cts.IsCancellationRequested)
                    {
                        return;
                    }

                    DedupPhaseText = p.Total > 0
                        ? $"{p.Phase} ({p.Processed:N0}/{p.Total:N0})"
                        : p.Phase;
                    DedupProgressPercent = p.Total > 0
                        ? Math.Clamp(100.0 * p.Processed / p.Total, 0, 100)
                        : 0;
                });
            });

            var report = await Task.Run(() => service.Scan(options, progress, cts.Token), cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            await _runOnUiAsync(() =>
            {
                _allDuplicateGroups.Clear();
                foreach (var grp in report.Groups)
                {
                    _allDuplicateGroups.Add(new DuplicateGroupItemVm(
                        grp,
                        OnDuplicateCandidateSelectionChanged,
                        PreviewDuplicateCandidate,
                        OpenDuplicateCandidateInReader,
                        RevealDuplicateCandidateInExplorer));
                }

                ApplyDuplicateGroupFilterOnUi();
                UpdateSelectedDuplicateStatsOnUi();
                DedupProgressPercent = 100;
                DedupPhaseText = $"掃描完成（耗時 {report.Elapsed.TotalSeconds:F1} 秒）";
                DedupSummaryText = report.Groups.Count == 0
                    ? $"已掃描 {report.ScannedWorkCount:N0} 本作品，未發現重複項目。"
                    : $"掃描 {report.ScannedWorkCount:N0} 本 · 共 {report.Groups.Count:N0} 組重複（完全相同 {report.ExactGroupCount} · 視覺相似 {report.VisualGroupCount} · 標題相似 {report.TitleGroupCount}）｜ 預估可釋放 {DuplicateCandidateItemVm.FormatBytes(report.TotalPotentialReclaimBytes)}";
                AddMaintenanceLog($"重複作品掃描：{DedupSummaryText}");
                StartDuplicateCoverLoading();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _runOnUiAsync(() =>
            {
                DedupPhaseText = "重複掃描已取消";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _runOnUiAsync(() =>
            {
                DedupPhaseText = $"掃描失敗：{ex.Message}";
                ShowToast("重複掃描失敗", ex.Message, NotificationType.Error);
            }).ConfigureAwait(false);
        }
        finally
        {
            await _runOnUiAsync(() => IsDedupScanning = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CancelDedupScan()
    {
        _dedupCts?.Cancel();
    }

    [RelayCommand]
    private void MarkAllNonRecommendedDuplicates()
    {
        foreach (var group in VisibleDuplicateGroups)
        {
            foreach (var work in group.Works)
            {
                work.IsMarkedForRemoval = !work.IsRecommendedKeep;
            }
        }

        UpdateSelectedDuplicateStatsOnUi();
    }

    [RelayCommand]
    private void ClearAllDuplicateSelections()
    {
        foreach (var group in _allDuplicateGroups)
        {
            foreach (var work in group.Works)
            {
                work.IsMarkedForRemoval = false;
            }
        }

        IsDedupConfirmPending = false;
        UpdateSelectedDuplicateStatsOnUi();
    }

    [RelayCommand]
    private void RequestRemoveSelectedDuplicates()
    {
        if (!EnsureWritable("移除重複作品"))
        {
            return;
        }

        UpdateSelectedDuplicateStatsOnUi();
        if (SelectedDedupRemovalCount <= 0)
        {
            ShowToast("尚未勾選項目", "請先勾選至少一本待移至資源回收筒的重複作品。", NotificationType.Information);
            return;
        }

        string mergeHint = DedupMergeMetadataToKeep
            ? "並會先將標籤、書籤與閱讀紀錄合併至該組保留版本"
            : "（未勾選合併 Metadata）";
        string warn = HasAllRemovedGroupWarning
            ? " ⚠️ 注意：有群組全部版本皆被勾選移除！"
            : string.Empty;
        DedupConfirmPromptText =
            $"即將把 {SelectedDedupRemovalCount} 本作品（約 {DuplicateCandidateItemVm.FormatBytes(SelectedDedupReclaimBytes)}）移至 Windows 資源回收筒，{mergeHint}。{warn}";
        IsDedupConfirmPending = true;
    }

    [RelayCommand]
    private void CancelRemoveSelectedDuplicates()
    {
        IsDedupConfirmPending = false;
    }

    [RelayCommand]
    public Task ConfirmRemoveSelectedDuplicatesAsync()
        => ExecuteSelectedDuplicateRemovalsAsync(recycleBinOverride: null);

    internal async Task<DuplicateCleanupResult?> ExecuteSelectedDuplicateRemovalsAsync(IFileRecycleBinService? recycleBinOverride)
    {
        if (IsDedupScanning || IsDedupCleaning || !EnsureWritable("移除重複作品"))
        {
            return null;
        }

        var removalRequests = new List<DuplicateRemovalItem>();
        foreach (var group in _allDuplicateGroups)
        {
            var keepCandidate = group.Works.FirstOrDefault(w => !w.IsMarkedForRemoval && w.IsRecommendedKeep)
                                ?? group.Works.FirstOrDefault(w => !w.IsMarkedForRemoval);
            foreach (var work in group.Works.Where(w => w.IsMarkedForRemoval))
            {
                removalRequests.Add(new DuplicateRemovalItem(
                    RemovePath: work.Path,
                    KeepPath: keepCandidate?.Path,
                    IsFolder: work.IsFolder,
                    EstimatedBytes: work.FileSizeBytes));
            }
        }

        if (removalRequests.Count == 0)
        {
            IsDedupConfirmPending = false;
            return null;
        }

        bool mergeMeta = DedupMergeMetadataToKeep;
        await StopDuplicateCoverLoadingAsync().ConfigureAwait(false);

        await _runOnUiAsync(() =>
        {
            IsDedupConfirmPending = false;
            IsDedupCleaning = true;
            DedupProgressPercent = 0;
            DedupPhaseText = $"正在安全移至資源回收筒（0/{removalRequests.Count}）…";
        }).ConfigureAwait(false);

        try
        {
            _dataContext.TryCreateSafetyBackup("dedup_remove");
            var bridge = new VisualDuplicateIndexBridge(_dataContext.DataDirectory);
            var cleanup = new DuplicateCleanupService(
                _store,
                _thumbStore,
                bridge,
                recycleBinOverride,
                isReadOnlyDatabase: IsReadOnlyDatabase);

            var progress = new Progress<(int Done, int Total, string CurrentName)>(p =>
            {
                _ = _runOnUiAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    DedupPhaseText = $"正在安全移除：{p.CurrentName} ({p.Done}/{p.Total})";
                    DedupProgressPercent = p.Total > 0 ? Math.Clamp(100.0 * p.Done / p.Total, 0, 100) : 0;
                });
            });

            var result = await Task.Run(() => cleanup.RemoveDuplicates(removalRequests, mergeMeta, progress)).ConfigureAwait(false);

            var removedPathSet = removalRequests
                .Where(req => !result.Errors.Any(e => e.StartsWith(Path.GetFileName(req.RemovePath) + "：", StringComparison.OrdinalIgnoreCase)))
                .Select(req => req.RemovePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            await _runOnUiAsync(() =>
            {
                for (int g = _allDuplicateGroups.Count - 1; g >= 0; g--)
                {
                    var group = _allDuplicateGroups[g];
                    for (int w = group.Works.Count - 1; w >= 0; w--)
                    {
                        if (removedPathSet.Contains(group.Works[w].Path))
                        {
                            group.Works.RemoveAt(w);
                        }
                    }

                    if (group.Works.Count < 2)
                    {
                        _allDuplicateGroups.RemoveAt(g);
                    }
                }

                ApplyDuplicateGroupFilterOnUi();
                UpdateSelectedDuplicateStatsOnUi();
                RefreshCacheStats();

                string summary =
                    $"已移至資源回收筒 {result.RemovedCount} 本（釋放 {DuplicateCandidateItemVm.FormatBytes(result.ReclaimedBytes)}）· " +
                    $"合併標籤 {result.MergedTagsCount} 個、書籤 {result.MergedBookmarksCount} 個" +
                    (result.VisualIndexRemovedCount > 0 ? $" · 同步清除圖搜漫 {result.VisualIndexRemovedCount} 本" : string.Empty) +
                    (result.FailedCount > 0 ? $" · 失敗 {result.FailedCount} 本" : string.Empty);
                DedupPhaseText = summary;
                DedupSummaryText = _allDuplicateGroups.Count == 0
                    ? "所有已檢出重複群組皆已處理完畢。"
                    : $"剩餘 {_allDuplicateGroups.Count} 組重複待確認。";
                AddMaintenanceLog($"重複清理：{summary}");
                ShowToast(
                    result.FailedCount == 0 ? "重複清理完成" : "重複清理部分完成",
                    summary,
                    result.FailedCount == 0 ? NotificationType.Success : NotificationType.Warning);
            }).ConfigureAwait(false);

            return result;
        }
        finally
        {
            await _runOnUiAsync(() => IsDedupCleaning = false).ConfigureAwait(false);
        }
    }

    private void ApplyDuplicateGroupFilterOnUi()
    {
        VisibleDuplicateGroups.Clear();
        foreach (var group in _allDuplicateGroups)
        {
            bool match = DedupTierFilterIndex switch
            {
                1 => group.Tier == DuplicateMatchTier.ExactHash,
                2 => group.Tier == DuplicateMatchTier.VisualSimilar,
                3 => group.Tier == DuplicateMatchTier.TitleSimilar,
                _ => true,
            };
            if (match)
            {
                VisibleDuplicateGroups.Add(group);
            }
        }

        OnPropertyChanged(nameof(HasDuplicateGroups));
    }

    private void OnDuplicateCandidateSelectionChanged(DuplicateCandidateItemVm _)
    {
        IsDedupConfirmPending = false;
        UpdateSelectedDuplicateStatsOnUi();
    }

    private void UpdateSelectedDuplicateStatsOnUi()
    {
        int count = 0;
        long bytes = 0;
        bool hasAllRemoved = false;

        foreach (var group in _allDuplicateGroups)
        {
            int removedInGroup = 0;
            foreach (var work in group.Works)
            {
                if (work.IsMarkedForRemoval)
                {
                    count++;
                    bytes += Math.Max(0L, work.FileSizeBytes);
                    removedInGroup++;
                }
            }

            if (group.Works.Count > 0 && removedInGroup == group.Works.Count)
            {
                hasAllRemoved = true;
            }
        }

        SelectedDedupRemovalCount = count;
        SelectedDedupReclaimBytes = bytes;
        HasAllRemovedGroupWarning = hasAllRemoved;
        SelectedDedupSummaryText = count == 0
            ? "尚未勾選待移除作品"
            : $"已勾選 {count} 本待移除 · 預估釋放 {DuplicateCandidateItemVm.FormatBytes(bytes)}"
              + (hasAllRemoved ? "（⚠️ 含全刪群組）" : string.Empty);
    }

    private void StartDuplicateCoverLoading()
    {
        _dedupCoverCts?.Cancel();
        _dedupCoverCts?.Dispose();
        var coverCts = new CancellationTokenSource();
        _dedupCoverCts = coverCts;
        _dedupCoverLoadTask = Task.Run(() => LoadDuplicateCoversAsync(coverCts.Token), coverCts.Token);
    }

    private async Task StopDuplicateCoverLoadingAsync()
    {
        var cts = _dedupCoverCts;
        var task = _dedupCoverLoadTask;
        if (cts != null)
        {
            cts.Cancel();
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task LoadDuplicateCoversAsync(CancellationToken ct)
    {
        var items = _allDuplicateGroups.SelectMany(g => g.Works).ToList();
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
                    decodeSize: _coverService.ToDecodeSize(120, 168)).ConfigureAwait(false);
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

    private void PreviewDuplicateCandidate(DuplicateCandidateItemVm item)
    {
        _dedupReaderLauncher ??= new AvaloniaReaderWindowLauncher(_dataContext);
        if (_workBasket != null)
        {
            _dedupPreviewLauncher ??= new AvaloniaWorkPreviewLauncher();
            var entry = new WorkBasketEntry(
                Path: item.Path,
                Title: item.DisplayTitle,
                AuthorName: item.Model.AuthorName ?? string.Empty,
                CoverThumbKey: item.CoverThumbKey,
                PageCount: item.Model.PageCount,
                Language: item.Model.Language,
                IsFolder: item.IsFolder);

            if (!_dedupPreviewLauncher.OpenPreview(entry, _workBasket, _dedupReaderLauncher, out var err)
                && !string.IsNullOrWhiteSpace(err))
            {
                ShowToast("無法開啟內頁預覽", err, NotificationType.Warning);
            }
            return;
        }

        OpenDuplicateCandidateInReader(item);
    }

    private void OpenDuplicateCandidateInReader(DuplicateCandidateItemVm item)
    {
        _dedupReaderLauncher ??= new AvaloniaReaderWindowLauncher(_dataContext);
        if (!_dedupReaderLauncher.OpenInReader(item.Path, item.DisplayTitle, item.Model.AuthorName, onReaderClosed: null, out var err)
            && !string.IsNullOrWhiteSpace(err))
        {
            ShowToast("無法開啟閱讀器", err, NotificationType.Warning);
        }
    }

    private void RevealDuplicateCandidateInExplorer(DuplicateCandidateItemVm item)
    {
        _dedupExternalLauncher ??= new SystemExternalLauncher();
        if (!_dedupExternalLauncher.RevealInFileExplorer(item.Path, out var err)
            && !string.IsNullOrWhiteSpace(err))
        {
            ShowToast("無法開啟檔案總管", err, NotificationType.Warning);
        }
    }

    private void CancelAndDisposeDedup()
    {
        _dedupCts?.Cancel();
        _dedupCts?.Dispose();
        _dedupCts = null;
        _dedupCoverCts?.Cancel();
        _dedupCoverCts?.Dispose();
        _dedupCoverCts = null;
    }
}
