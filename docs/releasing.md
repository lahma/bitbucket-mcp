# Releasing

A release is a pushed `v*` tag. It starts two workflows:

- **`release.yml`** builds and checks the binaries and the native tool packages, one job per runtime, and
  creates the GitHub Release.
- **`publish.yml`** waits for those tool packages, pushes everything to nuget.org, and lists the version in
  the MCP Registry.

The wait goes one way only. Nothing in `release.yml` waits for `publish.yml`: the binaries are the product,
and a nuget.org outage or a policy mismatch must not hold up the GitHub Release.

## Making a release

1. Open a pull request titled `Release x.y.z` that sets the version everywhere it is written:
   - `CHANGELOG.md`: a new top section, written from the bodies of the pull requests since the last tag.
   - `.mcp/server.json`: `version`, and the package's `version`.
   - `.claude-plugin/plugin.json`: `version`, and the `dnx` pin.
   - `Directory.Build.props`: `VersionPrefix`, the fallback of a build without Fallout.
   - `README.md`: every `bitbucket-mcp@x.y.z` pin and the archive name in the install example.

   Tests compare the two manifests with the changelog. Nothing checks the last two, so search the
   repository for the old version before you open it.
2. If the toolchain changed since the last release (SDK, Fallout, a runner image, a package that affects
   AOT), do a dry run on the branch first: `gh workflow run release.yml --ref <branch>`. It runs every leg
   and skips the release job.
3. Merge it, then tag that commit `vx.y.z` and push the tag.
4. Watch both workflows. When a leg of `release.yml` fails, re-run its failed jobs first and `publish.yml`
   after them. Both are safe to repeat: packages already pushed are skipped, and so is a version the
   registry already lists.

A version with a hyphen (`1.0.0-rc.1`) is published as a prerelease and never replaces the latest stable
release.

### Changelog format

`CHANGELOG.md` is the version authority, and `CreateGitHubRelease` and `Publish` both refuse a tag that is
not `v` plus its top version. Use `#` for a version and write each entry as a `- ` bullet, wrapped over as
many lines as it needs. Fallout's own changelog helper reads only `##` headings and stops at the first line
that is not a bullet, so `Build.WriteReleaseNotes` turns the newest section into
`artifacts/release-notes.md`, one line per bullet, for the body of the GitHub Release.

## Binaries: `release.yml`

The file is written by hand, because the `[GitHubActions]` generator has no matrix support.

| Runtime | Runner |
|---|---|
| `linux-x64` | `ubuntu-24.04` |
| `linux-arm64` | `ubuntu-24.04-arm` |
| `win-x64` | `windows-latest` |
| `win-arm64` | `windows-11-arm` |
| `osx-arm64` | `macos-latest` |

- **No binary ships before it has answered a handshake on its own architecture.** Every leg runs
  `SmokeTest` on the binary it built, and `PackRuntime` on the one inside its tool package, which is a
  publish of its own. This is why the arm64 legs run on arm64 machines instead of cross-compiling.
- **R1: the arm64 runners.** Both are available to a public repository and need no extra setup (checked
  with a throwaway tag, since deleted). If that ends, cross-compile the runtime from the x64 runner of the
  same OS without its smoke step, and mark it as unverified in `release.yml` and here.
- **The glibc floor.** A Native AOT binary links against the build machine's glibc, and the released ones
  need 2.34 at most (read from the v1.2.1 binary, 2026-11-18). `ubuntu-latest` moved to 26.04, so
  `linux-x64` is pinned to `ubuntu-24.04`, and `build.yml` with it, so that CI checks the binary a release
  would ship. `PublishAot` and `PackRuntime` fail when a binary needs more than `MaxGlibc` in
  `build/Build.cs`. When 24.04 is retired, that check is what turns red.
- **R2: archives are made with the `tar` command**, not with Fallout's `TarGZipTo`. Up to Fallout 10.4.0
  that wrote mode `0700` for every entry, which left the binary unreadable to anyone but the user who
  extracted it, and `LICENSE` executable. 10.5.0 uses another library, not verified here. The released
  archives were downloaded and inspected on GNU tar and bsdtar: `-rwxr-xr-x` on the binary, `-rw-r--r--` on
  the rest. Windows uses a zip, which carries no Unix mode.

## Packages: `publish.yml`

### D17: NuGet is a second channel, and it ships the same Native AOT binary

`dnx bitbucket-mcp@{version}` resolves `bitbucket-mcp`, a pointer package. It names one
`bitbucket-mcp.<rid>` package per release leg, each with that leg's Native AOT binary, and
`bitbucket-mcp.any`, a framework-dependent fallback for every other platform. Measured 2026-11-18 on
win-x64 through `dnx` with a warm cache, `initialize` plus `tools/list` takes about 325 ms, against about
570 ms for the framework-dependent 1.3.1.

- **The native packages come from `release.yml`,** because Native AOT does not cross-compile between
  operating systems. `CollectRuntimePackages` finds the run a push of the same commit started, waits up to
  an hour for its five `tool-package-<rid>` artifacts, and fails as soon as that run ends without one.
  `ToolPackageTests` holds the project's `ToolPackageRuntimeIdentifiers` equal to the matrix.
