using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ComicOrganizer.Avalonia.ViewModels;
using SukiUI.Controls;

namespace ComicOrganizer.Avalonia.Views;

/// <summary>
/// 系統匣常駐快速搜尋浮動視窗：
/// - 支援關鍵字 / DSL 搜尋與剪貼簿貼圖 / 選圖 / 拖放圖檔之圖搜漫反查。
/// - 按 Esc 或右上角關閉鈕僅隱藏至系統匣（不銷毀、不因失去焦點自動關閉）。
/// </summary>
public partial class QuickSearchWindow : SukiWindow
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    private QuickSearchViewModel? _vm;
    private bool _allowFinalClose;

    public bool IsClosed { get; private set; }

    public QuickSearchWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closed += (_, _) => IsClosed = true;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        AddHandler(KeyDownEvent, OnWindowTunnelKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public void ShowAndFocusSearch()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        _vm?.RefreshOnWindowShown();
        SearchInputBox.Focus();
        SearchInputBox.SelectAll();
    }

    public void HideToTray()
    {
        if (IsVisible)
        {
            Hide();
        }

        _vm?.NotifyWindowHidden();
    }

    public void ForceCloseForShutdown()
    {
        _allowFinalClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // SukiWindow 自訂標題列關閉鈕內部直接呼叫 Close()（e.IsProgrammatic == true），
        // 因此不可用 !e.IsProgrammatic 判斷，僅於真正結束程式或系統關機時才放行關閉。
        if (!_allowFinalClose
            && e.CloseReason != WindowCloseReason.ApplicationShutdown
            && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.RequestHideWindow -= HideToTray;
        }

        _vm = DataContext as QuickSearchViewModel;
        if (_vm != null)
        {
            _vm.RequestHideWindow += HideToTray;
        }
    }

    private async void OnWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideToTray();
            return;
        }

        if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // 若剪貼簿內為圖片檔案或截圖點陣圖，優先執行圖搜漫；若為純文字則放行給搜尋輸入框正常貼字
            bool handledAsImage = await TryPasteClipboardImageAsync(showEmptyHint: false);
            if (handledAsImage)
            {
                e.Handled = true;
            }
        }
    }

    private async void OnPasteClipboardImageClick(object? sender, RoutedEventArgs e)
    {
        await TryPasteClipboardImageAsync(showEmptyHint: true);
    }

    private async Task<bool> TryPasteClipboardImageAsync(bool showEmptyHint)
    {
        if (_vm == null)
        {
            return false;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return false;
        }

        try
        {
            // 1. 檢查檔案總管複製的圖片檔案路徑
            var file = await clipboard.TryGetFileAsync();
            var filePath = file?.TryGetLocalPath() ?? file?.Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(filePath)
                && File.Exists(filePath)
                && ImageExtensions.Contains(Path.GetExtension(filePath), StringComparer.OrdinalIgnoreCase))
            {
                var fileBytes = await File.ReadAllBytesAsync(filePath);
                await _vm.SearchFromImageBytesAsync(fileBytes, Path.GetFileName(filePath));
                return true;
            }

            // 2. 檢查系統截圖工具（Win+Shift+S / PrtSc）置於剪貼簿的點陣圖
            using var bmp = await clipboard.TryGetBitmapAsync();
            if (bmp != null)
            {
                using var ms = new MemoryStream();
                bmp.Save(ms, global::Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                await _vm.SearchFromImageBytesAsync(ms.ToArray(), "剪貼簿截圖");
                return true;
            }
        }
        catch (Exception ex)
        {
            if (showEmptyHint)
            {
                _vm.StatusMessage = $"讀取剪貼簿圖片失敗：{ex.Message}";
            }
            return false;
        }

        if (showEmptyHint)
        {
            _vm.StatusMessage = "剪貼簿中沒有圖片，請先截圖（Win+Shift+S）或複製圖片後再按「📋 貼上圖片」。";
        }
        return false;
    }

    private async void OnPickImageFileClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null)
        {
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null)
        {
            return;
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇要反查的漫畫截圖或圖片",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("圖片檔案")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                },
            ],
        });

        var picked = files.FirstOrDefault();
        if (picked == null)
        {
            return;
        }

        string? localPath = picked.TryGetLocalPath() ?? picked.Path.LocalPath;
        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            var bytes = await File.ReadAllBytesAsync(localPath);
            await _vm.SearchFromImageBytesAsync(bytes, Path.GetFileName(localPath));
        }
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        bool hasImage = files != null && files.Any(f =>
        {
            var path = f.TryGetLocalPath() ?? f.Path.LocalPath;
            return !string.IsNullOrWhiteSpace(path)
                   && ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        });
        e.DragEffects = hasImage ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (_vm == null)
        {
            return;
        }

        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return;
        }

        foreach (var item in files)
        {
            var path = item.TryGetLocalPath() ?? item.Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path)
                && File.Exists(path)
                && ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            {
                var bytes = await File.ReadAllBytesAsync(path);
                await _vm.SearchFromImageBytesAsync(bytes, Path.GetFileName(path));
                e.Handled = true;
                return;
            }
        }
    }

    private void OnResultCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        if (IsInsideButton(e.Source))
        {
            return;
        }

        if (sender is Control { DataContext: QuickSearchResultItemVm item })
        {
            item.OpenInReaderCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(object? source)
    {
        for (Visual? cur = source as Visual; cur != null; cur = cur.GetVisualParent())
        {
            if (cur is Button)
            {
                return true;
            }
        }

        return false;
    }
}
