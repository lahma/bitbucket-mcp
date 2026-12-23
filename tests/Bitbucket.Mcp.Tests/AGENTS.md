# Tests

- **D11: NUnit 5 on Microsoft.Testing.Platform (MTP).** `global.json` selects MTP, whose `dotnet test`
  takes the project with `--project`, has no `--logger` and writes no TRX by default. Fallout's `ITest`
  generates only the VSTest command line (Fallout-build/Fallout#674), so `build/Build.cs` has a `Test`
  target of its own; switch back when Fallout speaks MTP. On GitHub Actions the target adds
  `--report-github`, which annotates each failing test at its file and line.
- `TestAssembly.cs` gives every test case a fresh fixture instance and runs fixtures in parallel, so a
  test must not change process-wide state such as environment variables. `BitbucketMcpOptions` takes a
  reader for that reason.
- The project runs with `InvariantGlobalization`, like the server. That also makes NUnit's string
  constraints ordinal.
- There are no mocking or assertion libraries, because the package budget covers tests too. HTTP is faked
  with `StubHttpMessageHandler`, time with `ManualTimeProvider`, and `Expect` holds the few assertions
  that return what they checked.
- Fixtures in `Fixtures/` are embedded resources. A JSON one says in `_fixture` whether it was `CAPTURED`
  from Bitbucket, and when, or is `SYNTHETIC`, which proves nothing about what Bitbucket answers. The
  `http-pipeline-test-*` files have no such field and are captured (D30).
- A change that clients see is tested through a real `McpClient` over the server's own registration
  (`ToolTestHost`), so that the SDK's part is tested as well.

## Guard tests

These hold rules that are easy to break without noticing. When one fails, fix what it points at, not the
test.

| Test | What it holds |
|---|---|
| `Http/FieldSetTests` | Every paginated field set names `next`, and every set names `error` |
| `Tools/ToolInventoryTests` | The tool names, titles and annotations clients receive, a description on every tool and parameter, and one row per tool in the test tables, the tool table and `README.md` |
| `Tools/ToolSchemaTests` | Exact parameter names in order, no injected parameter in a schema, camelCase and described properties, `nextCursor` on paginated results, the resolver order of D6 |
| `Tools/NoStdoutWritesTest` | No console access outside `Cli/` (hard rule 3) |
| `AgentSkillTests` | The skill names every tool, and only tools that exist; its frontmatter meets the Agent Skills spec |
| `Tools/ServedSkillTests` | The skill served over MCP is the repository's file, byte for byte (D26) |
| `PluginManifestTests` | The plugin manifest: version and `dnx` pin equal to `CHANGELOG.md`, a skill path that resolves, credentials wired as D22 says |
| `McpServerManifestTests` | `.mcp/server.json` carries `CHANGELOG.md`'s version and the project's package id, and `README.md` the registry's ownership marker |
| `VersionPinTests` | `README.md`'s package pins and archive name, and `VersionPrefix`, equal `CHANGELOG.md`'s version |
| `ToolPackageTests` | The project's `ToolPackageRuntimeIdentifiers` and `release.yml`'s matrix name the same runtimes, and each leg uploads the artifact `publish.yml` collects (D17) |
| `Tools/TaskExecutionTests`, `Tools/TaskToolTests` | Only the two waiting tools may run as tasks, and the tool knows when it does (D28) |

`AgentSkillTests` takes a backticked camelCase word that starts with a tool verb for a tool name. Tool
parameters are excluded; a result field such as `mergeCommitHash` is not, so write it without backticks
in the skill.
