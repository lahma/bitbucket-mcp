# 1.6.0

- `getPipeline` with `includeTestReport` names the failing tests. When the failed step's report
  counts a failed or errored test, one more request reads the first 20 of them, sorted by name, into
  `testReport.failedTests`: each with its name, its whole class name, its suite, its status, its
  message and its stack trace. A long message or stack trace is cut, and says so. Bitbucket lists a
  step's failing tests in the minute or so after the step ends; the hint says when some are still
  missing or are past the first 20, and how to find them in the log. When the list cannot be read,
  the counts still come back.
- `listPipelines` and `waitForPipeline` find the runs of a commit named by an abbreviated hash, such
  as the 12-character `sourceCommit` that `getPullRequest` returns. Bitbucket's filter matches only
  the full hash, so such a commit used to find no run, and `waitForPipeline` kept waiting for a run
  that had already finished. A hash the repository does not have is now reported as an unknown
  commit.
- An error from a pipeline or Code Insights tool quotes Bitbucket's own reason, such as
  "Pipeline with build number '42' not found". Those services apply the server's `fields=` filter
  to their error bodies too, which emptied them to `{}`.
- An inline comment on a file the pull request does not change is refused with "This pull request
  does not change {path}" and the call that lists the files it does change. It used to say that the
  diff was empty.
- The release path counts a nuget.org push as done only when nuget.org answers `Created` or
  `Accepted`. A `409` for an id under another owner's reserved prefix used to count as already
  published, which could leave the pointer package naming a runtime package that was never pushed.
  Any other answer now waits until nuget.org serves the version before the pointer goes out, and a
  publishing key more than ten minutes old is replaced before the pointer is pushed.

# 1.5.1

- A request made after the answer is already in hand no longer throws that answer away.
  `listCodeInsights` still lists a report whose annotations could not be read, and its hint names
  the `reportId` that tries them again. `getPipeline` with `includeTestReport` still returns the run
  when its test report cannot be read, and says why. A look at a queued merge or a running pipeline
  that Bitbucket fails to answer is skipped, not turned into an error: `mergePullRequest` no longer
  reports a merge Bitbucket accepted as a failure that invites a second merge. A `401` or `403` still
  fails the call, and so does a refusal Bitbucket gives about the merge itself.
- A Bitbucket answer that stops arriving part way now ends at the request timeout, 100 s, or 30 s
  for the OAuth token endpoint, with the timeout error. Before, the timeout covered only the
  headers, and such a call waited until the client gave up. A failed request whose body stalls is
  still reported by its status.
- A 404 from a pipeline tool names what it looked for, such as "the log of step {…} of pipeline
  8173 in acme/widgets", and the call that lists what exists. It used to name only the repository
  and give advice about slugs. The pull-request 404 is unchanged.
- `getPipelineStepLog`'s search holds at most 1 MiB characters of one line in memory, where a
  single line of many megabytes, such as an echoed minified bundle, used to be held whole. A longer
  line is searched in its first 1 MiB only, and the result says so.
- A request the network fails after the retries is explained, not reported as "Unexpected error:
  HttpRequestException". The error quotes what the connection said, says that nothing in the request
  needs changing, and points at what to check: that the machine reaches `api.bitbucket.org`, and
  `bitbucket.org` for a sign-in, and the proxy `HTTPS_PROXY` names.
- A configuration value the server cannot use, such as `BITBUCKET_MCP_MAX_DIFF_CHARS=40k`, still
  falls back to its default, and is now reported. The server logs a warning at startup that names
  the variable, the value it ignored and the default it uses, and `bitbucket-mcp status` lists the
  same lines.

# 1.5.0

- The workflow skill now comes with the server. It is served over MCP through the Skills extension,
  at `skill://bitbucket-pull-requests/SKILL.md`, so an install through `dnx` or `claude mcp add`
  gets the playbook the plugin ships, on Claude Code 2.1.331+ and VS Code 1.147+, always matched to
  that binary's tools. `BITBUCKET_MCP_SKILLS=off` turns serving off. The Claude Code plugin turns it
  off, because it installs the skill itself. After installing or upgrading through `dnx`, run
  `dnx bitbucket-mcp@1.5.0 --yes -- status` once. A warm first start lets Claude Code use protocol
  2026-07-28, which MCP skills and tasks need.
