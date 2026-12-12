namespace SolarWin.Services;

/// <summary>Binds media work and cache publication to the authenticated account that started it.</summary>
public sealed class MediaSession(
    AuthSessionGate session,
    ITokenStorage tokens,
    Func<Guid?> authenticatedAccount,
    Func<Guid?> activeAccount)
{
    internal readonly record struct Scope(long Version, Guid? AccountId)
    {
        public string DirectoryName => AccountId?.ToString("N") ?? "anonymous";
        public string OperationKey => $"{Version}:{DirectoryName}";
    }

    internal Scope? Capture()
    {
        var scope = new Scope(session.Version, CurrentAccount());
        return IsCurrent(scope) ? scope : null;
    }

    internal bool IsCurrent(Scope scope) => !session.IsTransitioning
        && scope.AccountId == CurrentAccount()
        && scope.Version == session.Version;

    internal void EnsureCurrent(Scope scope)
    {
        if (!IsCurrent(scope)) throw new OperationCanceledException("The media account session changed.");
    }

    internal CancellationTokenSource LinkCancellation(Scope scope, CancellationToken cancellationToken)
        => session.LinkCancellation(scope.Version, cancellationToken);

    internal async ValueTask<string?> GetAccessTokenAsync(Scope scope, CancellationToken cancellationToken)
    {
        await session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureCurrent(scope);
            var token = scope.AccountId.HasValue
                ? await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
                : null;
            EnsureCurrent(scope);
            return token;
        }
        finally { session.Mutex.Release(); }
    }

    internal async ValueTask<T> PublishAsync<T>(Scope scope, Func<T> publish, CancellationToken cancellationToken)
    {
        await session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(scope);
            return publish();
        }
        finally { session.Mutex.Release(); }
    }

    private Guid? CurrentAccount()
    {
        var account = authenticatedAccount();
        return account is { } id && id != Guid.Empty && activeAccount() == id ? id : null;
    }
}
