'use strict';
const leadUi=(()=>{
    const waiting=new Map(),summaries=new Map(),dirtySummaries=new Set();
    let followReasoning=true,reasoningFrame=0;
    let lastStatus={working:false,text:'Ready'};
    let elapsedTick=null;
    let elapsedSampleAt=0;
    function profile(agent,isLead=false){
        const id=isLead?state.profileId:agent?.profileId;
        const selected=state.profiles.find(p=>p.id===id)||(!isLead?state.profiles.find(p=>p.name===agent?.profileName):null);
        $('agentProfileTitle').textContent=(isLead?selected?.name:agent?.name)||selected?.name||agent?.name||'Agent';
        const content=$('agentProfileContent');content.replaceChildren();
        const rows=[['Role',selected?.role||agent?.role||'Not reported'],['Model / effort',(agent?.model||selected?.model||'Not reported')+' / '+(agent?.effort||selected?.effort||'Default')],['Use for',selected?.bio||'No saved profile linked to this runtime agent.'],['Skills',(selected?.skills||[]).join(', ')||'Not specified'],['Interests',(selected?.interests||[]).join(', ')||'Not specified']];
        for(const [label,value] of rows){const row=document.createElement('p'),heading=document.createElement('strong');heading.textContent=label+': ';row.append(heading,document.createTextNode(value));content.append(row);}
        $('agentProfile').showModal();
    }
    function team(){const lead=state.team?.lead||{};const selected=state.profiles.find(p=>p.id===state.profileId);$('leadIdentity').textContent='Lead - '+(selected?.name||lead.name||'Unassigned');$('leadModelIdentity').textContent=(lead.model||$('model').value||'Configured model')+' | '+(lead.effort||$('effort').value||'Default effort');}
    function status(data){
        if(!state.leadWorking&&data.leadWorking){
            resetReasoning();
            $('leadProgress').hidden=false;
            $('leadProgressTitle').textContent='Working';
            $('leadProgressText').textContent='Waiting for a progress or reasoning summary from the model...';
        }
        lastStatus=data;
        state.working=!!data.working;
        state.leadWorking=data.leadWorking===undefined?!!data.working:!!data.leadWorking;
        state.canSteer=!!data.canSteer;
        updateElapsed();
        renderState();
    }
    function updateElapsed(){
        clearInterval(elapsedTick);
        elapsedTick=null;
        const timer=$('leadElapsed');
        const elapsed=Number.isFinite(lastStatus.leadElapsedMs)?lastStatus.leadElapsedMs:0;
        // The host supplies elapsed time on status changes. Interpolate locally between them.
        elapsedSampleAt=performance.now();
        $('leadElapsedDisplay').title=state.leadWorking?'Elapsed time for the current turn':
            elapsed>0?'Elapsed time for the last turn':'Starts when you send a message';
        const draw=()=>{
            const seconds=Math.floor((elapsed+(state.leadWorking?performance.now()-elapsedSampleAt:0))/1000);
            const hours=Math.floor(seconds/3600);
            const minutes=Math.floor(seconds/60)%60;
            const remainder=String(seconds%60).padStart(2,'0');
            timer.textContent=hours?hours+':'+String(minutes).padStart(2,'0')+':'+remainder:minutes+':'+remainder;
        };
        draw();
        if(state.leadWorking)elapsedTick=setInterval(draw,1000);
    }
    let drawnLocalCommand;
    function promptChanged(){
        if(conversationCommands.isLocal($('prompt').value)!==drawnLocalCommand)renderState();
    }
    function renderState(){
        const needs=waiting.size>0, banner=$('leadStateBanner');banner.hidden=!needs&&!lastStatus.stopping;banner.classList.toggle('needsInput',needs&&!lastStatus.stopping);
        $('leadStateText').textContent=lastStatus.stopping?'Stopping - waiting for confirmation':needs?'Your input is needed - '+waiting.size+' pending request'+(waiting.size===1?'':'s'):(lastStatus.text||'Ready');
        $('leadRequestOpen').hidden=!needs;$('status').hidden=needs;$('status').textContent=!state.working&&state.messages.size>0&&(lastStatus.text==='Ready'||!lastStatus.text)?'Your turn':lastStatus.text||'Ready';$('status').classList.toggle('yourTurn',!needs&&!state.working&&state.messages.size>0);
        const blockingQuestion=questionUi.hasBlocking();
        const localCommand=conversationCommands.isLocal($('prompt').value);
        drawnLocalCommand=localCommand;
        $('send').hidden=false;$('send').textContent=state.leadWorking&&!localCommand?'Steer':'Send';$('send').disabled=!localCommand&&(blockingQuestion||!!lastStatus.stopping||!!state.steerPending||(!!state.leadWorking&&!state.canSteer));
        $('send').title=state.leadWorking?'Send guidance to the active turn':'Send a new message';$('stop').hidden=!state.working;$('stop').disabled=!!lastStatus.stopping;$('stop').textContent=lastStatus.stopping?'Stopping...':'Stop';
        $('model').disabled=state.working;$('effort').disabled=state.working;
        $('prompt').placeholder=blockingQuestion?'Answer the question in the conversation. Your message draft will stay here.':needs?'Respond to the pending request, or add a message...':state.leadWorking?'Add guidance to steer the lead...':'Ask for a change, investigate an issue, or attach a file...';
        questionUi.renderSuggestions(pendingMessages.size>0);
    }
    function approval(data){waiting.set(data.id,data);renderState();}
    function resolved(id){if(id)waiting.delete(id);else waiting.clear();renderState();}
    function resetReasoning(){
        cancelAnimationFrame(reasoningFrame);
        reasoningFrame=0;
        summaries.clear();
        dirtySummaries.clear();
        $('leadProgressText').replaceChildren();
        followReasoning=true;
        $('leadProgressLatest').hidden=true;
    }
    // Stream updates replace only the affected summary. Its scroll container owns follow state.
    function progress(data){
        const key=data.id||'progress';
        let entry=summaries.get(key);
        if(!entry){
            if(!summaries.size)$('leadProgressText').replaceChildren();
            const node=document.createElement('section');
            $('leadProgressText').append(node);
            summaries.set(key,entry={text:'',node});
        }
        entry.text=data.replace?data.text||'':entry.text+(data.delta||'');
        dirtySummaries.add(entry);
        $('leadProgress').hidden=false;
        $('leadProgressTitle').textContent=data.kind||'Progress';
        $('leadProgressUpdated').textContent='Updated now';
        if(!reasoningFrame)reasoningFrame=requestAnimationFrame(()=>{
            reasoningFrame=0;
            for(const summary of dirtySummaries)summary.node.innerHTML=markdown(summary.text);
            dirtySummaries.clear();
            if(followReasoning)$('leadProgressText').scrollTop=$('leadProgressText').scrollHeight;
        });
    }
    function init(){
        $('saveCheckpoint').onclick=()=>{$('checkpointState').textContent='Saving local checkpoint...';send('checkpoint');};
        $('autoCheckpoint').onchange=()=>send('checkpointConfig',{enabled:$('autoCheckpoint').checked});
        $('leadIdentity').onclick=()=>profile(state.team?.lead,true);
        $('leadRequestOpen').onclick=()=>{
            if(questionUi.open())return;
            leadTerminal.ensureConversation();$('approvals').scrollIntoView({block:'nearest'});
        };
        const goToConversationEnd=()=>{state.followConversation=true;$('scroll').scrollTop=$('scroll').scrollHeight;};
        $('leadConversationLatest').onclick=goToConversationEnd;
        $('leadBannerLatest').onclick=goToConversationEnd;
        $('scroll').addEventListener('scroll',()=>{
            const conversation=$('scroll');
            state.followConversation=conversation.scrollHeight-conversation.scrollTop-conversation.clientHeight<=8;
        },{passive:true});
        const summary=$('leadProgressText');
        summary.addEventListener('scroll',()=>{
            if(!summary.clientHeight)return;
            followReasoning=summary.scrollHeight-summary.scrollTop-summary.clientHeight<=4;
            $('leadProgressLatest').hidden=followReasoning;
        },{passive:true});
        $('leadProgressLatest').onclick=()=>{
            followReasoning=true;
            summary.scrollTop=summary.scrollHeight;
            $('leadProgressLatest').hidden=true;
            summary.focus({preventScroll:true});
        };
    }
    return {init,team,status,profile,approval,resolved,progress,renderState,promptChanged,checkpoint:data=>{$('checkpointState').textContent=data.text;$('checkpointState').title=data.path||'';}};
})();
