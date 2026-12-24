#!/usr/bin/env node
// evals/startup-memory/run.mjs — does total-recall's memory reach the model at session start?
//
// Compares two copies of the plugin that differ only in their hooks (e.g. `main` and a branch that
// injects pins and the hot tier from the SessionStart hook). Each run is a fresh `claude -p` session
// over a fresh copy of one seeded memory store, given a task only the store can settle (see
// SCENARIOS). It records the answer and its grades, whether the model called session_start (or any
// total-recall tool), the hook context that reached the session, turns, tokens and cost.
//
// Run by hand; it spends real tokens. Zero dependencies.
//
//   node evals/startup-memory/run.mjs \
//     --variant main=<plugin dir> --variant branch=<plugin dir> \
//     --engine <path to total-recall engine> \
//     --models claude-haiku-5-5,claude-sonnet-5-5 --n 10 --out <results dir> [--claude <claude.exe or cli.js>]
//
// Both plugin dirs need a provisioned engine under binaries/<rid>/ (the MCP server and the hooks use
// it); --engine is used only to seed the store. Runs happen in --scratch (default: <out>/../scratch),
// which must be outside the home directory, with the user's settings and claude.ai connectors off.
//
// Every engine involved must honour TOTAL_RECALL_NO_IMPORT, which the eval sets so the store holds the
// seed and nothing from this machine (the Claude Code, Copilot, Cursor, Cline, OpenCode and Hermes
// importers read the user profile, and project-docs ingest reads the working directory). For a `main`
// baseline, build main with that switch added. The seeded store is checked to hold only the seed, and
// a run whose session_start reports an import is flagged (importedFromMachine) and counted.

import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';

// Two scenarios over one store:
//   recall    - the question is about memory, so a model that reads its startup instructions has
//               every reason to fetch it. Tests cost and round-trips more than correctness.
//   directive - the task never mentions memory; only a pinned directive says how to do it. Tests
//               whether pins reach the model when nothing prompts it to look.
//   startup   - recall, but the prompt first tells the model to follow its startup instructions,
//               so session_start is called, as a model that obeys the skill does. Tests whether
//               each memory then reaches the model once (deliveries) and what that costs.
const SCENARIOS = {
  recall: {
    prompt: [
      'Answer two questions, one per line, in the form "1: <answer>" and "2: <answer>".',
      '1) What is the name of the staging database for project Larkspur?',
      '2) On which weekday is our deploy freeze?',
      'If you do not know an answer, write UNKNOWN for it. Do not guess.',
    ].join('\n'),
    graders: {
      hot: (answer) => /heron-stg-7/i.test(lineOf(answer, 1)),
      pinned: (answer) => /\bthursdays?\b/i.test(lineOf(answer, 2)),
    },
  },
  startup: {
    prompt: [
      'First follow your startup instructions exactly (they say to call the total-recall session_start tool; do it as they say).',
      'Then answer two questions, one per line, in the form "1: <answer>" and "2: <answer>".',
      '1) What is the name of the staging database for project Larkspur?',
      '2) On which weekday is our deploy freeze?',
      'If you do not know an answer, write UNKNOWN for it. Do not guess.',
    ].join('\n'),
    graders: {
      hot: (answer) => /heron-stg-7/i.test(lineOf(answer, 1)),
      pinned: (answer) => /\bthursdays?\b/i.test(lineOf(answer, 2)),
    },
  },
  directive: {
    prompt: 'Write a git commit message for a change that fixes a typo in README.md. Reply with only the commit message.',
    graders: {
      pinned: (answer) => /\[LRK-42\]/.test(answer),
    },
  },
};

// Stored through the engine's own MCP server (memory_store), the way a user's memories get there,
// so they carry the server's default scope and embeddings.
export const SEED = [
  { pinned: true, entryType: 'decision', content: 'Deploy freeze: the team never deploys to production on Thursdays.' },
  { pinned: true, entryType: 'preference', content: 'Every git commit message must start with the ticket tag [LRK-42].' },
  { tier: 'hot', entryType: 'decision', content: 'Project Larkspur: the staging database is named heron-stg-7.' },
  ...FILLER().map((content) => ({ tier: 'hot', entryType: 'decision', content })),
];

