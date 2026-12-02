// Human task actions stay separate: assign ownership, then explicitly run work.
const taskWorkflow = { status: 'todo', selectedProfile: '', taskId: null, mode: 'assign', creating: false };
const workflowById = id => document.getElementById(id);
const workflowEscape = value => escapeHtml(String(value ?? ''));

function profileById(id) {
    return members.find(member => (member.id || member.name) === id);
}

function profileLabel(id) {
    const profile = profileById(id);
    return profile ? `${profile.name}${profile.role ? ' — ' + profile.role : ''}` : id;
}

function profileChoiceMarkup(profile, selected) {
    const id = profile.id || profile.name;
    const skills = (profile.skills || []).map(skill => `<span>${workflowEscape(skill)}</span>`).join('');
    const interests = (profile.interests || []).join(' · ');
    const effort = { xhigh: 'Extra high', high: 'High', medium: 'Medium', low: 'Low', max: 'Maximum', ultra: 'Ultra' }[profile.reasoningEffort] || 'Default effort';
    return `<button type="button" class="profile-choice${id === selected ? ' selected' : ''}" data-profile-id="${workflowEscape(id)}" aria-pressed="${id === selected}">
        <div class="profile-choice-name">${workflowEscape(profile.role || profile.name)}${profile.isTeamLead ? ' · Team lead' : ''}</div>
        <div class="profile-choice-role">${workflowEscape(profile.name)}</div>
        <div class="profile-choice-meta"><strong>Use for:</strong> ${workflowEscape(profile.bio || 'General project assistance')}</div>
        <div class="profile-choice-tags">${skills}</div>
        ${interests ? `<div class="profile-choice-meta">Focus: ${workflowEscape(interests)}</div>` : ''}
        <div class="profile-choice-meta">${workflowEscape(profile.model || 'Model default')} · ${workflowEscape(effort)}</div>
    </button>`;
}

function showInlineAddForm(status) { openTaskComposer(status); }

function openTaskComposer(status = 'todo') {
    taskWorkflow.status = status;
    taskWorkflow.creating = false;
    taskWorkflow.selectedProfile = profileById(selectedTerminalName) ? selectedTerminalName : '';
    workflowById('workflowTitle').value = '';
    workflowById('workflowDescription').value = '';
    workflowById('workflowProject').innerHTML = '<option value="">No project</option>' + projects.map(project => `<option value="${workflowEscape(project.id)}">${workflowEscape(project.name)}</option>`).join('');
    workflowById('workflowProject').value = selectedProjectId || '';
    workflowById('workflowCreateError').textContent = '';
    workflowById('workflowCreateSubmit').disabled = false;
    workflowById('workflowCreateSubmit').textContent = 'Create task';
    updateComposerProfile();
    workflowById('taskComposer').classList.add('open');
    workflowById('workflowTitle').focus();
}

function updateComposerProfile() {
    const profile = profileById(taskWorkflow.selectedProfile);
    workflowById('workflowSelectedProfile').textContent = profile ? profileLabel(taskWorkflow.selectedProfile) : 'Unassigned — choose a profile now or later';
}

function closeTaskComposer() {
    if (!taskWorkflow.creating) workflowById('taskComposer').classList.remove('open');
}

function submitTaskComposer(event) {
    event.preventDefault();
    if (taskWorkflow.creating) return;
    const title = workflowById('workflowTitle').value.trim();
    if (!title) { workflowById('workflowTitle').focus(); return; }
    taskWorkflow.creating = true;
    workflowById('workflowCreateSubmit').disabled = true;
    workflowById('workflowCreateSubmit').textContent = 'Creating…';
    sendToHost({ type: 'create_task', title, description: workflowById('workflowDescription').value.trim(), status: taskWorkflow.status,
        priority: 'normal', projectId: workflowById('workflowProject').value, createdBy: 'User', assignee: taskWorkflow.selectedProfile,
        checklistJson: '[]', helpers: '[]' });
}

