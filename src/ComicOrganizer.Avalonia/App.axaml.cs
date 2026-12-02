using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using ComicOrganizer.Avalonia.Services;
using ComicOrganizer.Avalonia.ViewModels;
using ComicOrganizer.Avalonia.Views;

namespace ComicOrganizer.Avalonia;

public partial class App : Application
{
    private const double TrayDoubleClickThresholdMs = 420.0;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private AppDataContext? _dataContext;
    private SingleInstanceCoordinator? _singleInstance;
    private MainWindowViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private SkiaCoverService? _quickSearchCoverService;
    private QuickSearchViewModel? _quickSearchViewModel;
    private QuickSearchWindow? _quickSearchWindow;
    private TrayIcon? _trayIcon;
    private DateTime _lastTrayClickUtc = DateTime.MinValue;
    private bool _isExitingApp;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            GlobalPopupLightDismissHelper.Install();
            UiLocalization.InstallContextMenuLocalization();

            _dataContext = new AppDataContext(args: Program.StartupArgs);
            bool startInTray = Program.StartupArgs.Any(a =>
                string.Equals(a, WindowsStartupService.TrayStartupArg, StringComparison.OrdinalIgnoreCase));
            bool startQuickSearch = Program.StartupArgs.Any(a =>
                string.Equals(a, "--quick-search", StringComparison.OrdinalIgnoreCase));

            _singleInstance = new SingleInstanceCoordinator(_dataContext.DataDirectory);
            if (!_singleInstance.TryAcquirePrimary())
            {
                string ipcCommand = startQuickSearch
                    ? SingleInstanceCoordinator.CommandShowQuickSearch
                    : SingleInstanceCoordinator.CommandShowMain;
                _singleInstance.TryNotifyPrimary(ipcCommand);
                _singleInstance.Dispose();
                _singleInstance = null;
                _dataContext.Dispose();
                _dataContext = null;
                desktop.Shutdown(0);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            _singleInstance.CommandReceived += OnSingleInstanceCommandReceived;
            _dataContext.ApplyInitialTheme();
            _dataContext.SettingsChanged += OnDataContextSettingsChanged;
            _dataContext.OpenGalleryDslRequested += OnAppOpenGalleryDslRequested;
            UiLocalization.LanguageChanged += OnUiLanguageChanged;

            // 若帶 --tray 啟動，強制開啟系統匣常駐圖示且不立即建立 MainWindow（維持極低記憶體待機）
            SyncTrayIconAndShutdownMode(forceTrayIcon: startInTray);

            if (startQuickSearch)
            {
                ShowQuickSearchWindow();
            }
            else if (!startInTray)
            {
                ShowOrCreateMainWindow();
            }

            desktop.Exit += (_, _) => CleanupAllResources();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnSingleInstanceCommandReceived(string command)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isExitingApp)
            {
                return;
            }

