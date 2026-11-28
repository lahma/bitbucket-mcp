namespace Bitbucket.Mcp.Http;

/// <summary>
/// Inclusive <c>fields=</c> lists, one per endpoint. Partial responses are the single biggest
/// lever on how much of the model's context a Bitbucket call costs: a pull request object carries
/// a dozen <c>links</c> sub-objects, rendered HTML bodies and repository echoes that no tool here
/// ever reads.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule: every paginated field set must contain <c>next</c>.</b> An inclusive <c>fields=</c>
/// list returns <em>only</em> what it names, and <c>next</c> is no exception — leave it out and
/// Bitbucket happily returns page one with no <c>next</c> link, the client concludes there is
/// nothing more, and pagination is silently truncated to a single page. This is invisible in
/// testing against small repositories and wrong in production, so a test enforces it: any constant
/// in this class whose value mentions <c>values.</c> is paginated and must also mention
/// <c>next</c>.
/// </para>
/// <para>
/// <b>The second rule: every field set ends with <c>error</c>.</b> The Pipelines and code-insights
/// services apply <c>fields=</c> to their error bodies as well, so a request that failed answers
/// <c>{}</c>, and Bitbucket's own explanation ("Pipeline with build number '42' not found") is gone
/// before the tool can quote it. Naming <c>error</c> keeps the envelope, and a success has no
/// <c>error</c> to add (both verified live on 2026-11-28). The pull-request API does not filter its
/// errors, so there it changes nothing; it is on every set so that the rule needs no knowledge of
/// which service answers, and the same test enforces it.
/// </para>
/// <para>
/// Each list must stay in step with the DTO it fills. A field that is not requested deserialises
/// as <see langword="null"/>, which is indistinguishable from "not set" — so adding a property to
/// a DTO without adding it here produces a silent null, not an error.
/// </para>
/// </remarks>
internal static class FieldSets
{
    /// <summary>
    /// <c>GET /pullrequests</c> — fills <c>PullRequestSummaryDto</c>. Deliberately without
    /// descriptions, participants or reviewers: a list of fifty pull requests is a summary, and
    /// anything more is a per-pull-request fetch.
    /// </summary>
    internal const string PullRequestList =
        "next,size," +
        "values.id,values.title,values.state,values.draft," +
        "values.created_on,values.updated_on,values.comment_count,values.task_count," +
        "values.close_source_branch,values.links.html.href," +
        "values.author.display_name,values.author.uuid,values.author.nickname," +
        "values.source.branch.name,values.source.commit.hash,values.source.repository.full_name," +
        "values.destination.branch.name,values.destination.commit.hash,values.destination.repository.full_name,error";

    /// <summary>
    /// <c>GET|POST|PUT /pullrequests[/{id}]</c> and the approve/decline/merge responses — fills
    /// <c>PullRequestDto</c>. Not paginated, so no <c>next</c>.
    /// </summary>
    internal const string PullRequestDetail =
        "id,title,state,draft,created_on,updated_on,comment_count,task_count,close_source_branch," +
        "description,reason,links.html.href," +
        "author.display_name,author.uuid,author.nickname," +
        "closed_by.display_name,closed_by.uuid,closed_by.nickname," +
        "source.branch.name,source.commit.hash,source.repository.full_name," +
        "destination.branch.name,destination.commit.hash,destination.repository.full_name," +
        "merge_commit.hash," +
        "reviewers.display_name,reviewers.uuid,reviewers.nickname," +
        "participants.role,participants.approved,participants.state," +
        "participants.user.display_name,participants.user.uuid,participants.user.nickname,error";

    /// <summary>
    /// <c>GET /pullrequests/{id}</c> for a diff since a commit — fills the part of
    /// <c>PullRequestDto</c> that range needs: where the source branch stands, the repository that
    /// holds it (a fork, for a pull request from one), and the destination branch a hint can name.
    /// Not paginated, so no <c>next</c>.
    /// </summary>
    internal const string PullRequestSource =
        "source.commit.hash,source.repository.full_name,destination.branch.name,error";

    /// <summary>
    /// <c>GET /merge-base/{spec}</c> — fills <c>CommitRefDto</c>. Only the hash is read: it is
    /// compared with the two ends of the range. Not paginated, so no <c>next</c>.
    /// </summary>
    internal const string MergeBase = "hash,error";

    /// <summary>
    /// <c>GET /commit/{hash}</c> — fills <c>CommitRefDto</c> with the full hash of a commit named by
    /// an abbreviated one. Not paginated, so no <c>next</c>.
    /// </summary>
    internal const string Commit = "hash,error";

