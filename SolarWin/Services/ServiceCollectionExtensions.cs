using Microsoft.Extensions.DependencyInjection;
using System.Net;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Repositories;
using SolarWin.ViewModels;

namespace SolarWin.Services;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSolarWinServices(this IServiceCollection services)
    {
        // Local SQLite (per-account) + Phase 2 write pump + Phase 3 local reads.
        services.AddSingleton<IAccountDbContextFactory, AccountDbContextFactory>();
        services.AddSingleton<IChatWritePump, ChatWritePump>();
        services.AddSingleton<IChatLocalStore, ChatLocalStore>();
        services.AddSingleton<IChatSearchRepository, ChatSearchRepository>();
        services.AddSingleton<IChatSearchService, ChatSearchService>();
        services.AddSingleton<IRoomLocalStore, RoomLocalStore>();
        services.AddSingleton<IDbConnectionFactory, SqliteConnectionFactory>();
        services.AddSingleton<IChatAnalyticsRepository, ChatAnalyticsRepository>();
        services.AddSingleton<ITextTokenizer, LocalTextTokenizer>();
        services.AddSingleton<IWordCloudLayoutService, WordCloudLayoutService>();
        services.AddSingleton<IChatAnalyticsService, ChatAnalyticsService>();

        services.AddSingleton<AuthSessionGate>();
        services.AddSingleton<ITokenStorage, PasswordVaultTokenStorage>();
        services.AddSingleton<IMlsDeviceIdProvider, PersistentMlsDeviceIdProvider>();
        services.AddSingleton<IMlsSecureStore, MlsSecureStore>();
        services.AddSingleton<IMlsClientService, MlsClientService>();
        services.AddSingleton<IAccountSessionService, AccountSessionService>();
        services.AddSingleton<ISystemNotificationService, SystemNotificationService>();
        services.AddSingleton<ITrayService, TrayService>();
        services.AddSingleton<IMcpBridgeService, McpBridgeService>();
        services.AddSingleton<ILuckinMcpService, LuckinMcpService>();
        services.AddSingleton<IDeepLinkService, DeepLinkService>();

        services.AddSingleton<Http3ProtocolPolicy>();

        static IHttpClientBuilder ConfigureHttp3Transport(IHttpClientBuilder builder, bool allowAutoRedirect = true) =>
            builder
                .SetHandlerLifetime(HttpClientTransportDefaults.HandlerLifetime)
                .AddHttpMessageHandler(sp => new Http3NegotiationHandler(sp.GetRequiredService<Http3ProtocolPolicy>()))
                .ConfigurePrimaryHttpMessageHandler(() => HttpClientTransportDefaults.CreateSocketsHandler(allowAutoRedirect));

        // Named HttpClient used by SolarApiClient via IHttpClientFactory (safe for Singleton).
        // BaseAddress / User-Agent match Node 3 requirements.
        ConfigureHttp3Transport(services.AddHttpClient(SolarApiClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(SolarApiClient.BaseUrl.TrimEnd('/') + "/");
            // Allow larger Drive uploads/downloads.
            client.Timeout = TimeSpan.FromMinutes(10);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1");
        }));

        // Dedicated image client: fast connect/response timeout so a stalled CDN or proxy
        // never holds DysonFileImageLoader concurrency slots for 10 minutes.
        ConfigureHttp3Transport(services.AddHttpClient(DysonFileImageLoader.ImageHttpClientName, client =>
        {
            client.BaseAddress = new Uri(SolarApiClient.BaseUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(20);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("image/*");
            client.DefaultRequestHeaders.Accept.ParseAdd("*/*;q=0.8");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1");
        }));

        ConfigureHttp3Transport(services.AddHttpClient(AuthService.AnonymousHttpClientName, client =>
        {
            client.BaseAddress = new Uri(SolarApiClient.BaseUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(30);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1");
        }));

        // Open-Meteo + IP geo (no API key)
        ConfigureHttp3Transport(services.AddHttpClient(WeatherService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1");
        }));

        // User-configured OpenAI-compatible AI endpoint (dynamic base URL; long timeout for stream + 1M context)
        ConfigureHttp3Transport(services.AddHttpClient(AiChatService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(30);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1");
        }));

        ConfigureHttp3Transport(services.AddHttpClient(LinkPreviewService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolarWin/1.1 LinkPreview");
        }), allowAutoRedirect: false);

        // GitHub Releases update check (anonymous public API, short timeout)
        ConfigureHttp3Transport(services.AddHttpClient(GitHubUpdateService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            HttpClientTransportDefaults.ConfigureClientVersion(client);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"SolarWin/{AppVersionHelper.ResolveCurrentVersion()}");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }));

        services.AddSingleton<IGitHubUpdateService, GitHubUpdateService>();
        services.AddSingleton<IIntroService, IntroService>();

        services.AddSingleton<IAiChatService, AiChatService>();
        services.AddSingleton<IPostTranslationService>(provider => new PostTranslationService(
            provider.GetRequiredService<IAiChatService>(),
            () => new PostTranslationConfig(
                AppSettings.AiApiUrl,
                AppSettings.AiApiKey,
                AppSettings.AiModelName)));
        // Read-only local chat tools + the tool-calling loop. The executor re-checks the privacy
        // switch itself, so a closed switch can never reach the local database.
        services.AddSingleton<IAiToolExecutor>(provider => new AiLocalChatTools(
            provider.GetRequiredService<IRoomLocalStore>(),
            provider.GetRequiredService<IChatLocalStore>(),
            provider.GetRequiredService<IChatSearchService>(),
            () => AppSettings.AiAllowLocalChatAccess
                  && provider.GetRequiredService<IAuthService>().IsAuthenticated,
            () => provider.GetRequiredService<IAuthService>().CurrentAccount?.Id));
        services.AddSingleton<AiToolOrchestrator>();
        services.AddSingleton<ISolarApiClient, SolarApiClient>();
        services.AddSingleton<IStickerResolverService, StickerResolverService>();
        services.AddSingleton<IAuthService, AuthService>();
        services.AddSingleton<ICaptchaService, CaptchaService>();
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<IWeatherService, WeatherService>();
        services.AddSingleton<IVoiceRecorderService, VoiceRecorderService>();
        // LiveKit media for room realtime calls (voice / video)
        services.AddSingleton<IRealtimeCallService, LiveKitRealtimeCallService>();
        services.AddSingleton<IIncomingCallService, IncomingCallService>();
        services.AddSingleton<IChatWebSocketService>(provider =>
        {
            var socket = new ChatWebSocketService(provider.GetRequiredService<ITokenStorage>());
            var cache = provider.GetRequiredService<IChatDataCache>();
            socket.OrderedPacketReceived += async (packet, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (packet.TryGetRetraction(out var roomId, out var targetId, out var deletionTime)
                    && roomId != Guid.Empty)
                {
                    await cache.RetractRoomMessageAsync(roomId, targetId, deletionTime).ConfigureAwait(false);
                }
            };
            return socket;
        });
        services.AddSingleton<IChatMessageNotifier, ChatMessageNotifier>();
        services.AddSingleton<IChatRoomNotifyLevelStore, ChatRoomNotifyLevelStore>();
        // Messager API response cache (rooms / messages / members) — process-wide
        services.AddSingleton<IChatDataCache, ChatDataCache>();
        services.AddSingleton(provider => new MediaSession(
            provider.GetRequiredService<AuthSessionGate>(),
            provider.GetRequiredService<ITokenStorage>(),
            () => provider.GetRequiredService<IAuthService>().CurrentAccount?.Id,
            () => provider.GetRequiredService<IAccountSessionService>().ActiveAccountId));
        services.AddSingleton<DysonFileImageLoader>();
        services.AddSingleton<VideoMediaCache>();
        services.AddSingleton<LinkPreviewService>();
        services.AddSingleton<MainViewModel>();

        services.AddTransient<LoginViewModel>();
        services.AddTransient<RegisterViewModel>();
        services.AddTransient<RecoverViewModel>();
        services.AddTransient<HomeViewModel>();
        // Chat list UI keeps room items across navigations; data lives in IChatDataCache
        services.AddSingleton<ChatViewModel>();
        services.AddTransient<ChatDetailViewModel>();
        services.AddTransient<ChatDataCenterViewModel>();
        services.AddTransient<FilesViewModel>();
        services.AddTransient<NotificationsViewModel>();
        services.AddTransient<StellarProgramViewModel>();
        services.AddTransient<WalletViewModel>();
        // 点餐状态跨导航保留：菜单/购物车/订单号；绑定当前账号以隔离瑞幸令牌与购物车会话。
        services.AddSingleton(sp =>
        {
            var auth = sp.GetRequiredService<IAuthService>();
            var order = ActivatorUtilities.CreateInstance<OrderViewModel>(sp);
            order.BindAccount(auth.CurrentAccount?.Id);
            auth.AuthenticationStateChanged += (_, _) => order.BindAccount(auth.CurrentAccount?.Id);
            return order;
        });
        // Posts feed keeps in-memory cache across navigations (detail page returns must not reload)
        services.AddSingleton<PostsViewModel>();
        services.AddTransient<PostDetailViewModel>();
        services.AddSingleton(sp =>
        {
            var auth = sp.GetRequiredService<IAuthService>();
            var weather = new WeatherViewModel(sp.GetRequiredService<IWeatherService>());
            weather.BindAccount(auth.CurrentAccount?.Id);
            auth.AuthenticationStateChanged += (_, _) => weather.BindAccount(auth.CurrentAccount?.Id);
            return weather;
        });
        // AI chat keeps history across navigations, scoped per active account
        services.AddSingleton(sp =>
        {
            var auth = sp.GetRequiredService<IAuthService>();
            var ai = ActivatorUtilities.CreateInstance<AiViewModel>(sp);
            ai.BindAccount(auth.CurrentAccount?.Id);
            auth.AuthenticationStateChanged += (_, _) => ai.BindAccount(auth.CurrentAccount?.Id);
            return ai;
        });
        services.AddTransient<ProfileViewModel>();
        services.AddTransient<UserProfileViewModel>();
        services.AddTransient<RealmDetailViewModel>();
        services.AddTransient<SphereExploreViewModel>();
        services.AddTransient<ThinkingViewModel>();
        services.AddTransient<PublisherDetailViewModel>();
        services.AddTransient<PostFeedViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<SecurityViewModel>();
        services.AddTransient<MainPageViewModel>();

        return services;
    }
}