            if (string.Equals(command, SingleInstanceCoordinator.CommandShowQuickSearch, StringComparison.OrdinalIgnoreCase))
            {
                ShowQuickSearchWindow();
            }
            else
            {
                ShowOrCreateMainWindow();
            }
        });
    }

    private void OnDataContextSettingsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isExitingApp)
            {
                SyncTrayIconAndShutdownMode(forceTrayIcon: false);
            }
        });
    }

    private void OnUiLanguageChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isExitingApp && _trayIcon != null)
            {
                _trayIcon.Menu = BuildTrayContextMenu();
                _trayIcon.ToolTipText = UiLocalization.T(
                    "ComicOrganizer（雙擊開啟快速搜尋）",
                    "ComicOrganizer (Double-click for Quick Search)");
            }
        });
    }

    private void OnAppOpenGalleryDslRequested(string dsl)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isExitingApp || string.IsNullOrWhiteSpace(dsl))
            {
                return;
            }

            // 若目前是純系統匣常駐且主視窗尚未建立，先按需建立主視窗並導向該作者畫廊
            bool createdNow = _mainWindow == null || _mainViewModel == null;
            ShowOrCreateMainWindow();
            if (createdNow)
            {
                _mainViewModel?.OpenGalleryDslFromExternal(dsl);
            }
        });
    }

    private void SyncTrayIconAndShutdownMode(bool forceTrayIcon)
    {
        if (_desktop == null || _dataContext == null)
        {
            return;
        }

        bool enableTray = forceTrayIcon
                          || _dataContext.Preferences.EnableTrayResident
                          || _dataContext.Preferences.StartWithWindows;

        _desktop.ShutdownMode = enableTray
            ? ShutdownMode.OnExplicitShutdown
            : ShutdownMode.OnMainWindowClose;

        if (enableTray)
        {
            EnsureTrayIconCreated();
        }
        else
        {
            RemoveTrayIcon();
        }
    }

    private void EnsureTrayIconCreated()
    {
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = true;
            return;
        }

        WindowIcon? icon = null;
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://ComicOrganizer.Avalonia/Assets/app.ico"));
            icon = new WindowIcon(iconStream);
        }
        catch
        {
        }

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = UiLocalization.T(
                "ComicOrganizer（雙擊開啟快速搜尋）",
                "ComicOrganizer (Double-click for Quick Search)"),
            IsVisible = true,
            Menu = BuildTrayContextMenu(),
        };
        _trayIcon.Clicked += OnTrayIconClicked;

        var icons = TrayIcon.GetIcons(this);
        if (icons == null)
        {
            icons = new TrayIcons();
            TrayIcon.SetIcons(this, icons);
        }
        icons.Add(_trayIcon);
    }

    private void RemoveTrayIcon()
    {
        if (_trayIcon == null)
        {
            return;
        }

        _trayIcon.Clicked -= OnTrayIconClicked;
        _trayIcon.IsVisible = false;
        TrayIcon.GetIcons(this)?.Remove(_trayIcon);
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    private NativeMenu BuildTrayContextMenu()
    {
        var menu = new NativeMenu();

        var quickItem = new NativeMenuItem(UiLocalization.T("🔍 開啟快速搜尋", "🔍 Open Quick Search"));
        quickItem.Click += (_, _) => Dispatcher.UIThread.Post(ShowQuickSearchWindow);
        menu.Items.Add(quickItem);

        var mainItem = new NativeMenuItem(UiLocalization.T("📚 開啟主程式視窗", "📚 Open Main Window"));
        mainItem.Click += (_, _) => Dispatcher.UIThread.Post(ShowOrCreateMainWindow);
        menu.Items.Add(mainItem);

        menu.Items.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem(UiLocalization.T("❌ 結束 ComicOrganizer", "❌ Exit ComicOrganizer"));
        exitItem.Click += (_, _) => Dispatcher.UIThread.Post(ExitApplicationCompletely);
        menu.Items.Add(exitItem);

        return menu;
    }

    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastTrayClickUtc).TotalMilliseconds <= TrayDoubleClickThresholdMs)
        {
            _lastTrayClickUtc = DateTime.MinValue;
            Dispatcher.UIThread.Post(ShowQuickSearchWindow);
        }
        else
        {
            _lastTrayClickUtc = now;
        }
    }

    private void ShowOrCreateMainWindow()
    {
        if (_desktop == null || _dataContext == null || _isExitingApp)
        {
            return;
        }

        if (_mainWindow == null || _mainWindow.IsClosed || _mainViewModel == null)
        {
            _mainViewModel ??= new MainWindowViewModel(_dataContext, deferStartupLoads: true);
            var win = new MainWindow
            {
                DataContext = _mainViewModel,
                ShouldMinimizeToTrayOnClose = () =>
                    !_isExitingApp
                    && _dataContext != null
                    && (_dataContext.Preferences.EnableTrayResident || _dataContext.Preferences.StartWithWindows)
                    && _dataContext.Preferences.MinimizeToTrayOnClose,
            };
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_mainWindow, win))
                {
                    _mainWindow = null;
                }
            };
            _mainWindow = win;
            _desktop.MainWindow = _mainWindow;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void ShowQuickSearchWindow()
    {
        if (_dataContext == null || _isExitingApp)
        {
            return;
        }

        if (_quickSearchWindow == null || _quickSearchWindow.IsClosed || _quickSearchViewModel == null)
        {
            _quickSearchCoverService ??= new SkiaCoverService(_dataContext.ThumbStore);
            _quickSearchViewModel ??= new QuickSearchViewModel(_dataContext, _quickSearchCoverService);
            var win = new QuickSearchWindow
            {
                DataContext = _quickSearchViewModel,
            };
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_quickSearchWindow, win))
                {
                    _quickSearchWindow = null;
                }
            };
            _quickSearchWindow = win;
        }

        _quickSearchWindow.ShowAndFocusSearch();
    }

    private void ExitApplicationCompletely()
    {
        if (_isExitingApp)
        {
            return;
        }

        _isExitingApp = true;
        RemoveTrayIcon();

        if (_quickSearchWindow != null)
        {
            _quickSearchWindow.ForceCloseForShutdown();
            _quickSearchWindow = null;
        }

        if (_mainWindow != null)
        {
            _mainWindow.ShouldMinimizeToTrayOnClose = null;
            _mainWindow.ForceCloseForShutdown();
            _mainWindow = null;
        }

        _desktop?.Shutdown(0);
    }

    private void CleanupAllResources()
    {
        _isExitingApp = true;
        UiLocalization.LanguageChanged -= OnUiLanguageChanged;
        if (_dataContext != null)
        {
            _dataContext.SettingsChanged -= OnDataContextSettingsChanged;
            _dataContext.OpenGalleryDslRequested -= OnAppOpenGalleryDslRequested;
        }

        RemoveTrayIcon();
        _singleInstance?.Dispose();
        _singleInstance = null;

        _quickSearchViewModel?.Dispose();
        _quickSearchViewModel = null;
        _quickSearchCoverService?.Dispose();
        _quickSearchCoverService = null;

        _mainViewModel?.Dispose();
        _mainViewModel = null;
        _dataContext?.Dispose();
        _dataContext = null;
    }
}
