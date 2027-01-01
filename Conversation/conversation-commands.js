'use strict';

const conversationCommands = (() => {
    const entries = [
        { command: '/commands', label: 'All native Codex commands', local: true, codex: true },
        { command: '/goal', label: 'View goal', local: true, codex: true },
        { command: '/goal', label: 'Start a goal', draft: '/goal ', local: true, codex: true },
        { command: '/goal edit', label: 'Edit the current objective', local: true, codex: true },
        { command: '/goal pause', label: 'Pause the goal', local: true, codex: true },
        { command: '/goal resume', label: 'Resume the goal', local: true, codex: true },
        { command: '/goal clear', label: 'Clear the goal', local: true, codex: true },
        { command: '/status', label: 'Show conversation and usage status', local: true },
        { command: '/plan', label: 'Plan mode in Codex’s native menu', local: true, codex: true },
        { command: '/compact', label: 'Compact the current context', codex: true }
    ];
    const goalLabels = { active: 'Active', paused: 'Paused', blocked: 'Blocked', complete: 'Complete',
        usageLimited: 'Usage limit reached', budgetLimited: 'Budget reached' };
    let matches = [], selected = -1, dismissed = false, pendingText = null;

    function isLocal(text) {
        if ($('provider').value === 'antigravity') return false;
        return /^\s*\/[a-z][a-z0-9_-]*(?=\s|$)/i.test(text) &&
            !/^\s*\/(compact|clear)(?=\s|$)/i.test(text);
    }

    function hideMenu() {
        $('conversationSlashMenu').hidden = true;
        $('prompt').removeAttribute('aria-activedescendant');
        matches = [];
        selected = -1;
    }

    function showMenu() {
        const text = $('prompt').value.trimStart().toLowerCase();
        if (dismissed || !text.startsWith('/') || text.includes('\n')) return hideMenu();
        const menu = $('conversationSlashMenu');
        const search = text.trimEnd();
        const available = $('provider').value === 'antigravity'
            ? (state.antigravity?.commands || []).map(item => ({ command: '/' + item.name,
                label: item.description || 'Antigravity command', draft: item.hint ? '/' + item.name + ' ' : null,
                display: item.hint ? '/' + item.name + ' <' + item.hint + '>' : '/' + item.name }))
            : entries.filter(entry => !entry.codex || $('provider').value === 'codex');
        matches = available.filter(entry => entry.command.toLowerCase().startsWith(search));
        if (!matches.length && $('provider').value === 'codex' && isLocal(search) && !/^\/(goal|status)(?=\s|$)/i.test(search))
            matches = [{ command: $('prompt').value.trim(), label: 'Open this command in the native Codex menu', local: true }];
        if (!matches.length) return hideMenu();
        selected = -1;
        const rows = matches.map((entry, index) => {
            const option = document.createElement('div');
            option.id = 'slashOption' + index;
            option.setAttribute('role', 'option');
            option.setAttribute('aria-selected', 'false');
            const command = document.createElement('strong');
            command.textContent = entry.display || (entry.draft ? '/goal <objective>' : entry.command);
            const label = document.createElement('span');
            label.textContent = entry.label;
            option.append(command, label);
            option.onmousedown = event => event.preventDefault();
            option.onclick = () => choose(index);
            return option;
        });
        menu.replaceChildren(...rows);
        menu.hidden = false;
    }

    function choose(index) {
        const entry = matches[index];
        if (!entry) return;
        const prompt = $('prompt');
        prompt.value = entry.draft || entry.command;
        prompt.focus();
        dismissed = true;
        hideMenu();
        leadUi.renderState();
        if (!entry.draft && !submit(entry.command)) $('send').click();
    }

    function keydown(event) {
        if ($('conversationSlashMenu').hidden || event.isComposing) return false;
        if (event.key === 'Escape') {
            event.preventDefault();
            dismissed = true;
            hideMenu();
            return true;
        }
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            const step = event.key === 'ArrowDown' ? 1 : -1;
            selected = selected < 0 ? (step > 0 ? 0 : matches.length - 1) : (selected + step + matches.length) % matches.length;
            const rows = $('conversationSlashMenu').children;
            for (const [index, row] of Array.from(rows).entries()) row.setAttribute('aria-selected', String(index === selected));
            $('prompt').setAttribute('aria-activedescendant', rows[selected].id);
            rows[selected].scrollIntoView({ block: 'nearest' });
            return true;
        }
        if (!event.shiftKey && (event.key === 'Tab' ||
            event.key === 'Enter' && (selected >= 0 || $('prompt').value.trim() === '/'))) {
            event.preventDefault();
            choose(Math.max(selected, 0));
            return true;
        }
        return false;
    }

    function submit(value) {
        const text = value.trim();
        if (!isLocal(text)) {
            if (text === '/') { showMenu(); return true; }
            return false;
        }
        if (pendingText !== null) return true;
        pendingText = text;
        hideMenu();
        $('error').hidden = true;
        send('conversationCommand', { text, provider: $('provider').value, profileId: state.profileId,
            model: $('model').value || null, effort: $('effort').value || null });
        return true;
    }

    function result(data) {
        if (pendingText !== data.text) return;
        pendingText = null;
        const prompt = $('prompt');
        const matchesDraft = prompt.value.trim() === data.text;
        if (!data.error && matchesDraft) prompt.value = data.draft || '';
        if (data.draft && matchesDraft) {
            prompt.focus();
            prompt.setSelectionRange('/goal edit '.length, prompt.value.length);
        }
        if (data.threadReady) { state.locked = true; setLocked(); }
        const box = $('conversationCommandResult');
        box.hidden = false;
        box.classList.toggle('commandFailed', !!data.error);
        $('commandResultTitle').textContent = data.title;
        const body = $('commandResultBody');
        body.replaceChildren();
        const summary = document.createElement('p');
        summary.textContent = data.summary;
        body.append(summary);
        for (const [label, value] of [['Project', data.project], ['Folder', data.workingDirectory], ['Thread', data.threadId],
            ['Runtime', [data.provider, data.model, data.effort].filter(Boolean).join(' · ')],
            ['Task', [data.taskId, data.taskStatus?.replaceAll('_', ' ')].filter(Boolean).join(' · ')]]) {
            if (!value) continue;
            const row = document.createElement('p');
            row.textContent = label + ' · ' + value;
            body.append(row);
        }
        if (data.showUsage) $('usagePanel').open = true;
        if (data.showGoal) $('conversationGoal').open = true;
        leadUi.renderState();
    }

    function goal(data) {
        const panel = $('conversationGoal');
        panel.hidden = !data;
        if (!data) return;
        $('conversationGoalState').textContent = 'Goal · ' + (goalLabels[data.status] || data.status);
        $('conversationGoalObjective').textContent = data.objective;
        const tokens = data.tokensUsed.toLocaleString() + (data.tokenBudget == null ? '' : ' / ' + data.tokenBudget.toLocaleString());
        $('conversationGoalUsage').textContent = tokens + ' tokens · ' + data.elapsedSeconds.toLocaleString() + ' s';
    }

    function init() {
        const prompt = $('prompt');
        prompt.addEventListener('input', () => {
            dismissed = false;
            if (prompt.value.trimStart().startsWith('/') || !$('conversationSlashMenu').hidden) showMenu();
            // Ordinary typing and held editing keys don't change the lead controls.
            leadUi.promptChanged();
        });
        $('prompt').addEventListener('focus', showMenu);
        $('dismissCommandResult').onclick = () => { $('conversationCommandResult').hidden = true; $('prompt').focus(); };
        document.addEventListener('click', event => {
            if (!event.target.closest('#prompt,#conversationSlashMenu')) hideMenu();
        });
    }

    return { init, isLocal, keydown, submit, result, goal, catalogChanged: showMenu };
})();
