using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Models;

// JsonSerializer used for accounts.json persistence.

namespace SolarWin.Services;

public sealed class AccountSessionService : IAccountSessionService
{
    private const string ActiveIdKey = "ActiveAccountId";
    private readonly ITokenStorage _tokens;
    private readonly IAccountDbContextFactory _accountDb;
    private readonly IChatWritePump _writePump;
    private readonly IChatDataCache _chatCache;
    private readonly IServiceProvider _services;
    private readonly object _sync = new();
    private List<SavedAccountProfile>? _profiles;

    public AccountSessionService(
        ITokenStorage tokens,
        IAccountDbContextFactory accountDb,
        IChatWritePump writePump,
        IChatDataCache chatCache,
        IServiceProvider services)
    {
        _tokens = tokens;
        _accountDb = accountDb;
        _writePump = writePump;
        _chatCache = chatCache;
        _services = services;
        if (Guid.TryParse(SettingsStore.GetString(ActiveIdKey), out var id))
        {
            ActiveAccountId = id;
        }
    }

    public Guid? ActiveAccountId { get; private set; }

    public IChatAccountWriter? LocalChatWriter => _writePump.CurrentWriter;

    public IReadOnlyList<SavedAccountProfile> GetProfiles()
    {
        lock (_sync)
        {
            return EnsureProfilesLoaded_NoLock().OrderByDescending(p => p.LastUsedAt).ToList();
        }
    }

    public async Task RememberProfileAsync(SnAccount account, CancellationToken cancellationToken = default)
    {
        if (account.Id == Guid.Empty)
        {
            return;
        }

        if (_accountDb.BoundAccountId != account.Id)
            await _writePump.CompleteAndDrainAsync(cancellationToken).ConfigureAwait(false);

        // Move current active tokens into per-account vault slot.
        if (_tokens is IMultiAccountTokenStorage multi)
        {
            await multi.SaveActiveSlotToAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            await multi.SetActiveAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
        }

        ActiveAccountId = account.Id;
        SettingsStore.SetString(ActiveIdKey, account.Id.ToString("D"));

        lock (_sync)
        {
            var profiles = EnsureProfilesLoaded_NoLock();
            var existing = profiles.FirstOrDefault(p => p.AccountId == account.Id);
            if (existing is null)
            {
                existing = new SavedAccountProfile { AccountId = account.Id };
                profiles.Add(existing);
            }

            existing.Name = account.Name;
            existing.Nick = account.Nick;
            existing.LastUsedAt = DateTimeOffset.UtcNow;
            PersistProfiles_NoLock();
        }

        // Offline cache me (offload NTFS write off UI/sign-in critical path).
        OfflineCache.SetJsonInBackground($"account_me_{account.Id:N}", account, TimeSpan.FromDays(14));

        // Local SQLite bind + background migrate; start write pump (Phase 1–2).
        _accountDb.Bind(account.Id);
        _chatCache.BindAccount(account.Id);
        _writePump.EnsureRunning();
    }

    public async Task SwitchToAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty)
        {
            throw new ArgumentException("accountId invalid", nameof(accountId));
        }

        if (_tokens is not IMultiAccountTokenStorage multi)
        {
            throw new InvalidOperationException("Token storage does not support multi-account.");
        }

        // Drain dual-write queue for the previous account before rebinding the db file.
        await _writePump.CompleteAndDrainAsync(cancellationToken).ConfigureAwait(false);

        // Snapshot current active into its slot
        if (ActiveAccountId is { } cur && cur != Guid.Empty)
        {
            await multi.SaveActiveSlotToAccountAsync(cur, cancellationToken).ConfigureAwait(false);
        }

        await multi.LoadAccountIntoActiveSlotAsync(accountId, cancellationToken).ConfigureAwait(false);
        await multi.SetActiveAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        ActiveAccountId = accountId;
        SettingsStore.SetString(ActiveIdKey, accountId.ToString("D"));

        // Drop the previous account's decoded bitmaps (avatars / thumbnails).
        ClearImageCaches();

        lock (_sync)
        {
            var p = EnsureProfilesLoaded_NoLock().FirstOrDefault(x => x.AccountId == accountId);
            if (p is not null)
            {
                p.LastUsedAt = DateTimeOffset.UtcNow;
                PersistProfiles_NoLock();
            }
        }

        _accountDb.Switch(accountId);
        _chatCache.BindAccount(accountId);
        _writePump.EnsureRunning();
    }

    public async Task RemoveAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (_tokens is IMultiAccountTokenStorage multi)
        {
            await multi.ClearAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        OfflineCache.Remove($"account_me_{accountId:N}");
        OfflineCache.Remove($"chat_rooms_{accountId:N}");
        OfflineCache.Remove($"daily_check_in_v1_{accountId:N}");
        HomeCacheKeys.RemoveAll(accountId);

        // Stop writing into the file we are about to delete.
        if (_accountDb.BoundAccountId == accountId)
        {
            await _writePump.CompleteAndDrainAsync(cancellationToken).ConfigureAwait(false);
            _chatCache.BindAccount(null);
        }

        // Drop per-account SQLite file(s).
        _accountDb.Remove(accountId);

        lock (_sync)
        {
            EnsureProfilesLoaded_NoLock().RemoveAll(p => p.AccountId == accountId);
            PersistProfiles_NoLock();
        }

        if (ActiveAccountId == accountId)
        {
            ActiveAccountId = null;
            SettingsStore.SetString(ActiveIdKey, string.Empty);
            await _tokens.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task OnLoggedOutAsync(bool removeProfile, CancellationToken cancellationToken = default)
    {
        await _writePump.CompleteAndDrainAsync(cancellationToken).ConfigureAwait(false);
        _chatCache.BindAccount(null);
        var id = ActiveAccountId;
        await _tokens.ClearAsync(cancellationToken).ConfigureAwait(false);
        if (_tokens is IMultiAccountTokenStorage multi && id is { } aid && aid != Guid.Empty)
        {
            await multi.ClearAccountAsync(aid, cancellationToken).ConfigureAwait(false);
        }

        if (removeProfile && id is { } rid)
        {
            await RemoveAsync(rid, cancellationToken).ConfigureAwait(false);
        }

        ActiveAccountId = null;
        SettingsStore.SetString(ActiveIdKey, string.Empty);
        ClearImageCaches();
    }

    /// <summary>Decoded bitmaps are account-scoped data; drop both bounded caches on logout/switch.</summary>
    private void ClearImageCaches()
    {
        try
        {
            _services.GetService<DysonFileImageLoader>()?.Clear();
        }
        catch
        {
            // best-effort
        }
    }

    private List<SavedAccountProfile> EnsureProfilesLoaded_NoLock()
    {
        if (_profiles is not null)
        {
            return _profiles;
        }

        try
        {
            AppPaths.EnsureDirectories();
            if (!File.Exists(AppPaths.AccountsFilePath))
            {
                _profiles = [];
                return _profiles;
            }

            var json = File.ReadAllText(AppPaths.AccountsFilePath);
            _profiles = JsonSerializer.Deserialize<List<SavedAccountProfile>>(json, JsonDefaults.Options) ?? [];
        }
        catch
        {
            _profiles = [];
        }

        return _profiles;
    }

    private void PersistProfiles_NoLock()
    {
        try
        {
            var profiles = EnsureProfilesLoaded_NoLock();
            AppPaths.EnsureDirectories();
            File.WriteAllText(
                AppPaths.AccountsFilePath,
                JsonSerializer.Serialize(profiles, JsonDefaults.Options));
        }
        catch
        {
            // ignore
        }
    }
}
