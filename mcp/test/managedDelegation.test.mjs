import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

const source = readFileSync(new URL('../index.js', import.meta.url), 'utf8');
const start = source.indexOf('      case "get_delegation": {');
const end = source.indexOf('      case "send_message": {', start);
assert.ok(start >= 0 && end > start);
const body = source.slice(start, end)
    .replace(/^      case "get_delegation": \{/, '')
    .replace(/\}\s*$/, '');
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const getDelegation = new AsyncFunction(
    'args', 'managedDelegationIdentity', 'apiCall', 'seg', 'API_TIMEOUT_MS', body);

test('reading and acknowledging a delegation use separate routes and the same scoped identity', async () => {
    const requests = [];
    const result = { conversationId: 'helper', state: 'stopped', result: 'provider stopped' };
    const acknowledged = '2026-12-22T02:00:00Z';
    const identity = () => ({
        parentConversationId: 'lead', projectId: 'project',
        headers: { 'X-MultiTerminal-Launch-Nonce': 'fixture' },
    });
    const apiCall = async (path, verb, _body, _timeout, headers) => {
        requests.push([path, verb, headers]);
        return verb === 'GET' ? result : { ...result, handledUtc: acknowledged };
    };
    const read = await getDelegation({ conversationId: 'helper' }, identity, apiCall, encodeURIComponent, 1000);
    assert.deepEqual(JSON.parse(read.content[0].text), result);
    const receipt = await getDelegation({ conversationId: 'helper', handled: true }, identity, apiCall, encodeURIComponent, 1000);
    assert.deepEqual(JSON.parse(receipt.content[0].text), {
        conversationId: 'helper', state: 'stopped', handledUtc: acknowledged, helperStatus: 'Ready',
    });
    assert.deepEqual(requests, [
        ['/api/projects/project/delegations/helper?parentConversationId=lead', 'GET', identity().headers],
        ['/api/projects/project/delegations/helper/handled?parentConversationId=lead', 'POST', identity().headers],
    ]);
});
