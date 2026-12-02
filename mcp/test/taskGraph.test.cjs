'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { buildTaskGraph } = require('../../Conversation/task-graph');

test('normalizes inverse relationships and detects cycles and absent prerequisites', () => {
    const tasks = [
        { id: 'a', title: 'A', status: 'in_progress' },
        { id: 'b', title: 'B', status: 'todo' },
        { id: 'c', title: 'C', status: 'done' },
        { id: 'd', title: 'D', status: 'todo' },
    ];
    const relationships = [
        { source: 'a', target: 'b', type: 'depends_on' },
        { source: 'b', target: 'a', type: 'blocks' },
        { source: 'b', target: 'a', type: 'depends_on' },
        { source: 'd', target: 'a', type: 'depends_on' },
        { source: 'd', target: 'missing', type: 'depends_on' },
        { source: 'd', target: 'c', type: 'related_to' },
    ];
    const graph = new Map(buildTaskGraph(tasks, relationships).map(node => [node.task.id, node]));
    assert.equal(graph.get('a').prerequisites.length, 1);
    assert.equal(graph.get('a').cycle, true);
    assert.equal(graph.get('b').cycle, true);
    assert.equal(graph.get('d').cycle, false);
    assert.equal(graph.get('d').blocked, true);
    assert.equal(graph.get('d').prerequisites.find(item => item.id === 'missing').missing, true);
    assert.equal(graph.get('c').blocked, false);
});
