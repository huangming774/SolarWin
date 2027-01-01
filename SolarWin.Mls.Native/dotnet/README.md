# SolarWin.Mls.Native

Prebuilt Windows `x64` native **RFC 9420 Messaging Layer Security (OpenMLS v0.8.1 + SQLCipher)** engine (`SolarWin.Mls.Native.dll`) and managed **.NET 11** FFI bindings (`SolarWin.Mls.Managed.dll`) used by [SolarWin](https://github.com/huangming774/SolarWin).

- **Cipher Suite**: `MLS_128_DHKEMX25519_AES128GCM_SHA256_Ed25519`
- **State Store**: Per-account SQLCipher encrypted database (32-byte key)
- **Target**: `.NET 11` (`net11.0`) + `win-x64` native runtime (`runtimes/win-x64/native/SolarWin.Mls.Native.dll`)
- **License**: `AGPL-3.0-only`

## Consuming from GitHub Packages

Add the GitHub Packages NuGet source (`READ:PACKAGES` token required by GitHub NuGet feeds):

```bash
dotnet nuget add source "https://nuget.pkg.github.com/huangming774/index.json" \
  --name github-solarwin \
  --username <YOUR_GITHUB_USERNAME> \
  --password <YOUR_GITHUB_PAT> \
  --store-password-in-clear-text
```

Reference the package:

```xml
<PackageReference Include="SolarWin.Mls.Native" Version="2.0.10" />
```

## Quick Start

```csharp
using System.Security.Cryptography;
using SolarWin.Services;

var dbKey = RandomNumberGenerator.GetBytes(32);
await using var engine = await MlsNativeEngine.OpenAsync("mls-state.db", dbKey);

var identity = await engine.GenerateIdentityAsync();
var keyPackage = await engine.CreateKeyPackageAsync(
    identity.Signer,
    identity.PublicKey,
    System.Text.Encoding.UTF8.GetBytes("user@solian.app"));
```
