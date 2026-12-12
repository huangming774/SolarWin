using SolarWin.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class WeatherViewModel : ObservableObject
{
    private const string DashboardCacheKey = "weather_dashboard_v2";
    internal const int WeeklyForecastDays = 7;
    private const int MaxDailyForecastDays = 10;
    private static readonly TimeSpan FreshDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromDays(1);

    private readonly IWeatherService _weather;
    private string _dashboardCacheKey;
    private Task<CachedWeatherDashboard?>? _cacheRead;
    private GeoResult? _retryCity;
    private bool _retryResolve;
    private string? _retrySearch;

    private double _latitude = 31.2304;
    private double _longitude = 121.4737;
    private CancellationTokenSource? _suggestCts;
    private CancellationTokenSource? _loadCts;
    private int _loadVersion;
    private bool _cacheRestored;
    private readonly SemaphoreSlim _cacheWriteGate = new(1, 1);
    private DateTime _forecastNow;
    private DateTimeOffset? _lastUpdatedUtc;
    private GeoResult? _currentLocation;

    public WeatherViewModel(IWeatherService weather)
        : this(weather, DashboardCacheKey + "_anonymous")
    {
    }

    internal WeatherViewModel(IWeatherService weather, string cacheKey)
    {
        _weather = weather;
        _dashboardCacheKey = cacheKey;
    }

    internal void BindAccount(Guid? account)
    {
        var key = DashboardCacheKey + "_" + (account?.ToString("N") ?? "anonymous");
        if (key == _dashboardCacheKey) return;
        CancelPendingRequests();
        _dashboardCacheKey = key;
        _cacheRead = null;
        _cacheRestored = false;
        _currentLocation = _retryCity = null;
        _lastUpdatedUtc = null;
        _retryResolve = false;
        _retrySearch = null;
        CitySuggestions.Clear();
        SearchText = string.Empty;
        LocationTitle = "天气";
        LocationSubtitle = string.Empty;
        ErrorMessage = null;
        UpdateText = "正在准备天气";
        TemperatureText = "--°";
        WeatherEmoji = "🌡️";
        WeatherDescription = "—";
        FeelsLikeText = "体感 —";
        HumidityText = "湿度 —";
        WindText = "风速 —";
        ApplyForecast(new ForecastResponse());
        ResetAirQuality();
        HasData = false;
    }

    public ObservableRangeCollection<GeoResult> CitySuggestions { get; } = [];

    public ObservableRangeCollection<HourlyForecastItem> HourlyForecast { get; } = [];

    public ObservableRangeCollection<DailyForecastItem> WeeklyForecast { get; } = [];

    public ObservableRangeCollection<DailyForecastItem> DailyForecast { get; } = [];

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LocationTitle { get; set; } = "天气";

    [ObservableProperty]
    public partial string UpdateText { get; set; } = "正在准备天气";

    [ObservableProperty]
    public partial string LocationSubtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TemperatureText { get; set; } = "--°";

    [ObservableProperty]
    public partial string WeatherEmoji { get; set; } = "🌡️";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SunnyIllustrationVisibility))]
    [NotifyPropertyChangedFor(nameof(WeatherEmojiVisibility))]
    public partial bool IsSunny { get; set; }

    [ObservableProperty]
    public partial string WeatherDescription { get; set; } = "—";

    [ObservableProperty]
    public partial string FeelsLikeText { get; set; } = "体感 —";

    [ObservableProperty]
    public partial string HumidityText { get; set; } = "湿度 —";

    [ObservableProperty]
    public partial string WindText { get; set; } = "风速 —";

    [ObservableProperty]
    public partial string HighLowText { get; set; } = "最高 — · 最低 —";

    // —— Air quality ——
    [ObservableProperty]
    public partial string AirQualityValue { get; set; } = "—";

    [ObservableProperty]
    public partial string AirQualityLevel { get; set; } = "—";

    [ObservableProperty]
    public partial string AirQualityDetail { get; set; } = "暂无空气质量数据";

    // —— Precipitation ——
    [ObservableProperty]
    public partial string PrecipitationValue { get; set; } = "—";

    [ObservableProperty]
    public partial string PrecipitationLevel { get; set; } = "—";

    [ObservableProperty]
    public partial string PrecipitationDetail { get; set; } = "暂无降水数据";

    // —— UV ——
    [ObservableProperty]
    public partial string UvIndexValue { get; set; } = "—";

    [ObservableProperty]
    public partial string UvIndexLevel { get; set; } = "—";

    [ObservableProperty]
    public partial string UvIndexDetail { get; set; } = "暂无紫外线数据";

    // —— Sun ——
    [ObservableProperty]
    public partial string SunriseText { get; set; } = "—";

    [ObservableProperty]
    public partial string SunsetText { get; set; } = "—";

    [ObservableProperty]
    public partial string SunDetail { get; set; } = "暂无日出日落数据";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentVisibility))]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorVisibility))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentVisibility))]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    public partial bool HasData { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public Visibility ErrorVisibility => HasError ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ContentVisibility => HasData ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SunnyIllustrationVisibility => IsSunny ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WeatherEmojiVisibility => IsSunny ? Visibility.Collapsed : Visibility.Visible;

    public Visibility EmptyVisibility => !HasData && !IsLoading && !HasError ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Load by public IP (fallback Shanghai) then forecast.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadAsync() => LoadDashboardAsync(resolveLocation: true);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync()
        => LoadDashboardAsync(resolveLocation: _currentLocation is null);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetryAsync() => _retrySearch is { } query
        ? SearchAndSelectAsync(query)
        : LoadDashboardAsync(_retryResolve || (_retryCity is null && _currentLocation is null), _retryCity);

    public async Task RefreshIfStaleAsync()
    {
        if (IsLoading) return;
        if (!_cacheRestored)
        {
            var version = _loadVersion;
            var key = _dashboardCacheKey;
            var cached = await (_cacheRead ??= Task.Run(() =>
                OfflineCache.TryGetJson<CachedWeatherDashboard>(key, out var value) ? value : null));
            if (version != _loadVersion) return;
            if (!_cacheRestored && !HasData) RestoreCachedDashboard(cached);
            _cacheRestored = true;
            _cacheRead = null;
        }

        if (IsLoading
            || (_lastUpdatedUtc is { } updated
                && DateTimeOffset.UtcNow - updated < FreshDuration))
        {
            return;
        }

        await LoadDashboardAsync(resolveLocation: !HasData);
    }

    private async Task LoadDashboardAsync(bool resolveLocation, GeoResult? selected = null)
    {
        var version = ++_loadVersion;
        var cacheGeneration = OfflineCache.Generation;
        _loadCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        var token = cts.Token;
        try
        {
            _retryCity = selected;
            _retryResolve = resolveLocation;
            _retrySearch = null;
            IsLoading = true;
            ErrorMessage = null;
            UpdateText = HasData ? "正在更新" : "正在获取天气";
            var location = selected ?? (resolveLocation || _currentLocation is null
                ? await _weather.ResolveLocationFromIpAsync(token)
                : _currentLocation);
            if (version != _loadVersion || token.IsCancellationRequested) return;

            // Optional air quality never holds the primary forecast behind its timeout.
            var airTask = LoadAirQualitySafelyAsync(location, token);
            var forecast = await _weather.GetForecastAsync(location.Latitude, location.Longitude, token);
            if (version != _loadVersion || token.IsCancellationRequested) return;
            if (forecast.Current?.Temperature2m is null) throw new WeatherServiceException("暂时没有实时气温数据。");

            ApplyLocation(location);
            ApplyForecast(forecast);
            ResetAirQuality();
            AirQualityDetail = "正在更新空气质量";
            HasData = true;
            IsLoading = false;
            _lastUpdatedUtc = DateTimeOffset.UtcNow;
            UpdateText = $"更新于 {DateTime.Now:HH:mm}";
            await SaveCachedDashboardAsync(location, forecast, null, version, cacheGeneration);

            var air = await airTask;
            if (version != _loadVersion || token.IsCancellationRequested) return;
            ApplyAirQuality(air);
            if (air is not null) await SaveCachedDashboardAsync(location, forecast, air, version, cacheGeneration);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                ErrorMessage = selected is null ? ex.Message : $"{selected.DisplayName}：{ex.Message}";
                UpdateText = HasData ? "更新失败，保留上次天气" : "暂时无法获取天气";
            }
        }
        finally
        {
            cts.Cancel();
            if (version == _loadVersion)
            {
                _loadCts = null;
                IsLoading = false;
                NotifyVisibilities();
            }
        }
    }

    private async Task<AirQualityResponse?> LoadAirQualitySafelyAsync(GeoResult location, CancellationToken token)
    {
        try { return await _weather.GetAirQualityAsync(location.Latitude, location.Longitude, token); }
        catch { return null; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SuggestCitiesAsync(string? query) => FindCitiesAsync(query ?? SearchText, submit: false);

    public Task SearchAndSelectAsync(string query) => FindCitiesAsync(query, submit: true);

    private async Task FindCitiesAsync(string query, bool submit)
    {
        _suggestCts?.Cancel();
        var q = query.Trim();
        if (q.Length < 1)
        {
            CitySuggestions.Clear();
            return;
        }

        using var cts = new CancellationTokenSource();
        _suggestCts = cts;
        var token = cts.Token;

        try
        {
            if (!submit) await Task.Delay(280, token);
            var results = await _weather.SearchCitiesAsync(q, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            CitySuggestions.ReplaceWith(results);
            if (submit)
            {
                if (results.FirstOrDefault() is { } city) await SelectCityAsync(city);
                else
                {
                    _retrySearch = q;
                    ErrorMessage = "没有找到匹配的城市，请尝试完整城市名称。";
                }
            }
        }
        catch (OperationCanceledException)
        {
            // debounce / superseded
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                CitySuggestions.Clear();
                if (submit)
                {
                    _retrySearch = q;
                    ErrorMessage = ex.Message;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_suggestCts, cts)) _suggestCts = null;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SelectCityAsync(GeoResult? city)
    {
        if (city is null) return Task.CompletedTask;
        _suggestCts?.Cancel();
        CitySuggestions.Clear();
        SearchText = city.DisplayName;
        return LoadDashboardAsync(resolveLocation: false, selected: city);
    }

    public void CancelCitySuggestions() => _suggestCts?.Cancel();

    public void CancelPendingRequests()
    {
        _loadVersion++;
        _loadCts?.Cancel();
        _loadCts = null;
        _suggestCts?.Cancel();
        if (AirQualityDetail == "正在更新空气质量") ResetAirQuality();
        IsLoading = false;
    }

    private void NotifyVisibilities()
    {
        OnPropertyChanged(nameof(ErrorVisibility));
        OnPropertyChanged(nameof(ContentVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(HasError));
    }

    private void ApplyLocation(GeoResult location)
    {
        _currentLocation = location;
        _latitude = location.Latitude;
        _longitude = location.Longitude;
        LocationTitle = location.Name ?? "未知";
        var sub = new List<string>();
        if (location.IsFallbackLocation) sub.Add("IP 定位失败，显示默认城市");
        if (!string.IsNullOrWhiteSpace(location.Admin1))
        {
            sub.Add(location.Admin1!);
        }

        if (!string.IsNullOrWhiteSpace(location.Country))
        {
            sub.Add(location.Country!);
        }

        LocationSubtitle = sub.Count > 0 ? string.Join(" · ", sub) : $"{_latitude:F2}, {_longitude:F2}";
    }

    private void RestoreCachedDashboard(CachedWeatherDashboard? cached)
    {
        if (cached?.Location is null
            || cached.Forecast?.Current?.Temperature2m is null)
        {
            return;
        }

        try
        {
            ApplyLocation(cached.Location);
            ApplyForecast(cached.Forecast);
            if (cached.AirQuality is not null)
            {
                ApplyAirQuality(cached.AirQuality);
            }
            else
            {
                ResetAirQuality();
            }

            _lastUpdatedUtc = cached.SavedAtUtc;
            HasData = true;
            UpdateText = $"上次更新 {cached.SavedAtUtc.ToLocalTime():MM-dd HH:mm}";
        }
        catch
        {
            HasData = false;
        }
    }

    private async Task SaveCachedDashboardAsync(GeoResult location, ForecastResponse forecast, AirQualityResponse? airQuality, int version, long cacheGeneration)
    {
        var key = _dashboardCacheKey;
        var snapshot = new CachedWeatherDashboard
        {
            SavedAtUtc = _lastUpdatedUtc ?? DateTimeOffset.UtcNow,
            Location = location,
            Forecast = forecast,
            AirQuality = airQuality,
        };
        try
        {
            await Task.Run(async () =>
            {
                await _cacheWriteGate.WaitAsync();
                try
                {
                    if (version == Volatile.Read(ref _loadVersion))
                        OfflineCache.SetJson(key, snapshot, CacheDuration, cacheGeneration);
                }
                finally { _cacheWriteGate.Release(); }
            });
        }
        catch
        {
            // Weather remains usable even if the local cache cannot be written.
        }
    }

    private void ApplyForecast(ForecastResponse forecast)
    {
        _forecastNow = WeatherTime.LocalNow(forecast, DateTimeOffset.UtcNow);
        var current = forecast.Current;
        IsSunny = current?.WeatherCode is int currentCode && WeatherCodeMapper.Mood(currentCode) == WeatherMood.Clear;
        if (current is not null)
        {
            var code = current.WeatherCode;
            TemperatureText = current.Temperature2m is { } temp ? $"{temp:0.#}°" : "--°";
            WeatherEmoji = code.HasValue ? WeatherCodeMapper.Emoji(code.Value) : "🌡️";
            WeatherDescription = code.HasValue ? WeatherCodeMapper.Describe(code.Value) : "—";
            FeelsLikeText = current.ApparentTemperature is { } feels ? $"体感 {feels:0.#}°" : "体感 —";
            HumidityText = current.RelativeHumidity2m is { } humidity ? $"湿度 {humidity}%" : "湿度 —";
            WindText = current.WindSpeed10m is { } wind ? $"风速 {wind:0.#} km/h" : "风速 —";
        }

        // Daily first day → high/low, sun, precip, UV
        var daily = forecast.Daily;
        HighLowText = "最高 — · 最低 —";
        if (daily?.Time is { Count: > 0 })
        {
            if (daily.Temperature2mMax is { Count: > 0 } && daily.Temperature2mMin is { Count: > 0 })
            {
                HighLowText = $"最高 {daily.Temperature2mMax[0]:0}°  ·  最低 {daily.Temperature2mMin[0]:0}°";
            }

            ApplySun(daily);
            ApplyPrecipitation(forecast);
            ApplyUv(forecast);
            ApplyDailyList(daily);
        }
        else
        {
            HighLowText = "最高 — · 最低 —";
            SunriseText = "—";
            SunsetText = "—";
            SunDetail = "暂无日出日落数据";
            PrecipitationValue = "—";
            PrecipitationLevel = "—";
            PrecipitationDetail = "暂无降水数据";
            UvIndexValue = "—";
            UvIndexLevel = "—";
            UvIndexDetail = "暂无紫外线数据";
            ReplaceDailyForecast([]);
        }

        ApplyHourly(forecast);
    }

    private void ApplyHourly(ForecastResponse forecast)
    {
        var items = new List<HourlyForecastItem>(24);
        var hourly = forecast.Hourly;
        if (hourly?.Time is not { Count: > 0 } times ||
            hourly.Temperature2m is not { } temps ||
            hourly.WeatherCode is not { } codes)
        {
            HourlyForecast.Clear();
            return;
        }

        var now = _forecastNow;
        var count = Math.Min(times.Count, Math.Min(temps.Count, codes.Count));
        var pops = hourly.PrecipitationProbability;
        var added = 0;
        for (var i = 0; i < count && added < 24; i++)
        {
            if (!DateTime.TryParse(times[i], out var t))
            {
                continue;
            }

            if (t < now.AddMinutes(-30))
            {
                continue;
            }

            var pop = pops is not null && i < pops.Count ? pops[i] : (int?)null;
            items.Add(new HourlyForecastItem
            {
                TimeLabel = t.ToString("HH:mm"),
                Emoji = WeatherCodeMapper.Emoji(codes[i]),
                TemperatureText = $"{temps[i]:0}°",
                PrecipitationChanceText = pop is null ? string.Empty : (pop > 0 ? $"{pop}%" : string.Empty),
            });
            added++;
        }
        HourlyForecast.ReplaceWith(items);
    }

    private void ApplyDailyList(DailyWeatherBlock daily)
    {
        if (daily.Time is not { Count: > 0 } days ||
            daily.WeatherCode is not { } dCodes ||
            daily.Temperature2mMax is not { } maxs ||
            daily.Temperature2mMin is not { } mins)
        {
            ReplaceDailyForecast([]);
            return;
        }

        var n = Math.Min(MaxDailyForecastDays, Math.Min(days.Count, Math.Min(dCodes.Count, Math.Min(maxs.Count, mins.Count))));
        var items = new List<DailyForecastItem>(n);
        var forecastLow = double.PositiveInfinity;
        var forecastHigh = double.NegativeInfinity;
        for (var i = 0; i < n; i++)
        {
            if (!double.IsFinite(mins[i]) || !double.IsFinite(maxs[i])) continue;

            forecastLow = Math.Min(forecastLow, Math.Min(mins[i], maxs[i]));
            forecastHigh = Math.Max(forecastHigh, Math.Max(mins[i], maxs[i]));
        }

        var pops = daily.PrecipitationProbabilityMax;
        for (var i = 0; i < n; i++)
        {
            var dateLabel = days[i];
            if (DateTime.TryParse(days[i], out var d))
            {
                dateLabel = d.Date == _forecastNow.Date ? "今天"
                    : d.Date == _forecastNow.Date.AddDays(1) ? "明天"
                    : d.ToString("M月d日 ddd");
            }

            var popText = pops is not null && i < pops.Count && pops[i] > 0
                ? $"{pops[i]}%"
                : string.Empty;
            var (rangeStart, rangeLength, rangeEnd) = GetTemperatureRange(mins[i], maxs[i], forecastLow, forecastHigh);

            items.Add(new DailyForecastItem
            {
                DateLabel = dateLabel,
                Emoji = WeatherCodeMapper.Emoji(dCodes[i]),
                Description = WeatherCodeMapper.Describe(dCodes[i]),
                HighText = $"{maxs[i]:0}°",
                LowText = $"{mins[i]:0}°",
                HighLowText = $"{maxs[i]:0}° / {mins[i]:0}°",
                PrecipitationChanceText = popText,
                RangeStart = rangeStart,
                RangeLength = rangeLength,
                RangeEnd = rangeEnd,
            });
        }
        ReplaceDailyForecast(items);
    }

    private void ReplaceDailyForecast(IReadOnlyList<DailyForecastItem> items)
    {
        WeeklyForecast.ReplaceWith(items.Take(WeeklyForecastDays));
        DailyForecast.ReplaceWith(items);
    }

    private static (double Start, double Span, double End) GetTemperatureRange(
        double low, double high, double forecastLow, double forecastHigh)
    {
        if (!double.IsFinite(low) || !double.IsFinite(high)) return (1, 0, 0);

        var forecastSpan = forecastHigh - forecastLow;
        var hasScale = double.IsFinite(forecastSpan) && forecastSpan > 0;
        var start = hasScale ? (Math.Min(low, high) - forecastLow) / forecastSpan : 0.5;
        var end = hasScale ? (Math.Max(low, high) - forecastLow) / forecastSpan : 0.5;

        const double minMarkerSpan = 0.06;
        var span = Math.Max(minMarkerSpan, end - start);
        start = Math.Clamp((start + end - span) / 2, 0, 1 - span);
        return (start, span, Math.Max(0, 1 - start - span));
    }

    private void ApplySun(DailyWeatherBlock daily)
    {
        string? sunriseRaw = daily.Sunrise is { Count: > 0 } ? daily.Sunrise[0] : null;
        string? sunsetRaw = daily.Sunset is { Count: > 0 } ? daily.Sunset[0] : null;

        DateTime? rise = null;
        DateTime? set = null;
        if (DateTime.TryParse(sunriseRaw, out var r))
        {
            rise = r;
            SunriseText = rise.Value.ToString("HH:mm");
        }
        else
        {
            SunriseText = "—";
        }

        if (DateTime.TryParse(sunsetRaw, out var s))
        {
            set = s;
            SunsetText = set.Value.ToString("HH:mm");
        }
        else
        {
            SunsetText = "—";
        }

        if (rise is not null && set is not null)
        {
            var span = set.Value - rise.Value;
            if (span.TotalMinutes > 0)
            {
                SunDetail = $"日照约 {span.Hours} 小时 {span.Minutes} 分钟";
            }
            else
            {
                SunDetail = "今日日出日落";
            }
        }
        else
        {
            SunDetail = "暂无日出日落数据";
        }
    }

    private void ApplyPrecipitation(ForecastResponse forecast)
    {
        var daily = forecast.Daily;
        double? sum = null;
        int? popMax = null;
        if (daily?.PrecipitationSum is { Count: > 0 })
        {
            sum = daily.PrecipitationSum[0];
        }

        if (daily?.PrecipitationProbabilityMax is { Count: > 0 })
        {
            popMax = daily.PrecipitationProbabilityMax[0];
        }

        // Prefer next-hour pop if available for "chance"
        int? nextPop = null;
        var hourly = forecast.Hourly;
        if (hourly?.Time is { Count: > 0 } && hourly.PrecipitationProbability is { } pops)
        {
            var now = _forecastNow;
            for (var i = 0; i < Math.Min(hourly.Time.Count, pops.Count); i++)
            {
                if (DateTime.TryParse(hourly.Time[i], out var t) && t >= now.AddMinutes(-30))
                {
                    nextPop = pops[i];
                    break;
                }
            }
        }

        var chance = nextPop ?? popMax;
        PrecipitationValue = chance.HasValue ? $"{chance}%" : sum.HasValue ? $"{sum:0.#} mm" : "—";
        PrecipitationLevel = chance switch
        {
            null when sum is null => "—",
            null when sum <= 0 => "干燥",
            null => "有降水",
            <= 20 => "可能性低",
            <= 50 => "可能有雨",
            <= 80 => "较可能",
            _ => "很大可能",
        };

        var parts = new List<string>();
        if (chance is not null)
        {
            parts.Add($"降水概率 {chance}%");
        }

        if (sum.HasValue) parts.Add($"今日累计 {sum:0.#} mm");
        if (forecast.Current is not null && forecast.Current.Precipitation > 0)
        {
            parts.Add($"当前 {forecast.Current.Precipitation:0.#} mm");
        }

        PrecipitationDetail = parts.Count > 0 ? string.Join(" · ", parts) : "暂无降水数据";
    }

    private void ApplyUv(ForecastResponse forecast)
    {
        double? uv = null;
        var daily = forecast.Daily;
        if (daily?.UvIndexMax is { Count: > 0 })
        {
            uv = daily.UvIndexMax[0];
        }

        // Prefer current-hour UV when present
        var hourly = forecast.Hourly;
        if (hourly?.Time is { Count: > 0 } && hourly.UvIndex is { } uvs)
        {
            var now = _forecastNow;
            for (var i = 0; i < Math.Min(hourly.Time.Count, uvs.Count); i++)
            {
                if (DateTime.TryParse(hourly.Time[i], out var t) && t >= now.AddMinutes(-30))
                {
                    uv = uvs[i];
                    break;
                }
            }
        }

        if (uv is null)
        {
            UvIndexValue = "—";
            UvIndexLevel = "—";
            UvIndexDetail = "暂无紫外线数据";
            return;
        }

        var v = uv.Value;
        UvIndexValue = v.ToString("0.#");
        UvIndexLevel = WeatherCodeMapper.UvLevel(v);
        UvIndexDetail = $"今日峰值约 {daily?.UvIndexMax?.FirstOrDefault():0.#} · {WeatherCodeMapper.UvAdvice(v)}";
    }

    private void ApplyAirQuality(AirQualityResponse? aqi)
    {
        var cur = aqi?.Current;
        if (cur is null)
        {
            ResetAirQuality();
            return;
        }

        // The page and level thresholds explicitly use the US AQI scale.
        var index = cur.UsAqi;
        if (index is null)
        {
            ResetAirQuality();
            return;
        }

        var value = index.Value;
        AirQualityValue = value.ToString();
        AirQualityLevel = WeatherCodeMapper.AqiLevel(value);
        var parts = new List<string> { WeatherCodeMapper.AqiAdvice(value) };
        if (cur.Pm25 is double pm25)
        {
            parts.Add($"PM2.5 {pm25:0.#}");
        }

        if (cur.Pm10 is double pm10)
        {
            parts.Add($"PM10 {pm10:0.#}");
        }

        AirQualityDetail = string.Join(" · ", parts);
    }

    private void ResetAirQuality()
    {
        AirQualityValue = "—";
        AirQualityLevel = "—";
        AirQualityDetail = "暂无空气质量数据";
    }

    private sealed class CachedWeatherDashboard
    {
        public DateTimeOffset SavedAtUtc { get; set; }

        public GeoResult? Location { get; set; }

        public ForecastResponse? Forecast { get; set; }

        public AirQualityResponse? AirQuality { get; set; }
    }
}

public sealed class HourlyForecastItem
{
    public string TimeLabel { get; init; } = string.Empty;

    public string Emoji { get; init; } = "🌡️";

    public string TemperatureText { get; init; } = "--°";

    public string PrecipitationChanceText { get; init; } = string.Empty;
}

public sealed class DailyForecastItem
{
    public string DateLabel { get; init; } = string.Empty;

    public string Emoji { get; init; } = "🌡️";

    public string Description { get; init; } = string.Empty;

    public string HighLowText { get; init; } = "-- / --";

    public string HighText { get; init; } = "--°";

    public string LowText { get; init; } = "--°";

    public string PrecipitationChanceText { get; init; } = string.Empty;

    public double RangeStart { get; init; } = 1;

    public double RangeLength { get; init; }

    public double RangeEnd { get; init; }
}
