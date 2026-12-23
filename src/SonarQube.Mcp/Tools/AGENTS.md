# The tools

What an agent sees of this server: the tools, their arguments, their results and their errors.
SonarQube's side of it, the *API gotchas* (`C` numbers), is in
[`../Http/AGENTS.md`](../Http/AGENTS.md#api-gotchas). Read that too when a tool's answer rests on a
response you have not worked with.

## Tool table

`ToolInventoryTests` asserts this set of names and every one of these flags against what an MCP client
receives, `Build.cs`'s `ExpectedToolNames` asserts the names again over a real `tools/list` in
`SmokeTest`, and `AgentSkillTests` asserts that the shipped skill names them too.

| Tool | Class | ReadOnly | Destructive | Idempotent | OpenWorld |
|---|---|---|---|---|---|
| `listProjects` | ProjectReadTools | true | — | true | true |
| `listComponents` | ProjectReadTools | true | — | true | true |
| `listBranches` | ProjectReadTools | true | — | true | true |
| `listPullRequests` | ProjectReadTools | true | — | true | true |
| `getQualityGateStatus` | ProjectReadTools | true | — | true | true |
| `getAnalysisStatus` | ProjectReadTools | true | — | true | true |
| `waitForAnalysis` | ProjectReadTools | true | — | true | true |
| `searchIssues` | IssueReadTools | true | — | true | true |
| `summarizeIssues` | IssueReadTools | true | — | true | true |
| `getIssue` | IssueReadTools | true | — | true | true |
| `getIssueChangelog` | IssueReadTools | true | — | true | true |
| `getRule` | IssueReadTools | true | — | true | true |
| `searchHotspots` | IssueReadTools | true | — | true | true |
| `getHotspot` | IssueReadTools | true | — | true | true |
| `getComponentMeasures` | MeasureReadTools | true | — | true | true |
| `listComponentMeasures` | MeasureReadTools | true | — | true | true |
| `getMeasuresHistory` | MeasureReadTools | true | — | true | true |
| `listMetrics` | MeasureReadTools | true | — | true | true |
| `getFileCoverage` | MeasureReadTools | true | — | true | true |
| `getDuplications` | MeasureReadTools | true | — | true | true |
| `transitionIssue` | IssueWriteTools | false | **false** | **false** | true |
| `assignIssue` | IssueWriteTools | false | **false** | true | true |
| `addIssueComment` | IssueWriteTools | false | **false** | false | true |
| `setHotspotStatus` | IssueWriteTools | false | **false** | true | true |
| `bulkUpdateIssues` | IssueWriteTools | false | **false** | **false** | true |

`Destructive` defaults to `true` in the SDK. A write tool that is not destructive has to say `false`, or
clients prompt before every comment. A read tool leaves it out, because `ReadOnly` already says it changes
nothing, and the test asserts the hint's absence.

Names are camelCase verbNoun (`[McpServerTool(Name = …)]`), with a sentence-case `Title`. Every tool sets
`OpenWorld = true` and `UseStructuredContent = true`.

Five rows are judgement calls, not readings of the API:

- **`transitionIssue` is not destructive.** Every transition it exposes is reversible: `reopen` undoes
  `resolve`, `falsepositive`, `wontfix` and `accept`, and `unconfirm` undoes `confirm`. Nothing is
  deleted, and the issue's changelog records the actor and the time. Marking an issue false-positive does
  remove it from the organization's counts and can flip a quality gate, but that is *shared-state
  visibility*, which `openWorldHint` already says. A confirmation prompt in front of every `confirm`
  teaches a user to click through the prompts that matter. The description states that the change is
  immediate and visible to the whole organization.
- **`transitionIssue` is not idempotent.** The caller names a *transition*, not an end state, and
  SonarQube rejects one that is not legal from the issue's current state. That almost always means the
  issue is not in the state the model believed, so the rejection is surfaced. To make it recoverable, the
  tool returns `availableTransitions` from the resulting state, and the 400 handler points to `getIssue`.
- **`setHotspotStatus` is idempotent.** `hotspots/change_status` takes a target `status` and `resolution`,
  so applying the same pair again is a no-op. **Verified 2026-08-22 with a user token**: `REVIEWED`/`SAFE`
  applied twice answered `204` both times, and the changelog gained an entry for the first call only. The
  one asymmetry, which the description states, is that a `comment` is appended every time.
- **`assignIssue` is idempotent and `addIssueComment` is not.** Assigning the same person twice changes
  nothing; commenting twice makes two comments. The comment tool's description therefore says not to retry
  a call whose outcome is unknown without reading the issue first.
- **`bulkUpdateIssues` is not idempotent**, because it names a transition and its optional `comment` is
  appended to every key on every call, the ignored keys included. It is non-destructive on
  `transitionIssue`'s argument.

### Tools that do not exist

These four are candidates, not rejections. Each was left out for a reason:

- **`searchRules`**: browsing the rule catalogue is not a coding-agent task. A model that wants "all the
  rules about nullability" is better served by `searchIssues` with `tags` or `rules` against the code it
  has. `getRule` uses the endpoint.
- **`getRawSource`**: the agent has the file on disk. The endpoint also needs *See Source Code* and answers
  404 without it, so the tool would spend a call on a confusing error. Leaving it out keeps every response
  in the client JSON.
- **`listProjectAnalyses`**: `listBranches` carries `analysisDate` and `getMeasuresHistory` the trend. Only
  VERSION events are unique to it.
- **`getScmInfo`**: positional-array JSON (`[[line, author, date, revision], …]`) would need a hand-written
  array converter, to answer what `git blame` answers for free.

## Adding a tool

A new tool has to be added in six places, seven for a write tool:

1. The *Tool table* above.
2. `ToolInventoryTests.ExpectedToolNames`, and its title and annotation tables.
3. `ToolSchemaTests`' `InputSchemaExposesExactlyTheModelSuppliedArguments` table, which freezes the
   parameter list in declaration order, and its paginated or unpaginated table. A tool in neither paging
   table does not fail, but it belongs in one of them.
4. `Build.cs`'s `ExpectedToolNames`, which `SmokeTest` checks against a live `tools/list`.
5. `.claude/skills/sonarqube-code-quality/SKILL.md`, in backticks, inside a playbook.
6. `README.md`'s tool table. Nothing enforces this one.
7. For a write tool, `Build.cs`'s `WriteToolNames`, whose absence the read-only leg of `SmokeTest` asserts.
   A write tool missing there is one the read-only mode is never proven to remove.

A read tool whose result can pass 50,000 characters at its default ceiling also declares a bound (D35): a
constant in `ResultBudget`, the `[McpMeta]` on the method, and a row in `ResultBudgetTests`' `Declared`
table. A new API action has steps of its own, in `../Http/AGENTS.md`.

## What the caller sends

**D18. Paging is `p`/`ps`, and there are no cursors.** SonarQube's paging is a pair of integers, so a
cursor would only add an SSRF surface: a model-supplied URL to validate. `ToolDefaults.ResolvePaging`
clamps `pageSize` to `SONARQUBE_MCP_MAX_PAGE_SIZE` silently and enforces the API's 10,000-result cap
**before the request leaves the process**, as an instruction to narrow the search. Every paginated result
carries the same envelope: `page`, `pageSize`, `totalCount`, `hasMore`, `note?`.

**D19. `organization` comes from `SONARQUBE_ORG` and is never a tool parameter.** One organization per
server instance is the normal case, a model cannot discover an org key it was not told, and a wrong one is
an opaque 400. Two organizations are two server entries in the client configuration.
`ToolDefaults.RequireOrganization` names the variable and says it is the `/organizations/{key}` segment of
the URL.

**D20. `projectKey` is optional everywhere, defaulted from `SONARQUBE_MCP_DEFAULT_PROJECT`.** A server is
configured per checkout in practice, and the key is not guessable from the directory name, so pinning it in
the environment removes the most common source of 404s. With neither set, the error names the variable and
points at `listProjects`.

**D21. `component` accepts a path or a key.** `ToolDefaults.ResolveComponent` takes `src/Widget.cs`,
`src\Widget.cs`, `./src/Widget.cs` or `proj:src/Widget.cs` and normalises to the key.
`ResolveComponentPath` does the inverse for `searchHotspots` (C12). A model has file paths, never component
keys, and getting it wrong gives an empty result instead of an error.

**D22. The MQR taxonomy is the only vocabulary at the tool boundary**: `issueStatuses` (`OPEN, CONFIRMED,
FALSE_POSITIVE, ACCEPTED, FIXED`), `impactSeverities` (`INFO, LOW, MEDIUM, HIGH, BLOCKER`) and
`impactSoftwareQualities` (`MAINTAINABILITY, RELIABILITY, SECURITY`). The legacy spellings a model reaches
for (`MINOR`/`MAJOR`/`CRITICAL`, `BUG`/`CODE_SMELL`/`VULNERABILITY`, `REOPENED`/`RESOLVED`/`CLOSED`) are
rejected with the mapping in the message, not silently translated: translating would hide which vocabulary
the caller is in, and the API's own 400 lists the accepted values without saying which one means what was
asked for. An issue comes back in the same vocabulary, as `impacts`, without the legacy `severity` and
`type`.

**D27. A single-entity read has to name its project.** SonarQube honours the `issues=` filter only inside
`componentKeys`, and otherwise drops the scope silently and answers `total: 0` (C13). `getIssue` therefore
takes an optional `projectKey`, defaulted like every other, and sends it as `componentKeys` whenever one
resolves. `ToolDefaults.ResolveScopedProject` refuses a scoped lookup it cannot name a project for
**before the request is sent**, because the alternative is reporting a real issue as missing. Main-branch
reads with no project configured do work, and stay allowed.

**D33. A call's argument names must be the advertised ones, exactly, or the tool does not run.** The SDK
binds arguments by exact name and ignores the rest. A mis-cased required argument ended as a bare "An error
occurred invoking 'getRule'.", and a mis-cased optional one (`ProjectKey`, `PullRequest`) was dropped
without a word, answering about the default project or the main branch. `ToolArgumentNames`, a call-tool
filter, checks every call against the schema `tools/list` published and answers a tool error (`isError`, so
the model can retry) naming each unknown name with the one it most likely meant, each required argument not
passed, and the accepted names. A case-only mismatch is refused, not bound: the boundary keeps one
spelling.

## What comes back

**D25. Measures are strings, absence is not zero, and ratings are letters.** Every measure value arrives as
a string, new-code numbers live in `periods[0].value`, and a metric with no data is silently omitted.
`MeasureFormatting` therefore lifts `newCodeValue` out of the period, translates ratings `"1.0"`–`"5.0"` to
`A`–`E`, and diffs what was asked for against what came back into `missingMetrics`. A model that reads an
absent `coverage` as 0% concludes the opposite of the truth. What new code *is* comes from the response's
top-level `periods`, reported as `newCodePeriod` (`mode`, `since`, `parameter`), and only a branch has one
(C17). When a `new_*` metric is asked for where there is none, the result's `note` says whether the scope is
a pull request, whose new code is its diff, or a branch with no period.

**D26. Rule and hotspot prose is HTML, converted by hand, and truncation is visible.** `getRule` reads
`rules/search` with `f=descriptionSections` (C1), and `HtmlToText` converts it without a dependency.
Sections are capped at `ToolDefaults.MaxRuleSectionChars` with a visible marker and a `truncated` flag.
They come back in the order they were asked for, and one key can appear more than once: a per-framework rule
answers `how_to_fix` once per `context`, which is the only thing telling the copies apart. Each section
carries the variant's `contextKey`, an issue carries the one that applies to it as `ruleContext` (C15), and
`getRule`'s `context` argument keeps only that variant. A context the rule does not document filters
nothing, and the note names the ones it does. No sections at all means the request went out without a
credential, and is a `note`, not an error.

**D28. Aggregation is its own tool, not a parameter.** `summarizeIssues` is not a `facets` argument on
`searchIssues`, because `searchIssues` already carries twenty parameters that are read on every call, and
the two answer different questions: one returns issues and pages, the other returns whole-result counts and
cannot page. `ToolSchemaTests` asserts that `summarizeIssues` carries none of the paging envelope, which
would invite a second request for identical counts. Its `matchingIssues` is not called `totalCount` because
that name is the envelope's.

**D29. `bulkUpdateIssues` exposes transition, assignment and comment, and nothing else.**
`issues/bulk_change` also offers `set_severity` and `set_type`, which speak the vocabulary D22 rejects, and
`add_tags`/`remove_tags`, which have no single-issue counterpart here, so a model would reach for the bulk
tool to do things one issue at a time. The response is four counts naming no issue, so `ignored` and
`failed` are reported as counts with a pointer to `getIssue`.

**D35. Results and schemas are sized for the model that reads them.** Claude Code writes a text result over
50,000 characters to a file and gives the model the path, and single-line JSON is unreadable there. So every
read tool answers under 50,000, with margin, at its default arguments. At its default ceiling (100 rows, 15
metrics, the 2,000-line window) it either stays under or declares `_meta["anthropic/maxResultSizeChars"]`,
set to a bound `ResultBudget` computes from measured rows, never 500,000 by reflex. `ResultBudget`'s
comments hold the measurements. Sizes are the larger of the text block and the serialised
`structuredContent`.

- *Shrink first.* A row does not restate what the caller has or what another field says. An issue drops
  `component` (the project key, a colon and its `file`) and a search row drops `project`. A `listComponents`
  or `listComponentMeasures` row drops `name` and `url`, because an agent opens a file on disk; a link per
  row was 15–40% of those results. `listComponentMeasures` maps metric keys to `values` and `newCodeValues`
  instead of listing `{metric, value, bestValue}`, which cut a 100 × 15 page by another 45%.
  `getFileCoverage`'s `lines` keeps a line only for a hit or branch count and never repeats `newLines` or
  `duplicatedLines`: a new 2,000-line file was 50,197 characters with the flags and is 41,526 without.
- *Links are derived.* SonarQube returns no web link, but every one is composable from the base URL, so
  `ComponentKeys` composes `url` on every result record except those file rows.
- *Escaping.* The tool serializer options use `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`, which is safe
  because the text block is JSON inside a JSON-RPC string and never reaches HTML. It shortens most text
  blocks by 1–3% and `getHotspot`'s by 8.7%, for the clients that hand their model the text block. Claude
  Code hands over `structuredContent`, where it gains nothing.
- *Descriptions.* A parameter several tools share takes one `ParameterDescriptions` constant that says only
  what that parameter needs, unless it means something else on a tool. The rule they share is
  `ServerInstructions`' alone. That took the input-schema descriptions from 15,529 characters to 10,129.

**D37. `getDuplications` exists because the line half of the answer already ships.** `getFileCoverage`
reports a file's `duplicatedLines`, so a failing duplicated-lines condition on new code, which is in the
default gate, left an agent knowing which lines are duplicated and not what they repeat.
`api/duplications/show` answers that with *Browse* alone.

- *The join is done here, and none of SonarQube's indirection survives it* (C21). Each duplication becomes
  `blocks`, the file read's own line ranges, and `copies`, the same code in other files as `path`, `from` and
  `to`, with `project` only when it differs. No key, uuid or project name is returned. A path is the key
  minus its project's prefix, because a Maven-style project key carries a colon and the endpoint's published
  example puts a bare class name in `name`.
- *The tool has no argument that narrows it, so it lists less instead of declaring a bound*: 100 copies,
  shared evenly and counted in `moreCopies`, and the duplications holding the file's first 500 blocks, the
  rest left out whole and counted in the note. A duplication is never thinned of the file's own blocks,
  because they are what an agent edits. `ResultBudget` has the measurements behind both caps.
- *An empty list carries a `note`* saying SonarQube reports no duplicated block, so it reads as a fact about
  the file. A directory gets the same empty answer, and the note says that too.
- *A pull request's 404 is explained in `ToolErrors.NotFound`*, for every tool: a pull request's analysis
  keeps only the files it changed, so a read of any other file answers in the words of an unknown pull
  request. The message says so whenever the call read a file or directory under `pullRequest`
  (`ToolCallContext.PullRequest`).

## Waiting, and requests after the answer

**D30. `getAnalysisStatus` reports, and never waits.** It is one call that returns the queue and the last
finished task. A synchronous tool that blocked for a Compute Engine run would hold the client's request open
for minutes with no progress channel and no meaningful way to cancel. Its `Idempotent` is a claim about
effects, not about a stable answer: that its answer changes between calls is the point, and the description
says so. `ce/activity` (401 anonymously, project-admin with a token) and `ce/activity_status` (403) are out
of reach.

**D36. `waitForAnalysis` may wait, because the tasks extension removes D30's objection.** Through
`ModelContextProtocol.Extensions.Tasks` (`io.modelcontextprotocol/tasks`, protocol 2026-07-28), a client that
declares the extension gets the call back as a task at once, polls it, and can cancel it. A task waits at
most 30 minutes. Every other call stops waiting after 25 seconds and answers inline with `done: false`, what
it last saw, and the hint to call again. The bound is on the waiting: a read SonarQube is slow to answer is
bounded by `SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS`, as everywhere else. `ToolTasks` and `AnalysisWait` say how
the intervals, the bounds and the end condition were chosen. What reaches beyond those two files:

- *The tool is listed for every client.* Claude Code can keep a stdio server on the `initialize` handshake,
  which has no tasks, for up to 7 days, and a tool that appeared only with the extension would vanish without
  explanation.
- *It is the only task-capable tool.* The SDK's default is every tool, and a one-round-trip tool as a task
  only costs the client a poll. A call D33 refuses stays synchronous, so the refusal is the call's answer.
- *A tool throws `McpException`, through `ToolErrors`, and never `McpProtocolException`.* The extension
  (2.4.0) records nothing when that one escapes a task's call, and the task stays `working` until its
  time-to-live. The only `McpProtocolException` in `src/` is `ServedSkill`'s, for requests that are never
  tasks. `ToolTasks.EndFailedTasks` is the safety net behind the rule.
- *No task carries a `statusMessage`*, because `IMcpTaskStore` has no transition that sets one.

**D38. A request made after the answer is in hand never discards that answer.** Three calls make one:
`transitionIssue` re-reads the issue for the next legal transitions, `setHotspotStatus` reads the hotspot
back after a `204`, and `waitForAnalysis` polls and then reads the gate. When a failure of that second
request failed the whole call, a write SonarQube had applied came back as an error that invites the write
again: a second transition fails as illegal from the new state, and a second status change appends its
comment twice. And one unanswered poll ended a wait of many minutes. `FollowUpFailure` draws the line in one
place:

- A **look** at something under way, a poll, absorbs only a failure to answer: a server error, a `408` or
  `429` that outlasted the retries, a timeout (C20), the network. Any other refusal is SonarQube's answer and
  ends the wait with its error.
- An **extra** beside the answer, the gate of a finished wait, absorbs every failure but `401` and `403`,
  which mean the credential is the problem. `qualityGate` is then absent and the note names
  `getQualityGateStatus`.
- A **read-back** after a write absorbs every refusal, `401` and `403` included, because the write is the
  answer. `availableTransitions` is then absent, not empty, and the note says the transition was applied; the
  hotspot comes back with the status and resolution that were requested and none of the fields only the
  read-back carries.

Cancellation is never absorbed, and neither is a missing token or a failure of the server itself. A new tool
that sends a second request after its answer picks one of these three.

## The budget of attention

Three surfaces teach this server, and they are paid for at three different rates:

- **`ServerInstructions`** is read by every session that attaches the server, whether or not any Sonar work
  happens. It stays at about a dozen lines and holds only what a client needs *before* the first call: what
  a project key is, that `branch` and `pullRequest` are exclusive, that absent is not zero, that ratings are
  letters, that the writes are immediate. Claude Code reads 4,096 characters of it at most.
- **The skill's body** is paid only by a session that starts SonarQube work; its always-loaded part is the
  frontmatter `description`. It holds the order of calls across tools, the recovery moves and when not to
  call, which no schema can carry because each schema sees one tool.
- **Parameter descriptions** are paid once for every tool that has the parameter, and are read while the
  model fills that parameter in. What is true of one argument belongs there and nowhere else.

Guidance in the wrong place is either context spent in every session that never needed it, or advice that
arrives after the mistake. The skill does not restate the schemas or the README: the schemas arrive anyway,
and the README is for humans.
