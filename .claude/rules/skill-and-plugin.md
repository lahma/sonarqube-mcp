---
paths:
  - ".claude/skills/**"
  - ".claude-plugin/**"
  - ".mcp/server.json"
  - "src/SonarQube.Mcp/Tools/ServedSkill.cs"
  - "tests/SonarQube.Mcp.Tests/AgentSkillTests.cs"
  - "tests/SonarQube.Mcp.Tests/PluginManifestTests.cs"
  - "tests/SonarQube.Mcp.Tests/Tools/ServedSkill*"
---

# The shipped skill and the plugin

## One file, installed four ways

`.claude/skills/sonarqube-code-quality/SKILL.md` is an [Agent Skill](https://agentskills.io) shipped with
the repository. It is the **only** copy, and everything that installs it installs that file:

- **Claude Code, in a checkout** loads it as a project skill.
- **Claude Code, anywhere else**, installs it with the plugin, whose `skills` path points at it.
- **Other tools** use `npx skills add lahma/sonarqube-mcp` or `gh skill install`. Both scan
  `.claude/skills/` in this repository and write to the location the target agent uses, so Codex, Gemini
  CLI, Cursor and Copilot need no second copy. For the same reason a skill for maintainers cannot live in
  that directory: it would be installed for users.
- **A client that loads MCP skills** gets it from the server itself (D34).

It is written for every model and client that uses the server. What belongs in it, and what belongs in
`ServerInstructions` or a parameter description instead, is *The budget of attention* in
[`src/SonarQube.Mcp/Tools/AGENTS.md`](../../src/SonarQube.Mcp/Tools/AGENTS.md#the-budget-of-attention).
`AgentSkillTests` fails on a tool the skill never mentions and on a name no tool answers to.

## D34. The skill is also served over MCP, by hand

The server declares the `io.modelcontextprotocol/skills` extension (SEP-2640) and the `resources`
capability, answers `skills/list` and `skills/get` with raw request handlers, and serves
`skill://sonarqube-code-quality/SKILL.md` through the core SDK's `resources/list` and `resources/read`
handlers (`ServedSkill`). An unknown skill or file is -32602. The project file embeds the repository's own
file, linked and not copied, so the binary serves the playbook written for its own tools.

- **Who it reaches:** users who install the server and nothing else, with `dnx`, `claude mcp add`, an
  `.mcp.json` or VS Code. Claude Code loads MCP skills from v2.1.331, only over protocol 2026-07-28, and
  lists this one as `<server>:sonarqube-code-quality`. VS Code has them on by default since 1.147.
- **The switch:** `SONARQUBE_MCP_SKILLS=off`, or any false spelling `SONARQUBE_MCP_READ_ONLY` accepts,
  registers none of it, so neither the extension nor `resources` is declared. It is on by default, and an
  unrecognised value keeps it on (D12).
- **The plugin turns it off**, because it installs the same file as a plugin skill and the client would
  list it twice. The plugin keeps its own `skills` path, because MCP skills are not loaded by `claude -p`,
  the Agent SDK, Bedrock, Vertex or an API-key login, nor on a Team or Enterprise plan until an admin
  enables them. The switch is the plugin's one fixed setting; D31 (`src/SonarQube.Mcp/AGENTS.md`) says why it
  takes the `CLAUDE_PLUGIN_OPTION_` prefix.
- **Not through the SDK's Skills package.** The package registers its files through the SDK's
  function-based resource binding, and that path alone costs the Native AOT binary 2.3 MB for every user,
  whether or not the skill is served. The hand-written server costs a few tens of KB
  (*Package budget changes*, 2026-11-28, `build/AGENTS.md`).
- **The package stays in the tests and keeps the hand-written answers honest.** `ServedSkillOracleTests`
  holds every 2026-07-28 answer to the one the package gave, recorded before the switch. The single
  difference is `resources: {}` instead of `{"listChanged": true}`, because the list is one file that never
  changes. The package's client, `SkillVerifier` and frontmatter reader check the rest.
- **The frontmatter reader handles exactly the forms the shipped file uses** and refuses anything else, so
  an edit that needs real YAML fails every test that starts the server, instead of serving something a host
  reads differently.
- **The raw request handlers are experimental** (`MCPEXP002`). The warning is suppressed around their one
  use, so any other experimental API still fails the build.

## The plugin and its marketplace

`.claude-plugin/marketplace.json` lists one plugin whose `source` is `"./"`, the repository root. An
installed plugin cannot reference files outside its own root, so a narrower source would force a second copy
of `SKILL.md`, or a symlink that a Windows checkout without `core.symlinks` turns into a text file.
`.claude-plugin/plugin.json` names `./.claude/skills/sonarqube-code-quality` directly, and bundles the MCP
server (`dnx mcp-sonarqube@{version} --yes`: the NuGet id, D17, not the plugin's name), so one
`/plugin install` delivers both.

- **The `dnx` pin is explicit, never floating.** Claude Code keys plugin updates off the plugin `version`. A
  floating package id would let the server change under a user whose plugin version never moved, pairing one
  release's skill with another release's tools. `PluginManifestTests` asserts that the pin, the plugin
  `version` and `CHANGELOG.md` agree. The package id is read out of `.mcp/server.json`, which
  `McpServerManifestTests` pins to `<PackageId>`, so it is written down once.
- **The credential surface is derived, not restated.** `userConfig` declares one prompt per environment
  variable in `.mcp/server.json`, and the `env` block wires each one through `${user_config.…}`. The test
  asserts that the two agree, including that a variable marked `isSecret` is marked `sensitive`: an unmarked
  secret is written to `settings.json` in the clear, and a mistyped placeholder reaches the server as a
  literal credential instead of failing.

`claude plugin validate .` checks both manifests and is non-interactive. Expect two warnings: `CLAUDE.md` at
the plugin root is not loaded as plugin context (the plugin root is the repository root), and the plugin has
no listing icon. That is why `--strict` is not the check. Anything beyond those two is a real finding.
`claude plugin marketplace add .` shows that the marketplace resolves as well; it adds it to your own
configuration, so remove it afterwards.
