# The Bitbucket client

One singleton `HttpClient` over a hand-built handler chain, from the outside in:
`AuthenticationHandler` (credential, one replay after a 401, redirects), `RequestTimeoutHandler` (100 s
for one exchange with Bitbucket, body included), `RetryHandler`, then the transport. The order carries
meaning, and each handler's doc comment says why it sits where it does.

## Field sets

`FieldSets.cs` explains both rules in full, and `FieldSetTests` enforces them by reflection.

- **Every paginated set names `next`** (risk R5). An inclusive `fields=` list returns only what it
  names. Without `next`, Bitbucket sends page one with no continuation link, and the caller sees a
  complete-looking result. It only shows against a repository large enough to have a second page.
- **Every set names `error`.** The Pipelines and code-insights services filter their error bodies too,
  so a failure would answer `{}` and lose Bitbucket's own reason.

A property added to a DTO but not to its field set reads as null, with no error.

## Decisions

### D4: a hand-rolled retry handler

`Microsoft.Extensions.Http.Resilience` would bring in Polly, a third-party package, and six more.

### D5: no `IHttpClientFactory`

One long-lived client needs no factory.

### D16: redirects are followed by hand

`SocketsHttpHandler` drops the `Authorization` header on every automatic redirect, same-origin ones
included, and does not put a default header back. Bitbucket's diff and diffstat endpoints answer `302`
to another path on `api.bitbucket.org` that still needs the credential, so the redirected request came
back `404` (verified 2026-08-09 against live Bitbucket and a local echo server).

So the transport has `AllowAutoRedirect=false` and `AuthenticationHandler` follows redirects itself:
`GET` and `HEAD` only, because replaying a request with a body can repeat a write, and five hops at
most. The credential goes along only to `https` on `api.bitbucket.org`; any other target is followed
anonymously. For a step log that is a requirement, not a precaution: its storage URL is presigned and
refuses a request that also carries `Authorization`.

### D19: a step log is read from its end, and reduced while it streams

- A step runs under `set -e`, so the failure is the last thing printed. A suffix `Range` gets the end
  in one request, and `Content-Range` gives the log's full size, so a cut can say how much is missing.
- Storage that ignores the range is streamed into a fixed byte ring, so memory depends on the budget
  and never on the log. A `416` is retried once without the range, onto the same path. `HEAD` is not
  used: the presigned URL is signed for `GET` and answers `403`. Verified against live storage
  2026-09-09, and that ranged responses are not compressed.
- `pattern` is a literal substring, never a regular expression: it comes from a model, and backtracking
  over a log of many megabytes would let one call stall the server.
- A search holds at most 1 MiB characters of a line (`LogReducer.SearchedLineLength`), because a step
  that prints a minified bundle or a base64 artefact prints one line of many megabytes. A longer line is
  searched in that part only, and the result says so.

### D30: getPipeline names the failed step's failing tests

With `includeTestReport`, a run with a failed step costs one more request, for the step's counts, and a
second one when a case failed or errored, for the cases. The DTOs in `Models/PipelineTestReportDto.cs`
say how JUnit XML maps onto the answer. Verified 2026-11-28 with a repository access token, against
three runs of a private repository built for it; the fixtures are those answers.

- A step that left no JUnit-style XML answers `404` (`report-service.test-report.not-found`). That means
  "no report", not an error.
- The case list holds `FAILED` and `ERROR` cases only and never has a `next` link: it pages by `page=`
  alone. It honours `pagelen` and `sort=name`, ignores `status`, and answers
  `sort=fully_qualified_name` with `500`.
- The list fills in during the minute or so after the step ends, while the counts already stand (29,
  then 43, then 65 cases of 65). A list shorter than the counts therefore gets a hint to call again.
- Its errors are `{"code": 400, "message": "HTTP 400 Bad Request"}`, which any `fields=` reduces to `{}`.
- The tool asks for 20 cases, sorted by name so that a second call lists the same ones. It cuts a
  message past 500 characters, and a stack trace past 800, of which it keeps the first 600 and the last
  200, where pytest names the file and line.
- Read anonymously, a public repository's July 2026 run answered an empty page for a report that counts
  a failing case. Whether that was for want of a credential or for the run's age is not known, so the
  hint for an empty list points at the log search.

### D31: a re-review diffs two commits, not the pull request

`getPullRequestDiff` with `sinceCommit` costs three requests where a whole-pull-request diff costs one:
the pull request's source commit and the repository that holds it (the fork, for a pull request from
one), `merge-base/{spec}`, then `diffstat/{spec}` or `diff/{spec}` with `topic=false`. It costs one when
`sinceCommit` already is the source commit.

Verified 2026-11-28 with ten anonymous requests against the public `atlassian/aws-s3-deploy`, each
compared with `git diff` of the same commits:

- In the spec `A..B` the **newer** commit comes first, the reverse of git's order, so `CommitRange.Spec`
  writes `{To}..{From}`.
- `topic=true`, the default, diffs the first commit against its merge base with the second. For two
  diverged commits that is everything since they split, and with the older commit first it is nothing.
  `topic=false` is the plain diff.
- Hashes of 7 and 12 characters work, and the merge base comes back in full. The `next` link keeps
  `topic` and `fields`. Neither endpoint redirects.
- A commit the repository does not have answers `404 "The source or destination could not be found for
  spec: …"`, from merge-base and diffstat alike.
- A diverged pair answers `200` with its plain diff, so only the merge base shows that a rebase
  happened. Such a range gets its diff with a `range.hint` that says it also holds what the new base
  brought in. An unknown commit gets `ToolErrors.SinceCommitNotFound`, which explains a force-push,
  instead of `NotFound`'s advice about slugs.

The server does not look up the caller's last reviewed commit. That needs the caller's identity, which
`GET /user` gives only with the `account` scope, which `ToolErrors.RequiredScopes` does not ask for, and
a workspace or repository access token has no user at all. Instead, `range.to` hands each round the
start of the next, and the shipped skill has the reviewer name the commit in the review comment. The
parameter and the `range` property cost 421 bytes of `tools/list`.

### D32: a request made after the answer is in hand never discards that answer

Four calls make one. `listCodeInsights` reads each failed report's annotations after the list, and
`getPipeline` a failed step's test report after the run. `mergePullRequest` and `waitForPipeline` look
again at something under way. A failure there used to fail the whole call: one scanner's `500` took
every other report with it, and an unreadable status poll turned a merge Bitbucket had accepted into an
error that invited a second merge. `FollowUpFailure` holds the rule in one place:

| | Absorbed | Surfaces |
|---|---|---|
| A **look** at something under way | A failure to answer: 5xx, a `408` or `429` that outlasted the retries, a timeout, the network | Any other refusal, such as the `400` of a failed merge task: it is Bitbucket's answer about the thing followed |
| An **extra** beside the answer | Everything else | `401` and `403`: the credential itself is the problem, and `ToolErrors` explains it |

Cancellation and a sign-in that is needed always surface. An absorbed look counts, and the next one is
made on schedule. A merge that never gets an answer comes back as its task, and a wait ends with the
last run it read, or with the error when it never read one. An extra that could not be read leaves a
hint that says so and how to try again.
