using System.Security.Cryptography;
using System.Text;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class LuckinTokenStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tokenPath;

    public LuckinTokenStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SolarWinTests", "luckin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _tokenPath = Path.Combine(_tempDir, "luckin-mcp-token.dpapi");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    // Deterministic reversible envelope mimicking DPAPI protect/unprotect with magic header verification.
    private static byte[] TestProtect(byte[] plaintext)
    {
        var output = new byte[plaintext.Length + 4];
        output[0] = 0x53;
        output[1] = 0x57;
        output[2] = 0x4C;
        output[3] = 0x4B;
        for (var i = 0; i < plaintext.Length; i++)
        {
            output[i + 4] = (byte)(plaintext[i] ^ 0xA5);
        }
        return output;
    }

    private static byte[] TestUnprotect(byte[] protectedBytes)
    {
        if (protectedBytes.Length < 4
            || protectedBytes[0] != 0x53
            || protectedBytes[1] != 0x57
            || protectedBytes[2] != 0x4C
            || protectedBytes[3] != 0x4B)
        {
            throw new CryptographicException("Invalid test envelope.");
        }

        var output = new byte[protectedBytes.Length - 4];
        for (var i = 0; i < output.Length; i++)
        {
            output[i] = (byte)(protectedBytes[i + 4] ^ 0xA5);
        }
        return output;
    }

    private LuckinTokenStore CreateStore(Func<string?>? legacyReader = null, Action? legacyRemover = null)
        => new(
            TestProtect,
            TestUnprotect,
            filePath: _tokenPath,
            legacyReader: legacyReader,
            legacyRemover: legacyRemover);

    [Theory]
    [InlineData("abc123", "abc123")]
    [InlineData("  abc123 \r\n", "abc123")]
    [InlineData("Bearer abc123", "abc123")]
    [InlineData("bearer   abc123", "abc123")]
    [InlineData("Authorization: Bearer abc123", "abc123")]
    [InlineData("Bearer Bearer abc123", "abc123")]
    [InlineData("", "")]
    [InlineData("   \t\r\n ", "")]
    [InlineData(null, "")]
    public void NormalizeToken_StripsPrefixesAndOuterWhitespace(string? input, string expected)
    {
        Assert.Equal(expected, LuckinTokenStore.NormalizeToken(input));
    }

    [Fact]
    public void ValidateAndNormalizeToken_RejectsBlankAndMultilineTokens()
    {
        Assert.Throws<ArgumentException>(() => LuckinTokenStore.ValidateAndNormalizeToken("   "));
        Assert.Throws<ArgumentException>(() => LuckinTokenStore.ValidateAndNormalizeToken("line1\nline2"));
        Assert.Throws<ArgumentException>(() => LuckinTokenStore.ValidateAndNormalizeToken("Bearer line1\r\nline2"));
    }

    [Theory]
    [InlineData(null, true, LuckinTokenStore.DefaultEndpoint)]
    [InlineData("", true, LuckinTokenStore.DefaultEndpoint)]
    [InlineData("   ", true, LuckinTokenStore.DefaultEndpoint)]
    [InlineData("https://gwmcp.lkcoffee.com/order/user/mcp", true, "https://gwmcp.lkcoffee.com/order/user/mcp")]
    [InlineData("http://127.0.0.1:8080/mcp", true, "http://127.0.0.1:8080/mcp")]
    [InlineData("not-a-url", false, LuckinTokenStore.DefaultEndpoint)]
    [InlineData("ftp://example.com/mcp", false, LuckinTokenStore.DefaultEndpoint)]
    public void TryNormalizeEndpoint_ValidatesAndDefaults(string? input, bool expectedOk, string expectedEndpoint)
    {
        var ok = LuckinTokenStore.TryNormalizeEndpoint(input, out var normalized, out var error);

        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedEndpoint, normalized);
        if (expectedOk)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void SaveGetClear_PersistsLongTokenEncryptedAcrossInstances()
    {
        // Exceeds Windows PasswordVault's ~512-byte blob limit to prove file store handles arbitrary token lengths.
        var longSecret = "lk_" + new string('A', 1200) + "_end";
        var legacyRemovedCount = 0;

        var writer = CreateStore(legacyRemover: () => legacyRemovedCount++);
        var saved = writer.SaveToken($"  Bearer {longSecret} \r\n");

        Assert.Equal(longSecret, saved);
        Assert.Equal(1, legacyRemovedCount);
        Assert.True(File.Exists(_tokenPath));

        // Verify the on-disk file is protected and does not contain plaintext.
        var diskText = Encoding.UTF8.GetString(File.ReadAllBytes(_tokenPath));
        Assert.DoesNotContain(longSecret, diskText, StringComparison.Ordinal);

        // Simulate app restart with a fresh store instance.
        var reader = CreateStore();
        Assert.True(reader.HasToken());
        Assert.Equal(longSecret, reader.GetToken());

        // Clear removes file and invokes legacy cleanup.
        reader.ClearToken();
        Assert.False(File.Exists(_tokenPath));
        Assert.False(reader.HasToken());
        Assert.Null(reader.GetToken());
    }

    [Fact]
    public void GetToken_MigratesLegacyVaultTokenToProtectedFile()
    {
        var storeWithLegacy = CreateStore(legacyReader: () => "Bearer legacy-migrated-token");

        Assert.Equal("legacy-migrated-token", storeWithLegacy.GetToken());
        Assert.True(File.Exists(_tokenPath));

        // Subsequent restart without legacy vault still reads migrated protected file.
        var restartedStore = CreateStore(legacyReader: () => null);
        Assert.Equal("legacy-migrated-token", restartedStore.GetToken());
    }

    [Fact]
    public void GetToken_HandlesCorruptFileGracefullyAndAllowsOverwrite()
    {
        File.WriteAllBytes(_tokenPath, [1, 2, 3, 4, 5, 6, 7, 8]);

        var store = CreateStore();
        Assert.Null(store.GetToken());
        Assert.False(store.HasToken());

        store.SaveToken("fresh-token-value");
        Assert.Equal("fresh-token-value", store.GetToken());
    }

    [Fact]
    public void GetToken_CachesInMemoryWithoutRepeatedUnprotectCalls()
    {
        var unprotectCalls = 0;
        byte[] CountingUnprotect(byte[] bytes)
        {
            Interlocked.Increment(ref unprotectCalls);
            return TestUnprotect(bytes);
        }

        var writer = CreateStore();
        writer.SaveToken("cached-secret-token");

        var reader = new LuckinTokenStore(TestProtect, CountingUnprotect, filePath: _tokenPath);
        for (var i = 0; i < 50; i++)
        {
            Assert.True(reader.HasToken());
            Assert.Equal("cached-secret-token", reader.GetToken());
        }

        // Only a single disk read + DPAPI unprotect across 100 lookups.
        Assert.Equal(1, unprotectCalls);

        reader.SaveToken("updated-secret-token");
        Assert.Equal("updated-secret-token", reader.GetToken());
        Assert.Equal(1, unprotectCalls);

        reader.ClearToken();
        Assert.Null(reader.GetToken());
        Assert.False(reader.HasToken());
        Assert.Equal(1, unprotectCalls);
    }
}
