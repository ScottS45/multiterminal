'use strict';

const activeHelperStates = ['submitted', 'running', 'working', 'started', 'pendingInit', 'inProgress', 'waiting for user input', 'waiting for approval'];
const uncertainHelperStates = ['idle', 'disconnected', 'not loaded', 'handoff required'];

function helperCompletionLabel(member, task) {
    const responseFinished = member.status === 'completed' ||
        (member.managed && member.status === 'review-needed') ||
        (!member.managed && uncertainHelperStates.includes(member.status) &&
            (member.turnStatus === 'completed' || (!member.turnStatus && member.previousStatus === 'completed')) &&
            !activeHelperStates.includes(member.previousStatus));
    if (!responseFinished) return null;
    if (task?.status === 'done') return 'Task completed';
    return member.managed || task ? 'Review needed' : 'Response ready';
}

// A completed model turn alone does not establish assignment completion.
function helperIsHistorical(member, task) {
    if (['shutdown', 'closed'].includes(member.status) ||
        (member.status === 'disconnected' && ['shutdown', 'closed'].includes(member.previousStatus))) return true;
    return !activeHelperStates.includes(member.status) && (member.viewClosed === true || task?.status === 'done');
}

if (typeof module !== 'undefined') module.exports = { helperCompletionLabel, helperIsHistorical };