    /// <summary>
    /// <c>GET /pullrequests/{id}/comments</c> — fills <c>CommentDto</c>. <c>deleted</c> is
    /// requested because deleted comments are still returned and have to be filtered out.
    /// </summary>
    internal const string Comments =
        "next,size," +
        "values.id,values.created_on,values.updated_on,values.deleted," +
        "values.content.raw,values.links.html.href," +
        "values.user.display_name,values.user.uuid,values.user.nickname," +
        "values.parent.id," +
        "values.inline.path,values.inline.from,values.inline.to," +
        "values.inline.start_from,values.inline.start_to," +
        "values.resolution.created_on," +
        "values.resolution.user.display_name,values.resolution.user.uuid,values.resolution.user.nickname,error";

    /// <summary>
    /// <c>POST /pullrequests/{id}/comments</c> — the single comment that was just created, filling
    /// <c>CommentDto</c>. Not paginated, so no <c>next</c>.
    /// </summary>
    /// <remarks>
    /// The same shape as <see cref="Comments"/> without the <c>values.</c> prefix; the two describe
    /// one DTO and have to be kept in step.
    /// </remarks>
    internal const string Comment =
        "id,created_on,updated_on,deleted," +
        "content.raw,links.html.href," +
        "user.display_name,user.uuid,user.nickname," +
        "parent.id," +
        "inline.path,inline.from,inline.to,inline.start_from,inline.start_to," +
        "resolution.created_on," +
        "resolution.user.display_name,resolution.user.uuid,resolution.user.nickname,error";

    /// <summary>
    /// <c>POST /pullrequests/{id}/approve</c> and <c>…/request-changes</c> — fills
    /// <c>ParticipantDto</c>. These endpoints answer with the caller's own participant entry rather
    /// than the pull request. Not paginated, so no <c>next</c>.
    /// </summary>
    internal const string Participant =
        "role,approved,state," +
        "user.display_name,user.uuid,user.nickname,error";

    /// <summary>
    /// <c>POST /pullrequests/{id}/comments/{cid}/resolve</c> — fills <c>CommentResolutionDto</c>.
    /// This endpoint answers with the resolution record, not with the comment. Not paginated, so no
    /// <c>next</c>.
    /// </summary>
    internal const string CommentResolution =
        "created_on," +
        "user.display_name,user.uuid,user.nickname,error";

    /// <summary>
    /// <c>GET /pullrequests/{id}/diffstat</c> — fills <c>DiffStatEntryDto</c>. This is the entry
    /// point of every diff workflow, so it is kept as small as it can usefully be.
    /// </summary>
    internal const string DiffStat =
        "next,size," +
        "values.status,values.lines_added,values.lines_removed," +
        "values.old.path,values.new.path,error";

    /// <summary>
    /// <c>GET /effective-default-reviewers</c> — fills <c>DefaultReviewerDto</c>. Each entry is a
    /// wrapper around the account, so every account field is nested under <c>user</c>.
    /// </summary>
    internal const string DefaultReviewers =
        "next,size," +
        "values.reviewer_type," +
        "values.user.display_name,values.user.uuid,values.user.nickname,error";

    /// <summary>
    /// <c>GET /pullrequests/{id}/statuses</c> — fills <c>CommitStatusDto</c>. Without
    /// <c>created_on</c>: a status that has been re-run twice is only interesting as it stands now.
    /// </summary>
    internal const string CommitStatuses =
        "next,size," +
        "values.state,values.key,values.name,values.url," +
        "values.description,values.refname,values.updated_on,error";

    /// <summary>
    /// <c>GET /pullrequests/{id}/tasks</c> — fills <c>TaskDto</c>. Only the attached comment's
    /// <c>id</c> is asked for: the comment's own text is already reachable through
    /// <c>getPullRequestComments</c>.
    /// </summary>
    internal const string Tasks =
        "next,size," +
        "values.id,values.state,values.created_on,values.updated_on," +
        "values.content.raw," +
        "values.creator.display_name,values.creator.uuid,values.creator.nickname," +
        "values.resolved_by.display_name,values.resolved_by.uuid,values.resolved_by.nickname," +
        "values.comment.id,error";

