# AGENTS.md

`bitbucket-mcp` is a Model Context Protocol server for **Bitbucket Cloud** (REST API 2.0), written in
C# on .NET 10 and published as one Native AOT binary per platform. Bitbucket Data Center is out of
scope. The project exists to have a dependency tree small enough for one person to audit, and that
constrains every change.

This file holds what every task needs. What matters to one area is in that area's own file, listed
under *Where the rest is*; read it before you change the area. Claude Code loads it by itself when it
opens something there, except the two files in `docs/`, which every agent has to open.

## Hard rules

Code comments and workflows cite these by number, so a rule keeps its number.

1. **No new NuGet package without a recorded decision.** The packages in `Directory.Packages.props`
   are the whole budget. Before you reference another one, add a dated entry to
   [docs/package-budget.md](docs/package-budget.md) that says why nothing already present can do the
   job.
2. **`.github/workflows/build.yml` and `publish.yml` are generated** from the two `[GitHubActions]`
   attributes in `build/Build.CI.GitHubActions.cs`, and any build run overwrites an edit made to them.
   Change the attribute, then run the build. A run whose output differs aborts with `Configuration
   files for GitHubActions (…) have changed`: run it again and commit the regenerated YAML.
   `release.yml` is hand-written, because the generator has no matrix support, and is edited directly.
3. **No `Console.Write*` outside `src/Bitbucket.Mcp/Cli/`.** In server mode stdout is the MCP protocol
   channel, and one stray write corrupts the JSON-RPC stream. Logs go to stderr. A test enforces this.
4. **Diffstat first, and every cut is visible.** The tools, their descriptions and the shipped skill
   lead a caller to the list of changed files before any diff text: Bitbucket answers **555** to a
   large diff (about 8,000 lines or 200 files), and a whole diff fills the model's context even when it
   succeeds. Whatever is truncated says so in the text, and names the call that shows more when there is
   one.
5. **`.gitignore` never gets a bare `build` rule.** The build project lives in `build/`, and the stock
   Visual Studio `.gitignore` would untrack all of it without a word.

## Checking a change

```powershell
dotnet test --project tests\Bitbucket.Mcp.Tests --filter "FullyQualifiedName~Cursor"   # some tests
dotnet test --project tests\Bitbucket.Mcp.Tests                                        # all of them
.\build.ps1 SmokeTest   # AOT publish, then real JSON-RPC over stdio on both protocol revisions
```

- While you work, run the tests that cover what you changed. Run the whole suite once, before the pull
  request. There is no separate lint step: the build fails on any compiler or analyzer warning.
- CI runs `Test`, `SmokeTest` and `Pack` on every pull request. Run `SmokeTest` yourself when the
  change can behave differently once compiled ahead of time: a `JsonSerializerContext`, a package, how
  tools or protocol handlers are registered, or startup.
- Take more care where a mistake is expensive or hard to see: the token refresh and its cache (losing a
  rotation signs the user out), where the credential is sent, retries and redirects of a write, the
  schemas and annotations clients receive, and the release path, which only a tag runs in full.
- What Bitbucket answers is settled by a live request. Its documentation contradicts itself or says
  nothing on several points this server depends on. Record what you saw, and the date, in the comment
  or decision that relies on it.
- When a guard test fails, fix what it points at, not the test. Each one holds a rule that is easy to
  break without noticing ([tests/Bitbucket.Mcp.Tests/AGENTS.md](tests/Bitbucket.Mcp.Tests/AGENTS.md)).

## Working here

- Do what the task asks. List other work worth doing at the end instead of doing it.
- Weigh a review finding, from a person or another agent, on its evidence. Answer a wrong one with the
  reason.
- `CHANGELOG.md` and the version pins change only in a release pull request
  ([docs/releasing.md](docs/releasing.md)). In any other one, describe in its body what a user will
  notice; the release entry is written from that.
- When a user can notice the change, update `README.md` in the same pull request.
- Contributor-only guidance stays out of `.claude/skills/`: `npx skills add` and `gh skill install`
  give users every skill they find there. A `CLAUDE.md` at the repository root is flagged by
  `claude plugin validate`, because the root is also the plugin's root; that is why the import of this
  file is `.claude/CLAUDE.md`.
- A new design decision takes the next free number, goes into the file of its area, and is added to the
  table below.

## Where the rest is

`D` and `R` numbers in code comments are decisions and carried risks, recorded in these files.

| Area | File | Decisions |
|---|---|---|
| Server wiring, configuration, CLI modes | [src/Bitbucket.Mcp/AGENTS.md](src/Bitbucket.Mcp/AGENTS.md) | D1–D3, D6–D8, D15 |
| Bitbucket client: handlers, field sets, endpoints, logs | [src/Bitbucket.Mcp/Http/AGENTS.md](src/Bitbucket.Mcp/Http/AGENTS.md) | D4, D5, D16, D19, D30–D32, R5 |
| Sign-in and tokens | [src/Bitbucket.Mcp/Authentication/AGENTS.md](src/Bitbucket.Mcp/Authentication/AGENTS.md) | D12–D14, D29, R3, R4 |
| Tools: adding one, the tool table, results, errors, tasks, the served skill | [src/Bitbucket.Mcp/Tools/AGENTS.md](src/Bitbucket.Mcp/Tools/AGENTS.md) | D18, D20, D21, D24, D26–D28 |
| Tests | [tests/Bitbucket.Mcp.Tests/AGENTS.md](tests/Bitbucket.Mcp.Tests/AGENTS.md) | D11 |
| Build project, SDK and target framework | [build/AGENTS.md](build/AGENTS.md) | D9, D10, D23 |
| Releases, packaging, `release.yml`, `publish.yml` | [docs/releasing.md](docs/releasing.md) | D17, D25, R1, R2 |
| Packages: the budget and why each is there | [docs/package-budget.md](docs/package-budget.md) | |
| Plugin manifests, the shipped skill, `.mcp/server.json` | [.claude/rules/plugin-and-skill.md](.claude/rules/plugin-and-skill.md) | D22 |
