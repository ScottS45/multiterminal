'use strict';
const taskBoard=(()=>{
    let snapshot={tasks:[],helperTaskIds:{}}, editing=null, pending=null, visible=new URLSearchParams(location.search).has('board');
    const statuses={todo:'To Do',in_progress:'In Progress',done:'Done'};
    const load=()=>send('board',{action:'load'});
    function toggle(){send('dockBoard');}
    function receive(data){
        snapshot=data;
        const button=$('conversationTaskStatus');
        if(button){
            const task=snapshot.tasks?.find(card=>card.id===snapshot.leadTaskId);
            button.hidden=!task;
            button.textContent=task?'Task: '+statuses[task.status]:'';
            button.title=task?.title||'';
            button.onclick=task?()=>open(task):null;
        }
        render();
        helperDock.tasksChanged();
    }
    function taskFor(id){return snapshot.tasks?.find(task=>task.id===snapshot.helperTaskIds?.[id]);}
    function render(){
        // Helper panes still use the snapshot, even when the board has no visible cards.
        if($('taskBoard').hidden)return;
        const columns=$('boardColumns');columns.replaceChildren();
        const graph=buildTaskGraph(snapshot.tasks||[],snapshot.relationships||[]);
        const blocked=new Set(graph.filter(node=>node.blocked).map(node=>node.task.id));
        for(const [status,title] of Object.entries(statuses)){
            const section=document.createElement('section');section.className='boardColumn';const heading=document.createElement('h3');
            const tasks=(snapshot.tasks||[]).filter(task=>task.status===status);heading.textContent=title+' '+tasks.length;section.append(heading);
            for(const task of tasks){
                const card=document.createElement('button');card.className='boardCard';card.dataset.taskId=task.id;
                const name=document.createElement('strong');name.textContent=task.title;
                const profile=state.profiles.find(profile=>profile.id===task.assignee);
                const owner=document.createElement('small');owner.textContent=[task.assignee||'Unassigned',profile?.model].filter(Boolean).join(' | ');
                const linked=Object.entries(snapshot.helperTaskIds||{}).filter(([,id])=>id===task.id).map(([id])=>state.team?.helpers?.find(helper=>helper.id===id)).filter(Boolean);
                const work=document.createElement('small');
                const execution=linked.map(helper=>[helper.profileName||helper.name||'Helper',helper.model,helper.turnStatus==='completed'&&helper.status==='idle'?'Turn completed':helper.status].filter(Boolean).join(' | '));
                const assignment=task.status==='done'?'Completed':blocked.has(task.id)?'Blocked by prerequisite':task.status==='todo'?(task.assignee?'Assigned':'Ready to assign'):task.subStatus==='active'?'Claimed':task.subStatus||'In progress';
                if(snapshot.leadTaskId===task.id&&state.team?.lead?.executing)execution.push('Lead executing');
                work.textContent=[assignment,...execution].join(' · ');
                card.append(name,owner,work);card.onclick=()=>open(task);section.append(card);
            }
            if(!tasks.length){const empty=document.createElement('p');empty.className='subtle';empty.textContent='No tasks';section.append(empty);}columns.append(section);
        }
        renderDependencies(graph);
    }
    function renderDependencies(graph){
        let panel=$('boardDependencies');
        if(!panel){
            panel=document.createElement('details');panel.id='boardDependencies';
            const summary=document.createElement('summary');summary.textContent='Dependencies and checklists';
            panel.append(summary,document.createElement('div'));$('boardColumns').after(panel);
        }
        const contents=panel.lastElementChild;contents.replaceChildren();
        if(!graph.length){contents.textContent='No project tasks';return;}
        for(const node of graph){
            const section=document.createElement('section');section.className='boardDependency';
            const title=document.createElement('button');title.type='button';
            title.textContent=node.task.title+' — '+(statuses[node.task.status]||node.task.status);
            title.onclick=()=>open(node.task);section.append(title);
            if(node.cycle){const warning=document.createElement('p');warning.textContent='Circular dependency';warning.className='boardDependencyWarning';section.append(warning);}
            if(node.prerequisites.length){
                const label=document.createElement('p');label.textContent=node.blocked?'Blocked prerequisites':'Prerequisites complete';section.append(label);
                const list=document.createElement('ul');
                for(const dependency of node.prerequisites){
                    const item=document.createElement('li');item.textContent=dependency.title+' — '+(dependency.missing?'missing or outside this project':statuses[dependency.status]||dependency.status);list.append(item);
                }
                section.append(list);
            }
            if(node.task.checklist?.length){
                const list=document.createElement('ul');
                for(const entry of node.task.checklist){const item=document.createElement('li');item.textContent=(entry.item||'Checklist item')+' — '+(entry.status||'unknown');list.append(item);}
                section.append(list);
            }
            const checklistGraph=node.task.checklistGraph;
            if(checklistGraph){
                const names=new Map((checklistGraph.nodes||[]).map(item=>[item.id,item.label]));
                if(checklistGraph.edges?.length){
                    const label=document.createElement('p');label.textContent='Checklist dependencies';section.append(label);
                    const list=document.createElement('ul');
                    for(const edge of checklistGraph.edges){const item=document.createElement('li');item.textContent=(names.get(edge.to)||edge.to)+' depends on '+(names.get(edge.from)||edge.from);list.append(item);}
                    section.append(list);
                }
                for(const warning of checklistGraph.warnings||[]){const item=document.createElement('p');item.className='boardDependencyWarning';item.textContent=warning;section.append(item);}
            }
            contents.append(section);
        }
    }
    function open(task=null){
        editing=task;pending=null;$('boardEditorTitle').textContent=task?'Task '+task.id:'New project task';
        $('boardTitle').value=task?.title||'';$('boardDescription').value=task?.description||'';
        $('boardTitle').readOnly=!!task;$('boardDescription').readOnly=!!task;
        $('boardProfile').replaceChildren(new Option('Unassigned',''));
        for(const profile of state.profiles)$('boardProfile').append(new Option([profile.role||profile.name,profile.name,profile.model,profile.effort].filter(Boolean).join(' | '),profile.id));
        if(task?.assignee&&!state.profiles.some(profile=>profile.id===task.assignee))$('boardProfile').append(new Option(task.assignee+' (session identity)',task.assignee));
        $('boardProfile').value=task?.assignee||'';$('boardStatus').value=task?.status||'todo';$('boardStatus').disabled=!task;
        $('boardHelper').replaceChildren(new Option('Choose a helper',''));
        for(const helper of state.team?.helpers||[])$('boardHelper').append(new Option(helper.name||helper.id,helper.id));
        const linked=Object.entries(snapshot.helperTaskIds||{}).find(([,id])=>id===task?.id);if(linked)$('boardHelper').value=linked[0];
        $('boardSave').hidden=!!task;
        for(const id of ['boardMove','boardLink','boardUnlink','boardDelegate','boardOpenLead'])$(id).hidden=!task;
        $('boardAssign').hidden=$('boardRun').hidden=task?.status!=='todo';
        $('boardRun').textContent=task?.continuationNotes?'Continue in new conversation':'Run task';
        $('boardOpenHelper').hidden=!linked;
        $('boardEditorError').textContent='';
        // Artifact links live with the persisted task evidence and never change approval or task status.
        const evidence=$('boardTaskEvidence');
        evidence.classList.add('markdown');
        evidence.innerHTML=markdown([task?.description,task?.continuationNotes,task?.implementationSummary,task?.testResults]
            .filter(Boolean).join('\n\n'));
        if(!$('boardEditor').open)$('boardEditor').showModal();$('boardTitle').focus();
    }
    function action(action){
        if(pending)return;
        const id='board-'+Date.now();pending=id;$('boardEditorError').textContent='';
        send('board',{action,requestId:id,id:editing?.id,title:$('boardTitle').value,description:$('boardDescription').value,
            profileId:$('boardProfile').value,helperId:$('boardHelper').value||null,status:$('boardStatus').value,expectedUpdatedAt:editing?.updatedAt});
        for(const button of $('boardEditor').querySelectorAll('.boardActions button'))button.disabled=true;
    }
    function result(data){
        if(data.requestId!==pending)return;
        if(data.created){editing={id:data.id};return;}
        pending=null;for(const button of $('boardEditor').querySelectorAll('.boardActions button'))button.disabled=false;
        if(data.success){$('boardEditor').close();load();}
        else{$('boardEditorError').textContent=data.error||'The task action failed.';if(editing?.id){$('boardSave').hidden=true;load();}}
    }
    function init(){
        if(visible){document.body.classList.add('boardMonitor');$('taskBoard').hidden=false;}
        if($('boardToggle'))$('boardToggle').onclick=toggle;$('newBoardTask').onclick=()=>open();$('refreshBoard').onclick=load;
        $('boardForm').onsubmit=event=>{event.preventDefault();action('create');};
        for(const [id,name] of [['boardAssign','assign'],['boardMove','status'],['boardLink','link'],['boardUnlink','unlink'],['boardDelegate','delegate'],['boardRun','run'],['boardOpenHelper','openHelper'],['boardOpenLead','openLead']])$(id).onclick=()=>action(name);
        $('boardEditor').addEventListener('cancel',event=>{if(pending)event.preventDefault();});
    }
    return {init,receive,result,taskFor,render,openTask:open};
})();