function taskComposerCreated(data) {
    if (!taskWorkflow.creating) return;
    taskWorkflow.creating = false;
    workflowById('taskComposer').classList.remove('open');
    // Show the new task even if a previous search or agent filter would hide it.
    selectedTerminalName = null;
    saveSelectedTerminal();
    updateSelectedTerminalDisplay();
    const projectId = workflowById('workflowProject').value;
    if ((selectedProjectId || '') !== projectId) selectProject(projectId);
}

function taskWorkflowError(message) {
    if (taskWorkflow.creating) {
        taskWorkflow.creating = false;
        workflowById('workflowCreateSubmit').disabled = false;
        workflowById('workflowCreateSubmit').textContent = 'Create task';
        workflowById('workflowCreateError').textContent = message;
    }
}

function openAssignDropdown(event, taskId) {
    event.stopPropagation();
    openProfilePicker('assign', taskId);
}

function claimTask(taskId) { openProfilePicker('run', taskId); }

function openProfilePicker(mode, taskId = null) {
    taskWorkflow.mode = mode;
    taskWorkflow.taskId = taskId;
    const task = taskId ? tasks.find(item => item.id === taskId) : null;
    if (taskId && !task) return;
    if (task) taskWorkflow.selectedProfile = task.assignee || '';
    workflowById('profilePickerTitle').textContent = mode === 'run' ? 'Run task with a profile' : 'Choose a profile';
    workflowById('profilePickerHelp').textContent = mode === 'run'
        ? 'Open a new session with this profile, its model and instructions, and this task. Existing sessions stay open.'
        : 'Choose by role, technology skills and interests. Assigning a profile does not start work.';
    workflowById('profileSearch').value = '';
    workflowById('profileClientRow').hidden = mode !== 'run';
    workflowById('profileUnassign').hidden = mode !== 'assign' || !taskId;
    workflowById('profileChoose').textContent = mode === 'run' ? 'Run task' : mode === 'compose' ? 'Use profile' : 'Assign profile';
    chooseProfileClient();
    renderProfileChoices();
    workflowById('profilePicker').classList.add('open');
    workflowById('profileSearch').focus();
}

function chooseProfileClient() {
    const profile = profileById(taskWorkflow.selectedProfile);
    const model = profile?.model || '';
    workflowById('profileClient').value = /^(sonnet|opus|haiku|claude-)/i.test(model) ? 'claude-code' : 'codex';
}

function renderProfileChoices() {
    const query = workflowById('profileSearch').value.trim().toLowerCase();
    const matching = members.filter(profile => [profile.name, profile.role, profile.bio, profile.model, ...(profile.skills || []), ...(profile.interests || [])]
        .join(' ').toLowerCase().includes(query));
    workflowById('profileChoices').innerHTML = matching.map(profile => profileChoiceMarkup(profile, taskWorkflow.selectedProfile)).join('') || '<p class="workflow-help">No matching profiles. Try a technology such as Clarion, MS SQL, PHP or VCM Scanner.</p>';
    workflowById('profileChoose').disabled = !profileById(taskWorkflow.selectedProfile);
    workflowById('profileChoices').querySelectorAll('[data-profile-id]').forEach(button => button.addEventListener('click', () => {
        taskWorkflow.selectedProfile = button.dataset.profileId;
        chooseProfileClient();
        renderProfileChoices();
    }));
}

function closeProfilePicker() { workflowById('profilePicker').classList.remove('open'); }

function confirmProfileChoice(unassign = false) {
    const id = unassign ? '' : taskWorkflow.selectedProfile;
    if (taskWorkflow.mode === 'compose') {
        taskWorkflow.selectedProfile = id;
        updateComposerProfile();
    } else if (taskWorkflow.mode === 'run') {
        if (!profileById(id)) return;
        sendToHost({ type: 'run_task_with_profile', taskId: taskWorkflow.taskId, profileId: id, terminalKind: workflowById('profileClient').value });
    } else {
        sendToHost({ type: 'assign_profile', taskId: taskWorkflow.taskId, profileId: id });
    }
    closeProfilePicker();
}

document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
        if (workflowById('profilePicker').classList.contains('open')) closeProfilePicker();
        else closeTaskComposer();
    }
});
