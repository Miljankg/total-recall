// evals/startup-memory/run.test.mjs — the eval harness's offline parts (no model, no engine).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { childEnv, SEED, summarize, aggregate, mcpCalls, storedEntries, claudeCommand, DISALLOWED_TOOLS } from './run.mjs';

test('childEnv points the store at the run home and drops anything that could point it elsewhere', () => {
  const parent = {
    PATH: '/usr/bin',
    TOTAL_RECALL_HOME: '/home/dev/.total-recall',
    TOTAL_RECALL_DB_PATH: '/home/dev/.total-recall/total-recall.db',
    TOTAL_RECALL_CORTEX_URL: 'https://cortex.example',
    TOTAL_RECALL_CORTEX_PAT: 'secret',
    TOTAL_RECALL_USER_ID: 'dev',
  };
  const env = childEnv(parent, '/scratch/run-1/home');
  assert.equal(env.TOTAL_RECALL_HOME, '/scratch/run-1/home');
  assert.equal('TOTAL_RECALL_DB_PATH' in env, false);
  assert.equal('TOTAL_RECALL_CORTEX_URL' in env, false);
  assert.equal('TOTAL_RECALL_CORTEX_PAT' in env, false);
  assert.equal(env.PATH, '/usr/bin');
  assert.equal(env.TOTAL_RECALL_NO_IMPORT, '1', 'nothing from this machine is imported into the eval store');
  assert.equal(parent.TOTAL_RECALL_DB_PATH, '/home/dev/.total-recall/total-recall.db', 'the parent is not changed');
});

// ---- the engine and Claude Code as child processes ----

function tmp() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'tr-eval-test-'));
}