- **Every runtime package is pushed before the pointer,** and the first failure stops the push. A pointer
  that is live before what it names is an install that fails.
- **A package counts as pushed only when nuget.org answered `Created` or `Accepted`.** `--skip-duplicate`
  skips every `409`, and nuget.org answers `409` both for a version it has and for an id under someone
  else's reserved prefix, which it will never take; the push exits 0 for both, with the same message
  (checked on SDK 10.0.404 against a local feed, 2026-11-28). After any other answer the pointer waits, 45
  minutes at most, until nuget.org serves that version.
- **There is no stored NuGet key.** Trusted publishing exchanges the job's GitHub OIDC token for a key that
  lives 15 to 60 minutes. The exchange is C# in `build/Build.Publish.cs` rather than the `NuGet/login`
  action, so it can be audited with everything else and adds no third-party action to the release path.
- **There is no preview feed.** Off a tag, `Publish` logs that it skips.

Four properties of the workflow are deliberate:

- **A file of its own.** A nuget.org policy names a workflow *file*, and nuget.org offers no branch or tag
  filter, so every run of that file can mint a publishing key. `publish.yml` runs only on a `v*.*.*` tag;
  `build.yml`, which runs on every push, is not named and can mint nothing.
- **The `nuget` environment,** whose deployment policy allows only `v*` tags. It is a second claim the
  policy matches on.
- **No `paths:` filter.** Beside `tags:` it is evaluated over the tag commit's diff and can silently skip
  the release.
- **One job.** Each job would exchange a token of its own, and nuget.org mints one key per 30 seconds.

### The token exchange

- **The request to `https://www.nuget.org/api/v2/token` needs a `User-Agent`.** Without one, Azure Front
  Door answers `400 {"error":"A User-Agent header is required."}` before anything looks at the token or the
  policy, and a bare `HttpClient` sends none. A dummy token with the header gets `401` (verified
  2026-08-09). So a 400 means the request never reached the policy: stop looking at nuget.org's settings.
- The OIDC audience is `https://www.nuget.org`, and the key comes back as `apiKey`.
- `NUGET_USER` is the nuget.org **profile name of whoever created the policy** (`lahma`), not an email and
  not an organisation. A wrong value is the most common 401. It is public, and deliberately not a secret:
  a secret would be masked out of the very error message that names it.
- The policy has to exist before the first tag. On nuget.org under *Trusted Publishing*: policy owner
  `lahma`, repository owner `lahma`, repository `bitbucket-mcp`, workflow file `publish.yml` (the file name
  alone, and not `release.yml`), environment `nuget`. It covers every package of that owner; nuget.org has
  no scope per package.

### D25: each release is listed in the MCP Registry, after nuget.org

`PublishMcpRegistry` posts `.mcp/server.json` to `registry.modelcontextprotocol.io` as
`io.github.lahma/bitbucket-mcp`. It logs in with a token exchanged for the job's OIDC token, so there is no
secret, and no `mcp-publisher` binary is downloaded into the release path. The namespace needs no setup: a
token from a repository owned by `lahma` grants it.

- The registry accepts a NuGet entry only when nuget.org serves the README of that exact version with
  `mcp-name: <server name>` in it, its proof of ownership.
- nuget.org serves the README first and each package minutes later. For 1.4.0 the README took about six
  minutes, the pointer seven, and the last native package fourteen; another project has seen 25. Until
  then a `dnx` install of the new version can fail on that platform. The target therefore waits for the
  README and then for every package, 45 minutes in all, before it lists the version.
- It runs last, so it can neither hold up nor undo the push. Versions in the registry are immutable, and
  one it already lists is reported and skipped.
- The exchange answers a bogus token with `401 "Token exchange failed"`, which proves the request's shape
  (verified 2026-11-18).

## Rehearsing locally

Nothing here pushes. `--skip` leaves out the targets a target depends on.

Collect the packages first, from a dry run of `release.yml` whose legs are green, because `Publish` checks
that all of them are there:

```powershell
$env:GITHUB_TOKEN = gh auth token
dotnet fallout Pack
dotnet fallout CollectRuntimePackages --release-run-id <run id> --skip
```

Then run the publishing targets up to the token exchange. The failure `GitHub OIDC is unavailable` is the
success signal: it shows that every check before the exchange passed.

```powershell
dotnet fallout Publish --skip                      # off a tag: skips, and says why

$env:GITHUB_ACTIONS='true'; $env:NUGET_USER='lahma'; $env:GITHUB_REF_NAME='v1.0.0'   # the changelog's version
dotnet fallout Publish --skip                      # must fail with "GitHub OIDC is unavailable"
dotnet fallout PublishMcpRegistry --skip           # needs no packages; see below
Remove-Item Env:GITHUB_ACTIONS, Env:NUGET_USER, Env:GITHUB_REF_NAME, Env:GITHUB_TOKEN
```

`PublishMcpRegistry` asks the live services, so how far it gets depends on the changelog's version. Before
nuget.org serves that version it sits in the wait and logs every 30 seconds. Once nuget.org serves it, the
run ends at the same OIDC failure, and once the registry has it, at "already lists".
