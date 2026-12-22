#!/usr/bin/env bash
# total-recall SessionStart memory hook (Claude Code; every source). Injects the pinned directives
# and the hot tier directly, so they reach the model even when it never calls session_start.
# A hook of its own because Claude Code passes a hook's context whole only up to 10,000 characters
# and session-start/run.sh already spends most of that on the instructions. The engine caps its own
# output under that limit (StartupContext.DefaultMaxChars).
#
# Same contract as user-prompt-submit/run.sh: the engine is run directly and only when it is
# already provisioned (hooks/engine-path.js; a hook never downloads it), and anything but one whole
# JSON object becomes the no-op "{}". It must never fail or block the session.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PLUGIN_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

# Claude Code only: Cursor and Copilot CLI keep their current behaviour.
if [ -n "${CURSOR_PLUGIN_ROOT:-}" ] || [ -n "${COPILOT_CLI:-}" ]; then
  printf '{}\n'
  exit 0
fi

engine=$(node "$PLUGIN_ROOT/hooks/engine-path.js" </dev/null 2>/dev/null) || engine=""
engine="${engine%$'\r'}"
if [ -z "$engine" ]; then
  printf '{}\n'
  exit 0
fi

# stdin (the hook payload, for cwd) is inherited by the engine.
output=$("$engine" startup-context --host claude-code 2>/dev/null)
rc=$?

if [ "$rc" -ne 0 ] || [ -z "$output" ]; then
  printf '{}\n'
elif printf '%s' "$output" | node -e '
const chunks = [];
process.stdin.on("data", c => chunks.push(c));
process.stdin.on("end", () => {
  try {
    const parsed = JSON.parse(Buffer.concat(chunks).toString("utf8"));
    process.exit(parsed !== null && typeof parsed === "object" && !Array.isArray(parsed) ? 0 : 1);
  } catch { process.exit(1); }
});
' 2>/dev/null; then
  printf '%s\n' "$output"
else
  printf '{}\n'
fi
exit 0
