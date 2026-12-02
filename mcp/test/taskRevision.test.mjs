import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
const source = readFileSync(process.env.MULTITERMINAL_MCP_UNDER_TEST || new URL('../index.js', import.meta.url), 'utf8');
const start = source.indexOf('      case "update_task_status": {');
const end = source.indexOf('      case "rename_task": {', start);
assert(start >= 0 && end > start);
const body = source.slice(start, end).replace(/^      case "update_task_status": \{/, '').replace(/\}\s*$/, '');
const run = new (Object.getPrototypeOf(async function(){}).constructor)('args', 'resolveProjectScope', 'apiCall', 'seg', body);
async function invoke(args, current = { projectId: 'p', assignee: 'owner', updatedAt: 'new' }) {
  const calls = [];
  const result = await run(args, async () => ({ id: 'p' }), async (...call) => { calls.push(call); return current; }, encodeURIComponent);
  return { result, calls };
}
test('terminal statuses require original revision and pass it unchanged', async () => {
  for (const status of ['done', 'todo', 'suggestion']) {
    const missing = await invoke({taskId:'t', status, updatedBy:'owner'});
    assert.equal(missing.result.isError, true);
    assert.equal(missing.calls.length, 0);
    const stale = await invoke({taskId:'t', status, updatedBy:'owner', expectedUpdatedAt:'original'});
    assert.equal(stale.calls[1][2].expectedUpdatedAt, 'original');
  }
});
test('foreign scope and changed owner cannot complete', async () => {
  assert.equal((await invoke({taskId:'t',status:'done',updatedBy:'owner',expectedUpdatedAt:'original'}, {projectId:'other'})).result.isError, true);
  assert.equal((await invoke({taskId:'t',status:'done',updatedBy:'owner',expectedUpdatedAt:'original'}, {projectId:'p',assignee:'other',updatedAt:'new'})).result.isError, true);
});
