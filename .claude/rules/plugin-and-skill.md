---
paths:
  - ".claude-plugin/**"
  - ".claude/skills/**"
  - ".mcp/**"
---

# The plugin, the shipped skill and the server manifest

## The skill

`.claude/skills/bitbucket-pull-requests/SKILL.md` is shipped to users and is the only copy. It reaches
them in four ways, all from that file: as a project skill in a checkout, through the Claude Code plugin,
through `npx skills add lahma/bitbucket-mcp` and `gh skill install`, which scan `.claude/skills/`, and
over MCP from the server itself (D26). It serves many models and clients, so write it for all of them.

It holds what neither the server's instructions nor a tool's description can, because each of those sees
one call: the order the calls go in, how to recover from a failure (555, an ambiguous `codeSnippet`, 403,
429), and when local git already has the answer. It does not repeat the tool schemas, which every session
has anyway, or the README, which is for people. A session pays for the body only when it starts Bitbucket
work; only the frontmatter `description` is always loaded. What a client needs before its first call
belongs in `ServerInstructions`.

`AgentSkillTests` and `ServedSkillTests` read the file, so run them after an edit.

## The plugin

- **The marketplace lists one plugin, with `source: "./"`.** An installed plugin cannot reach files
  outside its root, so any narrower source would need a second copy of the skill, or a symlink, which a
  Windows checkout without `core.symlinks` turns into a text file. The price is that an install copies
  the whole tracked tree, about 1.2 MB.
- **The `dnx` version is pinned.** Claude Code decides on updates by the plugin's `version`. With a
  floating package id, the server could change under a user whose plugin did not, and one release's skill
  would drive another release's tools.
- **`userConfig` prompts for exactly the variables in `.mcp/server.json`**, and a variable marked
  `isSecret` there is `sensitive` here; otherwise the secret is stored in `settings.json` in the clear.
- **The plugin fixes `CLAUDE_PLUGIN_OPTION_BITBUCKET_MCP_SKILLS` to `off`**, because it installs the skill
  itself and a client would list it twice. It keeps its own `skills` path because MCP skills are missing
  in `claude -p`, the Agent SDK, on Bedrock and Vertex, with API-key logins, and on Team and Enterprise
  plans until an admin enables them.

### D22: the manifest writes to `CLAUDE_PLUGIN_OPTION_*`, not to the plain variable names

An option the user leaves blank arrives as an empty string, not as unset. Mapped onto
`BITBUCKET_ACCESS_TOKEN`, it hid a value the user already had
([#4](https://github.com/lahma/bitbucket-mcp/issues/4)), and because three sign-in methods form a chain,
the server moved on to the next one without a word. `BitbucketMcpOptions.ReadConfigured` reads the
prefixed name first, takes blank as absent, and falls back to the plain name. The comment on
`PluginOptionPrefix` has the detail, and why `${user_config.KEY:-fallback}` makes the plugin fail to
load. `BITBUCKET_MCP_SKILLS` is the one fixed value: it is never blank, so it hides nothing, and under
the prefix it wins over the user's environment. `PluginManifestTests` allows no other.

## Validating

```powershell
claude plugin validate . --strict   # must end with "Validation passed"
claude plugin marketplace add .     # resolves it; remove it afterwards
```

`--strict` turns every warning into a failure. `ICON_MISSING` is not one of them: it is a check of the
plugin directory, and the validator says that it does not change the result. There is no icon on purpose,
because the first one submitted to the directory stays the plugin's listing icon for good, so the owner
chooses it: a square PNG of 512–2048 px, under 2 MB, at `.claude-plugin/icon.png`.
