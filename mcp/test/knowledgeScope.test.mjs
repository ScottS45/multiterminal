// Exercise the real handler with isolated REST/project-resolution doubles.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const source = readFileSync(new URL('../index.js', import.meta.url), 'utf8');
const marker = 'case "query_knowledge":';
const start = source.indexOf(marker);
const end = source.indexOf('case "add_knowledge":', start);
assert.ok(start > 0 && end > start, 'knowledge handler boundaries');
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const handler = new AsyncFunction('args', 'apiCall', 'resolveProjectScope', source.slice(start + marker.length, end));

test('knowledge uses current project without an extra provider lookup when explicit', async () => {
  let called;
  const result = await handler({ query: 'pattern', projectId: 'project-a' }, async path => { called = path; return { results: [] }; }, () => { throw new Error('unnecessary lookup'); });
  assert.equal(result.isError, undefined);
  assert.equal(new URL(called, 'http://fixture').searchParams.get('projectId'), 'project-a');
  assert.equal(new URL(called, 'http://fixture').searchParams.has('includeShared'), false);
});

test('knowledge resolves existing terminal project on demand', async () => {
  let called;
  await handler({ query: 'pattern', includeShared: true }, async path => { called = path; return { results: [] }; }, async () => ({ id: 'project-a' }));
  const params = new URL(called, 'http://fixture').searchParams;
  assert.equal(params.get('projectId'), 'project-a');
  assert.equal(params.get('includeShared'), 'true');
});

test('knowledge refuses absent and wildcard scopes before data access', async () => {
  for (const projectId of [undefined, 'all']) {
    const result = await handler({ query: 'pattern', projectId }, () => { throw new Error('unscoped API access'); }, async () => ({ id: null, degraded: true }));
    assert.equal(result.isError, true);
  }
});
