import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const source = readFileSync(new URL('../index.js', import.meta.url), 'utf8');
const description = 'Implement the approved saved-data-log popup workflow using the Live tab’s native ENTRY and arrow-only SPIN. Apply physical SQLite and graph-timing sidecar rename, internal RecordingTune labels and catalog RecordingFiles path together. Verify collision and Cancel without altering recording ID or samples.';
const snapshot = {
  task: {id: '42d8c701', projectId: 'logger', title: 'Rename a saved data log using the Live tab tune controls',
    status: 'in_progress', subStatus: 'active', updatedAt: 'revision', description,
    implementationChecklistJson: '[{"Item":"Replay renamed file","Done":false}]'},
  checklistSummary: {done: 0, total: 1, pending: 1},
  checklist: [{item: 'Verify the metadata on disk and in the catalog', status: 'pending'}],
};

// Exercise both entry points with the native board response and no live card mutation.
function handler(name, scope = 'logger', card = snapshot) {
  const start = source.indexOf(`      case "${name}": {`);
  const end = source.indexOf('\n      case "', start + 1);
  const body = source.slice(start, end).replace(/^      case "[^"]+": \{/, '').replace(/\}\s*$/, '');
  const format = source.slice(source.indexOf('function formatTaskRequirements'), source.indexOf('const server ='));
  const setup = `const resolveProjectScope = async () => ({id: project});
    const resolveScopedProjectId = async () => ({projectId: project});
    const seg = encodeURIComponent;
    const apiCall = async (url) => url.includes('/reports?') ? {count:0} : snapshot;`;
  return new (Object.getPrototypeOf(async function () {}).constructor)(
    'args', 'project', 'snapshot', format + setup + body)({taskId: '42d8c701', agentName: 'owner'}, scope, card);
}

for (const name of ['get_task_detail', 'get_my_active_task']) {
  test(`${name} delivers the complete Logger requirement and both checklist types`, async () => {
    const result = await handler(name);
    const text = result.content[0].text;
    assert(text.includes(description));
    assert.match(text, /Replay renamed file/);
    assert.match(text, /Verify the metadata on disk and in the catalog/);
    assert.match(text, /Revision: revision/);
  });
}

test('a scoped detail request does not disclose another project’s requirements', async () => {
  const result = await handler('get_task_detail', 'different');
  assert.equal(result.isError, true);
  assert(!result.content[0].text.includes(description));
});

test('native assignment headers include owned queued cards and exclude paused or foreign cards', async () => {
  const prior = process.env.MULTITERMINAL_NAME;
  process.env.MULTITERMINAL_NAME = 'owner';
  try {
    for (const [subStatus, assignee, expected] of [
      ['active', 'owner', true], ['queued', 'owner', true],
      ['paused', 'owner', false], ['queued', 'other', false],
    ]) {
      const card = {...snapshot, task: {...snapshot.task, subStatus, assignee}};
      const result = await handler('get_task_detail', 'logger', card);
      assert.equal(result.content[0].text.includes('Native assignment header:'), expected);
    }
  } finally {
    if (prior === undefined) delete process.env.MULTITERMINAL_NAME;
    else process.env.MULTITERMINAL_NAME = prior;
  }
});
