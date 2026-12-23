# The package budget

Every package here is one more thing a single person has to audit. The versions are pinned in
`Directory.Packages.props`; `build/` opts out of central pinning and names its own.

| Where | Packages |
|---|---|
| `src/Bitbucket.Mcp` | `ModelContextProtocol` (exact pin: the SDK's AOT and serializer contract is checked against that version only), `ModelContextProtocol.Extensions.Tasks` (exact, moves with it; D28), `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging.Console`, `System.Security.Cryptography.ProtectedData` (DPAPI, used on Windows only) |
| `tests/` | `NUnit`, `NUnit3TestAdapter` (the MTP runner), `NUnit.Analyzers`, `GitHubActionsTestLogger` (D11), `ModelContextProtocol.Extensions.Skills` (exact; checks the served skill, D26) |
| `build/` | `Fallout.Common`, `Fallout.Components` |

Already there, so not a reason for a package: SourceLink is part of the SDK, `StubHttpMessageHandler` and
`Expect` stand in for mocking and assertion libraries, and `Fallout.Common` brings the HTTP helpers the
publishing code uses (`Fallout.Common.Utilities.Net`).

A version that looks old may be held on purpose: Fallout stays on 10.x and the target framework on
`net10.0`, for the reasons in [build/AGENTS.md](../build/AGENTS.md).

## Changes

A new package gets an entry here first: the date, the package, why nothing already present can do the job,
and what it costs in the binary and the restore graph. A version bump gets one when something had to be
checked or measured for it.

**2026-08-17 — `NuGet.Frameworks` 7.9.0 in `build/_build.csproj`.** A version pin on a package that
was already there transitively, not a new dependency, and nothing in `src/` or `tests/` moves.
Fallout evaluates project files *in-process* — `ITest` asks each test project whether it references
`GitHubActionsTestLogger` — which runs the installed SDK's own targets inside the Fallout process.
Those targets bind `NuGet.Frameworks` by strong name; SDK 10.0.400 wants 7.9.0.0, while
`Fallout.Components` 10.4.0 resolves 6.14.3 transitively through `NuGet.Packaging`. App-local
assemblies win over the resolver `MSBuildLocator` installs, so the older copy shadowed the SDK's and
every `Test` run died in `[MSBuild]::GetTargetFrameworkIdentifier(net10.0)` with
`InvalidProjectFileException`. `Compile` and `Pack` shell out to the `dotnet` CLI and stayed green,
which is why it looked like a test failure rather than a toolchain one. Nothing already present can
supply the assembly: the version is chosen by Fallout's transitive graph, so the only lever is a
direct reference. Pinned *forward* rather than pinning the SDK back — the runtime binds a higher
assembly version than the one requested, so an SDK still asking for 6.14.3 is satisfied too, and the
repository is not dated to one feature band. Remove once Fallout ships a `NuGet.Packaging` new
enough to bring 7.9.0 in on its own.

**2026-09-09 — routine version bumps; no new package.** `ModelContextProtocol` `[2.1.0]` →
`[2.2.0]`, the three `Microsoft.Extensions.*` / `System.Security.Cryptography.ProtectedData`
10.0.10 → 10.0.12, `Microsoft.NET.Test.Sdk` 18.8.1 → 18.10.0. Nothing was added and nothing moved
between projects. The exact MCP pin moved on evidence rather than on faith: the public metadata of
`ModelContextProtocol.dll` and `ModelContextProtocol.Core.dll` is **identical** between 2.1.0 and
2.2.0 — no type or member added or removed — and both versions declare the same eight transitive
dependencies at the same versions, so the AOT/serializer contract the pin exists to protect cannot
have changed shape. 2.2.0's two changes (`HttpServerSessionMode`, an `McpHeaderEncoder.DecodeValue`
fix) are both on the HTTP transport; `HttpServerSessionMode` lives in `ModelContextProtocol.AspNetCore`,
which this repository does not reference, and the server speaks stdio only. Verified by `Test`
(which asserts every tool name, title, annotation and generated schema *through* the SDK) and by
`SmokeTest` (a real `tools/list` against the AOT binary).

