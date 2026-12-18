using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Jolish.Core;
using Jolish.Desktop.UI;
using Jolish.Api;
using Jolish.Services;

namespace Jolish.Desktop;

public partial class App : Application
{
    private TrayIcon? _tray;
    private ReviewSync? _sync;
    private GlobalInput? _input;
    private PopupWindow? _popup;
    private bool _readingSelection;
    private bool _paused;
    private ApiServer? _apiServer;
    private string? _apiServerKey;
    private NativeMenuItem? _apiServerItem;
    private int _apiServerRequests;

    /// <summary>Credits used by API server requests since Jolish started (shown in the tray menu).</summary>
    internal UsageMeter ApiServerUsage { get; } = new();

    /// <summary>Set by Program when another instance holds the single-instance mutex.</summary>
    internal static bool AlreadyRunning { get; set; }
    internal static new App Current => (App)Application.Current!;

    internal AppSettings Settings { get; set; } = new();
    internal CopilotService Copilot { get; } = new();
    internal ReviewStore Review { get; set; } = new(AppPaths.DefaultReviewDir);

    internal bool IsPaused => _paused;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Grayscale text antialiasing (no color fringes). TextOptions is not an AvaloniaProperty, so a style can't set it;
        // set it per window and let it inherit down the tree.
        Control.LoadedEvent.AddClassHandler<Window>((window, _) => TextOptions.SetTextRenderingMode(window, TextRenderingMode.Antialias));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (AlreadyRunning)
        {
            ApplyTheme(AppSettings.Load().Theme);
            Toast.Show($"Jolish is already running (see the {(OperatingSystem.IsMacOS() ? "menu bar" : "tray")}).");
            DispatcherTimer.RunOnce(Shutdown, TimeSpan.FromSeconds(4.5));
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (_, _) => OnExit();
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Log.Error("Unhandled UI exception", e.Exception);
                Toast.Show(e.Exception.Message, isError: true);
                e.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error("Unobserved task exception", e.Exception);
                e.SetObserved();
            };

            Settings = AppSettings.Load();
            if (string.IsNullOrEmpty(Settings.ApiServerKey))
            {
                Settings.ApiServerKey = ApiServerDefaults.NewKey();
                Settings.Save();
            }

            ApplyTheme(Settings.Theme);
            Review = new ReviewStore(Settings.ReviewDirectory);
            CreateTray();
            StartGlobalInput();
            ApiServerUsage.Changed += () => Dispatcher.UIThread.Post(UpdateApiServerItem);
            ApplyApiServer();

            // Re-render on startup so the markdown picks up layout changes from app updates.
            _ = Review.RenderAsync(DateTimeOffset.Now);

            // Auto commit + push when the review book lives in a git repo (the private jolish-data repo).
            _sync = new ReviewSync(message => Toast.Show(message, isError: true));
            ReviewStore.Changed += () => _sync.Schedule(Review.Directory);

            _ = ConnectAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnExit()
    {
        _sync?.Flush(TimeSpan.FromSeconds(15));
        _sync?.Dispose();
        _apiServer?.Dispose();
        _input?.Dispose();
        _tray?.Dispose();
        try
        {
            Copilot.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            Log.Error("Copilot shutdown failed", ex);
        }
    }

    internal void Shutdown() => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    internal static void ApplyTheme(AppTheme theme) =>
        Current.RequestedThemeVariant = theme switch
        {
            AppTheme.Light => ThemeVariant.Light,
            AppTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default, // follows the OS setting, live
        };

