import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';

const source = readFileSync(new URL('../index.js', import.meta.url), 'utf8');
const start = source.indexOf('const MANAGED_SCOPED_TOOLS');
const end = source.indexOf('// Shared scope resolution', start);
assert(start >= 0 && end > start);
const factory = new Function('process', 'apiCall', 'seg', 'path', 'realpathSync',
  `${source.slice(start, end)}\nreturn { authorizeManagedScopedTool, MANAGED_SCOPED_TOOLS };`);
const manifest = readFileSync(new URL('../managed-scoped-tools.json', import.meta.url), 'utf8');

test('search tools stay outside the managed automatic approval manifest', () => {
  const tools = JSON.parse(manifest).tools;
  assert.equal(tools.includes('search_code'), false);
  assert.equal(tools.includes('search_files'), false);
});

function fixture(task = { projectId: 'abcdef12', assignee: 'Morgan' }) {
  const calls = [];
  const env = { MULTITERMINAL_MANAGED_ANTIGRAVITY: '1', MULTITERMINAL_PROJECT_ID: 'abcdef12', MULTITERMINAL_NAME: 'Morgan', MULTITERMINAL_MANAGED_TOOL_MANIFEST: manifest };
  const api = async url => {
    calls.push(url);
    if (url === '/api/projects') return { projects: [{ id: 'abcdef12', path: path.resolve('project') }] };
    return task;
  };
  const policy = factory({ env }, api, encodeURIComponent, path, p => path.resolve(p));
  return { ...policy, calls, env };
}

test('managed project and knowledge calls stay bound to the registered project', async () => {
  const { authorizeManagedScopedTool: check } = fixture();
  for (const name of ['list_tasks', 'query_knowledge', 'add_knowledge', 'search_project_intelligence']) {
    await assert.rejects(check(name, { projectId: 'other' }), /another project/);
    await assert.rejects(check(name, { projectId: 'all' }), /another project/);
  }
  const args = { query: 'example' };
  await check('query_knowledge', args);
  assert.equal(args.projectId, 'abcdef12');
});

test('managed task workflow binds project and agent and forbids takeovers', async () => {
  const f = fixture();
  for (const name of ['claim_task', 'get_my_active_task', 'get_my_pickable_tasks', 'get_active_worktree']) {
    assert.ok(f.MANAGED_SCOPED_TOOLS.has(name));
    const args = {};
    await f.authorizeManagedScopedTool(name, args);
    assert.equal(args.projectId, 'abcdef12');
    assert.equal(name === 'claim_task' ? args.assignee : args.agentName, 'Morgan');
    await assert.rejects(f.authorizeManagedScopedTool(name, { projectId: 'all' }), /another project/);
    await assert.rejects(f.authorizeManagedScopedTool(name, { projectId: '99999999' }), /another project/);
    await assert.rejects(f.authorizeManagedScopedTool(name, name === 'claim_task' ? { assignee: 'Other' } : { agentName: 'Other' }), /only claim|identity/);
  }
  await assert.rejects(f.authorizeManagedScopedTool('claim_task', { reassign: true }), /take over/);
});

test('claim sends its managed binding to the atomic server check and preserves unmanaged semantics', async () => {
  const begin = source.indexOf('      case "claim_task": {');
  const finish = source.indexOf('      case "list_terminals": {', begin);
  assert.ok(begin >= 0 && finish > begin);
  const body = source.slice(begin, finish).replace(/^      case "claim_task": \{/, '').replace(/\}\s*$/, '');
  const AsyncFunction = Object.getPrototypeOf(async function() {}).constructor;
  const run = new AsyncFunction('args', 'resolveProjectScope', 'apiCall', 'seg', body);
  const f = fixture();
  const args = { taskId: 't' };
  await f.authorizeManagedScopedTool('claim_task', args);
  let sent;
  await run(args, async () => ({ id: 'abcdef12' }), async (_url, _method, payload) => { sent = payload; }, encodeURIComponent);
  assert.deepEqual(sent, { assignee: 'Morgan', reassign: false, expectedProjectId: 'abcdef12' });
  await run({ taskId: 't', assignee: 'Other', reassign: true, projectId: 'all' }, async () => ({ id: 'abcdef12' }),
    async (_url, _method, payload) => { sent = payload; }, encodeURIComponent);
  assert.deepEqual(sent, { assignee: 'Other', reassign: true });
});

