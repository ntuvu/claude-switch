#!/usr/bin/env bash
# Tests for cs. Everything runs in a throwaway HOME with a stub claude binary,
# so your real Claude folders, logins and Keychain are never touched.
set -u
here=$(cd "$(dirname "$0")" && pwd)
CS="$here/../cs"
T=$(mktemp -d "${TMPDIR:-/tmp}/cs-test.XXXXXX") || exit 1
T=$(cd "$T" && pwd -P) || exit 1 # $TMPDIR ends in / on macOS; tidy the //
case $T in */cs-test.??????) ;; *) echo "unexpected temp dir: $T" >&2; exit 1 ;; esac
trap 'rm -rf "$T"' EXIT
export HOME="$T" CS_CLAUDE_BIN="$here/fake-claude"
unset CLAUDE_CONFIG_DIR CLAUDE_CODE_PLUGIN_CACHE_DIR CS_HOME CS_SHARED
cs() { bash "$CS" "$@" </dev/null 2>"$T/stderr"; }
pass=0 fail=0
ok()   { pass=$((pass + 1)); printf '  ok    %s\n' "$1"; }
bad()  { fail=$((fail + 1)); printf '  FAIL  %s\n' "$1"; }
check() { local d=$1; shift; if "$@"; then ok "$d"; else bad "$d"; fi; }
eq()   { [ "$1" = "$2" ] || { printf '        expected [%s] got [%s]\n' "$2" "$1"; return 1; }; }
lastlog() { tail -n 1 "$HOME/fake-claude.log"; }

# --- fixture: a shared ~/.claude and a second, separate folder ~/.claude2
mkdir -p ~/.claude/projects/p/memory ~/.claude/plugins ~/.claude2/projects/p/memory ~/.claude2/projects/q ~/.claude2/scripts ~/.claude2/sessions
echo '{"theme":"dark","env":{"X":"1"}}' >~/.claude/settings.json
echo '{"model":"opus","statusLine":{"type":"command"}}' >~/.claude2/settings.json
touch -t 202601010000 ~/.claude/settings.json
echo shared >~/.claude/projects/p/memory/MEMORY.md
echo old >~/.claude2/projects/p/memory/MEMORY.md
touch -t 202501010000 ~/.claude2/projects/p/memory/MEMORY.md
echo '{"s":2}' >~/.claude2/projects/p/session2.jsonl
echo '{"q":1}' >~/.claude2/projects/q/session3.jsonl
printf '%s\n' '{"display":"a","timestamp":1}' '{"display":"c","timestamp":3}' >~/.claude/history.jsonl
printf '%s\n' '{"display":"b","timestamp":2}' >~/.claude2/history.jsonl
echo 'print(1)' >~/.claude2/scripts/statusline.py
echo pid >~/.claude2/sessions/1.json
echo '{"hasCompletedOnboarding":true,"theme":"dark","userID":"u1","mcpServers":{"m1":{}},"projects":{"/p1":{"hasTrustDialogAccepted":true,"lastCost":1}},"oauthAccount":{"emailAddress":"one@example.com","organizationType":"claude_pro"}}' >~/.claude.json
echo '{"mcpServers":{"m2":{}},"projects":{"/p2":{"hasTrustDialogAccepted":true}},"oauthAccount":{"emailAddress":"two@example.com","organizationType":"claude_max"}}' >~/.claude2/.claude.json

echo "import"
n_before=$(find ~/.claude -type f | wc -l)
cs import c1 "$HOME//.claude/"
check "shared folder seen through // path" eval 'grep -q "the shared folder" "$T/stderr" || cs ls | grep -q "c1 .*one@example.com"'
check "shared folder left untouched"  eq "$(find ~/.claude -type f | wc -l)" "$n_before"
check "folder inside shared refused"  eval '! cs import bad ~/.claude/projects -y && test -f ~/.claude/projects/p/memory/MEMORY.md'
cs import c2 ~/.claude2 -y
check "projects is a link"            test -L ~/.claude2/projects
check "settings.json is a link"       test -L ~/.claude2/settings.json
check "scripts moved to shared"       test -f ~/.claude/scripts/statusline.py
check "sessions stay per profile"     test -f ~/.claude2/sessions/1.json
check "sessions merged"               test -f ~/.claude/projects/q/session3.jsonl
check "newer memory kept"             eq "$(cat ~/.claude/projects/p/memory/MEMORY.md)" shared
check "older memory backed up"        test -n "$(find ~/.claude-profiles/backups -name MEMORY.md)"
check "settings deep-merged"          eq "$(jq -c '[.theme,.model,.env.X]' ~/.claude/settings.json)" '["dark","opus","1"]'
check "history merged in order"       eq "$(jq -r .display ~/.claude/history.jsonl | tr -d '\n')" abc
check "MCP servers merged (shared)"   eq "$(jq -c '.mcpServers|keys' ~/.claude.json)" '["m1","m2"]'
check "MCP servers merged (profile)"  eq "$(jq -c '.mcpServers|keys' ~/.claude2/.claude.json)" '["m1","m2"]'
check "trusted folders merged"        eq "$(jq -c '.projects|keys' ~/.claude2/.claude.json)" '["/p1","/p2"]'
check "ls shows both accounts"        eval 'cs ls | grep -q "c2 .*two@example.com .*max"'

