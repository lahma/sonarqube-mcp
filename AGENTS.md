# AGENTS.md

Guidance for humans and AI agents working in this repository. `CLAUDE.md` imports this file,
so keep it the single source of truth.

`sonarqube-mcp` is a Model Context Protocol server for **SonarQube Cloud** (sonarcloud.io and
sonarqube.us), written in C# on .NET 10 and published as a Native AOT single binary per RID.
SonarQube Server — the self-hosted and Data Center editions — is explicitly out of scope, and so is
the v2 API on `api.sonarcloud.io`: every call this server makes is a **v1 `api/…` web service** on
the configured base host. The point of the project is a dependency tree small enough for one person
to audit — treat that as a hard constraint, not a preference.

## Hard rules

1. **Never transcribe SonarSource's official `sonarqube-mcp-server`.** It is source-available under
   the Sonar Source-Available Licence, not an OSS licence, and copying from it would put a licence
   this repository does not carry on code this repository ships. The line is between *facts about
   the API* and *someone's expression of them*. Endpoint paths, parameter names, accepted values,
   response field names and status-code behaviour are facts — they come out of
   `api/webservices/list`, the public documentation and live probes, and they are fine. Their
   phrasing is not: no code, no comments, no error strings, no tool names or descriptions, no result
   record shapes and no documentation prose may be lifted, adapted or paraphrased from that project.
   Everything in this repository was written against the API itself and against the template this
   repository is derived from. If a sentence's provenance is uncertain, rewrite it from the API
   evidence rather than leave it.
2. **No new NuGet packages without a decision recorded in this file.** The *Package budget* below is
   complete. If a package looks necessary, add a row to *Package budget changes* with the date, the
   package, and why nothing already present can do the job — before referencing it.
3. **Never hand-edit `.github/workflows/build.yml` or `.github/workflows/publish.yml`.** Both are
   generated from the two `[LfGitHubActions]` attributes in `build/Build.CI.GitHubActions.cs` and
   regenerating overwrites edits. Change the attribute and re-run the build (any local run
   regenerates; `dotnet fallout --generate-configuration GitHubActions_publish --host GitHubActions`
   does just the one). A local run whose generated output differs warns `Configuration files for
   GitHubActions (…) have changed` — commit the regenerated YAML. A local Windows build writes the
   generated files byte-identical to the LF checkout: `LfGitHubActionsAttribute` is Fallout's
   `GitHubActionsAttribute` with an LF writer, and `Build.OnBuildCreated` rewrites the
   `.fallout/build.schema.json` Fallout has just written with CRLF. Both go once Fallout writes `\n`
   itself, in `ConfigurationAttributeBase.CreateStream` and `SchemaUtility`.
   (`.github/workflows/release.yml` is hand-written by design — the generator has no matrix
   support — and *is* edited directly.)
4. **No `Console.Write*` outside `src/SonarQube.Mcp/Cli/`.** In server mode stdout *is* the MCP
   protocol channel; a stray write corrupts the JSON-RPC stream. Logging goes to stderr
   (`AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace)`). Only the CLI modes
   (`status`, `version`, `help`), which never speak the protocol, may write to stdout. A test
   enforces this.
5. **`.gitignore` must never contain a bare `build` rule.** The Fallout build project lives in
   `build/`; a stock Visual Studio .gitignore silently untracks the entire orchestrator.
6. LF line endings everywhere (`.gitattributes` enforces it). `TreatWarningsAsErrors` is on —
   the compiler and analyzers are the lint step.

## Design decisions (D1–D38)

