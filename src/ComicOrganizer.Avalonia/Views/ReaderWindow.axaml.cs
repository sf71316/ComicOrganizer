using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ComicOrganizer.App.UI;
using ComicOrganizer.Avalonia.ViewModels;
using SukiUI.Controls;

namespace ComicOrganizer.Avalonia.Views;

public readonly record struct ReaderWindowInitialBounds(
    int Width,
    int Height,
    WindowState InitialState);

/// <summary>
/// 獨立漫畫閱讀視窗：自動繼承 <see cref="Services.AppDataContext"/> 主題，整合 GPU/Skia 閱讀畫布與可收合右側功能欄。
/// </summary>
public partial class ReaderWindow : SukiWindow
{
    private const double PortraitMinWidth = 540;
    private const double PortraitMinHeight = 560;

    private ReaderViewModel? _vm;
    private WindowState _preFullscreenState = WindowState.Normal;
    private bool _isSyncingFullscreen;
    private bool _isApplyingInitialWindowBounds;
    private bool _isSwitchingSiblingWork;
    private bool _initialSizingCompleted;
    private bool _userModifiedWindowBounds;
    private (int Width, int Height)? _cachedInitialPageDimensions;
    private int _appliedInitialWidth;
    private int _appliedInitialHeight;
    private int _lastNormalWidth;
    private int _lastNormalHeight;

