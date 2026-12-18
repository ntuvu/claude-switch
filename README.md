# claude-switch (`cs`)

Run several Claude Code accounts on one Mac and switch between them with one command. Every account (a **profile**) shares the same sessions, memory, `CLAUDE.md`, settings, history, plugins, skills, agents and commands, so changing account changes nothing else.

```
$ cs
    PROFILE        ACCOUNT                              PLAN   FOLDER
❯ * c1             me@example.com                       pro    ~/.claude
    c2             me.work@example.com                  pro    ~/.claude-profiles/accounts/c2
↑/↓ move · Enter start · 1-9 jump · a add · d delete · q quit
```

## Install

Needs macOS, [Claude Code](https://code.claude.com) and `jq` (`brew install jq`).

```sh
git clone https://github.com/ntuvu/claude-switch.git
cd claude-switch && ./install.sh          # copies cs to ~/.local/bin
```

Or copy the single file `cs` anywhere on your `PATH`.

For tab completion of profile names in zsh, add this to `~/.zshrc` after `compinit`:

```sh
eval "$(cs completion)"
```

## Usage

| Command | What it does |
| --- | --- |
| `cs` | Menu of profiles: ↑/↓ (or j/k) to move, Enter to start, 1–9 to jump, `a` add, `d` delete, `q`/Esc quit |
| `cs <profile> [args]` | Start Claude with that account: `cs c1`, `cs c2 -c`, `cs c2 --resume` |
| `cs -c`, `cs --resume …` | Start the current profile with those Claude options |
| `cs add [name] [--email you@x.com]` | New profile, then browser sign-in |
| `cs ls` | List profiles (`*` = current) |
| `cs status [profile…]` | Ask Claude Code who each profile is signed in as |
| `cs use <profile>` | Make a profile current without starting Claude |
| `cs rename <old> <new>` | Rename a profile; it stays signed in |
| `cs rm <profile> [-y]` | Sign out and delete a profile |
| `cs login <profile>` / `cs logout <profile>` | Sign in again, or sign out |
| `cs import <name> <dir>` | Turn an existing Claude folder into a profile |
| `cs sync` | Re-link every profile to the shared folder |
| `eval "$(cs env <profile>)"` | Make plain `claude` in this shell use that profile |

Your existing `~/.claude` (the folder plain `claude` uses) can be a profile too: `cs import c1 ~/.claude`.

**Signing in:** `cs add` and `cs login` sign in through your browser's current claude.ai session. If the browser is signed in to a different account, sign out there first or open the sign-in link in a private window.

## How it works

- **Separate logins.** Each profile is its own `CLAUDE_CONFIG_DIR`. Claude Code names the Keychain item that holds the login (`Claude Code-credentials-<hash of folder>`) and finds `.claude.json` from that folder, so each profile has its own login. Two accounts can even run at the same time.
- **Shared data.** Everything else in a profile folder is a symlink into the shared folder, `~/.claude`. That's why every profile sees the same sessions, memory and settings.
- **What each profile keeps for itself:** `.claude.json`, `.credentials.json`, `backups`, `cache`, `statsig`, `state` and `sessions`. These hold the login and account-specific caches.
- **MCP servers and trusted folders** live in `.claude.json`, so `cs` copies them between the shared `~/.claude.json` and the profile's own on every launch and exit.
- **Self-repair.** If Claude Code replaces a link with a real file (for example a settings write), or creates a new folder, `cs` merges it into the shared folder and re-links it when the session ends.
- **Imports and backups.** `cs import` merges the folder's data into `~/.claude`, and the newer file wins any conflict. `history.jsonl` is merged line by line, and on import `settings.json` is deep-merged. Anything that loses a conflict is kept in `~/.claude-profiles/backups/`.
- **Deleting.** `cs rm` signs the profile out, removes its Keychain item and moves its folder to `~/.claude-profiles/trash/`. Shared data is never deleted. For an imported folder, it only unregisters the profile and leaves the folder in place.

| Setting | Default | Meaning |
| --- | --- | --- |
| `CS_HOME` | `~/.claude-profiles` | Profile registry and new profile folders |
| `CS_SHARED` | `~/.claude` | Shared Claude folder |
| `CS_CLAUDE_BIN` | `claude` | Claude Code executable |
| `CS_LOCAL_ITEMS` | see above | Items kept per profile |
| `CS_SIMPLE` | `0` | `1` = typed prompt instead of the arrow-key menu (also used when `TERM=dumb`) |

Claude Code also gets `CS_PROFILE=<name>`, for status lines or hooks.

## Tests

```sh
tests/run.sh
```

The tests run against a throwaway `HOME` with a stub `claude`, so they never touch your real config or logins.

## License

MIT
