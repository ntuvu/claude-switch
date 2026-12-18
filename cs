#!/usr/bin/env bash
# cs — Claude Switch
#
# Run many Claude Code accounts side by side. Every profile is one account,
# and all profiles share the same sessions, memory, settings, history,
# plugins, skills, agents and commands.
#
# How it works
#   * Each profile is its own CLAUDE_CONFIG_DIR. Claude Code keys its login
#     (macOS Keychain item "Claude Code-credentials-<hash of folder>") and its
#     .claude.json on that folder, so every profile has its own account.
#   * Everything else in a profile folder is a symlink into the shared folder,
#     ~/.claude, which is also the folder plain `claude` uses.
#   * User-scope MCP servers and trusted folders live in .claude.json; cs copies
#     them between the shared .claude.json and the profile's on each launch.
#
# Settings (environment)
#   CS_HOME        where cs keeps profiles and its registry  (~/.claude-profiles)
#   CS_SHARED      the shared Claude folder                  (~/.claude)
#   CS_CLAUDE_BIN  the claude executable                     (claude)

set -u

CS_HOME="${CS_HOME:-$HOME/.claude-profiles}"
CS_SHARED="${CS_SHARED:-$HOME/.claude}"
CLAUDE_BIN="${CS_CLAUDE_BIN:-claude}"
# Items that stay private to each profile: login state and account caches.
CS_LOCAL_ITEMS="${CS_LOCAL_ITEMS:-.claude.json .claude.json.backup .credentials.json backups cache statsig state sessions .DS_Store}"

abs_dir() { (cd "$1" 2>/dev/null && pwd); }
CS_SHARED=$(abs_dir "$CS_SHARED" || printf '%s' "$CS_SHARED") # tidy: no // or trailing /

REG="$CS_HOME/profiles.tsv"   # name <TAB> folder
CUR="$CS_HOME/current"        # profile that Enter / `cs -c` uses
RESERVED=" a d q add new rm remove delete del ls list import rename mv use login logout status sync env help completion _names "

# Keys copied from the shared .claude.json into a new profile, so it skips
# onboarding and knows your MCP servers and trusted folders. No account data.
SEED_KEYS='["hasCompletedOnboarding","lastOnboardingVersion","theme","mcpServers","projects","autoUpdates","autoUpdatesProtectedForNative","installMethod","lastReleaseNotesSeen","hasSeenTasksHint","copyFullResponse","copyOnSelect","claudeInChromeDefaultEnabled","officialMarketplaceAutoInstallAttempted","officialMarketplaceAutoInstalled","editorMode","verbose","preferredNotifChannel","shiftEnterKeyBindingInstalled","hasIdeOnboardingBeenShown","bypassPermissionsModeAccepted","hasSeenAutoModeEntryWarning"]'
PROJECT_KEYS='["allowedTools","hasTrustDialogAccepted","mcpServers","enabledMcpjsonServers","disabledMcpjsonServers","enabledMcpServers","disabledMcpServers","hasClaudeMdExternalIncludesApproved","hasClaudeMdExternalIncludesWarningShown"]'

if [ -t 2 ]; then
  B=$'\033[1m' D=$'\033[2m' G=$'\033[32m' Y=$'\033[33m' R=$'\033[31m' C=$'\033[36m' N=$'\033[0m'
else
  B='' D='' G='' Y='' R='' C='' N=''
fi

