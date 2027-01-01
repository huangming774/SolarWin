using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using SolarWin.Helpers;
using SolarWin.Services;
using SolarWin.Views;

namespace SolarWin;

/// <summary>
/// Application entry: DI + login gate + tray + deep links + shell navigation.
/// </summary>
public partial class App : Application
{
    private readonly bool _packageSmokeRequested = Environment.GetCommandLineArgs() is [_, "--package-smoke"];
    private readonly IServiceProvider _services;
    private string? _pendingDeepLink;

    public static IServiceProvider Services { get; private set; } = null!;

    public static Window Window { get; private set; } = null!;

    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    public static nint WindowHandle =>
        WinRT.Interop.WindowNative.GetWindowHandle(Window);

    public App()
    {
        InitializeComponent();
        if (!_packageSmokeRequested)
        {
            AppPaths.EnsureDirectories();
        }
        _services = ConfigureServices();
        Services = _services;

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                var logPath = Path.Combine(AppPaths.RootDirectory, "unhandled-exceptions.log");
                File.AppendAllText(
                    logPath,
                    $"[{DateTimeOffset.Now:O}] [UnobservedTaskException]{Environment.NewLine}{e.Exception}{Environment.NewLine}{Environment.NewLine}");
            }
            catch
            {
                // Logging must not replace normal continuation.
            }