**2026-11-18 — Fallout 10.5.0, the `NuGet.Frameworks` pin removed, the tests on NUnit/MTP.**
- `Fallout.Common` / `Fallout.Components` / `fallout.globaltool` 10.4.0 → 10.5.0. 10.4.0 restores
  `System.Security.Cryptography.Pkcs` / `Xml` 10.0.10 into `build/`, which now carry NU1902/NU1903
  advisories; 10.5.0 brings 10.0.13. It regenerates both workflows unchanged; only
  `.fallout/build.schema.json` moves.
- The `NuGet.Frameworks` 7.9.0 reference (2026-08-17) is gone: its exit condition is met, because
  Fallout 10.5.0 brings `NuGet.Packaging` 7.9.0, the version SDK 10.0.4xx binds. Verified on the path
  that used to fail — `dotnet fallout Test` with `GITHUB_ACTIONS=true` — with app-local
  `NuGet.Frameworks` 7.9.0.0. Removing `ITest` (D11) also removed the in-process evaluation that made
  the pin load-bearing at all: on SDK 11.0.100, whose MSBuild asks for 7.11.0.0, the same run is green
  without it too.
- Tests: `xunit.v3`, `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` out; `NUnit` 5.0.0,
  `NUnit3TestAdapter` 6.3.1, `NUnit.Analyzers` 4.15.0 and `GitHubActionsTestLogger` 3.0.5 in (D11).
  The test project's restore graph goes from 42 packages to 34. `GitHubActionsTestLogger` is the
  one third-party addition; it is test-only, and it is what turns a failure into an annotation.
  `Microsoft.ApplicationInsights` stays in the graph, through MTP's telemetry extension, which
  `NUnit3TestAdapter` requires; the `Test` target sets `TESTINGPLATFORM_TELEMETRY_OPTOUT`.
- `ModelContextProtocol` `[2.2.0]` → `[2.4.0]`, `Microsoft.Extensions.*` /
  `System.Security.Cryptography.ProtectedData` 10.0.12 → 10.0.15. 2.3.0 makes the client's
  `ServerInfo` nullable and keeps `tools/list` in registration order; 2.4.0 fixes legacy output
  schemas for delegating tools. The server builds with no new warning, every schema test passes,
  and the AOT binary grows 14 KB.

**2026-11-28 — `ModelContextProtocol.Extensions.Skills` `[2.4.0]` in `tests/` only (D26).** The
SDK's implementation of the MCP Skills extension (SEP-2640), published from the same repository at
the same version as `ModelContextProtocol`, its only dependency. It is the test suite's verifier of
the served skill: `ServedSkillTests` reads the skill through its client (`ListSkillsAsync`,
`GetSkillAsync`, `ReadSkillResourceAsync`), checks it with `SkillVerifier`, and holds the server's
frontmatter reader to the package's own. The server does not reference it, and its restore graph
stays at 23 packages; the test project's goes from 33 to 34, the package alone
(`obj/project.assets.json`). It is pinned exactly, like the SDK it extends.

Serving through the package was built and measured first, and turned down on size. On win-x64
Native AOT it grew the binary from 19,829,248 to 22,568,960 bytes (+2,739,712, +13.8%, against
25d4664). The package's own code is 119 KB of that. The rest comes from the SDK's function-based
resource path (`AIFunctionMcpServerResource`), through which the package registers its files: it
roots Regex with its NonBacktracking engine, `TypeConverter` parameter binding, and the reflection
metadata and generic instantiations behind them. sonarqube-mcp's probes put 84% of the growth on
that path alone: one plain resource through `McpServerResource.Create(Delegate)` cost 2,296,832
bytes, and the same resource through the raw handlers 1,536. An ILC map diff of the two binaries
places every byte. Each generic instantiation is charged to the assembly of its type argument:

