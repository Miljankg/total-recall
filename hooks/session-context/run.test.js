// hooks/session-context/run.test.js — the SessionStart memory hook (direct injection of pins and
// the hot tier). The engine side (what it prints) is tested in StartupContextTests; this file tests
// the wrapper: it runs the provisioned engine with the right arguments and stdin, passes one whole
// JSON object through, and turns everything else into the no-op "{}".

import { test, describe } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { detectRid, getBinaryName } from '../../scripts/fetch-binary.js';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const RID = detectRid(process.platform, process.arch);
const skip = process.platform === 'win32' ? 'run.sh needs bash; not run on Windows'
  : RID === null ? 'no engine RID on this platform' : false;

const CONTEXT = { hookSpecificOutput: { hookEventName: 'SessionStart', additionalContext: '## Pinned directives (always follow)\n- PIN' } };

// Records its argv and stdin, then prints what FAKE_ENGINE_MODE says.
const FAKE_ENGINE = `#!/usr/bin/env node
import fs from 'node:fs';
const stdin = fs.readFileSync(0, 'utf8');
if (process.env.FAKE_ENGINE_LOG) fs.writeFileSync(process.env.FAKE_ENGINE_LOG, JSON.stringify({ argv: process.argv.slice(2), stdin }));
const mode = process.env.FAKE_ENGINE_MODE ?? 'ok';
if (mode === 'ok') process.stdout.write(${JSON.stringify(JSON.stringify(CONTEXT))} + '\\n');
else if (mode === 'raw') process.stdout.write(process.env.FAKE_ENGINE_RAW ?? '');
else if (mode === 'exit1') { process.stdout.write('{}'); process.exit(1); }
`;

function makeTree({ withEngine = true } = {}) {
  const base = fs.mkdtempSync(path.join(os.tmpdir(), 'tr-session-context-hook-'));
  const root = path.join(base, 'plugin');
  for (const rel of ['hooks/session-context/run.sh', 'hooks/engine-path.js', 'pi/floor.js', 'scripts/fetch-binary.js']) {
    const dest = path.join(root, rel);
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    fs.copyFileSync(path.join(repoRoot, rel), dest);
  }
  fs.writeFileSync(path.join(root, 'package.json'), JSON.stringify({ name: 'tree', version: '0.0.0', type: 'module' }));
  if (withEngine) {
    const binDir = path.join(root, 'binaries', RID);
    fs.mkdirSync(binDir, { recursive: true });
    const bin = path.join(binDir, getBinaryName(RID));
    fs.writeFileSync(bin, FAKE_ENGINE);
    fs.chmodSync(bin, 0o755);
  }
  return { base, root, log: path.join(base, 'engine.json'), cleanup: () => fs.rmSync(base, { recursive: true, force: true }) };
}

function run(tree, { env = {}, stdin = '{"source":"startup","cwd":"/tmp/repo"}' } = {}) {
  const clean = { ...process.env };
  for (const k of ['CURSOR_PLUGIN_ROOT', 'COPILOT_CLI']) delete clean[k];
  for (const k of Object.keys(clean)) if (k.startsWith('FAKE_ENGINE_')) delete clean[k];
  return spawnSync('bash', [path.join(tree.root, 'hooks', 'session-context', 'run.sh')], {
    encoding: 'utf8',
    input: stdin,
    timeout: 15_000,
    env: { ...clean, CLAUDE_PLUGIN_ROOT: tree.root, FAKE_ENGINE_LOG: tree.log, ...env },
  });
}

function withTree(opts, fn) {
  const tree = makeTree(opts);
  try { fn(tree); } finally { tree.cleanup(); }
}

describe('session-context/run.sh', { skip }, () => {
  test('runs `startup-context --host claude-code` with the hook payload on stdin and passes its object through', () => {
    withTree({}, (tree) => {
      const ran = run(tree);
      assert.equal(ran.status, 0);
      assert.deepEqual(JSON.parse(ran.stdout), CONTEXT);
      const seen = JSON.parse(fs.readFileSync(tree.log, 'utf8'));
      assert.deepEqual(seen.argv, ['startup-context', '--host', 'claude-code']);
      assert.equal(seen.stdin, '{"source":"startup","cwd":"/tmp/repo"}');
    });
  });

  test('prints {} without running anything when the engine is not provisioned', () => {
    withTree({ withEngine: false }, (tree) => {
      const ran = run(tree);
      assert.equal(ran.status, 0);
      assert.equal(ran.stdout, '{}\n');
    });
  });

  for (const [name, env] of [
    ['the engine fails', { FAKE_ENGINE_MODE: 'exit1' }],
    ['the engine prints nothing', { FAKE_ENGINE_MODE: 'raw', FAKE_ENGINE_RAW: '' }],
    ['the output is cut off', { FAKE_ENGINE_MODE: 'raw', FAKE_ENGINE_RAW: '{"hookSpecificOutput":{"additionalContext":"PI' }],
    ['the output is not an object', { FAKE_ENGINE_MODE: 'raw', FAKE_ENGINE_RAW: '["x"]' }],
  ]) {
    test(`prints {} when ${name}`, () => {
      withTree({}, (tree) => {
        const ran = run(tree, { env });
        assert.equal(ran.status, 0);
        assert.equal(ran.stdout, '{}\n');
      });
    });
  }

  for (const [host, env] of [['Cursor', { CURSOR_PLUGIN_ROOT: '/x' }], ['Copilot CLI', { COPILOT_CLI: '1' }]]) {
    test(`${host}: prints {} and does not run the engine`, () => {
      withTree({}, (tree) => {
        const ran = run(tree, { env });
        assert.equal(ran.stdout, '{}\n');
        assert.equal(fs.existsSync(tree.log), false);
      });
    });
  }
});
