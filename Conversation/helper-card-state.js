'use strict';

// A completed model turn alone does not establish assignment completion.
function helperIsHistorical(member, task) {
    if (['shutdown', 'closed'].includes(member.status) ||
        (member.status === 'disconnected' && ['shutdown', 'closed'].includes(member.previousStatus))) return true;
    const active = ['submitted', 'running', 'working', 'started', 'pendingInit', 'inProgress', 'waiting for user input', 'waiting for approval'];
    return !active.includes(member.status) && (member.viewClosed === true || task?.status === 'done');
}

if (typeof module !== 'undefined') module.exports = { helperIsHistorical };
