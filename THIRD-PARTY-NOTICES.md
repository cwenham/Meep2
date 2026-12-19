# Third-party notices

Meep's releases include the software below. Each is used under its own licence, whose text is in the `licenses` folder beside this file. Versions are those Meep 2 builds with as of 30 November 2026 (`Directory.Packages.props`).

| Software | Version | Copyright | Licence | Text |
|---|---|---|---|---|
| Lua (native library, built by KeraLua) | 5.4.9 | Lua.org, PUC-Rio | MIT | `licenses/Lua.txt` |
| KeraLua | 1.4.11 | Vinicius Jarina | MIT | `licenses/KeraLua.txt` |
| BouncyCastle.Cryptography | 2.7.0 | The Legion of the Bouncy Castle Inc. | MIT | `licenses/BouncyCastle.md` |
| LibGit2Sharp | 0.32.0 | LibGit2Sharp contributors | MIT | `licenses/LibGit2Sharp.md` |
| libgit2 (native library, from LibGit2Sharp.NativeBinaries 2.0.324) | | the libgit2 contributors | GPL 2 with a linking exception, and the licences of the code it includes | `licenses/libgit2.txt` |
| NuGet.Protocol, NuGet.Packaging, NuGet.Configuration, NuGet.Common, NuGet.Frameworks, NuGet.Versioning | 7.9.0 | Microsoft Corporation | Apache 2.0 | `licenses/Apache-2.0.txt` |
| Newtonsoft.Json (used by NuGet's libraries) | 13.0.3 | James Newton-King | MIT | `licenses/Newtonsoft.Json.md` |
| OpenTelemetry, OpenTelemetry.Api, OpenTelemetry.Api.ProviderBuilderExtensions, OpenTelemetry.Exporter.OpenTelemetryProtocol | 1.20.1 | The OpenTelemetry Authors | Apache 2.0, with its own notices | `licenses/Apache-2.0.txt`, `licenses/OpenTelemetry-notices.txt` |
| elkjs (in the VS Code extension only, as `out/webview/elk.bundled.js`, unchanged) | 0.12.2 | Kiel University and others | EPL 2.0 (elkjs offers EPL 2.0 or GPL 3.0 or later; Meep takes the EPL) | `licenses/elkjs.md` |
| .NET's runtime and libraries, in a self-contained publish, and Microsoft.Extensions.*, System.IO.Hashing and System.Security.Cryptography.* packages | 11.0 / 10.0 | .NET Foundation and Contributors, Microsoft Corporation | MIT, with .NET's own notices | `licenses/dotnet.txt`, `licenses/dotnet-notices.txt` |

elkjs's source is at <https://github.com/kieler/elkjs>; the extension ships its own build of it, unchanged, as a file of its own beside the extension's code, with its licence beside it as `elk-LICENSE.md`.

libgit2's licence is the GPL, version 2, with an exception that lets it be linked with and shipped beside other programs, Meep among them, unchanged; `licenses/libgit2.txt` gives its terms in full, and those of the code libgit2 includes.

When a dependency is added or its version changes, update this table, and copy its licence and any notices file from its package into `licenses`.