echo "launch"
FAKE_RC=7 cs c2 --resume abc; rc=$?
check "exit code passed through"      eq "$rc" 7
check "profile env set"               eval 'lastlog | grep -q "CONFIG_DIR=$HOME/.claude2 PROFILE=c2 PLUGINS=$HOME/.claude/plugins ARGS=--resume abc"'
CLAUDE_CONFIG_DIR=/elsewhere cs c1 -p hi
check "default folder runs unset"     eval 'lastlog | grep -q "CONFIG_DIR=<unset> PROFILE=c1 PLUGINS=<unset> ARGS=-p hi"'
cs -c
check "cs -c uses current profile"    eval 'lastlog | grep -q "PROFILE=c1 .*ARGS=-c"'

echo "changes made during a session"
FAKE_ACTION='sleep 1
  jq ".model=\"sonnet\"" "$cfg/settings.json" >"$cfg/s.tmp" && rm "$cfg/settings.json" && mv "$cfg/s.tmp" "$cfg/settings.json"
  jq ".mcpServers.m3={} | .projects[\"/p3\"].hasTrustDialogAccepted=true" "$pj" >"$pj.t" && mv "$pj.t" "$pj"
  mkdir -p "$cfg/todos" && echo t >"$cfg/todos/1.json"' cs c2
check "replaced settings re-linked"   test -L ~/.claude2/settings.json
check "settings change shared"        eq "$(jq -r .model ~/.claude/settings.json)" sonnet
check "new folder adopted + linked"   eval 'test -L ~/.claude2/todos && test -f ~/.claude/todos/1.json'
check "new MCP server shared"         eq "$(jq -c '.mcpServers|keys' ~/.claude.json)" '["m1","m2","m3"]'
check "new trust shared"              eval 'jq -e ".projects[\"/p3\"].hasTrustDialogAccepted" ~/.claude.json >/dev/null'

echo "arrow-key menu"
if command -v expect >/dev/null 2>&1; then
  menu() { # keys (Tcl string) -> profile that was started
    : >"$HOME/fake-claude.log"
    TERM=xterm-256color expect -c "set timeout 5; spawn bash $CS; expect quit; send -- \"$1\"; expect eof" >/dev/null 2>&1
    tail -n 1 "$HOME/fake-claude.log" | sed -n 's/.*PROFILE=\([^ ]*\).*/\1/p'
  }
  bash "$CS" use c1 >/dev/null
  check "Enter starts current"        eq "$(menu '\r')" c1
  check "Down + Enter"                eq "$(menu '\033\[B\r')" c2
  check "Up wraps to the last"        eq "$(bash "$CS" use c1 >/dev/null; menu '\033\[A\r')" c2
  check "app-mode arrows (ESC O B)"   eq "$(bash "$CS" use c1 >/dev/null; menu '\033OB\r')" c2
  check "j/k move"                    eq "$(bash "$CS" use c1 >/dev/null; menu 'jjk\r')" c2
  check "digit jumps"                 eq "$(menu '1')" c1
  check "q quits"                     eq "$(menu 'q')" ""
  check "Esc quits"                   eq "$(menu '\033')" ""
  check "TERM=dumb uses typed prompt" eval '[ "$(TERM=dumb expect -c "spawn bash $CS; expect Profile:; send 2\r; expect eof" >/dev/null 2>&1; lastlog | sed -n "s/.*PROFILE=\([^ ]*\).*/\1/p")" = c2 ]'
  # Ctrl-C in the menu, then read the same terminal's settings: echo must be back on
  out=$(TERM=xterm-256color expect -c "set timeout 5; spawn bash -c {trap 'stty -a' EXIT; bash $CS}; expect quit; send \003; expect eof" 2>&1)
  check "Ctrl-C restores the terminal" eval 'printf "%s" "$out" | tr -d "\r" | grep -qE "(^| )echo( |$)"'
else
  echo "  skip  (expect not installed)"
fi

echo "add / rename / rm"
cs add c3 --email three@example.com
d3=~/.claude-profiles/accounts/c3
check "profile folder created"        test -d "$d3"
check "signed in"                     eval 'jq -e ".oauthAccount.emailAddress==\"three@example.com\"" "$d3/.claude.json" >/dev/null'
check "no account data seeded"        eq "$(jq -c '[.userID, .projects["/p1"].lastCost]' "$d3/.claude.json")" '[null,null]'
check "onboarding + MCP seeded"       eq "$(jq -c '[.hasCompletedOnboarding, (.mcpServers|keys)]' "$d3/.claude.json")" '[true,["m1","m2","m3"]]'
check "shared items linked"           eval 'test -L "$d3/projects" && test -L "$d3/todos"'
cs rename c3 work
check "rename keeps folder"           eval 'cs ls | grep -q "work .*three@example.com"'
check "reserved name rejected"        eval '! cs add add'
check "bad name rejected"             eval '! cs add "a b"'
check "unknown profile fails"         eval '! cs nope'
eval "$(bash "$CS" env work 2>/dev/null)"
check "env exports folder"            eq "${CLAUDE_CONFIG_DIR:-}" "$d3"
unset CLAUDE_CONFIG_DIR CLAUDE_CODE_PLUGIN_CACHE_DIR CS_PROFILE
cs rm work -y
check "rm moves folder to trash"      eval '! test -e "$d3" && ls ~/.claude-profiles/trash | grep -q "^work-"'
check "rm keeps shared data"          test -f ~/.claude/projects/q/session3.jsonl
check "shared folder can't be rm'd"   eval '! cs rm c1 -y'
cs rm c2 -y
check "imported folder left in place" test -f ~/.claude2/.claude.json
check "only c1 left"                  eq "$(bash "$CS" _names)" c1

echo
echo "$pass passed, $fail failed"
[ "$fail" -eq 0 ]
