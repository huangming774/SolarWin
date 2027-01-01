using SolarWin.Services;
using SolarWin.ViewModels;

namespace SolarWin.Helpers;

/// <summary>
/// Batch-resolves unresolved <c>:prefix+slug:</c> sticker slots across a list of <see cref="PostItemViewModel"/>
/// rows and publishes the resolved DysonFS file ids back on the UI dispatcher.
/// </summary>
internal static class PostStickerHydrator
{
    public static Task HydrateSingleAsync(
        IStickerResolverService resolver,
        PostItemViewModel? item,
        CancellationToken cancellationToken = default)
        => item is null
            ? Task.CompletedTask
            : HydrateAsync(resolver, (PostItemViewModel[])[item], cancellationToken);

    public static async Task HydrateAsync(
        IStickerResolverService resolver,
        IReadOnlyList<PostItemViewModel> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        List<string>? missing = null;
        for (var i = 0; i < items.Count; i++)
        {
            items[i].CollectUnresolvedStickerPlaceholders(ref missing);
        }

        if (missing is null || missing.Count == 0)
        {
            return;
        }

        try
        {
            var resolved = await resolver.ResolveAsync(missing, cancellationToken).ConfigureAwait(false);
            if (resolved.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            void Apply()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                for (var i = 0; i < items.Count; i++)
                {
                    items[i].ApplyResolvedStickers(resolved);
                }
            }

            if (App.DispatcherQueue is { } dq)
            {
                await UiDispatcher.RunAsync(dq, Apply).ConfigureAwait(false);
            }
            else
            {
                Apply();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by tab switch / navigation / account change.
        }
    }
}
