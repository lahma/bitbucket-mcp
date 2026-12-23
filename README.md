# bitbucket-mcp

<!-- mcp-name: io.github.lahma/bitbucket-mcp -->

A self-owned [Model Context Protocol](https://modelcontextprotocol.io) server for **Bitbucket
Cloud**, covering the full pull-request lifecycle and Bitbucket Pipelines build diagnosis in
twenty-three tools — list, read, diff, comment, edit, resolve, task, review, create, update, check what
blocks a merge, merge (merge queues included), decline, and then wait for the build, find the failing
step and the line of its log that explains it. It includes the gaps in Atlassian's own Bitbucket
tools (update, decline, request changes, unapprove, diffstat, inline comments, comment edits, thread
resolution, tasks, build statuses, mergeability, default reviewers, pipeline logs, code insights). It is written in C# on .NET 10 and ships as a Native AOT binary per platform: one
self-contained executable, about 20 MB on win-x64 (7 MB in the release archive), starting in
roughly ten milliseconds. The point of the project is a supply chain one person can actually audit
— five direct package references over a transitive closure of seventeen, every one of them from
Microsoft or the official MCP organisation:
[`ModelContextProtocol`](https://www.nuget.org/packages/ModelContextProtocol) and its Tasks
extension `ModelContextProtocol.Extensions.Tasks` (both pinned exactly to 2.4.0),
`Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging.Console` and
`System.Security.Cryptography.ProtectedData`. Tool names follow Atlassian's camelCase verbNoun
convention, so it sits alongside the official Atlassian MCP server without a naming clash. MIT
licensed.

Bitbucket Data Center is explicitly out of scope.

## Tools

| Tool | What it does | Annotations |
|---|---|---|
| `listPullRequests` | Lists a repository's pull requests, most recently updated first — a summary per pull request (id, title, state, author, branches, `closeSourceBranch`, web URL). Defaults to open ones only; `sourceBranch` answers "does this branch already have a pull request?", `reviewer` "what is waiting on my review?", `destinationBranch` "what goes into `main`?". | read-only, idempotent |
| `getPullRequest` | Reads one pull request in full: title, description, state, branches, web URL, reviewers and participants with their approvals. | read-only, idempotent |
| `getPullRequestDiff` | Fetches a pull request's changes: with no arguments it lists the changed files, and passing `paths` returns those files' unified diff. `sinceCommit` narrows either to what changed since a commit already reviewed. Truncation is always marked. | read-only, idempotent |
| `getPullRequestComments` | Lists a pull request's comments — general and inline — oldest first, with deleted comments filtered out; `unresolvedOnly` leaves out the threads already resolved. | read-only, idempotent |
| `listDefaultReviewers` | Lists the repository's effective default reviewers with their account UUIDs, including the ones inherited from its project. Where reviewer UUIDs come from when there is no pull request to read them off. | read-only, idempotent |
| `listPullRequestStatuses` | Lists the build statuses reported against a pull request, each with the URL of its run. | read-only, idempotent |
| `listPullRequestTasks` | Lists a pull request's tasks, `RESOLVED` or `UNRESOLVED` — the outstanding work, which the comments alone do not tell you. | read-only, idempotent |
| `getPullRequestMergeability` | Bitbucket's own dry run of a merge: state, permission, conflicts, every configured merge check (approvals, builds, tasks…) and the merge queue, blocking checks first — the check to make before `mergePullRequest`. | read-only, idempotent |
| `createPullRequest` | Opens a new pull request. Title and source branch are required, and `closeSourceBranch` and `draft` are settable here. Reviewers are account UUIDs and are entirely optional: omit `reviewers` for the repository's own default-reviewer rule, or pass `[]` to open it with nobody on it. | write, **not** destructive |
| `updatePullRequest` | Changes an existing pull request's title, description, destination branch, reviewer list, `closeSourceBranch` flag or `draft` status. `reviewers` replaces the whole list; the two flags are only reachable here once the pull request is open. | write, destructive |
| `addPullRequestComment` | Posts a comment: general, a reply, or inline on a line of the diff — anchored by `codeSnippet` copied verbatim out of the diff, or by `line` plus `lineType`. | write, **not** destructive |
| `updatePullRequestComment` | Corrects one of your own comments, or deletes it. The old text is gone either way; an edited inline comment keeps its line. | write, destructive, idempotent |
| `resolvePullRequestComment` | Marks a comment thread resolved, or reopens it — any top-level comment, inline or on the pull request as a whole. Asking for the state it is already in is not an error. | write, **not** destructive, idempotent |
| `addPullRequestTask` | Adds a task — one tracked item of work, optionally hung off a comment. Bitbucket counts these, and a repository can require them resolved before merging. | write, **not** destructive |
| `updatePullRequestTask` | Ticks a task off, reopens it, or rewrites its text. | write, **not** destructive, idempotent |
| `setPullRequestReviewStatus` | Sets the authenticated user's own review state: `APPROVED`, `CHANGES_REQUESTED` or `UNAPPROVED` (clears both flags). | write, **not** destructive, idempotent |
| `mergePullRequest` | Merges a pull request into its destination branch, with an optional merge strategy. When Bitbucket merges in the background or through a merge queue it waits up to 25 seconds, reporting progress — up to 30 minutes when the client runs it as an MCP task; a merge still under way comes back `QUEUED`, never as a failure. | write, destructive |
| `declinePullRequest` | Declines a pull request, closing it without merging. | write, destructive |
| `listPipelines` | Lists a repository's pipeline runs, newest first, filterable by branch, commit or state — the answer to "is CI green?", and the bridge from a pull request to its builds. | read-only, idempotent |
| `getPipeline` | Reads one run with its steps: which step failed, its `errorMessage`, and the `stepUuid` to read next. Often the whole answer without touching a log. With `includeTestReport`, also says how many of the failed step's tests passed, failed, errored and were skipped, and names the first 20 that failed, with each one's message and stack trace. | read-only, idempotent |
| `waitForPipeline` | Waits for one run — named, or the newest of a commit just pushed — to finish, and returns it as `getPipeline` does. One call instead of polling: an MCP task the client polls for up to an hour, or an answer within 25 seconds for a client without tasks. | read-only, idempotent |
| `getPipelineStepLog` | Reads a step's build log — the **end** by default, where a step running under `set -e` reports what broke, or the lines matching `pattern` anywhere in it. Always truncated, always visibly. | read-only, idempotent |
| `listCodeInsights` | Lists a commit's Code Insights reports and the file-and-line findings behind the failing ones — the one build signal that points at the code rather than at a log. | read-only, idempotent |

The five pipeline tools are read-only by design: running or stopping a build needs a write scope on
top of the read one and spends the workspace's build minutes, and the problem they exist for is
diagnosis. Reading pipelines does need one scope the pull-request tools do not — see
*[Authentication](#authentication)*.

Two tools wait on Bitbucket: `waitForPipeline` for a run to finish, and `mergePullRequest` for a
merge queue. A client that supports MCP tasks — the `io.modelcontextprotocol/tasks` extension on
protocol 2026-07-28, which Claude Code has from v2.1.304 — gets a task back at once and polls it
itself, so the model spends no turns waiting: a run is followed for up to an hour, a queued merge
for up to 30 minutes. Every other tool always answers directly, and every client gets all of them:
without tasks the two waits are cut at 25 seconds and report how far they got.

Every tool is annotated open-world (it talks to a live Bitbucket workspace) and returns structured
content. `Destructive` defaults to *true* in the MCP SDK, so the six write tools that do not
destroy anything say otherwise explicitly — a client should prompt before a merge, not before a
comment. The full annotation table, and the three rows that are judgement calls rather than readings
of the API, are in [the tools' AGENTS.md](src/Bitbucket.Mcp/Tools/AGENTS.md#tool-table).

## Install

Two channels, one binary. The **Native AOT binary is the recommended one** — self-contained,
nothing to install, roughly ten milliseconds to start. The
[NuGet package](https://www.nuget.org/packages/bitbucket-mcp) is the convenience one: no download
step, at the cost of needing the .NET 10 SDK for `dnx`, which then runs that same binary on the five
platforms below.

### Native AOT binary (recommended)

Download the archive for your platform from
[GitHub Releases](https://github.com/lahma/bitbucket-mcp/releases) and extract it. Each archive is
named `bitbucket-mcp-{version}-{rid}` and contains the executable, `LICENSE` and this `README.md`.

| Platform | RID | Archive |
|---|---|---|
| Windows x64 | `win-x64` | `bitbucket-mcp-{version}-win-x64.zip` |
| Windows ARM64 | `win-arm64` | `bitbucket-mcp-{version}-win-arm64.zip` |
| Linux x64 | `linux-x64` | `bitbucket-mcp-{version}-linux-x64.tar.gz` |
| Linux ARM64 | `linux-arm64` | `bitbucket-mcp-{version}-linux-arm64.tar.gz` |
| macOS Apple silicon | `osx-arm64` | `bitbucket-mcp-{version}-osx-arm64.tar.gz` |

The Linux binaries need glibc 2.34 or newer — Ubuntu 22.04, Debian 12, RHEL 9 and their
successors. The release checks that floor on every build, so it cannot move without a release note.

```bash
tar -xzf bitbucket-mcp-1.6.0-linux-x64.tar.gz
chmod +x bitbucket-mcp
./bitbucket-mcp --version
```

There is no runtime to install: the binary is self-contained. Put it wherever you like and note
the absolute path — that is what the MCP client configuration needs.

With no arguments the binary speaks MCP over stdio. It also has three CLI modes:

```
bitbucket-mcp login      Authenticate with Bitbucket via the OAuth browser flow.
bitbucket-mcp logout     Delete the cached OAuth tokens.
bitbucket-mcp status     Show the current authentication status.
```

### NuGet package (`dnx`)

The same server is published to nuget.org as
[`bitbucket-mcp`](https://www.nuget.org/packages/bitbucket-mcp), a .NET tool package carrying the
`McpServer` package type. It points `dnx` at one package per platform: `bitbucket-mcp.win-x64`,
`.win-arm64`, `.linux-x64`, `.linux-arm64` and `.osx-arm64` hold the Native AOT binary the release
archives ship, and `bitbucket-mcp.any` a framework-dependent build for every other platform. `dnx`
— part of the .NET 10 SDK — picks the right one, downloads it and runs it in one step, so there is
nothing to install and nothing to keep up to date by hand:

```bash
dnx bitbucket-mcp@1.6.0 --yes status
```

`--yes` accepts the download prompt and is consumed by `dnx` itself; everything after it is passed
to the server, so `login`, `logout` and `status` work exactly as they do on the binary. With no
trailing verb the server speaks MCP over stdio, which is how a client should launch it:

```json
{
  "servers": {
    "bitbucket": {
      "type": "stdio",
      "command": "dnx",
      "args": ["bitbucket-mcp@1.6.0", "--yes"],
      "env": {
        "BITBUCKET_OAUTH_KEY": "...",
        "BITBUCKET_OAUTH_SECRET": "..."
      }
    }
  }
}
```

Pin the version (`@1.6.0`) rather than floating: an MCP server is something an agent runs on your
behalf, and a pinned version is one you decided to run. `dnx` is part of the .NET 10 SDK — if a
client reports *the command "dnx" was not found*, that is what is missing — but on the five native
platforms the server it starts needs no runtime: through `dnx`, `initialize` and `tools/list` take
about 0.3 s, against about 0.6 s for the framework-dependent package that versions before 1.4.0
shipped (win-x64, measured with a warm cache). The first run also has to download the package. The
Linux packages need glibc 2.34 or newer, like the archives; on any other platform the `any` package
runs on the installed .NET runtime, 10 or newer.

Releases are pushed to nuget.org by `.github/workflows/publish.yml`, a workflow only a `v*.*.*` tag
can start, using [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing):
the workflow exchanges its GitHub OIDC token for an API key that lives minutes. There is no NuGet
API key stored in this repository, so there is none to leak. The same workflow then lists the version
in the official [MCP Registry](https://registry.modelcontextprotocol.io) as
`io.github.lahma/bitbucket-mcp`, logged in the same way, so clients and catalogues that read the
registry find the server and the `dnx` command that runs it.

## Authentication

Three mechanisms, in this precedence order. The first one that is configured wins, and the rest
are ignored:

1. `BITBUCKET_ACCESS_TOKEN` — sent as `Bearer`.
2. `BITBUCKET_EMAIL` + `BITBUCKET_API_TOKEN` — sent as `Basic base64(email:token)`.
3. `BITBUCKET_OAUTH_KEY` + `BITBUCKET_OAUTH_SECRET` — the OAuth 2.0 browser flow.

`bitbucket-mcp status` prints which one is in effect without printing any of the values.

Bitbucket **app passwords were removed on 2026-07-28** and are not implemented here. If a guide
tells you to create one, it is out of date.

### OAuth consumer setup

Recommended: the tokens it produces are refreshed silently, so nothing has to be rotated by hand.

OAuth consumers live in **workspace settings**. Not in your personal or account settings, and not
on admin.atlassian.com — those are the two places people look first, and the page is in neither.
Every plan has it, Free included. The direct URL:

```
https://bitbucket.org/{workspace}/workspace/settings/api
```

`{workspace}` is the workspace **slug** — the first segment of a repository URL,
`bitbucket.org/{workspace}/{repository}` — not the workspace's display name.

To navigate there instead: click your **avatar** and pick the workspace the repositories live in,
under *Recent workspaces* or *All workspaces* → the **Settings** cog in the top navigation →
**Workspace settings**, which is the entry under the *Bitbucket Administration* heading in that
menu, not the personal settings above it → **Apps and features** in the sidebar → **OAuth
consumers**.

Then:

1. **Add consumer**.
2. Fill in:
   - **Name**: anything, for example `bitbucket-mcp`.
   - **Callback URL**: `http://127.0.0.1:33418/callback` — exactly this string. Bitbucket compares
     it character for character against the redirect the server sends, and a mismatch is the most
     common first-run failure. (If port 33418 is taken, see `BITBUCKET_OAUTH_CALLBACK_PORT` below
     and register the port you pick.)
   - Tick **This is a private consumer**. The server authenticates with the consumer secret at the
     token endpoint, which is what a private consumer means.
3. Under **Permissions**, tick:
   - **Account**: Read
   - **Repositories**: Read and Write
   - **Pull requests**: Read and Write
   - **Pipelines**: Read — only if you want the pipeline tools
4. **Save**, then expand the new consumer to read its **Key** and **Secret**.
5. Put them in the environment:

   ```bash
   export BITBUCKET_OAUTH_KEY=...
   export BITBUCKET_OAUTH_SECRET=...
   ```

   ```powershell
   $env:BITBUCKET_OAUTH_KEY = '...'
   $env:BITBUCKET_OAUTH_SECRET = '...'
   ```

6. Sign in once:

   ```
   bitbucket-mcp login
   ```

   A browser opens on Bitbucket's authorization page; one click sends the code back to the
   loopback listener, and the tokens are cached on disk. The command prints the granted scopes,
   the access-token expiry and the cache location.

After that, `bitbucket-mcp status` reports the cached grant and the server keeps it alive on its
own: the access token is renewed before the expiry Bitbucket reports for it, and Bitbucket's
single-use refresh tokens are rotated and persisted atomically, serialised across concurrent
processes. `bitbucket-mcp logout` deletes the cache (it does not revoke the grant at Bitbucket's
end — delete the consumer for that).

If an MCP client starts the server before anyone has signed in, the first tool call starts the
sign-in itself and blocks up to `BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS`. A client that supports URL
elicitation — Claude Code does — shows Bitbucket's sign-in link in its own window and opens it once
you agree; with any other client the server opens the browser. Running `login` up front is what
keeps that from happening mid-conversation.

#### Can't see OAuth consumers?

Three things account for almost every case, in the order they are worth checking:

1. **You are in personal settings, not workspace settings.** The avatar menu offers both, one under
   each heading, and OAuth consumers have not lived under the personal one for years. *Apps and
   features* → *OAuth consumers* only exists under **Workspace settings**. Going straight to
   `https://bitbucket.org/{workspace}/workspace/settings/api` sidesteps the choice.

2. **The workspace is a legacy personal workspace** — one that was auto-created for you and is
   named after your username. In those, *Apps and features* is shown **only to the workspace
   owner**: a user with the Admin role does not see it either, which is what makes this one
   confusing on a shared workspace. Sign in as the owner, or create the consumer in a regular
   workspace. Atlassian documents it as
   [Apps and features settings are missing for admins in personal workspace](https://support.atlassian.com/bitbucket-cloud/kb/apps-and-features-settings-are-missing-for-admins-in-personal-workspace/)
   (BCLOUD-20342).

3. **You have no workspace at all.** Personal workspaces are no longer created automatically at
   signup, and an account without one has no workspace settings to open. Create a workspace at
   admin.atlassian.com → **Atlassian apps** → **Add app** → **Bitbucket**, which since early 2026 is
   where Bitbucket workspaces come from.

If none of that helps, skip OAuth: an [Atlassian API token](#tokens) supports every operation this
server performs, writes included, and needs no consumer.

### Tokens

For headless machines, CI, or when you would rather not create a consumer.

**Workspace, project or repository access token** — created under the workspace's, project's or
repository's **Settings** → **Access tokens**, with the *Pull requests: Write* and *Repositories:
Write* scopes:

```bash
export BITBUCKET_ACCESS_TOKEN=...
```

**Atlassian API token** — created at
[id.atlassian.com/manage-profile/security/api-tokens](https://id.atlassian.com/manage-profile/security/api-tokens).
Use the **Create API token with scopes** button. The plain *Create API token* button next to it
produces an unscoped token, and an unscoped token does not work against the Bitbucket API at all.
Choose **Bitbucket** as the app, then grant all four of these scopes:

- `read:repository:bitbucket`
- `write:repository:bitbucket`
- `read:pullrequest:bitbucket`
- `write:pullrequest:bitbucket`

Add `read:pipeline:bitbucket` as a fifth if you want the pipeline tools. Reading Bitbucket
Pipelines is a separate permission from reading the repository, so a token holding only the four
above answers 403 on `listPipelines`, `getPipeline`, `waitForPipeline` and `getPipelineStepLog` — `listCodeInsights`
keeps working, because it reads the commit rather than the pipeline.

The `:bitbucket` suffix is part of the scope id, not a description of it. The scopes do **not**
imply one another: creating, updating, commenting on, approving, merging or declining a pull
request needs `read:pullrequest:bitbucket` *and* `write:pullrequest:bitbucket`, and a write scope
granted on its own answers 403. Scopes cannot be edited afterwards — a token with the wrong set has
to be replaced.

Pair the token with the account's email. It is a **Basic** credential —
`base64(email:token)` — which is exactly what these two variables produce:

```bash
export BITBUCKET_EMAIL=you@example.com
export BITBUCKET_API_TOKEN=...
```

`BITBUCKET_ACCESS_TOKEN` also works for an API token — Atlassian added `Bearer` support for them on
2026-08-18, and this server verifies it. The `BITBUCKET_EMAIL` + `BITBUCKET_API_TOKEN` pair remains
the documented path because it is what `bitbucket-mcp status` reports and what pairs with the rest
of this section; either way it is the **scopes** that decide whether a call succeeds, not which
header carried the token. With the scopes above, an API token drives every operation this server
performs, writes included.

Tokens are read from the environment only. Nothing is cached, and `bitbucket-mcp login` is neither
needed nor used in this mode.

## Client configuration

MCP clients launch the binary with an environment block and talk to it over stdio. Use the
absolute path to the executable.

### Claude Code

The shortest path is the plugin — it wires the server *and* the workflow skill in one step, and
prompts for the credentials. See [Agent skill](#agent-skill). To register only the server, which on
Claude Code 2.1.331 and later still brings the skill, served by the server itself:

```bash
claude mcp add bitbucket \
  --env BITBUCKET_OAUTH_KEY=... \
  --env BITBUCKET_OAUTH_SECRET=... \
  --env BITBUCKET_DEFAULT_WORKSPACE=my-workspace \
  -- /usr/local/bin/bitbucket-mcp
```

```powershell
claude mcp add bitbucket --env BITBUCKET_OAUTH_KEY=... --env BITBUCKET_OAUTH_SECRET=... -- C:\tools\bitbucket-mcp\bitbucket-mcp.exe
```

### VS Code

`.vscode/mcp.json` in the workspace (or the user-level `mcp.json`):

```json
{
  "servers": {
    "bitbucket": {
      "type": "stdio",
      "command": "C:\\tools\\bitbucket-mcp\\bitbucket-mcp.exe",
      "env": {
        "BITBUCKET_OAUTH_KEY": "...",
        "BITBUCKET_OAUTH_SECRET": "...",
        "BITBUCKET_DEFAULT_WORKSPACE": "my-workspace"
      }
    }
  }
}
```

### Claude Desktop

`claude_desktop_config.json` (`%APPDATA%\Claude\` on Windows,
`~/Library/Application Support/Claude/` on macOS):

```json
{
  "mcpServers": {
    "bitbucket": {
      "command": "/usr/local/bin/bitbucket-mcp",
      "env": {
        "BITBUCKET_OAUTH_KEY": "...",
        "BITBUCKET_OAUTH_SECRET": "..."
      }
    }
  }
}
```

Setting `BITBUCKET_DEFAULT_WORKSPACE` is worth it if you mostly work in one workspace: the
`workspace` parameter becomes optional on every tool, which is one less thing for the model to get
wrong. It is the workspace **slug** — the first URL segment of
`bitbucket.org/{workspace}/{repository}` — not its display name.

## Environment variables

Configuration is environment variables only; there are no config files and no configuration
providers. Every value is read once at startup, and a malformed or out-of-range value falls back
to the documented default rather than failing the process, since in server mode stdout is the
protocol channel. Each one that falls back is reported: the server logs a warning to stderr at
startup naming the variable, the value it ignored and the default it uses, and
`bitbucket-mcp status` lists the same lines.

| Variable | Default | Meaning |
|---|---|---|
| `BITBUCKET_ACCESS_TOKEN` | — | Bearer token (workspace, project or repository access token). Highest precedence; bypasses OAuth entirely. |
| `BITBUCKET_EMAIL` | — | Atlassian account email, paired with `BITBUCKET_API_TOKEN`. |
| `BITBUCKET_API_TOKEN` | — | Atlassian API token. With the email, sent as `Basic base64(email:token)`. Second precedence. |
| `BITBUCKET_OAUTH_KEY` | — | OAuth consumer key (browser flow). |
| `BITBUCKET_OAUTH_SECRET` | — | OAuth consumer secret (browser flow). |
| `BITBUCKET_OAUTH_CALLBACK_HOST` | `127.0.0.1` | Host in the redirect URI. Must match the consumer's registered callback URL. |
| `BITBUCKET_OAUTH_CALLBACK_PORT` | `33418` | Port in the redirect URI, 1–65535. Must match the consumer's registered callback URL. |
| `BITBUCKET_DEFAULT_WORKSPACE` | — | Default for the `workspace` tool parameter. The URL slug, not the display name. |
| `BITBUCKET_MCP_TOKEN_FILE` | per-OS (see [Security](#security)) | Full path of the OAuth token cache file, overriding the per-OS default. |
| `BITBUCKET_MCP_NO_BROWSER` | `0` | `1` turns the interactive sign-in off: no browser is launched and no sign-in link is offered to the client, and a call that needs a sign-in fails with what to do instead. Accepts `1/true/yes/on` and `0/false/no/off`. |
| `BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS` | `180` | Bound, in seconds (1–3600), on a browser sign-in started from inside a tool call. |
| `BITBUCKET_MCP_SKILLS` | `on` | `off` stops serving the [workflow skill](#agent-skill) over MCP: the server then declares neither the Skills extension nor the `resources` capability. The Claude Code plugin sets it, because it installs the skill itself. Accepts `1/true/yes/on` and `0/false/no/off`. |
| `BITBUCKET_MCP_LOG_LEVEL` | `Information` | Minimum level for the stderr logger: `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`. |
| `BITBUCKET_MCP_MAX_LINES_PER_FILE` | `400` | Diff lines returned per file before truncation (1–100000). Overridable per call with `maxLinesPerFile`. |
| `BITBUCKET_MCP_MAX_DIFF_LINES` | `4000` | Diff lines returned per response before truncation (1–1000000). |
| `BITBUCKET_MCP_MAX_DIFF_CHARS` | `40000` | Characters of diff text returned per response before truncation (1000–10000000), headers and truncation markers included. The default keeps a result under the 50,000 characters above which Claude Code saves a tool result to a file instead of showing it to the model; raise it for a client without that limit. |
| `BITBUCKET_MCP_MAX_LOG_LINES` | `200` | Pipeline log lines returned per call (1–5000). Overridable per call with `maxLines`. |
| `BITBUCKET_MCP_MAX_LOG_BYTES` | `262144` | Byte budget for one log read (4096–8388608), and therefore the upper bound on what a log costs in memory however large the file is. |
| `BITBUCKET_MCP_MAX_LOG_CHARS` | `40000` | Characters of log text returned per call before truncation (1000–10000000), in every mode. Sized like `BITBUCKET_MCP_MAX_DIFF_CHARS`. |

## Usage

The workflow the server is designed around is **diffstat first**. A whole-pull-request diff is
both what Bitbucket refuses to build on large pull requests (HTTP 555) and what burns the model's
context when it succeeds, so the diff tool defaults to listing files and fetches content only for
the paths you name.

A review, end to end:

1. **Find the pull request.**

   ```text
   listPullRequests { "repository": "my-repo", "state": "OPEN" }
   ```

   Returns a summary per pull request — including its `url` on bitbucket.org — plus a `nextCursor`
   when there are more pages. Add `"sourceBranch": "feature/clamp"` to ask whether one branch
   already has a pull request, which is the check to make before opening another one.

2. **Read it.**

   ```text
   getPullRequest { "repository": "my-repo", "pullRequestId": 42 }
   ```

   Description, state, branches, reviewers and their approvals. This is also one place reviewer
   **UUIDs** come from — `{01234567-89ab-cdef-0123-456789abcdef}`, in braces. Bitbucket rejects
   names, nicknames and email addresses as reviewers, so they are never guessed here. On a
   repository with no pull requests yet, `listDefaultReviewers` is where to get them instead.

3. **See what changed.**

   ```text
   getPullRequestDiff { "repository": "my-repo", "pullRequestId": 42 }
   ```

   A list of files with per-file added/removed counts, paginated. This is what the tool does with
   no `paths` and no `mode` — the whole workflow's default.

4. **Fetch only the files worth reading.**

   ```text
   getPullRequestDiff {
     "repository": "my-repo", "pullRequestId": 42,
     "paths": ["src/Api/Client.cs", "src/Api/Retry.cs"]
   }
   ```

   Naming `paths` is what selects the diff — `mode` does not have to be set, and setting it to
   `"diffstat"` alongside `paths` is refused rather than silently ignored. Paths are spelled
   exactly as diffstat reported them. The response carries `truncated`, and a truncated diff is never
   presented as a whole one. A cut file ends in a visible marker that names the call that shows the
   rest, or says that no call does because the file is larger than one response holds. The `hint`
   says how many files were left out whole.

5. **Comment on a line.**

   ```text
   addPullRequestComment {
     "repository": "my-repo", "pullRequestId": 42,
     "path": "src/Api/Retry.cs",
     "codeSnippet": "        await Task.Delay(delay, cancellationToken);",
     "content": "This ignores Retry-After."
   }
   ```

   `codeSnippet` is the line's text copied verbatim out of the diff. It is resolved against the
   file's diff to derive the anchor, which is far more reliable than counting lines; an ambiguous
   or missing snippet comes back as an error listing the candidate lines rather than a comment on
   the wrong line. `line` plus `lineType` (`ADDED`, `REMOVED`, `CONTEXT`) is the fallback.

6. **Turn a remark into something that has to be dealt with.**

   ```text
   addPullRequestTask {
     "repository": "my-repo", "pullRequestId": 42,
     "content": "Honour Retry-After here.",
     "commentId": 987654321
   }
   ```

   A comment can be read and forgotten; a task is counted, and a repository can require every task
   resolved before it will merge. `listPullRequestTasks` shows what is still `UNRESOLVED`, and
   `updatePullRequestTask` ticks one off. Once a thread has been dealt with,
   `resolvePullRequestComment` marks it resolved — the same tick, on the comment side.

7. **Approve.**

   ```text
   setPullRequestReviewStatus {
     "repository": "my-repo", "pullRequestId": 42,
     "status": "APPROVED", "comment": "Looks good."
   }
   ```

   Affects only the authenticated user's own stance. `UNAPPROVED` withdraws both an approval and a
   change request. Naming the `sourceCommit` you reviewed in `comment` is what lets a later
   re-review start from it: Bitbucket records no commit against a review.

8. **Re-review only what changed since.**

   ```text
   getPullRequestDiff { "repository": "my-repo", "pullRequestId": 42, "sinceCommit": "3f9a1c2" }
   ```

   `sinceCommit` is the `sourceCommit` you reviewed last. The result is the plain diff from it to
   the pull request's source commit now — the changed files, or with `paths` their diffs, under
   the same budgets — and its `range` names both ends: `range.to` is the `sinceCommit` of the
   next round. It needs no checkout, and it still answers after a force-push, as long as Bitbucket
   still has the old commit. When the branch was rebased, `range.hint` says so: the diff then also
   holds what the new base brought in.

9. **Check what blocks the merge, then merge.**

   ```text
   getPullRequestMergeability { "repository": "my-repo", "pullRequestId": 42 }
   ```

   Bitbucket's own dry run of the merge: the pull request's state, your permission, git conflicts,
   every merge check the repository configures — required approvals, successful builds, resolved
   tasks — and the merge queue, each `blocking` or not, the blocking ones first.
   `listPullRequestStatuses` then names the build behind a blocking build check, with the URL of
   its run; an empty list means nothing has reported yet, which is not the same as passing.

   `mergePullRequest` either merges, or — when Bitbucket merges in the background or holds the pull
   request in its branch's merge queue — waits up to 25 seconds and answers `QUEUED`. A queued merge
   is under way: do not merge again, and follow it with `getPullRequest` until it shows `MERGED`.
   Run as an MCP task, it follows the queue itself, for up to 30 minutes.

10. **Wait for the build, and when it is red, find out why.**

    ```text
    waitForPipeline { "repository": "my-repo", "commit": "cbdb1c937854dda0367163e91df93f55356e79cd" }
    ```

    One call after a push, instead of polling: it picks up the commit's run once Bitbucket has
    created it and returns it finished. A client without MCP tasks gets an answer within 25 seconds,
    and while `completed` is `false` the hint names the `pipeline` to call again with. For a run that
    is already over, `listPipelines` finds it and `getPipeline` reads it:

    ```text
    listPipelines { "repository": "my-repo", "targetBranch": "feature/clamp" }
    getPipeline   { "repository": "my-repo", "pipeline": "8173" }
    ```

    Both return the run's steps, `failedStepUuid`, and each step's `errorMessage` — which is
    frequently the whole answer ("the step timed out", "the image could not be pulled") without
    reading a log at all. When the failed step runs tests, `getPipeline` with
    `"includeTestReport": true` adds its test report: how many tests passed, failed, errored and
    were skipped, and in `failedTests` the first 20 that failed or errored, sorted by name, each with
    its class, its message and its stack trace. Pipelines builds that report from the JUnit-style XML
    a step leaves in `test-results/`, `test-reports/`, `surefire-reports/`, `failsafe-reports/` or
    `TestResults/`, and lists the failing tests in the minute or so after the step ends; the hint
    says when some are still missing, and the log search below finds the ones past the first 20.
    When neither answers the question, the log is next:

    ```text
    getPipelineStepLog {
      "repository": "my-repo", "pipeline": "8173",
      "stepUuid": "{951411fa-aa47-472c-80ce-4f4f4899d1b3}"
    }
    ```

    That returns the **end** of the log, because a step runs under `set -e` and the last thing
    printed is the thing that broke. Pass `pattern` to search the whole log for a literal string
    instead. Either way the response is capped, the cut is marked inside the text, and `truncated`
    says so. `listCodeInsights` with the run's `commitHash` is often faster than any of it: a linter
    or test reporter names the file, the line and the message directly.

Two conventions worth repeating, because they are what the server's `initialize` instructions
spend their budget on:

- **Cursors are opaque.** Pass a result's `nextCursor` back as `cursor` verbatim. It is a
  base64url-encoded, validated Bitbucket URL, not something to edit or construct. Every filter is
  already encoded in it, so the other arguments are ignored when a cursor is passed.
- **Reviewers are UUIDs**, in braced form, read from `listDefaultReviewers` or `getPullRequest`.

## Agent skill

The workflow above is also shipped as an [Agent Skill](https://agentskills.io) — the open
`SKILL.md` format most coding agents now read — at
[`.claude/skills/bitbucket-pull-requests/SKILL.md`](.claude/skills/bitbucket-pull-requests/SKILL.md).

The server already teaches its own conventions: the tool schemas and the `initialize` instructions
arrive in every session. What they cannot teach is the *order* — diffstat before diff content,
build statuses before a merge, the duplicate check before opening a pull request — because each
schema only describes its own tool. That, plus the recovery moves (555, an ambiguous `codeSnippet`,
403, 429) and when to ask local git instead of spending an API call, is what the skill holds. Only
its one-paragraph description is always in context; the body loads when a Bitbucket task actually
starts.

There is exactly one copy of the file, and everything below serves or installs that copy.

### From the server itself

The binary carries the file and serves it over MCP, through the
[Skills extension](https://modelcontextprotocol.io/extensions/skills/overview)
(`io.modelcontextprotocol/skills`), at `skill://bitbucket-pull-requests/SKILL.md`. A client that
supports the extension lists the skill beside the tools, so a server installed with `dnx` or
`claude mcp add` brings its playbook along, and it is always the playbook written for that binary's
tools. Claude Code loads MCP skills from 2.1.331, over protocol revision 2026-07-28; VS Code has them
on by default since 1.147.

Claude Code decides whether to use 2026-07-28 when it starts the server. A stdio server that is slow
to start can end up on the older handshake, which has no MCP skills, and with
`MCP_PROTOCOL_NEGOTIATION` unset Claude Code can skip asking a stdio server again for up to seven
days. The binary itself starts in milliseconds, but the first `dnx` run of a version, after an
install or an upgrade, downloads the package first, which can take several seconds. So after
installing or upgrading, start that version once yourself before Claude Code does:

```bash
dnx bitbucket-mcp@1.6.0 --yes -- status
```

Any command that starts the binary works; `status` also shows which credential the server will
use. If the skill still does not appear, set `MCP_PROTOCOL_NEGOTIATION=auto` for Claude Code and
select **Reconnect** on the server's `/mcp` page; *[Troubleshooting](#troubleshooting)* has the rest.

Claude Code does not load MCP skills everywhere yet: not in `claude -p` or the Agent SDK, not on
Bedrock or Vertex or with an API-key login, and on Team and Enterprise plans only once an admin
enables them. The plugin below installs the skill as a plugin skill, which works in all of those.
`BITBUCKET_MCP_SKILLS=off` stops the server serving it, for when the skill reaches a client another
way too and would otherwise be listed twice.

### Claude Code: the plugin

This repository is also its own [plugin marketplace](https://code.claude.com/docs/en/plugin-marketplaces),
so one install delivers **both** the skill and the server:

```
/plugin marketplace add lahma/bitbucket-mcp
/plugin install bitbucket-mcp@bitbucket-mcp
```

or, without starting a session:

```bash
claude plugin marketplace add lahma/bitbucket-mcp
claude plugin install bitbucket-mcp@bitbucket-mcp
```

Every prompt is optional, and leaving one blank now genuinely means "not set": the manifest passes
answers under `CLAUDE_PLUGIN_OPTION_*` names and the server reads those in preference to the plain
`BITBUCKET_*` ones, so a blank prompt falls through to whatever your environment already had. (Before
1.2.1 a blank prompt overwrote it — see *[Troubleshooting](#troubleshooting)*.)

Enabling it asks for your credentials in a dialog — Atlassian e-mail plus API token is the shortest
way in, or the OAuth consumer key and secret for the browser flow, plus an optional default
workspace. Every field is optional and each maps to the environment variable of the same name in
*Environment variables* below; secrets go to the OS keychain rather than to `settings.json`. Nothing
has to be downloaded first: the plugin runs the server with `dnx`, so it needs the .NET 10 SDK,
and it is **pinned to the release it shipped with** rather than floating, so the skill and the
server it describes always move together. `/plugin update` picks up the next release. The plugin
also sets `BITBUCKET_MCP_SKILLS` to `off` for the server it starts: it installs the skill itself,
and a client would otherwise list it twice, once as the plugin's skill and once as the server's.

Working inside a checkout of this repository needs none of that — `.claude/skills/` is loaded as a
project skill automatically.

### Any other tool

The skill installs from this repository with either of the two ecosystem CLIs, both of which read
`.claude/skills/` out of the source repo and write to whatever location your agent expects:

```bash
npx skills add lahma/bitbucket-mcp --skill bitbucket-pull-requests -a codex -y
gh skill install lahma/bitbucket-mcp bitbucket-pull-requests --agent codex
```

Replace `codex` with `claude-code`, `cursor`, `gemini-cli` or `github-copilot`. Or copy the
directory by hand — it is one file:

| Tool | Where it looks |
|---|---|
| **Claude Code** | `.claude/skills/` in the project, or `~/.claude/skills/` |
| **Cursor** | `.agents/skills/`, `.cursor/skills/`, and `.claude/skills/` for compatibility |
| **VS Code / GitHub Copilot** | `.github/skills/`, `.claude/skills/`, `.agents/skills/` |
| **OpenAI Codex** | `.agents/skills/` only |
| **Gemini CLI** | `.agents/skills/` or `.gemini/skills/` |

The frontmatter uses only the six fields the Agent Skills spec defines, so the same file also
uploads to claude.ai and the Skills API unchanged.

Both the skill and the plugin manifests are checked against the server on every build: one test
cross-references every tool the skill names against the real tool inventory in both directions, so
it can neither name a tool that does not exist nor quietly omit one that does; another reads the
skill back from the server over MCP and requires the very bytes of the file; another asserts that
the plugin's skill path still resolves, that its version is the one in `CHANGELOG.md`, that the
`dnx` pin matches it, and that every credential it prompts for reaches the server.

## Troubleshooting

Start with `bitbucket-mcp status`: it prints which credential would win, the exact callback URL
the server will use, the token cache path and what is in it — and none of the values.

**The plugin ignores a `BITBUCKET_*` variable you already had set.** Fixed in **1.2.1**; upgrade
with `/plugin update`. Before that, the manifest wrote all six credential prompts into the server's
environment even when they were left blank, and a blank prompt arrives as an empty string rather
than being omitted — so it overwrote the variable you had. Because the three auth mechanisms form a
precedence chain, this did not fail loudly: it demoted you to the next mechanism, or to a browser
sign-in you never asked for. `bitbucket-mcp status` now names the variable each credential actually
came from, which is how you tell "my token is being ignored" from "my token is wrong".

**401 with "API Token provided has no Bitbucket scopes."** The token is valid; it simply has no
Bitbucket permission attached, which is what the plain *Create API token* button produces. Signing
in again will not help and neither will changing which variable holds it. Create a new one with
**Create API token with scopes**, choose *Bitbucket* as the app, and grant the scopes listed under
*[Tokens](#tokens)* — a token's scopes cannot be edited after it is created.

**403 Forbidden on a pull-request write.** It is not an endpoint limitation. Every Bitbucket
pull-request endpoint this server calls — create, update, comment, approve, request changes, merge,
decline — accepts an Atlassian API token, and the old "this endpoint does not support token-based
authentication" advice no longer applies. Check three things, in this order:

1. **Both scopes, not just the write one.** The scopes do not imply each other, so a token holding
   only `write:pullrequest:bitbucket` is a 403 on every pull-request write. The set is
   `read:repository:bitbucket`, `write:repository:bitbucket`, `read:pullrequest:bitbucket` and
   `write:pullrequest:bitbucket`; a token's scopes cannot be changed after it is created, so a
   wrong set means a new token. The OAuth equivalent is the consumer's permissions — *Account:
   Read*, *Repositories: Read and Write*, *Pull requests: Read and Write*, which is
   `pullrequest`, `pullrequest:write`, `repository` and `repository:write` on the wire. After
   widening a consumer's permissions, run `bitbucket-mcp logout` then `bitbucket-mcp login`: the
   cached grant still carries the old scopes.
2. **Not the header.** An API token works both as `Basic` (`BITBUCKET_EMAIL` +
   `BITBUCKET_API_TOKEN`) and as `Bearer` (`BITBUCKET_ACCESS_TOKEN`) — Bitbucket has accepted both
   since 2026-08 — so a 403 is never explained by which variable was used. `bitbucket-mcp status`
   prints which one is in effect. (Older guides that say Bearer is rejected predate the change.)
3. **The account's own access.** Scopes cannot grant more than the account has: the user the
   credential belongs to needs write access to the repository. A 403 that survives the first two
   checks is usually this one.

**403 Forbidden on a pipeline tool.** Different cause from the one above: reading Bitbucket
Pipelines needs a scope the pull-request tools never asked for, so any credential created before
these tools existed will answer 403 no matter what repository access it has. Add **Pipelines: Read**
(`pipeline`) to the OAuth consumer, then run `bitbucket-mcp logout` and `bitbucket-mcp login` —
widening a consumer does **not** widen a grant that was already cached. For an API token the scope
is `read:pipeline:bitbucket`, and because scopes cannot be edited that means a new token.
`listCodeInsights` needs neither and often names the failing file and line anyway.

**HTTP 555, "diff too large".** Bitbucket refuses to build diffs beyond roughly 8,000 changed
lines or 200 files, and retrying never helps. Call `getPullRequestDiff` with no `paths` to list the
changed files, then again with `paths=[...]` naming the files you need. This is why listing the
files is what the tool does by default, and why `paths` selects the diff on its own.

**404 on a repository you can see in the browser.** `workspace` and `repository` are the two URL
*slugs* of `bitbucket.org/{workspace}/{repository}`, not display names. Bitbucket also answers 404
rather than 403 for a private repository the credential cannot reach, so check the token's access
if the slugs are right.

**429 Too Many Requests.** Bitbucket's limits are roughly 1,000–10,000 requests per hour. The
client already retries 429/408/502/503/504 with exponential backoff and honours `Retry-After`; a
429 that reaches you survived that. The error quotes the wait Bitbucket asked for when it sent one,
and otherwise says to wait about a minute. Ask for smaller pages, and fetch diffs per file rather
than per pull request.

**"Bitbucket could not be reached".** The network failed the request, after the retries: a name
that did not resolve, a refused or reset connection, TLS, or a proxy. The error quotes what the
connection said. Check that the machine reaches `api.bitbucket.org`, and `bitbucket.org` for a
sign-in. The server goes through the proxy `HTTPS_PROXY` names, with `NO_PROXY` exempting hosts, as
set in the environment the MCP client launches it with.

**Port 33418 is already in use.** Set `BITBUCKET_OAUTH_CALLBACK_PORT` to a free port **and**
change the consumer's registered callback URL to match — Bitbucket compares the redirect URI as a
string. `bitbucket-mcp status` prints the URL the server will use, which is the one to register.

**The sign-in link in the client.** When a tool call needs a sign-in and the client supports URL
elicitation (Claude Code does), the client shows Bitbucket's authorization link and opens it once
you agree; the server opens no browser of its own. After you grant access, Bitbucket sends the
browser back to the callback URL `status` prints — a listener on this machine — and the call carries
on. Declining or dismissing the link fails the call at once with "The Bitbucket sign-in was
declined", and nothing reaches Bitbucket: call again to be offered the link again, or run
`bitbucket-mcp login`. If the link opens but the call still times out, the browser did not reach
the listener: the port is taken (the entry above), or the browser runs on another machine (below).

**The browser does not open.** With a client that does not show the link itself, the server opens
the browser and writes the authorize URL to stderr; open it manually and the listener still picks
up the callback. On a headless or remote machine set
`BITBUCKET_MCP_NO_BROWSER=1` so the server stops trying, and authenticate with
`BITBUCKET_ACCESS_TOKEN` instead — or run `bitbucket-mcp login` on a machine with a browser and
copy the token cache over (it is portable except on Windows, where it is encrypted to the user
account).

**Signed in, but the server still asks for authentication.** Either a token variable is set and
takes precedence over OAuth (`status` says which), or the cache was created with a different
consumer key — the cache records a fingerprint of the key it was obtained with and ignores itself
when it does not match. `bitbucket-mcp logout` followed by `bitbucket-mcp login` resets it.

**OAuth stopped working after a few months away.** A Bitbucket refresh token that goes **three
months unused** expires, and once it has, there is nothing left to renew silently — the grant has
to be established again. Run `bitbucket-mcp login`. Nothing else needs changing: the consumer, its
permissions and the environment variables are all still valid. Normal use never hits this, because
every silent renewal counts as a use.

**Claude Code lists the tools but not the skill.** Run `/mcp` and open the server's page. If it
has no **Protocol** row, Claude Code is using the older handshake, which carries no MCP skills. After
an install or an upgrade, the likely cause is a slow first start while `dnx` downloaded the package,
and Claude Code can then skip asking again for up to seven days. Run the version once yourself
(`dnx bitbucket-mcp@1.6.0 --yes -- status`), set `MCP_PROTOCOL_NEGOTIATION=auto` in the environment
Claude Code starts in so that it asks again sooner, and select **Reconnect**. If the row is there
and the skill still is not, check that your setup is one
[where Claude Code has MCP skills](https://code.claude.com/docs/en/mcp#requirements-for-skills-from-mcp-servers),
and that `BITBUCKET_MCP_SKILLS` is not `off`. The plugin sets it to `off` on purpose, because it
installs the skill itself.

**Nothing works and you want to see why.** `BITBUCKET_MCP_LOG_LEVEL=Debug`. All logging goes to
stderr; MCP clients usually surface it in a server log pane.

## Security

- **The token cache is protected at rest.** On Windows it is DPAPI-encrypted to the current user
  account; everywhere else the file is created `0600` inside a `0700` directory, with the mode set
  before a single byte is written. Writes are atomic (temp file, flush to device, rename), and a
  cache that fails to decode is treated as absent rather than fatal. Locations:

  | OS | Path |
  |---|---|
  | Windows | `%LOCALAPPDATA%\bitbucket-mcp\tokens.json` |
  | macOS | `~/Library/Application Support/bitbucket-mcp/tokens.json` |
  | Linux | `${XDG_STATE_HOME:-~/.local/state}/bitbucket-mcp/tokens.json` |

  `BITBUCKET_MCP_TOKEN_FILE` overrides it, `bitbucket-mcp status` prints it, and
  `bitbucket-mcp logout` deletes it.

- **Secrets are never logged or printed.** Not the tokens, not the consumer secret, not even the
  consumer key — `status` reports which variables are set, never their contents, because a status
  readout has a habit of ending up in a bug report.

- **The OAuth callback is CSRF-protected.** The `state` parameter is 128 bits from the CSPRNG and
  is compared in constant time; anything can connect to a loopback port, and the state value is
  what distinguishes Bitbucket's redirect from a local process guessing at one. The listener binds
  before the link goes to the client or the browser, caps the request it reads, and ignores stray
  connections.

- **Pagination cursors are validated against SSRF.** A cursor arrives as a tool argument from a
  model whose context is full of attacker-influenced text (pull request descriptions, comments,
  diff hunks). A decoded cursor must be `https`, on exactly `api.bitbucket.org`, on the default
  port, with no embedded credentials, under `/2.0/` — otherwise it is not a cursor. Nothing else
  is ever fetched with a live `Authorization` header attached.

- **Credentials are per-request, and a redirect only keeps them inside Bitbucket.**
  `SocketsHttpHandler` strips the `Authorization` header on *every* automatic redirect — including
  a same-host one, which is exactly what Bitbucket's diff and diffstat endpoints answer with — so
  automatic redirects are switched off and the pipeline follows them itself: `GET`/`HEAD` only, at
  most five hops, and the credential is re-attached only when the target is `https` on
  `api.bitbucket.org`. A redirect anywhere else is still followed, but as an anonymous request. The
  header is never set on the `HttpClient` itself, so nothing can leak by default.

- **The supply chain is five direct package references**, resolving to a transitive closure of
  seventeen — every one of them from Microsoft or the official MCP organisation. All of it is
  centrally pinned in `Directory.Packages.props` with transitive pinning on, and the MCP SDK and its
  Tasks extension are pinned to an exact version. Adding one requires a recorded decision in
  [docs/package-budget.md](docs/package-budget.md). Builds are deterministic and SourceLink-enabled, so a release binary can
  be traced back to the commit it came from.

## Building from source

Needs the .NET 10 SDK. `global.json` sets `10.0.100` as the baseline and rolls forward to the
newest installed 10.0.x feature band — deliberately a floor rather than a pin, which is what lets
the build pick up a newer SDK without a repository change.

```bash
git clone https://github.com/lahma/bitbucket-mcp.git
cd bitbucket-mcp

./build.sh Test           # restore, compile, run the tests
./build.sh SmokeTest      # AOT publish + real stdio JSON-RPC exchanges, on both protocol revisions
./build.sh Pack           # the pointer and 'any' NuGet tool packages, into artifacts/packages
./build.sh PackRuntime    # the Native AOT tool package for this machine's platform
```

```powershell
.\build.ps1 Test
.\build.ps1 SmokeTest
.\build.ps1 Pack
.\build.ps1 PackRuntime
```

The orchestrator is [Fallout](https://fallout.build); `build.ps1` / `build.sh` bootstrap the CLI
from `.config/dotnet-tools.json`, so nothing needs installing globally. To publish a binary for a
specific platform:

```
dotnet fallout PublishAot --runtime linux-arm64
```

The executable lands in `artifacts/publish/{rid}/` and the release archive in
`artifacts/archives/`. `CHANGELOG.md` is the version authority — the build parses its top section
and stamps that version into the binary, the package and `.mcp/server.json` (a test fails if the
manifest falls behind). A Native AOT build only targets the operating system it runs on, which is
why each release leg packs its own platform's tool package (`PackRuntime --runtime <rid>`).

## Contributing

Read [AGENTS.md](AGENTS.md) first. It has the handful of hard rules that are easy to break by
accident (no `Console.Write` outside `Cli/`, never hand-edit the generated `build.yml`, never a bare
`build` rule in `.gitignore`), and it points to the file for each area, where the design decisions
and the package budget are recorded.

## License

MIT. See [LICENSE](LICENSE).
