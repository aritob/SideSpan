# Third-Party Notices

SideSpan is licensed under the **GNU General Public License v3.0 (GPL-3.0)**.

This file tracks third-party components, exact versions/commits, and license information as they are added to the repository.

| Component | Role | License | Source / Version |
| --- | --- | --- | --- |
| `moonlight-common-c` | Stream protocol & depacketization | GPL-3.0 | Submodule `third_party/moonlight-common-c` (`https://github.com/moonlight-stream/moonlight-common-c`), commit `44e770af3c04c440bca21856785bde3e936bf163` |
| `enet` (customized) | Reliable UDP transport bundled inside `moonlight-common-c` | MIT | Nested submodule (`https://github.com/cgutman/enet`), commit `dc2b340ad5014bdda041b331a118410569475e04` |
| `nanors` | Reed-Solomon FEC bundled inside `moonlight-common-c` | MIT | Nested submodule (`https://github.com/sleepybishop/nanors`), commit `5c1685d972b1b8c9d1d11891d13b446b38d37415` |
| `OpenSSL` (`libcrypto` / `libssl`) | Pairing & stream crypto for macOS client (static build, not committed) | Apache-2.0 | `openssl-3.5.10` LTS (`https://github.com/openssl/openssl/releases/tag/openssl-3.5.10`) |
| `Sunshine` | Unmodified runtime bundled in Windows release packages (`runtime\sunshine\`, see `tools/packaging/windows/SUNSHINE_SOURCE_OFFER.txt`) | GPL-3.0 | Version `2026.1227.23746` (`d7ce2bdf4430017f2d0da71ec982e9f017320679`), `https://github.com/SunshineStream/Sunshine/commit/d7ce2bdf4430017f2d0da71ec982e9f017320679` / `https://github.com/SunshineStream/Sunshine/releases/tag/v2026.1227.23746` |
| `Virtual Display Driver` (`MttVDD`) | Windows virtual monitor driver (external prerequisite, not bundled) | MIT | `https://github.com/VirtualDrivers/Virtual-Display-Driver` (tested baseline version `26.12.3.103`, Provider: `MikeTheTech`) |
| `Microsoft.Windows.CsWin32` | Compile-time Win32 P/Invoke source generator for DisplayConfig manager | MIT | NuGet package `0.3.269` (`src/windows/SideSpan.Core`) |
| `System.Security.Cryptography.ProtectedData` | Windows DPAPI encryption for private Sunshine admin credentials | MIT | NuGet package `10.0.0` (`src/windows/SideSpan.Core`) |
| `Microsoft.NET.Test.Sdk` | .NET unit test host (test-only) | MIT | NuGet package `17.13.0` (`src/windows/SideSpan.Core.Tests`) |
| `xUnit` (`xunit`) | Unit testing framework (test-only) | Apache-2.0 | NuGet package `2.9.3` (`src/windows/SideSpan.Core.Tests`) |
| `xunit.runner.visualstudio` | xUnit VSTest adapter (test-only) | Apache-2.0 | NuGet package `3.0.2` (`src/windows/SideSpan.Core.Tests`) |
| `Microsoft.WindowsAppSDK.WinUI` | Windows 11 native WinUI 3 desktop UI framework (`src/windows/SideSpan.Host`, self-contained unpackaged) | Microsoft Software License Terms (GPL-3.0 §1/§7 system platform runtime clarification) | NuGet package `1.8.260803003` (`src/windows/SideSpan.Host`) |
| `Microsoft.Windows.SDK.BuildTools` | Windows SDK metadata & PRI/XAML build tooling (build-time only) | Microsoft Software License Terms | NuGet package `10.0.28000.3231` (`src/windows/SideSpan.Host`) |
