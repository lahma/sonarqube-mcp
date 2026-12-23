# The server process

Startup, configuration, the CLI modes, the serializer options and the project file. `Http/` and `Tools/`
have files of their own.

## Shape

**D1. One production project**, `src/SonarQube.Mcp` (Exe), and one test project. Testability comes from
`InternalsVisibleTo`.

**D2. The binary is `sonarqube-mcp`** (`AssemblyName`) and the root namespace is `SonarQube.Mcp`. The
NuGet package id is the one name that differs (D17, `build/AGENTS.md`).

**D3. A bare `ServiceCollection`, not `Host.CreateApplicationBuilder`.** The SDK registers `McpServer` as
a singleton, and resolving it and calling `RunAsync()` is the SDK's own AOT test-app shape. It keeps
configuration providers, metrics and lifetime machinery out of the cold start.
`PosixSignalRegistration` handles SIGINT and SIGTERM.

**D8. Tool methods are static**, with `SonarApiClient` and `SonarQubeMcpOptions` as plain parameters 0
and 1. DI binds them through `IServiceProviderIsService` and leaves them out of the schema. That avoids
an instance per call and makes a tool directly unit-testable.

**D23. Read-only mode is the absence of a registration.** `SONARQUBE_MCP_READ_ONLY` makes
`McpServerSetup.ToolTypesFor` return three tool classes instead of four, so the five write tools never
appear in `tools/list`. It is not a check inside a tool: a model must not be able to propose a call the
server would then refuse. `SmokeTest`'s read-only leg is the end-to-end proof.

Register each tool class with its own `WithTools<T>(jsonOptions)`. `WithToolsFromAssembly()` is not
AOT-safe (IL2026).

## JSON

**D6. `SonarToolJsonContext` goes first** in the `TypeInfoResolverChain`: the chain is cleared, ours is
added, the SDK resolver second, then `MakeReadOnly()`, so JIT and AOT resolve identically.
`SonarWireJsonContext`, the API's own shapes, is never chained into the MCP options. The wire vocabulary
and the tool vocabulary are different languages, and a shared resolver would let one leak into the other.

**D7. `JsonSerializerIsReflectionEnabledByDefault=false` in the server and in the test project**, so a
missing `[JsonSerializable]` fails in `dotnet test` and not only after an AOT publish.

There is one `JsonConverter` in the codebase, `SonarDateTimeOffsetConverter`, because SonarQube sends
`2026-08-10T20:26:06+0000` and `System.Text.Json` wants `+HH:mm`. It is applied by attribute, which is
what the source generator can see.

## Project file

**D9. No `RuntimeIdentifiers`**: it would pull ILCompiler packs per RID on every restore. The RID list
lives in the release matrix and in `ToolPackageRuntimeIdentifiers`, which only shapes the tool packages
(D17) and restores nothing per RID. `ToolPackageTests` keeps the two equal, and a RID reaches publish and
pack through `-r`.

**D10. No `PublishSingleFile`**: AOT ignores it.

## Configuration

**D12. Environment variables only, and `FromEnvironment` never throws.** `SonarQubeMcpOptions` is read
once, in `RunStdioAsync`. A malformed or out-of-range value falls back to its documented default and is
reported on stderr, because a server that refuses to start leaves the client with a dead process and no
channel to complain on. Each fallback is a `RejectedValue`, which `RunStdioAsync` logs as one warning and
`status` lists. A rejection echoes the value, so only a variable the server parses can be rejected. The
token, the organization and the default project are free strings that are never validated, and a refused
`SONARQUBE_URL` has its user-info masked. There is no config file, no
`Microsoft.Extensions.Configuration` and no command-line configuration.

**D13. A static user token, and nothing else.** No OAuth, no device flow and no token cache, so no
`login`/`logout` and no `System.Security.Cryptography.ProtectedData`. `AuthenticationHandler` attaches the
token as `Authorization: Bearer` per request and never on `DefaultRequestHeaders`, so a request the
pipeline issues for its own reasons cannot carry the credential by default. A 401 is not retried: a
static token that was rejected once will be rejected again.

**D14. `SONARQUBE_URL` is allowlisted, not merely parsed.** It takes `https` only, and the host must be
`sonarcloud.io`, `www.sonarcloud.io` or `sonarqube.us`. Anything else falls back to the default (D12).
This makes "Cloud only" a property of the binary, and keeps a token from going to another host.

**D31. The plugin writes to `CLAUDE_PLUGIN_OPTION_*`, never to the plain variable names.** A Claude Code
plugin manifest substitutes `${user_config.KEY}` with the option's value, and an option the user never
filled in becomes the **empty string** instead of being omitted. Mapped onto `SONARQUBE_TOKEN`, it would
set that variable to `""` in the child process and shadow what the user's environment already said.
`SonarQubeMcpOptions` therefore reads `CLAUDE_PLUGIN_OPTION_<NAME>` first, treats blank as absent, and
falls back to `<NAME>`. The prefix is Claude Code's own convention. Going back to the plain names looks
like a simplification and is not: `PluginManifestTests` fails, and the runtime symptom is a
`404 Project doesn't exist` on a project key that was correct (issue #1).

The manifest's one entry that is not a placeholder, `CLAUDE_PLUGIN_OPTION_SONARQUBE_MCP_SKILLS: "off"`
(D34), takes the prefix too. A fixed value is never blank and cannot shadow anything, but under the prefix
it is read first and wins over the user's environment. `PluginManifestTests` names it as the only fixed
setting and fails on any other literal, so no credential can become a value every install shares.

## CLI

**D15. The CLI modes are in the same binary**, dispatched on argv with hand-rolled parsing: `serve` (the
default with no arguments), `status`, `version` and `help`. `status` is the whole support surface: it
prints what the server would use and probes the credential. C4 (`Http/AGENTS.md`) says why the probe reads
a project as well.
