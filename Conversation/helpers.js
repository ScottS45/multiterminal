'use strict';
// Layout preferences contain no conversation text or project paths.
const helperDock=(()=>{
    const key='multiterminal.helperLayout.v1', cache=new Map(), modes=new Map(), panes=new Map(), pending=new Map(), requested=new Map(), hidden=new Set();
    const unread=new Set(), signals=new Map(), updated=new Map(), seen=new Map(), approvals=new Map(), following=new Map(), filters=new Map(), pinned=new Set(), previousStatuses=new Map(), historyOpen=new Set(), idleReminders=new Map();
    let order=[], grid=false;
    const dirtyOutputs=new Set(), dirtyPreviews=new Set();
    let helperFrame=0, helperTeamDirty=false;
    const monitorId=new URLSearchParams(location.search).get('helper');
    const boardMode=new URLSearchParams(location.search).has('board');
    let prefs={view:'conversation',ratio:.45}, focused=null, restoreView='split';
    try{const value=JSON.parse(localStorage.getItem(key)||'null');if(value&&['conversation','split','helpers'].includes(value.view))prefs.view=value.view;if(Number.isFinite(value?.ratio))prefs.ratio=Math.max(.2,Math.min(.8,value.ratio));}catch{}
    try{const widths=JSON.parse(localStorage.getItem(key)||'null')?.widths;if(Array.isArray(widths))prefs.widths=widths.slice(0,12).map(width=>Number.isFinite(width)?Math.max(280,Math.min(4000,width)):null);}catch{}
    try{const value=JSON.parse(localStorage.getItem(key)||'null');prefs.arrangement=value?.arrangement==='beside'?'beside':'bottom';prefs.sideRatio=Number.isFinite(value?.sideRatio)?Math.max(.25,Math.min(.75,value.sideRatio)):.55;prefs.boardWidth=Number.isFinite(value?.boardWidth)?Math.max(220,Math.min(1000,value.boardWidth)):360;}catch{}
    const active=member=>['running','working','started','pendingInit','inProgress','waiting for user input','waiting for approval'].includes(member.status);
    const usageByThread=new Map();
    function helperMeta(member){const usage=usageByThread.get(member.id), metrics=usage?usageMetrics(usage):null;return (member.model||'Model not reported')+(member.effort?' | '+member.effort:'')+(member.modelSource?' ('+member.modelSource+')':'')+(metrics?' | '+(metrics.cumulative===null?'Usage unavailable':metrics.cumulative.toLocaleString()+' cumulative tokens')+(metrics.capacity===null?'':' | capacity '+metrics.capacity.toLocaleString()):'');}
    const allMembers=()=> (state.team?.helpers||[]).filter(member=>!monitorId||member.id===monitorId);
    const historical=member=>helperIsHistorical(member,taskBoard.taskFor(member.id));
    const members=()=>{const all=allMembers().filter(member=>!historical(member)||historyOpen.has(member.id)||!!monitorId);for(const member of all)if(!order.includes(member.id))order.push(member.id);return [...all].sort((a,b)=>Number(pinned.has(b.id))-Number(pinned.has(a.id))||order.indexOf(a.id)-order.indexOf(b.id));};
    const save=()=>{try{localStorage.setItem(key,JSON.stringify(prefs));}catch{}};
    function size(){
        const space=document.querySelector('.workspace').clientHeight;
        document.documentElement.style.setProperty('--helper-height',Math.max(160,Math.min(space-200,space*prefs.ratio))+'px');
        $('helperSplitter').setAttribute('aria-valuenow',String(Math.round(prefs.ratio*100)));
        document.documentElement.style.setProperty('--helper-side-width',Math.round(document.querySelector('.workspace').clientWidth*(prefs.sideRatio||.55))+'px');
        document.documentElement.style.setProperty('--board-width',(prefs.boardWidth||360)+'px');
    }
    function setView(view,persist=true){
        if(!['conversation','split','helpers'].includes(view))return;
        prefs.view=view;applyLayout();
        if(persist)save();size();renderPanes();refreshVisible();scheduleHelperPaint();
    }
    function applyLayout(){
        const hasHelpers=members().length>0,boardOpen=!$('taskBoard').hidden;
        // Preserve the chosen split; responsive content fits its own pane.
        const view=boardMode?'helpers':prefs.view;
        document.body.dataset.helperView=view;document.body.classList.toggle('noHelpers',!hasHelpers);
        document.body.dataset.arrangement=prefs.arrangement||'bottom';
        $('arrangementToggle').textContent=prefs.arrangement==='beside'?'Below':'Beside';
        $('helperSplitter').setAttribute('aria-orientation',prefs.arrangement==='beside'?'vertical':'horizontal');
        $('boardSplitter').hidden=!hasHelpers||!boardOpen;
        for(const button of document.querySelectorAll('[data-helper-view]'))button.setAttribute('aria-pressed',String(button.dataset.helperView===view));
        $('team').hidden=view==='conversation';$('helperSplitter').hidden=view!=='split';$('leadPane').hidden=view==='helpers';
        $('teamButton').setAttribute('aria-expanded',String(view!=='conversation'));
    }
    function request(id,force=false){
        const now=Date.now();if(now-(pending.get(id)||0)<15000||(!force&&now-(requested.get(id)||0)<2500))return;
        pending.set(id,now);requested.set(id,now);send('helper',{id});
    }
    function refreshVisible(){
        if(boardMode||prefs.view==='conversation'||document.visibilityState!=='visible')return;
        for(const member of members().filter(m=>!hidden.has(m.id)&&(!focused||focused===m.id))){
            // Native deltas drive the live feed. Snapshot reads are a fallback when that feed goes quiet.
            if(!cache.has(member.id)||(!historical(member)&&(active(member)||state.working)&&
                Date.now()-(updated.get(member.id)?.time||0)>=15000))request(member.id);
        }
    }
    function updateFreshness(id,pane){
        const stamp=updated.get(id),now=Date.now(),seconds=Math.floor((now-(seen.get(id)||now))/1000);
        pane.element.querySelector('.helperFreshness').textContent=(stamp?'Updated '+Math.floor((now-stamp.time)/1000)+'s ago | '+stamp.kind:'Waiting for snapshot')+
            ' | Observed '+Math.floor(seconds/60)+'m '+seconds%60+'s';
    }
    function scheduleHelperPaint(){
        if(helperFrame||document.visibilityState!=='visible')return;
        helperFrame=requestAnimationFrame(()=>{
            helperFrame=0;
            if(document.visibilityState!=='visible')return;
            if(helperTeamDirty){helperTeamDirty=false;renderTeam();}
            for(const id of dirtyPreviews){
                const button=[...$('roster').children].find(element=>element.dataset.helperId===id);
                if(button){const text=latest(id);button.querySelector('small').textContent=text;button.title=text;}
            }
            dirtyPreviews.clear();
            if(prefs.view==='conversation')return;
            for(const id of dirtyOutputs){
                const pane=panes.get(id);
                if(!pane){dirtyOutputs.delete(id);continue;}
                if(pane.element.hidden)continue;
                renderOutput(id);
                updateFreshness(id,pane);
                dirtyOutputs.delete(id);
            }
        });
    }
    function queueHelperPaint(id){
        dirtyOutputs.add(id);
        dirtyPreviews.add(id);
        scheduleHelperPaint();
    }
    function items(data){return (data?.transcript?.turns||[]).flatMap(turn=>turn.items||[]);}
    function itemText(item){
        return item.text||item.command||item.aggregatedOutput||(item.content||[]).map(part=>part.text||'').join('\n')||item.prompt||'';
    }
    function latest(id){
        const all=items(cache.get(id)), item=all[all.length-1];
        return item?(item.type+' '+(item.status||'')+' '+itemText(item)).replace(/\s+/g,' ').slice(0,160):'Select to inspect work';
    }
    function renderTeam(){
        for(const member of allMembers())if(active(member))historyOpen.delete(member.id);
        const helpers=members(), history=allMembers().filter(historical);$('teamCount').textContent=allMembers().length-history.length+1;$('helperCount').textContent=allMembers().length-history.length;
        const roster=$('roster');roster.replaceChildren();
        if(!helpers.length){const note=document.createElement('span');note.className='subtle';note.textContent='No helpers';roster.append(note);}
        for(const member of helpers){
            if(previousStatuses.has(member.id)&&previousStatuses.get(member.id)!==member.status&&(prefs.view==='conversation'||hidden.has(member.id)||(focused&&focused!==member.id)))unread.add(member.id);
            previousStatuses.set(member.id,member.status);
            const button=document.createElement('button');button.className='helperChip';button.dataset.helperId=member.id;
            button.setAttribute('aria-pressed',String(!hidden.has(member.id)));button.title=latest(member.id)+' | Click to '+(hidden.has(member.id)?'show':'focus')+' this helper';
            const name=document.createElement('strong');name.textContent=member.name||'Helper';
            if(!seen.has(member.id))seen.set(member.id,Date.now());
            const status=document.createElement('span');status.textContent=signals.get(member.id)||idleReminders.get(member.id)||member.status||'Unknown';status.className=statusClass(status.textContent);
            if(unread.has(member.id)){button.classList.add('unreadHelper');name.textContent+=' *';}
            const preview=document.createElement('small');preview.textContent=latest(member.id);button.append(name,status,preview);
            button.onclick=()=>{unread.delete(member.id);hidden.delete(member.id);focused=null;if(prefs.view==='conversation')setView('split');else renderPanes();request(member.id);panes.get(member.id)?.element.scrollIntoView({block:'nearest',inline:'nearest'});renderTeam();scheduleHelperPaint();};
            name.onclick=event=>{event.stopPropagation();leadUi.profile(member);};roster.append(button);
        }
        if(history.length){
            const details=document.createElement('details'), summary=document.createElement('summary');
            summary.textContent='History ('+history.length+')';details.append(summary);
            for(const member of history){
                const button=document.createElement('button');button.textContent=member.name||'Helper';
                button.onclick=()=>{historyOpen.add(member.id);hidden.delete(member.id);focused=null;if(prefs.view==='conversation')setView('split');renderTeam();request(member.id,true);};
                details.append(button);
            }
            roster.append(details);
        }
        renderPanes();refreshVisible();taskBoard.render();
    }
    function renderPanes(){
        applyLayout();
        const container=$('helperPanes'), helpers=members();
        for(const [id,pane] of panes)if(!helpers.some(member=>member.id===id)){pane.resizeObserver.disconnect();pane.element.remove();panes.delete(id);cache.delete(id);pending.delete(id);hidden.delete(id);modes.delete(id);if(focused===id)focused=null;}
        for(const member of helpers){
            let pane=panes.get(member.id);
            if(!pane){
                const element=document.createElement('section');element.className='helperPane';element.dataset.helperId=member.id;element.setAttribute('aria-label',(member.name||'Helper')+' work');
                element.innerHTML='<div class="helperPaneHeading"><div><button class="helperName" title="View agent profile"></button><span class="helperState"></span></div><div><button class="pinHelper" title="Pin helper first">Pin</button><button class="leftHelper" title="Move helper left">&larr;</button><button class="rightHelper" title="Move helper right">&rarr;</button><button class="dockHelper" title="Open a native dockable or floating panel">Dock</button><button class="expandHelper" title="Expand this helper">Expand</button><button class="hideHelper" title="Hide this pane; reopen from the helper strip">Hide</button><button class="closeHelperView" title="Move this view to History while keeping the helper available">Close view</button></div></div><div class="helperMeta"></div><div class="helperAssignment"></div><button class="helperTask" hidden></button><div class="helperFreshness"></div><div class="helperPaneTools"><div class="segments"><button class="helperTerminalTab">Terminal</button><button class="helperLogTab">Activity</button><button class="helperChatTab">Conversation</button></div><button class="refreshHelper">Refresh</button></div><div class="feedTools"><input class="feedSearch" placeholder="Search output" aria-label="Search helper output"><button class="followHelper">Follow on</button><button class="latestHelper">Latest</button><button class="copyHelper">Copy</button></div><div class="helperOutput" tabindex="0"></div>';
                const output=element.querySelector('.helperOutput');
                pane={element,output,scrollTop:0,scrollFrame:0};
                const resizeObserver=new ResizeObserver(()=>followHelperOutput(member.id,pane));
                resizeObserver.observe(output);
                pane.resizeObserver=resizeObserver;
                panes.set(member.id,pane);container.append(element);
                const slot=helpers.findIndex(helper=>helper.id===member.id), width=prefs.widths?.[slot];
                if(width)element.style.width=width+'px';
                // Native CSS resizing writes an inline width; only those explicit widths are saved.
                new MutationObserver(()=>{
                    const width=parseFloat(element.style.width);if(!Number.isFinite(width))return;
                    prefs.widths??=[];prefs.widths[slot]=Math.max(280,Math.min(4000,width));save();
                }).observe(element,{attributes:true,attributeFilter:['style']});
                element.querySelector('.hideHelper').onclick=()=>{hidden.add(member.id);if(focused===member.id)focused=null;renderTeam();};
                element.querySelector('.expandHelper').onclick=()=>{
                    if(focused===member.id){focused=null;setView(restoreView);}else{restoreView=prefs.view==='conversation'?'split':prefs.view;focused=member.id;setView('helpers');}
                };
                element.querySelector('.refreshHelper').onclick=()=>request(member.id,true);
                element.querySelector('.closeHelperView').onclick=()=>send('closeHelperView',{id:member.id});
                element.querySelector('.pinHelper').onclick=()=>{if(pinned.has(member.id))pinned.delete(member.id);else pinned.add(member.id);renderTeam();};
                for(const [selector,offset] of [['.leftHelper',-1],['.rightHelper',1]])element.querySelector(selector).onclick=()=>{const index=order.indexOf(member.id),next=Math.max(0,Math.min(order.length-1,index+offset));[order[index],order[next]]=[order[next],order[index]];renderTeam();};
                element.querySelector('.dockHelper').onclick=()=>send('dockHelper',{id:member.id});
                element.querySelector('.feedSearch').oninput=event=>{filters.set(member.id,event.target.value.toLowerCase());renderOutput(member.id);};
                element.querySelector('.followHelper').onclick=()=>setHelperFollow(member.id,pane,following.get(member.id)===false);
                element.querySelector('.latestHelper').onclick=()=>setHelperFollow(member.id,pane,true);
                setHelperFollow(member.id,pane,following.get(member.id)!==false);
                element.querySelector('.copyHelper').onclick=()=>send('copy',{text:output.innerText});
                output.addEventListener('scroll',()=>{
                    const top=output.scrollTop;
                    // Streaming and layout updates record their own scroll position before this event.
                    if(output.clientHeight>0&&top+1<pane.scrollTop&&output.scrollHeight-top-output.clientHeight>70)
                        setHelperFollow(member.id,pane,false);
                    pane.scrollTop=top;
                });
                for(const [selector,mode] of [['.helperTerminalTab','terminal'],['.helperChatTab','chat'],['.helperLogTab','log']])element.querySelector(selector).onclick=()=>{modes.set(member.id,mode);renderOutput(member.id);};
                renderOutput(member.id);
            }
            pane.element.hidden=hidden.has(member.id)||(focused!==null&&focused!==member.id);
            pane.element.classList.toggle('focusedHelper',focused===member.id);
            const position=helpers.findIndex(helper=>helper.id===member.id);if(container.children[position]!==pane.element)container.insertBefore(pane.element,container.children[position]||null);
            pane.element.querySelector('.pinHelper').textContent=pinned.has(member.id)?'Unpin':'Pin';
            pane.element.querySelector('.dockHelper').hidden=!!monitorId;
            pane.element.querySelector('.closeHelperView').hidden=active(member)||member.status==='submitted'||[...approvals.values()].includes(member.id);
            pane.element.querySelector('.helperName').textContent=member.name||'Helper';pane.element.querySelector('.helperName').onclick=()=>leadUi.profile(member);
            const status=pane.element.querySelector('.helperState');const rawStatus=signals.get(member.id)||idleReminders.get(member.id)||member.status||'Unknown';status.textContent=rawStatus==='completed'?'Turn completed':rawStatus;status.className='helperState '+statusClass(rawStatus);
            const assignment=items(cache.get(member.id)).filter(item=>item.type==='userMessage').at(-1);
            const assignmentText=assignment?itemText(assignment):member.role||'Native helper';
            const label=pane.element.querySelector('.helperAssignment');label.textContent=assignmentText.slice(0,180);label.title=assignmentText;
            pane.element.querySelector('.helperMeta').textContent=helperMeta(member);
            pane.element.querySelector('.expandHelper').textContent=focused===member.id?'Restore':'Expand';
            const task=taskBoard.taskFor(member.id),taskButton=pane.element.querySelector('.helperTask');taskButton.hidden=!task;taskButton.textContent=task?task.title+' | '+task.status:'';taskButton.onclick=()=>taskBoard.openTask(task);
            updateFreshness(member.id,pane);
        }
        const visible=helpers.filter(member=>!hidden.has(member.id)&&(!focused||member.id===focused));
        $('helperEmpty').hidden=visible.length>0;
        $('helperEmpty').textContent=helpers.length?'All helper panes are hidden. Select a helper in the strip above to show it.':'No helpers have started. Keep working with the lead; delegated helpers will appear here.';
    }
    function scrollHelper(pane,top){
        pane.output.scrollTop=top;
        pane.scrollTop=pane.output.scrollTop;
    }
    function followHelperOutput(id,pane){
        if(following.get(id)===false)return;
        scrollHelper(pane,pane.output.scrollHeight);
        if(pane.scrollFrame)return;
        pane.scrollFrame=requestAnimationFrame(()=>{
            pane.scrollFrame=0;
            if(panes.get(id)===pane&&following.get(id)!==false)scrollHelper(pane,pane.output.scrollHeight);
        });
    }
    function setHelperFollow(id,pane,enabled){
        following.set(id,enabled);
        const button=pane.element.querySelector('.followHelper');
        button.textContent=enabled?'Follow on':'Follow off';
        button.setAttribute('aria-pressed',String(enabled));
        if(enabled)followHelperOutput(id,pane);
    }
    function renderOutput(id){
        const pane=panes.get(id);if(!pane)return;
        const output=pane.output, oldScroll=output.scrollTop;
        const mode=modes.get(id)||'terminal', data=cache.get(id), query=filters.get(id)||'',all=items(data).filter(item=>!query||JSON.stringify(item).toLowerCase().includes(query));
        pane.element.querySelector('.helperTerminalTab').setAttribute('aria-pressed',String(mode==='terminal'));
        pane.element.querySelector('.helperChatTab').setAttribute('aria-pressed',String(mode==='chat'));
        pane.element.querySelector('.helperLogTab').setAttribute('aria-pressed',String(mode==='log'));
        const open=new Set([...output.querySelectorAll('details[open]')].map(row=>row.dataset.itemKey));
        output.replaceChildren();
        if(!data){
            output.textContent='Loading helper work... If unavailable, use Refresh.';
            scrollHelper(pane,0);
            return;
        }
        if(mode==='terminal'){
            const terminal=document.createElement('pre');terminal.className='terminalFeed';terminal.textContent=all.map(item=>{
                let text='['+item.type+'] '+(item.status||'')+'\n';
                if(item.type==='commandExecution')text+='$ '+(item.command||'')+'\n'+(item.aggregatedOutput||'')+(item.exitCode!=null?'\nExit: '+item.exitCode:'');
                else text+=itemText(item)||JSON.stringify(item,null,2);return text;
            }).join('\n\n');output.append(terminal);
        }else if(mode==='log'){
            for(const [index,item] of all.entries()){
                const row=document.createElement('details');row.className='helperTool';
                row.dataset.itemKey=item.id||String(index);row.open=open.has(row.dataset.itemKey);
                const summary=document.createElement('summary');summary.textContent=item.type+' '+(item.status||'')+' '+itemText(item).replace(/\s+/g,' ').slice(0,100);
                const content=document.createElement('pre');content.textContent=JSON.stringify(item,null,2);row.append(summary,content);output.append(row);
            }
        }else for(const item of all){
            if(item.type!=='agentMessage'&&item.type!=='userMessage')continue;
            const row=document.createElement('div');row.className='message';const title=document.createElement('strong');title.textContent=item.type==='userMessage'?'Assignment':'Helper';
            const text=document.createElement('div');text.innerHTML=markdown(itemText(item));row.append(title,text);output.append(row);
        }
        if(!output.children.length)output.textContent=mode==='chat'?'No messages yet. Activity shows available tool calls and results.':'No activity reported yet.';
        if(following.get(id)!==false)followHelperOutput(id,pane);
        else scrollHelper(pane,oldScroll);
    }
    function receive(data){
        const id=data.id||data.transcript?.id;if(!id||!members().some(member=>member.id===id))return;
        pending.delete(id);cache.set(id,data);if(signals.get(id)?.startsWith('Disconnected:'))signals.delete(id);updated.set(id,{time:Date.now(),kind:'Snapshot'});
        helperTeamDirty=true;
        queueHelperPaint(id);
    }
    function init(){
        for(const button of document.querySelectorAll('[data-helper-view]'))button.onclick=()=>{focused=null;setView(button.dataset.helperView);};
        $('teamButton').onclick=()=>setView(prefs.view==='conversation'?'split':'conversation');
        $('collapseHelpers').onclick=()=>setView('conversation');
        const splitter=$('helperSplitter');let dragging=false;
        splitter.onpointerdown=event=>{if(event.button!==0)return;dragging=true;splitter.setPointerCapture(event.pointerId);document.body.classList.add('resizingHelpers');};
        splitter.onpointermove=event=>{if(!dragging)return;const rect=document.querySelector('.workspace').getBoundingClientRect();if(prefs.arrangement==='beside')prefs.sideRatio=Math.max(.25,Math.min(.75,(rect.right-event.clientX)/rect.width));else prefs.ratio=Math.max(.2,Math.min(.8,(rect.bottom-event.clientY)/rect.height));size();};
        const finish=()=>{if(!dragging)return;dragging=false;document.body.classList.remove('resizingHelpers');save();};
        splitter.onpointerup=finish;splitter.onlostpointercapture=finish;splitter.onpointercancel=finish;
        splitter.onkeydown=event=>{if(['ArrowUp','ArrowDown','ArrowLeft','ArrowRight'].includes(event.key)){event.preventDefault();if(prefs.arrangement==='beside')prefs.sideRatio=Math.max(.25,Math.min(.75,(prefs.sideRatio||.55)+(event.key==='ArrowLeft'?.05:-.05)));else prefs.ratio=Math.max(.2,Math.min(.8,prefs.ratio+(event.key==='ArrowUp'?.05:-.05)));size();save();}};
        $('arrangementToggle').onclick=()=>{prefs.arrangement=prefs.arrangement==='beside'?'bottom':'beside';applyLayout();size();save();};
        const boardSplitter=$('boardSplitter');let boardDrag=false;
        boardSplitter.onpointerdown=event=>{if(event.button!==0)return;boardDrag=true;boardSplitter.setPointerCapture(event.pointerId);};
        boardSplitter.onpointermove=event=>{if(!boardDrag)return;const rect=$('taskBoard').getBoundingClientRect();prefs.boardWidth=Math.max(220,Math.min(1000,event.clientX-rect.left));size();};
        const boardDone=()=>{boardDrag=false;save();};boardSplitter.onpointerup=boardDone;boardSplitter.onlostpointercapture=boardDone;boardSplitter.onpointercancel=boardDone;
        boardSplitter.onkeydown=event=>{if(event.key==='ArrowLeft'||event.key==='ArrowRight'){event.preventDefault();prefs.boardWidth=Math.max(220,Math.min(1000,(prefs.boardWidth||360)+(event.key==='ArrowRight'?30:-30)));size();save();}};
        $('gridToggle').onclick=()=>{grid=!grid;$('helperPanes').classList.toggle('helperGrid',grid);$('gridToggle').setAttribute('aria-pressed',String(grid));};

        window.addEventListener('resize',size);setView(monitorId?'helpers':prefs.view,false);
        if(monitorId)document.body.classList.add('helperMonitor');
        document.addEventListener('visibilitychange',()=>{
            if(document.visibilityState!=='visible')return;
            refreshVisible();
            scheduleHelperPaint();
        });
        setInterval(()=>{
            if(document.visibilityState!=='visible'||prefs.view==='conversation')return;
            refreshVisible();
            for(const [id,pane] of panes)if(!pane.element.hidden)updateFreshness(id,pane);
        },3000);
    }
    function statusClass(status){return /error|failed|disconnect/i.test(status)?'errorStatus':/waiting|blocked|approval/i.test(status)?'attentionStatus':/running|working|started/i.test(status)?'runningStatus':'idleStatus';}
    function event(frame){
        if(!members().some(member=>member.id===frame.id))return;
        const data=frame.data||{},method=frame.method;
        if(!cache.has(frame.id))cache.set(frame.id,{id:frame.id,transcript:{turns:[{items:[]}]}});
        const transcript=cache.get(frame.id).transcript;transcript.turns??=[];if(!transcript.turns.length)transcript.turns.push({items:[]});
        const list=transcript.turns.at(-1).items??=[];
        if(data.item&&data.item.type!=='reasoning'){const index=list.findIndex(item=>item.id===data.item.id);if(index<0)list.push(data.item);else list[index]=data.item;}
        else if(method==='item/agentMessage/delta'||method==='item/commandExecution/outputDelta'){
            let item=list.find(item=>item.id===data.itemId);if(!item){item={id:data.itemId,type:method.includes('agentMessage')?'agentMessage':'commandExecution'};list.push(item);}
            const field=method.includes('agentMessage')?'text':'aggregatedOutput';item[field]=(item[field]||'')+(data.delta||'');
        }
        if(method==='turn/started'){signals.delete(frame.id);helperTeamDirty=true;}
        if(method==='turn/completed'&&data.turn?.error){signals.set(frame.id,'Failed: '+(data.turn.error.message||'Turn error'));helperTeamDirty=true;}
        if(prefs.view==='conversation'||hidden.has(frame.id)||(focused&&focused!==frame.id))unread.add(frame.id);
        updated.set(frame.id,{time:Date.now(),kind:'Live event'});queueHelperPaint(frame.id);
    }
    function readError(data){pending.delete(data.id);signals.set(data.id,'Disconnected: '+data.error);updated.set(data.id,{time:Date.now(),kind:'Read failed'});renderTeam();}
    function idle(data){if(data.id){if(data.idle)idleReminders.set(data.id,'Idle for '+data.minutes+' minutes');else idleReminders.delete(data.id);}renderTeam();}
    function attention(data){if(data.id)signals.set(data.id,data.status);approvals.set(data.requestId,data.id);updateAttention();renderTeam();}
    function approval(data){approvals.set(data.id,null);updateAttention();}
    function resolveApproval(id){if(id){const helperId=approvals.get(id);if(helperId)signals.delete(helperId);approvals.delete(id);}else{for(const helperId of approvals.values())if(helperId)signals.delete(helperId);approvals.clear();}updateAttention();renderTeam();}
    function updateAttention(){}
    function usage(data){for(const row of data.threads||[])usageByThread.set(row.id,row.usage);for(const member of allMembers()){const pane=panes.get(member.id);if(pane)pane.element.querySelector('.helperMeta').textContent=helperMeta(member);}}
    function closeView(data){
        historyOpen.delete(data.id);
        if(focused===data.id)focused=null;
        renderTeam();
    }
    return {init,renderTeam,receive,setView,refreshVisible,event,readError,idle,attention,approval,resolveApproval,usage,closeView,tasksChanged:renderTeam};
})();
