# The HTTP client and SonarQube's API

How requests are sent, and what SonarQube Cloud's v1 API does that its documentation does not say. The
second half matters to anything built on an answer, the tools included.

## The client

**D4. A hand-rolled retry `DelegatingHandler`.** `Microsoft.Extensions.Http.Resilience` would pull in
Polly and six more packages. `RetryHandler` retries 408, 429, 502, 503, 504 and transport failures with
exponential backoff, honours `Retry-After`, and resends only content the request can replay.

**D5. No `IHttpClientFactory`**: one singleton `HttpClient` over a hand-built handler chain, which is
auth, then retry, then the transport.

**D16. Redirects are not followed.** The transport sets `AllowAutoRedirect = false`, and a 3xx becomes a
`SonarApiException` naming the `Location`. No `api/` endpoint on Cloud is expected to redirect, and
`SocketsHttpHandler` strips `Authorization` on every automatic redirect. A followed redirect would be
either an anonymous request presented as an authenticated one, or a credential sent somewhere the
allowlist (D14) never approved.

**D24. Writes are `application/x-www-form-urlencoded` `ByteArrayContent`**, built by `FormBody`, not
`FormUrlEncodedContent`. SonarQube rejects a JSON body and ignores query parameters on these endpoints.
`RetryHandler.IsResendable` recognises `ByteArrayContent`, which is what makes a write replayable after a
429.

The records in `Models/` are the API's own shapes, with an explicit `[JsonPropertyName]` on every
property. They belong to `SonarWireJsonContext`, which never reaches the MCP options (D6).

A new API action needs a row per parameter in `ApiParameterContractTests`' `SonarApiParameters.Table`, and
a call in `DriveEveryEndpointAsync` with every optional argument supplied. The table is asserted in both
directions, so a row nothing sends fails as loudly as a parameter no row covers. A new fixture needs a
mapping in `EveryEmbeddedFixtureDeserialisesThroughTheSourceGeneratedContext` and a row in
`Fixtures/MANIFEST.md`.

## API gotchas

Each one cost a probe to find, and most of them fail silently. Code, tests and the fixture manifest cite
the `C` numbers.

### Shapes that are not what the catalogue says

- **C1. `api/rules/show` has no `f` parameter on Cloud.** Rule descriptions come from
  `rules/search?rule_key=…&f=descriptionSections`, which does declare it.
- **C5. `api/webservices/list` is incomplete.** `hotspots/search` accepts `branch` and `pullRequest`,
  and `components/search` accepts `qualifiers`, though none of the three is listed. Verified by call.
- **C11. `api/sources/lines` is absent from the catalogue entirely**, with and without
  `include_internals=true`, yet answers 200. A drift test that looks the action up first throws rather
  than fails, so the drift test is a **subset** assertion with an explicit `UndocumentedButVerified` list,
  never an equality.
- **C13. The `issues=` key filter is only honoured inside `componentKeys`** (verified 2026-09-09).
  `issues/search?issues=KEY&pullRequest=N` answers `200` with `total: 0`; adding
  `componentKeys=<project>` to the identical request answers with the issue. Without a component scope
  the `pullRequest` (and, by the same mechanism, `branch`) argument is dropped and the search falls back
  to the main branch, where a pull request's issue does not exist. No error or field says so, which makes
  it indistinguishable from a key that was never valid. This is why `getIssue` takes a `projectKey` (D27);
  `searchIssues` always sends `componentKeys` and was never affected. Measured against
  `quartznet_quartznet` pull request 3735, key `AaCDWeEWg4L35vfD5PUF`.
- **C7. `assignee` means two different things.** `issues/search` returns a **login** (`ada@github`),
  `hotspots/search` an internal **UUID**, and `hotspots/show` a login again. It varies per endpoint, not
  per entity, which is why the result records name them differently (`assignee` and `assigneeId`) and the
  two hotspot shapes do not share a mapper.
- **C8. `hotspots/show` spells its comments array `comment`, singular.** The obvious plural deserialises
  to `null` with no error.
- **`hotspots/show` returns `component` and `project` as objects**, where `hotspots/search` returns them
  as strings. Two DTOs, two fixtures.
- **C12. `hotspots/search`'s `files` takes the project-relative path**, not the component key.
  `files=proj:src/App/appsettings.json` matches nothing and `files=src/App/appsettings.json` matches, with
  no error either way. `ToolDefaults.ResolveComponentPath` makes the one tool that sends a path safe to
  call with either spelling.
