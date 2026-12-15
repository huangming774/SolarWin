using Microsoft.Win32;
using SolarWin.Helpers;

namespace SolarWin.Services;

public sealed class DeepLinkService : IDeepLinkService
{
    public event EventHandler<DeepLinkAction>? DeepLinkReceived;

    public void EnsureProtocolRegistered()
    {
        // Packaged activation is declared in Package.appxmanifest; a HKCU override
        // would shadow the package handler and survive package updates.
        try { _ = Windows.ApplicationModel.Package.Current.Id; return; }
        catch (InvalidOperationException) { }
        try
        {
            // Unpackaged: register HKCU protocol handler pointing at this exe.
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                return;
            }

            var expectedCmd = $"\"{exe}\" \"%1\"";
            using (var existingCmd = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{DeepLinkParser.ProtocolScheme}\shell\open\command"))
            {
                if (string.Equals(existingCmd?.GetValue(string.Empty) as string, expectedCmd, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{DeepLinkParser.ProtocolScheme}");
            key?.SetValue(string.Empty, "URL:Solar Network Protocol");
            key?.SetValue("URL Protocol", string.Empty);
            using var icon = key?.CreateSubKey("DefaultIcon");
            icon?.SetValue(string.Empty, $"\"{exe}\",0");
            using var cmd = key?.CreateSubKey(@"shell\open\command");
            cmd?.SetValue(string.Empty, expectedCmd);
        }
        catch
        {
            // Non-fatal (no admin rights etc.)
        }
    }

    public DeepLinkAction HandleUri(string? uri)
    {
        var action = DeepLinkParser.Parse(uri);
        try
        {
            DeepLinkReceived?.Invoke(this, action);
        }
        catch
        {
            // listeners must not break activation
        }

        return action;
    }
}