    public ReaderWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        PropertyChanged += OnWindowPropertyChanged;
        Closed += OnWindowClosed;
        Deactivated += OnWindowDeactivated;
        AddHandler(PointerPressedEvent, OnWindowTunnelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Bubble, handledEventsToo: false);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            DetachViewModel(_vm);
        }

        _vm = DataContext as ReaderViewModel;
        if (_vm != null)
        {
            AttachViewModel(_vm);
        }
    }

    private void AttachViewModel(ReaderViewModel vm)
    {
        vm.NavigationRequested += OnNavigationRequested;
        vm.ViewModeChanged += OnViewModeChanged;
        vm.ZoomModeResetRequested += OnZoomModeResetRequested;
        vm.ZoomStepRequested += OnZoomStepRequested;
        vm.FullscreenChanged += OnFullscreenChanged;
        vm.SwitchWorkRequested += OnSwitchWorkRequested;
        vm.CopyAuthorNameRequested += OnCopyAuthorNameRequested;
        vm.PropertyChanged += OnVmPropertyChanged;

        Viewport.CurrentPageChanged += OnViewportPageChanged;
        Viewport.ZoomPercentChanged += OnViewportZoomChanged;
        Viewport.EnhancementOptionsChanged += OnViewportEnhancementChanged;
        Viewport.TranslationToggledRequested += OnViewportToggleTranslation;
        Viewport.CompareOriginalToggledRequested += OnViewportToggleCompareOriginal;
        Viewport.ForceRetranslateCurrentPageRequested += OnViewportForceRetranslate;
        Viewport.DualPageCoverStandaloneToggledRequested += OnViewportToggleDualPageCoverStandalone;
        Viewport.BoundaryTurnAttempted += OnViewportBoundaryTurnAttempted;
        Viewport.PreviousWorkRequested += OnViewportPreviousWorkRequested;
        Viewport.NextWorkRequested += OnViewportNextWorkRequested;
        Viewport.CopyAuthorNameRequested += OnViewportCopyAuthorNameRequested;
        Viewport.OpenAuthorInGalleryRequested += OnViewportOpenAuthorInGalleryRequested;
        Viewport.CustomEnhancementDialogRequested += OnViewportCustomEnhancementRequested;
        Viewport.StatusNotificationRequested += OnViewportStatusNotification;

        Viewport.Pipeline = vm.Pipeline;
        Viewport.ViewMode = vm.ViewMode;
        Viewport.IsRightToLeft = vm.IsRightToLeft;
        Viewport.IsDualPageCoverStandalone = vm.IsDualPageCoverStandalone;
        Viewport.HasPreviousWork = vm.HasPreviousSibling;
        Viewport.HasNextWork = vm.HasNextSibling;
        Viewport.AuthorDisplayName = vm.AuthorDisplayName;
        Viewport.ContinuousGapPx = vm.ContinuousGapPx;
        Viewport.IsTranslationEnabled = vm.IsTranslationEnabled;
        Viewport.IsComparingOriginal = vm.IsComparingOriginal;
        Viewport.EnhancementOptions = vm.EnhancementOptions;
        if (vm.InitialHighlightBox is { } hb)
        {
            Viewport.SetHighlightPanel(hb.PageIndex, hb.X, hb.Y, hb.W, hb.H);
        }
        Viewport.ResetAutoZoom(vm.ZoomMode);
        Viewport.GoToPage(vm.CurrentPageIndex);

        if (!_isSwitchingSiblingWork)
        {
            _cachedInitialPageDimensions = vm.ProbeInitialPageDimensions();
            ApplyInitialWindowSizing(fromOpened: false);
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ApplyInitialWindowSizing(fromOpened: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm != null)
            {
                _initialSizingCompleted = true;
            }
        }, DispatcherPriority.Loaded);
    }

    private void ApplyInitialWindowSizing(bool fromOpened)
    {
        if (_vm == null)
        {
            return;
        }

        _isApplyingInitialWindowBounds = true;
        try
        {
            var prefs = _vm.DataContext.Preferences;
            var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
            double scaling = screen?.Scaling > 0 ? screen.Scaling : 1.0;
            double workW = screen != null ? screen.WorkingArea.Width / scaling : 1920;
            double workH = screen != null ? screen.WorkingArea.Height / scaling : 1040;

            var bounds = ComputeInitialWindowBounds(
                _cachedInitialPageDimensions?.Width,
                _cachedInitialPageDimensions?.Height,
                _vm.ViewMode,
                prefs.ReaderWindowWidth,
                prefs.ReaderWindowHeight,
                prefs.ReaderWindowMaximized,
                workW,
                workH,
                minWidth: Math.Max(PortraitMinWidth, double.IsNaN(MinWidth) ? 0 : MinWidth),
                minHeight: Math.Max(PortraitMinHeight, double.IsNaN(MinHeight) ? 0 : MinHeight));

            _appliedInitialWidth = bounds.Width;
            _appliedInitialHeight = bounds.Height;
            _lastNormalWidth = bounds.Width;
            _lastNormalHeight = bounds.Height;
            Width = bounds.Width;
            Height = bounds.Height;

            if (fromOpened)
            {
                if (bounds.InitialState == WindowState.Maximized && !_vm.IsFullscreen)
                {
                    WindowState = WindowState.Maximized;
                }
                else if (screen != null && WindowState == WindowState.Normal)
                {
                    CenterWindowWithinWorkingArea(screen, bounds.Width, bounds.Height, scaling);
                }
            }

            _userModifiedWindowBounds = false;
        }
        finally
        {
            _isApplyingInitialWindowBounds = false;
        }
    }

    private void CenterWindowWithinWorkingArea(Screen screen, int widthDip, int heightDip, double scaling)
    {
        var workArea = screen.WorkingArea;
        int physW = (int)Math.Round(widthDip * scaling);
        int physH = (int)Math.Round(heightDip * scaling);
        int x = workArea.X + Math.Max(0, (workArea.Width - physW) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - physH) / 2);
        Position = new PixelPoint(x, y);
    }

    internal static ReaderWindowInitialBounds ComputeInitialWindowBounds(
        int? imageWidth,
        int? imageHeight,
        ReaderViewMode viewMode,
        int? savedWidth,
        int? savedHeight,
        bool savedMaximized,
        double workAreaWidth,
        double workAreaHeight,
        double minWidth = PortraitMinWidth,
        double minHeight = PortraitMinHeight)
    {
        double availW = Math.Max(minWidth, (workAreaWidth > 0 ? workAreaWidth : 1920) - 24);
        double availH = Math.Max(minHeight, (workAreaHeight > 0 ? workAreaHeight : 1040) - 24);

        double effectiveAspect;
        if (imageWidth is > 0 && imageHeight is > 0)
        {
            double singleAspect = (double)imageWidth.Value / imageHeight.Value;
            effectiveAspect = viewMode == ReaderViewMode.DualPage && singleAspect < 1.15
                ? Math.Clamp(singleAspect * 2.0, 0.9, 1.85)
                : Math.Clamp(singleAspect, 0.48, 1.85);
        }
        else
        {
            effectiveAspect = viewMode == ReaderViewMode.DualPage ? 1.42 : 0.71;
        }

        const double chromeHeight = 74;
        const double chromeWidthPadding = 24;
        double targetW;
        double targetH;

        if (effectiveAspect < 0.98)
        {
            // 直式頁面：優先拉高貼合螢幕工作區高度，寬度依圖片原比例縮放形成長型視窗
            targetH = Math.Clamp(Math.Round(availH * 0.88), minHeight, availH);
            double canvasH = Math.Max(200, targetH - chromeHeight);
            targetW = Math.Round(canvasH * effectiveAspect) + chromeWidthPadding;
            double maxPortraitWidth = Math.Max(minWidth, Math.Min(availW, Math.Round(targetH * 0.94)));
            targetW = Math.Clamp(targetW, minWidth, maxPortraitWidth);
        }
        else
        {
            // 橫式頁面或雙頁對開：依橫向比例展開寬度，並限制不超出螢幕工作區
            targetH = Math.Clamp(Math.Round(availH * 0.85), minHeight, availH);
            double canvasH = Math.Max(200, targetH - chromeHeight);
            targetW = Math.Round(canvasH * effectiveAspect) + chromeWidthPadding;
            if (targetW > availW)
            {
                targetW = availW;
                targetH = Math.Clamp(
                    Math.Round((targetW - chromeWidthPadding) / effectiveAspect + chromeHeight),
                    minHeight,
                    availH);
            }
            else
            {
                targetW = Math.Max(targetW, minWidth);
            }
        }

        int autoWidth = (int)Math.Round(targetW);
        int autoHeight = (int)Math.Round(targetH);
        bool hasSavedDimensions = savedWidth is > 0 && savedHeight is > 0;

        if (savedMaximized)
        {
            int fallbackW = hasSavedDimensions
                ? (int)Math.Clamp(savedWidth!.Value, minWidth, availW)
                : autoWidth;
            int fallbackH = hasSavedDimensions
                ? (int)Math.Clamp(savedHeight!.Value, minHeight, availH)
                : autoHeight;
            return new ReaderWindowInitialBounds(fallbackW, fallbackH, WindowState.Maximized);
        }

        if (hasSavedDimensions)
        {
            int clampedW = (int)Math.Clamp(savedWidth!.Value, minWidth, availW);
            int clampedH = (int)Math.Clamp(savedHeight!.Value, minHeight, availH);
            return new ReaderWindowInitialBounds(clampedW, clampedH, WindowState.Normal);
        }

        return new ReaderWindowInitialBounds(autoWidth, autoHeight, WindowState.Normal);
    }

    private void DetachViewModel(ReaderViewModel vm)
    {
        vm.NavigationRequested -= OnNavigationRequested;
        vm.ViewModeChanged -= OnViewModeChanged;
        vm.ZoomModeResetRequested -= OnZoomModeResetRequested;
        vm.ZoomStepRequested -= OnZoomStepRequested;
        vm.FullscreenChanged -= OnFullscreenChanged;
        vm.SwitchWorkRequested -= OnSwitchWorkRequested;
        vm.CopyAuthorNameRequested -= OnCopyAuthorNameRequested;
        vm.PropertyChanged -= OnVmPropertyChanged;

        Viewport.CurrentPageChanged -= OnViewportPageChanged;
        Viewport.ZoomPercentChanged -= OnViewportZoomChanged;
        Viewport.EnhancementOptionsChanged -= OnViewportEnhancementChanged;
        Viewport.TranslationToggledRequested -= OnViewportToggleTranslation;
        Viewport.CompareOriginalToggledRequested -= OnViewportToggleCompareOriginal;
        Viewport.ForceRetranslateCurrentPageRequested -= OnViewportForceRetranslate;
        Viewport.DualPageCoverStandaloneToggledRequested -= OnViewportToggleDualPageCoverStandalone;
        Viewport.BoundaryTurnAttempted -= OnViewportBoundaryTurnAttempted;
        Viewport.PreviousWorkRequested -= OnViewportPreviousWorkRequested;
        Viewport.NextWorkRequested -= OnViewportNextWorkRequested;
        Viewport.CopyAuthorNameRequested -= OnViewportCopyAuthorNameRequested;
        Viewport.OpenAuthorInGalleryRequested -= OnViewportOpenAuthorInGalleryRequested;
        Viewport.CustomEnhancementDialogRequested -= OnViewportCustomEnhancementRequested;
        Viewport.StatusNotificationRequested -= OnViewportStatusNotification;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        switch (e.PropertyName)
        {
            case nameof(ReaderViewModel.IsRightToLeft):
                Viewport.IsRightToLeft = _vm.IsRightToLeft;
                break;
            case nameof(ReaderViewModel.IsDualPageCoverStandalone):
                Viewport.IsDualPageCoverStandalone = _vm.IsDualPageCoverStandalone;
                break;
            case nameof(ReaderViewModel.ContinuousGapPx):
                Viewport.ContinuousGapPx = _vm.ContinuousGapPx;
                break;
            case nameof(ReaderViewModel.IsTranslationEnabled):
                Viewport.IsTranslationEnabled = _vm.IsTranslationEnabled;
                break;
            case nameof(ReaderViewModel.IsComparingOriginal):
                Viewport.IsComparingOriginal = _vm.IsComparingOriginal;
                break;
            case nameof(ReaderViewModel.EnhancementOptions):
                Viewport.EnhancementOptions = _vm.EnhancementOptions;
                break;
        }
    }

    private void OnNavigationRequested(int pageIndex) => Viewport.GoToPage(pageIndex);
    private void OnViewModeChanged(ComicOrganizer.App.UI.ReaderViewMode mode) => Viewport.ViewMode = mode;
    private void OnZoomModeResetRequested(ComicOrganizer.App.UI.ReaderZoomMode zoomMode) => Viewport.ResetAutoZoom(zoomMode);
    private void OnZoomStepRequested(float step) => Viewport.AdjustZoomByStep(step);

    private void OnFullscreenChanged(bool isFullscreen)
        => ApplyFullscreenState(isFullscreen);

    internal void ApplyFullscreenState(bool isFullscreen)
    {
        if (_isSyncingFullscreen)
        {
            return;
        }

        _isSyncingFullscreen = true;
        try
        {
            ApplyFullscreenTransition(
                isFullscreen,
                () => WindowState,
                state => WindowState = state,
                () => IsTitleBarVisible,
                visible => IsTitleBarVisible = visible,
                ref _preFullscreenState);
        }
        finally
        {
            _isSyncingFullscreen = false;
        }
    }

    internal static void ApplyFullscreenTransition(
        bool isFullscreen,
        Func<WindowState> getWindowState,
        Action<WindowState> setWindowState,
        Func<bool> getIsTitleBarVisible,
        Action<bool> setIsTitleBarVisible,
        ref WindowState preFullscreenState)
    {
        if (isFullscreen)
        {
            var currentState = getWindowState();
            preFullscreenState = currentState == WindowState.FullScreen ? WindowState.Normal : currentState;
            // 必須先讓 SukiWindow 在 WindowState 切換進全螢幕時記錄到 IsTitleBarVisible == true，
            // 否則 _wasTitleBarVisibleBeforeFullScreen 會誤記為 false，退出全螢幕後會把標題列再蓋回隱藏
            if (!getIsTitleBarVisible())
            {
                setIsTitleBarVisible(true);
            }

            setWindowState(WindowState.FullScreen);
            setIsTitleBarVisible(false);
        }
        else
        {
            var restoreState = preFullscreenState == WindowState.FullScreen ? WindowState.Normal : preFullscreenState;
            setWindowState(restoreState);
            setIsTitleBarVisible(true);
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ClientSizeProperty
            && _initialSizingCompleted
            && !_isApplyingInitialWindowBounds
            && !_isSyncingFullscreen
            && WindowState == WindowState.Normal
            && !double.IsNaN(Width)
            && !double.IsNaN(Height))
        {
            int curW = (int)Math.Round(Width);
            int curH = (int)Math.Round(Height);
            if (Math.Abs(curW - _appliedInitialWidth) >= 4 || Math.Abs(curH - _appliedInitialHeight) >= 4)
            {
                _userModifiedWindowBounds = true;
                _lastNormalWidth = curW;
                _lastNormalHeight = curH;
            }
            return;
        }

        if (e.Property != WindowStateProperty || _isSyncingFullscreen)
        {
            return;
        }

        var newState = (WindowState)(e.NewValue ?? WindowState.Normal);
        var oldState = (WindowState)(e.OldValue ?? WindowState.Normal);

        if (_initialSizingCompleted && !_isApplyingInitialWindowBounds && newState != WindowState.FullScreen && oldState != WindowState.FullScreen)
        {
            if (newState == WindowState.Maximized || (oldState == WindowState.Maximized && newState == WindowState.Normal))
            {
                _userModifiedWindowBounds = true;
            }
        }

        if (newState == WindowState.FullScreen)
        {
            _preFullscreenState = oldState == WindowState.FullScreen ? WindowState.Normal : oldState;
            IsTitleBarVisible = false;
            SyncVmFullscreen(true);
        }
        else if (oldState == WindowState.FullScreen)
        {
            IsTitleBarVisible = true;
            SyncVmFullscreen(false);
        }
    }

    private void SyncVmFullscreen(bool isFullscreen)
    {
        if (_vm == null || _vm.IsFullscreen == isFullscreen)
        {
            return;
        }

        _isSyncingFullscreen = true;
        try
        {
            _vm.IsFullscreen = isFullscreen;
        }
        finally
        {
            _isSyncingFullscreen = false;
        }
    }

    private void OnViewportPageChanged(int pageIndex) => _vm?.NotifyViewportPageChanged(pageIndex);
    private void OnViewportZoomChanged(int percent) => _vm?.NotifyViewportZoomChanged(percent);
    private void OnViewportEnhancementChanged(ComicOrganizer.App.Core.ReaderImageEnhancementOptions opts) => _vm?.SyncEnhancementFromViewport(opts);
    private void OnViewportToggleTranslation() => _vm?.ToggleTranslationCommand.Execute(null);
    private void OnViewportToggleCompareOriginal() => _vm?.ToggleCompareOriginalCommand.Execute(null);
    private void OnViewportForceRetranslate() => _vm?.ForceRetranslateCurrentPageCommand.Execute(null);
    private void OnViewportToggleDualPageCoverStandalone() => _vm?.ToggleDualPageCoverStandaloneCommand.Execute(null);
    private void OnViewportBoundaryTurnAttempted(bool isNext) => _vm?.HandleBoundaryTurnAttempt(isNext);
    private void OnViewportPreviousWorkRequested() => _vm?.OpenPreviousSiblingCommand.Execute(null);
    private void OnViewportNextWorkRequested() => _vm?.OpenNextSiblingCommand.Execute(null);
    private void OnViewportCopyAuthorNameRequested() => _vm?.CopyAuthorNameCommand.Execute(null);
    private void OnViewportOpenAuthorInGalleryRequested() => _vm?.OpenAuthorInGalleryCommand.Execute(null);

    private void OnCopyAuthorNameRequested(string authorName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
        {
            return;
        }

        _ = CopyTextToClipboardAsync(authorName);
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch
        {
        }
    }

    private void OnSwitchWorkRequested(string targetPath, int? initialPageOverride)
    {
        if (_vm == null || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var oldVm = _vm;
        var session = oldVm.CaptureSessionSnapshot();
        ReaderViewModel? nextVm = null;
        try
        {
            nextVm = new ReaderViewModel(
                oldVm.DataContext,
                targetPath,
                initialPageZeroBasedOverride: initialPageOverride,
                inheritSession: session);
            if (nextVm.PageCount <= 0)
            {
                nextVm.Dispose();
                oldVm.TranslationStatusText = $"無法切換：目標內沒有可閱讀頁面（{Path.GetFileName(targetPath)}）";
                return;
            }
        }
        catch (Exception ex)
        {
            nextVm?.Dispose();
            oldVm.TranslationStatusText = $"無法切換作品：{ex.Message}";
            return;
        }

        _isSwitchingSiblingWork = true;
        try
        {
            DataContext = nextVm;
        }
        finally
        {
            _isSwitchingSiblingWork = false;
        }

        oldVm.Dispose();
    }
    private void OnViewportCustomEnhancementRequested() => _vm?.OpenEnhancementTabInDrawer();
    private void OnViewportStatusNotification(string title, string message)
    {
        if (_vm != null)
            _vm.TranslationStatusText = $"{title}：{message}";
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_vm == null || e.Handled) return;

        // 避免在文字編輯等情況攔截按鍵
        if (FocusManager?.GetFocusedElement() is TextBox) return;

        switch (e.Key)
        {
            case Key.Left:
                if (_vm.IsRightToLeft) Viewport.NextSpreadOrPage();
                else Viewport.PrevSpreadOrPage();
                e.Handled = true;
                break;

            case Key.Right:
                if (_vm.IsRightToLeft) Viewport.PrevSpreadOrPage();
                else Viewport.NextSpreadOrPage();
                e.Handled = true;
                break;

            case Key.PageDown:
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    _vm.OpenNextSiblingCommand.Execute(null);
                }
                else
                {
                    Viewport.NextSpreadOrPage();
                }
                e.Handled = true;
                break;

            case Key.PageUp:
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    _vm.OpenPreviousSiblingCommand.Execute(null);
                }
                else
                {
                    Viewport.PrevSpreadOrPage();
                }
                e.Handled = true;
                break;

            case Key.Home:
                Viewport.GoToPage(0);
                e.Handled = true;
                break;

            case Key.End:
                Viewport.GoToPage(Math.Max(0, _vm.PageCount - 1));
                e.Handled = true;
                break;

            case Key.Space:
                if (_vm.IsTranslationEnabled)
                    _vm.ToggleCompareOriginalCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.T:
                _vm.ToggleTranslationCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.B:
                _vm.ToggleCurrentBookmarkCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.H:
                _vm.ToggleHudCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.F11:
                _vm.ToggleFullscreenCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Escape:
                if (_vm.IsFullscreen)
                {
                    _vm.IsFullscreen = false;
                }
                else if (_vm.IsDrawerOpen)
                {
                    _vm.IsDrawerOpen = false;
                }
                else if (!_vm.IsHudVisible)
                {
                    _vm.IsHudVisible = true;
                }
                else
                {
                    Close();
                }
                e.Handled = true;
                break;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
        => Viewport.CloseContextMenu();

    private void OnWindowTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Viewport.ContextMenu is { IsOpen: true } menu &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            !IsSourceInsideContextMenu(e.Source, menu))
        {
            menu.Close();
            e.Handled = true;
        }
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || WindowState == WindowState.FullScreen)
        {
            return;
        }

        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (IsInsideInteractiveControl(e.Source))
        {
            return;
        }

        BeginMoveDrag(e);
        e.Handled = true;
    }

    internal static bool IsSourceInsideContextMenu(object? source, ContextMenu menu)
    {
        for (Visual? cur = source as Visual; cur != null; cur = cur.GetVisualParent())
        {
            if (ReferenceEquals(cur, menu) || cur is ContextMenu || cur is MenuItem)
            {
                return true;
            }
        }

        for (ILogical? cur = source as ILogical; cur != null; cur = cur.LogicalParent)
        {
            if (ReferenceEquals(cur, menu) || cur is ContextMenu || cur is MenuItem)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsInsideInteractiveControl(object? source)
    {
        for (Visual? cur = source as Visual; cur != null; cur = cur.GetVisualParent())
        {
            if (cur is Button or ComboBox or ComboBoxItem or Slider or TextBox or TabItem or ListBox or ScrollBar or ScrollViewer or SelectableTextBlock or Expander or Thumb)
            {
                return true;
            }
        }
        return false;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Opened -= OnWindowOpened;
        PropertyChanged -= OnWindowPropertyChanged;
        Deactivated -= OnWindowDeactivated;
        if (_vm != null)
        {
            if (_userModifiedWindowBounds)
            {
                bool isMaximized = WindowState == WindowState.Maximized
                                   || (WindowState == WindowState.FullScreen && _preFullscreenState == WindowState.Maximized);
                var existingPrefs = _vm.DataContext.Preferences;
                int? saveWidth = WindowState == WindowState.Normal && !double.IsNaN(Width) && Width > 0
                    ? (int)Math.Round(Width)
                    : (_lastNormalWidth > 0 ? _lastNormalWidth : existingPrefs.ReaderWindowWidth);
                int? saveHeight = WindowState == WindowState.Normal && !double.IsNaN(Height) && Height > 0
                    ? (int)Math.Round(Height)
                    : (_lastNormalHeight > 0 ? _lastNormalHeight : existingPrefs.ReaderWindowHeight);
                _vm.DataContext.TrySaveReaderWindowBounds(saveWidth, saveHeight, isMaximized);
            }

            DetachViewModel(_vm);
            _vm.Dispose();
            _vm = null;
        }
        Viewport.Pipeline = null;
    }
}
