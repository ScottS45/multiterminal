'use strict';

(() => {
    const dialog = $('memoryInspectionDialog');
    const status = $('memoryInspectionStatus');
    const identity = $('memoryInspectionIdentity');
    const summary = $('memoryInspectionSummary');
    const details = $('memoryInspectionDetails');
    const refresh = $('refreshMemoryInspection');
    const buttons = [...dialog.querySelectorAll('[data-memory-detail]')];
    const opener = document.createElement('button');
    opener.type = 'button';
    opener.id = 'openMemoryInspection';
    opener.textContent = 'Memory and skills';
    $('saveCheckpoint').before(opener);
    let requestId = 0;

    function request(detail) {
        refresh.disabled = true;
        for (const button of buttons) button.disabled = true;
        details.hidden = true;
        if (detail === 'summary') {
            identity.hidden = true;
            summary.replaceChildren();
            for (const button of buttons) button.hidden = true;
        }
        status.textContent = detail === 'summary' ? 'Inspecting the latest native turn…' : 'Reading turn evidence…';
        send('inspectMemory', { id: ++requestId, detail });
    }

    function row(label, value) {
        const title = document.createElement('dt');
        title.textContent = label;
        const text = document.createElement('dd');
        text.textContent = value;
        summary.append(title, text);
    }

    const count = (value, noun, suffix = '') => Number.isInteger(value)
        ? `${value} ${noun}${value === 1 ? '' : 's'}${suffix ? ` ${suffix}` : ''}` : 'Unavailable';

    function overview({ result, workspace, turnStatus, checkedAt }) {
        const turn = result.turn_inspection;
        const inventory = turn.inventory || {};
        const stages = turn.stage_counts || {};
        const available = turn.current_availability;
        const availableParts = [];
        if (Array.isArray(available?.lessons)) availableParts.push(count(available.lessons.length, 'lesson', 'listed'));
        if (available?.native_skill?.status) availableParts.push(`Skills: ${available.native_skill.status}`);

        identity.textContent = `${result.project} · ${workspace} · session ${turn.session} · turn ${turn.turn}`;
        identity.hidden = false;
        row('Available now', availableParts.join(' · ') || 'No current availability evidence');
        row('Checkpoint', turn.current_checkpoint?.status || 'Unavailable');
        row('Hook-selected lessons', Number.isInteger(inventory.selected_lessons?.length) ? inventory.selected_lessons.length : 'Unavailable');
        row('Hook return receipts', count(inventory.returned_receipts, 'receipt', 'recorded'));
        row('Native delivery', count(inventory.delivered_receipts ?? stages['runtime-delivered'], 'receipt', 'recorded'));
        row('Observed application', count(inventory.application_signals ?? stages['application-observed'], 'signal', 'recorded'));
        const learning = turn.recent_learning;
        if (learning?.status === 'recorded') {
            row('Recent learning', [count(learning.revisions?.length, 'revision', 'listed'),
                count(learning.current_turn_possible_recurrences, 'possible repeated correction', 'this turn')].join(' · '));
        }
        const health = result.index_health;
        const healthParts = [health?.status, Number.isInteger(health?.files) ? count(health.files, 'indexed file') : null,
            health?.published_at ? `Published ${new Date(health.published_at).toLocaleString()}` : null];
        row('Index health', healthParts.filter(Boolean).join(' · ') || 'Unavailable');
        const messages = [turnStatus === 'inProgress' ? 'Turn in progress' : null, turn.coverage,
            result.truncated ? 'Summary limited' : null, `Checked ${new Date(checkedAt).toLocaleTimeString()}`];
        status.textContent = messages.filter(Boolean).join(' · ');
        for (const button of buttons) button.hidden = false;
    }

    function evidence(result, detail) {
        const turn = result.turn_inspection;
        const shown = ({
            checkpoint: { checkpoint: turn.current_checkpoint, native_context: turn.native_context },
            delivery: { coverage: turn.coverage, inventory: turn.inventory, stages: turn.stages || turn.stage_counts,
                native_context: turn.native_context, native_exact_matches: turn.native_exact_matches },
            knowledge: { available_lessons: turn.current_availability?.lessons ?? result.learning_matches,
                recent_learning: turn.recent_learning, native_context: turn.native_context },
            skills: { availability: turn.current_availability?.native_skill, native_skill_context: turn.native_context,
                recent_procedures: turn.recent_learning?.revisions?.filter(entry => entry.state === 'draft') }
        })[detail];
        const hasEvidence = shown && Object.values(shown).some(value => value != null &&
            (!Array.isArray(value) || value.length));
        $('memoryInspectionDetailTitle').textContent = buttons.find(button => button.dataset.memoryDetail === detail).textContent;
        // Evidence comes from local source records. Render the bounded content as text, never as markup.
        $('memoryInspectionDetailText').textContent = hasEvidence ? JSON.stringify(shown, null, 2) : 'No scoped evidence reported.';
        details.hidden = false;
        status.textContent = result.truncated ? 'Evidence limited by the response budget.' : '';
    }

    opener.onclick = () => {
        opener.closest('details').open = false;
        dialog.showModal();
        request('summary');
    };
    dialog.addEventListener('close', () => {
        ++requestId;
        // Restore keyboard focus to the visible menu entry point after a modal close.
        opener.closest('details').querySelector('summary').focus();
    });
    refresh.onclick = () => request('summary');
    for (const button of buttons) button.onclick = () => request(button.dataset.memoryDetail);

    window.chrome?.webview?.addEventListener('message', ({ data: event }) => {
        if (event?.type !== 'memoryInspection' || !dialog.open || event.data.id !== requestId) return;
        const data = event.data;
        refresh.disabled = false;
        for (const button of buttons) button.disabled = false;
        if (data.message) status.textContent = data.message;
        else if (data.localSkill) {
            const skill = data.localSkill;
            if (skill.status === 'match') {
                row('Reviewed local skill', skill.name);
                row('Local path', skill.path);
                row('Project', skill.project);
                status.textContent = 'Available for local inspection.';
            } else status.textContent = skill.status === 'no-match' ? 'No reviewed local skill matched this task.' : 'Scoped local skill lookup is unavailable.';
            if (skill.localContext) {
                $('memoryInspectionDetailTitle').textContent = 'Scoped local memory';
                $('memoryInspectionDetailText').textContent = JSON.stringify(skill.localContext, null, 2);
                details.hidden = false;
            }
            if (data.learning) row('Completion evidence', data.learning);
        }
        else if (data.detail === 'summary') overview(data);
        else evidence(data.result, data.detail);
    });
})();
