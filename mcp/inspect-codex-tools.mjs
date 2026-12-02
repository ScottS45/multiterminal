import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { fileURLToPath } from 'node:url';
const client = new Client({ name: 'codex-edition-verifier', version: '1.0.0' });
const transport = new StdioClientTransport({ command: process.execPath, args: [fileURLToPath(new URL('./index.js', import.meta.url))], env: process.env, stderr: 'pipe' });
try {
  await client.connect(transport);
  const list = await client.listTools();
  const names = ['register_terminal', 'send_message', 'get_messages', 'list_projects', 'create_task', 'claim_task', 'get_task_detail', 'update_task_checklist', 'complete_task'];
  console.log(JSON.stringify(list.tools.filter(t => names.includes(t.name)), null, 2));
} finally { await client.close(); }
