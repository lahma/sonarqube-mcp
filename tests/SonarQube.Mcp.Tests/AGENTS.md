# The tests

## Running the tests

```powershell
.\build.ps1 Test                                            # the whole suite, via the orchestrator
dotnet test --project tests\SonarQube.Mcp.Tests             # the same tests, without the orchestrator
dotnet test --project tests\SonarQube.Mcp.Tests --filter "FullyQualifiedName~Measure"
$env:SONARQUBE_MCP_LIVE_TESTS='1'; dotnet test --project tests\SonarQube.Mcp.Tests --filter "TestCategory=Live"
```

A failing test exits 2, and a run that finds no test exits 8.

**D11. NUnit 5 on Microsoft.Testing.Platform, run by a hand-written `Test` target.** `global.json` sets
`test.runner`, the test project sets `EnableNUnitRunner`, and `Build.cs`'s `Test` runs `dotnet test --project`
after `Compile`. Fallout's stock `ITest` drives VSTest only (Fallout-build/Fallout#674), and MTP mode rejects
both its positional project argument and its `--logger trx`. `FixtureLifeCycle(InstancePerTestCase)` keeps a
fresh instance per test, and fixtures run one at a time, NUnit's default.

## Conventions

- **No mocking or assertion libraries.** Assertions are NUnit's own constraint model. HTTP is faked with the
  hand-rolled `StubHttpMessageHandler`, and the retry schedule runs on a manual `TimeProvider`.
- **Every string check is ordinal.** NUnit's `Does.Contain` and `Does.StartWith` compare by culture, and a
  culture-sensitive match on a key or a URL can pass for the wrong reason. Write
  `Contains.Substring(x).Using(StringComparison.Ordinal)`, or `.Using(...)` on the constraint.
- **A type missing from a `JsonSerializerContext` fails here**, and not only after an AOT publish, because the
  test project turns reflection-based serialization off too (D7).

## Fixtures

Fixtures are embedded resources captured live from sonarcloud.io. JSON cannot carry comments, so
`Fixtures/MANIFEST.md` holds each capture's URL and date. What a new one needs is in
`src/SonarQube.Mcp/Http/AGENTS.md`.

Almost every fixture comes from `quartznet_quartznet`. Six do not, on purpose. When they were captured that
project published no coverage report (it does now), so nothing there could produce a `lineHits`, a `conditions`
or a coverage-ranked component tree. It also has no failing pull request left, no new-code period on its main
branch, and no Java code for a rule that documents its fix per framework. The three coverage-bearing shapes, the
red quality gate and a branch's new-code period were captured anonymously from the public
`apache_creadur-rat`, and the rule-context issue from `jspwiki-builder`. They are response bodies, so the foreign
project key inside them is data and nothing in the code notices.

## Tests that guard a rule

These hold rules that are too easy to break silently to be left to review. When one fails, the change is wrong
or the rule has to change deliberately, in the file that records it.

- **`ToolInventoryTests`**: the tool names and annotations match the *Tool table*
  (`src/SonarQube.Mcp/Tools/AGENTS.md`), read from `tool.ProtocolTool.Annotations`, which is what a client
  receives, not from the attribute. Every tool method and every non-injected parameter has a `[Description]`.
- **`ReadOnlyModeTests`**: read-only mode removes tools instead of refusing calls (D23). It drives
  `McpServerSetup.ToolTypesFor`, the production selection, and asserts that the write class is still
  constructible, so the mode cannot be faked by breaking it.
- **`ToolSchemaTests`**: our resolver is first in the chain and the options are read-only (D6), `client`,
  `options` and `cancellationToken` never appear in a schema, every property is camelCase and described, and a
  paginated tool carries the whole envelope while an unpaginated one carries none of it.
- **`NoStdoutWritesTest`**: no `Console.Write*` outside `src/SonarQube.Mcp/Cli/` (hard rule 4).
- **`ApiParameterContractTests`**: every query key a client method sends is in a declared table, with a
  deliberately bogus parameter as a guard against the test going vacuous. Its live half checks that table against
  `api/webservices/list` as a subset, with an `UndocumentedButVerified` list for C5 and C11.
- **`AgentSkillTests`**: the shipped skill names every tool, and no tool that does not exist. Parameter names are
  excluded by reflection, so `sortByMetric` does not read as a missing tool. The frontmatter `name` equals the
  directory name and `description` stays within 1024 characters.
- **`PluginManifestTests`**: the marketplace lists this repository as its one plugin with `source: "./"`, the skill
  path has a `SKILL.md` behind it, the plugin `version` and the `dnx` pin are `CHANGELOG.md`'s version, and the
  credential surface matches `.mcp/server.json` placeholder for placeholder, except the one fixed value
  `SONARQUBE_MCP_SKILLS=off` (D31, D34).
- **`McpServerManifestTests`**: both versions in `.mcp/server.json` equal the changelog's top version, and its
  `identifier` equals `<PackageId>`. Nothing in the build reads the manifest back, so without this a released
  package could advertise an old version indefinitely.
- **`ToolArgumentNamesTests`**: every tool accepts exactly the argument names its published schema declares (D33). It
  serves the production registration (`McpServerSetup.AddServer`) over in-memory pipes to a real `McpClient`
  (`InMemorySession`), which is the only proof that the filter is registered at all.
- **`ServedSkillTests`, `ServedSkillOracleTests`**: the binary serves the repository's skill byte for byte, as the
  Skills package did (D34). `ServedSkillOracle.json` was recorded from the package build. Recording it again from
  the hand-written server would make it agree with itself.
- **`ToolPackageTests`**: the csproj's `ToolPackageRuntimeIdentifiers`, without `any`, equal `release.yml`'s matrix,
  the `any` fallback is there, and every leg uploads its package under the `tool-package-` name the publish job
  collects. A runtime in only one of the two lists would first show at release time.
- **`ResultBudgetTests`, `ResultEscapingTests`**: the `anthropic/maxResultSizeChars` declarations match a frozen table
  of four, and each of those tools, driven through `InMemorySession` at its default ceiling with captured rows, stays
  inside the bound it publishes (D35). `getDuplications`, which declares none, is driven at the largest answer its two
  caps allow (D37). The text block carries `< > & ' +` and non-ASCII characters as they are.
