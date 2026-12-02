'use strict';

// Relationship rows include inverse entries; normalize both spellings to one
// dependent -> prerequisite edge and keep absent project-local targets visible.
function buildTaskGraph(tasks, relationships) {
    const byId = new Map(tasks.map(task => [task.id, task]));
    const dependencies = new Map(tasks.map(task => [task.id, new Set()]));
    for (const link of relationships || []) {
        let dependent, prerequisite;
        if (link.type === 'depends_on') {
            dependent = link.source;
            prerequisite = link.target;
        } else if (link.type === 'blocks') {
            dependent = link.target;
            prerequisite = link.source;
        } else {
            continue;
        }
        if (dependencies.has(dependent)) dependencies.get(dependent).add(prerequisite);
    }

    // Tarjan's algorithm marks only members of a cycle, not their dependents.
    const index = new Map(), low = new Map(), stack = [], onStack = new Set(), cycles = new Set();
    let next = 0;
    function visit(id) {
        index.set(id, next); low.set(id, next++); stack.push(id); onStack.add(id);
        for (const target of dependencies.get(id)) {
            if (!byId.has(target)) continue;
            if (!index.has(target)) { visit(target); low.set(id, Math.min(low.get(id), low.get(target))); }
            else if (onStack.has(target)) low.set(id, Math.min(low.get(id), index.get(target)));
        }
        if (low.get(id) !== index.get(id)) return;
        const component = [];
        let node;
        do { node = stack.pop(); onStack.delete(node); component.push(node); } while (node !== id);
        if (component.length > 1 || dependencies.get(id).has(id)) {
            for (const member of component) cycles.add(member);
        }
    }
    for (const task of tasks) if (!index.has(task.id)) visit(task.id);
    return tasks.map(task => {
        const prerequisites = [...dependencies.get(task.id)].map(id => {
            const target = byId.get(id);
            return { id, title: target?.title || id, status: target?.status || 'missing', missing: !target };
        });
        return { task, prerequisites, cycle: cycles.has(task.id),
            blocked: prerequisites.some(item => item.missing || item.status !== 'done') };
    });
}

if (typeof module !== 'undefined') module.exports = { buildTaskGraph };
