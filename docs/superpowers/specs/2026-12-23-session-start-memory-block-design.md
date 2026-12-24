# Claude Code models get pinned and hot memory before their first turn

## Goal

In Claude Code, total-recall's memory reaches the model only in the result of the `session_start` tool, and only when the model follows the startup instruction to call that tool first. Models skip it: in the evaluation below Haiku 5.5 never called it on its own (0 of 20 runs), and Sonnet 5.6 skipped it in 2 of 20, the 2 runs in which it missed a pinned rule. A model that skips it works without the person's pinned directives and hot memories, and a model that wants a fact searches memory instead, which costs extra turns and tokens.

The plugin puts the pinned block and the hot tier into the model's context before the first turn, from a `SessionStart` hook, and `session_start` no longer sends the same memories a second time.

Success, measured with `claude -p` on a seeded store (10 runs per case, Haiku 5.5 and Sonnet 5.6):

- a pinned rule that the task never mentions is followed in at least 9 of 10 runs per model;
- no run reads the same memory twice;
- a model that calls `session_start` as instructed uses no more tokens than on `main`, give or take noise;
- hosts and configurations the hook does not cover behave exactly as before.

## Non-goals

- Hosts other than Claude Code. Copilot CLI, Cursor, Codex and the rest keep their current behaviour.
- Postgres storage. The hook prints nothing there, and memory arrives through `session_start` as today.
- Running the upkeep of `session_start` (imports, the warm sweep, sync, hints) when the model never calls it. That is a follow-up: the server could run it on MCP's `notifications/initialized`.
- Changing what `session_start` computes, or the pinned-directive floor.
- Cutting pins to fit. Pins stay all-or-nothing.

## Shared decisions

- **A hook, not a stronger instruction.** The instruction to call `session_start` already exists and models skip it, so stronger wording or a skill would still depend on the model. A `SessionStart` hook's `additionalContext` reaches every model before its first turn.
- **One rendering.** The hook's block is rendered by the code `session_start` uses (`PinnedBlockRenderer`, `BuildContext`), so the two never disagree on format.
- **The hook only reads.** It never migrates, imports, sweeps, counts an injection or writes the database. It opens the local file read-only with a short busy timeout. Anything unexpected (no provisioned engine, a database not yet migrated, Postgres, a lock, an error) prints `{}`, and memory then arrives as it does today.
- **A size cap that Claude Code keeps whole.** Claude Code passes hook context whole only up to 10,000 characters, so the block is held to 9,000. Pins are never cut: pins that don't fit are replaced by a line asking the model to call `session_start`.
- **Delivered once.** The hook records what it sent under a single-use token, and `session_start` called with that token leaves those entries out. Every failure (an unknown, expired, used or malformed token, a record that could not be written) falls back to sending everything. The worst case is the duplicate of today, never a lost memory.
- **Measured, not assumed.** The evaluation lives in the repository and keeps the machine's own memories out of the store. Every number in the pull requests comes from it.
- **Toolchain and docs.** Engine code stays NativeAOT-safe; hook scripts follow the existing contract (run the engine only when it is provisioned, never block or fail the session). Each part keeps `AGENTS.md` current. The user documentation arrives with the part that changes what users get.
- **Rollout.** Parts 1 and 2 change nothing users see on their own: nothing calls the command, and nothing passes the new argument. Part 3 switches the hook on. No part bumps the version; release-please releases the change.

## Breakdown

### Part 1: A read-only command renders the memory block and records what it sent
Scope: `total-recall startup-context --host claude-code`, which reads the hook payload's working directory, renders the pinned block and hot tier within 9,000 characters as `session_start` would, and writes a single-use delivery record (token, project, and a hash of each entry sent). It prints `{}` for Postgres, for a database that is not current, and on any error. Nothing calls it yet.
Depends on: none
Done when: on a migrated store it prints the block with a token whose record lists each entry sent, on Postgres or a not-yet-migrated store it prints `{}`, and the database file is unchanged afterwards.

### Part 2: session_start leaves out what the hook already delivered
Scope: an optional `delivered` argument to `session_start`. With a valid token the context is rebuilt from the store as it is now, without the delivered entries; the token works once; everything else `session_start` does is unchanged.
Depends on: Part 1
Done when: with a token the delivered entries are left out, entries edited, unpinned or deleted since the hook ran do not come back in their old form, a second call with the same token returns everything, and a call without a token returns what it returns on `main`.

### Part 3: Claude Code shows the memory block at session start
Scope: the `SessionStart` hook for all four sources, its preamble asking the model to pass the token, Claude Code only, and the user documentation.
Depends on: Part 1, Part 2
Done when: in a Claude Code session the model has the pins and hot tier before its first turn without calling a tool, the hook prints `{}` under other hosts and without a provisioned engine, and the user docs describe it.

### Part 4: An evaluation measures the memory block against main
Scope: `evals/startup-memory`, which runs `claude -p` on scenarios for recall, a pinned directive and the startup instruction, on two plugin variants and chosen models, against a store that holds only its seed (an engine switch turns the machine's imports off), and reports per case correctness, tokens, cost, duplicates and tool calls.
Depends on: Part 3
Done when: a run of both variants on Haiku 5.5 and Sonnet 5.6 produces the per-case table, and the store is refused when it holds anything but the seed.
