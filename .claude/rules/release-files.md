---
paths:
  - ".github/workflows/**"
  - "CHANGELOG.md"
  - "Directory.Packages.props"
  - "Directory.Build.props"
  - "**/*.csproj"
  - "global.json"
  - ".mcp/server.json"
---

This file takes part in the build, the packages or a release. What governs it is in
[`build/AGENTS.md`](../../build/AGENTS.md), which does not load by itself from here: read it before you edit.
It says which workflows are generated, what a new package needs, why the SDK and the versions are where they
are, and how a release is cut.