test('task reads require project; writes additionally require the current owner', async () => {
  const foreign = fixture({ projectId: '99999999', assignee: 'Morgan' });
  await assert.rejects(foreign.authorizeManagedScopedTool('get_task_files', { taskId: 't' }), /another project/);
  const otherOwner = fixture({ projectId: 'abcdef12', assignee: 'Other' });
  await otherOwner.authorizeManagedScopedTool('get_task_reports', { taskId: 't' });
  await assert.rejects(otherOwner.authorizeManagedScopedTool('update_task_plan', { taskId: 't' }), /current task owner/);
  await fixture().authorizeManagedScopedTool('update_task_plan', { taskId: 't' });
});

test('report and file writes require same-project ownership and scoped files', async () => {
  for (const name of ['save_task_report', 'link_task_file', 'unlink_task_file']) {
    assert.ok(JSON.parse(manifest).tools.includes(name));
    const args = { taskId: 't', filePath: path.resolve('project', 'file.cs'), addedBy: 'Morgan' };
    await fixture().authorizeManagedScopedTool(name, args);
    await assert.rejects(fixture({ projectId: 'abcdef12', assignee: 'Other' }).authorizeManagedScopedTool(name, args), /current task owner/);
    await assert.rejects(fixture({ projectId: '99999999', assignee: 'Morgan' }).authorizeManagedScopedTool(name, args), /another project/);
    if (name !== 'save_task_report')
      await assert.rejects(fixture().authorizeManagedScopedTool(name, { ...args, filePath: path.resolve('foreign', 'file.cs') }), /outside/);
  }
  await assert.rejects(fixture().authorizeManagedScopedTool('link_task_file', { taskId: 't', addedBy: 'Other' }), /identity/);
});

test('report and file handlers send atomic identity only for managed requests', async () => {
  const AsyncFunction = Object.getPrototypeOf(async function() {}).constructor;
  for (const [name, next] of [['link_task_file', 'unlink_task_file'], ['unlink_task_file', 'get_task_files'], ['save_task_report', 'get_task_reports']]) {
    const begin = source.indexOf(`      case "${name}": {`);
    const finish = source.indexOf(`      case "${next}": {`, begin);
    assert.ok(begin >= 0 && finish > begin);
    const body = source.slice(begin, finish).replace(/^      case "[^"]+": \{/, '').replace(/\}\s*$/, '');
    const run = new AsyncFunction('args', 'process', 'apiCall', 'seg', 'taskUpdateActor', body);
    for (const managed of [true, false]) {
      let sent;
      await run({ taskId: 't', filePath: 'file', addedBy: 'Morgan', agentName: 'reviewer', reportContent: 'report' },
        { env: { MULTITERMINAL_MANAGED_ANTIGRAVITY: managed ? '1' : '0' } },
        async (_url, _method, payload) => { sent = payload; return { fileCount: 1, reportId: 'r' }; }, encodeURIComponent,
        () => ({ updatedBy: 'Morgan', managedProjectId: 'abcdef12' }));
      assert.equal(sent.managedProjectId, managed ? 'abcdef12' : undefined);
      assert.equal(sent.updatedBy, managed ? 'Morgan' : undefined);
      if (name === 'save_task_report') assert.equal(sent.agentName, 'reviewer');
    }
  }
});

test('search accepts only canonical paths under registered project roots', async () => {
  const { authorizeManagedScopedTool: check } = fixture();
  await check('search_code', { path: path.resolve('project', 'src') });
  await assert.rejects(check('search_files', { path: path.resolve('project-other') }), /outside/);
  await assert.rejects(check('search_code', { path: 'relative' }), /absolute/);
});

test('managed calls fail closed without identity; unmanaged behavior is unchanged', async () => {
  const f = fixture();
  delete f.env.MULTITERMINAL_NAME;
  await assert.rejects(f.authorizeManagedScopedTool('list_tasks', {}), /identity/);
  delete f.env.MULTITERMINAL_MANAGED_ANTIGRAVITY;
  await f.authorizeManagedScopedTool('list_tasks', { projectId: 'all' });
});

test('quick tasks bind creator and every attributed file to the project', async () => {
  const { authorizeManagedScopedTool: check } = fixture();
  const args = { createdBy: 'Morgan', filePaths: [path.resolve('project', 'a.txt')] };
  await check('create_quick_task', args);
  assert.equal(args.projectId, 'abcdef12');
  await assert.rejects(check('create_quick_task', { ...args, createdBy: 'Other' }), /identity/);
  await assert.rejects(check('create_quick_task', { ...args, filePaths: [path.resolve('project-other', 'a.txt')] }), /outside/);
  await assert.rejects(check('create_quick_task', { ...args, filePaths: [] }), /project file/);
});

