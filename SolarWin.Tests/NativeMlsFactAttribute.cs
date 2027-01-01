using System.Runtime.InteropServices;

namespace SolarWin.Tests;

internal static class MlsNativeTestGuard
{
    internal const string RequireNativeEnvVar = "SOLARWIN_REQUIRE_NATIVE_MLS_TESTS";
    internal const string NativeDllFileName = "SolarWin.Mls.Native.dll";

    internal static bool RequireNativeTests =>
        string.Equals(
            Environment.GetEnvironmentVariable(RequireNativeEnvVar),
            "1",
            StringComparison.Ordinal);

    internal static bool IsNativeEngineAvailable(out string? unavailableReason)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            unavailableReason =
                $"Native MLS engine requires an x64 test host process (current architecture: {RuntimeInformation.ProcessArchitecture}).";
            return false;
        }

        var dllPath = Path.Combine(AppContext.BaseDirectory, NativeDllFileName);
        if (!File.Exists(dllPath))
        {
            unavailableReason =
                $"Native MLS binary '{NativeDllFileName}' was not found in '{AppContext.BaseDirectory}'.";
            return false;
        }

        unavailableReason = null;
        return true;
    }

    internal static void EnsureAvailable()
    {
        if (!IsNativeEngineAvailable(out var reason))
        {
            Assert.Fail($"{reason} ({RequireNativeEnvVar}=1 requires native MLS tests to execute.)");
        }
    }
}

/// <summary>
/// Marks a test that exercises <c>SolarWin.Mls.Native.dll</c> via P/Invoke.
/// Reports xUnit <c>Skipped</c> (never a false <c>Passed</c>) when the x64 native binary cannot run,
/// unless <c>SOLARWIN_REQUIRE_NATIVE_MLS_TESTS=1</c> is set, in which case the test executes and fails loudly.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class NativeMlsFactAttribute : FactAttribute
{
    public NativeMlsFactAttribute()
    {
        if (!MlsNativeTestGuard.RequireNativeTests
            && !MlsNativeTestGuard.IsNativeEngineAvailable(out var reason))
        {
            Skip = reason;
        }
    }
}
