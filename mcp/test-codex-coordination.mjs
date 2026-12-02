import assert from 'node:assert/strict';
import { writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const response = await fetch('http://127.0.0.1:5050/api/projects');
assert.equal(response.status, 200);
const { projects } = await response.json();
assert.equal(projects.length, 4);
const results = [];
for (const project of projects) {
  const client = new Client({ name: 'codex-edition-smoke', version: '1.0.0' });
  const transport = new StdioClientTransport({ command: process.execPath,
    args: [fileURLToPath(new URL('./index.js', import.meta.url))],
    env: { ...process.env, MULTITERMINAL_PROJECT_ID: project.id }, stderr: 'pipe' });
  try {
    await client.connect(transport);
    const tools = await client.listTools();
    assert(tools.tools.some(t => t.name === 'claim_task'));
    async function call(name, args, failure = false) {
      const result = await client.callTool({ name, arguments: args });
      const text = result.content.filter(c => c.type === 'text').map(c => c.text).join('\n');
      if (failure) assert.match(text, /already claimed/i);
      else assert(!result.isError && !text.includes('❌'), `${name}: ${text}`);
      return text;
    }
    const token = project.id.replaceAll('-', '').slice(0, 8);
    const lead = `SmokeLead-${token}`;
    const reviewer = `SmokeReviewer-${token}`;
    const leadId = `lead-${token}`;
    const reviewId = `review-${token}`;
    await call('register_terminal', { name: lead, docId: leadId });
    await call('register_terminal', { name: reviewer, docId: reviewId });
    const created = await call('create_task', { title: `Codex protocol smoke: ${project.name}`,
      description: 'Synthetic coordination fixture only; no application/vehicle changes.', createdBy: lead });
    const taskId = created.match(/\bID:\s*([^\s]+)/)?.[1];
    assert(taskId, created);
    await call('claim_task', { taskId, assignee: lead });
    await call('claim_task', { taskId, assignee: reviewer }, true);
    await call('append_checklist_items', { taskId, itemsJson: JSON.stringify(['Verify local protocol handoff']) });
    for (const newStatus of ['coding', 'testing', 'done']) {
      await call('update_task_checklist', { taskId, itemIndex: 0, newStatus,
        notes: 'Synthetic protocol fixture; no production code executed.', updatedBy: newStatus === 'done' ? reviewer : lead });
    }
    const evidence = `Protocol test result ready for review: ${taskId}`;
    await call('send_message', { fromTerminalId: leadId, to: reviewer, message: evidence });
    assert((await call('get_messages', { terminalId: reviewId })).includes(evidence));
    const signoff = `Protocol review received: ${taskId}`;
    await call('send_message', { fromTerminalId: reviewId, to: lead, message: signoff });
    assert((await call('get_messages', { terminalId: leadId })).includes(signoff));
    await call('update_task_summary', { taskId, implementationSummary: 'Synthetic protocol handoff completed.',
      testResults: 'MCP discovery, project scoping, claim conflict, checklist transitions and bidirectional review message passed.', updatedBy: reviewer });
    await call('update_task_status', { taskId, status: 'done', updatedBy: reviewer });
    const task = await (await fetch(`http://127.0.0.1:5050/api/tasks/${encodeURIComponent(taskId)}`)).json();
    assert.equal(task.projectId, project.id);
    assert.equal(task.status, 'done');
    results.push({ project: project.name, projectId: project.id, taskId, status: task.status,
      tools: tools.tools.length, checks: ['MCP handshake', 'project scoping', 'exclusive task claim', 'checklist transitions', 'review message round trip', 'completed receipt'] });
  } finally { await client.close(); }
}
const report = { timestamp: new Date().toISOString(), type: 'synthetic protocol test, no model execution', passed: true, results };
if (process.argv[2]) writeFileSync(process.argv[2], JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