- `waitForPipeline` waits for a pipeline run to finish, and returns it as `getPipeline` does. The
  run is named by build number or uuid, or is the newest run of a commit just pushed. A client with
  MCP tasks (Claude Code 2.1.304+) gets a task it polls by itself, for up to an hour, without
  spending model turns. Any other client gets an answer within 25 seconds and a hint to call again.
  A run paused at a manual step ends the wait.
- `mergePullRequest`, run as an MCP task, follows a queued merge until it lands, for up to 30
  minutes. Without tasks it still waits 25 seconds and answers `QUEUED`.
- `getPullRequestDiff` takes `sinceCommit` for a re-review. It lists, or with `paths` diffs, only
  what changed from a commit already reviewed to the pull request's current source commit. That
  needs no checkout, and it works after a force-push too, as long as Bitbucket still has the old
  commit. The result's `range` names both ends, and `range.to` is the next round's `sinceCommit`.
  A commit Bitbucket no longer has gets an error that says so.
- `getPipeline` takes `includeTestReport`. With one more request it reads the failed step's test
  report and returns how many of its tests passed, failed, errored and were skipped. The hint says
  whether to search the log for the failing tests, or to look elsewhere because every test passed.
  Bitbucket's report names no tests that could be relied on, so none are returned.
- When a tool call needs the OAuth sign-in and the MCP client supports URL elicitation, as Claude
  Code does, the Bitbucket sign-in link appears in the client instead of only on stderr. The server
  no longer opens a second browser. A link declined or dismissed in the client fails the call at
  once. A sign-in started from a tool call now gets the whole `BITBUCKET_MCP_AUTH_TIMEOUT_SECONDS`
  instead of being cut off at 100 s. A Bitbucket request that times out is reported as a timeout
  again, not as a cancellation.
- Tool results use relaxed JSON escaping. `+ < > ' "` and non-ASCII text reach the clients that
  read the text block (Codex, Cursor, Gemini CLI, VS Code) as themselves: 7–16% smaller on measured
  diffs and logs. Claude Code reads `structuredContent` and is unaffected.
- `getPullRequestDiff` and `getPipelineStepLog` hold their text to 40,000 characters
  (`BITBUCKET_MCP_MAX_DIFF_CHARS`, `BITBUCKET_MCP_MAX_LOG_CHARS`). A default result now stays under
  Claude Code's 50,000-character inline limit instead of being saved to a file. A line longer than
  the budget is cut and marked, never dropped.
- Shorter shared parameter descriptions: `tools/list` is 56,449 bytes with 23 tools, down from
  57,910 with 22.
- Every program a release ships now also answers protocol 2026-07-28 before it ships:
  `server/discover` with the skills and tasks extensions, `tools/list`, `skills/list`, and a
  mis-cased `tools/call` that must be refused.
- New dependency: `ModelContextProtocol.Extensions.Tasks` 2.4.0, pinned exactly like the SDK it
  extends. The Skills extension is served by hand, and its package is used only by the tests. The
  win-x64 binary grows from 19.8 to 20.7 MB (+4.5%), nearly all of it the Tasks extension.

# 1.4.0

- `dnx bitbucket-mcp` runs the Native AOT binary. The NuGet package is now a pointer to one
  package per platform — `bitbucket-mcp.win-x64`, `.win-arm64`, `.linux-x64`, `.linux-arm64` and
  `.osx-arm64`, each holding the same self-contained binary as that platform's release archive —
  and `dnx` fetches the one for the machine it runs on. Through `dnx`, `initialize` and
  `tools/list` take about 0.3 s instead of about 0.6 s (win-x64, warm cache), and the server needs no
  .NET runtime on those platforms; `dnx` itself still comes with the .NET 10 SDK. Every other
  platform gets `bitbucket-mcp.any`, the framework-dependent build every platform got before. The
  Claude Code plugin runs through `dnx`, so it gets the native binary too.
- Each release leg now handshakes the binary inside its tool package as well as the one in its
  archive, since packing publishes it again, and holds both to the glibc 2.34 floor on Linux.

# 1.3.2