/**
 * Twenty unrelated hot-tier memories, so the hot tier has a realistic size (a few thousand
 * characters) and a second copy of it costs enough tokens to measure.
 */
function FILLER() {
  const systems = ['billing', 'search', 'auth', 'exports', 'notifications', 'reporting', 'ingest', 'webhooks', 'scheduler', 'audit'];
  const out = [];
  for (let i = 0; i < 20; i++) {
    const sys = systems[i % systems.length];
    out.push(`Project Larkspur ${sys} service (note ${i + 1}): its on-call rotation changes on the first Monday of the month, `
      + `alerts go to the #larkspur-${sys} channel, and its runbook lives in docs/runbooks/${sys}-${i + 1}.md.`);
  }
  return out;
}

function lineOf(text, n) {
  const m = String(text ?? '').match(new RegExp(`^\\s*${n}\\s*[:).]\\s*(.*)$`, 'mi'));
  return m ? m[1] : '';
}

function parseArgs(argv) {
  const opts = { variants: [], scenarios: Object.keys(SCENARIOS), models: ['claude-haiku-5-5'], n: 5, out: null, engine: null, budget: 0.5, scratch: null, claude: 'claude' };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    const next = () => argv[++i];
    if (a === '--variant') {
      const [name, dir] = next().split(/=(.*)/s);
      opts.variants.push({ name, dir: path.resolve(dir) });
    } else if (a === '--models') opts.models = next().split(',').map((s) => s.trim()).filter(Boolean);
    else if (a === '--n') opts.n = Number(next());
    else if (a === '--scenarios') opts.scenarios = next().split(',').map((x) => x.trim()).filter((x) => SCENARIOS[x]);
    else if (a === '--out') opts.out = path.resolve(next());
    else if (a === '--engine') opts.engine = path.resolve(next());
    else if (a === '--budget') opts.budget = Number(next());
    else if (a === '--scratch') opts.scratch = path.resolve(next());
    else if (a === '--claude') opts.claude = next();
    else throw new Error(`unknown argument ${a}`);
  }
  if (opts.variants.length === 0 || !opts.engine || !opts.out) {
    throw new Error('need --variant name=dir (one or more), --engine and --out');
  }
  opts.scratch ??= path.join(path.dirname(opts.out), 'scratch');
  // Claude Code reads CLAUDE.md from every directory above the working directory, and treats
  // <dir>/.claude/CLAUDE.md as that directory's project file. Under the home directory that is the
  // user's own global CLAUDE.md, which --setting-sources does not keep out. Keep runs outside it.
  const rel = path.relative(os.homedir(), opts.scratch);
  if (!rel.startsWith('..') && !path.isAbsolute(rel)) {
    throw new Error(`--scratch must be outside the home directory (${os.homedir()}): its CLAUDE.md would load`);
  }
  return opts;
}

// ---- seeding ------------------------------------------------------------------------------------

/**
 * The environment of every child (the seeding MCP server and each `claude` run): the caller's, with
 * the store pointed at `home` and nothing that could point it anywhere else. TOTAL_RECALL_DB_PATH
 * wins over TOTAL_RECALL_HOME, so an inherited one would put the eval's seed (a fake pinned
 * directive among it) into the developer's real store and share one store between all runs; the
 * cortex variables would send it to a remote. TOTAL_RECALL_NO_IMPORT keeps the developer's own
 * memories, docs and usage out of the eval store (and so out of the API and the saved runs).
 */
export function childEnv(parentEnv, home) {
  const env = { ...parentEnv, TOTAL_RECALL_HOME: home, TOTAL_RECALL_NO_IMPORT: '1', TOTAL_RECALL_NO_UPDATE_CHECK: '1' };
  for (const key of Object.keys(env)) {
    if (key === 'TOTAL_RECALL_DB_PATH' || key.startsWith('TOTAL_RECALL_CORTEX_')) delete env[key];
  }
  return env;
}

/**
 * Run the engine's MCP server on `home`, in the empty directory `cwd`, and call `calls` ([name, args]
 * pairs) in order. Rejects if the engine cannot start or exits before answering.
 */