| # | Decision |
|---|---|
| D1 | **One production project** `src/SonarQube.Mcp` (Exe) + one test project. Testability via `InternalsVisibleTo`. |
| D2 | Binary `sonarqube-mcp` (`AssemblyName`), `RootNamespace SonarQube.Mcp`. |
| D3 | **Bare `ServiceCollection`**, not `Host.CreateApplicationBuilder` — the SDK registers `McpServer` as a singleton; `provider.GetRequiredService<McpServer>().RunAsync()` (this is the SDK's own AOT test app shape). Drops config providers/metrics/lifetime from cold start. `PosixSignalRegistration` for SIGINT/SIGTERM. |
| D4 | **Hand-rolled retry `DelegatingHandler`** (~90 lines) — `Microsoft.Extensions.Http.Resilience` would pull in Polly (third-party) plus six more packages. Retries 429/408/5xx with exponential backoff, honours `Retry-After`, and resends only content the request can replay. |
| D5 | No `IHttpClientFactory` — one singleton `HttpClient` over a hand-built handler chain (auth, then retry, then the transport). |
| D6 | **`SonarToolJsonContext` goes first** in `TypeInfoResolverChain` (chain cleared, ours added, the SDK resolver second, then `MakeReadOnly()`), so JIT and AOT resolve identically. `SonarWireJsonContext` — the API's own shapes — is **never** chained into the MCP options: the wire vocabulary and the tool vocabulary are different languages and a shared resolver would let one leak into the other. |
| D7 | `JsonSerializerIsReflectionEnabledByDefault=false` in the server **and** the test csproj — a missing `[JsonSerializable]` then fails in `dotnet test`, not only after an AOT publish. |
| D8 | **Static tool methods**; `SonarApiClient` and `SonarQubeMcpOptions` as plain parameters 0 and 1 (DI-bound via `IServiceProviderIsService`, excluded from the schema); avoids per-call instance activation and is directly unit-testable. |
| D9 | No `RuntimeIdentifiers` in the csproj (would pull ILCompiler packs per RID on every restore). The RID list lives in the release matrix and in the csproj's `ToolPackageRuntimeIdentifiers`, which only shapes the tool packages (D17) and restores nothing per RID; `ToolPackageTests` keeps the two equal, and a RID reaches publish and pack via `-r`. |
| D10 | No `PublishSingleFile` (ignored under AOT). |
| D11 | **NUnit 5 on Microsoft.Testing.Platform, run by a hand-written `Test` target.** `global.json` sets `test.runner`, the test project sets `EnableNUnitRunner`, and `build/Build.cs`'s `Test` runs `dotnet test --project` after `Compile`: Fallout's stock `ITest` drives VSTest only (Fallout-build/Fallout#674), and MTP mode rejects both its positional project argument and its `--logger trx`. `FixtureLifeCycle(InstancePerTestCase)` keeps a fresh instance per test, and fixtures run one at a time, NUnit's default. No mocking or assertion libraries: NUnit's own constraint model, with every string check made ordinal (see *Testing*). |
| D12 | **Environment variables only, and `FromEnvironment` never throws.** One `SonarQubeMcpOptions` record, read once in `RunStdioAsync`; a malformed or out-of-range value falls back to the documented default and is reported through the logger (stderr) rather than by failing startup. A server that refuses to start leaves the MCP client with a dead process and no channel to complain on — stdout is the protocol. Each fallback is a `RejectedValue` on the options — the variable as read, under the plugin prefix too (D31), the value and what is used instead — which `RunStdioAsync` logs as one warning and `status` lists. A rejection echoes its value, so only a variable the server parses can be rejected: the token, like the organization and the default project, is a free string that is never validated, and a refused `SONARQUBE_URL` has its user-info masked. There is no config file, no `Microsoft.Extensions.Configuration` and no command-line configuration. |
| D13 | **A static user token, and nothing else.** No OAuth, no device flow, no token cache, therefore no `login`/`logout` and no `System.Security.Cryptography.ProtectedData` (the template's fourth package). The token is attached as `Authorization: Bearer` **per request** by `AuthenticationHandler` and never set on `DefaultRequestHeaders`, so a request the pipeline issues for its own reasons cannot carry the credential by default. A 401 is not retried: a static token that was rejected once will be rejected again. |
| D14 | **`SONARQUBE_URL` is allowlisted, not merely parsed**: `https` only, and the host must be `sonarcloud.io`, `www.sonarcloud.io` or `sonarqube.us`. Anything else falls back to the default (D12) and logs a warning. This is what keeps "Cloud only" a property of the binary rather than a sentence in a README. |
| D15 | **CLI modes on the same binary** (argv dispatch, hand-rolled parsing): `serve` (the default with no args), `status`, `version`, `help`. `Cli/` may use stdout; server mode never does. `status` is the whole support surface — it prints what the server would use and probes the credential. |
| D16 | **Redirects are not followed at all.** The transport sets `AllowAutoRedirect = false` and a 3xx becomes a `SonarApiException` naming the `Location`. No `api/` endpoint on Cloud is expected to redirect, and `SocketsHttpHandler` strips `Authorization` on every automatic redirect anyway — so a followed redirect would either be an anonymous request presented as an authenticated one, or a credential sent somewhere the allowlist never approved. Loud beats silent. |
| D17 | **NuGet is a second distribution channel for the same Native AOT binary.** Since 1.3.0 `mcp-sonarqube` is a set of RID-specific .NET tool packages: the pointer package (`dotnet pack`, carrying `PackageType=McpServer` and an embedded `.mcp/server.json`) names `mcp-sonarqube.<rid>` for each of the five release RIDs — each packed by its own `release.yml` leg with `dotnet pack -r <rid>` (`PackRuntime`), because Native AOT cannot cross-compile across operating systems, and handshake-tested from the binary inside the package — plus `mcp-sonarqube.any`, a framework-dependent fallback (`dotnet pack -r any -p:PublishAot=false`, handshake-tested through `dotnet sonarqube-mcp.dll`). `dnx mcp-sonarqube@{version}` resolves the pointer and fetches the package for the user's platform: measured on win-x64, `initialize` + `tools/list` through `dnx` dropped from 715 ms (1.2.0, framework-dependent) to 357 ms. The archives on GitHub Releases remain the fastest start, without `dnx`'s package resolution. The SDK types the RID packages `DotnetToolRidPackage` only, so `McpServer` stays on the pointer alone, which nuget.org requires (it refuses `McpServer` without `DotnetTool`). **The NuGet package id is the one name that is not `sonarqube-mcp`** — on 2026-08-22 two pushes of v1.0.0 were answered `Conflict` by nuget.org: first `sonarqube-mcp`, then `sonarcloud-mcp`, so SonarSource evidently holds **both** the `SonarQube*` and the `SonarCloud*` reserved id prefixes. The id therefore leads with `mcp-`, which is unreserved — many independent owners publish `mcp-*` packages. Only `<PackageId>`, `.mcp/server.json`'s `identifier` and its NuGet entry, the plugin's `dnx` argument and the prose that quotes them moved; `AssemblyName`, `ToolCommandName`, the MCP server `name`, the plugin and marketplace names, the archive names and the namespaces are all still `sonarqube-mcp`, so `dnx mcp-sonarqube` installs and runs a command called `sonarqube-mcp`. Do not "fix" the mismatch by renaming anything else, and do not retry a `Sonar*` id: the id a package is fetched by is not the name it runs under, and the reservations are not going away. It is pushed by **trusted publishing** — the workflow exchanges its GitHub OIDC token for an API key that lives minutes — so no NuGet API key exists in the repository or in GitHub secrets. The exchange is **C# inside the build** (`build/Build.Publish.cs`), not a marketplace action. It has its own generated workflow file, `.github/workflows/publish.yml`, triggered by `v*.*.*` tags only; that file is the only one the policy names, so its job **collects** the five RID packages from the same tag's `release.yml` run (`CollectRuntimePackages`, through the run's artifacts and `actions: read`) and pushes every RID package first and the pointer last, stopping at the first failure — a pointer that is live before its packages is an install that fails. The five RID ids were new in 1.3.0, so the policy must allow publishing new packages, not only new versions. Since 1.2.0 the package is also **listable in the MCP Registry** as `io.github.lahma/sonarqube-mcp`: `.mcp/server.json` follows the `2025-12-11` schema, names the NuGet registry by its only accepted base URL (`https://api.nuget.org/v3/index.json`), keeps `description` within the registry's 100 characters (`McpServerManifestTests` asserts all three), and the packed README carries the `mcp-name:` ownership marker the registry checks inside the published version. Since 1.3.0 `PublishMcpRegistry` publishes it from the same job: it waits until nuget.org serves that version's README through the `ReadmeUriTemplate/6.13.0` resource the registry reads, then exchanges a GitHub OIDC token (audience `https://registry.modelcontextprotocol.io`) at `/v0/auth/github-oidc` and posts `server.json` to `/v0/publish` — in C# inside the build, like the NuGet exchange. A registry version is immutable once published. |
| D18 | **Paging is `p`/`ps`, and there are no cursors.** SonarQube's paging is a pair of integers; there is nothing opaque to encode, so inventing a cursor would add an SSRF surface (a model-supplied URL to validate) for no benefit. `ToolDefaults.ResolvePaging` clamps `pageSize` to `SONARQUBE_MCP_MAX_PAGE_SIZE` silently and enforces the API's 10,000-result cap **before the request leaves the process**, turning `Can return only the first 10000 results` into an instruction to narrow the search. Every paginated result carries the same envelope: `page`, `pageSize`, `totalCount`, `hasMore`, `note?`. |
| D19 | **`organization` comes from `SONARQUBE_ORG` and is never a tool parameter.** One organization per server instance is the normal case; a model cannot discover an org key it was not told, and a wrong one is an opaque 400. Two organizations means two server entries in the client configuration, which is one line of JSON. `ToolDefaults.RequireOrganization` throws an `McpException` naming the variable and explaining that it is the `/organizations/{key}` segment of the URL. |
| D20 | **`projectKey` is optional everywhere, defaulted from `SONARQUBE_MCP_DEFAULT_PROJECT`.** An MCP server is configured per checkout in practice, and the Sonar project key is not guessable from the directory name — pinning it in the environment removes the single most common source of 404s. Neither set is an `McpException` naming the variable and pointing at `listProjects`. |
| D21 | **`component` accepts a path or a key.** `ToolDefaults.ResolveComponent` takes `src/Widget.cs`, `src\Widget.cs`, `./src/Widget.cs` or the full `proj:src/Widget.cs` and normalises to the key form; `ResolveComponentPath` does the inverse for `searchHotspots`, whose `files` parameter takes the project-relative path (C12). The model has file paths, never component keys, and the failure mode of getting it wrong is an empty result rather than an error. |
| D22 | **The MQR taxonomy is the only vocabulary at the tool boundary.** `issueStatuses` (`OPEN, CONFIRMED, FALSE_POSITIVE, ACCEPTED, FIXED`), `impactSeverities` (`INFO, LOW, MEDIUM, HIGH, BLOCKER`) and `impactSoftwareQualities` (`MAINTAINABILITY, RELIABILITY, SECURITY`). The legacy spellings a model reaches for — `MINOR`/`MAJOR`/`CRITICAL`, `BUG`/`CODE_SMELL`/`VULNERABILITY`, `REOPENED`/`RESOLVED`/`CLOSED` — are **rejected with the mapping in the message**, not silently translated. Translating would hide which vocabulary the caller is in; the API's own 400 lists the accepted values without saying which one means what was asked for. An issue comes back in the same vocabulary: `impacts`, and not the legacy `severity` and `type` SonarQube sends beside them (D35). |
| D23 | **Read-only mode is the absence of a registration.** `SONARQUBE_MCP_READ_ONLY` makes `McpServerSetup.ToolTypesFor` return three tool classes instead of four, so the five write tools never appear in `tools/list`. It is not a check inside a tool: a model must not be able to propose a call the server would then refuse. `SmokeTest`'s second leg is the end-to-end proof. |
| D24 | **Writes are `application/x-www-form-urlencoded` `ByteArrayContent`**, built by `Http/FormBody.cs` — deliberately not `FormUrlEncodedContent`. `RetryHandler.IsResendable` recognises `ByteArrayContent`, which is exactly what makes a write replayable after a 429. SonarQube rejects a JSON body and ignores query parameters on these endpoints, so this is also the only encoding that works. |
| D25 | **Measures are strings, absence is not zero, and ratings are letters.** Every measure value arrives as a string, including for `INT` and `PERCENT`; new-code numbers live in `periods[0].value` and never in `value`; a metric with no data is *silently omitted* from the response. `MeasureFormatting` therefore lifts `newCodeValue` out of the period, translates `*_rating` `"1.0"`–`"5.0"` to `A`–`E`, and diffs what was asked for against what came back into `missingMetrics`. A model reading an absent `coverage` as 0% instead of "not measured" draws the opposite conclusion from the truth. What new code *is* comes from the response's own top-level `periods`, reported as `newCodePeriod` (`mode`, `since`, `parameter`), and only a branch has one (C17): a pull request's new code is its diff against its target branch, and a branch with no period has no `new_*` measure at all, so when a `new_*` metric is asked for the result's `note` says which of the two applies rather than leaving the absence to `missingMetrics`. |
| D26 | **Rule and hotspot prose is HTML, converted by hand, and truncation is visible.** `getRule` reads `rules/search?rule_key=…&f=descriptionSections` (C1 — `rules/show` has no `f` on Cloud), and `HtmlToText` (~90 lines, no dependency) unescapes entities, fences `<pre><code>`, bullets `<li>`, breaks on `<p>`/`<h*>`/`<br>` and drops the rest. Sections are capped at `ToolDefaults.MaxRuleSectionChars` with a visible marker and a `truncated` flag on the result. Sections are returned in the order they were *asked for*, not the order the API listed them, and one key can appear more than once — a per-framework rule answers `how_to_fix` once per `context`, which is the only thing telling the copies apart. Each section carries the variant's `contextKey`, an issue carries the one that applies to it as `ruleContext` (C15), and `getRule`'s `context` argument keeps only that variant; a context the rule does not document filters nothing and the note names the ones it does. A response with no sections at all means the request went out without a credential (see *API gotchas*) and is reported as a `note`, not as an error. |

| D27 | **A key filter is scoped, so a single-entity read has to name its project.** SonarQube Cloud only honours `issues/search`'s `issues=` filter inside the scope named by `componentKeys`; supply a key and `pullRequest` and nothing else and the scope argument is *silently* dropped, the search runs against the main branch, and the answer is `200` with `total: 0` (C13). `getIssue` therefore takes an optional `projectKey`, defaulted from `SONARQUBE_MCP_DEFAULT_PROJECT`, and sends it as `componentKeys` whenever one resolves — harmless unscoped, load-bearing scoped. `ToolDefaults.ResolveScopedProject` refuses a scoped lookup it cannot name a project for **before the request is sent**, because the alternative is reporting a real issue as missing. Main-branch reads with no project configured keep working, because those genuinely do. |
| D28 | **Aggregation is its own tool, not a parameter.** `summarizeIssues` exists rather than a `facets` argument on `searchIssues` for two reasons: `searchIssues` already carries twenty parameters and every one of them is read on every call, and the two tools answer different questions — one returns issues and pages, the other returns whole-result counts and cannot page. Keeping them apart is also what lets `ToolSchemaTests` assert that `summarizeIssues` carries **none** of the paging envelope, which would otherwise invite a second request that returns identical counts. Its `matchingIssues` is deliberately not called `totalCount`: that name is the envelope's. |
| D29 | **`bulkUpdateIssues` exposes transition, assignment and comment, and nothing else.** `issues/bulk_change` also offers `set_severity` and `set_type`, which speak the legacy vocabulary D22 rejects at the tool boundary, and `add_tags`/`remove_tags`, which have no single-issue counterpart in this server — exposing tag writing only in the bulk tool would leave the surface asymmetric, and a model would reach for it to do things one issue at a time. The response is four counts naming no issue, so `ignored` and `failed` are reported as counts with a pointer to `getIssue` rather than attributed to keys this server cannot identify. |
| D30 | **`getAnalysisStatus` reports, and never waits.** It is one call that returns the queue and the last finished task; it does not poll, sleep or retry until an analysis completes. A tool that blocked for the length of a Compute Engine run would hold the client's request open for minutes with no progress channel and no way to cancel meaningfully, and the client is in a far better position to decide how long to wait and what to do meanwhile. It is annotated `ReadOnly`/`Idempotent` — which is a claim about *effects*, not about a stable answer; that its answer changes between calls is the entire point, and the description says so. `ce/activity` (401 anonymously, project-admin with a token) and `ce/activity_status` (403) are out of the budget. |

| D31 | **The plugin writes to `CLAUDE_PLUGIN_OPTION_*`, never to the plain variable names.** A Claude Code plugin manifest substitutes `${user_config.KEY}` with the option's value, and an option the user never filled in resolves to the **empty string** rather than being omitted — so mapping one onto `SONARQUBE_TOKEN` sets that variable to `""` in the child process and *shadows* whatever the user's environment already said. `SonarQubeMcpOptions` therefore reads `CLAUDE_PLUGIN_OPTION_<NAME>` first, treating blank as absent, and falls back to `<NAME>`: a filled-in option wins, a blank one changes nothing. Do not "simplify" the manifest back to the plain names — `PluginManifestTests` fails if you do, and the runtime symptom is a `404 Project doesn't exist` on a project key that was correct (issue #1). The prefix is Claude Code's own convention for the same values, so nothing new is invented. The block's one entry that is not a placeholder, `CLAUDE_PLUGIN_OPTION_SONARQUBE_MCP_SKILLS: "off"` (D34), takes the prefix too: a fixed value is never blank, so it cannot shadow anything, but under the prefix it is read first and so wins over the user's environment. `PluginManifestTests` names it as the only fixed setting and fails on any other literal, so no credential can become a value every install shares. |
| D32 | **The SDK and the target framework stay on the LTS line until a measured gain says otherwise.** `global.json` pins the .NET 10 SDK and `TargetFramework` is `net10.0`, through .NET 11 (STS, released 2026-11-10). Measured on 2026-11-18, `net11.0` made the AOT binary 1.9% larger and no faster; it ends support on the same day as .NET 10 (2028-11-14); it raises the platform floor (macOS 15, x86-64-v2); and it would stop the `dnx` package starting where only .NET 10 is installed, because a tool only ever rolls forward. ModelContextProtocol has no `net11.0` build either. The SDK stays too: the .NET 11 SDK would bring back the `NuGet.Frameworks` pin (*Package budget changes*, 2026-11-18) for a compiler and analyzers nothing here uses yet. Move at .NET 12 LTS, when RID-specific AOT tool packages take the `dnx` channel off the user's runtime, or when a .NET 11 feature is actually needed. |
| D33 | **A call's argument names must be the advertised ones, exactly, or the tool does not run.** The SDK binds arguments by exact name and ignores the rest, so a mis-cased required argument ended as its bare "An error occurred invoking 'getRule'." and a mis-cased optional one (`ProjectKey`, `PullRequest`) was dropped without a word, answering about the default project or the main branch — verified over stdio on ModelContextProtocol 2.2.0 and 2.4.0 alike. `ToolArgumentNames`, a call-tool filter registered in `McpServerSetup.AddServer`, checks every `tools/call` against the input schema `tools/list` published and answers a tool error (`isError`, so the model can retry) naming each unknown name with the one it most likely meant (the same name in another case, then the nearest within two edits, then the one name it is a prefix of), each required argument not passed, and the accepted names. A case-only mismatch is **refused, not bound**: the boundary keeps one spelling, and the refusal names it. |
| D34 | **The shipped skill is also served over MCP, by hand, and the plugin turns that off.** The server declares the `io.modelcontextprotocol/skills` extension (SEP-2640) and the `resources` capability, answers `skills/list` and `skills/get` with raw request handlers, and serves `skill://sonarqube-code-quality/SKILL.md` through the core SDK's `resources/list` and `resources/read` handlers (`ServedSkill`); an unknown skill or file is -32602. The file is `.claude/skills/sonarqube-code-quality/SKILL.md` itself, embedded from where it lives, so the repository still holds one copy and the binary serves the playbook written for its own tools. That reaches the users who install the server and nothing else — `dnx`, `claude mcp add`, an `.mcp.json`, VS Code: Claude Code loads MCP skills from v2.1.331, only over protocol 2026-07-28, and lists this one as `<server>:sonarqube-code-quality`; VS Code has them on by default since 1.147. `SONARQUBE_MCP_SKILLS=off` (or any false spelling `SONARQUBE_MCP_READ_ONLY` accepts; on by default, and an unrecognised value keeps it on, D12) registers none of it, so neither the extension nor `resources` is declared. The **Claude Code plugin sets it**, because the plugin installs the same file as a plugin skill and the client would otherwise list it twice — and keeps its own `skills` path, because MCP skills are not loaded by `claude -p`, the Agent SDK, Bedrock, Vertex or an API-key login, nor on a Team or Enterprise plan until an admin enables them. The switch is the plugin's one fixed setting rather than a prompt, `CLAUDE_PLUGIN_OPTION_SONARQUBE_MCP_SKILLS: "off"`, under the prefix like the rest of its `env` block; D31 says why a fixed value needs none of that protection and takes the prefix anyway. **Not through the SDK's Skills package**, which served it first: the package registers its files through the SDK's function-based resource binding, and that path alone costs the Native AOT binary 2.3 MB, linked for every user whether or not the skill is served, where the hand-written server costs a few tens of KB (*Package budget changes*, 2026-11-28). Hand-written means owning the answers, so the package stays in the tests and keeps them honest: `ServedSkillOracleTests` holds every 2026-07-28 answer to the one the package gave, recorded before the switch — the single difference is `resources: {}` instead of `{"listChanged": true}`, because the list is one file that never changes — and its client, `SkillVerifier` and frontmatter reader check the rest. The frontmatter reader handles exactly the forms the shipped file uses and refuses anything else, so an edit that needs real YAML fails every test that starts the server instead of serving something a host reads differently. The raw request handlers are experimental (`MCPEXP002`); the warning is suppressed around their one use, so any other experimental API still fails the build. `SmokeTest` drives the 2026-07-28 path against the AOT binary (*Testing*). |
| D35 | **Results and schemas are sized for the model that reads them.** Measured on 2026-11-28 against `quartznet_quartznet` and `apache_creadur-rat`, and every number below is the larger of a result's text block and its `structuredContent` serialised as a client shows it. *Escaping*: the tool serializer options set `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`. That is safe because the text block is JSON inside a JSON-RPC string that never reaches HTML or a script: the relaxed encoder still escapes `"`, `\` and control characters, and the protocol layer escapes the whole string again for the wire. It shortens the text block — `\u0026` in every URL, `\u2014` for a dash — by 1–3% on most results and 8.7% on `getHotspot`, which is what Codex, Cursor, Gemini CLI, VS Code and other clients hand their model. It gains nothing in Claude Code, which hands its model the decoded `structuredContent`. *Budget*: Claude Code writes a text result over 50,000 characters to a file and gives the model the path, and single-line JSON is unreadable there. So every read tool answers under 50,000, with margin, at its default arguments, and at its default ceiling (100 rows, 15 metrics, the 2,000-line window) either stays under it or declares `_meta["anthropic/maxResultSizeChars"]` (an `[McpMeta]` on the method) set to a bound `ResultBudget` computes: rows × one and a half times the largest live row, plus an envelope — never 500,000 by reflex. `searchIssues` declares 126,000 (100 issues measured 71,581), `listComponentMeasures` 96,000 (100 × 15 measured 54,607), `listPullRequests` 128,500 (it has no paging, so its size is the project's activity: 150 rows, about twice the 78 quartznet keeps, whose largest was 561) and `getFileCoverage` 165,000 (the largest a 2,000-line window can be; 1,111 real lines measured 7,288). *Shrink first*: rows lost what they restated. An issue drops `component` (the project key, a colon and its `file`, which every `component` argument takes as it is), a search row drops `project`, and both drop the legacy `severity` and `type` (D22). A `listComponents` or `listComponentMeasures` row drops `name` (its path's last segment) and `url`: an agent opens a file on disk, and `getComponentMeasures` and `getFileCoverage` still link one. A `listComponentMeasures` row maps metric keys to `values` and `newCodeValues` instead of a list of `{metric, value, bestValue}`, which cut a 100 × 15 page by another 45% once `name` and `url` were gone, with D25 intact. `getFileCoverage`'s `lines` keeps a line only for a hit or branch count, and never repeats `newLines` or `duplicatedLines`: a brand-new 2,000-line file read whole was 50,197 with the flags and is 41,526 without. *Descriptions*: a parameter several tools share takes one `ParameterDescriptions` constant that says only what that parameter needs, and the rule they share — what a project key is, that `branch` and `pullRequest` exclude each other — is `ServerInstructions`' alone. Input-schema descriptions went from 15,529 characters to 10,129 and `tools/list` from 60,582 to 54,816; the instructions stay at 2,303 of the 4,096 Claude Code reads. |
| D36 | **`waitForAnalysis` may wait, which `getAnalysisStatus` never does (D30), because the tasks extension removes D30's objection.** D30 refused to wait because a blocking call holds the client's request open for minutes, with no progress and no meaningful way to cancel. Through `ModelContextProtocol.Extensions.Tasks` (`io.modelcontextprotocol/tasks`, protocol 2026-07-28), a client that declares the extension gets the call back as a task at once, polls `tasks/get` itself — every 2 s (`ToolTasks.PollIntervalMs`, Claude Code's own default; a poll is answered from memory) — and ends it with `tasks/cancel`, which reaches the tool as its cancellation token; Claude Code keeps working meanwhile and takes the result up when it arrives. A task waits at most 30 minutes, the CI run before the scanner uploads plus the Compute Engine's 3–9 s, and is kept for an hour. Every other call stops waiting after 25 seconds — inside the 60 s request timeout MCP clients commonly apply — and answers inline with `done: false`, what it last saw, and the hint to call again; the bound is on the waiting, and a read SonarQube is slow to answer is bounded by `SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS` as everywhere else. **The tool is listed for every client**: Claude Code can keep a stdio server on the `initialize` handshake, which has no tasks, for up to 7 days, and a tool that appeared only with the extension would vanish without explanation; `tools/list` stays the same for every client, and the bounded wait still covers an analysis whose report is already in. `ToolTasks.SelectExecutionMode` makes `waitForAnalysis` the only task-capable tool — the SDK's default is every tool, and a one-round-trip tool as a task only costs the client a poll — and keeps a call D33 refuses synchronous too, so the refusal is the call's answer rather than a task's first poll. The tool learns it runs as a task from its request context: the extension runs a task on a context of its own, so a context other than the one the selector saw the call arrive on is a task, and every way that can be wrong only shortens the wait. The extension (2.4.0) records nothing when an `McpProtocolException` escapes a task's call, and the task stays `working` until its time-to-live — verified, the stub throwing one leaves it so for as long as the test waits — so **a tool throws `McpException`, through `ToolErrors`, and never `McpProtocolException`** — the only one in `src/` is `ServedSkill`'s, for `skills/get` and `resources/read`, which are never tasks. `ToolTasks.EndFailedTasks`, a call-tool filter, is the safety net behind that rule: inside a task it answers any exception but a cancellation with a tool error, and synchronously it changes nothing. A wrongly typed argument does not need it: the SDK's binding fails with an exception the extension records, and `WaitForAnalysisTests` pins that. No task carries a `statusMessage`, because `IMcpTaskStore` has no transition that sets one. The analysis is done when the scope's `commit.sha` starts with `commit` (a SHA or a prefix of at least 7 hex characters, refused before any request otherwise), no Compute Engine task for the scope is queued or running, and the scope's last finished task, while `ce/component` still shows it, did not fail; a failed or cancelled task ends the wait as `FAILED` only when it was seen queued during the wait or finished after it began, because an older failure can be an earlier push's. Polls run 10 s apart, then a quarter longer each time up to 15 s, on the injected `TimeProvider` and through the shared client, and a poll SonarQube does not answer — a timeout (C20), a server error or a `429` that outlasted the retries, the network — is one missed poll, while a refusal ends the wait with its error (D38). Once the analysis succeeded the gate is read the way `getQualityGateStatus` reads it. |
| D37 | **`getDuplications` exists because the line half of the answer already ships.** It was a v1.1 candidate, left out as a question asked about once a quarter, whose file-level answer `listComponentMeasures` already gives. But `getFileCoverage` reports a file's `duplicatedLines`, and a failing duplicated-lines condition on new code — a condition of the default gate — then leaves an agent knowing which lines are duplicated and not what they repeat, which is the one thing it needs to factor them out. `api/duplications/show` answers it with *Browse* alone, anonymously on a public project. **The join is done here, and none of SonarQube's indirection survives it** (C21): a block names its file by `_ref`, a key into `files`, so each duplication becomes `blocks`, the file read's own line ranges, every one of them (two or more when the file repeats itself), and `copies`, the same code in other files as `path`, `from` and `to`, with `project` only when it is not the file read's. `from` and `to` are `getFileCoverage`'s words for an inclusive range, and `to` is `from + size - 1`; `blocks` is SonarQube's own word, the one `duplicated_blocks` counts. No key, uuid or project name is returned, and a path is the key minus its project's prefix, because a Maven-style project key carries a colon and the endpoint's published example puts a bare class name in `name`. The file read is a `path` and a `url`, as in `getFileCoverage`. An empty list carries a `note` saying SonarQube reports no duplicated block, so it reads as a fact about the file; the same empty answer comes back for a directory, and the note says that too. **The tool has no argument that narrows it, so it declares no bound and lists less** (D35): at most 100 copies (`ResultBudget.DuplicationCopies`), shared evenly between the duplications, each counting the rest of its own in `moreCopies`, and only the duplications holding the file's first 500 blocks (`DuplicationBlocks`), the rest left out whole and counted in the note, which points at `duplicatedLines` for every line. A duplication is never thinned of the file's own blocks, because they are what an agent edits. Copies are what grow: on 2026-11-28 the 25 most duplicated files of the 40 largest `apache` projects reached about 283,000 characters uncapped; capped, the largest answers 24,115, a `quartznet` file 331 to 704, and the largest answer the caps allow is 38,742 (`ResultBudgetTests`). The seven of the 25 with more than 500 blocks are lookup tables, generated code and SQL test scripts. **A pull request's 404 is explained where every 404 is**, in `ToolErrors.NotFound`: a pull request's analysis keeps only the files it changed, so a measure, source or duplication read of any other file answers in the words of an unknown pull request. The message says so whenever the call read a file or directory under `pullRequest`, which `ToolCallContext.PullRequest` carries; a read of the project itself keeps the ordinary advice. |
| D38 | **A request made after the answer is in hand never discards that answer.** Three calls make one; every other tool sends a single request. `transitionIssue` re-reads the issue for the transitions legal from its new state when `do_transition`'s answer carries none, `setHotspotStatus` reads the hotspot back after `hotspots/change_status`'s `204`, and `waitForAnalysis` polls, then reads the gate. A failure of that second request used to fail the whole call: a transition SonarQube had applied, or a status it had recorded, came back as an error that invites the write again — a second transition fails as illegal from the new state, and a second status change appends its comment twice — and one unanswered poll that was not a timeout ended a wait of many minutes. `FollowUpFailure`, beside `ToolErrors`, draws the line in one place, with the shape and the names of bitbucket-mcp's D32. A **look** at something under way, a poll, absorbs only a failure to answer: a 5xx, a `408` or `429` that outlasted `RetryHandler`, a timeout (`ToolErrors.IsTimeout`, C20), the network (`HttpRequestException`, `IOException`). The look counts and is logged, the next one is made as scheduled and judged with what the wait last saw, and a wait that never read a look ends with the last such failure. Any other refusal — the `404` of a scope that is not there, a `401`, a `403` — is SonarQube's answer and ends the wait with its error. An **extra** beside the answer, the gate of a finished wait, absorbs every failure but `401` and `403`, which mean the credential is the problem and which `ToolErrors` explains: the outcome stays, `qualityGate` is absent and the note names `getQualityGateStatus`. A **read-back** after a write SonarQube performed absorbs every refusal, `401` and `403` included, because the write is the answer and a write that went through is never reported as failed; a token refused the read-back meets the refusal again, explained, in `getIssue` or `getHotspot`, which the note names. `availableTransitions` is then absent, not empty, and the note says the transition was applied; the hotspot comes back with the status and resolution that were requested and none of the fields only the read-back carries. Cancellation — the caller's token or `tasks/cancel` — is never absorbed, and neither is any failure once the caller has cancelled, a missing token (`AuthenticationRequiredException`) or a failure of the server itself. `ToolErrors` reads the same network rule, `FollowUpFailure.IsNetworkFailure`, for a network failure that does reach the caller: it names the host and the proxy variables rather than reporting an unexpected error. Both write results gained `note`, and `availableTransitions` may be absent; no parameter moved. |

Four tools that could plausibly exist do not, and the reasons are part of the design rather than an
oversight. They are **v1.1 candidates**, not rejections; a fifth, `getDuplications`, has since been
added (D37):

- **`searchRules`** — browsing the rule catalogue is not a coding-agent task. The *endpoint* is
  used, by `getRule`. A model that wants "all the rules about nullability" is better served by
  `searchIssues` with `tags` or `rules` against the code it actually has.
- **`getRawSource`** — the agent has the file on disk and reading it is free. The endpoint also
  needs the *See Source Code* permission and answers 404 rather than 403 without it, so the tool
  would spend a call to produce a confusing error. Leaving it out also keeps every response in the
  client JSON, with no plain-text path.
- **`listProjectAnalyses`** — `listBranches` already carries `analysisDate` and `getMeasuresHistory`
  already carries the trend. Only VERSION events are unique to it.
- **`getScmInfo`** — positional-array JSON (`[[line, author, date, revision], …]`) would need the
  codebase's only hand-written array converter, to answer a question `git blame` answers instantly
  and for free.

Other locked choices worth restating. Tool names are **camelCase verbNoun**
(`getQualityGateStatus`) via `[McpServerTool(Name = …)]`, with a sentence-case `Title`. All twenty-five
are `OpenWorld = true` and `UseStructuredContent = true`. `Destructive` defaults to **true** in the
SDK, so a non-destructive write must set it explicitly `false`, and a read tool must not set it at
all (`ReadOnly` already says it changes nothing, and `ToolInventoryTests` asserts the hint's
*absence*). Never call `WithToolsFromAssembly()` (IL2026) — one `WithTools<T>(jsonOptions)` per tool
class. There is exactly **one** `JsonConverter` in the codebase, `SonarDateTimeOffsetConverter`,
because SonarQube sends `2026-08-10T20:26:06+0000` and `System.Text.Json`'s reader wants `+HH:mm`.
And every result record carries a `url` that is **derived, not fetched**: SonarQube returns no web
link for an issue, hotspot, project or file, but all of them are composable from the base URL, so
`ComponentKeys` composes them once. The file rows of `listComponents` and `listComponentMeasures`
are the exception (D35): an agent opens a file on disk, so a link per row was 15–40% of those
results for something only `getComponentMeasures` and `getFileCoverage`, which name one file, need.

## Tool table

The design's tool inventory, in full. `ToolInventoryTests` asserts this set of names and every one
of these four flags against what an MCP client actually receives, `Build.cs`'s `ExpectedToolNames`
asserts the names again over a real `tools/list` in `SmokeTest`, and `AgentSkillTests` asserts that
the shipped skill names them too.

`Destructive` is blank on the twenty read tools deliberately: `ReadOnly` already says they change
nothing, so the SDK omits the hint and the test asserts its *absence*. On a write tool it is never
blank — the SDK's default is `true`, so a non-destructive write that stays silent tells clients to
prompt before every comment.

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

Five of those rows are judgement calls rather than readings of the API. The same arguments are in
`IssueWriteTools`' class-level `<remarks>`, where they are read by whoever changes the annotations:

- **`transitionIssue` is not destructive.** Every transition it exposes is reversible — `reopen`
  undoes `resolve`, `falsepositive`, `wontfix` and `accept`; `unconfirm` undoes `confirm` — nothing
  is deleted, and SonarQube records each change in the issue's changelog with the actor and the
  timestamp, so it is both undoable and auditable. The real objection is that marking an issue
  false-positive removes it from the organization's counts and can flip a quality gate; that is
  *shared-state visibility*, which is what `openWorldHint` already says, not the destructive update
  `destructiveHint` means. And a confirmation prompt in front of every `confirm` teaches a user to
  click through the prompts that matter. The description states plainly that the change is immediate
  and visible to the whole organization.
- **`transitionIssue` is not idempotent.** The caller names a *transition*, not an end state, and
  SonarQube rejects a transition that is not legal from the issue's current state. That rejection is
  information — it almost always means the issue is not in the state the model believed — so it is
  surfaced rather than swallowed. To make the failure recoverable rather than merely honest, the
  tool returns `availableTransitions` from the resulting state (re-reading the issue when the
  operation response did not carry them), and the 400 handler appends the pointer to `getIssue`.
- **`setHotspotStatus` is idempotent.** `hotspots/change_status` takes a target `status` plus
  `resolution` pair rather than a transition, so re-applying the same pair is a no-op. Note the one
  asymmetry, which the description states: a `comment` argument is appended *every* time, including
  on a no-op. **Verified 2026-08-22 with a user token**: `REVIEWED`/`SAFE` applied twice in a row
  answered `204` both times, and the hotspot's changelog gained an entry for the first call only —
  so the no-op is a no-op in the record as well as in the response.
- **`assignIssue` is idempotent and `addIssueComment` is not.** Assigning the same person twice
  changes nothing; commenting twice makes two comments. Which is why the comment tool's description
  says never to retry a call whose outcome is unknown without reading the issue first.
- **`bulkUpdateIssues` is not idempotent, for both of the above reasons at once.** It names a
  transition rather than an end state, and its optional `comment` is appended to every key on every
  call — including the keys the transition was ignored for. It is non-destructive on exactly
  `transitionIssue`'s argument, since it is the same transitions applied to more issues.

## Adding a tool

A new tool has to be added in **six** places, or the build fails — seven for a write tool. The
count was five until 1.1.0; `ToolSchemaTests` was always a place a tool had to be listed, but
nothing checked that it had been, so a new tool silently had no frozen schema.
`EveryToolHasARowInTheFrozenSchemaTable` closes that, and the list below is now the whole set:

1. The *Tool table* above.
2. `ToolInventoryTests.ExpectedToolNames`, plus its annotation tables (title, and the read or write
   `[TestCase]` table).
3. `ToolSchemaTests`' `InputSchemaExposesExactlyTheModelSuppliedArguments` table — the frozen
   parameter list, in declaration order — and either the paginated or the unpaginated paging
   table. A tool in neither paging table is not a failure, but it should be in one of them.
4. `Build.cs`'s `ExpectedToolNames`, which `SmokeTest` checks against a live `tools/list`.
5. `.claude/skills/sonarqube-code-quality/SKILL.md`, in backticks, inside a playbook —
   `AgentSkillTests` fails on a tool the skill never mentions as well as on a name no tool answers
   to.
6. `README.md`'s tool table. Nothing enforces this one; it is the surface a human reads.
7. For a **write** tool only: `Build.cs`'s `WriteToolNames`, which is what the read-only leg of
   `SmokeTest` asserts the absence of. A write tool missing from that array is a write tool the
   read-only mode is never proven to remove.

A read tool whose result can pass 50,000 characters at its default ceiling also declares a bound
(D35): a constant in `ResultBudget`, the `[McpMeta]` on the method, and a row in
`ResultBudgetTests`' `Declared` table, which fails on a declaration it does not list. A parameter
another tool already has takes that tool's `ParameterDescriptions` constant unless it means
something else there.

A new API *action* additionally needs a row per parameter in `ApiParameterContractTests`'
`SonarApiParameters.Table` **and** a call in `DriveEveryEndpointAsync` with every optional argument
supplied — the table is asserted in both directions, so a row nothing sends fails just as loudly as
a parameter no row covers. A new fixture needs a mapping in
`EveryEmbeddedFixtureDeserialisesThroughTheSourceGeneratedContext` and a row in
`Fixtures/MANIFEST.md`.

## API gotchas

Recorded because each one cost a probe to find, and most of them fail *silently*. The `C` numbers
are the live-verification corrections from the design document; they are cited from the code and
from the fixture manifest.

**Shapes that are not what the catalogue says**

- **C1 — `api/rules/show` has no `f` parameter on Cloud.** Rule descriptions come from
  `rules/search?rule_key=…&f=descriptionSections`, which does declare it.
- **C5 — `api/webservices/list` is incomplete.** `hotspots/search` accepts `branch` and
  `pullRequest`, and `components/search` accepts `qualifiers`, though none of the three is listed.
  Verified by call, not by inference.
- **C11 — `api/sources/lines` is absent from the catalogue entirely**, with and without
  `include_internals=true`, yet answers 200. This is a missing *action*, not a missing parameter, so
  a drift test that looks the action up first throws rather than fails. The drift test is therefore
  a **subset** assertion with an explicit `UndocumentedButVerified` list, never an equality.
- **C13 — the `issues=` key filter is only honoured inside `componentKeys`** (verified 2026-09-09).
  `issues/search?issues=KEY&pullRequest=N` answers `200` with `total: 0`; adding
  `componentKeys=<project>` to the identical request answers with the issue. Without a component
  scope the `pullRequest` (and, by the same mechanism, `branch`) argument is dropped and the search
  falls back to the main branch, where a pull-request issue does not exist. There is no error and no
  field saying so, which makes it indistinguishable from a key that was never valid. This is why
  `getIssue` takes a `projectKey` (D27) and why `searchIssues` was never affected — it always sends
  `componentKeys`. Measured against `quartznet_quartznet` pull request 3735, key
  `AaCDWeEWg4L35vfD5PUF`.
- **C7 — `assignee` means two different things.** `issues/search` returns a **login**
  (`ada@github`); `hotspots/search` returns an internal **UUID**; `hotspots/show` returns a login
  again. Per-endpoint, not per-entity — which is why the result records name them differently
  (`assignee` versus `assigneeId`) and the two hotspot shapes do not share a mapper.
- **C8 — `hotspots/show` spells its comments array `comment`, singular.** The obvious plural
  deserialises to `null` with no error, which is the worst failure mode available.
- **`hotspots/show` returns `component` and `project` as objects**, where `hotspots/search` returns
  them as strings. Two DTOs, two fixtures.
- **C12 — `hotspots/search`'s `files` takes the project-relative path**, not the component key.
  `files=proj:src/App/appsettings.json` matches nothing; `files=src/App/appsettings.json` matches.
  No error either way — an empty result. `ToolDefaults.ResolveComponentPath` is what makes the one
  tool that sends a path safe to call with either spelling.
- **`ComponentDto` needs both `id` and `uuid`.** Same value, two names: the measures endpoints send
  `id`, everything else sends `uuid`.
- **C14 — `api/qualitygates/project_status` is deprecated** (since 16 September 2025, with no v2
  successor), so `getQualityGateStatus` reads `measures/component` with
  `metricKeys=alert_status,quality_gate_details` instead. The verdict is the `alert_status` value; the
  conditions are **JSON inside `quality_gate_details`'s string value**, with field names of their own
  (`metric`, `op`, `period`, `error`, `actual`, `level`). An ungated scope has neither measure, and
  that absence is NONE. Compared on 2026-11-18 against `project_status` for `quartznet_quartznet`
  pull request 4358 (four identical conditions) and its ungated main branch (`NONE` versus no
  measures).
- **C15 — `ruleDescriptionContextKey` is an opt-in field.** It is one of `issues/search`'s
  `additionalFields` values, and without it no issue carries the key, framework-specific rule or
  not: 0 of 20 `javasecurity` issues in the `apache` organization did, against 16 of 20 with it
  (verified 2026-11-18). `searchIssues` and `getIssue` ask for it.
- **C18 — `rules/search` deprecated a rule's own `severity` and `type` on 21 August 2026**, in
  favour of `impacts` (its `webservices/list` changelog), together with the `severities`, `types`
  and `active_severities` parameters, which this server never sends. `type` still arrives when `f`
  does not ask for it; `getRule` reports `impacts` and neither legacy field, which are D22's
  rejected vocabulary anyway.
- **Security hotspots are deprecated** (16 June 2026: "replaced by security issues (software
  quality) and vulnerabilities (type)"). SonarQube Cloud migrates them into issues tagged
  `former-hotspot`, mapping TO_REVIEW to open, ACKNOWLEDGED to confirmed, FIXED to fixed and SAFE to
  accepted — and **one project can hold both forms at once**. On 2026-11-28 the `apache` organization
  had 470 `former-hotspot` issues (288 open, 117 false positive, 55 fixed, 10 accepted) while the same
  projects still answered `hotspots/search`: `apache_fineract` with 24 hotspots beside 36 migrated
  issues, `apache_hop` with 7 beside 16; `quartznet_quartznet` still had five `TO_REVIEW` hotspots
  and no `former-hotspot` issue. A security sweep therefore reads both forms, which the
  `searchHotspots` description, `ServerInstructions` and the skill say, and an empty
  `searchHotspots` result carries a note rather than reading as "no security findings". The
  endpoints are dropped 180 days after `hotspots/*` starts answering with nothing — not before
  13 December 2026, and probably later (Sonar Community, "Moving Security Hotspots to Security
  Issues", PM replies of 3 April and 6 July 2026) — and the three hotspot tools stay until then.
- **C19 — a main-branch Compute Engine task names its branch.** `ce/component` sent `branch: "main"`
  with `branchType: "LONG"` for `quartznet_quartznet`'s main-branch analysis and `branch: "master"`
  for `apache_creadur-rat`'s (verified 2026-11-28), while the endpoint's published response example
  carries neither field. `waitForAnalysis` therefore takes the main branch's name from
  `project_branches/list` and counts a task with that name, or with no scope at all, as the main
  branch's; `getAnalysisStatus`'s note calls such a task "branch main".
- **An issue reports its own scope**: `issues/search` puts `branch` or `pullRequest` on each issue of
  a non-main scope. `transitionIssue` re-reads an issue through that scope when `do_transition`'s
  response carries no transitions, because the key alone falls into C13.
- **C21 — `duplications/show` names a block's file by reference, and a pull request holds only the
  files it changed.** Each `duplications[].blocks[]` is `{from, size, _ref}`, covering `from` to
  `from + size - 1`, and `_ref` is a key into the response's `files` object, whose entry carries the
  file's `key`, its `project` and, on Cloud, its project-relative path as `name`. The endpoint's
  published response example differs twice: a bare class name in `name`, and groups that span
  projects, which none of the 32 files read on 2026-11-28 had. The file read is one of the entries,
  and one group can hold two or three of its blocks. A directory or a project answers `200` with
  `{"duplications":[],"files":{}}`, exactly as a file with no duplication does. Ten of the 25 most
  duplicated `apache` files had exactly 100 groups and none had more, which looks like a cap, yet
  each file's blocks in the answer added up to its `duplicated_blocks` measure every time, so the
  answer and the measures describe the same set. Under `pullRequest`, a file the pull request changed
  answers with its groups, and a partner it did not change comes back with `key`, `name` and
  `pullRequest` and **no `project`**. A file it did not change at all is a **404**,
  `Component '…' of pull request '…' not found`, in the same words as for a pull request that does not
  exist, and `measures/component`, `measures/component_tree`, `measures/search_history` and
  `sources/lines` answer the same; `issues/search` and `hotspots/search` answer such a file with an
  empty `200` (all verified 2026-11-28 against `quartznet_quartznet` pull requests 4445 and 4435).
  The catalogue's `uuid` parameter, exclusive with `key`, is deprecated and never sent.

**Values and parameters**

- **C6 — `metrics/search` rejects `f=type`.** The accepted `f` values are
  `name, description, domain, direction, qualitative, hidden, decimalScale`; asking for `type` is a
  400. Omitting `f` altogether returns every field including `type` and `direction`, so `listMetrics`
  sends **no `f` at all**.
- **`measures/component_tree` caps `metricKeys` at 15** (its own `maxValuesAllowed`), while
  `measures/component` is asked for at most 25 by us. Exceeding it is a 400 that reads like a value
  error.
- **`measures/search_history`'s parameter is `metrics`, not `metricKeys`**, and its `total` counts
  **analyses**, not measures.
- **`additionalFields` on measures is `[metrics, periods]`** — `period`, singular, is a 400.
- **A metric with no data is silently omitted** from the response. Absent is not zero. This is what
  `missingMetrics` exists for.
- **`metricSortFilter=withMeasuresOnly` can empty the entire page, and an empty page is a fact about
  the sort metric alone.** Ranking `measures/component_tree` by a metric the scope does not measure
  answers `total: 0` with no components and no field saying why — `baseComponent.measures` is `[]`
  on a successful ranking too. The requested-versus-returned diff then names *every* requested metric
  as missing, including ones the project measures in the hundreds of thousands: verified 2026-08-22,
  ranking `quartznet_quartznet` by `coverage` reported `missingMetrics: ["coverage","ncloc"]` while
  its `ncloc` is 120,338. `ResultMapper.TreeMeasures` therefore takes the resolved sort metric and,
  on an empty ranked page, reports that metric alone plus a note that names `getComponentMeasures`.
- **`asc=false` means largest-first, which is the worst end only where more is worse.** For
  `uncovered_lines`, `complexity`, `ncloc` and `duplicated_lines_density` the default direction gives
  the worst files; for `coverage` and every other higher-is-better metric it gives the best ones —
  live, the default coverage ranking returned five files at 100%. `listComponentMeasures`' tool
  description and its `ascending` parameter therefore state the *rule* rather than asserting that the
  default is "worst first".
- **New-code values live in `periods[].value`**, never in `value`. A tool that reads `value` reports
  the overall number as if it were the new-code number.
- **C17 — what new code is comes only from `additionalFields=periods`, and only on a branch.**
  `measures/component` and `measures/component_tree` put a top-level
  `periods: [{index: 1, mode, date, parameter}]` beside the measures on a branch that has a period
  (`apache_creadur-rat`: `previous_version` from 2026-11-14, parameter `1.0.0-SNAPSHOT`; `mode` is
  lower case on the wire). A pull request's response carries none, because its new code is its diff
  against the target branch, and `quartznet_quartznet`'s main branch carries none **and no `new_*`
  measure at all**. Nothing else on Cloud says how new code is defined: `new_code_periods/show` and
  `new_code_periods/list` answer `404 Unknown url`, and `settings/values?keys=sonar.leak.period`
  answers `{"settings":[]}` anonymously, with or without `component` (all verified 2026-11-28). Do
  not probe them again.
- **Measure values are always strings**, including for `INT` and `PERCENT`, and `*_rating` `"1.0"`
  means **A**.
- **`p * ps > 10000` is a 400 and `ps > 500` is a 400.** Both are enforced client-side (D18); the
  first is turned into an instruction to narrow the search.
- **`hotspots/change_status` rejects `ACKNOWLEDGED` on Cloud** (C2): `FIXED` and `SAFE` only. The
  search endpoint's `resolution` has the same two values, for a different reason, so the two
  validators are separate.
- **`FALSE-POSITIVE` (hyphen) is the legacy resolution while `FALSE_POSITIVE` (underscore) is the
  issue status.** Only the underscore form is exposed; the rejection message must not confuse them.
- **`branch` and `pullRequest` are mutually exclusive everywhere**, and `createdAfter` and
  `createdInLast` are mutually exclusive with each other. `pullRequest` is the SCM number as a
  string.
- **`api/projects/search` needs organization-admin rights.** `components/search` is the
  list-projects endpoint, and it works anonymously on a public organization.
- **`api/ce/component` answers anonymously; its neighbours do not.** It needs only *Browse*, while
  `ce/activity` is `401` without a token and needs project-administer rights with one, and
  `ce/activity_status` is `403` (all verified 2026-09-09). `ce/task`, which is where a scanner
  warning's *text* lives, needs *Execute Analysis*, so `getAnalysisStatus` reports `warningCount`
  and points at the CI log rather than expanding it. The endpoint takes **no `branch` or
  `pullRequest`**: each task in `queue` and `current` reports its own scope.
- **`ce/component` spells the finish time `executedAt`, its own published response example says
  `finishedAt`.** Cloud sends the former (verified live); both are deserialised and the mapper takes
  whichever arrived, because dropping the only field that says the analysis is over would make a
  finished analysis look like a running one.
- **A facet is computed with its own filter removed.** `issues/search` narrowed to
  `impactSeverities=BLOCKER` returned `total: 80` alongside an `impactSeverities` facet reporting
  MEDIUM in the thousands — the project-wide number — while the `issueStatuses` facet in the *same*
  response summed to exactly 80 (verified 2026-09-09). This is deliberate on SonarQube's part, so
  the UI can offer "what if I changed this one filter", and it is a trap in an API client:
  `summarizeIssues` states it in the tool description and repeats it in every result's `note`.
- **The facet is spelled `fileUuids`, not `files`**, and `files` is a `400` that helpfully lists the
  vocabulary. Its values are component **UUIDs**, resolvable to paths through the same response's
  `components` sidecar, which carries every one of them. The author facet is the singular `author`
  while the assignee facet is the plural `assignees`, and the latter buckets unassigned issues under
  the **empty string**. Every facet caps at **100 values** with no marker of its own, and
  `facetMode=effort` returns remediation minutes in a field still called `count`.
- **`api/issues/changelog` is not scope-sensitive**, unlike `issues/search`: the key alone resolves a
  pull-request issue's history. But it is subject to the same anonymous-access restriction as rule
  descriptions — an anonymous request for an issue that is demonstrably `RESOLVED`/`WONTFIX` answers
  `200` with `{"changelog":[]}` rather than refusing (verified 2026-09-09). Emptiness is therefore
  reported with a note, never as "nothing ever happened".
- **`api/issues/bulk_change` answers with four counts and names no issue** (`total`, `success`,
  `ignored`, `failures`). A transition that is not legal from an issue's current state lands in
  `ignored` and does **not** fail the call — so a bulk change that did nothing at all is still a
  `200`. It caps `issues` at 500.
- **C16 — `author` is repeated, never comma-joined**, unlike every other list this server sends
  (`SonarRequestBuilder.QueryEach` versus `QueryList`). Its catalogue entry says "the parameter must be
  called once for each value", and the comma form is read as **one literal author**: two authors with
  44 and 2 issues answered 46 repeated and 0 comma-joined (verified 2026-11-18). An anonymous request
  is not told authors — the `author` facet comes back empty and issues carry no `author` — but the
  filter still applies.
- **`fixableByAgent` is undocumented, and only `true` filters.** The catalogue's changelog says it was
  added (20 April 2026) and its parameter list omits it, a C5 case; probed, `true` kept 796 of 5,258
  issues and `false` kept all of them. The tools send it only for `true`.
- **Rating keys come in two shapes.** `*_rating`, and the dependency-risk ratings' `sca_rating_*` and
  `new_sca_rating_*`. A bare `_rating_` infix would also catch `effort_to_reach_maintainability_rating_a`,
  which is a work duration; `MeasureFormatting.IsRating` matches exactly the RATING metrics of the
  2026-11-18 catalogue.
- **`facetMode` is deprecated** (since 7.9) yet still honoured; `summarizeIssues` sends it for
  `countBy=effort`, and is the first thing to look at if effort counts stop arriving.

**Errors and transport**

- **A private project is a 404, not a 403, to an anonymous caller**, and `components/search`
  answers such a caller with an empty list rather than an error. The two failures corroborate each
  other into the wrong conclusion — "the project key is wrong" — which is why `ToolErrors.NotFound`
  and `ResultMapper.Projects` both name a missing token when there is none. Neither is cosmetic: it
  is the only signal that separates "cannot see it" from "does not exist".
- **C3 — a 401 from a bad token has an empty body** (`Content-Length: 0`), while a 401 from no
  token at all carries the `{"errors":[{"msg":…}]}` envelope. Never dereference the envelope
  unconditionally; the error composer must produce a useful message from nothing.
- **C4 — `api/authentication/validate` answers `{"valid":true}` anonymously.** It is a token
  *rejection* probe, not a token *presence* probe, so `status` does not call it when no token is
  set, and additionally reads one project when an organization is configured — which is the only way
  to tell a bad token (401) from a bad organization (400/404) in one command.
- **`api/sources/*` answers 404, not 403, for a permission problem**, and additionally requires
  *See Source Code*. So a 404 there means either "wrong component key" or "the file is there and
  this token cannot read it", and the error message says both.
- **`hotspots/change_status` answers 204 with no body.** Nothing to deserialise;
  `setHotspotStatus` re-reads through `hotspots/show` and reports what SonarQube stored.
- **C20 — a request timeout arrives as a cancellation.** `HttpClient.Timeout` fires as a
  `TaskCanceledException` — on .NET 10 stamped with a cancelled token of the client's own — around a
  `TimeoutException`, and `SonarApiClient`'s request deadline (`SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS`,
  default 100, C22) is rethrown in the same shape, so a funnel that rethrows every cancellation tells
  the caller it cancelled a call it was still waiting on. `ToolErrors.IsTimeout` is the one rule — a `TimeoutException` inside, and the caller's token not
  cancelled — that `ToolErrors.ExecuteAsync` turns into the timeout error, and that `FollowUpFailure`
  counts among the failures to answer a follow-up request survives (D38), such as one missed poll of
  `waitForAnalysis`.
- **C22 — `HttpClient.Timeout` stops counting at the headers.** `SonarApiClient` sends with
  `HttpCompletionOption.ResponseHeadersRead`, so a large page streams into the deserialiser, and under
  it `HttpClient`'s clock stops once the headers arrive (`HttpClient.SendAsync`, dotnet/runtime
  release/10.0). The body was then read under the caller's token alone, so a connection that stalled
  part way through an answer held the call for as long as it stayed open: a synchronous call until the
  client gave up, a task-mode `waitForAnalysis` poll until the task's time-to-live. Verified
  2026-11-28: under a 1 s timeout a body stalled after its first bytes was still being read 20 s later.
  `HttpClient.Timeout` is therefore off, and `SonarApiClient.ExchangeAsync` bounds each request with
  one linked `CancellationTokenSource` armed for `SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS`, over the send
  and every read of the body — the deserialiser's of a success, the error snippet's of a failure. It
  spans every `RetryHandler` attempt and backoff, as `HttpClient.Timeout` did, because the handler
  runs inside the send and never reads a body; a deadline per attempt would multiply the longest call
  by four and make the timeout error's "did not answer within" untrue. A deadline that runs out is
  rethrown in C20's shape, so `ToolErrors.IsTimeout` and `FollowUpFailure` (one missed poll) read it
  unchanged, and the caller's own cancellation passes through as it is, even when it raced the
  deadline.
- **429 carries no rate-limit headers and SonarQube Cloud publishes no limits.** Back off blind and
  say so — the error quotes `Retry-After` when there is one and otherwise says to wait about a
  minute and cut the request rate.
- **POST bodies must be form-urlencoded** (D24) — not JSON, not query parameters.
- **Timestamps come back as `+0000`.** One converter, applied by attribute (D26's neighbour in
  *Other locked choices*).
- **`projectStatus.status = "NONE"` with empty conditions is normal**, not an error: it is what an
  unanalysed or ungated scope looks like, and the result carries a `note` saying so.
- **C9 — the `components/tree` `q`-versus-`strategy` trap does not reproduce under the default
  strategy.** A filename query with no `strategy` returned ten matches, not zero. The `scope`
  parameter is kept because it bundles `strategy` and `qualifiers` into one comprehensible choice,
  **not** because of that trap — do not repeat the claim in a tool description without re-verifying
  it. It may still hold for `strategy=children`.
- **`getRule` returns no sections to an anonymous request, and sections to any authenticated one.**
  Verified 2026-08-22: the *same* request — `rules/search?organization=quartznet&rule_key=…&f=…`,
  byte for byte — answers with no `descriptionSections` and `requiredEntitlements: []` without a
  credential, and with the sections present when an ordinary user token is attached. It is an
  anonymous-access restriction, not a parameter error and not a paid entitlement; the two captures
  (`rules-search-rule-key.json` and `rules-search-with-sections.json`) are the same rule and differ
  only by the header. A tokenless server therefore still degrades to `sections: []` plus a `note`,
  which is what that path is for.

## Agent skill

`.claude/skills/sonarqube-code-quality/SKILL.md` is an [Agent Skill](https://agentskills.io)
shipped with the repository. It is the **only** copy — there is no second one under `.agents/`, and
none inside a plugin directory either. Everything that installs it installs *that* file:

- **Claude Code, in a checkout**: loaded as a project skill, because `.claude/skills/` is where
  project skills live. Nothing to install.
- **Claude Code, anywhere else**: the repository is its own plugin marketplace (below), and the
  plugin's `skills` path points back at the same file.
- **Every other tool**: `npx skills add lahma/sonarqube-mcp` and `gh skill install` both scan
  `.claude/skills/` in the source repository and write to whatever location the target agent uses,
  so no second location is needed here for Codex, Gemini CLI, Cursor or Copilot to install it.
- **Any client that loads MCP skills, from the server itself** (D34): the project file embeds that
  same file into the binary — linked, not copied — and the server serves it through the Skills
  extension at `skill://sonarqube-code-quality/SKILL.md`. This is what reaches a user who installed
  only the server, with `dnx` or `claude mcp add`. The plugin turns it off with
  `SONARQUBE_MCP_SKILLS=off`, because the plugin installs the file as a plugin skill already, and
  the client would list one skill twice.

### The plugin and its marketplace

`.claude-plugin/marketplace.json` lists exactly one plugin whose `source` is `"./"` — the
repository root. That is the load-bearing choice: **an installed plugin cannot reference files
outside its own root**, so any narrower source would have forced a second copy of `SKILL.md` or a
symlink (which a Windows checkout without `core.symlinks` silently turns into a text file). With
the root as the source, `.claude-plugin/plugin.json` names
`./.claude/skills/sonarqube-code-quality` directly.

The same manifest bundles the MCP server (`dnx mcp-sonarqube@{version} --yes` — the NuGet id, D17,
not the plugin's own name), so one `/plugin install` delivers the skill and the server together. Two
things about it are deliberate:

- **The `dnx` pin is explicit, never floating.** Claude Code keys plugin updates off the plugin
  `version`; a floating package id would let the server change under a user whose plugin version
  never moved, pairing one release's skill with another release's tool surface.
  `PluginManifestTests` asserts the pin, the plugin `version` and `CHANGELOG.md` are the same
  string, so releasing means bumping the changelog and nothing else. The id half of the pin is read
  out of `.mcp/server.json`, which `McpServerManifestTests` in turn pins to `<PackageId>`, so the
  package id is written down once and every assertion follows it.
- **The credential surface is derived, not restated.** `userConfig` declares one prompt per
  environment variable in `.mcp/server.json`, and the `env` block wires each one through
  `${user_config.…}`. The test asserts the two agree, including that a variable marked `isSecret`
  is marked `sensitive` — an unmarked secret is written to `settings.json` in the clear, and a
  mistyped placeholder is passed to the server as a literal credential rather than failing.

Validate both manifests with the official CLI, which is non-interactive:

```powershell
claude plugin validate .                   # the marketplace manifest
claude plugin marketplace add .            # resolves it; remove afterwards
```

Expect exactly two warnings, which is why `--strict` (warnings as errors) is not the check: the
validator notes that `CLAUDE.md` at the plugin root is not loaded as plugin context — it is the
repository's own agent guidance, there because the plugin root *is* the repository root — and that
the plugin has no listing icon. Anything beyond those two is a real finding.

### The budget of attention

Three surfaces teach this server, and they are paid for at three different rates. That is the whole
reason there are three of them:

- **`ServerInstructions`** is read by every session that attaches the server, whether or not any
  Sonar work happens. It stays at about ten lines, and it holds only what a client needs *before*
  the first call: what a project key is, that `branch` and `pullRequest` are exclusive, that absent
  is not zero, that ratings are letters, that the writes are immediate.
- **The skill's body** is paid only by a session that actually starts SonarQube work; its
  always-loaded part is the frontmatter `description` alone. So it holds the multi-call *order*, the
  recovery moves and the when-not-to-call rules — none of which a schema can carry, because each
  schema sees one tool.
- **Parameter descriptions** are paid with each tool's definition, once for every tool that has the
  parameter, and are read by the model while it fills that parameter in. Anything that is only true
  of one argument belongs there and nowhere else; what is true of a shared parameter on every tool
  is said once in `ServerInstructions` instead (D35).

Guidance in the wrong place is not merely untidy: it is either context spent in every session that
never needed it, or advice that arrives after the mistake. The skill must not restate the schemas or
the README — the schemas arrive with every session anyway, and the README is for humans.

`AgentSkillTests` is what stops the skill drifting — see *Testing*.

## Package budget

Complete, as of the initial implementation. Versions are centrally pinned in
`Directory.Packages.props`, with transitive pinning on.

- `src/SonarQube.Mcp`: `ModelContextProtocol` (pinned **exactly** `[2.4.0]`, because the AOT and
  serializer contract this server depends on — resolver chaining, schema generation, annotation
  defaults — is verified against that one version and a floating range would move it under a
  release), `ModelContextProtocol.Extensions.Tasks` (pinned **exactly** `[2.4.0]` too, because its
  only dependency is `ModelContextProtocol [2.4.0]` and the two move together; D36),
  `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging.Console`.
  `System.Security.Cryptography.ProtectedData`, the template's fourth, is deliberately absent,
  because a static token read from the environment (D13) means there is no token cache, and no token
  cache means nothing to encrypt at rest.
- `tests/`: `NUnit` and `NUnit3TestAdapter`, whose Microsoft.Testing.Platform runner brings the
  platform packages in transitively, and `ModelContextProtocol.Extensions.Skills` (pinned exactly
  `[2.4.0]` with the SDK), whose client and `SkillVerifier` check the skill the server serves by
  hand (D34). No mocking or assertion libraries — use the hand-rolled `StubHttpMessageHandler`.
- `build/`: `Fallout.Common` + `Fallout.Components` 10.5.0, and nothing pinned beside them (see
  *Package budget changes*). The build project opts out of CPM.

SourceLink needs no package reference — it is in-SDK on .NET 8 and later.

### Package budget changes

**2026-08-22 — `NuGet.Frameworks` 7.9.0, `build/_build.csproj` only.** .NET SDK 10.0.400 binds
`NuGet.Frameworks, Version=7.9.0.0` by strong name inside the build process whenever Fallout's
`ITest` evaluates a test project in-process — which it does only when `GITHUB_ACTIONS` is set, so
the failure is invisible locally. Fallout 10.4.0 brings 6.14.3 transitively through
`NuGet.Packaging` and the app-local copy shadows the SDK's, so every CI `Test` run threw
`InvalidProjectFileException`. Nothing already referenced can supply 7.9.0.0 — Fallout's own
`NuGet.Packaging` pin is the source of the older one — and pinning forward is safe in both
directions because the runtime accepts a higher assembly version than the one requested. Nothing
is added to `src/` or `tests/`: the production budget stays at three. Removed on 2026-11-18, once
Fallout 10.5.0 brought 7.9.0 in on its own (below).

**2026-09-09 — version refresh, no ids added or removed.** `ModelContextProtocol` `[2.1.0]` to
`[2.2.0]`, `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Logging.Console`
10.0.10 to 10.0.12, `Microsoft.NET.Test.Sdk` 18.8.1 to 18.10.0. Four things were deliberately
*not* taken, and each will look like an oversight to the next person who checks nuget.org:

- **xunit 4.0.0 and `xunit.runner.visualstudio` 4.0.0.** Version 4 drops VSTest-mode support, and
  VSTest mode is D11's whole interface: Fallout's `ITest` drives the run through VSTest loggers and
  parses the result against the VSTest schema, so the bump would quietly degrade CI reporting to
  pass-or-fail with no error text. Revisit when Fallout's `ITest` speaks the
  Microsoft.Testing.Platform protocol. Superseded on 2026-11-18, when the suite left xunit and
  `ITest` altogether (below).
- **Fallout 11.0.18.** The premise is inverted: `11.0.x` is the **edge** channel and `10.4.0` is
  stable and functionally newer. It also would not compile — `GitHubActionsAttribute.Env` is used at
  `build/Build.CI.GitHubActions.cs:45` and does not exist in 11.0.18 — and it would regenerate both
  workflows *backwards* to older action versions than the ones checked in.
- **`NuGet.Frameworks` 7.9.0.** Its documented exit condition is unmet: Fallout-build/Fallout#638 was
  still open on 2026-09-09, and both 10.4.0 and 11.0.18 declare `NuGet.Packaging` 6.14.3.
- **`global.json`'s `10.0.100`.** `rollForward: latestFeature` already picks up 10.0.401.

**2026-11-18 — Fallout 10.4.0 to 10.5.0, and the `NuGet.Frameworks` pin removed.** 10.5.0 brings
`NuGet.Frameworks` and `NuGet.Packaging` 7.9.0 itself (Fallout-build/Fallout#677, which closed #638),
the version .NET SDK 10.0.4xx binds, so the build project references the two Fallout packages and
nothing else; the CI path (`GITHUB_ACTIONS=true`) is green without the pin. The bump also clears
NU1902/NU1903 on the build project's restore: 10.4.0 brought System.Security.Cryptography.Pkcs and
System.Security.Cryptography.Xml 10.0.10, which carry known high-severity advisories, and 10.5.0
brings 10.0.13. The pin comes back, at **8.0.0**, if `global.json` moves to the .NET 11 SDK while a
Fallout component still evaluates projects in-process: that SDK's `Microsoft.Build.dll` asks for
`NuGet.Frameworks` 7.11.0.0, Fallout brings 7.9.0, and whether the evaluation fails depends on which
copy loads first (reproduced in bitbucket-mcp, passed here by luck). 8.0.0 is the SDK's own copy and
satisfies both SDKs; Fallout-build/Fallout#731 tracks the fix.

**2026-11-18 — app version refresh, no ids added or removed.** `ModelContextProtocol` `[2.2.0]` to
`[2.4.0]`, still an exact pin; for net10.0 it adds no package id, only newer
`Microsoft.Extensions.*.Abstractions` and `Microsoft.Extensions.AI.Abstractions` versions. Two of
its changes touch this server: since 2.3.0 `tools/list` keeps registration order (nothing here
depends on the order — `SmokeTest` compares sets), and since 2.4.0 protocol property names match
case-sensitively (#1934). `Microsoft.Extensions.DependencyInjection` and
`Microsoft.Extensions.Logging.Console` 10.0.12 to **10.0.15**, deliberately not 11.0.0: the 11.x
packages target net10.0 too, but they would pull the 11.x abstractions in as packages, while the
10.0 servicing line is the one that matches the target framework (D32).

**2026-11-18 — the tests move to NUnit 5 on Microsoft.Testing.Platform.** `xunit.v3`,
`xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` out; `NUnit` 5.0.0 and `NUnit3TestAdapter`
6.3.1 in, with the adapter's MTP runner enabled. The restored test graph goes from 40 packages to 30,
and everything beyond the two references arrives through the adapter (the platform, its VSTest
bridge and its telemetry extension). Nothing else was added: no TRX or GitHub reporter, so CI reports
the runner's own console output and exit code rather than a parsed TRX. The 2026-09-09 reason for
holding xunit at 3.x — `ITest`'s VSTest reporting — went with `ITest` itself (D11). The move kept every
test: 637 run and 2 skipped before and after, the same 372 method names and the same count per class,
and a deliberately broken assertion failed the run.

**2026-11-18 — no GitHub test reporter, and no test telemetry.** bitbucket-mcp, on the same stack,
added `GitHubActionsTestLogger` for `--report-github` annotations and a job summary. Declined here:
the runner's console output already names a failing test with its assertion, and a CI nicety is not
worth a package (and its own graph) in a project whose point is a dependency tree one person can
audit. The telemetry extension Microsoft.Testing.Platform brings in through the adapter is switched
off by the `Test` target (`TESTINGPLATFORM_TELEMETRY_OPTOUT=1`), which costs nothing.

**2026-11-28 — `ModelContextProtocol.Extensions.Skills` `[2.4.0]`, `tests/` only (D34).** The MCP
SDK's own implementation of the Skills extension (SEP-2640, Final), from the same organization and
the same release as the SDK, under Apache-2.0; its one dependency is `ModelContextProtocol [2.4.0]`,
so it is pinned exactly too and the two move together. The server first served the skill through it.
It now serves the skill by hand (`ServedSkill`), and the package checks that server in the tests:
its client (`ListSkillsAsync`, `GetSkillAsync`, `ReadSkillResourceAsync`), its `SkillVerifier`
and its frontmatter reader, plus the oracle of answers recorded from it (`ServedSkillOracle.json`).

It is not in `src/` because of what it cost there, all measured on win-x64 Native AOT:

- **Served through the package**, the binary went from 20,312,576 to 23,052,288 bytes against
  `dae26fd` (+2,739,712, +13.5%). An ILC map diff puts the package's own code at 120 KB. The rest is
  SDK and BCL code nothing reached before: Regex, about 230 KB with its `SearchValues`;
  `System.ComponentModel.TypeConverter`, about 70 KB; 340 KB of reflection metadata and invoke
  maps; and a long tail of generic instantiations. It was linked in even with serving off, because
  the trimmer cannot see an environment variable.
- **Three probe builds of main placed it.** With the package referenced and nothing registered, the
  binary is byte-identical to main. One plain resource through `McpServerResource.Create` and no
  package adds 2,296,832 bytes. The same resource through the core SDK's `WithListResourcesHandler`
  and `WithReadResourceHandler` adds 1,536. The cost is the SDK's function-based resource binding,
  with its URI-template matching and parameter conversion, which the package uses for every file
  it serves — not resources as such.
- **Served by hand**, through those plain handlers and two raw request handlers, the binary goes from
  20,340,224 to 20,379,136 bytes against `5b4ebd6` (+38,912, +0.19%). bitbucket-mcp measured
  +34,304 for the same shape.

Start-up is unchanged within noise: spawn to the `tools/list` answer has a median of 95.5 ms on
main and 96.3 ms hand-written (12 alternating rounds, same machine). `tools/list` is unchanged on
2025-06-18 at 60,582 bytes, and is 60,729 on 2026-07-28, which adds its cache fields and `_meta`;
`initialize` grows by the two capabilities, 66 bytes. The restore graphs are 22 packages for the
server, unchanged, and 31 for the tests, up from 30.

**2026-11-28 — `ModelContextProtocol.Extensions.Tasks` `[2.4.0]`, `src/` only (D36).** The MCP tasks
extension (`io.modelcontextprotocol/tasks`, SEP-2663) is what lets `waitForAnalysis` answer a
`tools/call` with a task the client polls instead of holding the request open. The core SDK has only
the raw hook, an alternate-result `tools/call` handler; everything else would be hand-written here —
the task store and its state machine, `tasks/get`, `tasks/update` and `tasks/cancel`, the capability
in `server/discover`, the per-request opt-in gate the SEP requires before a task may be returned,
and the client side the tests need. That is a protocol implementation, not a helper, and the package
is the SDK's own. Its only dependency is `ModelContextProtocol [2.4.0]`, the exact pin above, so the
restored graph gains one id; its net10.0 DLL is 186 KB. Measured on win-x64 before any tool used it, the package plus a bare
`WithTasks` grew the Native AOT binary from 20,340,224 to 21,004,288 bytes (+0.63 MiB) against
`5b4ebd6`, and changed `tools/list` by not one byte. Probe builds of `a5615a0` (20,375,552 bytes)
place the rest: the package referenced with nothing registered is byte-identical; a bare `WithTasks`
whose selector makes no tool task-capable is 21,036,032 (+660,480); the branch, with `waitForAnalysis`,
is 21,124,096 (+748,544, +3.67%). An ILC map diff of the bare `WithTasks` puts 59% of its new code at
the JSON contract of the extension's own protocol types, 131 KB at the generic and async code they
need, 44 KB at `System.Collections.Immutable` (the in-memory store) and 32 KB at the package's own
logic. No single SDK path dominates, as the function-based resources did for the Skills package (D34),
so a hand-written variant would still pay for a task protocol's types and is not worth a
reimplementation of SEP-2663. The server's restored graph goes from 22 packages to 23.

The trusted-publishing exchange (D17) uses `Fallout.Common.Utilities.Net`, which arrives with
`Fallout.Common` as a transitive dependency — no new `PackageReference` anywhere, and
nothing added to `src/` or `tests/`.

## Layout

```
.claude-plugin/             marketplace.json + plugin.json — the repository as its own Claude Code
                            plugin marketplace, source "./" (PluginManifestTests)
.claude/skills/             The shipped Agent Skill (one canonical copy; AgentSkillTests keeps its
                            tool references in step with the inventory)
.mcp/server.json            MCP server manifest (D17), packed into the NuGet package at
                            /.mcp/server.json; its version must match CHANGELOG.md (test-enforced)
src/SonarQube.Mcp/          One production project (D1); AssemblyName sonarqube-mcp
  Program.cs                Entry point — hands argv straight to the CLI dispatcher
  McpServerSetup.cs         DI wiring, JSON options (D6), tool registration incl. ToolTypesFor
                            (D23), stdio run loop
  ServerVersion.cs          Product name + version, read from the assembly (build stamps it)
  Cli/                      status / version / help (D15). The ONLY place stdout is legal
  Configuration/            SonarQubeMcpOptions.FromEnvironment() — the complete env-var surface,
                            and it never throws: what it could not use is a RejectedValue (D12)
  Authentication/           StaticTokenCredential + AuthenticationRequiredException (D13)
  Http/                     SonarApiClient, the handler chain (auth + retry), SonarRequestBuilder,
                            FormBody (D24), PagedResult, SonarApiException
  Http/Models/              Wire DTOs and SonarWireJsonContext (explicit [JsonPropertyName] on
                            every property; never chained into the MCP JSON options), CeDtos.cs
                            among them for the Compute Engine queue behind getAnalysisStatus and
                            DuplicationDtos.cs for getDuplications' _ref join (C21)
  Json/                     SonarDateTimeOffsetConverter — the one converter (+0000 timestamps)
  Tools/                    ProjectReadTools, IssueReadTools, MeasureReadTools, IssueWriteTools,
                            ToolDefaults, ToolErrors, ResultMapper, ComponentKeys,
                            MeasureFormatting, HtmlToText, ServerInstructions, ServedSkill (D34,
                            the embedded SKILL.md), ParameterDescriptions and ResultBudget (D35),
                            ToolArgumentNames, AnalysisWait (waitForAnalysis' polling and end
                            condition), ToolTasks (which calls may run as MCP tasks, D36) and
                            FollowUpFailure (which failures a follow-up request survives, D38)
  Tools/Models/             Result records and SonarToolJsonContext (camelCase)
tests/SonarQube.Mcp.Tests/  The single test project; internals visible via InternalsVisibleTo
build/                      The Fallout orchestrator (Build.cs, Build.Publish.cs,
                            Build.CI.GitHubActions.cs, LfGitHubActionsAttribute.cs,
                            GlibcRequirements.cs, ReleaseNotesParser.cs, SemVersion.cs) —
                            `build/` is a resolver convention, and `.gitignore` must never
                            untrack it
```

Everything a user can configure is an environment variable read in `Configuration/`; everything a
user can see is either a tool result shaped in `Tools/Models/` or an error composed in
`Tools/ToolErrors.cs`. Those three places are where a behaviour change becomes user-visible, so
they are the ones to keep `README.md` in step with.

## Build

The orchestrator is [Fallout](https://fallout.build) 10.5.0 (stable channel), the maintained
hard fork of NUKE. The CLI is pinned in `.config/dotnet-tools.json` as `fallout.globaltool`
(command `fallout`) and resolves `build/_build.csproj` by convention.

```powershell
.\build.ps1 Test          # restore, compile, run tests
.\build.ps1 SmokeTest     # AOT publish + two real stdio JSON-RPC handshakes against the binary
.\build.ps1 Pack          # the pointer and the 'any' tool packages (D17) into artifacts/packages
.\build.ps1 PackRuntime   # the Native AOT tool package for this machine's RID (or --runtime)
```

`PublishAot` is always `true`, which is also what keeps the AOT and trim analyzers on for every
build. With `ToolPackageRuntimeIdentifiers` set, a RID-less `dotnet pack` builds only the pointer
package and publishes nothing; `dotnet pack -r <rid>` publishes and packs one native package, and
`-r any -p:PublishAot=false` the framework-dependent fallback. Neither symbols nor the XML
documentation are copied to publish output (`CopyOutputSymbolsToPublishDirectory`,
`PublishDocumentationFile`): Native AOT's symbols alone are 99 MB on Windows, and no shipped file
ever needed them.

`CHANGELOG.md` is the **version authority**: its top section is parsed in `OnBuildInitialized`
and passed to the build as the version. The file is never mutated by the build, and the first
line must parse as a version header (`# 1.0.0`) — do not add a `# Changelog` title, it would
abort the build.

## Testing

```powershell
.\build.ps1 Test                                            # the whole suite, via the orchestrator
dotnet test --project tests\SonarQube.Mcp.Tests             # the same tests, without a publish
dotnet test --project tests\SonarQube.Mcp.Tests --filter "FullyQualifiedName~Measure"
$env:SONARQUBE_MCP_LIVE_TESTS='1'; dotnet test --project tests\SonarQube.Mcp.Tests --filter "TestCategory=Live"
```

NUnit 5 on Microsoft.Testing.Platform (D11). A failing test exits 2 and a run that finds no test
exits 8. NUnit's `Does.Contain` and `Does.StartWith` compare by culture, so string checks say
`Contains.Substring(x).Using(StringComparison.Ordinal)` or `.Using(...)` explicitly; keep it that
way, because a culture-sensitive match on a key or a URL is a test that can pass for the wrong
reason. No mocking or assertion libraries: HTTP is faked with the hand-rolled `StubHttpMessageHandler`, the retry schedule runs on a
manual `TimeProvider`, and fixtures are embedded resources captured live from sonarcloud.io with
their provenance recorded in `Fixtures/MANIFEST.md` (JSON cannot carry comments, so the manifest is
where a capture's URL and date live). Because `JsonSerializerIsReflectionEnabledByDefault=false` is
set in the test csproj as well (D7), a type missing from a `JsonSerializerContext` fails under
`dotnet test` rather than only after an AOT publish.

Almost every fixture comes from `quartznet_quartznet`. **Six do not**, and the reason is worth
knowing before anyone tidies them: when they were captured that project published no coverage report
(it does now: `coverage` 89.2 % on 2026-11-28), so no request against it could produce a
`lineHits`, a `conditions` or a coverage-ranked component tree, and it has no failing pull request
left, no new-code period on its main branch and no Java code for a rule that documents its fix per
framework. The three coverage-bearing shapes, the red quality gate and a
branch's new-code period were captured anonymously from the public `apache_creadur-rat` instead, and
the rule-context issue from `jspwiki-builder`. They are response
bodies, so the foreign project key inside them is data and nothing in the code notices.

Some rules are too easy to break silently to be left to review, so tests enforce them by reflection
or by scanning the source tree. Do not delete one to make a change pass:

- **The tool inventory matches the design table.** `ToolInventoryTests` walks `[McpServerTool]`
  methods and asserts the full set of names, each tool's `ReadOnly` / `Destructive` / `Idempotent` /
  `OpenWorld` against *Tool table* above — reading `tool.ProtocolTool.Annotations`, which is what a
  client receives, not the attribute — plus a `[Description]` on every tool method and every
  non-injected parameter. `Destructive` defaults to *true* in the SDK, so a new non-destructive
  write tool fails this test until it says so explicitly.
- **Read-only mode removes tools rather than refusing calls.** `ReadOnlyModeTests` drives
  `McpServerSetup.ToolTypesFor` — the production selection, not a copy — and asserts the write class
  is still fully constructible, so the mode cannot be faked by breaking it.
- **The schemas stay in the tool vocabulary.** `ToolSchemaTests` asserts our resolver is first in
  the chain and the options are read-only (D6), that `client`, `options` and `cancellationToken`
  never appear in a schema, that every property is camelCase and described, and that a paginated
  tool carries the whole envelope while an unpaginated one carries none of it.
- **`NoStdoutWritesTest`.** Scans the production sources for `Console.Write*` and fails on any
  outside `src/SonarQube.Mcp/Cli/` (hard rule 4). In server mode stdout is the protocol channel.
- **The parameters we send are parameters the API has.** `ApiParameterContractTests` drives every
  client method through the stub with every optional argument set, collects the query keys actually
  sent and asserts each is in a declared table — with a deliberately-bogus-parameter guard so the
  test cannot go vacuous. Its opt-in live half (`SONARQUBE_MCP_LIVE_TESTS=1`) checks that table
  against `api/webservices/list` as a **subset**, with an `UndocumentedButVerified` exception list
  for C5 and C11.
- **The shipped skill names the tools that exist, and all of them.** `AgentSkillTests` reads
  `.claude/skills/sonarqube-code-quality/SKILL.md` and cross-checks every backticked tool-shaped
  identifier against the reflected inventory, in both directions: a name no tool answers to fails,
  and so does a tool the skill never mentions. Tool *parameter* names are excluded by reflection
  rather than by a hand-kept list, so `sortByMetric` does not read as a missing tool. Nothing else
  loads that file, so without this it would keep advertising an older surface. The frontmatter is
  checked too: `name` must equal the directory name and satisfy the Agent Skills charset, and
  `description` must be present and within 1024 characters.
- **The plugin manifests still describe a working install.** `PluginManifestTests` asserts that the
  marketplace lists this repository as its one plugin with `source: "./"`, that the declared skill
  path still has a `SKILL.md` behind it, that the plugin `version` and the `dnx` pin are both
  `CHANGELOG.md`'s version, and that the credential surface matches `.mcp/server.json` placeholder
  for placeholder, except `SONARQUBE_MCP_SKILLS=off`: the one fixed value the block may pass (D34),
  which a documented variable can never be.
- **`.mcp/server.json` agrees with the version authority.** `McpServerManifestTests` reads the
  checked-in manifest, `CHANGELOG.md` and the server csproj from the repository root and asserts the
  manifest's `version` and its NuGet entry's `version` both equal the changelog's top version, and
  that its `identifier` equals `<PackageId>`. Nothing in the build reads the manifest back, so
  without this a released package would keep advertising an old version indefinitely.
- **A call is checked against what was advertised (D33).** `ToolArgumentNamesTests` asserts that every
  tool accepts exactly the argument names its published schema declares and refuses the rest with a
  suggestion, and it serves the production registration (`McpServerSetup.AddServer`) over in-memory
  pipes to a real `McpClient` (`InMemorySession`): the only proof the filter is registered at all.
- **The binary serves the repository's skill, byte for byte, as the Skills package did (D34).**
  `ServedSkillTests` reads it the way a host does, through the Skills package's client over the
  production registration on 2026-07-28 — `skills/list`, `skills/get`, `resources/read` and
  `SkillVerifier` — and holds its name, description, digest, size and bytes to the repository file,
  and the served frontmatter to the package's own reader. `ServedSkillOracleTests` sends raw
  requests and holds every answer, errors included, to `ServedSkillOracle.json`, recorded from the
  package build before the switch; do not re-record it from the hand-written server, which would make
  it agree with itself. With `SONARQUBE_MCP_SKILLS=off` neither the extension nor `resources` is
  declared, and a raw `skills/list` is a method-not-found.
- **The tool package names the runtimes the release builds.** `ToolPackageTests` holds the csproj's
  `ToolPackageRuntimeIdentifiers` (without `any`) equal to `release.yml`'s matrix, requires the `any`
  fallback, and checks that every leg uploads its package under the `tool-package-` name the publish
  job collects. A runtime in only one of the two lists would first show at release time.
- **Results stay inside their budget (D35).** `ResultBudgetTests` holds the
  `anthropic/maxResultSizeChars` declarations `tools/list` publishes to a frozen table of four —
  every other tool declares none — and drives each of the four through `InMemorySession`
  with a response built from captured rows to its default ceiling, measuring the text block and the
  `structuredContent` alike against the bound the tool publishes. `getDuplications`, which declares
  none, is driven at the largest answer its two caps allow (D37). `ResultEscapingTests` asserts over
  the same path that the text block carries `< > & ' +` and non-ASCII characters as they are.

`SmokeTest` is the end-to-end check the unit tests cannot be: it publishes the Native AOT binary,
spawns it, and drives real exchanges over stdio on **both protocol revisions**. On 2025-06-18 it runs
an `initialize` / `notifications/initialized` / `tools/list` exchange **twice**, plus one `tools/call`
with a mis-cased argument, which must come back as D33's refusal naming the right spelling. The first
leg runs with a clean environment and asserts `serverInfo.name` and all twenty-five tool names; the
second sets `SONARQUBE_MCP_READ_ONLY=1` and asserts exactly the twenty read names with none of the
five writes. The third leg is 2026-07-28, which has no `initialize`: every request carries the
revision's `_meta` keys, `server/discover` must name the server and declare the skills and tasks
extensions and `resources`, `tools/list` must list all twenty-five names, the same `tools/call` must get the same
refusal, and `skills/list` must return exactly `sonarqube-code-quality`, with a manifest whose digest
and size are the repository file's (D34). The size of `tools/list` on each revision goes to the log
and the build summary. Every leg runs with no token configured, which also proves the exchanges
complete without credentials. CI runs `Test`, `SmokeTest` and `Pack` on every push
and pull request; `Pack` handshakes the framework-dependent fallback, and each release leg's
`PackRuntime` does the same for the binary inside its native package.

## Release engineering

Releases are cut by pushing a `v*` tag, which starts **two workflows**: `release.yml` (binaries,
native tool packages and the GitHub Release) and `publish.yml` (nuget.org and the MCP Registry,
D17 — *The NuGet leg* below). `publish.yml` waits for the release legs' tool packages, because only
those runners can build them, but never for the GitHub Release itself; and nothing in `release.yml`
waits for `publish.yml`. So a nuget.org or registry outage, or a policy mismatch, cannot hold up the
GitHub Release, while a failed leg stops both — there is no release with a binary missing.

`.github/workflows/release.yml` is hand-written (the `[GitHubActions]` generator has no matrix
support) and runs five publish legs — one per RID, each on its own hardware — followed by a
`release` job that assembles the GitHub Release:

| RID | Runner |
|---|---|
| `linux-x64` | `ubuntu-24.04` |
| `linux-arm64` | `ubuntu-24.04-arm` |
| `win-x64` | `windows-latest` |
| `win-arm64` | `windows-11-arm` |
| `osx-arm64` | `macos-latest` |

Every leg runs `dotnet fallout SmokeTest PackRuntime --runtime <rid>`. `SmokeTest` depends on
`PublishAot`, so each leg compiles its own binary, speaks JSON-RPC to it *on the architecture it
targets*, and only then uploads the archive; `PackRuntime` packs the leg's native tool package and
handshakes the binary inside it the same way before uploading it as `tool-package-<rid>`. **Never ship a binary that has not answered a handshake on its own
architecture** — that is why the arm64 legs run on arm64 runners instead of being cross-compiled.
`fail-fast` is off so one broken runtime cannot mask the state of the other four. A manual run
(`workflow_dispatch`) builds and smoke-tests all five legs and releases nothing, because the
`release` job runs only for a tag: that is how a runner or toolchain change is proven before tagging.

`CHANGELOG.md` stays the version authority here too: `CreateGitHubRelease` refuses to publish
unless `GITHUB_REF_NAME` equals `v{version parsed from CHANGELOG.md}`. To release, land the
changelog entry first, then tag that commit. `Prerelease` follows the version string
(`Version.Contains('-')`), so a `1.0.0-rc.1` tag publishes as a prerelease and never displaces the
latest stable release.

Two properties of the release path are inherited from the template, where they were established by a
throwaway tag rather than reasoned about, and both still apply here:

- **R1 — arm64 runners are available and need no extra native-toolchain setup** on a public
  repository; both arm64 legs completed a full AOT publish plus handshake. If that ever regresses,
  the documented fallback is to cross-compile the affected RID from the x64 runner of the same OS
  with its smoke step skipped — and to mark it as unverified in both `release.yml` and here, because
  an unverified binary must not go out silently.
- **R2 — `CompressionExtensions.TarGZipTo` cannot be used.** It archives through SharpZipLib's
  `TarEntry.CreateEntryFromFile`, which hard-codes *every* entry's mode to `0700` instead of reading
  it off disk — shipping `LICENSE` and `README.md` executable and the binary unreadable to anyone
  but the extracting user. `PublishAot` therefore invokes the **`tar` CLI**
  (`ProcessTasks.StartProcess`), which is present on the GitHub runners and in Git Bash. Windows
  RIDs keep using `ZipTo`: a zip carries no Unix mode and the payload is a `.exe`.

One property is this repository's own:

- **R3 — the Linux binaries need glibc 2.34 or newer, and a publish that needs more fails.** A Native
  AOT binary is linked against the glibc of the image that builds it and will not start on an older
  one. v1.1.1 needs `GLIBC_2.34` at most on both architectures, read from its version-needs table.
  `PublishAot` reads the same table back after every Linux publish (`build/GlibcRequirements.cs`) and
  fails above `MaxGlibc` in `build/Build.cs`, because the floor follows the runner image:
  `ubuntu-latest` moving to Ubuntu 26.04 would otherwise raise it without a single change here. The
  `linux-x64` release leg and the CI job therefore name `ubuntu-24.04`, and README.md states the
  floor. Raise it only on purpose, in both places.

The release body is composed from `artifacts/release-notes.md`, which `Build.WriteReleaseNotes`
reflows out of `CHANGELOG.md`'s newest section — one single-line bullet per entry — because
`ChangelogTasks.ExtractChangelogSectionNotes` only recognises `## ` headings and ends a section at
the first non-bullet line, and this changelog uses `#` headings with wrapped bullets. Keep changelog
entries as `- ` bullets with wrapped continuation lines and this keeps working.

### The NuGet leg

`.github/workflows/publish.yml` is **generated** from the second `[LfGitHubActions]` attribute in
`build/Build.CI.GitHubActions.cs` (hard rule 3 — never hand-edit it). One Ubuntu job runs
`dotnet fallout Compile Test Pack Publish PublishMcpRegistry` with
`permissions: { contents: read, actions: read, id-token: write }`, the `GITHUB_TOKEN` (which
`CollectRuntimePackages` reads `release.yml`'s artifacts with), `environment: nuget` and
`env: NUGET_USER: lahma`. `--release-run-id <id>` points `CollectRuntimePackages` at a manual
`release.yml` run, which is how the collection is checked before a tag exists.

Three shapes are load-bearing and were chosen, not defaulted:

- **Its own file.** A nuget.org trusted publishing policy is scoped by repository + workflow *file
  name* (+ environment) and the nuget.org UI has no branch or tag filter, so whichever file the
  policy names can mint a publishing key on *every* run of that file. `publish.yml` only ever runs
  on a `v*.*.*` tag, and `build.yml` — which runs on every push and PR — is not the file named in
  the policy and therefore cannot mint anything.
- **No `paths:` filter.** A path filter alongside `tags:` evaluates over the tag commit's diff and
  can silently skip the release run.
- **One job.** More jobs would mean more OIDC exchanges racing the one-key-per-30-s rate limit, and
  the target is Linux-only anyway.

`Publish` is gated on a tag build and refuses in ordered steps otherwise: a non-tag invocation is a
logged *skip* (there is no preview feed — the only push this repository makes is a tagged release),
and once past the gate it asserts, in order, that it is on GitHub Actions, that `NUGET_USER` is set,
and that `GITHUB_REF_NAME` equals `v{version from CHANGELOG.md}`. It then mints the key immediately
before pushing, because the key lives 15–60 minutes and one OIDC token mints exactly one key. The
whole ladder is exercisable locally:

```powershell
dotnet fallout Publish --skip                      # skips, and says why
$env:GITHUB_ACTIONS='true'; $env:NUGET_USER='lahma'; $env:GITHUB_REF_NAME='v1.0.0'
dotnet fallout Publish --skip                      # must fail with "GitHub OIDC is unavailable"
```

That last failure is the success signal: it proves the tagged path routed all the way to the token
exchange. Clear the three variables afterwards.

Three things about the exchange are worth not rediscovering:

- **The POST to `https://www.nuget.org/api/v2/token` must carry a `User-Agent`.** The endpoint sits
  behind Azure Front Door, which answers `400 {"error":"A User-Agent header is required."}` to a
  request without one, *before* looking at the token or the policy — and a bare `HttpClient` sends
  none. So **a 400 means the request never reached the policy**; stop looking at nuget.org settings.
  `Build.Publish.cs` sends `sonarqube-mcp-build/1.0`.
- The OIDC audience is `https://www.nuget.org` and the response field is `apiKey`. The minted key is
  `add-mask`ed, and Fallout already marks `DotNetNuGetPushSettings.ApiKey` as secret.
- `NUGET_USER` is the nuget.org **profile name of whoever created the trusted publishing policy**
  (`lahma`) — not an email, not an organisation. It is public information and is deliberately a
  plain workflow-level `env:` value, not a secret: a secret would be masked out of exactly the error
  message that names it. Getting it wrong is the most common 401.

**A package counts as pushed only when nuget.org says so.** `--skip-duplicate` is what makes
re-running a half-finished push safe, and it skips every `409`. nuget.org answers `409` both for a
version it already has and for an id under another owner's reserved prefix, which it never takes
(D17). `dotnet nuget push` exits 0 for both and writes the same "already exists" line, dropping the
reason phrase that tells them apart (reproduced on 2026-11-28 against a local server answering
`409 The package ID is reserved.`). So `Publish` pushes one package at a time and reads that push's
last status line, `  Created https://www.nuget.org/api/v2/package/ 355ms`, whose first word is an
`HttpStatusCode` name and never localized. `Created` or `Accepted`, the two answers the push protocol
calls a success, counts as pushed. Any other answer is held to nuget.org's flat container listing the
version: `Publish` waits while nuget.org validates it, as `PublishMcpRegistry` waits for the README,
and fails if it never appears, before the pointer goes out. That wait can outlast the key, so a key
older than ten minutes is replaced before the pointer is pushed. So the summary is the proof of a push:
`Pushed: 7` for a release, and a re-run also names what was `Already on nuget.org`.

Setting up the policy on nuget.org is manual and must exist **before** the first tag: Trusted
Publishing → policy owner `lahma`, Repository Owner `lahma`, Repository `sonarqube-mcp`, Workflow
File `publish.yml` (filename only, **not** `release.yml` and not the `.github/workflows/` path),
Environment `nuget`. A policy covers every package the selected owner owns; there is no per-package
scoping.