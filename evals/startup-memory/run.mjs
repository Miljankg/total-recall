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
//     --models claude-haiku-5-5,claude-sonnet-5-5 --n 10 --out <results dir>
//
// Both plugin dirs need a provisioned engine under binaries/<rid>/ (the MCP server and the hooks use
// it); --engine is used only to seed the store. Runs happen in --scratch (default: <out>/../scratch),
// which must be outside the home directory, with the user's settings and claude.ai connectors off.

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
  const opts = { variants: [], scenarios: Object.keys(SCENARIOS), models: ['claude-haiku-5-5'], n: 5, out: null, engine: null, budget: 0.5, scratch: null };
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
 * cortex variables would send it to a remote.
 */
export function childEnv(parentEnv, home) {
  const env = { ...parentEnv, TOTAL_RECALL_HOME: home };
  for (const key of Object.keys(env)) {
    if (key === 'TOTAL_RECALL_DB_PATH' || key.startsWith('TOTAL_RECALL_CORTEX_')) delete env[key];
  }
  return env;
}

/** Run the engine's MCP server on `home` and call `calls` ([name, args] pairs) in order. */
async function mcpCalls(engine, home, calls) {
  const child = spawn(engine, ['serve'], { env: childEnv(process.env, home), stdio: ['pipe', 'pipe', 'ignore'] });
  let buf = '';
  const waiters = new Map();
  child.stdout.setEncoding('utf8').on('data', (c) => {
    buf += c;
    let i;
    while ((i = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, i);
      buf = buf.slice(i + 1);
      try { const m = JSON.parse(line); waiters.get(m.id)?.(m); } catch { /* not a response */ }
    }
  });
  let id = 0;
  const call = (method, params) => new Promise((resolve, reject) => {
    const k = ++id;
    const timer = setTimeout(() => reject(new Error(`MCP ${method} timed out`)), 120_000);
    waiters.set(k, (m) => { clearTimeout(timer); resolve(m); });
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
    child.kill();
    await new Promise((r) => child.once('exit', r));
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
  await mcpCalls(engine, dir, [['session_start', {}]]);
  await mcpCalls(engine, dir, SEED.map(({ content, ...rest }) => ['memory_store', { content, ...rest }]));
  const check = fs.mkdtempSync(dir + '-check-');
  fs.cpSync(dir, check, { recursive: true });
  try {
    const [start, s1, s2] = await mcpCalls(engine, check, [
      ['session_start', {}],
      ['memory_search', { query: 'staging database for Larkspur' }],
      ['memory_search', { query: 'deploy freeze weekday' }],
    ]);
    for (const e of SEED) if (!start.includes(e.content)) throw new Error(`session_start does not return: ${e.content}`);
    if (!s1.includes('heron-stg-7')) throw new Error('memory_search does not find the hot fact');
    if (!s2.includes('Thursdays')) throw new Error('memory_search does not find the pinned fact');
  } finally {
    fs.rmSync(check, { recursive: true, force: true });
  }
  return dir;
}

// ---- one run ------------------------------------------------------------------------------------

function runClaude({ prompt, pluginDir, model, home, cwd, budget }) {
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
    // Only total-recall can answer; the working directory is empty. File and web tools are off so a
    // model cannot wander into the machine's own files (or write anywhere).
    '--disallowedTools', 'Bash', 'Write', 'Edit', 'NotebookEdit', 'WebFetch', 'WebSearch', 'Read', 'Grep', 'Glob',
  ];
  // ENABLE_CLAUDEAI_MCP_SERVERS=false: no claude.ai connectors (mail, drive...) in eval sessions.
  const env = { ...childEnv(process.env, home), ENABLE_CLAUDEAI_MCP_SERVERS: 'false' };
  for (const k of ['CLAUDE_PLUGIN_ROOT', 'CURSOR_PLUGIN_ROOT', 'COPILOT_CLI', 'CLAUDECODE']) delete env[k];
  return new Promise((resolve) => {
    // No shell: on Windows a shell joins the arguments unescaped and splits the prompt.
    const child = spawn('claude', args, { cwd, env, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8').on('data', (c) => { stdout += c; });
    child.stderr.setEncoding('utf8').on('data', (c) => { stderr += c; });
    const watchdog = setTimeout(() => child.kill(), 300_000);
    child.on('close', (code) => { clearTimeout(watchdog); resolve({ code, stdout, stderr }); });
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
  const scratch = fs.mkdtempSync(path.join(opts.scratch, 'tr-startup-eval-'));
  const template = await buildTemplate(opts.engine, path.join(scratch, 'template'));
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
        const ran = await runClaude({ prompt, pluginDir: variant.dir, model, home, cwd, budget: opts.budget });
        const s = summarize(ran.stdout);
        const grades = Object.fromEntries(Object.entries(graders).map(([k, g]) => [k, g(s.answer)]));
        const row = {
          scenario, variant: variant.name, model, rep, exit: ran.code, ms: Date.now() - t0,
          grades, correct: Object.values(grades).every(Boolean), ...s,
        };
        rows.push(row);
        fs.writeFileSync(path.join(opts.out, `run-${String(i).padStart(3, '0')}.jsonl`), ran.stdout);
        process.stderr.write(`${i} ${scenario} ${variant.name} ${model} rep${rep}: ${JSON.stringify(grades)} `
          + `session_start=${row.calledSessionStart} memoryHook=${row.memoryHookFired} $${row.costUsd}\n`);
        fs.rmSync(runDir, { recursive: true, force: true });
      }
    }
  }
  fs.writeFileSync(path.join(opts.out, 'rows.json'), JSON.stringify(rows, null, 2));
  fs.writeFileSync(path.join(opts.out, 'summary.json'), JSON.stringify(aggregate(rows), null, 2));
  console.log(JSON.stringify(aggregate(rows), null, 2));
  fs.rmSync(scratch, { recursive: true, force: true });
}

export function aggregate(rows) {
  const cells = {};
  for (const r of rows) {
    const key = `${r.scenario} | ${r.variant} | ${r.model}`;
    const c = (cells[key] ??= { runs: 0, correct: 0, byGrader: {}, calledSessionStart: 0, passedDeliveredToken: 0, calledAnyTotalRecallTool: 0, memoryHookFired: 0, deliveredOnce: 0, duplicated: 0, missing: 0, errors: 0, costUsd: 0, inputTokens: 0, turns: 0 });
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
