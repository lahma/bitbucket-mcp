# The build

The orchestrator is [Fallout](https://fallout.build), the maintained hard fork of NUKE. The CLI is pinned
in `.config/dotnet-tools.json` and finds `build/_build.csproj` by convention, so the folder keeps its
name. Packaging, publishing and the release workflows are in
[docs/releasing.md](../docs/releasing.md); read it before you change `Build.Publish.cs`,
`Build.CI.GitHubActions.cs` or anything in `.github/workflows/`.

```powershell
.\build.ps1 Test          # restore, compile, run the tests
.\build.ps1 SmokeTest     # AOT publish, then real JSON-RPC over stdio on both protocol revisions
.\build.ps1 Pack          # the pointer and `any` tool packages, into artifacts/packages
.\build.ps1 PackRuntime   # the Native AOT tool package for this machine's runtime
```

- **Any run regenerates `build.yml` and `publish.yml`** (hard rule 2). To regenerate one alone:
  `dotnet fallout --generate-configuration GitHubActions_publish --host GitHubActions`.
- **Fallout stays on 10.x.** 11.0.x is the *edge* channel. It sorts higher and is older: it lacks
  `GitHubActionsAttribute.Env`, which `NUGET_USER` needs, brings back a vulnerable
  `System.Security.Cryptography.Xml` (10.0.6, where 10.5.0 has the patched 10.0.13), and regenerates both
  workflows with older actions. Its CLI has another package id (`Fallout.Cli`), so nothing here is behind.
- **`CHANGELOG.md` is the version authority.** The build parses its top section and never writes to the
  file. The first line has to be a version header (`# 1.0.0`); a `# Changelog` title aborts the build.
- **`PublishAot` is true for every build.** That is what makes a plain `dotnet build` fail on code that
  is not AOT-safe. `ToolPackageRuntimeIdentifiers` lets packing live with it: `dotnet pack` without a
  runtime builds the pointer package alone, `-r <rid>` the native one, and `-r any -p:PublishAot=false`
  the fallback. This is how SDK 10 behaves; SDK 11 does more (D23).
- **What `SmokeTest` asserts** is in the comment on `AssertServerAnswers`. `Pack` and `PackRuntime` run
  the same exchanges against the programs inside their packages, because each package is a publish of its
  own and `dnx` users get that one.

## Decisions

- **D9: no `RuntimeIdentifiers` in the server project.** It would restore the ILCompiler pack of every
  runtime each time. The list is in `ToolPackageRuntimeIdentifiers` and in `release.yml`'s matrix, and
  reaches a publish through `-r`. That property only shapes the tool packages; a restore still brings the
  ILCompiler pack of this machine's own runtime, which a local `SmokeTest` needs anyway.
- **D10: no `PublishSingleFile`.** AOT ignores it.
- **D23: the target framework stays `net10.0` (LTS) through .NET 11.** Measured 2026-11-18 on SDK
  10.0.404 and 11.0.100:
  - `net11.0` grows the win-x64 binary by 2%, all of it runtime, leaves startup unchanged, and ends
    support in the same month (2028-11).
  - Its one gain is a restore graph of 12 packages instead of 21, because .NET 11 moved
    `Microsoft.Extensions.*.Abstractions`, `Options` and `Primitives` into the shared framework. That
    needs `net11.0` alone; with `net10.0` beside it the old graph stays. The nine packages are
    Microsoft's and still ship, inside the framework.
  - The native packages would keep working: a .NET 10 SDK's `dnx` runs a `net11.0` one, whose binary sits
    under `tools/any/<rid>/` with no framework in its path. The `any` fallback would need the .NET 11
    runtime.
  - SDK 11's `dotnet pack` without a runtime also AOT-compiles every runtime of the host's OS, and fails
    with NETSDK1047 unless restore covers them.
  - `build/` would need no `NuGet.Frameworks` pin: that mattered only while Fallout's `ITest` evaluated
    test projects in-process. Fallout 10.5.0 is the first version that starts when the build project
    itself targets `net11.0` (Fallout-build/Fallout#715).

  Look at it again at .NET 12 LTS.
