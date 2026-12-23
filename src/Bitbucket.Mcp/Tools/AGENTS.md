# The tools

## Adding or changing a tool

Besides its method, a new tool goes into six places. A check fails until the first three are done:

1. `ToolInventoryTests`: `ExpectedToolNames`, in ordinal order, and the count.
2. `ExpectedToolNames` in `build/Build.cs`, which `SmokeTest` compares with a live `tools/list`.
3. The shipped skill, `.claude/skills/bitbucket-pull-requests/SKILL.md` (`AgentSkillTests`).

Nothing notices when one of these is missing:

4. Its test rows: the title and the annotations in `ToolInventoryTests`, and the exact parameter names in
   `ToolSchemaTests`.
5. The tool table below.
6. `README.md`: its tool table and the count in its opening paragraph.

What else to know:

- Names are camelCase, verb then noun (`createPullRequest`), set with `[McpServerTool(Name = ...)]`.
- `Destructive` defaults to **true** in the SDK, so a write tool that destroys nothing sets it to
  `false`. Left unset, it tells clients to ask the user before every comment.
- Each tool class is registered with one `WithTools<T>(jsonOptions)`. `WithToolsFromAssembly()` is not
  AOT-safe (IL2026).
- Every session that attaches the server pays for each description, and `SmokeTest` reports the size of
  `tools/list`. Text that most tools repeat goes into `ParameterDescriptions`; the conventions a client
  needs before its first call go into `ServerInstructions`, which stays at about ten lines.
- `getPullRequestDiff` picks its mode from `paths`: none lists the files, some fetch their diffs. Naming
  `mode="diffstat"` beside `paths` is refused rather than ignored.
- The scopes are written down in several places and nothing compares them, so change them together:
  `ToolErrors` (`RequiredScopes`, `RequiredApiTokenScopes`, `PipelineScope`, `PipelineApiTokenScope`),
  `README.md` (*OAuth consumer setup*, *Tokens*, *Troubleshooting*), the consumer permissions that
  `Cli/LoginCommand.cs` prints, the API token prompt in `.claude-plugin/plugin.json`, and the 403 advice
  in the shipped skill.
- An Atlassian API token made with the plain *Create API token* button carries no Bitbucket scope and
  answers `401 {"error": "API Token provided has no Bitbucket scopes."}`, a string where the documented
  envelope has an object. `ToolErrors.Detail` therefore falls back to the raw body, which is the one
  sentence that explains the failure.

## Tool table

`Destructive` is blank for a read tool: `ReadOnly` already says that it changes nothing, the SDK omits
the hint, and the test asserts that it is absent.

| Tool | Class | ReadOnly | Destructive | Idempotent | OpenWorld |
|---|---|---|---|---|---|
| `listPullRequests` | pr read | true | — | true | true |
| `getPullRequest` | pr read | true | — | true | true |
| `getPullRequestDiff` | pr read | true | — | true | true |
| `getPullRequestComments` | pr read | true | — | true | true |
| `listDefaultReviewers` | pr read | true | — | true | true |
| `listPullRequestStatuses` | pr read | true | — | true | true |
| `listPullRequestTasks` | pr read | true | — | true | true |
| `getPullRequestMergeability` | pr read | true | — | true | true |
| `createPullRequest` | pr write | false | **false** | false | true |
| `updatePullRequest` | pr write | false | true | false | true |
| `addPullRequestComment` | pr write | false | **false** | false | true |
| `updatePullRequestComment` | pr write | false | true | true | true |
| `resolvePullRequestComment` | pr write | false | **false** | true | true |
| `addPullRequestTask` | pr write | false | **false** | false | true |
| `updatePullRequestTask` | pr write | false | **false** | true | true |
| `setPullRequestReviewStatus` | pr write | false | **false** | true | true |
| `mergePullRequest` | pr write | false | true | false | true |
| `declinePullRequest` | pr write | false | true | false | true |
| `listPipelines` | pipeline read | true | — | true | true |
| `getPipeline` | pipeline read | true | — | true | true |
| `waitForPipeline` | pipeline read | true | — | true | true |
| `getPipelineStepLog` | pipeline read | true | — | true | true |
| `listCodeInsights` | pipeline read | true | — | true | true |

