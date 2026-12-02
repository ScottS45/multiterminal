'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { helperIsHistorical } = require('../../Conversation/helper-card-state');

test('only completed assignments with no active native turn become historical', () => {
    assert.equal(helperIsHistorical({ status: 'completed' }, { status: 'in_progress' }), false);
    assert.equal(helperIsHistorical({ status: 'completed' }, null), false);
    assert.equal(helperIsHistorical({ status: 'completed' }, { status: 'done' }), true);
    assert.equal(helperIsHistorical({ status: 'running' }, { status: 'done' }), false);
    assert.equal(helperIsHistorical({ status: 'waiting for approval' }, { status: 'done' }), false);
    assert.equal(helperIsHistorical({ status: 'shutdown' }, { status: 'in_progress' }), true);
    assert.equal(helperIsHistorical({ status: 'disconnected', previousStatus: 'shutdown' }, null), true);
    assert.equal(helperIsHistorical({ status: 'completed' }, { status: 'todo' }), false);
    assert.equal(helperIsHistorical({ status: 'disconnected' }, { status: 'done' }), true);
});

test('closed views stay in history until the helper is reused', () => {
    assert.equal(helperIsHistorical({ status: 'idle', viewClosed: true }, { status: 'in_progress' }), true);
    assert.equal(helperIsHistorical({ status: 'completed', viewClosed: true }, null), true);
    assert.equal(helperIsHistorical({ status: 'submitted', viewClosed: true }, null), false);
    assert.equal(helperIsHistorical({ status: 'running', viewClosed: true }, { status: 'done' }), false);
    assert.equal(helperIsHistorical({ status: 'waiting for approval', viewClosed: true }, null), false);
});
