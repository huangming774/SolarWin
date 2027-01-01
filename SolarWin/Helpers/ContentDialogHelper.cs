using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SolarWin.Helpers;

/// <summary>
/// Serializes <see cref="ContentDialog.ShowAsync()"/> calls so rapid double-clicks or overlapping UI triggers
/// cannot crash WinUI with a duplicate active dialog exception on the same <see cref="XamlRoot"/>.
/// </summary>
public static class ContentDialogHelper
{
    private static readonly SemaphoreSlim DialogGate = new(1, 1);

    public static async Task<ContentDialogResult> ShowSafeAsync(this ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        dialog.XamlRoot ??= (App.Window?.Content as FrameworkElement)?.XamlRoot;
        if (dialog.XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        if (!await DialogGate.WaitAsync(0).ConfigureAwait(true))
        {
            return ContentDialogResult.None;
        }

        try
        {
            return await dialog.ShowAsync();
        }
        catch (COMException)
        {
            // Another ContentDialog is already open on this XamlRoot.
            return ContentDialogResult.None;
        }
        catch (InvalidOperationException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            DialogGate.Release();
        }
    }
}