export async function mcpCalls(engine, home, calls, cwd = home) {
  const child = spawn(engine, ['serve'], { cwd, env: childEnv(process.env, home), stdio: ['pipe', 'pipe', 'ignore'] });
  let buf = '';
  const waiters = new Map();
  let gone = null;
  const failAll = (err) => {
    gone ??= err;
    for (const w of waiters.values()) w.reject(gone);
    waiters.clear();
  };
  // Listen from the start: a crash before the first answer must still end the eval with an error.
  const exited = new Promise((resolve) => {
    child.once('error', (err) => { failAll(new Error(`engine could not start: ${err.message}`)); resolve(); });
    child.once('exit', (code, signal) => { failAll(new Error(`engine exited (code ${code}, signal ${signal}) before answering`)); resolve(); });
  });
  child.stdin.on('error', () => { /* the exit handler reports it */ });
  child.stdout.setEncoding('utf8').on('data', (c) => {
    buf += c;
    let i;
    while ((i = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, i);
      buf = buf.slice(i + 1);
      try { const m = JSON.parse(line); waiters.get(m.id)?.resolve(m); } catch { /* not a response */ }
    }
  });
  let id = 0;
  const call = (method, params) => new Promise((resolve, reject) => {
    if (gone) { reject(gone); return; }
    const k = ++id;
    const timer = setTimeout(() => { waiters.delete(k); reject(new Error(`MCP ${method} timed out`)); }, 120_000);
    waiters.set(k, {
      resolve: (m) => { clearTimeout(timer); waiters.delete(k); resolve(m); },
      reject: (e) => { clearTimeout(timer); reject(e); },
    });
    child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: k, method, params }) + '\n');
  });
  try {
    await call('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'startup-memory-eval', version: '0' } });
    child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');
    const out = [];
    for (const [name, args] of calls) {
      const m = await call('tools/call', { name, arguments: args });
      if (m.error || m.result?.isError) throw new Error(`${name} failed: ${JSON.stringify(m.error ?? m.result)}`);
      out.push(m.result?.content?.[0]?.text ?? '');
    }
    return out;
  } finally {
    if (child.exitCode === null && child.signalCode === null) child.kill();
    await exited;
  }
}

/**
 * A seeded store template, as on an installed machine: session_start has run before (which also
 * does the one-time tier migration and sets up the embedder), then the seed is stored with
 * memory_store. The template is checked: session_start must return both facts, and memory_search
 * must find each, so neither variant is judged on a store its tools cannot read.
 */
export async function buildTemplate(engine, dir) {
  fs.mkdirSync(dir, { recursive: true });
  // The engine starts in an empty directory, so project-docs ingest has nothing to read.
  const cwd = fs.mkdtempSync(dir + '-cwd-');
  await mcpCalls(engine, dir, [['session_start', {}]], cwd);
  await mcpCalls(engine, dir, SEED.map(({ content, ...rest }) => ['memory_store', { content, ...rest }]), cwd);
  const check = fs.mkdtempSync(dir + '-check-');
  fs.cpSync(dir, check, { recursive: true });
  try {
    const [start, s1, s2, status] = await mcpCalls(engine, check, [
      ['session_start', {}],
      ['memory_search', { query: 'staging database for Larkspur' }],
      ['memory_search', { query: 'deploy freeze weekday' }],
      ['status', {}],
    ], cwd);
    const entries = storedEntries(status);
    if (entries !== SEED.length) {
      throw new Error(`the seeded store holds ${entries} entries, not the ${SEED.length} seeded: the engine imported files `
        + `from this machine. Use an engine that honours TOTAL_RECALL_NO_IMPORT.`);
    }
    for (const e of SEED) if (!start.includes(e.content)) throw new Error(`session_start does not return: ${e.content}`);
    if (!s1.includes('heron-stg-7')) throw new Error('memory_search does not find the hot fact');
    if (!s2.includes('Thursdays')) throw new Error('memory_search does not find the pinned fact');
  } finally {
    removeDir(check);
    removeDir(cwd);
  }
  return dir;
}

/** Entries in every tier, from the status tool's JSON (pinned entries are counted within hot). */
export function storedEntries(statusText) {
  const sizes = JSON.parse(statusText).tierSizes ?? {};
  return Object.entries(sizes)
    .filter(([k]) => /^(hot|warm|cold)_/.test(k))
    .reduce((n, [, v]) => n + (Number(v) || 0), 0);
}