Three rows are judgement calls rather than readings of the API:

- **`updatePullRequestTask` is non-destructive**, although `content` overwrites a task's text for good,
  which is why `updatePullRequest` is destructive. Nearly every call only ticks a task off, and a prompt
  before every tick teaches users to click through the prompts that matter. The description says that
  the text is replaced.
- **`listCodeInsights` is in the pipeline class**, although its endpoint is a commit's. It answers the
  same question, why the build is red, and it needs no scope beyond the pull-request ones. That makes it
  the fallback when a pipeline call answers 403.
- **`resolvePullRequestComment` is idempotent** because the tool makes it so. Bitbucket answers `409` to
  resolving a resolved thread and `404` to reopening one that was never resolved. Both are swallowed:
  the state the caller asked for is already in place. `UNAPPROVED` in `setPullRequestReviewStatus` works
  the same way.

## Decisions

### D18: a state-only `updatePullRequest` retries once with the pull request's own title

Bitbucket documents the `PUT` as a partial update, yet publishes no example without a `title` and answers
`400` to some bodies that name none. `SendUpdateAsync` catches exactly that case, a 400 on a body without
a title, reads the pull request and resends with its title. `UpdateTaskAsync` does the same for a task.
Someone else's rename between the read and the resend is lost; that was accepted, because the
alternative is a call that simply fails.

### D20: the pipeline tools are read-only, and their 403 names their own scope

Running or stopping a pipeline needs `pipeline:write` and spends build minutes, and these tools exist
for diagnosis. Reading needs `pipeline` or `read:pipeline:bitbucket`, which a credential made for the
pull-request tools does not have. `ToolCallContext` therefore carries a `ToolScope`, and
`ToolErrors.Forbidden` branches on it. The pipeline message names the scope in both vocabularies, says to
run `logout` then `login` (widening a consumer does not widen a cached grant), and offers
`listCodeInsights`. The pull-request message says nothing about pipelines.

### D21: an empty `reviewers` array means nobody

Leaving the field out lets Bitbucket apply the repository's default-reviewer rule. `[]` is the only way
to open a pull request with no reviewers, and on `updatePullRequest` the only way to remove them all.
`CleanListPreservingEmpty` keeps the two apart. `CleanList`, which serves `paths`, folds both to null.

### D24: an argument the schema does not name is refused

The SDK binds arguments by exact name and ignores the rest. `Workspace` for `workspace` ran the call
against `BITBUCKET_DEFAULT_WORKSPACE`, which for a write tool is a change in the wrong place. A
call-tool filter checks the names against the schema before the tool runs (`ToolArguments`) and names
each unknown one, with the spelling meant when only the case differs. It answers with a tool error, not a
protocol error, because the model has to correct the call. Only `arguments` is checked: `_meta` and
whatever else a client adds travel beside it.

### D26: the shipped skill is also served over MCP

A `dnx` or `claude mcp add` install used to get the tools and none of the playbook. The Skills extension
(`io.modelcontextprotocol/skills`, SEP-2640) closes that. Claude Code loads such skills from v2.1.331,
over protocol 2026-07-28 only; VS Code has them on by default since 1.147.

- **One copy.** The project file embeds `SKILL.md` from `.claude/skills/`, and `ServedSkill` serves those
  bytes at `skill://bitbucket-pull-requests/SKILL.md`.
- **Raw handlers, not the SDK's Skills package.** Serving through the package grew the win-x64 binary by
  13.8%, the raw handlers by 0.2%. `docs/package-budget.md` (2026-11-28) has the breakdown. The tests use
  the package to check what is served.
- **`RequestHandlers` is experimental** (`MCPEXP002`). A pragma suppresses that at its one use, so any
  other experimental API still fails the build.
- **The frontmatter reader is strict.** It takes the YAML the file uses, plain `key: value` scalars and
  one `>-` block, and refuses anything else. The file is embedded at build time and `ServedSkillTests`
  compares the reader with the package's own, so an unsupported edit fails a test, not a running server.
- **`BITBUCKET_MCP_SKILLS=off` turns it off**, and the server then declares neither the extension nor
  `resources`. The Claude Code plugin sets it, because it installs the same file itself and a client
  would list the skill twice.