    private void CreateTray()
    {
        var pause = new NativeMenuItem("Pause hotkeys") { ToggleType = MenuItemToggleType.CheckBox };
        pause.Click += (_, _) =>
        {
            _paused = !_paused;
            pause.IsChecked = _paused;
            if (_input is not null)
            {
                _input.Paused = _paused;
            }
            SetStatus(_paused ? "Paused" : ReadyStatus);
        };

        _apiServerItem = Item("API Server", OpenSettings);
        var menu = new NativeMenu
        {
            Item("Ask…", OpenAsk),
            Item("Review…", OpenReview),
            Item("Open review.md", OpenReviewMarkdown),
            Item("Settings…", OpenSettings),
            pause,
            _apiServerItem,
            Item("Reconnect to Copilot", () => _ = ConnectAsync()),
            Item("Copy sign-in command", CopySignInCommand),
            new NativeMenuItemSeparator(),
            Item("Exit", Shutdown),
        };

        // A multi-size .ico for the Windows tray; macOS menu-bar icons need a bitmap format.
        var iconUri = new Uri(OperatingSystem.IsWindows() ? "avares://Jolish.Desktop/Assets/jolish.ico" : "avares://Jolish.Desktop/Assets/cat.png");
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(iconUri)),
            ToolTipText = "Jolish",
            Menu = menu,
            IsVisible = true,
        };
        TrayIcon.SetIcons(this, [_tray]);

        static NativeMenuItem Item(string header, Action action)
        {
            var item = new NativeMenuItem(header);
            item.Click += (_, _) => action();
            return item;
        }
    }

    private string ReadyStatus => $"Ready · {Settings.Hotkey} translate · {Settings.AskHotkey} ask";

    internal void SetStatus(string status)
    {
        if (_tray is not null)
        {
            _tray.ToolTipText = $"Jolish · {status}";
        }
    }

    private async Task ConnectAsync()
    {
        SetStatus("Connecting to Copilot…");
        try
        {
            await Copilot.ConnectAsync();
            SetStatus(_paused ? "Paused" : ReadyStatus);
        }
        catch (Exception ex)
        {
            Log.Error("Copilot connect failed", ex);
            SetStatus("Not connected to Copilot");
            Toast.Show(CopilotService.Describe(ex), isError: true);
        }
    }

    private async void CopySignInCommand()
    {
        var owner = Windows().FirstOrDefault();
        var clipboard = owner is null ? null : TopLevel.GetTopLevel(owner)?.Clipboard;
        if (clipboard is null)
        {
            // No window to reach the clipboard through; open Ask (a window) briefly is overkill — show the command instead.
            Toast.Show($"Run this in a terminal, then click \"Reconnect to Copilot\":\n{CopilotService.LoginCommand}");
            return;
        }

        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, CopilotService.LoginCommand);
        Toast.Show("Sign-in command copied. Run it in a terminal, then click \"Reconnect to Copilot\".");
    }

    internal void ApplySettings(AppSettings updated)
    {
        var directoryChanged = !string.Equals(updated.ReviewDirectory, Settings.ReviewDirectory, StringComparison.OrdinalIgnoreCase);
        Settings = updated;
        Settings.Save();
        StartupRegistration.Apply(Settings.StartWithWindows);
        ApplyTheme(Settings.Theme);
        ApplyHotkeys();
        if (directoryChanged)
        {
            Review = new ReviewStore(Settings.ReviewDirectory);
            _ = Review.RenderAsync(DateTimeOffset.Now);
        }

        ApplyApiServer();

        if (Copilot.IsConnected)
        {
            SetStatus(_paused ? "Paused" : ReadyStatus);
        }
    }

    /// <summary>Starts, restarts (port, key or concurrency changed) or stops the API server to match the settings.</summary>
    private void ApplyApiServer()
    {
        var s = Settings;
        var unchanged = _apiServer is not null && s.ApiServerEnabled && _apiServer.Port == s.ApiServerPort
            && _apiServer.Concurrency == s.ApiServerConcurrency && _apiServerKey == s.ApiServerKey;
        if (!unchanged)
        {
            _apiServer?.Dispose();
            _apiServer = null;
            if (s.ApiServerEnabled && !string.IsNullOrEmpty(s.ApiServerKey))
            {
                var server = new ApiServer(s.ApiServerPort, s.ApiServerKey, s.ApiServerConcurrency, () => Settings.ApiServerModel ?? "copilot", CompleteApiAsync);
                try
                {
                    server.Start();
                    _apiServer = server;
                    _apiServerKey = s.ApiServerKey;
                }
                catch (Exception ex)
                {
                    server.Dispose();
                    Log.Error("Starting the API server failed", ex);
                    Toast.Show($"The API server couldn't use port {s.ApiServerPort} ({ex.Message}). Pick another port in Settings.", isError: true);
                }
            }
        }

        UpdateApiServerItem();
    }

    private Task<string> CompleteApiAsync(ChatPrompt prompt, Action<string>? onDelta, CancellationToken ct)
    {
        Interlocked.Increment(ref _apiServerRequests);
        Dispatcher.UIThread.Post(UpdateApiServerItem);
        return Copilot.CompleteAsync(Settings.ApiServerModel, prompt.System, prompt.Prompt, onDelta, ApiServerUsage, ct);
    }

    private void UpdateApiServerItem()
    {
        if (_apiServerItem is null)
        {
            return;
        }

        var requests = Volatile.Read(ref _apiServerRequests);
        _apiServerItem.Header = _apiServer is not null
            ? $"API Server · {requests} request{(requests == 1 ? "" : "s")} · {UsageMeter.Format(ApiServerUsage.Credits, ApiServerUsage.Incomplete)}"
            : Settings.ApiServerEnabled ? "API Server · not running (see Settings)" : "API Server · off";
    }

    private void StartGlobalInput()
    {
        _input = new GlobalInput();
        _input.Pressed += OnHotkeyPressed;
        ApplyHotkeys();
        _input.Start(ex =>
        {
            Log.Error("Starting the global hook failed", ex);
            Toast.Show(OperatingSystem.IsMacOS()
                ? "Hotkeys need permission: System Settings → Privacy & Security → Accessibility (and Input Monitoring), allow Jolish, then restart it."
                : $"Hotkeys are unavailable: {ex.Message}", isError: true);
        });
    }

    private void ApplyHotkeys()
    {
        if (_input is null)
        {
            return;
        }

        foreach (var (action, text) in new[] { (HotkeyAction.Translate, Settings.Hotkey), (HotkeyAction.Ask, Settings.AskHotkey) })
        {
            if (!Hotkey.TryParse(text, out var hotkey) || !_input.TrySetHotkey(action, hotkey))
            {
                Toast.Show($"Invalid hotkey: {text}. Pick a different one in Settings.", isError: true);
            }
        }
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        if (action == HotkeyAction.Ask)
        {
            OpenAsk();
        }
        else
        {
            _ = TranslateSelectionAsync();
        }
    }

    private async Task TranslateSelectionAsync()
    {
        if (_readingSelection || _input is null)
        {
            return;
        }

        _readingSelection = true;
        try
        {
            var text = (await SelectionReader.ReadAsync(_input))?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                Toast.Show($"No selected text found. Select some text first, then press {Settings.Hotkey}.");
                return;
            }

            if (_popup is { IsPinned: false })
            {
                _popup.Close();
            }

            var popup = new PopupWindow(text);
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_popup, popup))
                {
                    _popup = null;
                }
            };
            _popup = popup;
            popup.ShowNear(_input.MousePosition);
        }
        catch (Exception ex)
        {
            Log.Error("Hotkey handling failed", ex);
            Toast.Show(ex.Message, isError: true);
        }
        finally
        {
            _readingSelection = false;
        }
    }

    internal void OpenAsk() => ShowSingle<AskWindow>().FocusInput();

    internal void OpenSettings() => ShowSingle<SettingsWindow>();

    internal void OpenReview() => ShowSingle<ReviewWindow>();

    internal void OpenReviewMarkdown()
    {
        try
        {
            if (!File.Exists(Review.MarkdownFile))
            {
                Directory.CreateDirectory(Review.Directory);
                File.WriteAllText(Review.MarkdownFile, ReviewMarkdown.Render([], DateTimeOffset.Now));
            }

            Process.Start(new ProcessStartInfo(Review.MarkdownFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Open review.md failed", ex);
            Toast.Show($"Could not open review.md: {ex.Message}", isError: true);
        }
    }

    internal static IEnumerable<Window> Windows() =>
        (Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];

    /// <summary>Brings the existing window of this type to the front, or opens one.</summary>
    private static T ShowSingle<T>() where T : Window, new()
    {
        var window = Windows().OfType<T>().FirstOrDefault();
        if (window is null)
        {
            window = new T();
            window.Show();
        }
        else if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        return window;
    }
}
