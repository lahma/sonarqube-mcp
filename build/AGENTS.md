# Build, packages and releases

## Build

The orchestrator is [Fallout](https://fallout.build) 10.5.0 (stable channel), the maintained hard fork of
NUKE. The CLI is pinned in `.config/dotnet-tools.json` as `fallout.globaltool` and resolves
`build/_build.csproj` by convention, so the folder has to be called `build/`. `dotnet fallout <target>` and
`.\build.ps1 <target>` run the same targets.

```powershell
.\build.ps1 Pack          # the pointer and the 'any' tool packages (D17) into artifacts/packages
.\build.ps1 PackRuntime   # the Native AOT tool package for this machine's RID (or --runtime)
```

`PublishAot` is always `true`, which also keeps the AOT and trim analyzers on for every build. With
`ToolPackageRuntimeIdentifiers` set, a RID-less `dotnet pack` builds only the pointer package and publishes
nothing; `dotnet pack -r <rid>` publishes and packs one native package, and `-r any -p:PublishAot=false` the
framework-dependent fallback.

`CHANGELOG.md` is the **version authority**: its top section is parsed in `OnBuildInitialized` and passed to
the build as the version. The first line must parse as a version header (`# 1.0.0`), so a `# Changelog`
title aborts the build. Entries are `- ` bullets with wrapped continuation lines, which
`Build.WriteReleaseNotes` reflows into the release body.

`build.yml` and `publish.yml` are generated (hard rule 3). `dotnet fallout --generate-configuration
GitHubActions_publish --host GitHubActions` regenerates just that one. A local run whose generated output
differs warns `Configuration files for GitHubActions (…) have changed`. Two workarounds keep a Windows build
from writing CRLF into generated files: `LfGitHubActionsAttribute`, and `Build.OnBuildCreated` for
`.fallout/build.schema.json`. Both go once Fallout writes `\n` itself.

`SmokeTest` is the end-to-end check the unit tests cannot be. It publishes the Native AOT binary and drives
real exchanges over stdio on both protocol revisions, with no token configured:

- **2025-06-18**, twice: `initialize`, `tools/list` and one `tools/call` with a mis-cased argument, which must
  come back as D33's refusal. The first leg expects every tool, the second sets `SONARQUBE_MCP_READ_ONLY=1`
  and expects exactly the read tools.
- **2026-07-28**, which has no `initialize`: `server/discover` must declare the skills and tasks extensions
  and `resources`, and `skills/list` must return exactly the shipped skill with the repository file's digest
  and size (D34).

The size of `tools/list` on each revision goes to the log and the build summary.

**D32. The SDK and the target framework stay on the LTS line until a measured gain says otherwise.**
`global.json` pins the .NET 10 SDK and `TargetFramework` is `net10.0`, through .NET 11 (STS, released
2026-11-10). Measured on 2026-11-18, `net11.0` made the AOT binary 1.9% larger and no faster. It ends support
on the same day as .NET 10 (2028-11-14), raises the platform floor (macOS 15, x86-64-v2), and would stop the
framework-dependent `dnx` fallback starting where only .NET 10 is installed, because a tool only ever rolls
forward. ModelContextProtocol has no `net11.0` build either. The .NET 11 SDK would also bring back the
`NuGet.Frameworks` pin (*Package budget changes*), for a compiler and analyzers nothing here uses yet. Move at
.NET 12 LTS, when RID-specific AOT tool packages take the `dnx` channel off the user's runtime, or when a .NET
11 feature is actually needed. The second condition has held since 1.3.0 for the five release RIDs (D17), and
it answers only the objection about `dnx`. `rollForward: latestFeature` already picks up newer 10.0.x SDKs, so
`10.0.100` in `global.json` is not stale.

## Package budget

Complete. Versions are pinned centrally in `Directory.Packages.props`, with transitive pinning on.

- `src/SonarQube.Mcp`, four packages: `ModelContextProtocol`, pinned **exactly** `[2.4.0]`, because the AOT
  and serializer contract this server depends on (resolver chaining, schema generation, annotation defaults)
  is verified against that one version; `ModelContextProtocol.Extensions.Tasks`, pinned exactly with it,
  because it depends on `ModelContextProtocol [2.4.0]` and the two move together (D36);
  `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Logging.Console`. There is no
  `System.Security.Cryptography.ProtectedData`, because a static token (D13) means no token cache to encrypt.
- `tests/`: `NUnit` and `NUnit3TestAdapter`, whose Microsoft.Testing.Platform runner brings the platform
  packages in transitively, and `ModelContextProtocol.Extensions.Skills`, pinned exactly with the SDK, whose
  client and `SkillVerifier` check the skill the server serves by hand (D34).
- `build/`: `Fallout.Common` and `Fallout.Components`. The build project opts out of central package
  management.

SourceLink needs no reference, because it is in the SDK. The trusted-publishing exchange uses
`Fallout.Common.Utilities.Net`, which arrives with `Fallout.Common`.

### Package budget changes

**2026-08-22 to 2026-11-18: `NuGet.Frameworks` in `build/_build.csproj`, added and removed.** .NET SDK
10.0.400 binds `NuGet.Frameworks` 7.9.0.0 by strong name when a Fallout component evaluates a project
in-process, which happens only with `GITHUB_ACTIONS` set, so the failure is invisible locally. Fallout 10.4.0
brought an older copy that shadowed the SDK's, and every CI `Test` run threw `InvalidProjectFileException`.
Fallout 10.5.0 brings 7.9.0 itself (Fallout-build/Fallout#677), and `Test` no longer evaluates in-process
(D11). The pin comes back, at **8.0.0**, if `global.json` moves to the .NET 11 SDK while a Fallout component
still evaluates projects in-process: that SDK's `Microsoft.Build.dll` asks for 7.11.0.0, and whether the
evaluation fails depends on which copy loads first. 8.0.0 satisfies both SDKs; Fallout-build/Fallout#731
tracks the fix.

**2026-09-09: Fallout stays on the stable channel.** `11.0.x` is the **edge** channel, and `10.x` is stable
and functionally newer. 11.0.18 does not compile here, because it has no `GitHubActionsAttribute.Env`, and it
would regenerate both workflows with older action versions than the ones checked in.

**2026-11-18: Fallout 10.4.0 to 10.5.0.** It also clears NU1902/NU1903 on the build project's restore: 10.4.0
brought System.Security.Cryptography.Pkcs and System.Security.Cryptography.Xml 10.0.10, which carry known
high-severity advisories, and 10.5.0 brings 10.0.13.

**2026-11-18: `ModelContextProtocol` `[2.2.0]` to `[2.4.0]`**, with no new package id. Two of its changes
touch this server: since 2.3.0 `tools/list` keeps registration order, on which nothing here depends, and since
2.4.0 protocol property names match case-sensitively (#1934). `Microsoft.Extensions.DependencyInjection` and
`Microsoft.Extensions.Logging.Console` stay on the **10.0.x** servicing line. The 11.x packages target net10.0
too, but would pull the 11.x abstractions in as packages.

**2026-11-18: the tests move from xunit to NUnit 5 on Microsoft.Testing.Platform** (D11). The restored test
graph went from 40 packages to 30, and everything beyond the two references arrives through the adapter.
bitbucket-mcp, on the same stack, added `GitHubActionsTestLogger`; declined here, because the runner's console
output already names a failing test with its assertion, and a CI nicety is not worth a package graph. The
telemetry extension the adapter brings in is switched off by the `Test` target
(`TESTINGPLATFORM_TELEMETRY_OPTOUT=1`).

**2026-11-28: `ModelContextProtocol.Extensions.Skills` `[2.4.0]`, `tests/` only (D34).** The SDK's own
implementation of the Skills extension (SEP-2640), Apache-2.0, whose one dependency is
`ModelContextProtocol [2.4.0]`. The server first served the skill through it. All measured on win-x64 Native
AOT:

- *Served through the package*, the binary went from 20,312,576 to 23,052,288 bytes against `dae26fd`
  (+2,739,712, +13.5%). The package's own code is 120 KB of that. The rest is SDK and BCL code nothing
  reached before: Regex, `System.ComponentModel.TypeConverter`, 340 KB of reflection metadata and invoke maps,
  and generic instantiations. It was linked in even with serving off, because the trimmer cannot see an
  environment variable.
- *The cost is the SDK's function-based resource binding*, not resources as such. With the package referenced
  and nothing registered the binary is byte-identical. One plain resource through `McpServerResource.Create`
  and no package adds 2,296,832 bytes; the same resource through the core SDK's `WithListResourcesHandler` and
  `WithReadResourceHandler` adds 1,536.
- *Served by hand*, the binary went from 20,340,224 to 20,379,136 bytes against `5b4ebd6` (+38,912, +0.19%).
  Start-up is unchanged within noise: a median of 95.5 ms before and 96.3 ms after from spawn to the
  `tools/list` answer, over 12 alternating rounds.

**2026-11-28: `ModelContextProtocol.Extensions.Tasks` `[2.4.0]`, `src/` only (D36).** The MCP tasks extension
(SEP-2663). The core SDK has only the raw hook, an alternate-result `tools/call` handler. The task store and
its state machine, `tasks/get`, `tasks/update` and `tasks/cancel`, the capability in `server/discover`, the
per-request opt-in gate and the client side the tests need would be hand-written: a protocol implementation,
not a helper. Its only dependency is the exact pin above, so the server's restored graph goes from 22 packages
to 23. On win-x64, a bare `WithTasks` with no task-capable tool took the binary from 20,375,552 bytes
(`a5615a0`) to 21,036,032 (+660,480), and with `waitForAnalysis` to 21,124,096 (+748,544, +3.67%). 59% of the
bare cost is the JSON contract of the extension's own protocol types, and no single SDK path dominates, so a
hand-written variant would still pay for them.

## Distribution

**D17. NuGet is a second distribution channel for the same Native AOT binary.** Since 1.3.0 `mcp-sonarqube` is
a set of RID-specific .NET tool packages:

- **The pointer package** (`Pack`) carries `PackageType=McpServer` and an embedded `.mcp/server.json`, and
  names the others. `dnx mcp-sonarqube@{version}` resolves it and fetches the package for the user's platform.
- **`mcp-sonarqube.<rid>`**, one for each of the five release RIDs, is packed by its own `release.yml` leg
  (`PackRuntime`), because Native AOT cannot cross-compile across operating systems.
- **`mcp-sonarqube.any`** is a framework-dependent fallback for every other platform.

The RID packages and the fallback are each handshake-tested from the files inside the package. On win-x64,
`initialize` and `tools/list` through `dnx` dropped from 715 ms (1.2.0, framework-dependent) to 357 ms. The
archives on GitHub Releases start fastest, without `dnx`'s package resolution. The SDK types the RID packages
`DotnetToolRidPackage` only, so `McpServer` stays on the pointer alone, which nuget.org requires: it refuses
`McpServer` without `DotnetTool`.

**The NuGet package id is the one name that is not `sonarqube-mcp`.** On 2026-08-22 nuget.org answered
`Conflict` to two pushes of v1.0.0, first as `sonarqube-mcp`, then as `sonarcloud-mcp`, so SonarSource
evidently holds both the `SonarQube*` and the `SonarCloud*` reserved prefixes. `mcp-*` is unreserved. The id
appears in `<PackageId>`, `.mcp/server.json`, the plugin's `dnx` argument and the prose that quotes them.
`AssemblyName`, `ToolCommandName`, the MCP server `name`, the plugin and marketplace names, the archive names
and the namespaces are all still `sonarqube-mcp`, so `dnx mcp-sonarqube` runs a command called `sonarqube-mcp`.
The mismatch is deliberate: renaming anything else does not fix it, and another `Sonar*` id will be refused
too.

**Publishing is trusted publishing.** The workflow exchanges its GitHub OIDC token for an API key that lives
minutes, in C# inside the build (`Build.Publish.cs`), so no NuGet API key exists in the repository or in
GitHub secrets.

**The MCP Registry lists the package** as `io.github.lahma/sonarqube-mcp` since 1.2.0. `.mcp/server.json`
follows the `2025-12-11` schema, names the NuGet registry by its only accepted base URL
(`https://api.nuget.org/v3/index.json`) and keeps `description` within the registry's 100 characters.
`McpServerManifestTests` asserts all three. The packed README carries the `mcp-name:` marker with which the
registry checks ownership inside the published version. `PublishMcpRegistry` waits until nuget.org serves that
README, then exchanges a GitHub OIDC token (audience `https://registry.modelcontextprotocol.io`) and posts
`server.json`. A registry version is immutable once published.

## Cutting a release

A release is a `v*` tag on a commit of `main` whose `CHANGELOG.md` starts with that version. A published
version cannot be replaced on nuget.org or in the registry, so everything is proven before the tag:

1. The release pull request writes the changelog's new top section from what was merged since the last one,
   and moves the version in `.mcp/server.json` (twice), `.claude-plugin/plugin.json` (`version` and the `dnx`
   pin), `Directory.Build.props` (`VersionPrefix`, the local fallback) and where `README.md` quotes it.
   `McpServerManifestTests` and `PluginManifestTests` fail until the manifests agree.
2. After the merge, `gh workflow run release.yml --ref main` builds, smoke-tests and packs all five legs and
   releases nothing, because the `release` job runs only for a tag. It also proves a runner or toolchain
   change. `CollectRuntimePackages --release-run-id <id>` checks the collection against such a run.
3. An annotated tag `vX.Y.Z` on that commit starts both workflows.
4. The release is out when the GitHub Release has its archives, and `publish.yml`'s summary says `Pushed: 7`.
   A re-run also names what was `Already on nuget.org`.

`release.yml` makes the binaries, the native tool packages and the GitHub Release; `publish.yml` pushes to
nuget.org and the MCP Registry. `publish.yml` waits for the release legs' tool packages, which only those
runners can build, but never for the GitHub Release, and nothing in `release.yml` waits for `publish.yml`. So
a nuget.org or registry outage cannot hold up the GitHub Release, while a failed leg stops both.

`CreateGitHubRelease` and `Publish` both refuse unless `GITHUB_REF_NAME` equals `v{version}` of
`CHANGELOG.md`. `Prerelease` follows the version string, so a `1.0.0-rc.1` tag publishes as a prerelease and
does not displace the latest stable release.

### The release legs

Each of the five legs in `release.yml` runs `dotnet fallout SmokeTest PackRuntime --runtime <rid>` on hardware
of its own RID and uploads only what has answered a handshake there. **A binary that has not answered a
handshake on its own architecture does not ship**, which is why the arm64 legs run on arm64 runners.
`fail-fast` is off so that one broken runtime cannot mask the state of the other four.

- **R1. arm64 runners need no extra native-toolchain setup** on a public repository. If that regresses, the
  fallback is to cross-compile the affected RID from the x64 runner of the same OS with its smoke step
  skipped, and to mark it as unverified in `release.yml` and here, so that it does not go out silently.
- **R2. `CompressionExtensions.TarGZipTo` cannot be used.** It archives through SharpZipLib's
  `TarEntry.CreateEntryFromFile`, which hard-codes every entry's mode to `0700`: `LICENSE` and `README.md`
  come out executable, and the binary unreadable to anyone but the extracting user. `PublishAot` runs the
  `tar` CLI instead. Windows RIDs use `ZipTo`, because a zip carries no Unix mode.
- **R3. The Linux binaries need glibc 2.34 or newer, and a publish that needs more fails.** A Native AOT
  binary does not start on an older glibc than its build image's symbols ask for, so the floor would move with
  the runner image without a change here. `PublishAot` reads the binary's version-needs table after every Linux
  publish (`GlibcRequirements.cs`) and fails above `MaxGlibc` in `Build.cs`. The `linux-x64` leg and the CI job
  therefore name `ubuntu-24.04`, not `ubuntu-latest`, and `README.md` states the floor. Raise it only on
  purpose, in `MaxGlibc` and in `README.md`.

### The NuGet leg

`publish.yml` is one Ubuntu job. Three of its shapes were chosen, not defaulted:

- **Its own file.** A nuget.org trusted publishing policy is scoped by repository, workflow *file name* and
  environment, and has no branch or tag filter, so whichever file it names can mint a publishing key on every
  run of that file. `publish.yml` only runs on a `v*.*.*` tag.
- **No `paths:` filter.** Beside `tags:` it evaluates over the tag commit's diff and can silently skip the
  release run.
- **One job.** More jobs would mean more OIDC exchanges racing the limit of one key per 30 seconds.

It collects the five RID packages from the same tag's `release.yml` run and pushes them first and the pointer
last, stopping at the first failure, because a pointer that is live before its packages is an install that
fails.

`Publish` skips, and says why, on anything but a tag build. Past that gate it asserts that it is on GitHub
Actions, that `NUGET_USER` is set, that the tag matches the changelog and that every package is there, and only
then asks for a token. The ladder can be exercised locally, and pushes nothing:

```powershell
dotnet fallout Publish --skip                      # skips, and says why
$env:GITHUB_ACTIONS='true'; $env:NUGET_USER='lahma'
$env:GITHUB_REF_NAME='v' + (Get-Content CHANGELOG.md -TotalCount 1).TrimStart('# ')
dotnet fallout Publish --skip                      # must fail with "Refusing to publish an incomplete set"
```

That failure is the success signal: everything before the packages passed. With all seven packages in
`artifacts/packages` it fails with "GitHub OIDC is unavailable" instead. Clear the three variables afterwards.

When the exchange fails:

- **A 400 never reached the policy.** Azure Front Door in front of `https://www.nuget.org/api/v2/token` answers
  400 to a request without a `User-Agent`, before looking at the token, and a bare `HttpClient` sends none.
- **A 401 is usually `NUGET_USER`.** It is the nuget.org **profile name of whoever created the policy**
  (`lahma`), not an email or an organisation. It is public, and a plain `env:` value on purpose: a secret would
  be masked out of the error message that names it.
- The OIDC audience is `https://www.nuget.org`, and the response field is `apiKey`.

**A package counts as pushed only when nuget.org says so.** `--skip-duplicate` makes re-running a half-finished
push safe, but it skips every `409`: the one for a version nuget.org already has, and the one for an id under
another owner's reserved prefix, which it never takes. `dotnet nuget push` exits 0 for both and prints the same
line (reproduced on 2026-11-28 against a local server). So `Publish` counts only a push answered `Created` or
`Accepted`, and holds any other to nuget.org's flat container listing the version, before the pointer goes out.
`Build.Publish.cs` explains the parsing, the wait and the key's renewal.

The policy on nuget.org is set up by hand: Trusted Publishing, policy owner `lahma`, Repository Owner `lahma`,
Repository `sonarqube-mcp`, Workflow File `publish.yml` (the file name only, and not `release.yml`),
Environment `nuget`. It covers every package the owner owns, and it has to allow new packages, not only new
versions, because a new RID is a new package id.
