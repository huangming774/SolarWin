using System.Buffers;

namespace SolarWin.ViewModels;

/// <summary>Pure helpers for post author identity (no WinUI dependency).</summary>
public static class PostItemHandleRules
{
    private static readonly SearchValues<char> AllowedHandleChars =
        SearchValues.Create("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_-.");

    /// <summary>
    /// Account/publisher handles are latin slug-like. Chinese nicknames must not hit /stargate/accounts/{name}.
    /// Uses zero-allocation <see cref="ReadOnlySpan{T}"/> + SIMD <see cref="SearchValues{T}"/>.
    /// </summary>
    public static bool LooksLikeAccountHandle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var span = value.AsSpan().Trim().TrimStart('@');
        return span.Length is >= 1 and <= 64
               && span.IndexOfAnyExcept(AllowedHandleChars) < 0;
    }
}
