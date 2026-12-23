# AGENTS.md

Guidance for humans and AI agents working in this repository. `CLAUDE.md` imports this file. It holds
what every change needs; the rest is in the file of the area it governs, listed below.

`sonarqube-mcp` is a Model Context Protocol server for **SonarQube Cloud** (sonarcloud.io and
sonarqube.us), written in C# on .NET 10 and published as a Native AOT single binary per RID.
SonarQube Server, the self-hosted and Data Center editions, is out of scope, and so is the v2 API on
`api.sonarcloud.io`: every call this server makes is a **v1 `api/…` web service** on the configured
base host. The point of the project is a dependency tree small enough for one person to audit. Treat
that as a hard constraint.

## Where the rules live

Each file below sits beside the code it governs, with a one-line `CLAUDE.md` that imports it, so Claude
Code loads it on the first read in that directory. Read the one for your change before you edit: a
session that starts from a file elsewhere, or a tool that reads only this file, does not get it by
itself.

| Before you change… | Read | Records |
|---|---|---|
| startup, the DI wiring, the JSON options, an environment variable, a CLI mode or the project file | [`src/SonarQube.Mcp/AGENTS.md`](src/SonarQube.Mcp/AGENTS.md) | D1–D3, D6–D10, D12–D15, D23, D31 |
| a request, a retry, a timeout or a wire DTO, or anything that relies on what SonarQube's API answers | [`src/SonarQube.Mcp/Http/AGENTS.md`](src/SonarQube.Mcp/Http/AGENTS.md) | D4, D5, D16, D24; the *API gotchas*, C1–C22 |
| a tool, its arguments, its description, its result or its errors, or the server instructions | [`src/SonarQube.Mcp/Tools/AGENTS.md`](src/SonarQube.Mcp/Tools/AGENTS.md) | the *Tool table*, *Adding a tool*; D18–D22, D25–D30, D33, D35–D38 |
| the shipped skill, how the server serves it, or the Claude Code plugin | [`.claude/rules/skill-and-plugin.md`](.claude/rules/skill-and-plugin.md) | D34 |
| a test or a fixture, or when a test that guards a rule fails | [`tests/SonarQube.Mcp.Tests/AGENTS.md`](tests/SonarQube.Mcp.Tests/AGENTS.md) | D11 |
| the build, a workflow, a package, the SDK, `.mcp/server.json` or `CHANGELOG.md`, or when you cut a release | [`build/AGENTS.md`](build/AGENTS.md) | D17, D32; the *Package budget*; R1–R3 |

`D` numbers are design decisions, `C` numbers are facts about SonarQube's API that differ from its
documentation, `R` numbers are properties of the release path. Code, tests and fixtures cite them, so a
number is never reused or renumbered. A new decision or fact takes the next free one, in the file of its
area, with its reason, and for a fact the date and how it was verified.

## Hard rules

1. **Never transcribe SonarSource's official `sonarqube-mcp-server`.** It is source-available under
   the Sonar Source-Available Licence, not an OSS licence, and copying from it would put a licence
   this repository does not carry on code this repository ships. Facts about the API are fine: endpoint
   paths, parameter names, accepted values, response field names and status codes come out of
   `api/webservices/list`, the public documentation and live probes. That project's expression of them
   is not: no code, comments, error strings, tool names or descriptions, result record shapes or
   documentation prose may be lifted, adapted or paraphrased. Do not open or fetch its source at all:
   nobody can show afterwards that what they read did not shape what they wrote. If a sentence's
   provenance is uncertain, rewrite it from the API evidence.
2. **No new NuGet package without a recorded decision.** The
   [*Package budget*](build/AGENTS.md#package-budget) is complete. If a package looks necessary, add an
   entry to *Package budget changes* there with the date, the package, and why nothing already present
   can do the job, before referencing it.
3. **Do not hand-edit `.github/workflows/build.yml` or `.github/workflows/publish.yml`.** Both are
   generated from the two `[LfGitHubActions]` attributes in `build/Build.CI.GitHubActions.cs`, and the
   next build overwrites the edit. Change the attribute, run any local build, and commit the YAML it
   regenerates. `.claude/settings.json` denies Claude Code's edit tools on both files.
   `.github/workflows/release.yml` is hand-written, because the generator has no matrix support, and is
   edited directly.
4. **No `Console.Write*` outside `src/SonarQube.Mcp/Cli/`.** In server mode stdout is the MCP protocol
   channel, and a stray write corrupts the JSON-RPC stream. Logging goes to stderr. Only the CLI modes
   (`status`, `version`, `help`), which never speak the protocol, write to stdout. `NoStdoutWritesTest`
   enforces this.
5. **`.gitignore` must not contain a bare `build` rule.** The Fallout build project lives in `build/`,
   and a stock Visual Studio `.gitignore` silently untracks the whole orchestrator.
6. **LF line endings, and warnings are errors.** `.gitattributes` and `TreatWarningsAsErrors` enforce
   both; the compiler and the analyzers are the lint step. Fix the cause of a warning instead of
   suppressing it, and do not weaken or delete a test that guards a rule to make a change pass.

## Build and test

```powershell
.\build.ps1 Test          # restore, compile, run the whole suite; the tests themselves take seconds
.\build.ps1 SmokeTest     # Native AOT publish, then real stdio exchanges with the binary
dotnet test --project tests\SonarQube.Mcp.Tests --filter "FullyQualifiedName~Measure"
```

Run the tests of what you changed while you work, and the whole suite once when you are done. CI runs
`Test`, `SmokeTest` and `Pack` on every pull request, so do not repeat those to be safe. Some changes
need something else:

- **Registration, a JSON context, the project file or a package:** `SmokeTest` once. A type or member
  that only trimming removes fails there and nowhere else.
- **An API endpoint, a parameter or a response field:** a live probe of what SonarQube answers, because
  its own catalogue is wrong in places (C1, C5, C11), then the `Live` tests
  ([*Testing*](tests/SonarQube.Mcp.Tests/AGENTS.md#running-the-tests)). Public projects answer
  anonymously.
- **What a tool returns, or a package in `src/`:** its size, measured before and after: the result
  against its budget (D35), the binary against *Package budget changes*. No other change needs a
  measurement.
- **Retries, timeouts, cancellation, the MCP task path or the release path:** check as deeply as it
  takes. Failures there are silent, depend on timing, or leave a published version nobody can replace.
- **Documentation only:** nothing, except that tests read `README.md`, `.claude/skills/`,
  `.claude-plugin/`, `.mcp/server.json` and the top of `CHANGELOG.md`. The filters
  `FullyQualifiedName~Skill` and `FullyQualifiedName~Manifest` run them.

## Working here

- Do what was asked. List other work you noticed at the end instead of doing it.
- What a user can see is an environment variable (`Configuration/`), a tool result (`Tools/Models/`) or
  an error (`Tools/ToolErrors.cs`). A change to one of them changes `README.md` too.
- A feature or fix leaves `CHANGELOG.md` and every version string alone. The top section of the
  changelog is the version being built, and the release pull request writes the next one.
- XML doc comments say why, and cite the decision or fact they rest on. Keep detail that belongs to one
  type there, and in these files only what more than one place has to know.
- Decisions recorded here are settled, so build within them. If one turns out to be wrong about the API
  or an SDK, verify it, correct the entry with the date and the evidence, and say so in your report.
- Weigh a finding from a reviewer or another agent on its evidence. Fix what is right, and answer what
  is wrong with the reason instead of complying.
