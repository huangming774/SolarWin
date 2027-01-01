using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class ProfileViewModel : ObservableObject
{
    private const string CheckInCacheKeyPrefix = "daily_check_in_v1_";
    private static readonly TimeSpan CheckInCacheTtl = TimeSpan.FromDays(2);
    internal NavigationRefresh RefreshOnEntry { get; } = new(TimeSpan.FromMinutes(1));

    private readonly ISolarApiClient _api;
    private readonly IAuthService _authService;
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;

    private SnAccount? _account;
    private SnAccountProfile? _profile;
    private string? _currentPictureId;
    private string? _pendingPictureId;
    private long _loadGeneration;
    private long _profileGeneration;
    private long _statusGeneration;
    private long _checkInGeneration;
    private int _busyOperations;

    internal bool IsRefreshDue =>
        RefreshOnEntry.IsDue
        || (_authService.CurrentAccount?.Id is { } activeId && _account?.Id != activeId);

    public ProfileViewModel(
        ISolarApiClient api,
        IAuthService authService,
        IToastService toast,
        DysonFileImageLoader imageLoader)
    {
        _api = api;
        _authService = authService;
        _toast = toast;
        _imageLoader = imageLoader;
    }

    [ObservableProperty]
    public partial string DisplayName { get; set; } = "—";

    [ObservableProperty]
    public partial string Handle { get; set; } = "—";

    [ObservableProperty]
    public partial string Bio { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Meta { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Initials { get; set; } = "?";

    [ObservableProperty]
    public partial string? AvatarUrl { get; set; }

    /// <summary>Legacy BitmapImage slot (unused on GPU path).</summary>
    [ObservableProperty]
    public partial BitmapImage? AvatarImage { get; set; }

    [ObservableProperty]
    public partial double AvatarOpacity { get; set; }

    [ObservableProperty]
    public partial double InitialsOpacity { get; set; } = 1.0;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "状态未知";

    [ObservableProperty]
    public partial string StatusDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedAttitudeIndex { get; set; }

    [ObservableProperty]
    public partial string CheckInSummary { get; set; } = "尚未加载签到信息";

    [ObservableProperty]
    public partial string FortuneText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsCheckingIn { get; set; }

    [ObservableProperty]
    public partial bool IsSettingStatus { get; set; }

    [ObservableProperty]
    public partial bool IsUploadingAvatar { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; set; }

    /// <summary>Edit dialog draft fields.</summary>
    public string EditFirstName { get; set; } = string.Empty;
    public string EditLastName { get; set; } = string.Empty;
    public string EditBio { get; set; } = string.Empty;
    public string EditLocation { get; set; } = string.Empty;
    public string EditGender { get; set; } = string.Empty;

    /// <summary>Edit-dialog avatar source (file id / URL) for FastWin2DImage.</summary>
    public string? EditAvatarUrl { get; set; }

    public string? PendingPictureId => _pendingPictureId ?? _currentPictureId;

    public event EventHandler? LoggedOut;
    public event EventHandler? EditProfileRequested;

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        var loadGen = Interlocked.Increment(ref _loadGeneration);
        var profileGen = Interlocked.Increment(ref _profileGeneration);
        var expectedAccountId = _authService.CurrentAccount?.Id;

        BeginBusy();
        try
        {
            ErrorMessage = null;
            InfoMessage = null;

            SnAccount me;
            try
            {
                me = await _api.GetPassportMeAsync().ConfigureAwait(true);
            }
            catch (SolarApiException)
            {
                me = await _api.GetMeAsync().ConfigureAwait(true);
            }

            if (loadGen != Volatile.Read(ref _loadGeneration) || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            if (me.Id != Guid.Empty)
            {
                expectedAccountId = me.Id;
                if (!IsAccountCurrent(expectedAccountId))
                {
                    return;
                }
            }

            var profile = me.Profile;
            try
            {
                profile = await _api.GetMyProfileAsync().ConfigureAwait(true);
            }
            catch (SolarApiException)
            {
                // keep nested
            }

            if (loadGen != Volatile.Read(ref _loadGeneration) || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            if (profileGen == Volatile.Read(ref _profileGeneration))
            {
                _account = me;
                _profile = profile;
                ApplyAccountUi(me, _profile);
                await LoadAvatarAsync(_profile?.Picture).ConfigureAwait(true);
            }

            await Task.WhenAll(
                    LoadStatusAsync(loadGen, expectedAccountId),
                    LoadCheckInInfoAsync(loadGen, expectedAccountId))
                .ConfigureAwait(true);

            if (loadGen == Volatile.Read(ref _loadGeneration) && IsAccountCurrent(expectedAccountId))
            {
                RefreshOnEntry.MarkLoaded();
            }
        }
        catch (OperationCanceledException) { /* Account changed while loading. */ }
        catch (SolarApiException ex)
        {
            if (loadGen == Volatile.Read(ref _loadGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                if (_account is null)
                {
                    ApplyCachedFallback();
                    _ = LoadAvatarAsync(_authService.CurrentAccount?.Profile?.Picture);
                }
            }
        }
        catch (Exception ex)
        {
            if (loadGen == Volatile.Read(ref _loadGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    private void RequestEditProfile()
    {
        EditFirstName = _profile?.FirstName ?? string.Empty;
        EditLastName = _profile?.LastName ?? string.Empty;
        EditBio = _profile?.Bio ?? string.Empty;
        EditLocation = _profile?.Location ?? string.Empty;
        EditGender = _profile?.Gender ?? string.Empty;
        _pendingPictureId = null;
        EditAvatarUrl = AvatarUrl;
        EditProfileRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Upload avatar and immediately PATCH profile.picture_id (does not clear other fields).
    /// </summary>
    public async Task<bool> ChangeAvatarAndSaveAsync(Stream stream, string fileName, string contentType, long size)
    {
        var uploaded = await UploadAvatarAsync(stream, fileName, contentType, size).ConfigureAwait(true);
        if (!uploaded || string.IsNullOrWhiteSpace(_pendingPictureId))
        {
            return false;
        }

        return await SaveProfileAsync(
            _profile?.FirstName ?? EditFirstName,
            _profile?.LastName ?? EditLastName,
            _profile?.Bio ?? EditBio,
            _profile?.Location ?? EditLocation,
            _profile?.Gender ?? EditGender,
            _pendingPictureId).ConfigureAwait(true);
    }

    /// <summary>Upload avatar to DysonFS; keeps file id for profile save.</summary>
    public async Task<bool> UploadAvatarAsync(Stream stream, string fileName, string contentType, long size)
    {
        var expectedAccountId = _account?.Id ?? _authService.CurrentAccount?.Id;
        var profileGen = Interlocked.Increment(ref _profileGeneration);
        try
        {
            IsUploadingAvatar = true;
            ErrorMessage = null;

            var file = await _api.UploadFileDirectAsync(
                stream,
                fileName,
                contentType,
                size,
                parentId: null,
                progress: null,
                CancellationToken.None).ConfigureAwait(true);

            if (!IsAccountCurrent(expectedAccountId))
            {
                return false;
            }

            var id = file.Id ?? CloudFileUrlHelper.ResolveFileId(file);
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new SolarApiException("上传成功但未返回文件 id。");
            }

            if (profileGen == Volatile.Read(ref _profileGeneration))
            {
                _pendingPictureId = id;
                var url = CloudFileUrlHelper.DriveFileUrl(id);
                EditAvatarUrl = id;
                AvatarUrl = url;
            }

            _ = _imageLoader;

            InfoMessage = "头像已上传，保存资料后生效";
            _toast.Success("头像已上传");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SolarApiException ex)
        {
            if (IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("头像上传失败");
            }

            return false;
        }
        catch (Exception ex)
        {
            if (IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("头像上传失败");
            }

            return false;
        }
        finally
        {
            IsUploadingAvatar = false;
        }
    }

    public async Task<bool> SaveProfileAsync(
        string firstName,
        string lastName,
        string bio,
        string location,
        string gender,
        string? pictureId = null)
    {
        var expectedAccountId = _account?.Id ?? _authService.CurrentAccount?.Id;
        var profileGen = Interlocked.Increment(ref _profileGeneration);
        BeginBusy();
        try
        {
            ErrorMessage = null;

            var pic = NullIfWhiteSpace(pictureId) ?? NullIfWhiteSpace(_pendingPictureId);

            var request = new ProfileRequest
            {
                FirstName = NullIfWhiteSpace(firstName),
                LastName = NullIfWhiteSpace(lastName),
                Bio = NullIfWhiteSpace(bio),
                Location = NullIfWhiteSpace(location),
                Gender = NullIfWhiteSpace(gender),
                PictureId = pic,
            };

            var updatedProfile = await _api.UpdateMyProfileAsync(request).ConfigureAwait(true);
            if (!IsAccountCurrent(expectedAccountId) || profileGen != Volatile.Read(ref _profileGeneration))
            {
                return false;
            }

            _profile = updatedProfile;
            if (_account is not null)
            {
                _account.Profile = _profile;
            }

            _currentPictureId = CloudFileUrlHelper.ResolveFileId(_profile.Picture) ?? pic;
            _pendingPictureId = null;

            ApplyAccountUi(_account, _profile);
            await LoadAvatarAsync(_profile.Picture).ConfigureAwait(true);

            InfoMessage = "资料已更新";
            _toast.Success("资料已更新");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SolarApiException ex)
        {
            if (IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("资料更新失败");
            }

            return false;
        }
        catch (Exception ex)
        {
            if (IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("资料更新失败");
            }

            return false;
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CheckInAsync()
    {
        var checkInGen = Interlocked.Increment(ref _checkInGeneration);
        var expectedAccountId = _account?.Id ?? _authService.CurrentAccount?.Id;
        try
        {
            IsCheckingIn = true;
            ErrorMessage = null;
            InfoMessage = null;

            var result = await _api.DoCheckInAsync().ConfigureAwait(true);
            if (checkInGen != Volatile.Read(ref _checkInGeneration) || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            SaveCheckInCache(result, expectedAccountId);
            ApplyCheckInResult(result, justCheckedIn: true);
            InfoMessage = "签到成功";
            _toast.Success("签到成功");
        }
        catch (OperationCanceledException) { /* Account changed while checking in. */ }
        catch (SolarApiException ex)
        {
            if (checkInGen != Volatile.Read(ref _checkInGeneration) || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            try
            {
                var existing = await _api.GetCheckInAsync().ConfigureAwait(true);
                if (checkInGen != Volatile.Read(ref _checkInGeneration) || !IsAccountCurrent(expectedAccountId))
                {
                    return;
                }

                if (existing is not null)
                {
                    SaveCheckInCache(existing, expectedAccountId);
                    ApplyCheckInResult(existing, justCheckedIn: false);
                    InfoMessage = "今日已签到";
                    _toast.Warning("今日已签到");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SolarApiException)
            {
                // ignore
            }

            if (checkInGen == Volatile.Read(ref _checkInGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("签到失败");
            }
        }
        catch (Exception ex)
        {
            if (checkInGen == Volatile.Read(ref _checkInGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("签到失败");
            }
        }
        finally
        {
            if (checkInGen == Volatile.Read(ref _checkInGeneration))
            {
                IsCheckingIn = false;
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SetStatusOnlineAsync() => await SetAttitudeAsync(StatusAttitude.Online).ConfigureAwait(true);

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SetStatusIdleAsync() => await SetAttitudeAsync(StatusAttitude.Idle).ConfigureAwait(true);

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SetStatusDndAsync() => await SetAttitudeAsync(StatusAttitude.DoNotDisturb).ConfigureAwait(true);

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LogoutAsync()
    {
        try
        {
            await _authService.LogoutAsync().ConfigureAwait(false);
        }
        catch
        {
            // still leave locally
        }

        void FinishOnUi()
        {
            if (App.Window is MainWindow mainWindow)
            {
                mainWindow.NavigateToLogin();
            }

            LoggedOut?.Invoke(this, EventArgs.Empty);
        }

        var dq = App.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            FinishOnUi();
        }
        else
        {
            dq.TryEnqueue(FinishOnUi);
        }
    }

    private Task LoadAvatarAsync(SnCloudFile? picture)
    {
        var id = CloudFileUrlHelper.ResolveFileId(picture);
        var url = CloudFileUrlHelper.Resolve(picture) ?? (id is null ? null : CloudFileUrlHelper.DriveFileUrl(id));
        AvatarUrl = url ?? id;
        _currentPictureId = id;
        AvatarImage = null;
        // FastWin2DImage paints AvatarUrl; initials remain underneath until GPU bitmap arrives.
        AvatarOpacity = 0;
        InitialsOpacity = 1;
        return Task.CompletedTask;
    }

    private async Task SetAttitudeAsync(StatusAttitude attitude)
    {
        var statusGen = Interlocked.Increment(ref _statusGeneration);
        var expectedAccountId = _account?.Id ?? _authService.CurrentAccount?.Id;
        try
        {
            IsSettingStatus = true;
            ErrorMessage = null;

            var request = new StatusRequest
            {
                Attitude = attitude,
                Type = StatusType.None,
                IsAutomated = false,
                Label = attitude switch
                {
                    StatusAttitude.Online => "在线",
                    StatusAttitude.Idle => "离开",
                    StatusAttitude.DoNotDisturb => "请勿打扰",
                    _ => null,
                },
                AppIdentifier = "SolarWin",
            };

            var status = await _api.SetMyStatusAsync(request).ConfigureAwait(true);
            if (statusGen != Volatile.Read(ref _statusGeneration) || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            ApplyStatusUi(status);
            SelectedAttitudeIndex = (int)attitude;
            InfoMessage = $"状态已设为：{StatusText}";
            _toast.Success(InfoMessage);
        }
        catch (OperationCanceledException) { /* Account changed while updating status. */ }
        catch (SolarApiException ex)
        {
            if (statusGen == Volatile.Read(ref _statusGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("状态设置失败");
            }
        }
        catch (Exception ex)
        {
            if (statusGen == Volatile.Read(ref _statusGeneration) && IsAccountCurrent(expectedAccountId))
            {
                ErrorMessage = ex.Message;
                _toast.Error("状态设置失败");
            }
        }
        finally
        {
            if (statusGen == Volatile.Read(ref _statusGeneration))
            {
                IsSettingStatus = false;
            }
        }
    }

    private async Task LoadStatusAsync(long loadGen, Guid? expectedAccountId)
    {
        var statusGen = Volatile.Read(ref _statusGeneration);
        try
        {
            var status = await _api.GetMyStatusAsync().ConfigureAwait(true);
            if (loadGen != Volatile.Read(ref _loadGeneration)
                || statusGen != Volatile.Read(ref _statusGeneration)
                || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            ApplyStatusUi(status);
            SelectedAttitudeIndex = (int)status.Attitude;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            if (loadGen != Volatile.Read(ref _loadGeneration)
                || statusGen != Volatile.Read(ref _statusGeneration)
                || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            StatusText = "状态未知";
            StatusDetail = string.Empty;
        }
    }

    private async Task LoadCheckInInfoAsync(long loadGen, Guid? expectedAccountId)
    {
        var checkInGen = Volatile.Read(ref _checkInGeneration);
        if (TryLoadTodayCheckInCache(expectedAccountId, out var cached) && cached is not null)
        {
            if (loadGen == Volatile.Read(ref _loadGeneration)
                && checkInGen == Volatile.Read(ref _checkInGeneration)
                && IsAccountCurrent(expectedAccountId))
            {
                ApplyCheckInResult(cached, justCheckedIn: false);
            }

            return;
        }

        try
        {
            var result = await _api.GetCheckInAsync().ConfigureAwait(true);
            if (loadGen != Volatile.Read(ref _loadGeneration)
                || checkInGen != Volatile.Read(ref _checkInGeneration)
                || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            if (result is null)
            {
                CheckInSummary = "今日尚未签到";
                FortuneText = string.Empty;
                return;
            }

            SaveCheckInCache(result, expectedAccountId);
            ApplyCheckInResult(result, justCheckedIn: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            if (loadGen != Volatile.Read(ref _loadGeneration)
                || checkInGen != Volatile.Read(ref _checkInGeneration)
                || !IsAccountCurrent(expectedAccountId))
            {
                return;
            }

            CheckInSummary = "无法获取签到信息";
            FortuneText = string.Empty;
        }
    }

    private void ApplyCheckInResult(SnCheckInResult result, bool justCheckedIn)
    {
        var levelName = result.Level.ToString();
        CheckInSummary =
            $"{(justCheckedIn ? "签到成功" : "今日已签到")} · 运势等级 {levelName}\n" +
            $"奖励积分：{result.RewardPoints?.ToString("0.##") ?? "—"} · 经验：{result.RewardExperience?.ToString() ?? "—"}";

        var fortune = result.FortuneReport;
        if (fortune is null)
        {
            FortuneText = result.Tips is { Count: > 0 }
                ? string.Join("\n", result.Tips.Select(t => $"· {t.Title}: {t.Content}"))
                : string.Empty;
            return;
        }

        FortuneText = string.Join("\n", new[]
        {
            fortune.Summary is null ? null : $"摘要：{fortune.Summary}",
            fortune.Poem is null ? null : $"诗词：{fortune.Poem}",
            fortune.LuckyColor is null ? null : $"幸运色：{fortune.LuckyColor}",
            fortune.LuckyDirection is null ? null : $"方位：{fortune.LuckyDirection}",
            fortune.Career is null ? null : $"事业：{fortune.Career}",
            fortune.Love is null ? null : $"感情：{fortune.Love}",
            fortune.Health is null ? null : $"健康：{fortune.Health}",
        }.Where(s => s is not null)!);
    }

    private bool TryLoadTodayCheckInCache(Guid? expectedAccountId, out SnCheckInResult? result)
    {
        result = null;
        var accountId = expectedAccountId ?? _account?.Id ?? _authService.CurrentAccount?.Id ?? Guid.Empty;
        if (accountId == Guid.Empty
            || !OfflineCache.TryGetJson<CachedDailyCheckIn>(CheckInCacheKey(accountId), out var cached)
            || cached?.Result is null
            || !string.Equals(cached.LocalDate, DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.Ordinal))
        {
            return false;
        }

        result = cached.Result;
        return true;
    }

    private void SaveCheckInCache(SnCheckInResult result, Guid? fallbackAccountId = null)
    {
        var accountId = result.AccountId != Guid.Empty
            ? result.AccountId
            : fallbackAccountId ?? _account?.Id ?? _authService.CurrentAccount?.Id ?? Guid.Empty;
        if (accountId == Guid.Empty)
        {
            return;
        }

        OfflineCache.SetJsonInBackground(
            CheckInCacheKey(accountId),
            new CachedDailyCheckIn
            {
                LocalDate = DateTime.Now.ToString("yyyy-MM-dd"),
                Result = result,
            },
            CheckInCacheTtl);
    }

    private static string CheckInCacheKey(Guid accountId) => $"{CheckInCacheKeyPrefix}{accountId:N}";

    private sealed class CachedDailyCheckIn
    {
        public string LocalDate { get; set; } = string.Empty;

        public SnCheckInResult? Result { get; set; }
    }

    private void ApplyStatusUi(SnAccountStatus status)
    {
        StatusText = status.Attitude switch
        {
            StatusAttitude.Online => "在线",
            StatusAttitude.Idle => "离开",
            StatusAttitude.DoNotDisturb => "请勿打扰",
            _ => FirstNonEmpty(status.Label) ?? "状态",
        };

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(status.Label) && status.Label != StatusText)
        {
            parts.Add(status.Label!);
        }

        if (!string.IsNullOrWhiteSpace(status.Symbol))
        {
            parts.Add(status.Symbol!);
        }

        parts.Add(status.IsOnline ? "在线标记" : "离线标记");
        if (status.IsIdle)
        {
            parts.Add("空闲中");
        }

        StatusDetail = string.Join(" · ", parts);
    }

    private void ApplyAccountUi(SnAccount? me, SnAccountProfile? profile)
    {
        var nick = FirstNonEmpty(me?.Nick, me?.Name) ?? "用户";
        DisplayName = nick;
        Handle = string.IsNullOrWhiteSpace(me?.Name) ? "—" : $"@{me!.Name}";
        Bio = string.IsNullOrWhiteSpace(profile?.Bio) ? "（暂无简介）" : profile!.Bio!;
        Meta = $"Lv{profile?.Level ?? 0} · 经验 {profile?.Experience ?? 0} · Perk {me?.PerkLevel ?? 0}";
        AvatarUrl = CloudFileUrlHelper.Resolve(profile?.Picture);
        _currentPictureId = CloudFileUrlHelper.ResolveFileId(profile?.Picture);
        Initials = string.IsNullOrWhiteSpace(nick) ? "?" : nick.Trim()[..1].ToUpperInvariant();
    }

    private void ApplyCachedFallback()
    {
        var cached = _authService.CurrentAccount;
        if (cached is null)
        {
            return;
        }

        ApplyAccountUi(cached, cached.Profile);
    }

    private void BeginBusy()
        => IsBusy = Interlocked.Increment(ref _busyOperations) > 0;

    private void EndBusy()
        => IsBusy = Math.Max(0, Interlocked.Decrement(ref _busyOperations)) > 0;

    private bool IsAccountCurrent(Guid? expectedAccountId)
    {
        if (!_authService.IsAuthenticated)
        {
            return false;
        }

        if (expectedAccountId is null || expectedAccountId == Guid.Empty)
        {
            return true;
        }

        var currentId = _authService.CurrentAccount?.Id;
        return currentId is null || currentId == expectedAccountId;
    }

    private static string? FirstNonEmpty(params ReadOnlySpan<string?> values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