| Where the package's +2,739,712 bytes went | Bytes |
|---|---|
| Regex, its NonBacktracking engine alone +361 KB | +499 KB |
| CoreLib: Regex's `SearchValues`, `Dictionary`/`List` instantiations, parsing | +606 KB |
| The Skills package: its code and the generics over its types | +276 KB |
| System.Text.Json | +112 KB |
| `System.ComponentModel.TypeConverter` | +105 KB |
| MCP core SDK, mainly `AIFunctionMcpServerResource` and URI templates | +97 KB |
| Everything else in code and types | +255 KB |
| Runtime tables: metadata +204 KB, the reflection-invoke map +115 KB, frozen objects, hashtables | +605 KB |
| Sections outside the map: unwind data, relocations, alignment | +184 KB |

`ServedSkill` therefore answers the extension with the core SDK's raw handlers. That costs 34,816
bytes against main at b91268b (19,836,928 → 19,871,744, +0.18%) and 34,304 against 079cd63
(19,874,816 → 19,909,120, +0.17%), and its wire answers match the package's, except that it declares
`resources: {}` where the package declares `{"listChanged": true}`.

**2026-11-28 — `ModelContextProtocol.Extensions.Tasks` `[2.4.0]` in `src/` (D28).** The SDK's own
implementation of the Tasks extension (`io.modelcontextprotocol/tasks`, SEP-2663): the
`server/discover` declaration, `tasks/get` and `tasks/cancel`, the filter that turns a tool call into
a task, and `InMemoryMcpTaskStore`. Nothing already present does it: the core SDK carries only the
hooks the extension is built on — alternate results and raw request handlers, both experimental
(`MCPEXP002`) — and the protocol written by hand on those would be more code to audit than the
package, against an API that may change. Its only dependency is `ModelContextProtocol [2.4.0]`, our
exact pin, so it moves with the SDK, the transitive closure stays at seventeen, and the server's
restore graph goes from 21 packages to 22 (23 to 24 with the host-RID ILCompiler pair). It is
`IsAotCompatible` and `IsTrimmable`, about 186 KB of IL, and the AOT publish has no new warning.
Measured 2026-11-28 on win-x64 against 92717fd, with `waitForPipeline` included: the Native AOT
binary grows from 20,023,296 to 20,722,688 bytes (+699,392, 3.5%), 6,838,392 to 7,042,883 deflated,
and `tools/list` from 53,332 to 56,449 bytes (53,479 to 56,596 on 2026-07-28). The tests drive the
server through its client half (`CallToolAsTaskAsync`, `CallToolWithPollingAsync`).

The growth is the package's own, not a path it drags in. An ILC map diff of the two binaries
(`IlcGenerateMapFile`) places every byte; each generic instantiation is charged to the first
assembly other than CoreLib among its type arguments:

| Where the +699,392 bytes went | Bytes |
|---|---|
| The Tasks package: its code, types and generic dictionaries | +391,243 |
| CoreLib generics, most of them shared code over reference types | +58,863 |
| `System.Collections.Immutable`, the in-memory store's snapshots | +17,826 |
| This server: `waitForPipeline`, the wait, `TaskExecution`, `PollSchedule` | +17,704 |
| `System.Text.Json` | +10,692 |
| MCP core SDK: the task facade server, alternate results | +7,776 |
| Everything else in code and types | +19,517 |
| Runtime tables: metadata +37,630, generic hashtables +18,087, frozen objects +17,624, the rest | +123,620 |
| Sections outside the map: unwind data, relocations, alignment | +52,151 |

Every node that names the package, wherever it is charged, comes to 437,476 bytes. Of that,
300,810 (69%) is its source-generated System.Text.Json metadata for its wire types (the
`McpTasksJsonContext` and a type-info instantiation of about 10.7 KB per type), and 115,089 (26%)
serves the five `notifications/tasks/status` parameter types, which this server never sends. No
other registration drops those: the generated context roots every type it lists, and the package
reads its wire types through it. Nothing on the scale of the Skills package's resource path (D26)
shows up; the one incidental share is the immutable snapshots, and a store of our own would save
those 18 KB at the price of code to audit.