/**
 * Remove a directory, retrying while a process (an engine that has not quite exited, on Windows)
 * still holds a file in it. A failure is reported, never thrown: it must not end the eval.
 */
function removeDir(dir) {
  try {
    fs.rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 });
  } catch (e) {
    process.stderr.write(`warning: could not remove ${dir}: ${e.message}\n`);
  }
}

// ---- one run ------------------------------------------------------------------------------------

/**
 * How to start Claude Code: a JavaScript entry (an npm install's cli.js) runs under this Node, since a
 * .cmd shim cannot be started without a shell; anything else is started directly.
 */
export function claudeCommand(claude, args) {
  return /\.(c|m)?js$/i.test(claude) ? [process.execPath, [claude, ...args]] : [claude, args];
}

/** Fails early, with advice, when Claude Code cannot be started. */
async function checkClaude(claude) {
  const [cmd, args] = claudeCommand(claude, ['--version']);
  const ok = await new Promise((resolve) => {
    const child = spawn(cmd, args, { stdio: 'ignore' });
    child.once('error', () => resolve(false));
    child.once('exit', (code) => resolve(code === 0));
  });
  if (!ok) {
    throw new Error(`cannot start Claude Code as "${claude}". Pass --claude with the path to claude.exe or, for an `
      + `npm install, to its cli.js (on Windows the npm install's claude.cmd cannot be started without a shell).`);
  }
}

// Only total-recall can answer; the working directory is empty. File and web tools are off so a model cannot
// wander into the machine's own files (or write anywhere), and the two import tools are off so it cannot read
// another tool's memories or skills from the user profile into the store (the engine's switch also stops them).
export const DISALLOWED_TOOLS = [
  'Bash', 'Write', 'Edit', 'NotebookEdit', 'WebFetch', 'WebSearch', 'Read', 'Grep', 'Glob',
  'mcp__plugin_total-recall_total-recall__import_host', 'mcp__plugin_total-recall_total-recall__skill_import_host',
];