- **`ComponentDto` needs both `id` and `uuid`.** Same value, two names: the measures endpoints send `id`,
  everything else sends `uuid`.
- **C14. `api/qualitygates/project_status` is deprecated** (since 16 September 2025, with no v2
  successor), so `getQualityGateStatus` reads `measures/component` with
  `metricKeys=alert_status,quality_gate_details`. The verdict is the `alert_status` value. The conditions
  are **JSON inside `quality_gate_details`'s string value**, with field names of their own (`metric`,
  `op`, `period`, `error`, `actual`, `level`). An ungated scope has neither measure, and that absence is
  NONE. Compared on 2026-11-18 against `project_status` for `quartznet_quartznet` pull request 4358 (four
  identical conditions) and its ungated main branch (`NONE` versus no measures).
- **C15. `ruleDescriptionContextKey` is an opt-in field.** It is one of `issues/search`'s
  `additionalFields` values, and without it no issue carries the key, framework-specific rule or not:
  0 of 20 `javasecurity` issues in the `apache` organization did, against 16 of 20 with it (verified
  2026-11-18). `searchIssues` and `getIssue` ask for it.
- **C18. `rules/search` deprecated a rule's own `severity` and `type` on 21 August 2026**, in favour of
  `impacts` (its `webservices/list` changelog), together with the `severities`, `types` and
  `active_severities` parameters, which this server never sends. `type` still arrives when `f` does not
  ask for it. `getRule` reports `impacts` and neither legacy field, which are D22's rejected vocabulary.