### D27: results are escaped for JSON, not for HTML, and a default result fits Claude Code's inline limit

**Escaping.** A structured result carries its JSON twice, as `structuredContent` and as the text of a
content block. Codex, Cursor, Gemini CLI, VS Code and most others give the model the text block; Claude
Code gives it `structuredContent` (verified 2026-11-28 through a plugin). The default encoder writes
every `+ < > ' "` and every non-ASCII character as a six-character escape. Measured on this server's own
results, that made a one-file diff 15.6% larger than relaxed escaping, a whole pull request's diff 13.8%,
the tail of a real CI log 11.2% and a search of it 7.3%, in the very lines a `codeSnippet` has to copy
back. `CreateToolSerializerOptions` uses `UnsafeRelaxedJsonEscaping`, and its comment says why that is
safe here.

**Size.** Claude Code moves a result over 50,000 characters or 25,000 tokens into a file and gives the
model the path (code.claude.com/docs/en/mcp, *MCP output limits and warnings*). For this server that file
is one line of JSON, which its Read tool cannot page through. So the diff and the step log each have a
character budget beside their line budgets: `BITBUCKET_MCP_MAX_DIFF_CHARS` and
`BITBUCKET_MCP_MAX_LOG_CHARS`, 40,000 by default, which leaves room for escaping and the other fields.

- The budget counts raw characters, a newline per line, headers and markers included. No tool argument
  raises it.
- A marker suggests a call only when that call shows more. The first file cut by a response budget says
  that a re-run shows no more of it and points at a local `git diff`; a log cut by the budget says that a
  larger `maxLines` comes back the same. The `hint` of a diff therefore names no call for a cut file and
  sends the caller to its marker. It counts the files left out whole, which nothing else in the result
  does.
- A result is never empty for want of room. The first file of a diff, the last line of a tail, the first
  line of a head and the first match of a search always come back. A line longer than the whole budget
  is cut inside, keeping its end, its start or the text around the match, and a marker says how much is
  shown.

`ToolResultTextTests` measures the text block through a real `McpClient`. The serialized
`structuredContent` is about the same size, so the bound holds for Claude Code too.

### D28: the two tools that wait run as MCP tasks, or answer within 25 seconds

Agents waited for CI by calling `listPipelines` again and again, one model turn per look. With the Tasks
extension (`io.modelcontextprotocol/tasks`, in Claude Code from v2.1.304 on protocol 2026-07-28) a call
returns a task id at once and the client polls. `waitForPipeline` follows one run, named or the newest of
a commit, until it is over or paused at a manual step, which only a person can start. `mergePullRequest`
follows a queued merge until it lands. The budgets, the store and the lifetimes are in
`TaskExecution.cs`; the pace of the looks is in `PollSchedule.cs`.

- **Optional, not Required, and only for these two.** Required fails the call for a client without the
  extension, and the older handshake has no per-request extensions at all. Any other tool as a task would
  cost its caller a poll interval for an answer it could have had at once.
- **`TaskExecution.RunsAsTask` repeats checks the SDK keeps private**, because the SDK does not tell a
  tool how it runs. `TaskToolTests` drives the SDK's own decision through a real client, so an SDK
  version that changes the rule fails there.
- **A call that D24 refuses never becomes a task.** An ordinary call-tool filter runs inside the task,
  after it was created, so the refusal goes through the execution-mode selector. The SDK's way to run a
  filter earlier is experimental (`MCPEXP002`).
- **These tools throw no protocol exception.** A tool that fails inside a task ends it, with the error as
  its result. The SDK swallows a protocol exception there, which would leave the task `working`.
- **There is no `statusMessage`.** `IMcpTaskStore` has no transition that sets one, and Claude Code
  ignores `notifications/tasks/status`. Progress notifications still go out when the call carried a
  token.
- **A sign-in the wait needs (D29)** reaches the client as the task's `input_required` request, answered
  with `tasks/update`.
- **A short commit hash is expanded once, before the first look,** and by `listPipelines` before its
  first page (`ResolveCommitAsync`). Bitbucket's
  pipelines filter matches the full hash only and answers an empty page to a shorter one, and a pull
  request's `sourceCommit` has 12 characters. A hash the repository lacks is reported as an unknown
  commit, not as a run that has not started.