    /// <summary>
    /// <c>GET|POST|PUT /pullrequests/{id}/tasks[/{taskId}]</c> — one task, filling <c>TaskDto</c>.
    /// Not paginated, so no <c>next</c>.
    /// </summary>
    /// <remarks>
    /// The same shape as <see cref="Tasks"/> without the <c>values.</c> prefix; the two describe one
    /// DTO and have to be kept in step.
    /// </remarks>
    internal const string Task =
        "id,state,created_on,updated_on," +
        "content.raw," +
        "creator.display_name,creator.uuid,creator.nickname," +
        "resolved_by.display_name,resolved_by.uuid,resolved_by.nickname," +
        "comment.id,error";

    /// <summary>
    /// <c>GET /pipelines</c> — fills <see cref="Models.PipelineDto"/>.
    /// </summary>
    /// <remarks>
    /// The trimming here is worth more than on any other endpoint: an untrimmed pipeline is about
    /// 2,600 bytes of repository, links, labels and creator avatars, against about 200 for the
    /// fields anyone reads. Note that Bitbucket does <b>not</b> echo <c>fields=</c> into this
    /// endpoint's <c>next</c> link, unlike the pull-request and commit endpoints — the client
    /// re-applies it to a decoded cursor, or page two would arrive untrimmed.
    /// </remarks>
    internal const string Pipelines =
        "next,size," +
        "values.uuid,values.build_number,values.created_on,values.completed_on," +
        "values.duration_in_seconds," +
        "values.state.name,values.state.result.name,values.state.stage.name," +
        "values.target.ref_type,values.target.ref_name,values.target.commit.hash," +
        "values.target.selector.type,values.target.selector.pattern," +
        "values.trigger.name," +
        "values.creator.display_name,values.creator.uuid,values.creator.nickname,error";

    /// <summary>
    /// <c>GET /pipelines/{id}</c> — the same shape as <see cref="Pipelines"/> without the
    /// <c>values.</c> prefix. The two describe one DTO and have to be kept in step.
    /// </summary>
    internal const string Pipeline =
        "uuid,build_number,created_on,completed_on,duration_in_seconds," +
        "state.name,state.result.name,state.stage.name," +
        "target.ref_type,target.ref_name,target.commit.hash," +
        "target.selector.type,target.selector.pattern," +
        "trigger.name," +
        "creator.display_name,creator.uuid,creator.nickname,error";

    /// <summary>
    /// <c>GET /pipelines/{id}/steps</c> — fills <see cref="Models.PipelineStepDto"/>.
    /// </summary>
    /// <remarks>
    /// <c>values.setup_commands</c> and <c>values.script_commands</c> are omitted on purpose: the
    /// setup list alone is around forty entries of git plumbing per step. <c>state.result.error</c>
    /// is the opposite — it is frequently the entire answer to "why did this fail".
    /// </remarks>
    internal const string PipelineSteps =
        "next,size," +
        "values.uuid,values.name,values.started_on,values.completed_on," +
        "values.duration_in_seconds,values.image.name," +
        "values.state.name,values.state.stage.name," +
        "values.state.result.name,values.state.result.error.key,values.state.result.error.message,error";

    /// <summary>
    /// <c>GET /pipelines/{id}/steps/{step}/test_reports/test_cases</c> — fills
    /// <see cref="Models.PipelineTestCaseDto"/>.
    /// </summary>
    /// <remarks>
    /// The endpoint never sends a <c>next</c> link: it pages by <c>page=</c> alone, and the tool
    /// reads one page. <c>next</c> is named for the rule all the same. So is <c>error</c>, which
    /// keeps nothing here: this service answers an error as <c>{"code": 400, "message": "HTTP 400
    /// Bad Request"}</c>, which any <c>fields=</c> list strips to <c>{}</c>, and which says nothing
    /// a hint could use (verified live on 2026-11-28).
    /// </remarks>
    internal const string PipelineTestCases =
        "next,size," +
        "values.name,values.class_name,values.suite_name,values.fully_qualified_name," +
        "values.status,values.reason.message,values.reason.stack_trace,error";

    /// <summary>
    /// <c>GET /commit/{sha}/reports</c> — fills <see cref="Models.CodeInsightsReportDto"/>.
    /// </summary>
    internal const string CodeInsightsReports =
        "next,size," +
        "values.uuid,values.external_id,values.title,values.details,values.reporter," +
        "values.report_type,values.result,values.link,values.created_on,error";

    /// <summary>
    /// <c>GET /commit/{sha}/reports/{id}/annotations</c> — fills
    /// <see cref="Models.CodeInsightsAnnotationDto"/>.
    /// </summary>
    internal const string CodeInsightsAnnotations =
        "next,size," +
        "values.uuid,values.path,values.line,values.summary,values.details," +
        "values.annotation_type,values.result,values.severity,values.link,error";
}