test('session history requires a same-project task and memory uses the registered root', async () => {
  const f = fixture();
  await assert.rejects(f.authorizeManagedScopedTool('search_session_history', { query: 'text' }), /task is required/);
  await f.authorizeManagedScopedTool('search_session_history', { taskId: 't', query: 'text' });
  const foreign = fixture({ projectId: '99999999', assignee: 'Morgan' });
  await assert.rejects(foreign.authorizeManagedScopedTool('search_session_history', { taskId: 't' }), /another project/);
  const args = { query: 'text' };
  await f.authorizeManagedScopedTool('search_session_memory', args);
  assert.equal(args.projectPath, path.resolve('project'));
  await assert.rejects(f.authorizeManagedScopedTool('search_session_memory', { projectPath: path.resolve('project-other') }), /outside/);
  await assert.rejects(f.authorizeManagedScopedTool('search_session_memory', { projectPath: path.resolve('project', 'src') }), /outside/);
});

test('roster is bound to project ID and task images cannot use a foreign task', async () => {
  const f = fixture();
  const args = { projectPath: path.resolve('project') };
  await f.authorizeManagedScopedTool('get_team_roster', args);
  assert.equal(args.projectPath, undefined);
  await assert.rejects(f.authorizeManagedScopedTool('get_team_roster', { projectPath: path.resolve('other') }), /outside/);
  const foreign = fixture({ projectId: '99999999', assignee: 'Morgan' });
  await assert.rejects(foreign.authorizeManagedScopedTool('get_checklist_item_images', { taskId: 't' }), /another project/);
});

test('roster without a path uses the project ID without looking up a missing root', async () => {
  const f = fixture();
  await f.authorizeManagedScopedTool('get_team_roster', {});
  assert.deepEqual(f.calls, []);
});

test('quick tasks resolve missing descendants through their nearest existing ancestor', async () => {
  const root = path.resolve('project');
  const outside = path.resolve('elsewhere');
  const existingLink = path.join(root, 'outside-link');
  const env = { MULTITERMINAL_MANAGED_ANTIGRAVITY: '1', MULTITERMINAL_PROJECT_ID: 'abcdef12', MULTITERMINAL_NAME: 'Morgan', MULTITERMINAL_MANAGED_TOOL_MANIFEST: manifest };
  const api = async () => ({ projects: [{ id: 'abcdef12', path: root }] });
  const resolveExisting = p => {
    if (p === root || p === outside) return p;
    if (p === existingLink) return outside;
    const error = new Error('missing');
    error.code = p === path.join(root, 'blocked') ? 'EACCES' : 'ENOENT';
    throw error;
  };
  const { authorizeManagedScopedTool: check } = factory({ env }, api, encodeURIComponent, path, resolveExisting);
  await check('create_quick_task', { filePaths: [path.join(root, 'new-dir', 'new-file.cs')] });
  await assert.rejects(check('create_quick_task', { filePaths: [path.join(existingLink, 'new.cs')] }), /outside/);
  await assert.rejects(check('create_quick_task', { filePaths: [path.join(outside, 'new.cs')] }), /outside/);
  await assert.rejects(check('create_quick_task', { filePaths: [path.join(root, 'blocked', 'new.cs')] }), /missing/);
});

test('managed manifest snapshot is required, valid, unique and fixed for the session', () => {
  const env = { MULTITERMINAL_MANAGED_ANTIGRAVITY: '1' };
  const make = () => factory({ env }, async () => ({}), encodeURIComponent, path, p => p);
  assert.throws(make, /snapshot is required/);
  env.MULTITERMINAL_MANAGED_TOOL_MANIFEST = '{';
  assert.throws(make, SyntaxError);
  env.MULTITERMINAL_MANAGED_TOOL_MANIFEST = JSON.stringify({ version: 1, tools: ['list_tasks', 'list_tasks'] });
  assert.throws(make, /Invalid/);
  env.MULTITERMINAL_MANAGED_TOOL_MANIFEST = JSON.stringify({ version: 2, tools: ['list_tasks'] });
  assert.throws(make, /Invalid/);
  env.MULTITERMINAL_MANAGED_TOOL_MANIFEST = manifest;
  const saved = make().MANAGED_SCOPED_TOOLS;
  env.MULTITERMINAL_MANAGED_TOOL_MANIFEST = JSON.stringify({ version: 1, tools: ['other_tool'] });
  assert.equal(saved.has('list_tasks'), true);
  assert.equal(saved.has('other_tool'), false);
});
