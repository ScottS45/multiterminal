import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const source = readFileSync(new URL('../index.js', import.meta.url), 'utf8').replace(/\r\n/g, '\n');
const AsyncFunction = Object.getPrototypeOf(async function() {}).constructor;

function handler(name) {
  const start = source.indexOf(`      case "${name}": {`);
  const end = source.indexOf('\n      }\n', start);
  assert(start >= 0 && end > start);
  const body = source.slice(start, end).replace(/^      case "[^"]+": \{/, '').replace(/\}\s*$/, '');
  return new AsyncFunction('args', 'apiCall', 'seg', 'taskUpdateActor', body);
}

test('checklist changes do not require a pipeline or make extra reads', async () => {
  const cases = [
    ['update_task_checklist', {taskId: 't', itemIndex: 0, newStatus: 'testing'}],
    ['update_checklist', {taskId: 't', checklistJson: '[]'}],
    ['append_checklist_items', {taskId: 't', itemsJson: '[{"item":"verify","dependsOn":[0],"gloss":{"what":"Verify output"}}]'}],
  ];
  for (const [name, args] of cases) {
    const calls = [];
    const result = await handler(name)(args, async (...call) => {
      calls.push(call);
      return {itemName: 'verify', previousStatus: 'coding', newStatus: 'testing'};
    }, encodeURIComponent, toolArgs => ({ updatedBy: toolArgs.updatedBy }));
    assert.equal(calls.length, 1, name);
    if (name === 'append_checklist_items') {
      const item = JSON.parse(calls[0][2].itemsJson)[0];
      assert.deepEqual(item.dependsOn, [0]);
      assert.equal(item.gloss.what, 'Verify output');
    }
    assert.doesNotMatch(result.content[0].text, /PIPELINE REQUIRED|Skill\(skill="pipeline"\)/);
  }
});