test('mcpCalls fails, and does not hang or end the process quietly, when the engine exits at once', async () => {
  const dir = tmp();
  try {
    // `node serve` exits with an error straight away: there is no file named serve.
    await assert.rejects(mcpCalls(process.execPath, dir, [['session_start', {}]], dir), /engine exited/);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('mcpCalls fails when the engine cannot be started', async () => {
  const dir = tmp();
  try {
    await assert.rejects(mcpCalls(path.join(dir, 'no-such-engine'), dir, [['session_start', {}]], dir), /could not start/);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('claudeCommand runs a JavaScript entry under this Node and starts anything else directly', () => {
  assert.deepEqual(claudeCommand('C:/npm/node_modules/@anthropic-ai/claude-code/cli.js', ['-p', 'x']),
    [process.execPath, ['C:/npm/node_modules/@anthropic-ai/claude-code/cli.js', '-p', 'x']]);
  assert.deepEqual(claudeCommand('claude', ['--version']), ['claude', ['--version']]);
  assert.deepEqual(claudeCommand('C:/bin/claude.exe', ['--version']), ['C:/bin/claude.exe', ['--version']]);
});

test('storedEntries counts every tier from the status tool, pinned entries once', () => {
  const status = JSON.stringify({ tierSizes: { hot_memories: 22, hot_knowledge: 0, warm_memories: 6, warm_knowledge: 1, cold_memories: 0, cold_knowledge: 0, pinned_memories: 2, pinned_knowledge: 0 } });
  assert.equal(storedEntries(status), 29);
});

// ---- counting deliveries (summarize, aggregate) ----

const ALL = SEED.map((e) => e.content).join('\n');
const SS = 'mcp__plugin_total-recall_total-recall__session_start';
const SEARCH = 'mcp__plugin_total-recall_total-recall__memory_search';

/** A stream-json transcript, one event per line, as `claude --output-format stream-json --verbose` prints it. */
function stream({ hook = null, sessionStart = null, token = null, search = null, imports = null } = {}) {
  const events = [{ type: 'system', subtype: 'init', mcp_servers: [] }];
  if (hook !== null) {
    const output = JSON.stringify({ hookSpecificOutput: { hookEventName: 'SessionStart', additionalContext: hook } });
    events.push({ type: 'system', subtype: 'hook_response', hook_name: 'SessionStart:startup', output });
  }
  const uses = [];
  const results = [];
  if (sessionStart !== null) {
    uses.push({ type: 'tool_use', id: 'tu-ss', name: SS, input: token ? { delivered: token } : {} });
    const body = imports === null ? { context: sessionStart } : { importSummary: imports, context: sessionStart };
    results.push({ type: 'tool_result', tool_use_id: 'tu-ss', content: [{ type: 'text', text: JSON.stringify(body) }] });
  }
  if (search !== null) {
    uses.push({ type: 'tool_use', id: 'tu-search', name: SEARCH, input: { query: 'x' } });
    results.push({ type: 'tool_result', tool_use_id: 'tu-search', content: search });
  }
  if (uses.length) {
    events.push({ type: 'assistant', message: { content: uses } });
    events.push({ type: 'user', message: { content: results } });
  }
  events.push({ type: 'result', result: '1: heron-stg-7\n2: Thursday', is_error: false, total_cost_usd: 0.001, num_turns: 2,
    usage: { input_tokens: 10, cache_read_input_tokens: 100, cache_creation_input_tokens: 5 } });
  return events.map((e) => JSON.stringify(e)).join('\n') + '\n';
}

const HOOK = 'total-recall memory, loaded by the SessionStart hook: ...\n\n' + ALL;

test('summarize counts each memory once when only the hook delivered it', () => {
  const s = summarize(stream({ hook: HOOK }));
  assert.deepEqual(s.deliveries, SEED.map(() => 1));
  assert.equal(s.maxDeliveries, 1);
  assert.equal(s.minDeliveries, 1);
  assert.equal(s.memoryHookFired, true);
  assert.equal(s.calledSessionStart, false);
});

test('summarize counts the hook and session_start together: the duplicate is two', () => {
  const s = summarize(stream({ hook: HOOK, sessionStart: ALL }));
  assert.deepEqual(s.deliveries, SEED.map(() => 2));
  assert.equal(s.calledSessionStart, true);
  assert.equal(s.passedDeliveredToken, false);
});

test('summarize sees the token and a session_start that left the hook block out', () => {
  const s = summarize(stream({ hook: HOOK, sessionStart: 'Already in your context from the SessionStart hook ...', token: 'a'.repeat(32) }));
  assert.deepEqual(s.deliveries, SEED.map(() => 1));
  assert.equal(s.passedDeliveredToken, true);
  assert.ok(s.sessionStartResultChars > 0);
});

test('summarize counts a memory neither source delivered as zero, and does not count a memory_search the model chose', () => {
  const s = summarize(stream({ hook: SEED[0].content, search: [{ type: 'text', text: ALL }] }));
  assert.equal(s.deliveries[0], 1);
  assert.equal(s.minDeliveries, 0);
  assert.equal(s.maxDeliveries, 1);
});

test('summarize reads a session_start result given as a plain string', () => {
  const text = stream({ sessionStart: ALL }).replace(
    /"content":\[\{"type":"text","text":(".*?")\}\]/,
    (_, quoted) => `"content":${quoted}`);
  assert.deepEqual(summarize(text).deliveries, SEED.map(() => 1));
});

test('aggregate sorts each run into delivered once, duplicated or missing', () => {
  const row = (stdout, extra = {}) => ({ scenario: 's', variant: 'v', model: 'm', grades: { a: true }, correct: true, ...summarize(stdout), ...extra });
  const cells = aggregate([
    row(stream({ hook: HOOK })),
    row(stream({ hook: HOOK, sessionStart: ALL })),
    row(stream({ hook: SEED[0].content })),
  ]);
  const c = cells['s | v | m'];
  assert.equal(c.runs, 3);
  assert.equal(c.deliveredOnce, 1);
  assert.equal(c.duplicated, 1);
  assert.equal(c.missing, 1);
  assert.equal(c.memoryHookFired, 2, 'only a context with the preamble is the memory hook');
  assert.equal(c.calledSessionStart, 1);
  assert.equal(c.avgInputTokens, 115);
});

test('a run whose session_start imported files from this machine is flagged and counted', () => {
  const imports = [
    { tool: 'claude-code', memoriesImported: 6, knowledgeImported: 1 },
    { tool: 'cursor', memoriesImported: 0, knowledgeImported: 0 },
  ];
  const flagged = summarize(stream({ hook: HOOK, sessionStart: ALL, imports }));
  assert.equal(flagged.importedFromMachine, 7);
  const clean = summarize(stream({ hook: HOOK, sessionStart: ALL, imports: [] }));
  assert.equal(clean.importedFromMachine, 0);

  const row = (s) => ({ scenario: 'startup', variant: 'v', model: 'm', grades: { hot: true }, correct: true, ...s });
  const cells = aggregate([row(flagged), row(clean)]);
  assert.equal(cells['startup | v | m'].importedFromMachine, 1);
});

test('the model cannot call the import tools, so nothing from the user profile is read into the store', () => {
  for (const tool of ['import_host', 'skill_import_host']) {
    assert.ok(DISALLOWED_TOOLS.includes(`mcp__plugin_total-recall_total-recall__${tool}`), tool);
  }
  for (const tool of ['Read', 'Bash', 'WebFetch']) assert.ok(DISALLOWED_TOOLS.includes(tool), tool);
});
