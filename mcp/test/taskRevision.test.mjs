import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
const source = readFileSync(process.env.MULTITERMINAL_MCP_UNDER_TEST || new URL('../index.js', import.meta.url), 'utf8');
const start = source.indexOf('      case "update_task_status": {');
const end = source.indexOf('      case "rename_task": {', start);
assert(start >= 0 && end > start);
const body = source.slice(start, end).replace(/^      case "update_task_status": \{/, '').replace(/\}\s*$/, '');
const run = new (Object.getPrototypeOf(async function(){}).constructor)(
  'args', 'resolveProjectScope', 'apiCall', 'seg', 'taskUpdateActor', body);
const actorBody = source.slice(source.indexOf('function taskUpdateActor('), source.indexOf('async function apiCall('));
const actorFactory = new Function('process', actorBody + '\nreturn taskUpdateActor;');
async function invoke(args, current = { projectId: 'p', assignee: 'owner', updatedAt: 'new',
    implementationSummary: 'Implemented physical file and sidecar rename.',
    testResults: 'Verified the original popup, file and catalog revision criteria.' }, env = {}, readback = undefined) {
  const calls = [];
  const result = await run(args, async () => ({ id: 'p' }), async (...call) => {
    calls.push(call);
    if (calls.length !== 3) return current;
    if (readback instanceof Error) throw readback;
    return readback || { ...current, status: args.status === 'paused' ? 'in_progress' : args.status,
      subStatus: args.status === 'paused' ? 'paused' : null };
  }, encodeURIComponent, actorFactory({ env }));
  return { result, calls };
}
test('terminal statuses require original revision and pass it unchanged', async () => {
  for (const status of ['paused', 'done', 'todo', 'suggestion']) {
    const missing = await invoke({taskId:'t', status, updatedBy:'owner'});
    assert.equal(missing.result.isError, true);
    assert.equal(missing.calls.length, 0);
    const stale = await invoke({taskId:'t', status, updatedBy:'owner', expectedUpdatedAt:'original', requirementsVerified:true});
    assert.equal(stale.calls[1][2].expectedUpdatedAt, 'original');
  }
});
test('a successful display-name edit cannot close the Logger rename card without original criteria review', async () => {
  const result = await invoke({taskId:'42d8c701',status:'done',updatedBy:'owner',expectedUpdatedAt:'new'},
    {projectId:'p',assignee:'owner',updatedAt:'new',
     implementationSummary:'Changed the display name on Live Logging.',
     testResults:'Display name survived replay.'});
  assert.equal(result.result.isError, true);
  assert.equal(result.calls.length, 1);
  assert.match(result.result.content[0].text, /full original card/);
});
test('research can close with findings alone but empty evidence cannot close', async () => {
  const args = {taskId:'t', status:'done', updatedBy:'owner', expectedUpdatedAt:'new', requirementsVerified:true};
  const card = {projectId:'p', assignee:'owner', updatedAt:'new'};
  assert.equal((await invoke(args, card)).result.isError, true);
  card.implementationSummary = 'Compared both proposals against the requested criteria. See detailed findings.';
  assert.equal((await invoke(args, card)).calls[1][2].status, 'done');
});
test('foreign scope and changed owner cannot complete', async () => {
  assert.equal((await invoke({taskId:'t',status:'done',updatedBy:'owner',expectedUpdatedAt:'original'}, {projectId:'other'})).result.isError, true);
  assert.equal((await invoke({taskId:'t',status:'done',updatedBy:'owner',expectedUpdatedAt:'original'}, {projectId:'p',assignee:'other',updatedAt:'new'})).result.isError, true);
});

test('managed Antigravity uses its registered actor and refuses another owner', async () => {
  const env = {
    MULTITERMINAL_MANAGED_ANTIGRAVITY: '1', MULTITERMINAL_NAME: 'owner', MULTITERMINAL_PROJECT_ID: 'p'
  };
  const args = { taskId: 't', status: 'done', requirementsVerified: true, expectedUpdatedAt: 'original' };
  const accepted = await invoke(args, undefined, env);
  assert.equal(accepted.calls[1][2].updatedBy, 'owner');
  assert.equal(accepted.calls[1][2].expectedAssignee, 'owner');
  const changed = await invoke(args, { projectId: 'p', assignee: 'other', updatedAt: 'new' }, env);
  assert.equal(changed.result.isError, true);
  assert.equal(changed.calls.length, 1);
  await assert.rejects(invoke({ ...args, updatedBy: 'other' }, undefined, env), /registered identity/);
});


test('closeout readback confirms stored status and only advises reconciliation after Done', async () => {
  const args = {taskId:'t', status:'done', updatedBy:'owner', expectedUpdatedAt:'new', requirementsVerified:true};
  const completed = await invoke(args);
  assert.equal(completed.calls.length, 3);
  assert.match(completed.result.content[0].text, /scoped checkpoint and project knowledge/);
  for (const readback of [new Error('unavailable'), {projectId:'p',status:'in_progress'}, {projectId:'other',status:'done'}]) {
    const ambiguous = await invoke(args, undefined, {}, readback);
    assert.equal(ambiguous.result.isError, true);
    assert.match(ambiguous.result.content[0].text, /before retrying/);
    assert.equal(ambiguous.calls.filter(call => call[1] === 'PATCH').length, 1);
  }
  const paused = await invoke({...args,status:'paused'});
  assert.match(paused.result.content[0].text, /status updated to: paused/);
  assert.doesNotMatch(paused.result.content[0].text, /Closeout/);
});