say()  { printf '%s\n' "$*"; }
info() { printf '%s\n' "${D}cs: $*${N}" >&2; }
warn() { printf '%s\n' "${Y}cs: $*${N}" >&2; }
die()  { printf '%s\n' "${R}cs: $*${N}" >&2; exit 1; }
tildify() { case $1 in "$HOME"/*) printf '~/%s' "${1#"$HOME"/}" ;; *) printf '%s' "$1" ;; esac; }
need_jq() { command -v jq >/dev/null 2>&1 || die "jq is required (brew install jq)"; }

ask() { # ask "prompt" -> answer on stdout
  local a=''
  [ -r /dev/tty ] || return 1
  printf '%s' "$1" >/dev/tty
  IFS= read -r a </dev/tty || return 1
  printf '%s' "$a"
}
confirm() {
  [ "${CS_YES:-0}" = 1 ] && return 0
  [ -t 0 ] || die "confirmation needed; re-run with -y"
  case $(ask "$1 [y/N] ") in y|Y|yes|Yes|YES) return 0 ;; esac
  return 1
}

# ---------------------------------------------------------------- folders --

phys() { (cd "$1" 2>/dev/null && pwd -P) || printf '%s' "$1"; } # real path, symlinks resolved
same_dir() { [ "$(phys "$1")" = "$(phys "$2")" ]; }
is_default_dir() { same_dir "$1" "$HOME/.claude"; }
is_shared() { same_dir "$1" "$CS_SHARED"; }
json_of() {
  if is_default_dir "$1"; then printf '%s' "$HOME/.claude.json"; else printf '%s' "$1/.claude.json"; fi
}
keychain_service() {
  if is_default_dir "$1"; then printf 'Claude Code-credentials'
  else printf 'Claude Code-credentials-%s' "$(printf '%s' "$1" | shasum -a 256 | cut -c1-8)"; fi
}

# --------------------------------------------------------------- registry --

reg_init()  { mkdir -p "$CS_HOME" && chmod 700 "$CS_HOME"; [ -f "$REG" ] || : >"$REG"; }
reg_names() { [ -f "$REG" ] && awk -F'\t' 'NF>=2 {print $1}' "$REG"; }
reg_get()   { [ -f "$REG" ] && awk -F'\t' -v n="$1" '$1==n {print $2; exit}' "$REG"; }
reg_has()   { [ -n "$1" ] && [ -n "$(reg_get "$1")" ]; }
reg_by_dir(){ [ -f "$REG" ] && awk -F'\t' -v d="$1" '$2==d {print $1; exit}' "$REG"; }
reg_write() { # awk program and args; rewrites the registry atomically
  reg_init
  local tmp; tmp=$(mktemp "$REG.XXXXXX") || die "cannot write $REG"
  awk -F'\t' -v OFS='\t' "$@" "$REG" >"$tmp" && mv -f "$tmp" "$REG"
}
reg_put()    { reg_write -v n="$1" -v d="$2" '$1!=n {print} END {print n, d}'; }
reg_del()    { reg_write -v n="$1" '$1!=n'; }
reg_rename() { reg_write -v o="$1" -v n="$2" '$1==o {$1=n} {print}'; }

cur_get() { local c; [ -f "$CUR" ] && c=$(cat "$CUR") && reg_has "$c" && printf '%s' "$c"; }
cur_set() { reg_init; printf '%s\n' "$1" >"$CUR"; }

check_name() {
  case $1 in
    '' | -* | .* | *[!A-Za-z0-9._-]*) die "invalid profile name '$1' (use letters, digits, . _ -)" ;;
  esac
  case $RESERVED in *" $1 "*) die "'$1' is a cs command; pick another name" ;; esac
}

need_profile() { # name -> dir on stdout
  local dir; dir=$(reg_get "$1")
  [ -n "$dir" ] || die "no profile '$1' (see: cs ls)"
  [ -d "$dir" ] || die "profile '$1' points to a missing folder: $dir"
  printf '%s' "$dir"
}

profile_info() { # dir -> "email<TAB>plan"
  local pj; pj=$(json_of "$1")
  if [ -f "$pj" ]; then
    jq -r '[ (.oauthAccount.emailAddress // "(not signed in)"),
             ((.oauthAccount.organizationType // "-") | tostring | sub("^claude_"; "")) ] | @tsv' \
      "$pj" 2>/dev/null && return
  fi
  printf '(not signed in)\t-\n'
}

# ------------------------------------------------------- sharing (links) --

is_local() { case " $CS_LOCAL_ITEMS " in *" $1 "*) return 0 ;; esac; return 1; }

merge_dir() { # move files from profile dir $1 into shared dir $2; newer wins
  local from=$1 to=$2 bk=$3 rel f t
  (cd "$from" && find . \( -type f -o -type l \) -print) | while IFS= read -r rel; do
    rel=${rel#./} f="$from/$rel" t="$to/$rel"
    if [ -d "$t" ] && [ ! -L "$t" ]; then
      continue
    elif [ ! -e "$t" ] && [ ! -L "$t" ]; then
      mkdir -p "$(dirname "$t")" && mv "$f" "$t"
    elif cmp -s "$f" "$t"; then
      rm -f "$f"
    elif [ "$f" -nt "$t" ]; then
      mkdir -p "$bk/replaced-in-shared/$(dirname "$rel")" &&
        mv "$t" "$bk/replaced-in-shared/$rel" && mv "$f" "$t"
    fi # else: the profile's older copy stays and goes to the backup
  done
  find "$from" -depth -type d -empty -delete 2>/dev/null
  return 0
}

merge_file() { # profile file $1 into shared file $2
  local f=$1 t=$2 bk=$3 item=$4 mode=$5 tmp old new
  if cmp -s "$f" "$t" || [ ! -s "$f" ]; then rm -f "$f"; return; fi
  if [ ! -s "$t" ]; then mv -f "$f" "$t"; return; fi
  mkdir -p "$bk/shared" "$bk/profile"
  cp -p "$t" "$bk/shared/$item"
  if [ "$item" = history.jsonl ]; then
    tmp=$(mktemp "$t.cs.XXXXXX")
    awk '!seen[$0]++' "$t" "$f" >"$tmp.u"
    jq -cs 'sort_by(.timestamp // 0)[]' "$tmp.u" >"$tmp" 2>/dev/null || cp "$tmp.u" "$tmp"
    rm -f "$tmp.u"
    mv -f "$tmp" "$t"
    mv -f "$f" "$bk/profile/$item"
  elif [ "$item" = settings.json ] && [ "$mode" = import ] &&
    jq -e 'type=="object"' "$f" >/dev/null 2>&1 && jq -e 'type=="object"' "$t" >/dev/null 2>&1; then
    if [ "$f" -nt "$t" ]; then old=$t new=$f; else old=$f new=$t; fi
    tmp=$(mktemp "$t.cs.XXXXXX")
    if jq -s '.[0] * .[1]' "$old" "$new" >"$tmp"; then mv -f "$tmp" "$t"; else rm -f "$tmp"; fi
    mv -f "$f" "$bk/profile/$item"
  elif [ "$f" -nt "$t" ]; then
    cp -p "$f" "$bk/profile/$item"
    mv -f "$f" "$t"
  else
    mv -f "$f" "$bk/profile/$item"
  fi
}

# Make every shareable item in profile folder $1 a link into the shared folder.
# Real files found in the profile (first import, or a file Claude Code replaced
# instead of writing through the link) are merged into the shared folder first;
# anything that loses a conflict is kept under $CS_HOME/backups.
link_profile() {
  local dir=$1 mode=${2:-sync} label=${3:-sync} item src dst bk
  is_shared "$dir" && return 0
  [ -d "$dir" ] || die "missing profile folder: $dir"
  mkdir -p "$CS_SHARED"
  local pd ps
  pd=$(phys "$dir") ps=$(phys "$CS_SHARED")
  case "$pd/" in "$ps"/*) die "refusing to link $dir: it is inside the shared folder $CS_SHARED" ;; esac
  case "$ps/" in "$pd"/*) die "refusing to link $dir: the shared folder $CS_SHARED is inside it" ;; esac
  bk="$CS_HOME/backups/$(date +%Y%m%d-%H%M%S)-$label"
  shopt -s dotglob nullglob
  for dst in "$dir"/*; do
    item=${dst##*/}
    is_local "$item" && continue
    [ -L "$dst" ] && continue
    src="$CS_SHARED/$item"
    if [ ! -e "$src" ] && [ ! -L "$src" ]; then
      mv "$dst" "$src" || continue
      info "shared: moved $item into $(tildify "$CS_SHARED")"
    elif [ -d "$dst" ] && [ -d "$src" ]; then
      merge_dir "$dst" "$src" "$bk/$item"
      if [ -e "$dst" ]; then
        mkdir -p "$bk/profile" && mv "$dst" "$bk/profile/$item"
        info "shared: merged $item/ (older conflicting files kept in $(tildify "$bk"))"
      else
        info "shared: merged $item/"
      fi
    elif [ -f "$dst" ] && [ -f "$src" ]; then
      merge_file "$dst" "$src" "$bk" "$item" "$mode"
      [ -d "$bk" ] && info "shared: merged $item (previous copies in $(tildify "$bk"))" || info "shared: merged $item"
    else
      mkdir -p "$bk/profile" && mv "$dst" "$bk/profile/$item"
      warn "$item: profile and shared copies differ in type; kept the shared one (profile copy in $(tildify "$bk"))"
    fi
    [ -e "$dst" ] || [ -L "$dst" ] || ln -s "$src" "$dst"
  done
  for src in "$CS_SHARED"/*; do
    item=${src##*/}
    is_local "$item" && continue
    dst="$dir/$item"
    if [ -L "$dst" ]; then
      [ "$(readlink "$dst")" = "$src" ] || { rm -f "$dst" && ln -s "$src" "$dst"; }
    elif [ ! -e "$dst" ]; then
      ln -s "$src" "$dst"
    fi
  done
  for dst in "$dir"/*; do # drop links to shared items that are gone
    if [ -L "$dst" ] && [ ! -e "$dst" ]; then
      case $(readlink "$dst") in "$CS_SHARED"/*) rm -f "$dst" ;; esac
    fi
  done
  shopt -u dotglob nullglob
}

# ------------------------------------------- .claude.json (MCP, trusts) --

jq_update() { # file jq-args... ; replaces file only if the content changed
  local file=$1 tmp; shift
  [ -f "$file" ] || return 0
  tmp=$(mktemp "$file.cs.XXXXXX") || return 0
  if jq "$@" "$file" >"$tmp" 2>/dev/null && [ -s "$tmp" ] &&
    [ "$(jq -cS . "$file" 2>/dev/null)" != "$(jq -cS . "$tmp")" ]; then
    mv -f "$tmp" "$file"
  else
    rm -f "$tmp"
  fi
}

TRUST_UNION='.projects = (reduce (($o.projects // {}) | to_entries[]
                 | select(.value.hasTrustDialogAccepted == true) | .key) as $k
               (.projects // {}; .[$k].hasTrustDialogAccepted = true))'

sync_json_in() { # shared .claude.json -> profile: MCP servers, trusted folders
  local pj main
  pj=$(json_of "$1") main=$(json_of "$CS_SHARED")
  [ -f "$pj" ] && [ -f "$main" ] || return 0
  jq_update "$pj" --slurpfile m "$main" \
    "\$m[0] as \$o | (if \$o | has(\"mcpServers\") then .mcpServers = \$o.mcpServers else . end) | $TRUST_UNION"
}

sync_json_out() { # profile -> shared; MCP servers only if they changed in the session
  local pj main changed=false
  pj=$(json_of "$1") main=$(json_of "$CS_SHARED")
  [ -f "$pj" ] && [ -f "$main" ] || return 0
  [ "$(jq -cS '.mcpServers // {}' "$pj" 2>/dev/null)" != "$2" ] && changed=true
  jq_update "$main" --slurpfile p "$pj" --argjson changed "$changed" \
    "\$p[0] as \$o | (if \$changed then .mcpServers = (\$o.mcpServers // {}) else . end) | $TRUST_UNION"
}

seed_json() { # new profile: copy non-account settings from the shared .claude.json
  local pj main
  pj=$(json_of "$1") main=$(json_of "$CS_SHARED")
  [ -f "$pj" ] || [ ! -f "$main" ] && return 0
  if jq --argjson k "$SEED_KEYS" --argjson pk "$PROJECT_KEYS" '
      with_entries(select(.key | IN($k[])))
      | if .projects then .projects |= map_values(with_entries(select(.key | IN($pk[])))) else . end
    ' "$main" >"$pj.cs.tmp" 2>/dev/null; then
    mv -f "$pj.cs.tmp" "$pj" && chmod 600 "$pj"
  else
    rm -f "$pj.cs.tmp"
  fi
}

# ------------------------------------------------------------------ claude --

run_claude() { # dir name args...
  local dir=$1 name=$2; shift 2
  if is_default_dir "$dir"; then
    env -u CLAUDE_CONFIG_DIR -u CLAUDE_CODE_PLUGIN_CACHE_DIR CS_PROFILE="$name" "$CLAUDE_BIN" "$@"
  else
    env CLAUDE_CONFIG_DIR="$dir" CLAUDE_CODE_PLUGIN_CACHE_DIR="$CS_SHARED/plugins" \
      CS_PROFILE="$name" "$CLAUDE_BIN" "$@"
  fi
}

cmd_launch() { # name [claude args...]
  need_jq
  local name=$1 dir pj snap='' rc email plan
  shift
  dir=$(need_profile "$name") || exit 1
  link_profile "$dir" sync "$name"
  if ! is_shared "$dir"; then
    sync_json_in "$dir"
    pj=$(json_of "$dir")
    [ -f "$pj" ] && snap=$(jq -cS '.mcpServers // {}' "$pj" 2>/dev/null)
  fi
  cur_set "$name"
  IFS=$'\t' read -r email plan <<EOF
$(profile_info "$dir")
EOF
  printf '%s\n' "${D}cs: ${N}${C}${name}${N}${D} · ${email} · ${plan}${N}" >&2
  run_claude "$dir" "$name" "$@"
  rc=$?
  if ! is_shared "$dir"; then
    sync_json_out "$dir" "$snap"
    link_profile "$dir" sync "$name"
  fi
  return $rc
}

show_auth() { # name dir
  local out
  out=$(run_claude "$2" "$1" auth status --json 2>/dev/null) || true
  printf '%s' "$out" | jq -r --arg n "$1" '
    if .loggedIn then "\($n): signed in as \(.email // "?") (\(.subscriptionType // .authMethod // "?"))"
    else "\($n): not signed in" end' 2>/dev/null || say "$1: status unknown"
}

do_login() { # name dir [claude auth login args...]
  local name=$1 dir=$2; shift 2
  say "Signing in profile '${B}$name${N}'. A browser window will open."
  say "${Y}Make sure that browser is signed in to claude.ai with the account you want for '$name'.${N}"
  say "${D}(If it shows another account, sign out there first or copy the URL into a private window.)${N}"
  run_claude "$dir" "$name" auth login "$@" || return 1
  show_auth "$name" "$dir"
}

# ---------------------------------------------------------------- commands --

cmd_ls() {
  need_jq
  local names name dir email plan cur mark n=0
  names=$(reg_names)
  if [ -z "$names" ]; then say "No profiles yet. Add one with: cs add"; return 1; fi
  cur=$(cur_get)
  printf "${D}  %-3s %-14s %-36s %-6s %s${N}\n" '#' PROFILE ACCOUNT PLAN FOLDER
  while IFS= read -r name; do
    n=$((n + 1))
    dir=$(reg_get "$name")
    IFS=$'\t' read -r email plan <<EOF
$(profile_info "$dir")
EOF
    if [ "$name" = "$cur" ]; then mark="${G}*" ; else mark=' '; fi
    printf "%s %-3s %-14s${N} %-36s %-6s ${D}%s${N}\n" "$mark" "$n" "$name" "$email" "$plan" "$(tildify "$dir")"
  done <<EOF
$names
EOF
}

cmd_pick() { # [claude args...]
  local names cur ans
  [ -t 0 ] || die "no profile given (usage: cs <profile>)"
  names=$(reg_names)
  if [ -z "$names" ]; then
    say "No profiles yet."
    case $(ask "Add one now? [Y/n] ") in n|N|no) return 1 ;; esac
    cmd_add
    return
  fi
  cur=$(cur_get)
  [ -n "$cur" ] || cur=$(printf '%s\n' "$names" | head -n 1)
  if [ "${TERM:-dumb}" = dumb ] || [ "${CS_SIMPLE:-0}" = 1 ]; then
    pick_typed "$names" "$cur" "$@"
    return
  fi
  menu_run "$names" "$cur"
  case $M_RESULT in
    launch:*) cmd_launch "${M_RESULT#launch:}" "$@" ;;
    delete:*) cmd_rm "${M_RESULT#delete:}" ;;
    add) cmd_add ;;
    *) return 0 ;;
  esac
}

pick_typed() { # names cur [claude args...] — plain prompt, for dumb terminals
  local names=$1 cur=$2 ans
  shift 2
  cmd_ls
  say ""
  say "${D}Enter = $cur · number or name = start it · a = add · d = delete · q = quit${N}"
  ans=$(ask "Profile: ") || return 1
  case $ans in
    q | Q) return 0 ;;
    a | A) cmd_add; return ;;
    d | D) ans=$(ask "Delete which profile? ") || return 1; cmd_rm "$ans"; return ;;
    '') ans=$cur ;;
    *[!0-9]*) ;;
    *) ans=$(printf '%s\n' "$names" | sed -n "${ans}p") ;;
  esac
  reg_has "$ans" || die "no such profile"
  cmd_launch "$ans" "$@"
}

# Arrow-key menu, drawn on /dev/tty. Leaves the choice in M_RESULT:
# launch:<name> | delete:<name> | add | quit
M_NAMES=() M_ROWS=() M_SEL=0 M_N=0 M_RESULT=quit M_CUR='' M_STTY=''
menu_draw() { # [redraw]
  local i e=$'\033' mark
  {
    [ "${1:-}" = redraw ] && printf '%s[%dA' "$e" $((M_N + 2))
    printf '\r%s[2K%s[2m    %-14s %-36s %-6s %s%s[0m\n' "$e" "$e" PROFILE ACCOUNT PLAN FOLDER "$e"
    for ((i = 0; i < M_N; i++)); do
      mark=' '
      [ "${M_NAMES[i]}" = "$M_CUR" ] && mark='*'
      if [ "$i" -eq "$M_SEL" ]; then
        printf '\r%s[2K%s[36;1m❯ %s %s%s[0m\n' "$e" "$e" "$mark" "${M_ROWS[i]}" "$e"
      else
        printf '\r%s[2K  %s %s\n' "$e" "$mark" "${M_ROWS[i]}"
      fi
    done
    printf '\r%s[2K%s[2m↑/↓ move · Enter start · 1-9 jump · a add · d delete · q quit%s[0m\n' "$e" "$e" "$e"
  } >/dev/tty
}
menu_restore() { # show the cursor and give the terminal its settings back
  printf '\033[?25h' >/dev/tty
  [ -n "$M_STTY" ] && stty "$M_STTY" </dev/tty 2>/dev/null
  M_STTY=''
}
menu_clear() { printf '\033[%dA\r\033[J' $((M_N + 2)) >/dev/tty; menu_restore; }
menu_run() { # names cur
  local name dir email plan key rest i=0
  M_NAMES=() M_ROWS=() M_SEL=0 M_CUR=$2 M_RESULT=quit
  while IFS= read -r name; do
    dir=$(reg_get "$name")
    IFS=$'\t' read -r email plan <<EOF
$(profile_info "$dir")
EOF
    M_NAMES[i]=$name
    M_ROWS[i]=$(printf '%-14s %-36s %-6s %s' "$name" "$email" "$plan" "$(tildify "$dir")")
    [ "$name" = "$2" ] && M_SEL=$i
    i=$((i + 1))
  done <<EOF
$1
EOF
  M_N=$i
  M_STTY=$(stty -g </dev/tty 2>/dev/null)
  trap 'menu_restore; exit 130' INT TERM
  stty -echo </dev/tty 2>/dev/null # keys pressed mid-redraw must not print
  printf '\033[?25l' >/dev/tty     # hide the cursor while the menu is up
  menu_draw
  while :; do
    # Wait at most 1s per read: bash holds a Ctrl-C trap until read returns,
    # and a Ctrl-C that lands as read starts would otherwise wait for a key.
    if ! IFS= read -rsn1 -t 1 key </dev/tty; then
      stty -g </dev/tty >/dev/null 2>&1 || break # terminal is gone
      continue                                     # timeout: no key yet
    fi
    case $key in
      $'\033')
        rest=''
        IFS= read -rsn2 -t 1 rest </dev/tty
        case $rest in
          '[A' | OA) M_SEL=$(((M_SEL + M_N - 1) % M_N)) ;;
          '[B' | OB) M_SEL=$(((M_SEL + 1) % M_N)) ;;
          '') M_RESULT=quit; break ;; # Esc on its own
        esac
        ;;
      k) M_SEL=$(((M_SEL + M_N - 1) % M_N)) ;;
      j) M_SEL=$(((M_SEL + 1) % M_N)) ;;
      '') M_RESULT="launch:${M_NAMES[M_SEL]}"; break ;; # Enter
      [1-9])
        if [ "$key" -le "$M_N" ]; then M_SEL=$((key - 1)); M_RESULT="launch:${M_NAMES[M_SEL]}"; break; fi
        ;;
      a | A) M_RESULT=add; break ;;
      d | D) M_RESULT="delete:${M_NAMES[M_SEL]}"; break ;;
      q | Q) M_RESULT=quit; break ;;
    esac
    menu_draw redraw
  done
  menu_clear
  trap - INT TERM
}

cmd_add() { # [name] [--email E] [--no-login] [-- claude auth login args]
  need_jq
  local name='' email='' login=1 dir i
  local -a extra=()
  while [ $# -gt 0 ]; do
    case $1 in
      --email) email=${2:-}; shift 2 || shift ;;
      --email=*) email=${1#*=}; shift ;;
      --no-login) login=0; shift ;;
      --console | --sso | --claudeai) extra+=("$1"); shift ;;
      -*) die "unknown option $1" ;;
      *) name=$1; shift ;;
    esac
  done
  if [ -z "$name" ]; then
    [ -t 0 ] || die "usage: cs add <name>"
    name=$(ask "New profile name (e.g. c3): ") || exit 1
  fi
  check_name "$name"
  reg_has "$name" && die "profile '$name' already exists"
  if [ -z "$email" ] && [ $login = 1 ] && [ -t 0 ]; then
    email=$(ask "Account email (optional, pre-fills the sign-in page): ")
  fi
  [ -n "$email" ] && extra+=(--email "$email")

  reg_init
  dir="$CS_HOME/accounts/$name" i=2
  while [ -e "$dir" ]; do dir="$CS_HOME/accounts/$name-$i" i=$((i + 1)); done
  mkdir -p "$dir" && chmod 700 "$dir"
  seed_json "$dir"
  link_profile "$dir" sync "$name"
  reg_put "$name" "$dir"
  [ -n "$(cur_get)" ] || cur_set "$name"
  say "${G}Created profile '$name'${N} ${D}($(tildify "$dir"))${N}"
  if [ $login = 1 ]; then
    do_login "$name" "$dir" ${extra[@]+"${extra[@]}"} || warn "sign-in did not finish; retry with: cs login $name"
  fi
  say "Start it with: ${B}cs $name${N}"
}

cmd_rm() { # name [-y]
  local name='' dir email plan
  while [ $# -gt 0 ]; do
    case $1 in -y | --yes) CS_YES=1 ;; *) name=$1 ;; esac
    shift
  done
  [ -n "$name" ] || die "usage: cs rm <profile>"
  dir=$(reg_get "$name")
  [ -n "$dir" ] || die "no profile '$name'"
  is_shared "$dir" && die "'$name' is the shared folder $(tildify "$dir") itself and can't be deleted (use: cs logout $name, or cs rename)"
  IFS=$'\t' read -r email plan <<EOF
$(profile_info "$dir")
EOF
  confirm "Delete profile '$name' ($email)? It is signed out and its own folder removed; shared sessions, memory and settings stay." ||
    { say "Cancelled."; return 1; }
  if [ -d "$dir" ]; then
    run_claude "$dir" "$name" auth logout >/dev/null 2>&1 || true
  fi
  local svc n=0
  svc=$(keychain_service "$dir")
  while [ $n -lt 5 ] && security delete-generic-password -s "$svc" >/dev/null 2>&1; do n=$((n + 1)); done
  case $dir in
    "$CS_HOME"/accounts/*)
      if [ -d "$dir" ]; then
        find "$dir" -maxdepth 1 -type l -delete # only the links into the shared folder
        mkdir -p "$CS_HOME/trash"
        mv "$dir" "$CS_HOME/trash/$name-$(date +%Y%m%d-%H%M%S)"
      fi
      ;;
    *) say "Left $(tildify "$dir") in place (it was imported, not created by cs)." ;;
  esac
  reg_del "$name"
  say "${G}Deleted profile '$name'.${N}"
}

cmd_rename() { # old new
  [ $# -eq 2 ] || die "usage: cs rename <old> <new>"
  reg_has "$1" || die "no profile '$1'"
  check_name "$2"
  reg_has "$2" && die "profile '$2' already exists"
  local was_cur=''
  [ "$(cur_get)" = "$1" ] && was_cur=1
  reg_rename "$1" "$2"
  [ -n "$was_cur" ] && cur_set "$2"
  say "Renamed '$1' → '$2' (folder and login unchanged)."
}

cmd_use() {
  [ $# -eq 1 ] || die "usage: cs use <profile>"
  need_profile "$1" >/dev/null || exit 1
  cur_set "$1"
  say "Current profile: $1"
}

cmd_login() { # name [--email E] [--console|--sso]
  [ $# -ge 1 ] || die "usage: cs login <profile> [--email you@example.com]"
  local name=$1 dir; shift
  dir=$(need_profile "$name") || exit 1
  local -a extra=()
  while [ $# -gt 0 ]; do
    case $1 in
      --email) extra+=(--email "${2:-}"); shift 2 || shift ;;
      --email=*) extra+=(--email "${1#*=}"); shift ;;
      *) extra+=("$1"); shift ;;
    esac
  done
  link_profile "$dir" sync "$name"
  do_login "$name" "$dir" ${extra[@]+"${extra[@]}"}
}

cmd_logout() {
  [ $# -eq 1 ] || die "usage: cs logout <profile>"
  local dir; dir=$(need_profile "$1") || exit 1
  run_claude "$dir" "$1" auth logout && say "Signed out '$1'."
}

cmd_status() { # [name...]
  need_jq
  local names name
  if [ $# -gt 0 ]; then names=$(printf '%s\n' "$@"); else names=$(reg_names); fi
  [ -n "$names" ] || { say "No profiles yet. Add one with: cs add"; return 1; }
  while IFS= read -r name; do
    show_auth "$name" "$(need_profile "$name")"
  done <<EOF
$names
EOF
}

cmd_sync() {
  need_jq
  local name dir
  for name in $(reg_names); do
    dir=$(reg_get "$name")
    [ -d "$dir" ] || { warn "$name: missing folder $dir"; continue; }
    link_profile "$dir" sync "$name"
    is_shared "$dir" || sync_json_in "$dir"
  done
  say "Profiles are linked to $(tildify "$CS_SHARED")."
}

cmd_env() { # name -> shell code for eval
  [ $# -eq 1 ] || die "usage: eval \"\$(cs env <profile>)\""
  local dir; dir=$(need_profile "$1") || exit 1
  link_profile "$dir" sync "$1"
  is_shared "$dir" || sync_json_in "$dir"
  if is_default_dir "$dir"; then
    printf 'unset CLAUDE_CONFIG_DIR CLAUDE_CODE_PLUGIN_CACHE_DIR; export CS_PROFILE=%q\n' "$1"
  else
    printf 'export CLAUDE_CONFIG_DIR=%q CLAUDE_CODE_PLUGIN_CACHE_DIR=%q CS_PROFILE=%q\n' \
      "$dir" "$CS_SHARED/plugins" "$1"
  fi
}

cmd_import() { # name dir [-y]
  need_jq
  local name='' src='' dir other pj main
  while [ $# -gt 0 ]; do
    case $1 in -y | --yes) CS_YES=1 ;; *) if [ -z "$name" ]; then name=$1; else src=$1; fi ;; esac
    shift
  done
  [ -n "$name" ] && [ -n "$src" ] || die "usage: cs import <name> <existing-claude-folder>"
  check_name "$name"
  reg_has "$name" && die "profile '$name' already exists"
  dir=$(abs_dir "$src") || die "no such folder: $src"
  other=$(reg_by_dir "$dir")
  [ -n "$other" ] && die "$(tildify "$dir") is already profile '$other'"

  if is_shared "$dir"; then
    reg_put "$name" "$dir"
    [ -n "$(cur_get)" ] || cur_set "$name"
    say "${G}Added '$name'${N} = the shared folder $(tildify "$dir") (plain \`claude\` uses this login)."
    return
  fi
  say "Importing $(tildify "$dir") as '$name':"
  say "  · its sessions, memory, settings, history, plugins, skills… move into $(tildify "$CS_SHARED")"
  say "    and are replaced by links (newer file wins; anything replaced is backed up"
  say "    under $(tildify "$CS_HOME/backups"))"
  say "  · its login and .claude.json stay where they are"
  say "${Y}  Close every Claude session that uses this folder first.${N}"
  confirm "Continue?" || { say "Cancelled."; return 1; }

  pj=$(json_of "$dir") main=$(json_of "$CS_SHARED")
  if [ -f "$pj" ] && [ -f "$main" ]; then
    # keep MCP servers that only this profile had; shared definitions win on a clash
    jq_update "$main" --slurpfile p "$pj" '.mcpServers = (($p[0].mcpServers // {}) + (.mcpServers // {}))'
    sync_json_out "$dir" "$(jq -cS '.mcpServers // {}' "$pj")"
  fi
  link_profile "$dir" import "import-$name"
  sync_json_in "$dir"
  reg_put "$name" "$dir"
  [ -n "$(cur_get)" ] || cur_set "$name"
  say "${G}Imported '$name'.${N} Start it with: ${B}cs $name${N}"
}

cmd_completion() {
  cat <<'EOF'
# cs completion for zsh — add to ~/.zshrc:  eval "$(cs completion)"
_cs() {
  local -a profiles cmds
  profiles=(${(f)"$(cs _names 2>/dev/null)"})
  cmds=(add rm ls rename use login logout status sync env import help)
  if (( CURRENT == 2 )); then
    compadd -a profiles; compadd -a cmds
  elif (( CURRENT == 3 )); then
    case $words[2] in
      rm|remove|delete|rename|use|login|logout|status|env) compadd -a profiles ;;
    esac
  fi
}
(( $+functions[compdef] )) && compdef _cs cs
EOF
}

usage() {
  cat <<EOF
${B}cs${N} — Claude Switch: many Claude Code accounts, one shared setup

${B}Start Claude${N}
  cs                      menu: ↑/↓ move, Enter start, 1-9 jump, a add, d delete, q quit
  cs <profile> [args]     start Claude with that account (cs c1, cs c2 -c, cs c2 --resume)
  cs -c / cs --resume …   start the current profile with those Claude args

${B}Manage profiles${N}
  cs add [name] [--email you@x.com]   new profile + browser sign-in
  cs ls                   list profiles (* = current)
  cs status [profile…]    ask Claude Code who each profile is signed in as
  cs use <profile>        make it current without starting Claude
  cs rename <old> <new>   rename (login is kept)
  cs rm <profile> [-y]    sign out and delete a profile
  cs login <profile>      sign in again / switch that profile's account
  cs logout <profile>     sign out
  cs import <name> <dir>  turn an existing Claude folder (e.g. ~/.claude2) into a profile
  cs sync                 re-link every profile to the shared folder
  eval "\$(cs env <p>)"    make plain \`claude\` in this shell use profile <p>
  eval "\$(cs completion)" zsh tab completion

${B}Shared by all profiles${N} (in $(tildify "$CS_SHARED")): sessions, memory, CLAUDE.md, settings,
history, plugins, skills, agents, commands, hooks. MCP servers and trusted
folders are copied between profiles on each start.
${B}Per profile${N}: the login and account caches ($CS_LOCAL_ITEMS).
EOF
}

main() {
  local cmd=${1:-} cur
  case $cmd in
    '') cmd_pick ;;
    -h | --help | help) usage ;;
    add | new) shift; cmd_add "$@" ;;
    rm | remove | delete | del) shift; cmd_rm "$@" ;;
    ls | list) cmd_ls ;;
    import) shift; cmd_import "$@" ;;
    rename | mv) shift; cmd_rename "$@" ;;
    use) shift; cmd_use "$@" ;;
    login) shift; cmd_login "$@" ;;
    logout) shift; cmd_logout "$@" ;;
    status) shift; cmd_status "$@" ;;
    sync) cmd_sync ;;
    env) shift; cmd_env "$@" ;;
    completion) cmd_completion ;;
    _names) reg_names ;;
    -*)
      cur=$(cur_get)
      if [ -n "$cur" ]; then cmd_launch "$cur" "$@"; else cmd_pick "$@"; fi
      ;;
    *)
      shift
      if reg_has "$cmd"; then
        cmd_launch "$cmd" "$@"
      elif [ -t 0 ] && confirm "No profile '$cmd'. Create it now?"; then
        cmd_add "$cmd" && cmd_launch "$cmd" "$@"
      else
        die "unknown profile or command '$cmd' (see: cs help)"
      fi
      ;;
  esac
}

main "$@"