- **Security hotspots are deprecated** (16 June 2026: "replaced by security issues (software quality) and
  vulnerabilities (type)"), **and still in use.** SonarQube Cloud migrates them into issues tagged
  `former-hotspot`, mapping TO_REVIEW to open, ACKNOWLEDGED to confirmed, FIXED to fixed and SAFE to
  accepted, and the migration is not finished. On 2026-12-23, of 100 public projects in 66 organizations (the
  ones that public links to sonarcloud.io name), 64 had migrated issues and 12, in 8 organizations, still had
  hotspots: `vaadin_web-components` 2 beside 23 migrated issues, `metamask-extension` 45 and no migrated
  issue. Some of the 12 had been analysed that day, some of the hotspots were `TO_REVIEW`, and in the eight
  projects checked none existed as an issue, so `searchHotspots` is the only way to them. The endpoints are
  dropped 180 days after `hotspots/*` starts answering with nothing (Sonar Community, "Moving Security
  Hotspots to Security Issues", PM replies of 3 April and 6 July 2026), a phase that has not begun while any
  organization still gets an answer. An empty answer for a few migrated projects does not show that it has:
  sample many organizations. The three hotspot tools stay until then. A security sweep reads both forms,
  which the `searchHotspots` description, `ServerInstructions` and the skill say, and an empty
  `searchHotspots` result carries a note rather than reading as "no security findings".
- **C23. A migrated hotspot keeps its key, and `hotspots/show` no longer knows it** (verified 2026-12-23).
  Four keys on record as hotspots before the migration, the two in `hotspots-search-page.json` and one each
  from public links into `LuxoriaSoft_Luxoria` and `grauzonee_juntoFE`, are now the keys of `former-hotspot`
  issues, one of them with its review comment. `hotspots/show` answers a migrated key with
  `404 Hotspot '…' does not exist`, exactly as it answers a key that never existed; it did so for one
  `former-hotspot` issue in each of 20 projects. The other way round, `issues/search` finds nothing under the
  key of a hotspot that has not been migrated. The 404 of `getHotspot` and `setHotspotStatus` therefore names
  `getIssue`. Not verified, because it takes a token and a write: that `hotspots/change_status` answers a
  migrated key with a 404 too.
- **C19. A main-branch Compute Engine task names its branch.** `ce/component` sent `branch: "main"` with
  `branchType: "LONG"` for `quartznet_quartznet`'s main-branch analysis and `branch: "master"` for
  `apache_creadur-rat`'s (verified 2026-11-28), while the endpoint's published response example carries
  neither field. `waitForAnalysis` therefore takes the main branch's name from `project_branches/list` and
  counts a task with that name, or with no scope at all, as the main branch's. `getAnalysisStatus`'s note
  calls such a task "branch main".
- **An issue reports its own scope**: `issues/search` puts `branch` or `pullRequest` on each issue of a
  non-main scope. `transitionIssue` re-reads an issue through that scope when `do_transition`'s response
  carries no transitions, because the key alone falls into C13.
- **C21. `duplications/show` names a block's file by reference, and a pull request holds only the files it
  changed.** Each `duplications[].blocks[]` is `{from, size, _ref}`, covering `from` to `from + size - 1`,
  and `_ref` is a key into the response's `files` object, whose entry carries the file's `key`, its
  `project` and, on Cloud, its project-relative path as `name`. The endpoint's published response example
  differs twice: a bare class name in `name`, and groups that span projects, which none of the 32 files
  read on 2026-11-28 had. The file read is one of the entries, and one group can hold two or three of its
  blocks. A directory or a project answers `200` with `{"duplications":[],"files":{}}`, exactly as a file
  with no duplication does. Ten of the 25 most duplicated `apache` files had exactly 100 groups and none
  had more, which looks like a cap, yet each file's blocks in the answer added up to its
  `duplicated_blocks` measure every time, so the answer and the measures describe the same set.

  Under `pullRequest`, a file the pull request changed answers with its groups, and a partner it did not
  change comes back with `key`, `name` and `pullRequest` and **no `project`**. A file it did not change is
  a **404**, `Component '…' of pull request '…' not found`, in the same words as for a pull request that
  does not exist. `measures/component`, `measures/component_tree`, `measures/search_history` and
  `sources/lines` answer the same; `issues/search` and `hotspots/search` answer such a file with an empty
  `200` (all verified 2026-11-28 against `quartznet_quartznet` pull requests 4445 and 4435). The
  catalogue's `uuid` parameter, exclusive with `key`, is deprecated and never sent.

### Values and parameters

- **C6. `metrics/search` rejects `f=type`.** The accepted `f` values are
  `name, description, domain, direction, qualitative, hidden, decimalScale`; asking for `type` is a 400.
  Omitting `f` returns every field including `type` and `direction`, so `listMetrics` sends **no `f` at
  all**.
- **`measures/component_tree` caps `metricKeys` at 15** (its own `maxValuesAllowed`), while
  `measures/component` is asked for at most 25 by us. Exceeding it is a 400 that reads like a value error.
- **`measures/search_history`'s parameter is `metrics`, not `metricKeys`**, and its `total` counts
  **analyses**, not measures.
- **`additionalFields` on measures is `[metrics, periods]`**; `period`, singular, is a 400.
- **A metric with no data is silently omitted** from the response. Absent is not zero, which is what
  `missingMetrics` exists for.
- **`metricSortFilter=withMeasuresOnly` can empty the entire page, and an empty page is a fact about the
  sort metric alone.** Ranking `measures/component_tree` by a metric the scope does not measure answers
  `total: 0` with no components and no field saying why; `baseComponent.measures` is `[]` on a successful
  ranking too. The requested-versus-returned diff then names *every* requested metric as missing,
  including ones the project measures in the hundreds of thousands: verified 2026-08-22, when ranking
  `quartznet_quartznet` by `coverage` reported `missingMetrics: ["coverage","ncloc"]` while its `ncloc` was
  120,338. `ResultMapper.TreeMeasures` therefore takes the resolved sort metric and, on an empty ranked
  page, reports that metric alone plus a note that names `getComponentMeasures`.
- **`asc=false` means largest-first, which is the worst end only where more is worse.** For
  `uncovered_lines`, `complexity`, `ncloc` and `duplicated_lines_density` the default direction gives the
  worst files. For `coverage` and every other higher-is-better metric it gives the best ones: live, the
  default coverage ranking returned five files at 100%. `listComponentMeasures`' description and its
  `ascending` parameter therefore state the rule instead of calling the default "worst first".
- **New-code values live in `periods[].value`**, never in `value`. A tool that reads `value` reports the
  overall number as if it were the new-code number.
- **C17. What new code is comes only from `additionalFields=periods`, and only on a branch.**
  `measures/component` and `measures/component_tree` put a top-level
  `periods: [{index: 1, mode, date, parameter}]` beside the measures on a branch that has a period
  (`apache_creadur-rat`: `previous_version` from 2026-11-14, parameter `1.0.0-SNAPSHOT`; `mode` is lower
  case on the wire). A pull request's response carries none, because its new code is its diff against the
  target branch, and `quartznet_quartznet`'s main branch carries none **and no `new_*` measure at all**.
  Nothing else on Cloud says how new code is defined: `new_code_periods/show` and `new_code_periods/list`
  answer `404 Unknown url`, and `settings/values?keys=sonar.leak.period` answers `{"settings":[]}`
  anonymously, with or without `component` (all verified 2026-11-28, so there is no need to probe them
  again).
- **Measure values are always strings**, including for `INT` and `PERCENT`, and `*_rating` `"1.0"` means
  **A**.
- **`p * ps > 10000` is a 400 and `ps > 500` is a 400.** Both are enforced client-side (D18); the first is
  turned into an instruction to narrow the search.
- **C2. `hotspots/change_status` rejects `ACKNOWLEDGED` on Cloud**: `FIXED` and `SAFE` only. The search
  endpoint's `resolution` has the same two values for a different reason, so the two validators are
  separate.
- **`FALSE-POSITIVE` (hyphen) is the legacy resolution while `FALSE_POSITIVE` (underscore) is the issue
  status.** Only the underscore form is exposed, and the rejection message must not confuse them.
- **`branch` and `pullRequest` are mutually exclusive everywhere**, and so are `createdAfter` and
  `createdInLast`. `pullRequest` is the SCM number as a string.
- **`api/projects/search` needs organization-admin rights.** `components/search` is the list-projects
  endpoint, and it works anonymously on a public organization.
- **`api/ce/component` answers anonymously; its neighbours do not.** It needs only *Browse*, while
  `ce/activity` is `401` without a token and needs project-administer rights with one, and
  `ce/activity_status` is `403` (all verified 2026-09-09). `ce/task`, which is where a scanner warning's
  *text* lives, needs *Execute Analysis*, so `getAnalysisStatus` reports `warningCount` and points at the
  CI log. The endpoint takes **no `branch` or `pullRequest`**: each task in `queue` and `current` reports
  its own scope.
- **`ce/component` spells the finish time `executedAt`, its own published response example says
  `finishedAt`.** Cloud sends the former (verified live). Both are deserialised and the mapper takes
  whichever arrived, because dropping the only field that says the analysis is over would make a finished
  analysis look like a running one.
- **A facet is computed with its own filter removed.** `issues/search` narrowed to
  `impactSeverities=BLOCKER` returned `total: 80` alongside an `impactSeverities` facet reporting MEDIUM in
  the thousands, the project-wide number, while the `issueStatuses` facet in the *same* response summed to
  exactly 80 (verified 2026-09-09). SonarQube does this on purpose, so the UI can offer "what if I changed
  this one filter". `summarizeIssues` states it in its description and in every result's `note`.
- **The facet is spelled `fileUuids`, not `files`**, and `files` is a `400` that lists the vocabulary. Its
  values are component **UUIDs**, resolvable to paths through the same response's `components` sidecar,
  which carries every one of them. The author facet is the singular `author` while the assignee facet is
  the plural `assignees`, and the latter buckets unassigned issues under the **empty string**. Every facet
  caps at **100 values** with no marker of its own, and `facetMode=effort` returns remediation minutes in a
  field still called `count`.
- **`facetMode` is deprecated** (since 7.9) yet still honoured. `summarizeIssues` sends it for
  `countBy=effort`, and it is the first thing to look at if effort counts stop arriving.
- **`api/issues/changelog` is not scope-sensitive**, unlike `issues/search`: the key alone resolves a pull
  request issue's history. It is subject to the same anonymous-access restriction as rule descriptions: an
  anonymous request for an issue that is demonstrably `RESOLVED`/`WONTFIX` answers `200` with
  `{"changelog":[]}` rather than refusing (verified 2026-09-09). Emptiness is therefore reported with a
  note, never as "nothing ever happened".
- **`api/issues/bulk_change` answers with four counts and names no issue** (`total`, `success`, `ignored`,
  `failures`). A transition that is not legal from an issue's current state lands in `ignored` and does
  **not** fail the call, so a bulk change that did nothing at all is still a `200`. It caps `issues` at
  500.
- **C16. `author` is repeated, never comma-joined**, unlike every other list this server sends
  (`SonarRequestBuilder.QueryEach` versus `QueryList`). Its catalogue entry says "the parameter must be
  called once for each value", and the comma form is read as **one literal author**: two authors with 44
  and 2 issues answered 46 repeated and 0 comma-joined (verified 2026-11-18). An anonymous request is not
  told authors, so the `author` facet comes back empty and issues carry no `author`, but the filter still
  applies.
- **`fixableByAgent` is undocumented, and only `true` filters.** The catalogue's changelog says it was
  added (20 April 2026) and its parameter list omits it, a C5 case. Probed, `true` kept 796 of 5,258 issues
  and `false` kept all of them. The tools send it only for `true`.
- **Rating keys come in two shapes**: `*_rating`, and the dependency-risk ratings' `sca_rating_*` and
  `new_sca_rating_*`. A bare `_rating_` infix would also catch
  `effort_to_reach_maintainability_rating_a`, which is a work duration. `MeasureFormatting.IsRating`
  matches exactly the RATING metrics of the 2026-11-18 catalogue.

### Errors and transport

- **A private project is a 404, not a 403, to an anonymous caller**, and `components/search` answers such a
  caller with an empty list. The two failures corroborate each other into the wrong conclusion, "the
  project key is wrong", which is why `ToolErrors.NotFound` and `ResultMapper.Projects` both name a missing
  token when there is none. It is the only signal that separates "cannot see it" from "does not exist".
- **C3. A 401 from a bad token has an empty body** (`Content-Length: 0`), while a 401 from no token at all
  carries the `{"errors":[{"msg":…}]}` envelope. The error composer must produce a useful message from
  nothing.
- **C4. `api/authentication/validate` answers `{"valid":true}` anonymously.** It is a token *rejection*
  probe, not a token *presence* probe, so `status` does not call it when no token is set. `status` also
  reads one project when an organization is configured, which is the only way to tell a bad token (401) from
  a bad organization (400/404) in one command.
- **`api/sources/*` answers 404, not 403, for a permission problem**, and also requires *See Source Code*.
  A 404 there means either "wrong component key" or "the file is there and this token cannot read it", and
  the error message says both.
- **`hotspots/change_status` answers 204 with no body.** `setHotspotStatus` re-reads through
  `hotspots/show` and reports what SonarQube stored.
- **C20. A request timeout arrives as a cancellation**: a `TaskCanceledException` around a
  `TimeoutException`. A funnel that rethrows every cancellation tells the caller it cancelled a call it was
  still waiting on. `ToolErrors.IsTimeout` is the one rule that tells them apart, for `ToolErrors` and for
  `FollowUpFailure` (D38).
- **C22. `HttpClient.Timeout` stops counting at the headers** under
  `HttpCompletionOption.ResponseHeadersRead`, which the client uses to stream large pages. A body that
  stalled after its first bytes was still being read 20 s into a 1 s timeout (verified 2026-11-28).
  `HttpClient.Timeout` is therefore off, and `SonarApiClient.ExchangeAsync` puts one deadline of
  `SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS` over the send, every retry and backoff, and every read of the body.
  Its remarks say why the deadline is not per attempt and how it keeps C20's shape.
- **429 carries no rate-limit headers, and SonarQube Cloud publishes no limits.** The error quotes
  `Retry-After` when there is one, and otherwise says to wait about a minute and cut the request rate.
- **`projectStatus.status = "NONE"` with empty conditions is normal**, not an error: it is what an
  unanalysed or ungated scope looks like, and the result carries a `note` saying so.
- **C9. The `components/tree` `q`-versus-`strategy` trap does not reproduce under the default strategy.** A
  filename query with no `strategy` returned ten matches, not zero. The `scope` parameter is kept because
  it bundles `strategy` and `qualifiers` into one comprehensible choice, not because of that trap. It may
  still hold for `strategy=children`, so verify it again before a tool description claims it.
- **`getRule` gets no sections for an anonymous request, and sections for any authenticated one.** Verified
  2026-08-22: the same request, `rules/search?organization=quartznet&rule_key=…&f=…`, byte for byte, answers
  with no `descriptionSections` and `requiredEntitlements: []` without a credential, and with the sections
  when an ordinary user token is attached. It is an anonymous-access restriction, not a parameter error and
  not a paid entitlement. The two captures (`rules-search-rule-key.json` and
  `rules-search-with-sections.json`) are the same rule and differ only by the header. A tokenless server
  therefore degrades to `sections: []` plus a `note`.