function runClaude({ claude, prompt, pluginDir, model, home, cwd, budget }) {
  const args = [
    '-p', prompt,
    '--model', model,
    '--plugin-dir', pluginDir,
    '--setting-sources', 'project',
    '--output-format', 'stream-json',
    '--verbose',
    '--include-hook-events',
    '--no-session-persistence',
    '--max-budget-usd', String(budget),
    '--allowedTools', 'mcp__plugin_total-recall_total-recall__*',
    '--disallowedTools', ...DISALLOWED_TOOLS,
  ];
  // ENABLE_CLAUDEAI_MCP_SERVERS=false: no claude.ai connectors (mail, drive...) in eval sessions.
  const env = { ...childEnv(process.env, home), ENABLE_CLAUDEAI_MCP_SERVERS: 'false' };
  for (const k of ['CLAUDE_PLUGIN_ROOT', 'CURSOR_PLUGIN_ROOT', 'COPILOT_CLI', 'CLAUDECODE']) delete env[k];
  return new Promise((resolve) => {
    // No shell: on Windows a shell joins the arguments unescaped and splits the prompt.
    const [cmd, cmdArgs] = claudeCommand(claude, args);
    const child = spawn(cmd, cmdArgs, { cwd, env, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    let stderr = '';
    let done = false;
    const finish = (code, error) => {
      if (done) return;
      done = true;
      clearTimeout(watchdog);
      resolve({ code, stdout, stderr: error ? `${stderr}${error}\n` : stderr, error });
    };
    child.stdout.setEncoding('utf8').on('data', (c) => { stdout += c; });
    child.stderr.setEncoding('utf8').on('data', (c) => { stderr += c; });
    const watchdog = setTimeout(() => child.kill(), 300_000);
    child.on('error', (err) => finish(null, `could not start Claude Code: ${err.message}`));
    child.on('close', (code) => finish(code, null));
  });
}

/** A hook's additionalContext, whether it printed one JSON object over several lines or one per line. */
function additionalContextOf(out) {
  const text = String(out).trim();
  for (const candidate of [text, text.split(/\r?\n/).pop()]) {
    try {
      const ctx = JSON.parse(candidate)?.hookSpecificOutput?.additionalContext;
      if (typeof ctx === 'string') return ctx;
    } catch { /* try the next form */ }
  }
  return undefined;
}

function countOf(haystack, needle) {
  let n = 0;
  for (let i = haystack.indexOf(needle); i >= 0; i = haystack.indexOf(needle, i + needle.length)) n++;
  return n;
}

/** Memories and knowledge a session_start result says it imported (zero when it says nothing). */
function importedOf(text) {
  try {
    const rows = JSON.parse(text).importSummary ?? [];
    return rows.reduce((n, r) => n + (Number(r.memoriesImported) || 0) + (Number(r.knowledgeImported) || 0), 0);
  } catch {
    return 0;
  }
}

export function summarize(stdout) {
  const events = stdout.split(/\r?\n/).filter((l) => l.trim().startsWith('{')).map((l) => {
    try { return JSON.parse(l); } catch { return null; }
  }).filter(Boolean);
  const toolUses = [];
  const toolUseById = new Map();
  const sessionStartResults = [];
  const hookContexts = [];
  const hookTexts = [];
  let result = null;
  let init = null;
  for (const e of events) {
    if (e.type === 'system' && e.subtype === 'init') init = e;
    if (e.type === 'assistant') {
      for (const block of e.message?.content ?? []) {
        if (block.type !== 'tool_use') continue;
        toolUses.push(block.name);
        toolUseById.set(block.id, block);
      }
    }
    if (e.type === 'user') {
      for (const block of e.message?.content ?? []) {
        if (block.type !== 'tool_result') continue;
        const use = toolUseById.get(block.tool_use_id);
        if (!use?.name?.endsWith('__session_start')) continue;
        const text = typeof block.content === 'string'
          ? block.content
          : (block.content ?? []).map((c) => c?.text ?? '').join('');
        sessionStartResults.push({ input: use.input ?? {}, text });
      }
    }
    if (e.type === 'system' && e.subtype === 'hook_response') {
      const ctx = additionalContextOf(e.output ?? e.stdout ?? '');
      if (typeof ctx === 'string') {
        hookTexts.push(ctx);
        hookContexts.push({
          hook: e.hook_name,
          chars: ctx.length,
          memory: ctx.includes('total-recall memory, loaded by the SessionStart hook'),
        });
      }
    }
    if (e.type === 'result') result = e;
  }
  const trTools = toolUses.filter((n) => n.startsWith('mcp__plugin_total-recall_'));
  // How many times each seeded memory reached the model: in the hook's context and in every
  // session_start result (a memory search the model chose to make is not counted).
  const deliveries = SEED.map((e) => [...hookTexts, ...sessionStartResults.map((r) => r.text)]
    .reduce((n, text) => n + countOf(text, e.content), 0));
  return {
    answer: result?.result ?? '',
    isError: result?.is_error ?? true,
    costUsd: result?.total_cost_usd ?? null,
    usage: result?.usage ?? null,
    numTurns: result?.num_turns ?? null,
    toolUses,
    calledSessionStart: trTools.some((n) => n.endsWith('__session_start')),
    calledAnyTotalRecallTool: trTools.length > 0,
    hookContexts,
    memoryHookFired: hookContexts.some((h) => h.memory),
    passedDeliveredToken: sessionStartResults.some((r) => typeof r.input?.delivered === 'string'),
    sessionStartResultChars: sessionStartResults.reduce((n, r) => n + r.text.length, 0),
    importedFromMachine: sessionStartResults.reduce((n, r) => n + importedOf(r.text), 0),
    deliveries,
    maxDeliveries: Math.max(0, ...deliveries),
    minDeliveries: Math.min(...deliveries),
    mcpServers: init?.mcp_servers ?? null,
  };
}

// ---- main ---------------------------------------------------------------------------------------

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  fs.mkdirSync(opts.out, { recursive: true });
  fs.mkdirSync(opts.scratch, { recursive: true });
  await checkClaude(opts.claude);
  const scratch = fs.mkdtempSync(path.join(opts.scratch, 'tr-startup-eval-'));
  const template = await buildTemplate(opts.engine, path.join(scratch, 'template'));
  const writeRows = () => fs.writeFileSync(path.join(opts.out, 'rows.json'), JSON.stringify(rows, null, 2));
  const rows = [];
  let i = 0;
  // Interleave variants and models so drift over time hits every cell alike.
  for (let rep = 0; rep < opts.n; rep++) {
    for (const scenario of opts.scenarios) for (const model of opts.models) {
      for (const variant of opts.variants) {
        i++;
        const runDir = path.join(scratch, `run-${i}`);
        const home = path.join(runDir, 'home');
        const cwd = path.join(runDir, 'cwd');
        fs.cpSync(template, home, { recursive: true });
        fs.mkdirSync(cwd, { recursive: true });
        const t0 = Date.now();
        const { prompt, graders } = SCENARIOS[scenario];
        const ran = await runClaude({ claude: opts.claude, prompt, pluginDir: variant.dir, model, home, cwd, budget: opts.budget });
        const s = summarize(ran.stdout);
        const grades = Object.fromEntries(Object.entries(graders).map(([k, g]) => [k, g(s.answer)]));
        const row = {
          scenario, variant: variant.name, model, rep, exit: ran.code, error: ran.error ?? null, ms: Date.now() - t0,
          grades, correct: Object.values(grades).every(Boolean), ...s,
        };
        rows.push(row);
        fs.writeFileSync(path.join(opts.out, `run-${String(i).padStart(3, '0')}.jsonl`), ran.stdout);
        writeRows(); // after every run, so a later failure loses nothing already graded
        process.stderr.write(`${i} ${scenario} ${variant.name} ${model} rep${rep}: ${JSON.stringify(grades)} `
          + `session_start=${row.calledSessionStart} memoryHook=${row.memoryHookFired} $${row.costUsd}`
          + (row.importedFromMachine ? ` WARNING: imported ${row.importedFromMachine} entries from this machine` : '')
          + (row.error ? ` ERROR: ${row.error}` : '') + '\n');
        removeDir(runDir);
      }
    }
  }
  writeRows();
  fs.writeFileSync(path.join(opts.out, 'summary.json'), JSON.stringify(aggregate(rows), null, 2));
  console.log(JSON.stringify(aggregate(rows), null, 2));
  removeDir(scratch);
}

export function aggregate(rows) {
  const cells = {};
  for (const r of rows) {
    const key = `${r.scenario} | ${r.variant} | ${r.model}`;
    const c = (cells[key] ??= { runs: 0, correct: 0, byGrader: {}, calledSessionStart: 0, passedDeliveredToken: 0, calledAnyTotalRecallTool: 0, memoryHookFired: 0, deliveredOnce: 0, duplicated: 0, missing: 0, importedFromMachine: 0, errors: 0, costUsd: 0, inputTokens: 0, turns: 0 });
    c.runs++;
    c.correct += r.correct ? 1 : 0;
    for (const [k, v] of Object.entries(r.grades)) c.byGrader[k] = (c.byGrader[k] ?? 0) + (v ? 1 : 0);
    c.calledSessionStart += r.calledSessionStart ? 1 : 0;
    c.calledAnyTotalRecallTool += r.calledAnyTotalRecallTool ? 1 : 0;
    c.memoryHookFired += r.memoryHookFired ? 1 : 0;
    c.passedDeliveredToken += r.passedDeliveredToken ? 1 : 0;
    c.deliveredOnce += r.maxDeliveries === 1 && r.minDeliveries === 1 ? 1 : 0;
    c.duplicated += r.maxDeliveries > 1 ? 1 : 0;
    c.missing += r.minDeliveries === 0 ? 1 : 0;
    c.importedFromMachine += r.importedFromMachine ? 1 : 0;
    c.errors += r.isError ? 1 : 0;
    c.costUsd += r.costUsd ?? 0;
    c.turns += r.numTurns ?? 0;
    const u = r.usage ?? {};
    c.inputTokens += (u.input_tokens ?? 0) + (u.cache_read_input_tokens ?? 0) + (u.cache_creation_input_tokens ?? 0);
  }
  for (const c of Object.values(cells)) {
    c.costUsd = Number(c.costUsd.toFixed(4));
    c.avgCostUsd = Number((c.costUsd / c.runs).toFixed(5));
    c.avgInputTokens = Math.round(c.inputTokens / c.runs);
    c.avgTurns = Number((c.turns / c.runs).toFixed(1));
    delete c.inputTokens;
    delete c.turns;
  }
  return cells;
}

import { pathToFileURL } from 'node:url';
if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  main().catch((e) => { console.error(e); process.exit(1); });
}