            e.SetObserved();
        };

        UnhandledException += (_, e) =>
        {
            // A corrupted UI dispatcher must not be kept alive as a headless tray
            // process. Record the failure, notify best-effort, then let WinUI apply
            // its normal fatal-exception shutdown behavior.
            try
            {
                var logPath = Path.Combine(AppPaths.RootDirectory, "unhandled-exceptions.log");
                var details = e.Exception?.ToString() ?? e.Message ?? "Unknown unhandled exception.";
                File.AppendAllText(
                    logPath,
                    $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}");
            }
            catch
            {
                // Logging must not replace the original failure.
            }

            try
            {
                _services.GetService<ISystemNotificationService>()
                    ?.Show("SolarWin 错误", e.Message ?? "未处理异常");
            }
            catch
            {
                // ignore
            }

            e.Handled = false;
        };
    }

    private static readonly object ShutdownLock = new();
    private static Task? _shutdownTask;

    public static Task ShutdownAsync()
    {
        lock (ShutdownLock) return _shutdownTask ??= ShutdownCoreAsync();
    }

    private static async Task ShutdownCoreAsync()
    {
        // A failed network shutdown must not skip local persistence.
        async Task Step(Func<Task> action)
        {
            try { await action().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Shutdown] {ex}"); }
        }
        try { Services.GetService<IIncomingCallService>()?.Stop(); } catch { }
        try { Services.GetService<IChatMessageNotifier>()?.Stop(); } catch { }
        await Step(() => Services.GetRequiredService<IChatWebSocketService>().DisposeAsync().AsTask());
        await Step(() => Services.GetRequiredService<IRealtimeCallService>().DisconnectAsync());
        await Step(() => ((IAsyncDisposable)Services.GetRequiredService<SolarWin.Data.IChatWritePump>()).DisposeAsync().AsTask());
        await Step(() => ((IAsyncDisposable)Services.GetRequiredService<IMlsClientService>()).DisposeAsync().AsTask());
        await Step(() => Services.GetRequiredService<IMcpBridgeService>().StopAsync());
        try { Services.GetService<ITrayService>()?.Dispose(); } catch { }
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSolarWinServices();
        return services.BuildServiceProvider();
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (_packageSmokeRequested)
        {
            Environment.Exit(await RunPackageSmokeAsync());
            return;
        }

        // Single-instance guard + activation redirect so duplicate launches or protocol deep links
        // reuse the running process instead of fighting over WebView2 profile and MCP loopback port.
        try
        {
            var currentActivation = AppInstance.GetCurrent().GetActivatedEventArgs();
            var mainInstance = AppInstance.FindOrRegisterForKey("SolarWin.MainInstance");
            if (!mainInstance.IsCurrent)
            {
                await mainInstance.RedirectActivationToAsync(currentActivation);
                Environment.Exit(0);
                return;
            }

            mainInstance.Activated += OnMainInstanceActivated;
            if (currentActivation.Kind == ExtendedActivationKind.Protocol
                && currentActivation.Data is Windows.ApplicationModel.Activation.ProtocolActivatedEventArgs protocol
                && protocol.Uri is not null)
            {
                _pendingDeepLink = protocol.Uri.AbsoluteUri;
            }
        }
        catch
        {
            // Older unpackaged hosts may not support AppInstance registration; continue normally.
        }

        try
        {
            var cli = Environment.GetCommandLineArgs();
            for (var i = 1; i < cli.Length; i++)
            {
                if (DeepLinkParser.IsSolarUri(cli[i]))
                {
                    _pendingDeepLink = cli[i];
                    break;
                }
            }
        }
        catch
        {
            // ignore
        }

        var deep = _services.GetRequiredService<IDeepLinkService>();
        deep.DeepLinkReceived += OnDeepLinkReceived;

        Window = new MainWindow();
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        ThemeHelper.ApplyToWindow(Window, ThemeHelper.GetSavedTheme());

        if (Window is MainWindow startingWindow)
        {
            var loading = new Microsoft.UI.Xaml.Controls.StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 16,
            };
            loading.Children.Add(new Microsoft.UI.Xaml.Controls.ProgressRing { IsActive = true, Width = 40, Height = 40 });
            loading.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = "正在恢复登录状态…" });
            startingWindow.GetRootFrame().Content = loading;
        }
        // Show chrome before any profile/MLS network work. Do not expose a second
        // login flow until initialization completes.
        Window.Activate();

        var auth = _services.GetRequiredService<IAuthService>();
        try
        {
            await auth.InitializeAsync().ConfigureAwait(true);
        }
        catch
        {
            // Offline / invalid token — stay logged out or use cache inside Initialize.
        }

        if (Window is MainWindow mainWindow)
        {
            mainWindow.NavigateToStart(auth.IsAuthenticated ? typeof(ShellPage) : typeof(LoginPage));
        }

        if (!string.IsNullOrWhiteSpace(_pendingDeepLink))
        {
            deep.HandleUri(_pendingDeepLink);
            _pendingDeepLink = null;
        }

        // Defer non-critical OS integrations (COM activator, protocol registry, tray, MCP Kestrel)
        // until after the first shell frame is queued so cold start stays fast.
        _ = Task.Run(() =>
        {
            SystemNotificationService.EnsureComActivatorRegistered();
            deep.EnsureProtocolRegistered();
            AppSettings.ProtocolRegisteredOnce = true;
        });

        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                var tray = _services.GetRequiredService<ITrayService>();
                tray.Initialize();
                if (!tray.IsInitialized && tray.LastError is { } err)
                {
                    _services.GetService<IToastService>()?.Warning("托盘图标未能创建：" + err);
                }
            }
            catch (Exception ex)
            {
                _services.GetService<IToastService>()?.Warning("托盘初始化异常：" + ex.Message);
            }
        });

        if (AppSettings.McpEnabled)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _services.GetRequiredService<IMcpBridgeService>().StartAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    DispatcherQueue?.TryEnqueue(() =>
                        _services.GetService<IToastService>()?.Warning("MCP 服务启动失败：" + ex.Message));
                }
            });
        }
    }

    private void OnMainInstanceActivated(object? sender, AppActivationArguments args)
    {
        string? uri = null;
        try
        {
            if (args.Kind == ExtendedActivationKind.Protocol
                && args.Data is Windows.ApplicationModel.Activation.ProtocolActivatedEventArgs protocol
                && protocol.Uri is not null)
            {
                uri = protocol.Uri.AbsoluteUri;
            }
        }
        catch
        {
            // ignore
        }

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (Window is MainWindow mw)
            {
                mw.ShowFromTray();
            }

            if (!string.IsNullOrWhiteSpace(uri))
            {
                _services.GetService<IDeepLinkService>()?.HandleUri(uri);
            }
        });
    }

    private void OnDeepLinkReceived(object? sender, DeepLinkAction action)
    {
        if (Window is MainWindow mw)
        {
            mw.ShowFromTray();
        }

        DispatcherQueue?.TryEnqueue(() => ApplyDeepLink(action));
    }

    private void ApplyDeepLink(DeepLinkAction action)
    {
        if (Window is not MainWindow main)
        {
            return;
        }

        var frame = main.GetRootFrame();
        var auth = _services.GetRequiredService<IAuthService>();
        var toast = _services.GetRequiredService<IToastService>();

        switch (action.Kind)
        {
            case DeepLinkKind.Login:
                frame.Navigate(typeof(LoginPage));
                break;
            case DeepLinkKind.Settings:
                if (auth.IsAuthenticated)
                {
                    if (frame.Content is not ShellPage)
                    {
                        frame.Navigate(typeof(ShellPage));
                    }

                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (frame.Content is ShellPage shell)
                        {
                            shell.NavigateToSettings();
                        }
                    });
                }
                else
                {
                    frame.Navigate(typeof(LoginPage));
                }

                break;
            case DeepLinkKind.UserProfile when !string.IsNullOrWhiteSpace(action.Value):
                if (!auth.IsAuthenticated)
                {
                    frame.Navigate(typeof(LoginPage));
                    toast.Show("请先登录后再打开用户主页。");
                    break;
                }

                frame.Navigate(typeof(ShellPage));
                toast.Show($"深度链接：用户 @{action.Value}");
                // Navigate into shell content if possible after a tick
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        if (frame.Content is ShellPage shell)
                        {
                            shell.NavigateToUserProfile(action.Value!);
                        }
                    }
                    catch
                    {
                        // Shell helper optional
                    }
                });
                break;
            case DeepLinkKind.ChatRoom when !string.IsNullOrWhiteSpace(action.Value):
                if (!auth.IsAuthenticated)
                {
                    frame.Navigate(typeof(LoginPage));
                    toast.Show("请先登录后再打开聊天。");
                    break;
                }

                frame.Navigate(typeof(ShellPage));
                if (Guid.TryParse(action.Value, out var roomId))
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        try
                        {
                            if (frame.Content is ShellPage shell)
                            {
                                shell.NavigateToChatRoom(roomId);
                            }
                        }
                        catch
                        {
                            toast.Show($"聊天房间：{action.Value}");
                        }
                    });
                }
                else
                {
                    toast.Show($"聊天链接：{action.Value}");
                }

                break;
            case DeepLinkKind.Post when !string.IsNullOrWhiteSpace(action.Value):
                if (!auth.IsAuthenticated)
                {
                    frame.Navigate(typeof(LoginPage));
                    toast.Show("请先登录后再查看帖子。");
                    break;
                }

                if (frame.Content is not ShellPage)
                {
                    frame.Navigate(typeof(ShellPage));
                }

                if (Guid.TryParse(action.Value, out var postId))
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (frame.Content is ShellPage shell)
                        {
                            _ = shell.NavigateToPostByIdAsync(postId);
                        }
                    });
                }
                else
                {
                    toast.Show($"无效的帖子链接：{action.Value}");
                }

                break;
            case DeepLinkKind.QrLogin:
                // QR payload is for phone to scan desktop QR — if we receive as client, show login QR page.
                frame.Navigate(typeof(LoginPage));
                toast.Show("收到扫码登录链接。请在登录页使用「扫码登录」生成二维码供手机扫描。");
                break;
            default:
                if (!string.IsNullOrWhiteSpace(action.RawUri))
                {
                    toast.Show($"已接收链接：{action.RawUri}");
                }

                break;
        }
    }
}
