'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { usageMetrics, contextOccupancy, limitWindow, resetCountdown, remainingLimitSummary } = require('../../Conversation/usage-metrics');

test('last request ratio follows the latest report, including a smaller report after compaction', () => {
    const usage = (active, capacity) => contextOccupancy(usageMetrics({
        total: { totalTokens: 1400000 }, last: { totalTokens: active, inputTokens: 1200 }, modelContextWindow: capacity
    }));
    assert.deepEqual(usage(94000, 100000), { tokens: 94000, capacity: 100000, percent: 94 });
    assert.equal(usage(26000, 100000).percent, 26);
    assert.equal(usage(110000, 100000).percent, 100);
    assert.equal(usage(0, 100000).percent, 0);
    assert.equal(usage(null, 100000), null);
    assert.equal(usage(1200, 0), null);
});

test('native totals stay cumulative and cached input is not counted twice', () => {
    const metrics = usageMetrics({ total: { totalTokens: 140, inputTokens: 100, cachedInputTokens: 60,
        outputTokens: 40, reasoningOutputTokens: 12 }, last: { totalTokens: 80, inputTokens: 65 }, modelContextWindow: 1000 });
    assert.equal(metrics.cumulative, 140);
    assert.equal(metrics.uncached, 40);
    assert.equal(metrics.reasoning, 12);
    assert.equal(metrics.capacity, 1000);
    assert.equal(usageMetrics({ total: { inputTokens: 1, cachedInputTokens: 2 } }).uncached, null);
    assert.equal(usageMetrics({ modelContextWindow: null }).capacity, null);
    assert.deepEqual(limitWindow({ usedPercent: 20, windowDurationMins: 300, resetsAt: 100 }), { used: 20, remaining: 80, minutes: 300, reset: 100000 });
    assert.equal(limitWindow(null), null);
});

test('remaining quota is labeled by window and uses only reported percentages', () => {
    assert.equal(remainingLimitSummary([{ limitId: 'codex', primary: { usedPercent: 12.27, windowDurationMins: 300 },
        secondary: { usedPercent: 102, windowDurationMins: 10080 } }]), 'codex: 5h 87.73% left / 7d 0% left (last reported)');
    assert.equal(remainingLimitSummary([{ limitId: 'codex', primary: { usedPercent: null } }]), '');
    assert.equal(limitWindow({ usedPercent: 0 }).remaining, 100);
});

test('quota reset uses native epoch seconds, including multiday and expired windows', () => {
    const now = 1700000000000;
    const reset = now + (4 * 24 + 7) * 60 * 60000;
    const limits = [{ limitId: 'codex', secondary: { usedPercent: 29, windowDurationMins: 10080, resetsAt: reset / 1000 } }];
    assert.equal(remainingLimitSummary(limits, now), 'codex: 7d 71% left (resets in 4d 7h) (last reported)');
    assert.equal(resetCountdown(now + 192 * 60000, now), 'resets in 3h 12m');
    assert.equal(resetCountdown(now + 15000, now), 'resets in <1m');
    assert.equal(resetCountdown(now - 1, now), 'reset due');
    assert.equal(resetCountdown(null, now), 'reset time unavailable');
});

