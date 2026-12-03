'use strict';
const $=id=>document.getElementById(id);
const state={profiles:[],models:[],messages:new Map(),attachments:new Map(),activities:new Map(),history:[],profileId:null,provider:'codex',working:false,locked:false,helper:null,helperMode:'chat',team:null};
const send=(type,data={})=>window.chrome?.webview?.postMessage({type,...data});
const esc=value=>String(value??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
// Coalesce active message deltas while retaining document nodes for completed history.
const messageElements=new Map(),pendingMessages=new Map(),inlineImages=new Map();
let messageFrame=0,scrollFrame=0;
let submittedMessageId=null;
let pendingAttachmentUploads=0,attachmentUploadNumber=0;
let attachmentUploadQueue=Promise.resolve();
const attachmentUploadReplies=new Map();
const imagePreview=$('imagePreview');
const previousPreviewImage=$('previousPreviewImage'),nextPreviewImage=$('nextPreviewImage');
let previewImages=[],previewIndex=0;

function setPreviewImage(index){
    if(index<0||index>=previewImages.length)return;
    previewIndex=index;
    const image=previewImages[index],preview=$('preview');
    preview.src=image.src;
    preview.alt=image.alt;
    previousPreviewImage.disabled=index===0;
    nextPreviewImage.disabled=index===previewImages.length-1;
    $('previewImageNavigation').hidden=previewImages.length<2;
    $('previewImagePosition').textContent=`${index+1} of ${previewImages.length}`;
}

function openImagePreview(image){
    if(!image.getAttribute('src'))return;
    // Follow the visible conversation order, or just the current draft's attachments.
    const scope=image.closest('#attachments')||$('messages');
    previewImages=Array.from(scope.querySelectorAll('img.thumb[src]'));
    setPreviewImage(previewImages.indexOf(image));
    if(!imagePreview.open)imagePreview.showModal();
}

previousPreviewImage.onclick=()=>setPreviewImage(previewIndex-1);
nextPreviewImage.onclick=()=>setPreviewImage(previewIndex+1);
imagePreview.addEventListener('keydown',event=>{
    if(event.altKey||event.ctrlKey||event.metaKey||event.shiftKey)return;
    const direction=event.key==='ArrowLeft'?-1:event.key==='ArrowRight'?1:0;
    if(!direction)return;
    event.preventDefault();
    setPreviewImage(previewIndex+direction);
});
imagePreview.addEventListener('close',()=>{
    previewImages=[];
    $('preview').removeAttribute('src');
});
function scrollDown(){
    if((state.followConversation===false&&!submittedMessageId)||scrollFrame)return;
    scrollFrame=requestAnimationFrame(()=>{
        scrollFrame=0;
        const scroll=$('scroll');
        if(submittedMessageId){
            const message=messageElements.get(submittedMessageId)?.content.parentElement;
            if(!message)return;
            submittedMessageId=null;
            const end=Math.max(0,scroll.scrollHeight-scroll.clientHeight);
            const messageTop=message.getBoundingClientRect().top-scroll.getBoundingClientRect().top+scroll.scrollTop;
            // Keep the start visible when a long prompt or the reasoning panel fills the viewport.
            scroll.scrollTop=Math.max(0,Math.min(end,messageTop-12));
            state.followConversation=end-scroll.scrollTop<=8;
            return;
        }
        if(state.followConversation!==false)scroll.scrollTop=scroll.scrollHeight;
    });
}
function acceptSubmission(data){
    if(data.text===undefined||$('prompt').value.trim()===data.text)$('prompt').value='';
    if(data.attachmentIds)for(const id of data.attachmentIds)state.attachments.delete(id);
    else state.attachments.clear();
    renderAttachments();
    $('draftNote').hidden=true;
    if(!data.messageId)return;
    submittedMessageId=data.messageId;
    leadTerminal.ensureConversation();
    scrollDown();
}
function renderCliStatus(data){
    const button=$('cliStatus');
    button.dataset.kind=data.kind;
    button.title=data.title;
    button.disabled=data.busy;
    $('cliStatusLabel').textContent=data.label;
}
function showConversationProject(name){
    const badge=$('conversationProject');
    $('project').textContent=name;
    badge.title=name;
    badge.hidden=!name;
}
function imageNode(image){
    const img=document.createElement('img');
    img.className='thumb';
    img.alt=image.name||'Attached image';
    img.loading='lazy';
    if(image.preview)img.src=image.preview;
    img.tabIndex=0;
    img.setAttribute('role','button');
    const enlarge=()=>openImagePreview(img);
    img.addEventListener('click',enlarge);
    img.addEventListener('keydown',event=>{
        if(event.key==='Enter'||event.key===' '){event.preventDefault();enlarge();}
    });
    return img;
}
function renderMessage(message,before=null){
    let entry=messageElements.get(message.id);
    if(!entry){
        const article=document.createElement('article');
        article.dataset.message=message.id;
        article.className=message.role==='user'?'message user':'message assistant';
        if(message.role!=='user'){
            const author=document.createElement('div');
            author.className='author';
            author.textContent=state.profiles.find(profile=>profile.id===state.profileId)?.name||
                (state.provider==='codex'?'Codex':'Claude');
            article.append(author);
        }
        const content=document.createElement('div'),attachments=document.createElement('div');
        content.className='markdown';
        article.append(content,attachments);
        $('messages').insertBefore(article,before);
        messageElements.set(message.id,entry={content,attachments});
    }
    if(entry.text!==message.text){
        if(message.role==='user')entry.content.textContent=message.text;
        else{
            entry.content.innerHTML=markdown(message.text);
            for(const button of entry.content.querySelectorAll('[data-image-reference]')){
                const target=button.dataset.imageReference;
                if(inlineImages.get(target))showInlineImage(button,inlineImages.get(target));
                if(!inlineImages.has(target)){
                    inlineImages.set(target,null);
                    send('inlineImage',{target});
                }
            }
        }
        entry.text=message.text;
    }
    const attachmentKey=(message.attachments||[]).map(image=>image.id+'|'+image.preview).join(',');
    if(entry.attachmentKey!==attachmentKey){
        entry.attachments.replaceChildren(...(message.attachments||[]).map(attachmentNode));
        entry.attachmentKey=attachmentKey;
    }
}
function showInlineImage(button,preview){
    const name=button.textContent;
    const image=document.createElement('img');
    image.className='thumb';
    image.alt=name;
    image.loading='lazy';
    image.src=preview;
    button.replaceChildren(image);
    button.onclick=event=>{
        event.stopPropagation();
        openImagePreview(image);
    };
}    
function receiveHistory(data){
    const button=$('olderMessages');
    button.hidden=!data.hasMore;
    button.disabled=false;
    if(!data.prepend){
        for(const message of data.messages)queueMessage(message);
        return;
    }
    // Anchor the visible content while inserting an older page above it.
    const scroll=$('scroll'),previousHeight=scroll.scrollHeight,previousTop=scroll.scrollTop;
    const before=$('messages').firstChild;
    for(const message of data.messages){
        state.messages.set(message.id,message);
        renderMessage(message,before);
    }
    leadTerminal.prependMessages(data.messages);
    scroll.scrollTop=previousTop+scroll.scrollHeight-previousHeight;
}
function requestOlderMessages(){
    const button=$('olderMessages');
    if(button.hidden||button.disabled)return;
    button.disabled=true;
    send('olderMessages');
}
$('olderMessages').onclick=requestOlderMessages;
function queueMessage(message){
    state.messages.set(message.id,message);
    pendingMessages.set(message.id,message);
    if(messageFrame)return;
    messageFrame=requestAnimationFrame(()=>{
        messageFrame=0;
        for(const pending of pendingMessages.values()){
            renderMessage(pending);
            leadTerminal.message(pending);
        }
        pendingMessages.clear();
        $('welcome').hidden=true;
        document.body.classList.remove('leadIsEmpty');
        state.locked=true;
        setLocked();
        scrollDown();
    });
}
document.addEventListener('click',event=>{
    const control=event.target.closest('[data-copy-code],[data-open-reference],[data-image-reference]');
    if(!control)return;
    event.preventDefault();
    if(control.hasAttribute('data-copy-code')){
        const text=control.closest('.markdownCode').querySelector('code').textContent;
        if(text)send('copy',{text});
    }else{
        const target=control.dataset.openReference||control.dataset.imageReference;
        const imageReferences=control.closest('#messages')
            ? Array.from(new Set(Array.from($('messages').querySelectorAll('[data-open-reference],[data-image-reference]'),
                link=>link.dataset.openReference||link.dataset.imageReference)))
            : [];
        send('openReference',{target,imageReferences});
    }
});
function setLocked(){
    $('provider').disabled=state.locked;
    $('profileButton').disabled=false;
    $('profileButton').title=state.locked?'Switch specialists for this conversation':'Choose the specialist for this work';
}
function attachmentNode(attachment){
    if(attachment.preview)return imageNode(attachment);
    const label=document.createElement('span');
    label.className='fileAttachmentLabel';
    label.textContent=attachment.name||'Attachment';
    label.title=label.textContent;
    return label;
}
function renderAttachments(){
    const draft=$('attachments');
    draft.replaceChildren();
    for(const attachment of state.attachments.values()){
        const item=document.createElement('div');item.className='attachment';item.append(attachmentNode(attachment));
        const remove=document.createElement('button');remove.type='button';remove.textContent='×';remove.ariaLabel='Remove '+attachment.name;
        remove.onclick=()=>{state.attachments.delete(attachment.id);send('removeAttachment',{id:attachment.id});renderAttachments();};
        item.append(remove);draft.append(item);
    }
}
function models(selected,effort){const provider=$('provider').value;const claude=/^(claude-|sonnet$|opus$|haiku$)/i.test(selected||'');if((provider==='codex'&&claude)||(provider==='claude-code'&&!claude))selected=null;state.provider=provider;const choices=provider==='codex'?state.models:[{id:'',displayName:'Claude default'},{id:'sonnet',displayName:'Sonnet'},{id:'opus',displayName:'Opus'},{id:'haiku',displayName:'Haiku'}];$('model').replaceChildren();const fallback=document.createElement('option');fallback.value='';fallback.textContent=provider==='codex'?'Configured model':'Claude default';$('model').append(fallback);for(const model of choices.filter(m=>m.id)){const option=document.createElement('option');option.value=model.id;option.textContent=model.displayName||model.id;$('model').append(option);}if(selected&&!choices.some(m=>m.id===selected)){const option=new Option(selected,selected);$('model').add(option);}$('model').value=selected||'';efforts(effort);}
function efforts(selected){$('effort').replaceChildren();const model=state.models.find(m=>m.id===$('model').value);const choices=model?.reasoningEfforts?.length?model.reasoningEfforts:['low','medium','high','xhigh','max','ultra'];const defaults=new Option('Default strength','');$('effort').add(defaults);for(const entry of choices){const value=typeof entry==='string'?entry:entry.reasoningEffort||entry.effort;const label={low:'Low',medium:'Medium',high:'High',xhigh:'Extra high',max:'Max',ultra:'Ultra'}[value]||value;if(value)$('effort').add(new Option(label,value));}$('effort').value=selected||'';$('effort').hidden=state.provider!=='codex';}
function chooseProfile(profile){
    state.profileId=profile?.id||null;
    $('profileButton').textContent=profile?(profile.role||profile.name)+' | '+profile.name:'General assistant';
    models(profile?.model,profile?.effort);
    $('profiles').close();renderTeam();leadUi.team();
}
function showSwitchedSpecialist(data){
    state.profileId=data.profileId;
    const profile=state.profiles.find(item=>item.id===data.profileId);
    $('profileButton').textContent=profile?(profile.role||profile.name)+' | '+profile.name:'General assistant';
    models(data.model,data.effort);
    $('error').hidden=true;
    leadUi.team();
}
function profileList(){
    const query=$('profileSearch').value.trim().toLowerCase();
    const recommended=state.profiles.some(profile=>profile.recommended);
    $('profileList').replaceChildren();
    $('profileExplanation').textContent=state.locked?'Switch specialists between turns to keep this conversation and its history.':'Choose a specialist for this conversation.';
    const all=[{id:null,name:'General assistant',role:'Use project instructions',skills:[],interests:[],bio:'Work without an additional specialist profile.',recommended:true},...state.profiles];
    all.sort((a,b)=>Number(b.recommended||false)-Number(a.recommended||false)||(a.role||a.name).localeCompare(b.role||b.name));
    for(const profile of all){
        if(query&&!JSON.stringify(profile).toLowerCase().includes(query))continue;
        if(!query&&recommended&&$('recommendedOnly').checked&&!profile.recommended&&profile.id!==state.profileId)continue;
        const el=document.createElement('section');el.className='profileCard';
        const guide=profile.guide||{};
        el.innerHTML='<strong>'+esc(profile.role||profile.name)+'</strong><small>'+esc(profile.name)+(profile.recommended?' | Suggested for this project':'')+'</small><p><b>Use for:</b> '+esc(guide.useFor||profile.bio||'Project work')+'</p><p><b>Result:</b> '+esc(guide.result||'A scoped result with sources and checks.')+'</p><div class="profileBudget">'+esc(profile.model||'Client default')+' | '+esc(profile.effort||'Default effort')+'</div><small>'+esc(guide.budget||'Model preference')+'</small><details><summary>Skills and interests</summary><div class="tags">'+(profile.skills||[]).map(skill=>'<span>'+esc(skill)+'</span>').join('')+'</div><small>'+esc((profile.interests||[]).join(' | ')||'Project work')+'</small></details>';
        const use=document.createElement('button');use.className='primary';
        use.textContent=state.locked?(profile.id===state.profileId?'Current specialist':'Switch to '+profile.name):'Use '+profile.name;
        use.disabled=state.locked&&(state.working||profile.id===state.profileId);
        use.onclick=()=>{if(state.locked){send('switchSpecialist',{profileId:profile.id});$('profiles').close();}else chooseProfile(profile);};
        el.append(use);$('profileList').append(el);
        if(state.locked){
            const separate=document.createElement('button');separate.textContent='New conversation';
            separate.onclick=()=>{newConversation(profile);$('profiles').close();};
            el.append(separate);
        }
    }
    if(!$('profileList').children.length)$('profileList').textContent='No matching specialists. Try a skill or clear the filter.';
}
function renderTeam(){helperDock.renderTeam();}
function renderHelper(data){helperDock.receive(data);}
function activity(data){leadTerminal.activity(data);state.activities.set(data.id,data);let el=document.querySelector(`[data-activity="${CSS.escape(data.id)}"]`);if(!el){el=document.createElement('div');el.className='activityRow';el.dataset.activity=data.id;$('activities').append(el);}el.replaceChildren();const status=document.createElement('span');status.textContent=data.status;el.append(status,document.createTextNode(data.title));$('activityCount').textContent=state.activities.size;}
function approval(data){
    if(document.querySelector(`[data-approval="${CSS.escape(data.id)}"]`))return;
    const card=document.createElement('section');
    card.className='approval';card.dataset.approval=data.id;
    const detail=document.createElement('pre');
    detail.textContent=data.data.command||data.data.reason||JSON.stringify(data.data,null,2);
    card.append(detail);
    for(const [decision,label] of [['accept','Allow once'],['decline','Decline']]){
        const button=document.createElement('button');button.textContent=label;
        if(decision==='accept')button.className='primary';
        button.onclick=()=>{send('approval',{id:data.id,decision});button.disabled=true;};
        card.append(button);
    }
    $('approvals').append(card);
    $('scroll').scrollTop=$('scroll').scrollHeight;
}
function submit(){
    const text=$('prompt').value;
    if(conversationCommands.submit(text))return;
    if(questionUi.hasBlocking()){questionUi.open();return;}
    if(state.steerPending||(state.leadWorking&&!state.canSteer))return;
    if(pendingAttachmentUploads){receive({type:'error',data:{message:'Wait for the files to finish attaching, then send.'}});return;}
    if(!text.trim()&&!state.attachments.size)return;
    $('error').hidden=true;
    if(state.leadWorking){state.steerPending=true;leadUi.renderState();}
    send(state.leadWorking?'steer':'send',{text,attachments:[...state.attachments.keys()],provider:$('provider').value,profileId:state.profileId,model:$('model').value||null,effort:$('effort').value||null});
}
function history(){const list=$('historyList');list.replaceChildren();for(const item of state.history){const button=document.createElement('button');button.className='profileCard';button.innerHTML='<strong>'+esc(item.title)+'</strong><small>'+esc(item.provider)+' · '+esc(new Date(item.updatedUtc).toLocaleString())+'</small>';button.onclick=()=>{send('openHistory',{id:item.id});$('history').close();};list.append(button);}if(!list.children.length)list.textContent='Your saved conversations for this project will appear here.';}
function receive(message){const {type,data}=message;switch(type){case 'bootstrap':state.profiles=data.profiles||[];state.models=data.models||[];state.history=data.history||[];state.profileId=data.session.profileId;state.provider=data.session.provider;state.locked=!!data.session.threadId;$('provider').value=state.provider;showConversationProject(data.project.name);$('welcomeTitle').textContent='Work on '+data.project.name;const active=state.profiles.find(p=>p.id===state.profileId);$('profileButton').textContent=active?(active.role||active.name)+' | '+active.name:'Choose specialist';const profile=state.profiles.find(p=>p.id===state.profileId);models(data.session.model||profile?.model,data.session.effort||profile?.effort);for(const item of data.messages||[])queueMessage(item);setLocked();history();$('autoCheckpoint').checked=data.autoCheckpoint!==false;leadUi.status({working:data.working,leadWorking:data.leadWorking,canSteer:data.canSteer,text:data.status||'Ready'});leadUi.team();break;case 'message':queueMessage(data);break;case 'messages':for(const item of data)queueMessage(item);break;case 'messageHistory':receiveHistory(data);break;case 'history':state.history=data;history();break;case 'accepted':acceptSubmission(data);break;case 'cliStatus':renderCliStatus(data);break;case 'status':leadUi.status(data);break;case 'conversationGoal':conversationCommands.goal(data);break;case 'conversationCommandResult':conversationCommands.result(data);break;case 'checkpointResult':leadUi.checkpoint(data);break;case 'streamEvents':for(const event of data)receive(event);break;case 'leadProgress':leadUi.progress(data);break;case 'steerResult':state.steerPending=false;leadUi.renderState();if(!data.accepted){$('error').textContent=data.text;$('error').hidden=false;}else $('leadStateText').textContent=data.text;break;case 'configuration':models(data.model,data.effort);break;case 'inlineImage':inlineImages.set(data.target,data.preview);for(const button of $('messages').querySelectorAll('[data-image-reference="'+CSS.escape(data.target)+'"]'))showInlineImage(button,data.preview);break;case 'attachment':state.attachments.set(data.id,data);renderAttachments();break;case 'draft':$('prompt').value=data.text;$('draftNote').hidden=false;$('prompt').focus();break;case 'error':state.steerPending=false;leadUi.renderState();$('error').textContent=data.message;$('error').hidden=false;break;case 'activity':activity(data);break;case 'usage':renderUsage(data);break;case 'team':state.team=data;renderTeam();leadUi.team();break;case 'helper':renderHelper(data);break;case 'leadEvent':leadTerminal.event(data);break;case 'helperEvent':helperDock.event(data);break;case 'helperRead':helperDock.readError(data);break;case 'helperIdle':helperDock.idle(data);break;case 'helperViewClosed':helperDock.closeView(data);break;case 'helperAttention':helperDock.attention(data);break;case 'board':taskBoard.receive(data);break;case 'boardResult':taskBoard.result(data);break;case 'approval':if(!questionUi.add(data))approval(data);leadUi.approval(data);helperDock.approval(data);break;case 'questionAnswerFailed':questionUi.failed(data);break;case 'approvalResolved':questionUi.resolve(data.id);leadUi.resolved(data.id);helperDock.resolveApproval(data.id);document.querySelector(`[data-approval="${CSS.escape(data.id)}"]`)?.remove();break;case 'approvalsCleared':questionUi.resolve();leadUi.resolved();helperDock.resolveApproval();$('approvals').replaceChildren();break;case 'specialistChanged':showSwitchedSpecialist(data);break;case 'projectName':showConversationProject(data.name);$('welcomeTitle').textContent='Work on '+data.name;break;case 'showHistory':$('history').showModal();break;}}
window.chrome?.webview?.addEventListener('message',event=>{
    const {type,data}=event.data;
    if(type==='attachmentUploadResult'){
        const pending=attachmentUploadReplies.get(data.id);
        if(pending){
            attachmentUploadReplies.delete(data.id);
            clearTimeout(pending.timer);
            if(data.message)pending.reject(new Error(data.message));
            else pending.resolve();
        }
    }else receive(event.data);
});
document.querySelectorAll('[data-action]').forEach(button=>button.onclick=()=>button.dataset.action==='new'?newConversation():send(button.dataset.action));
document.querySelectorAll('[data-close]').forEach(button=>button.onclick=()=>$(button.dataset.close).close());
document.querySelectorAll('.suggestions button').forEach(button=>button.onclick=()=>{$('prompt').value=button.textContent;$('prompt').focus();});
$('send').onclick=submit;$('stop').onclick=()=>send('stop');conversationCommands.init();
$('prompt').onkeydown=event=>{if(conversationCommands.keydown(event))return;if(event.key==='Enter'&&!event.shiftKey&&!event.isComposing){event.preventDefault();submit();}};
$('profileButton').onclick=()=>{profileList();$('profiles').showModal();$('profileSearch').focus();};$('profileSearch').oninput=profileList;$('recommendedOnly').onchange=profileList;
$('provider').onchange=()=>models(null,null);$('model').onchange=()=>efforts($('effort').value);
function sendAttachmentStep(uploadId, action, fields={}){
    return new Promise((resolve,reject)=>{
        const timer=setTimeout(()=>{
            attachmentUploadReplies.delete(uploadId);
            reject(new Error('The file transfer timed out.'));
        },45000);
        attachmentUploadReplies.set(uploadId,{resolve,reject,timer});
        send('attachmentUpload',{uploadId,action,...fields});
    });
}
function upload(file){
    if(!window.chrome?.webview)return;
    pendingAttachmentUploads++;
    // Wait for each acknowledgement before reading another chunk, so large files do not gather in memory.
    attachmentUploadQueue=attachmentUploadQueue.then(async()=>{
        const uploadId=String(++attachmentUploadNumber);
        try{
            await sendAttachmentStep(uploadId,'begin',{name:file.name||'Pasted file',size:file.size});
            const chunkSize=512*1024;
            for(let offset=0;offset<file.size;offset+=chunkSize){
                const bytes=new Uint8Array(await file.slice(offset,offset+chunkSize).arrayBuffer());
                let binary='';
                for(let index=0;index<bytes.length;index+=32768)
                    binary+=String.fromCharCode(...bytes.subarray(index,index+32768));
                await sendAttachmentStep(uploadId,'append',{data:btoa(binary)});
            }
            await sendAttachmentStep(uploadId,'finish');
        }catch(error){
            send('attachmentUpload',{uploadId,action:'cancel'});
            receive({type:'error',data:{message:`Could not attach ${file.name||'the file'}. ${error.message}`}});
        }
    }).finally(()=>pendingAttachmentUploads--);
}
$('prompt').addEventListener('paste',event=>{
    const clipboard=event.clipboardData;
    let files=[...(clipboard?.files||[])];
    if(!files.length)files=[...(clipboard?.items||[])].map(item=>item.getAsFile()).filter(Boolean);
    if(files.length){
        if(!clipboard.getData('text/plain'))event.preventDefault();
        for(const file of files)upload(file);
    }
});
document.addEventListener('dragover',event=>{
    if(!event.dataTransfer?.types.includes('Files'))return;
    event.preventDefault();document.body.classList.add('dragging');
});
document.addEventListener('dragleave',event=>{if(!event.relatedTarget)document.body.classList.remove('dragging');});
document.addEventListener('drop',event=>{
    document.body.classList.remove('dragging');
    if(!event.dataTransfer?.files.length)return;
    event.preventDefault();
    for(const file of event.dataTransfer.files)upload(file);
});
function newConversation(profile){
    const chosen=profile===undefined?state.profiles.find(p=>p.id===state.profileId):profile;
    const provider=profile?.model
        ? (/^(claude-|sonnet$|opus$|haiku$)/i.test(profile.model)?'claude-code':'codex')
        : $('provider').value;
    send('new',{profileId:chosen?.id||null,provider,
        model:profile===undefined?$('model').value||null:chosen?.model||null,
        effort:profile===undefined?$('effort').value||null:chosen?.effort||null});
}
let latestUsageSummary = null;

function updateUsageCountdowns() {
    if (!latestUsageSummary) return;
    const now = Date.now();
    const { tokens, limits } = latestUsageSummary;
    const summary = [tokens, remainingLimitSummary(limits, now) ||
        (state.provider === 'codex' ? 'Account quota unavailable' : '')].filter(Boolean).join(' · ');
    if ($('usageTotal').textContent !== summary) $('usageTotal').textContent = summary;
    for (const reset of $('usageContent').querySelectorAll('[data-quota-reset]')) {
        const text = resetCountdown(Number(reset.dataset.quotaReset), now);
        if (reset.textContent !== text) reset.textContent = text;
    }
}

let latestUsageDetails=null;
function renderContextStatus(usage){
    const button=$('contextStatus'),label=$('contextStatusLabel'),meter=$('contextStatusMeter');
    const context=contextOccupancy(usage);
    const text=context?context.percent+'%':'—';
    if(label.textContent!==text)label.textContent=text;
    button.dataset.kind=context?(context.percent>=95?'critical':context.percent>=80?'high':'reported'):'unknown';
    meter.hidden=!context;
    if(context)meter.value=context.percent;
    button.title=context?'Last reported request total · '+context.tokens.toLocaleString()+' / '+context.capacity.toLocaleString()+' token capacity. Current context occupancy is unavailable. Click for Usage details.'
        :'Codex has not reported request size yet. Click for Usage details.';
}
function renderUsage(data){
    latestUsageDetails=data;
    helperDock.usage(data);
    const rows=data.threads||[];
    const root=rows.find(row=>row.id===data.rootThreadId);const number=value=>value===null||value===undefined?'unavailable':value.toLocaleString();
    const limits=data.accountLimits||[];
    const metrics=root?usageMetrics(root.usage):null;
    const total=metrics?.cumulative??null;
    renderContextStatus(metrics);
    latestUsageSummary = { tokens: total===null?'Tokens not reported yet':number(total)+' cumulative tokens', limits };
    updateUsageCountdowns();
    if($('usagePanel').open)renderUsageDetails(data);
}
function renderUsageDetails(data){
    $('usageContent').replaceChildren();
    const rows=data.threads||[],limits=data.accountLimits||[];
    const number=value=>value==null?'unavailable':value.toLocaleString();
    if(data.nativeLoading){const loading=document.createElement('p');loading.textContent='Reading native usage from local records…';$('usageContent').append(loading);}
    if(data.nativeError){const error=document.createElement('p');error.textContent='Native usage could not be read. Any earlier native results are from the previous scan.';$('usageContent').append(error);}
    if(data.native){
        const heading=document.createElement('strong');heading.textContent='Native response usage (last local scan)'+(data.native.project?' · '+data.native.project:'');$('usageContent').append(heading);
        if(!data.native.rootFound){const note=document.createElement('p');note.textContent='The native rollout for this conversation was not found.';$('usageContent').append(note);}
        for(const row of data.native.threads||[]){
            const el=document.createElement('div');el.className='usageRow';
            const title=document.createElement('strong');
            const kind=row.kind==='safety-review'?'Automatic safety review':row.kind==='subagent'?'Native subagent':row.kind==='conversation'?'Conversation':row.kind==='fork'?'Native fork':'Native descendant';
            title.textContent=[kind,row.name,row.model?row.model+' (latest reported)':'Model not reported',row.effort?'effort '+row.effort:'effort not reported',row.tier?'tier '+row.tier:'tier not reported'].filter(Boolean).join(' · ');el.append(title);
            const detail=document.createElement('span');
            const uncached=row.cached<=row.input?row.input-row.cached:null;
            detail.textContent='Responses '+number(row.responses)+(row.responses?' | Input '+number(row.input)+' (cached '+number(row.cached)+', uncached '+number(uncached)+') | Output '+number(row.output)+' (reasoning '+number(row.reasoning)+')':' | Token usage unavailable')+' | Excluded inherited '+number(row.inherited)+', duplicates '+number(row.duplicates)+', missing IDs '+number(row.missingIds)+', incomplete records '+number(row.invalidRecords);el.append(detail);$('usageContent').append(el);
            const live=rows.find(item=>item.id===row.id), cumulative=live?usageMetrics(live.usage).cumulative:null;
            if(cumulative!==null&&row.responses){const comparison=document.createElement('span');comparison.textContent='Live cumulative minus native response total: '+number(cumulative-row.input-row.output)+' tokens; inherited counters and incomplete records can make these views differ.';el.append(comparison);}
            for(const group of row.groups||[]){
                const part=document.createElement('span');part.textContent=[group.model||'Model not reported',group.effort?'effort '+group.effort:'effort not reported',group.tier?'tier '+group.tier:'tier not reported'].join(' · ')+' | Responses '+number(group.responses)+' | Input '+number(group.input)+' (cached '+number(group.cached)+', uncached '+number(group.input-group.cached)+') | Output '+number(group.output)+' (reasoning '+number(group.reasoning)+')';el.append(part);
            }
            if(row.assignment){
                const assignment=document.createElement('span');
                const task=row.assignment;
                const seconds=task.completed?(Date.parse(task.completed)-Date.parse(task.created))/1000:null;
                assignment.textContent='Task Board '+task.id+' · '+task.status+(seconds>=0&&seconds!==null?' · '+number(Math.round(seconds))+' s from creation to completion':'');
                el.append(assignment);
            }
            if(row.activity){
                const activity=row.activity;
                const summary=document.createElement('span');
                summary.textContent='Owned command events '+number(activity.NativeCommands)+' · Compactions '+number(activity.Compactions)+' · Approval markers '+number(activity.ApprovalMarkers)+' · Completed turns with duration '+number(activity.CompletedTurns)+' ('+number(Math.round(activity.CompletedTurnMs/1000))+' s) · Interrupted turns '+number(activity.InterruptedTurns);
                el.append(summary);
                if(row.kind==='conversation'||activity.ToolCalls){
                    const tools=document.createElement('span');
                    tools.textContent='Outer calls '+number(activity.ToolCalls)+' · Paired returns '+number(activity.ToolReturns)+' ('+number(activity.ReturnedBytes)+' UTF-8 bytes) · Repeated calls '+number(activity.RepeatedCalls)+' · Wait results unchanged '+number(activity.UnchangedWaits)+', running '+number(activity.ProgressWaits)+', completed '+number(activity.CompletedWaits)+', other '+number(activity.OtherWaits);
                    el.append(tools);
                }
                if(activity.Largest?.length){
                    const evidence=document.createElement('details'), label=document.createElement('summary');
                    label.textContent='Largest recorded tool returns';evidence.append(label);
                    for(const item of activity.Largest){
                        const location=document.createElement('span');
                        location.textContent=item.Tool+' · '+number(item.Bytes)+' bytes · '+item.Path+':'+item.Line;
                        evidence.append(location);
                    }
                    el.append(evidence);
                }
            }
        }
        const note=document.createElement('p');note.className='subtle';note.textContent='Native response records and live cumulative snapshots are alternative views; do not add them. Responses with usage records are a lower bound on requests. Activity depends on recorded events and ownership. A Task Board completion is a recorded status. Raw tokens are not an allowance estimate.'+(data.native.unreadable?' Unreadable files: '+number(data.native.unreadable)+'.':'');$('usageContent').append(note);
    }
    for(const row of rows){
        const metrics=usageMetrics(row.usage);const el=document.createElement('div');el.className='usageRow';
        const title=document.createElement('strong');title.textContent=['Live cumulative snapshot',row.name,row.model,row.effort].filter(Boolean).join(' · ');el.append(title);
        const context=contextOccupancy(metrics);
        const text=document.createElement('span');text.textContent='Cumulative '+number(metrics.cumulative)+' | Input '+number(metrics.input)+' (cached '+number(metrics.cached)+', uncached '+number(metrics.uncached)+') | Output '+number(metrics.output)+' (reasoning '+number(metrics.reasoning)+') | Last request '+number(metrics.last)+' (input '+number(metrics.lastInput)+') | '+(context?'Last request '+context.percent+'% of capacity':'Last request size not reported')+' · capacity '+number(metrics.capacity);el.append(text);
        $('usageContent').append(el);
    }
    if(limits.length){
        const heading=document.createElement('strong');heading.textContent='Account-reported limits';$('usageContent').append(heading);
        for(const snapshot of limits){
            const el=document.createElement('div');el.className='usageRow';const title=document.createElement('strong');
            title.textContent=[snapshot.limitName||snapshot.limitId||'Reported limit',snapshot.normalModelSlug].filter(Boolean).join(' · ');el.append(title);
            const detail = document.createElement('span');
            for (const [label, window] of [['Primary', snapshot.primary], ['Secondary', snapshot.secondary]]) {
                const metrics = limitWindow(window);
                if (!metrics) continue;
                if (detail.hasChildNodes()) detail.append(' | ');
                const period = limitPeriod(metrics.minutes) || 'period unavailable';
                detail.append(`${label} (${period}): ${metrics.used}% used, ${metrics.remaining}% left, `);
                const reset = document.createElement('time');
                reset.textContent = resetCountdown(metrics.reset);
                if (metrics.reset !== null) {
                    reset.dataset.quotaReset = metrics.reset;
                    reset.title = new Date(metrics.reset).toLocaleString();
                }
                detail.append(reset);
            }
            if (!detail.hasChildNodes()) detail.textContent = 'Window details unavailable';
            el.append(detail);
            $('usageContent').append(el);
        }
    }
    const readStatus={
        'not-read':'Account allowance has not been requested.',
        unavailable:'Codex returned no account allowance windows.',
        timeout:'The Codex account query timed out.',
        failed:'The Codex client could not read account allowance.'
    }[data.accountStatus];
    if(readStatus){
        const detail=document.createElement('p');
        detail.className='subtle';
        detail.textContent=readStatus+(limits.length?' Showing the last reported account windows.':'');
        $('usageContent').append(detail);
    }
    if(!data.native&&!data.nativeLoading&&!data.nativeError&&!rows.length&&!limits.length&&!readStatus)$('usageContent').textContent='Usage appears when the AI client reports it.';
    updateUsageCountdowns();
}
$('contextStatus').onclick=()=>{
    const usage=$('usagePanel');
    usage.open=true;
    usage.scrollIntoView({block:'nearest'});
    usage.querySelector('summary')?.focus({preventScroll:true});
};
$('usagePanel').addEventListener('toggle', event => {
    if (!event.currentTarget.open) return;
    if(latestUsageDetails)renderUsageDetails(latestUsageDetails);
    updateUsageCountdowns();
    send('refreshUsage');
});
// Refresh display time using the last native timestamps, without requesting quota on the timer.
setInterval(updateUsageCountdowns, 60000);
document.body.classList.add('leadIsEmpty');taskBoard.init();helperDock.init();leadTerminal.init();questionUi.init();leadUi.init();
send('ready');

// Keep toolbar choices local to the existing conversation WebView profile.
(function customizeToolbar(){
    const menu=document.querySelector('.headerMoreMenu'), more=document.querySelector('.headerMore');
    const items=[['tasks','Tasks',document.getElementById('tasksButton')],['team','Team',document.getElementById('teamButton')],['history','History',menu.querySelector('[data-action="history"]')],['new','New conversation',menu.querySelector('[data-action="new"]')],['terminal','PowerShell',menu.querySelector('[data-action="terminal"]')],['checkpoint','Save checkpoint',document.getElementById('saveCheckpoint')],['latest','Latest conversation output',menu.querySelector('#leadConversationLatest')]];
    const key='multiterminal.toolbar.pinned';const versionKey='multiterminal.toolbar.tasksTeamConfigured';let pins=[];
    try{const stored=JSON.parse(localStorage.getItem(key)||'[]');if(Array.isArray(stored))pins=stored.filter(id=>items.some(item=>item[0]===id));if(!localStorage.getItem(versionKey))pins=[...new Set([...pins,'tasks','team'])];}catch{pins=['tasks','team'];}
    const pinned=document.createElement('span');pinned.className='pinnedActions';more.before(pinned);
    const settings=document.createElement('details');settings.className='toolbarSettings';const heading=document.createElement('summary');heading.textContent='Customize toolbar';settings.append(heading);menu.append(settings);
    function render(){
        settings.querySelectorAll('label').forEach(label=>label.remove());
        for(const [id,label,original] of items){
            const selected=pins.includes(id);original.hidden=false;
            if(selected)pinned.append(original);else menu.insertBefore(original,settings);
            const row=document.createElement('label'),check=document.createElement('input');check.type='checkbox';check.checked=selected;check.onchange=()=>{pins=check.checked?[...pins,id]:pins.filter(value=>value!==id);try{localStorage.setItem(key,JSON.stringify(pins));localStorage.setItem(versionKey,'1');}catch{}render();};row.append(check,document.createTextNode(' '+label));settings.append(row);
        }
    }
    render();
})();
