using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class MainPageViewModel : ObservableObject
{
    private readonly IAuthService _authService;

    public MainPageViewModel(IAuthService authService)
    {
        _authService = authService;
        RefreshAccountDisplay();
        _authService.AuthenticationStateChanged += OnAuthenticationStateChanged;
    }

    /// <summary>Detach from the singleton auth service so this transient VM can be collected.</summary>
    public void Detach() => _authService.AuthenticationStateChanged -= OnAuthenticationStateChanged;

    private void OnAuthenticationStateChanged(object? sender, EventArgs e) => RefreshAccountDisplay();

    [ObservableProperty]
    public partial string Greeting { get; set; } = "Solar Network";

    [ObservableProperty]
    public partial string AccountSummary { get; set; } = "未登录";

    public event EventHandler? LoggedOut;

    [RelayCommand]
    private async Task LogoutAsync()
    {
        try
        {
            await _authService.LogoutAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        LoggedOut?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshAccountDisplay()
    {
        var account = _authService.CurrentAccount;
        if (account is null || !_authService.IsAuthenticated)
        {
            Greeting = "Solar Network";
            AccountSummary = "未登录";
            return;
        }

        var displayName = !string.IsNullOrWhiteSpace(account.Nick)
            ? account.Nick
            : !string.IsNullOrWhiteSpace(account.Name)
                ? account.Name
                : "用户";
        Greeting = $"你好，{displayName}";
        AccountSummary = $"@{account.Name} · Lv{account.Profile?.Level ?? 0} · Perk {account.PerkLevel}";
    }
}