- Listed in the official [MCP Registry](https://registry.modelcontextprotocol.io) as
  `io.github.lahma/bitbucket-mcp` from this version on. Each release now posts `.mcp/server.json`
  there right after the nuget.org push, logged in with the release workflow's GitHub OIDC token, so
  clients and catalogues that read the registry find the server and the `dnx` command that runs it.
  The server itself is unchanged from 1.3.1.

# 1.3.1

- A tool call that names an argument the tool does not take is refused, saying which, instead of
  the argument being dropped. The MCP SDK binds arguments by exact name: a mis-cased required one
  (`Repository`) failed with nothing but "An error occurred invoking 'getPullRequest'.", and a
  mis-cased optional one was ignored without a word — `Workspace` for `workspace` quietly ran the
  call against `BITBUCKET_DEFAULT_WORKSPACE` instead, which for a write tool is a change made in the
  wrong place. The refusal names each unknown argument and, when only the case is wrong, the
  spelling meant, and nothing is sent to Bitbucket.
- For contributors: `claude plugin validate . --strict` passes again. The repository root is also
  the Claude Code plugin's root, where a `CLAUDE.md` is flagged, so the file that imports AGENTS.md
  for Claude Code moved to `.claude/CLAUDE.md`.

# 1.3.0

- `mergePullRequest` follows a merge Bitbucket turns into a task instead of reporting it as an
  error. A merge into a branch with a **merge queue** answers `202` even when `async` is not set,
  and so does a merge that runs past Bitbucket's synchronous timeout; both used to come back as "open
  the Bitbucket UI". The task is now polled for up to 25 seconds, with MCP progress notifications,
  and a merge that lands in that time comes back as `MERGED` exactly as before. One that has not
  comes back with state `QUEUED`, its `taskId`, `inMergeQueue` and what to do next — never as a
  failure, and never as an invitation to merge again. Only the pull request's own task-status
  endpoint on the API host is followed, by id.
- `getPullRequestMergeability` (new) is Bitbucket's own dry run of a merge: the pull request's
  state, your permission to merge, git conflicts, every configured merge check — required approvals,
  successful builds, resolved tasks — and the merge queue, each marked blocking or not, the blocking
  ones first. It answers "what still stops this merge?" in one call, which statuses and approvals
  read separately never could, and it is how to tell whether a `QUEUED` merge is still queued.
- `updatePullRequestComment` (new) edits one of your own comments, or deletes it with
  `delete=true` — for the comment that was wrong, posted twice or put on the wrong line, which until
  now could only be followed by a second comment. It is marked destructive: the old text is gone.
- `getPullRequestComments` takes `unresolvedOnly=true`, which leaves out the threads already
  resolved, replies included: the review comments still waiting for an answer, in one call.
- `listPullRequests` takes `reviewer` ("what is waiting on my review?") and `destinationBranch`
  ("what goes into `main`?").
- `listPipelines`' `targetBranch` errors named the wrong argument (`sourceBranch`) and spoke of
  pull requests; they now name the argument that was refused.
- The Linux binaries need glibc 2.34 or newer (Ubuntu 22.04, Debian 12, RHEL 9 and later), and the
  release now checks that floor. `linux-x64` is built on `ubuntu-24.04` rather than
  `ubuntu-latest`, which moved to 26.04 — a newer build host would have raised the floor silently.
- The server manifest is one the official MCP Registry accepts (the 2025-12-11 schema, a
  description within 100 characters, the NuGet service index as `registryBaseUrl`), and the README
  carries the `mcp-name` marker the registry checks ownership against. Nothing is published to the
  registry yet; this is what makes 1.3.0 and later listable.
- Stays on .NET 10 (LTS). .NET 11 shipped on 2026-11-10, and building this server on it was measured
  rather than assumed: the binary grows 2%, startup does not change, support ends the same month,
  and a .NET 11 tool package would stop `dnx` — and with it the Claude Code plugin — working for
  anyone without the .NET 11 runtime.
- Dependencies: `ModelContextProtocol` 2.2.0 to 2.4.0, `Microsoft.Extensions.*` and
  `System.Security.Cryptography.ProtectedData` 10.0.12 to 10.0.15. The build moves to Fallout
  10.5.0, which clears two high-severity advisories its predecessor restored into `build/`, and the
  `NuGet.Frameworks` pin it needed is gone.
- For contributors: the tests run on NUnit 5 and Microsoft.Testing.Platform —
  `dotnet test --project tests/Bitbucket.Mcp.Tests` — and on GitHub Actions every failing test is
  annotated at its file and line.

# 1.2.1

- The plugin manifest no longer blanks an ambient `BITBUCKET_*` credential
  ([#4](https://github.com/lahma/bitbucket-mcp/issues/4)). It mapped all six credential variables
  onto their own names through `${user_config.X}` placeholders, and an option the user never filled
  in substitutes as the **empty string** rather than being omitted — so installing the plugin wrote
  `BITBUCKET_ACCESS_TOKEN=""` into the server's environment and shadowed a value the user already
  had. With three auth mechanisms in a precedence chain the failure was quiet rather than loud: it
  did not say "no credential", it demoted the caller to the next mechanism down, or off the end of the
  chain into a browser sign-in nobody asked for.
- The manifest now writes to `CLAUDE_PLUGIN_OPTION_*` — Claude Code's own convention for these
  values — and `BitbucketMcpOptions` reads the prefixed name first, treating blank as absent, then
  falls back to the plain one. A filled-in prompt still wins; a blank one changes nothing.
- `${user_config.KEY:-fallback}` is deliberately *not* the fix. The substituter's capture group is
  `[^}]+`, so the whole `key:-fallback` string is looked up as an option name, comes back undefined,
  and throws — the plugin then fails to load outright. The shell-style `${VAR:-default}` form is
  supported, but by a different expander that runs over the ambient environment rather than over
  plugin options.
- `bitbucket-mcp status` and the credential's own description now name the variable that actually
  supplied the credential, rather than the one it is usually called. Two variables can supply each
  one, and which of them won is the difference between "my token is being ignored" and "my token is
  wrong". No part of any value is printed.
- The sign-in error names the plugin case directly, because the advice it already gave — set
  `BITBUCKET_ACCESS_TOKEN` in the environment the client launches the server with — was the exact
  thing the manifest then overwrote.
- `PluginManifestTests` fails if the manifest is ever mapped back to the plain names. Reverting the
  manifest is otherwise an easy and completely invisible regression.

# 1.2.0

- Four Bitbucket Pipelines and build-diagnosis tools, taking the surface to twenty:
  `listPipelines`, `getPipeline`, `getPipelineStepLog` and `listCodeInsights`. Until now the only
  build signal was `listPullRequestStatuses`, which reports a state and a bitbucket.org URL that a
  model cannot open — "why did the build fail?" was unanswerable through this server.
- `getPipeline` returns a run *and* its steps in one call, with each step's `errorMessage` and the
  `failedStepUuid` to read next. Bitbucket's own message ("the step timed out", "the image could
  not be pulled") is frequently the entire diagnosis, so the tool puts it in front of the log
  rather than behind it.
- `getPipelineStepLog` reads the end of a step's log by default, because a step runs under `set -e`
  and the last thing printed is the thing that broke. It asks for a byte range, so the log's full
  size comes back in `Content-Range` and truncation is quantified rather than merely flagged; when
  storage ignores the range it streams into a fixed ring instead, so memory is bounded by the
  budget and never by the log. `pattern` searches the whole log for a literal substring — never a
  regular expression, which from a model over a multi-megabyte file is a denial of service. ANSI
  colour codes are stripped, and every cut is marked inside the text and reported by `truncated`.
- The step-log endpoint is the first in this server that redirects **off** `api.bitbucket.org`: it
  answers `307` to a presigned storage URL. D16's rule — re-attach the credential only for the API
  host, follow anything else anonymously — turns out to be required rather than merely prudent,
  because storage rejects a request that presents both a query signature and an `Authorization`
  header. A test now covers that hop.
- `listPipelines` accepts the state vocabulary its own results use (`SUCCESSFUL`, `FAILED`,
  `RUNNING`, …) and translates to the different vocabulary Bitbucket's `status` filter wants
  (`PASSED` for `SUCCESSFUL`, and so on). An unrecognised value is refused rather than sent:
  Bitbucket answers an unknown `status` with `200` and an empty page, which reads exactly like "this
  repository has never run a pipeline".
- Following a pipelines cursor now re-applies the `fields=` list. Unlike the pull-request and commit
  endpoints, `/pipelines` does not echo `fields=` into its own `next` link, so page two came back
  untrimmed — measured at 2,615 bytes per run against 50, a 52x cost that landed in the model's
  context and only after the first page.
- `listCodeInsights` reads a commit's Code Insights reports and the file-and-line findings behind
  the failing ones — the one build signal that points at the code rather than at a log. It needs no
  scope the pull-request tools do not already hold, which also makes it the fallback when a pipeline
  call is refused.
- Reading pipelines needs a scope existing credentials do not have (`pipeline`, or
  `read:pipeline:bitbucket` on an API token), so a 403 from a pipeline tool now says exactly that,
  in both vocabularies, and names the `bitbucket-mcp logout` + `login` step — widening an OAuth
  consumer does not widen a grant that was already cached. The pull-request 403 message is
  unchanged.
- `createPullRequest` and `updatePullRequest` can now express an **empty** reviewer list. `[]` was
  previously folded into "unspecified", so a pull request could not be opened without the
  repository's default reviewers and an existing reviewer list could not be cleared at all. Omitting
  `reviewers` still lets Bitbucket apply its own rule; `[]` now sends `"reviewers": []`. The shipped
  skill no longer reads as though fetching the default reviewers were a step in opening a pull
  request.
- `getPullRequest` and `listPullRequests` report `sourceCommit`. The field set had always requested
  it and the wire model had always deserialised it — only the result records lacked the property, so
  it was fetched and discarded. It is also the precise bridge from a pull request to its builds.
- A Bitbucket error whose body is not the documented envelope is no longer swallowed. The scopeless
  API token case answers `{"error": "API Token provided has no Bitbucket scopes."}` — a string where
  an object is documented — so parsing failed and the one sentence explaining the failure was
  dropped in favour of generic advice. The 401 message now names that case directly.
- An `HttpClient` timeout is no longer reported as a cancellation. It arrives as a
  `TaskCanceledException` with nobody's token cancelled, and was rethrown as "the caller cancelled",
  which is both wrong and unactionable; it now says what timed out and what to ask for instead.
- Bitbucket accepts an API token as `Bearer` as well as `Basic` (Atlassian shipped this on
  2026-08-18). The README and one error message still said Bearer was rejected, which told users
  they had made a mistake when they had not.
- Dependencies: `ModelContextProtocol` 2.1.0 to 2.2.0, `Microsoft.Extensions.*` and
  `System.Security.Cryptography.ProtectedData` 10.0.10 to 10.0.12, `Microsoft.NET.Test.Sdk` 18.8.1
  to 18.10.0. `xunit.v3` deliberately stays at 3.2.2 — 4.0.0 drops the VSTest bridge D11 depends on
  — and Fallout stays at 10.4.0, which is the stable channel and newer than the 11.0.x edge line
  despite sorting lower.

# 1.1.0

- `updatePullRequest` takes `closeSourceBranch` and `draft`. Both fields existed on the request
  model and were serialised correctly, but the tool bound neither, so passing one was accepted,
  answered `200 OK`, and changed nothing — and the arity guard counted only the four fields it did
  bind, so the flag on its own was refused as "nothing to update"
  ([#1](https://github.com/lahma/bitbucket-mcp/issues/1)). They are the only way to
  reach either setting once a pull request is open: `draft=false` marks a draft ready for review,
  and `closeSourceBranch=true` makes the merge delete the branch on a pull request opened without
  it. Both are nullable, so an omitted flag keeps the current value rather than forcing `false`.
- A flag-only update is one `PUT` carrying one field. Bitbucket documents the endpoint as a partial
  update but publishes no example without a `title`, so a `400` on a body that named no title — and
  only that combination — is answered by fetching the pull request and resending its own title with
  the change, the same fallback `updatePullRequestTask` already makes for a state-only update.
- `createPullRequest`'s `closeSourceBranch` and `draft` are nullable too. As plain booleans they
  defaulted to `false` and were therefore written into every create body, forcing a value where the
  caller had expressed no opinion; omitting them now leaves the field out and lets Bitbucket apply
  its own default.
- `listPullRequests` reports `closeSourceBranch` on each entry. The field set had always requested
  it and the wire model had always deserialised it — only the summary result lacked the property,
  so the value was fetched and discarded, and "which of these open pull requests will leave their
  branch behind?" cost one `getPullRequest` per entry to answer.

# 1.0.0

Initial release.

- Sixteen Bitbucket Cloud pull-request tools over MCP stdio: `listPullRequests`, `getPullRequest`,
  `getPullRequestDiff`, `getPullRequestComments`, `listDefaultReviewers`,
  `listPullRequestStatuses`, `listPullRequestTasks`, `createPullRequest`, `updatePullRequest`,
  `addPullRequestComment`, `resolvePullRequestComment`, `addPullRequestTask`,
  `updatePullRequestTask`, `setPullRequestReviewStatus`, `mergePullRequest`, `declinePullRequest`.
  Every tool carries explicit read-only / destructive / idempotent annotations and returns
  structured content.
- `listDefaultReviewers` reads the repository's effective default reviewers — its own plus the ones
  inherited from its project — so a reviewer's account UUID is obtainable on a repository that has
  never had a pull request. `createPullRequest` and `updatePullRequest` point at it.
- `listPullRequestStatuses` reports every build, deployment and external check with its state and
  URL: the merge-readiness question, answerable before `mergePullRequest` rather than after.
- Pull request tasks, the tracked half of a review: `listPullRequestTasks`, `addPullRequestTask`
  (optionally hung off a comment) and `updatePullRequestTask` to tick one off or reopen it. A
  state-only update is one request; if Bitbucket rejects it for a missing field, the task's own
  text is fetched and resent with the new state rather than the call failing.
- `resolvePullRequestComment` marks an inline comment thread resolved or reopens it, and is
  genuinely idempotent: Bitbucket's `409` for an already-resolved thread and `404` for reopening an
  open one are both the requested end state, and are treated as such.
- Every pull request and comment result now carries `url`, the bitbucket.org page — the one link a
  model cannot derive and the one a human asks for.
- `listPullRequests` takes `sourceBranch`, composing a `source.branch.name` filter alongside the
  state and author ones. A branch name containing a double quote or backslash is refused rather
  than escaped, because Bitbucket's query language documents no escape sequence at all.
- `getPullRequestDiff` reads `paths` as the request for a diff: supplying it selects `mode="diff"`
  instead of being ignored in the default listing mode, and `mode="diffstat"` alongside it is
  refused as the contradiction it is.
- OAuth 2.0 browser flow as the primary authentication, with a `login` / `logout` / `status` CLI on
  the same binary. Tokens are cached per user, DPAPI-encrypted on Windows and `0600` elsewhere, and
  refreshed silently — including Bitbucket's single-use refresh-token rotation, serialised across
  processes.
- Environment-token fallback for headless and CI use: `BITBUCKET_ACCESS_TOKEN` (Bearer) or
  `BITBUCKET_EMAIL` + `BITBUCKET_API_TOKEN` (Basic). App passwords, removed by Atlassian on
  2026-07-28, are deliberately not implemented.
- Diffstat-first diff handling: `getPullRequestDiff` defaults to listing changed files and fetches
  content only for named paths, so large pull requests do not hit Bitbucket's 555. Truncation is
  always marked inline and reported with continuation guidance.
- Inline comments anchored by `codeSnippet` — the line's text copied out of the diff — resolved
  against the diff, with ambiguous or missing matches reported instead of guessed.
- Errors are translated into instructions: missing scopes, an API token sent as Bearer instead of
  Basic, merge conflicts, rate limits and diff-too-large all name the next call to make.
- An Agent Skill ships with the repository at
  `.claude/skills/bitbucket-pull-requests/SKILL.md`, in the open `SKILL.md` format: the review,
  create and merge playbooks — the call *order* no single tool schema can describe — plus the
  recovery moves and when to ask local git instead. Claude Code loads it as a project skill from a
  checkout, Cursor and VS Code read the same path, and other tools are pointed at the one canonical
  copy rather than given a second. `AgentSkillTests` cross-checks every tool it names against the
  reflected inventory in both directions, so it can neither invent a tool nor silently omit one.
- The repository is also its own Claude Code plugin marketplace, so
  `/plugin marketplace add lahma/bitbucket-mcp` followed by `/plugin install bitbucket-mcp` wires
  up the skill **and** the server in one step: the plugin runs `dnx bitbucket-mcp@1.0.0` and prompts
  for the credentials, storing secrets in the OS keychain. The plugin's source is the repository
  root, which is what lets it point at the one canonical `SKILL.md` instead of carrying a copy, and
  the `dnx` pin, the plugin version and this changelog are asserted to be the same string.
  Users of other agents install the same file with `npx skills add lahma/bitbucket-mcp` or
  `gh skill install`.
- Native AOT single binary for win-x64, win-arm64, linux-x64, linux-arm64 and osx-arm64, published
  from a four-package runtime dependency tree.
- Also on nuget.org as the `bitbucket-mcp` .NET tool package, so `dnx bitbucket-mcp@1.0.0 --yes`
  runs the server without a download step. It is pushed by trusted publishing — a tag-triggered
  workflow exchanges its GitHub OIDC token for an API key that lives minutes — so no NuGet API key
  is stored anywhere. The Native AOT binaries remain the recommended way to run the server.