using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class LoginViewModel : ObservableObject
{
    private readonly IAuthService _authService;
    private CancellationTokenSource? _loginCts;
    private Guid _mfaChallengeId;
    private Guid _selectedFactorId;
    private int _qrUiGeneration;

    public LoginViewModel(IAuthService authService)
    {
        _authService = authService;
    }

    public event EventHandler? NavigateToRegister;
    public event EventHandler? NavigateToRecover;

    [ObservableProperty]
    public partial string Account { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    public partial bool IsBusy { get; set; }

    public bool IsNotBusy => !IsBusy;

    public bool CanCancel => IsBusy || IsMfaRequired;

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    // —— MFA ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPasswordForm))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    public partial bool IsMfaRequired { get; set; }

    [ObservableProperty]
    public partial string? MfaHint { get; set; }

    [ObservableProperty]
    public partial string FactorCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedFactorLabel { get; set; }

    [ObservableProperty]
    public partial bool CanRequestCode { get; set; }

    [ObservableProperty]
    public partial bool ShowInAppWait { get; set; }

    public ObservableCollection<FactorOptionItem> FactorOptions { get; } = [];

    // —— QR ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPasswordForm))]
    public partial bool IsQrMode { get; set; }

    [ObservableProperty]
    public partial string? QrData { get; set; }

    [ObservableProperty]
    public partial string? QrStatusText { get; set; }

    /// <summary>Rendered QR for phone camera scan (solian://auth/qr/…).</summary>
    [ObservableProperty]
    public partial BitmapImage? QrImage { get; set; }

    /// <summary>Primary password form visible when not in MFA / QR mode.</summary>
    public bool ShowPasswordForm => !IsMfaRequired && !IsQrMode;

    public event EventHandler? LoginSucceeded;

    [RelayCommand]
    private async Task LoginAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        ClearQrUi();

        if (string.IsNullOrWhiteSpace(Account) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "请输入账户名和密码。";
            return;
        }

        using var cts = BeginBusy();
        try
        {
            StatusMessage = "正在登录（Padlock 挑战）…";

            _ = await _authService.LoginAsync(Account.Trim(), Password, cts.Token).ConfigureAwait(true);
            if (!OwnsOperation(cts)) return;

            StatusMessage = "登录成功";
            Password = string.Empty;
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (MultiFactorRequiredException mfa)
        {
            if (!OwnsOperation(cts)) return;
            EnterMfa(mfa);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "已取消登录。";
            StatusMessage = null;
        }
        catch (SolarApiException ex)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = MapApiError(ex);
            StatusMessage = null;
        }
        catch (HttpRequestException)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "网络错误，请检查网络连接后重试。";
            StatusMessage = null;
        }
        catch (OperationCanceledException)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "请求超时，请稍后重试。";
            StatusMessage = null;
        }
        catch (Exception)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "登录失败，请稍后重试。";
            StatusMessage = null;
        }
        finally
        {
            EndBusy(cts);
        }
    }

    [RelayCommand]
    private async Task SubmitFactorAsync()
    {
        ErrorMessage = null;

        if (_mfaChallengeId == Guid.Empty || _selectedFactorId == Guid.Empty)
        {
            ErrorMessage = "请选择验证方式。";
            return;
        }

        if (string.IsNullOrWhiteSpace(FactorCode))
        {
            ErrorMessage = "请输入验证码。";
            return;
        }

        using var cts = BeginBusy();
        try
        {
            StatusMessage = "正在提交验证…";
            _ = await _authService
                .CompleteFactorAsync(_mfaChallengeId, _selectedFactorId, FactorCode.Trim(), cts.Token)
                .ConfigureAwait(true);
            if (!OwnsOperation(cts)) return;

            ClearMfa();
            Password = string.Empty;
            StatusMessage = "登录成功";
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (MultiFactorRequiredException mfa)
        {
            if (!OwnsOperation(cts)) return;
            EnterMfa(mfa);
            StatusMessage = "还需要一步验证。";
        }
        catch (OperationCanceledException)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "已取消。";
            StatusMessage = null;
        }
        catch (SolarApiException ex)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = MapApiError(ex);
            StatusMessage = null;
        }
        catch (Exception)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "验证失败，请重试。";
            StatusMessage = null;
        }
        finally
        {
            EndBusy(cts);
        }
    }

    [RelayCommand]
    private async Task RequestFactorCodeAsync()
    {
        ErrorMessage = null;
        if (_mfaChallengeId == Guid.Empty || _selectedFactorId == Guid.Empty)
        {
            return;
        }

        using var cts = BeginBusy();
        try
        {
            StatusMessage = "正在发送验证码…";
            await _authService.RequestFactorCodeAsync(_mfaChallengeId, _selectedFactorId, cts.Token)
                .ConfigureAwait(true);
            if (!OwnsOperation(cts)) return;
            StatusMessage = "验证码已发送，请查收邮箱或短信。";
        }
        catch (SolarApiException ex)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = MapApiError(ex);
            StatusMessage = null;
        }
        catch (Exception)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "发送验证码失败。";
            StatusMessage = null;
        }
        finally
        {
            EndBusy(cts);
        }
    }

    [RelayCommand]
    private async Task WaitInAppApprovalAsync()
    {
        ErrorMessage = null;
        if (_mfaChallengeId == Guid.Empty)
        {
            return;
        }

        using var cts = BeginBusy();
        try
        {
            StatusMessage = "请在已登录的设备上批准本次登录…";
            _ = await _authService.WaitForChallengeCompletionAsync(_mfaChallengeId, cts.Token)
                .ConfigureAwait(true);
            if (!OwnsOperation(cts)) return;

            ClearMfa();
            Password = string.Empty;
            StatusMessage = "登录成功";
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "已取消等待。";
            StatusMessage = null;
        }
        catch (SolarApiException ex)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = MapApiError(ex);
            StatusMessage = null;
        }
        catch (Exception)
        {
            if (!OwnsOperation(cts)) return;
            ErrorMessage = "等待确认失败。";
            StatusMessage = null;
        }
        finally
        {
            EndBusy(cts);
        }
    }

    [RelayCommand]
    private void SelectFactor(FactorOptionItem? item)
    {
        if (item is null)
        {
            return;
        }

        _selectedFactorId = item.Id;
        SelectedFactorLabel = item.Label;
        CanRequestCode = item.CanRequestCode;
        ShowInAppWait = item.IsInApp;
        FactorCode = string.Empty;
        StatusMessage = item.IsInApp
            ? "请在已登录设备上确认，或点击下方「等待确认」。"
            : item.CanRequestCode
                ? "可先点击「发送验证码」，再输入收到的代码。"
                : "请输入验证器中的 6 位数字或恢复码。";
    }

    [RelayCommand]
    private async Task LoginWithQrAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        ClearMfa();

        using var cts = BeginBusy();
        try
        {
            await UiDispatcher.RunAsync(() =>
            {
                IsQrMode = true;
                QrImage = null;
                QrData = null;
                QrStatusText = "正在生成二维码…";
                StatusMessage = "请使用已登录的手机 Solar / Solian App 扫描二维码";
            });

            _ = await _authService.LoginWithQrAsync(qr =>
            {
                if (OwnsOperation(cts)) OnQrGenerated(qr);
            }, cts.Token).ConfigureAwait(true);
            if (!OwnsOperation(cts)) return;

            await UiDispatcher.RunAsync(() =>
            {
                if (!OwnsOperation(cts)) return;
                ClearQrUi();
                StatusMessage = "扫码登录成功";
                LoginSucceeded?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!OwnsOperation(cts)) return;
            await UiDispatcher.RunAsync(() =>
            {
                ErrorMessage = "已取消扫码登录。";
                StatusMessage = null;
                ClearQrUi();
            });
        }
        catch (SolarApiException ex)
        {
            if (!OwnsOperation(cts)) return;
            await UiDispatcher.RunAsync(() =>
            {
                ErrorMessage = MapApiError(ex);
                StatusMessage = null;
                ClearQrUi();
            });
        }
        catch (Exception ex)
        {
            if (!OwnsOperation(cts)) return;
            await UiDispatcher.RunAsync(() =>
            {
                ErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? "扫码登录失败。" : ex.Message;
                StatusMessage = null;
                ClearQrUi();
            });
        }
        finally
        {
            EndBusy(cts);
        }
    }

    [RelayCommand]
    private void CancelLogin()
    {
        var canceled = _loginCts;
        _loginCts = null;
        try
        {
            canceled?.Cancel();
        }
        catch
        {
            // ignore
        }

        ClearMfa();
        ClearQrUi();
        StatusMessage = null;
        ErrorMessage = "已取消。";
        IsBusy = false;
    }

    [RelayCommand]
    private void GoRegister() => NavigateToRegister?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void GoRecover() => NavigateToRecover?.Invoke(this, EventArgs.Empty);

    private void EnterMfa(MultiFactorRequiredException mfa)
    {
        IsMfaRequired = true;
        _mfaChallengeId = mfa.ChallengeId;
        FactorOptions.Clear();
        FactorCode = string.Empty;

        foreach (var f in mfa.Factors)
        {
            if (f.Type is AccountAuthFactorType.Passkey)
            {
                continue;
            }

            FactorOptions.Add(new FactorOptionItem(f));
        }

        MfaHint =
            $"需要额外验证（剩余 {mfa.Challenge.StepRemain}/{Math.Max(1, mfa.Challenge.StepTotal)} 步）。请选择一种方式：";

        var first = FactorOptions.FirstOrDefault();
        if (first is not null)
        {
            SelectFactor(first);
        }
        else
        {
            SelectedFactorLabel = null;
            CanRequestCode = false;
            ShowInAppWait = false;
            ErrorMessage = "没有可用的第二因素。请在其他设备上批准，或联系支持。";
        }

        StatusMessage = null;
        OnPropertyChanged(nameof(ShowPasswordForm));
    }

    private void ClearMfa()
    {
        IsMfaRequired = false;
        _mfaChallengeId = Guid.Empty;
        _selectedFactorId = Guid.Empty;
        FactorOptions.Clear();
        FactorCode = string.Empty;
        MfaHint = null;
        SelectedFactorLabel = null;
        CanRequestCode = false;
        ShowInAppWait = false;
        OnPropertyChanged(nameof(ShowPasswordForm));
    }

    private void ClearQrUi()
    {
        _qrUiGeneration++;
        IsQrMode = false;
        QrData = null;
        QrStatusText = null;
        QrImage = null;
        OnPropertyChanged(nameof(ShowPasswordForm));
    }

    private void OnQrGenerated(QrGenerateResponse qr)
    {
        var payload = string.IsNullOrWhiteSpace(qr.QrData)
            ? $"solian://auth/qr/{qr.QrChallengeId:D}"
            : qr.QrData.Trim();

        var expires = qr.ExpiresAt?.ToLocalTime().ToString("t")
            ?? (qr.ExpiresInSeconds > 0 ? $"{qr.ExpiresInSeconds} 秒后" : "—");

        // Encode PNG off the UI thread; assign BitmapImage on the UI thread.
        byte[]? png = null;
        try
        {
            png = QrCodeImageHelper.CreatePng(payload);
        }
        catch
        {
            // Image render failed — still show raw payload for debugging.
        }

        var generation = ++_qrUiGeneration;
        var pngBytes = png;

        RunOnUi(() =>
        {
            if (generation != _qrUiGeneration)
            {
                return;
            }

            IsQrMode = true;
            QrData = payload;
            QrStatusText = $"请用手机 App 扫描下方二维码（有效至 {expires}）";
            StatusMessage = "等待手机确认扫码登录…";
            OnPropertyChanged(nameof(ShowPasswordForm));

            if (pngBytes is null)
            {
                QrImage = null;
                ErrorMessage = "二维码图像生成失败，可尝试复制下方链接到手机打开。";
                return;
            }

            _ = ApplyQrImageAsync(generation, pngBytes);
        });
    }

    private async Task ApplyQrImageAsync(int generation, byte[] pngBytes)
    {
        try
        {
            var image = await QrCodeImageHelper.ToBitmapImageAsync(pngBytes).ConfigureAwait(true);
            if (generation != _qrUiGeneration)
            {
                return;
            }

            QrImage = image;
        }
        catch (Exception ex)
        {
            if (generation != _qrUiGeneration)
            {
                return;
            }

            QrImage = null;
            ErrorMessage = "二维码图像显示失败：" + ex.Message;
        }
    }

    private static async void RunOnUi(Action action)
    {
        try { await UiDispatcher.RunAsync(action); }
        catch (OperationCanceledException) { /* dispatcher is shutting down */ }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private CancellationTokenSource BeginBusy()
    {
        _loginCts?.Cancel();
        // Each operation owns disposal through its using scope. A superseded operation
        // may still be registering cancellation callbacks while it unwinds.
        _loginCts = new CancellationTokenSource();
        IsBusy = true;
        return _loginCts;
    }

    private void EndBusy(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_loginCts, cts))
        {
            _loginCts = null;
            IsBusy = false;
        }
    }

    private bool OwnsOperation(CancellationTokenSource cts) =>
        ReferenceEquals(_loginCts, cts) && !cts.IsCancellationRequested;

    private static string MapApiError(SolarApiException ex)
    {
        // Prefer parsed server message from ApiMessage / ResponseBody.
        var server = ex.ApiMessage ?? ApiErrorParser.TryGetMessage(ex.ResponseBody);

        if (!string.IsNullOrWhiteSpace(server))
        {
            if (server.Contains("Account was not found", StringComparison.OrdinalIgnoreCase)
                || server.Contains("AUTH_ACCOUNT_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
            {
                return "账户不存在。";
            }

            if (server.Contains("password", StringComparison.OrdinalIgnoreCase)
                || server.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || server.Contains("AUTH_FACTOR", StringComparison.OrdinalIgnoreCase))
            {
                return $"密码错误或验证失败。\n{server}";
            }

            // Full message including HTTP context when useful
            if (ex.StatusCode is HttpStatusCode.BadRequest)
            {
                return $"请求被拒绝 (400)。\n{server}";
            }

            return server;
        }

        if (ex.Message.Contains("账户不存在", StringComparison.Ordinal)
            || ex.StatusCode is HttpStatusCode.NotFound)
        {
            return "账户不存在。";
        }

        if (ex.Message.Contains("密码错误", StringComparison.Ordinal)
            || ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return "密码错误。";
        }

        if (ex.StatusCode is HttpStatusCode.BadRequest)
        {
            return "请求被拒绝 (400)。请检查账号密码，或改用扫码登录。";
        }

        if (ex.StatusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout)
        {
            return "网络错误，服务器暂时不可用。";
        }

        if (!string.IsNullOrWhiteSpace(ex.Message)
            && !ex.Message.Contains("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return ex.Message;
        }

        return "登录失败，请检查账户与密码。";
    }
}

/// <summary>UI option for a challenge factor during MFA.</summary>
public sealed class FactorOptionItem
{
    public FactorOptionItem(SnAccountAuthFactor factor)
    {
        Id = factor.Id;
        Type = factor.Type;
        Label = factor.TypeDisplayName;
        CanRequestCode = factor.Type is AccountAuthFactorType.Email or AccountAuthFactorType.PhoneCode;
        IsInApp = factor.Type is AccountAuthFactorType.InApp;
    }

    public Guid Id { get; }

    public AccountAuthFactorType Type { get; }

    public string Label { get; }

    public bool CanRequestCode { get; }

    public bool IsInApp { get; }
}
