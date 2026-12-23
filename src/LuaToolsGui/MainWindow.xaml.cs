using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using LuaToolsGui.Services.Downloads;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;
using LuaToolsGui.Views;

namespace LuaToolsGui;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly SettingsService _settings;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _reallyExiting; // true once the user picks tray "Exit". Lets the close go through

    public MainWindow(MainViewModel viewModel, IServiceProvider services, SettingsService settings)
    {
        _settings = settings;
        InitializeComponent();
        DataContext = viewModel;

        // NavigationView resolves page instances (DownloadView/SettingsView) from DI.
        RootNavigation.SetServiceProvider(services);

        InitializeTrayIcon();
        Closing += OnWindowClosing;
        MonitorSteam(services);
        _downloads = services.GetRequiredService<DownloadQueue>();
        MonitorPlugins(services.GetRequiredService<SteamService>());

        Loaded += async (_, _) =>
        {
            RootNavigation.Navigate(typeof(HomeView));
            try { await viewModel.InitializeAsync(); }
            catch { /* auth restore failed (e.g. offline). UI still loads as guest */ }
        };
    }

    // Start in the constructor: tray-only launches never raise Loaded.
    private void MonitorSteam(IServiceProvider services)
    {
        var session = new SteamSession();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Check(object? sender, EventArgs args)
        {
            bool? running;
            try { running = SteamService.IsSteamRunning(); }
            catch { running = null; }
            bool busy = session.SeenSteam && running == false &&
                (services.GetRequiredService<DownloadQueue>().Items.Any(x => x.IsRunning)
                || services.GetRequiredService<OnboardingViewModel>().IsBusy
                || services.GetRequiredService<ModeViewModel>().IsBusy
                || services.GetRequiredService<PluginViewModel>().IsBusy);
            int? seconds = session.Observe(running, Environment.TickCount64, busy);
            if (seconds == null && ExitNotice.Visibility == Visibility.Collapsed) return;
            ExitNotice.Visibility = seconds is null ? Visibility.Collapsed : Visibility.Visible;
            ExitNotice.Text = seconds is null ? "" :
                $"Steam sudah keluar. LuaTools akan menutup dalam {seconds} detik. File tetap tersimpan.";
            if (seconds != 0) return;
            timer.Stop();
            ExitApp(); // bypass MinimizeToTray and session tray lock without killing processes
        }
        Closed += (_, _) => timer.Stop();
        timer.Tick += Check;
        timer.Start();
        Check(null, EventArgs.Empty);
    }

    private bool _editing;
    private bool _relockAttempted;
    private bool _locked;
    private bool _lockBusy;
    private int _generation;
    private System.IO.FileStream? _profileHandle;
    private Action? _refresh;
    private SteamService? _steam;
    private DownloadQueue? _downloads;

    private void RenderLock(LocalProtection.Mode? mode, bool steamOpen)
    {
        _locked = mode == LocalProtection.Mode.Locked;
        LockLabel.Text = mode switch
        {
            LocalProtection.Mode.Locked => "Lua dan konfigurasi terkunci" + (steamOpen ? " • Keluar dari Steam untuk mengubah" : ""),
            LocalProtection.Mode.Open => "Kunci terbuka • Selesaikan perubahan sebelum membuka Steam",
            LocalProtection.Mode.Partial => "Kunci belum lengkap • Periksa sebelum membuka Steam",
            _ => "Status kunci tidak tersedia • Periksa folder Steam"
        };
        LockToggle.Content = _locked ? "Buka kunci" : "Periksa & kunci";
        LockToggle.IsEnabled = !_lockBusy && mode != null && (!_locked || !steamOpen);
        if (!_locked) ReleaseProfile();
    }

    private void ReleaseProfile()
    {
        _profileHandle?.Dispose();
        _profileHandle = null;
    }

    private void ToggleLock(object sender, RoutedEventArgs args)
    {
        if (_lockBusy || !LocalProtection.Applies(_steam?.EffectivePath)) return;
        if (_downloads?.Items.Any(x => x.IsRunning) == true)
        {
            MessageBox.Show("Tunggu unduhan selesai sebelum mengubah kunci.", "Personal Guard");
            return;
        }
        bool next = !_locked;
        if (!next && MessageBox.Show("Buka izin tulis Lua dan konfigurasi untuk sementara? Biarkan Steam tertutup. Setelah selesai menambah atau memperbarui game, pilih Periksa & kunci.",
            "Personal Guard", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        ChangeLock(next);
    }

    private bool ChangeLock(bool next)
    {
        _lockBusy = true;
        LockToggle.IsEnabled = false;
        _generation++;
        try
        {
            ReleaseProfile();
            LocalProtection.Set(LocalProtection.Home, next, SteamService.IsSteamRunning);
            _editing = !next;
            _relockAttempted = false;
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show("Kunci tidak dapat diubah. Jangan buka Steam sebelum diperiksa.\n" + e.Message,
                "Personal Guard", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            _lockBusy = false;
            try { RenderLock(LocalProtection.Status(LocalProtection.Home), SteamService.IsSteamRunning()); }
            catch { RenderLock(null, true); }
            _refresh?.Invoke();
        }
    }

    private void MonitorPlugins(SteamService steam)
    {
        _steam = steam;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        bool busy = false, closed = false, pending = false;
        async void Check(object? sender, EventArgs args)
        {
            if (closed) return;
            if (busy || _lockBusy) { pending = true; return; }
            busy = true;
            try
            {
                bool running = true;
                try { running = SteamService.IsSteamRunning(); } catch { }
                if (_editing && running && !_relockAttempted)
                {
                    _relockAttempted = true;
                    ChangeLock(true);
                }
                int version = _generation;
                bool local = LocalProtection.Applies(steam.EffectivePath);
                LockBar.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
                LocalProtection.Mode? mode = null;
                if (local)
                {
                    try { mode = await Task.Run(() => LocalProtection.Status(LocalProtection.Home)); }
                    catch { }
                    if (closed || version != _generation) return;
                    RenderLock(mode, running);
                    if (_locked && _profileHandle == null)
                    {
                        try { _profileHandle = System.IO.File.OpenRead(System.IO.Path.Combine(LocalProtection.Home, LocalProtection.Config)); }
                        catch { }
                    }
                }
                else ReleaseProfile();
                var result = await Task.Run(steam.InspectSecurity);
                if (closed || version != _generation) return;
                string message = result.Summary;
                if (local && _locked && _profileHandle != null && !result.Blocked &&
                    !LocalProtection.MatchesReviewedConfig(_profileHandle))
                    message = "Isi opensteamtool.toml berubah dari salinan yang diperiksa. " + message;
                if (local && _locked && _profileHandle == null)
                    message = "Kunci tambahan untuk konfigurasi tidak tersedia. " + message;
                if (SecurityWarning.Text == message) return;
                SecurityWarning.Text = message;
                SecurityBanner.Background = new System.Windows.Media.SolidColorBrush(
                    result.Blocked ? System.Windows.Media.Color.FromRgb(134, 45, 18)
                                   : System.Windows.Media.Color.FromRgb(104, 74, 12));
                SecurityBanner.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (message.Length > 0 && !IsVisible)
                    _trayIcon?.ShowBalloonTip(8000, "LuaTools Personal Guard", message, System.Windows.Forms.ToolTipIcon.Warning);
            }
            catch (Exception)
            {
                RenderLock(null, true);
                SecurityWarning.Text = "Pemeriksaan gagal. Periksa folder Steam.";
                SecurityBanner.Visibility = Visibility.Visible;
            }
            finally
            {
                busy = false;
                if (pending && !closed) { pending = false; _ = Dispatcher.InvokeAsync(() => Check(null, EventArgs.Empty)); }
            }
        }
        _refresh = () => Check(null, EventArgs.Empty);
        timer.Tick += Check;
        Closed += (_, _) => { closed = true; timer.Stop(); ReleaseProfile(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) Check(null, EventArgs.Empty); };
        timer.Start();
        Check(null, EventArgs.Empty);
    }


    // ── System tray ─────────────────────────────────────────────────
    private void InitializeTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon { Text = "LuaTools", Visible = false };
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/icon.ico"))?.Stream;
            if (stream is not null) _trayIcon.Icon = new System.Drawing.Icon(stream);
        }
        catch { /* fall back to no icon. Tray menu still works */ }

        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(LuaToolsGui.Resources.Strings.Tray_Open, null, (_, _) => RestoreFromTray());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(LuaToolsGui.Resources.Strings.Tray_Exit, null, (_, _) => ExitApp());
        _trayIcon.ContextMenuStrip = menu;
    }

    /// <summary>Clicking the window's close (X) button hides to the tray instead of quitting, when the
    /// MinimizeToTray setting is on OR the app was launched with --tray-locked (the loader passes this to
    /// keep the backend alive. Session-only, doesn't touch the saved setting). Either way, only the tray
    /// "Exit" item (which sets _reallyExiting) actually closes the app.</summary>
    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyExiting && (_settings.MinimizeToTray || Program.SessionTrayLock))
        {
            e.Cancel = true;
            Hide();
            if (_trayIcon is not null) _trayIcon.Visible = true;
            return;
        }
        if (_editing && !ChangeLock(true))
        {
            if (MessageBox.Show("Kunci masih terbuka. Tetap keluar dari LuaTools? Jangan jalankan Steam sebelum masalah diperbaiki.",
                "Personal Guard", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                _reallyExiting = false;
                RestoreFromTray();
                return;
            }
        }
        ReleaseProfile();
        _trayIcon?.Dispose();

        // ShutdownMode is OnExplicitShutdown (a silent/--minimized launch never shows a window, so
        // OnLastWindowClose would otherwise tear the app down before it does anything), so a real
        // window close has to ask for shutdown itself instead of relying on the window count.
        Application.Current.Shutdown();
    }

    /// <summary>Quit for real from the tray "Exit" item (bypasses close-to-tray).</summary>
    private void ExitApp()
    {
        _reallyExiting = true;
        if (_trayIcon is not null) _trayIcon.Visible = false;
        Close();
    }

    /// <summary>Bring the window back from the tray (tray double-click, "Open" menu, or Minimize-to-tray
    /// being turned off in Settings).</summary>
    public void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        if (_trayIcon is not null) _trayIcon.Visible = false;

        // Activate() alone often loses to Windows' foreground rules when the request comes from another
        // process (a relaunch). Bouncing Topmost reliably pulls the window to the front.
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>Launch tray-only for a headless install (luatools://install/silent/&lt;id&gt;): show the tray
    /// icon but never surface the window. The app sits in the background and reports via a balloon tip.</summary>
    public void StartSilent()
    {
        if (_trayIcon is not null) _trayIcon.Visible = true;
    }

    /// <summary>Pop a Windows balloon from the tray icon. Reports a silent install's outcome.</summary>
    public void ShowInstallNotification(string message, bool error)
    {
        if (_trayIcon is null) return;
        _trayIcon.Visible = true;
        _trayIcon.ShowBalloonTip(
            5000,
            "LuaTools",
            message,
            error ? System.Windows.Forms.ToolTipIcon.Error : System.Windows.Forms.ToolTipIcon.Info);
    }

    /// <summary>Switch to the Add page (used by the Manage page's "Update" action).</summary>
    public void NavigateToAdd() => RootNavigation.Navigate(typeof(DownloadView));

    /// <summary>Switch to Downloads (used when an item needs the user to resolve something).</summary>
    public void NavigateToDownloads() => RootNavigation.Navigate(typeof(DownloadsView));

    /// <summary>Switch to Manage (used by Home's "recently added" cards). Caller opens the detail.</summary>
    public void NavigateToManage() => RootNavigation.Navigate(typeof(ManageView));

    /// <summary>Switch to Builds (used by the Manage flyout's "Manage Build"). Caller selects the game.</summary>
    public void NavigateToBuilds() => RootNavigation.Navigate(typeof(BuildsView));

    /// <summary>Switch to Settings (used when a guest hits a protected action).</summary>
    public void NavigateToSettings() => RootNavigation.Navigate(typeof(SettingsView));

    /// <summary>Switch to Fixes (used by the protocol handler to open a specific game's fixes).</summary>
    public void NavigateToFixes() => RootNavigation.Navigate(typeof(FixesView));

    /// <summary>Switch to Plugin (used by Home's "Plugin Status" tile).</summary>
    public void NavigateToPlugin() => RootNavigation.Navigate(typeof(PluginView));

    /// <summary>Switch to Mode (used by Home's mode status row).</summary>
    public void NavigateToMode() => RootNavigation.Navigate(typeof(ModeView));

    // "Restart Steam" is an action, not a page: run the command, don't leave it selected.
    private void RestartSteam_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.RestartSteamCommand.Execute(null);
    }
}
