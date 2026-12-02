'use strict';

function reportedNumber(value) {
    return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null;
}

function usageMetrics(usage) {
    const total = usage?.total || {}, last = usage?.last || {};
    const input = reportedNumber(total.inputTokens), cached = reportedNumber(total.cachedInputTokens);
    return {
        cumulative: reportedNumber(total.totalTokens), input, cached,
        uncached: input !== null && cached !== null && cached <= input ? input - cached : null,
        output: reportedNumber(total.outputTokens), reasoning: reportedNumber(total.reasoningOutputTokens),
        last: reportedNumber(last.totalTokens), lastInput: reportedNumber(last.inputTokens),
        capacity: reportedNumber(usage?.modelContextWindow),
    };
}

// This is the last reported request total relative to capacity, not current context occupancy.
function contextOccupancy(metrics) {
    if (!Number.isFinite(metrics?.last) || !metrics.capacity) return null;
    return { tokens: metrics.last, capacity: metrics.capacity,
        percent: Math.round(Math.min(1, metrics.last / metrics.capacity) * 100) };
}

function limitWindow(window) {
    if (!window || reportedNumber(window.usedPercent) === null) return null;
    const minutes = reportedNumber(window.windowDurationMins);
    const reset = reportedNumber(window.resetsAt);
    // This percentage is for a reported account rate window, independent of cumulative tokens.
    const remaining = Number(Math.max(0, 100 - window.usedPercent).toFixed(2));
    return { used: window.usedPercent, remaining, minutes, reset: reset === null ? null : reset * 1000 };
}

function limitPeriod(minutes) {
    if (minutes === null || minutes === 0) return null;
    if (minutes % 1440 === 0) return `${minutes / 1440}d`;
    if (minutes % 60 === 0) return `${minutes / 60}h`;
    return `${minutes}m`;
}

function resetCountdown(reset, now = Date.now()) {
    if (reset === null) return 'reset time unavailable';
    const remainingMs = reset - now;
    if (remainingMs <= 0) return 'reset due';
    const minutes = Math.floor(remainingMs / 60000);
    if (minutes === 0) return 'resets in <1m';
    const days = Math.floor(minutes / 1440), hours = Math.floor(minutes / 60) % 24;
    if (days > 0) return `resets in ${days}d ${hours}h`;
    return hours > 0 ? `resets in ${hours}h ${minutes % 60}m` : `resets in ${minutes}m`;
}

function remainingLimitSummary(limits, now = Date.now()) {
    const reported = limits.filter(limit => limitWindow(limit.primary) || limitWindow(limit.secondary));
    const account = reported.find(limit => limit.limitId === 'codex') || reported.find(limit => !limit.normalModelSlug) || reported[0];
    if (!account) return '';
    const windows = [['primary', account.primary], ['secondary', account.secondary]].flatMap(([name, window]) => {
        const metrics = limitWindow(window);
        if (!metrics) return [];
        const reset = metrics.reset === null ? '' : ` (${resetCountdown(metrics.reset, now)})`;
        return [`${limitPeriod(metrics.minutes) || name} ${metrics.remaining}% left${reset}`];
    });
    return `${account.limitName || account.normalModelSlug || account.limitId || 'Account limit'}: ${windows.join(' / ')} (last reported)`;
}

if (typeof module !== 'undefined') module.exports = { reportedNumber, usageMetrics, contextOccupancy, limitWindow, limitPeriod, resetCountdown, remainingLimitSummary };
