using System.Collections;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace ComicOrganizer.Avalonia.Services;

/// <summary>
/// Avalonia UI 語系與滑鼠右鍵選單在地化服務：
/// - 依 <c>UserPreferences.Language</c>（zh-TW / en-US）同步執行緒 UI 文化與通知事件。
/// - 自動將全站自訂 <see cref="ContextMenu"/> 與 <see cref="TextBox"/> 原生右鍵選單（剪下 / 複製 / 貼上等）切換為目前設定語系。
/// </summary>
public static class UiLocalization
{
    private static readonly object Sync = new();
    private static string _currentLanguage = "zh-TW";
    private static bool _installed;

    /// <summary>(繁中字串, 英文對照字串) 雙向對照表，涵蓋自訂右鍵選單與 TextBox 系統右鍵項目。</summary>
    private static readonly (string ZhTw, string EnUs)[] MenuPairs =
    [
        // TextBox 系統右鍵選單
        ("剪下", "Cut"),
        ("複製", "Copy"),
        ("貼上", "Paste"),
        ("刪除", "Delete"),
        ("全選", "Select All"),
        ("復原", "Undo"),
        ("重做", "Redo"),

        // 畫廊 / 探索牆 / 閱讀軌跡右鍵選單
        ("👁 快速預覽內頁", "👁 Quick Preview"),
        ("📌 加入待挑書籃", "📌 Add to Basket"),
        ("✓ 移出待挑書籃", "✓ Remove from Basket"),
        ("📖 以內建閱讀器開啟", "📖 Open in Built-in Reader"),
        ("📖 以內建閱讀器繼續閱讀", "📖 Continue in Built-in Reader"),
        ("🖼 導回作者畫廊", "🖼 Open Author in Gallery"),
        ("↗ 以外部預設程式開啟", "↗ Open in External App"),
        ("ℹ 查看 / 編輯詳細資訊", "ℹ View / Edit Details"),
        ("📂 在檔案總管中顯示", "📂 Reveal in File Explorer"),
    ];

    private static readonly Dictionary<string, (string ZhTw, string EnUs)> HeaderLookup = BuildHeaderLookup();

    public static event Action? LanguageChanged;

    public static string CurrentLanguage
    {
        get
        {
            lock (Sync)
            {
                return _currentLanguage;
            }
        }
    }

    public static bool IsEnglish => string.Equals(CurrentLanguage, "en-US", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeLanguage(string? languageCode)
        => !string.IsNullOrWhiteSpace(languageCode) &&
           languageCode.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? "en-US"
            : "zh-TW";

    public static string T(string zhTw, string enUs)
        => IsEnglish ? enUs : zhTw;

    public static void SetLanguage(string? languageCode)
    {
        string normalized = NormalizeLanguage(languageCode);
        bool changed;
        lock (Sync)
        {
            changed = !string.Equals(_currentLanguage, normalized, StringComparison.Ordinal);
            _currentLanguage = normalized;
        }

        try
        {
            var culture = new CultureInfo(normalized);
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
        }
        catch (CultureNotFoundException)
        {
        }

        if (changed)
        {
            LanguageChanged?.Invoke();
        }
    }

    public static void InstallContextMenuLocalization()
    {
        lock (Sync)
        {
            if (_installed)
            {
                return;
            }

            _installed = true;
        }

        // 在 Tunnel 階段攔截右鍵請求，於 MenuFlyout / ContextMenu 展開前完成語系同步
        InputElement.ContextRequestedEvent.AddClassHandler<Control>(
            OnControlContextRequested,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        // SukiUI 的 DefaultTextBoxContextFlyout 採用 x:Name (Header 由樣式於視覺樹掛載後套用)，
        // 在 MenuFlyoutPresenter / ContextMenu / MenuItem Loaded 時再補一次同步即可覆蓋樣式預設英文
        Control.LoadedEvent.AddClassHandler<MenuFlyoutPresenter>(
            OnMenuPresenterLoaded,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        Control.LoadedEvent.AddClassHandler<ContextMenu>(
            OnContextMenuLoaded,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        Control.LoadedEvent.AddClassHandler<MenuItem>(
            OnMenuItemLoaded,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
    }

    private static void OnMenuPresenterLoaded(MenuFlyoutPresenter presenter, RoutedEventArgs e)
    {
        LocalizeMenuItems(presenter.Items);
    }

    private static void OnContextMenuLoaded(ContextMenu menu, RoutedEventArgs e)
    {
        LocalizeMenuItems(menu.Items);
    }

    private static void OnMenuItemLoaded(MenuItem item, RoutedEventArgs e)
    {
        LocalizeMenuItem(item);
    }

    internal static void OnControlContextRequested(Control sender, ContextRequestedEventArgs e)
    {
        for (Visual? vis = e.Source as Visual ?? sender; vis != null; vis = vis.GetVisualParent())
        {
            if (vis is Control ctrl)
            {
                if (ctrl.ContextMenu is { } ctxMenu)
                {
                    LocalizeMenuItems(ctxMenu.Items);
                }

                if (ctrl.ContextFlyout is MenuFlyout flyout)
                {
                    LocalizeMenuItems(flyout.Items);
                }
            }
        }
    }

    public static void LocalizeMenuItems(IEnumerable? items)
    {
        if (items == null)
        {
            return;
        }

        foreach (object? obj in items)
        {
            if (obj is MenuItem mi)
            {
                LocalizeMenuItem(mi);
            }
        }
    }

    internal static void LocalizeMenuItem(MenuItem mi)
    {
        bool isEng = IsEnglish;
        if (!string.IsNullOrWhiteSpace(mi.Name) &&
            MenuNameLookup.TryGetValue(mi.Name.Trim(), out var namedPair))
        {
            string target = isEng ? namedPair.EnUs : namedPair.ZhTw;
            if (!Equals(mi.Header, target))
            {
                mi.Header = target;
            }
        }
        else if (mi.Header is string header && HeaderLookup.TryGetValue(header.Trim(), out var pair))
        {
            string target = isEng ? pair.EnUs : pair.ZhTw;
            if (!string.Equals(header, target, StringComparison.Ordinal))
            {
                mi.Header = target;
            }
        }

        if (mi.Items is { Count: > 0 } subItems)
        {
            LocalizeMenuItems(subItems);
        }
    }

    private static readonly Dictionary<string, (string ZhTw, string EnUs)> MenuNameLookup =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["TextBoxContextFlyoutCutItem"] = ("剪下", "Cut"),
            ["TextBoxContextFlyoutCopyItem"] = ("複製", "Copy"),
            ["TextBoxContextFlyoutPasteItem"] = ("貼上", "Paste"),
            ["TextBoxContextFlyoutDeleteItem"] = ("刪除", "Delete"),
            ["TextBoxContextFlyoutSelectAllItem"] = ("全選", "Select All"),
            ["TextBoxContextFlyoutUndoItem"] = ("復原", "Undo"),
            ["TextBoxContextFlyoutRedoItem"] = ("重做", "Redo"),
        };

    private static Dictionary<string, (string ZhTw, string EnUs)> BuildHeaderLookup()
    {
        var map = new Dictionary<string, (string ZhTw, string EnUs)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in MenuPairs)
        {
            map.TryAdd(pair.ZhTw, pair);
            map.TryAdd(pair.EnUs, pair);
        }
        map.TryAdd("SelectAll", ("全選", "Select All"));
        return map;
    }
}
