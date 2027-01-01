'use strict';
const $=id=>document.getElementById(id);
const state={profiles:[],localProfiles:[],models:[],antigravity:null,chatgpt:null,messages:new Map(),attachments:new Map(),activities:new Map(),history:[],profileId:null,provider:'codex',working:false,locked:false,helper:null,helperMode:'chat',team:null};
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
let feedbackReasons={}, feedbackDraft=null;

// A thumb opens the form. The vote and checked reasons leave the WebView only on submit.
function openFeedbackDialog(id,vote){
    const dialog=$('feedbackDialog');
    if(dialog.open)return;
    feedbackDraft={id,vote};
    $('feedbackTitle').textContent=vote==='up'?'What went well?':'What went wrong?';
    const choices=feedbackReasons[vote]||[];
    $('feedbackReasons').replaceChildren(...choices.map(reason=>{
        const label=document.createElement('label'),checkbox=document.createElement('input');
        checkbox.type='checkbox';
        checkbox.value=reason;
        label.append(checkbox,document.createTextNode(reason));
        return label;
    }));
    dialog.showModal();
}

$('feedbackForm').onsubmit=event=>{
    event.preventDefault();
    const dialog=$('feedbackDialog');
    if(!dialog.open||!feedbackDraft)return;
    const {id,vote}=feedbackDraft;
    const entry=messageElements.get(id),message=state.messages.get(id);
    if(!entry?.feedback||entry.feedback.pending||!message?.canSendFeedback||message.submittedFeedback){
        dialog.close();
        return;
    }
    const reasons=Array.from($('feedbackReasons').querySelectorAll('input:checked'),choice=>choice.value);
    dialog.close();
    entry.feedback.pending=true;
    renderMessageFeedback(entry,message);
    send('rateMessage',{id,vote,reasons});
};

// A completed handoff can arrive after the message has already rendered.
function renderMessageFeedback(entry,message){
    if(!entry||message.role!=='assistant'||!message.canSendFeedback)return;
    if(!entry.feedback){
        const feedback=document.createElement('div');
        feedback.className='messageRating';
        feedback.setAttribute('role','group');
        feedback.setAttribute('aria-label','Send feedback to Codex');
        const status=document.createElement('span');
        status.setAttribute('role','status');
        for(const [vote,icon,label] of [['up','👍','Thumbs up'],['down','👎','Thumbs down']]){
            const button=document.createElement('button');
            button.type='button';
            button.dataset.vote=vote;
            button.textContent=icon;
            button.title=label+' · Send to Codex without logs';
            button.setAttribute('aria-label',label);
            button.onclick=()=>{
                const latest=state.messages.get(message.id);
                if(!latest||entry.feedback.pending||latest.submittedFeedback)return;
                openFeedbackDialog(message.id,vote);
            };
            feedback.append(button);
        }
        feedback.append(status);
        entry.content.parentElement.append(feedback);
        entry.feedback={feedback,status,pending:false};
    }
    const {feedback,status,pending}=entry.feedback;
    for(const button of feedback.querySelectorAll('button')){
        button.disabled=pending||!!message.submittedFeedback;
        button.setAttribute('aria-pressed',String(button.dataset.vote===message.submittedFeedback));
    }
    status.textContent=pending?'Sending…':message.submittedFeedback?'Feedback sent':'';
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
            author.textContent=message.role==='system'?'MultiTerminal':state.profiles.find(profile=>profile.id===state.profileId)?.name||
                (runtimes[state.provider]||state.provider);
            article.append(author);
        }
        const content=document.createElement('div'),attachments=document.createElement('div');
        content.className='markdown';
        article.append(content,attachments);
        $('messages').insertBefore(article,before);
        messageElements.set(message.id,entry={content,attachments});
    }
    renderMessageFeedback(entry,message);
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
        questionUi.renderSuggestions(false);
        $('welcome').hidden=true;
        document.body.classList.remove('leadIsEmpty');
        state.locked=true;
        setLocked();
        scrollDown();
    });
}
// Both mouse buttons open the native menu for the real reference, not href="#".
function openReferenceMenu(event,control){
    event.preventDefault();
    const target=control.dataset.openReference||control.dataset.imageReference;
    const imageReferences=control.closest('#messages')
        ? Array.from(new Set(Array.from($('messages').querySelectorAll('[data-open-reference],[data-image-reference]'),
            link=>link.dataset.openReference||link.dataset.imageReference)))
        : [];
    const bounds=control.getBoundingClientRect();
    const pointer=event.type==='contextmenu' || event.detail;
    const anchor={x:Math.round(pointer ? event.clientX : bounds.left),
        y:Math.round(pointer ? event.clientY : bounds.bottom)};
    send('openReference',{target,imageReferences,anchor});
}
document.addEventListener('click',event=>{
    const control=event.target.closest('[data-copy-code],[data-open-reference],[data-image-reference]');
    if(!control)return;
    if(control.hasAttribute('data-copy-code')){
        event.preventDefault();
        const text=control.closest('.markdownCode').querySelector('code').textContent;
        if(text)send('copy',{text});
    }else openReferenceMenu(event,control);
});
document.addEventListener('contextmenu',event=>{
    const control=event.target.closest('[data-open-reference],[data-image-reference]');
    if(control)openReferenceMenu(event,control);
});
function setLocked(){
    $('provider').disabled=state.locked;
    $('profileButton').disabled=false;
    $('profileButton').title='Choose the specialist for this tab';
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
const runtimes={local:'Local AI',codex:'Codex',chatgpt:'ChatGPT','claude-code':'Claude Code',antigravity:'Antigravity'};
function models(selected,effort){
    const provider=$('provider').value;
    const claude=/^(claude-|sonnet$|opus$|haiku$)/i.test(selected||'');
    if((provider==='codex'&&claude)||(provider==='claude-code'&&!claude))selected=null;
    state.provider=provider;
    helperDock.providerChanged();
    const antigravity=provider==='antigravity',chatgpt=provider==='chatgpt';
    const local=provider==='local';
    const localProfile=local&&state.localProfiles.find(profile=>profile.id===state.profileId);
    if(local){
        selected=localProfile?.model||selected||'q4';
        effort=localProfile?.effort||'low';
        $('profileButton').textContent=localProfile?.name||'Local reviewer | Qwen4';
    }
    $('localReview').hidden=local||!state.linkedCard;
    const choices=local?[{id:selected,displayName:localProfile?.name||'Qwen4 (advisory)'}]:provider==='codex'?state.models:antigravity?(state.antigravity?.models||[]):chatgpt?(state.chatgpt?.models||[]):[
        {id:'sonnet',displayName:'Sonnet'},{id:'opus',displayName:'Opus'},{id:'haiku',displayName:'Haiku'}
    ];
    const select=$('model');
    select.replaceChildren();
    const defaultModel=provider==='codex'?'Configured model':antigravity?(state.antigravity?'Antigravity default':'Connect to discover models'):chatgpt?(state.chatgpt?'ChatGPT default':'Connect to discover models'):'Claude default';
    if(!local)select.add(new Option(defaultModel,''));
    for(const model of choices){
        const label=model.displayName||model.id;
        if(model.id)select.add(new Option(antigravity&&model.vendor?model.vendor+' · '+label:label,model.id));
    }
    if(selected&&!choices.some(model=>model.id===selected)){
        const unavailable=antigravity&&state.antigravity?'Unavailable · ':'';
        select.add(new Option(unavailable+selected,selected));
    }
    select.value=selected||'';
    $('connectAntigravity').hidden=!antigravity||!!state.antigravity;
    $('connectChatGpt').hidden=!chatgpt||!!state.chatgpt;
    $('model').hidden=chatgpt&&!state.chatgpt;
    $('openLinkedRuntime').hidden=!['codex','chatgpt'].includes(provider);
    $('openLinkedRuntime').textContent=chatgpt?'Open linked Codex conversation':'Open linked ChatGPT conversation';
    $('provider').title=antigravity?'Antigravity · '+(state.antigravity?.account||'Personal Google Account'):'AI runtime';
    efforts(effort);
}
function efforts(selected){
    const select=$('effort');
    select.replaceChildren();
    select.add(new Option('Default strength',''));
    if(state.provider==='antigravity'){
        const choices=state.antigravity?.efforts||[];
        for(const entry of choices)select.add(new Option(entry.displayName||entry.id,entry.id));
        if(selected&&!choices.some(choice=>choice.id===selected))select.add(new Option(selected,selected));
        select.hidden=choices.length===0&&!selected;
    }else{
        const model=state.models.find(item=>item.id===$('model').value);
        const choices=model?.reasoningEfforts?.length?model.reasoningEfforts:['low','medium','high','xhigh','max','ultra'];
        for(const entry of choices){
            const value=typeof entry==='string'?entry:entry.reasoningEffort||entry.effort;
            const label={low:'Low',medium:'Medium',high:'High',xhigh:'Extra high',max:'Max',ultra:'Ultra'}[value]||value;
            if(value)select.add(new Option(label,value));
        }
        select.hidden=state.provider!=='codex';
    }
    select.value=selected||'';
}
function connectAntigravity(model=$('model').value,effort=$('effort').value){
    if(state.working)return;
    $('error').hidden=true;
    send('connectAntigravity',{provider:'antigravity',profileId:state.profileId,model,effort});
}
function connectChatGpt(model=$('model').value){
    if(state.working)return;
    $('error').hidden=true;
    send('connectChatGpt',{provider:'chatgpt',profileId:state.profileId,model});
}
function chooseProfile(profile){
    state.profileId=profile?.id||null;
    if(profile?.runtime)$('provider').value=profile.runtime;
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
    $('profileExplanation').textContent=state.locked?'Switch specialists between turns. A different runtime starts a new conversation here and saves this one in History.':'Choose a specialist for this tab.';
    const localProfiles=state.localProfiles.map(profile=>({...profile,runtime:'local',recommended:true,
        bio:profile.model==='auto'?'Selects a local profile for the scoped task. Verify the advisory answer.':'Use this local profile for scoped advisory work.',
        guide:{result:'Advisory answer and local job ID.',budget:'Up to eight recent messages within the local context limit.'}}));
    const all=[...(!state.locked&&!state.linkedCard?localProfiles:[]),{id:null,name:'General assistant',role:'Use project instructions',skills:[],interests:[],bio:'Work without an additional specialist profile.',recommended:true},...state.profiles];
    all.sort((a,b)=>Number(b.recommended||false)-Number(a.recommended||false)||(a.role||a.name).localeCompare(b.role||b.name));
    for(const profile of all){
        if(query&&!JSON.stringify(profile).toLowerCase().includes(query))continue;
        if(!query&&recommended&&$('recommendedOnly').checked&&!profile.recommended&&profile.id!==state.profileId)continue;
        const el=document.createElement('section');el.className='profileCard';
        const guide=profile.guide||{};
        el.innerHTML='<strong>'+esc(profile.role||profile.name)+'</strong><small>'+esc(profile.name)+(profile.recommended?' | Suggested for this project':'')+'</small><p><b>Use for:</b> '+esc(guide.useFor||profile.bio||'Project work')+'</p><p><b>Result:</b> '+esc(guide.result||'A scoped result with sources and checks.')+'</p><div class="profileBudget">'+esc(profile.model||'Client default')+' | '+esc(profile.effort||'Default effort')+'</div><small>'+esc(guide.budget||'Model preference')+'</small><details><summary>Skills and interests</summary><div class="tags">'+(profile.skills||[]).map(skill=>'<span>'+esc(skill)+'</span>').join('')+'</div><small>'+esc((profile.interests||[]).join(' | ')||'Project work')+'</small></details>';
        const use=document.createElement('button');use.className='primary';
        const otherRuntime=state.locked&&profile.runtime&&profile.runtime!==state.provider;
        use.textContent=state.locked?(profile.id===state.profileId?'Current specialist':otherRuntime?'Use '+profile.name+' in this tab':'Switch to '+profile.name):'Use '+profile.name;
        use.disabled=state.locked&&(state.working||profile.id===state.profileId);
        use.onclick=()=>{if(state.locked){send('switchSpecialist',{profileId:profile.id,draft:$('prompt').value});$('profiles').close();}else chooseProfile(profile);};
        if(profile.runtime){const runtime=document.createElement('small');runtime.textContent=runtimes[profile.runtime]||profile.runtime;el.append(runtime);}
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
function activity(data){leadTerminal.activity(data);state.activities.set(data.id,data);let el=document.querySelector(`[data-activity="${CSS.escape(data.id)}"]`);if(!el){el=document.createElement('div');el.className='activityRow';el.dataset.activity=data.id;$('activities').append(el);}el.replaceChildren();const status=document.createElement('span');status.textContent=data.status;el.append(status,document.createTextNode(data.title));if(data.kind==='antigravityToolCall'&&data.detail?.output){const details=document.createElement('details'),summary=document.createElement('summary'),output=document.createElement('pre');summary.textContent='Tool output';output.textContent=data.detail.output;details.append(summary,output);el.append(details);}$('activityCount').textContent=state.activities.size;}
// Both lead and worker approvals render tool details as text and offer only a one-time grant.
function createApprovalCard(data,answer,lockCard=false){
    const card=document.createElement('section');
    card.className='approval';
    const detail=document.createElement('pre');
    const native=data.kind==='session/request_permission';
    detail.textContent=native?(data.data.toolCall?.title||'Antigravity tool permission')+'\n'+JSON.stringify(data.data.toolCall?.rawInput||data.data.toolCall?.locations||{},null,2):data.data.command||data.data.reason||JSON.stringify(data.data,null,2);
    card.append(detail);
    for(const [decision,label] of [['accept','Allow once'],['decline','Decline']]){
        const button=document.createElement('button');button.textContent=label;
        if(decision==='accept'){
            button.className='primary';
            if(native&&!data.data.options?.some(option=>option.kind==='allow_once'))button.disabled=true;
        }
        button.onclick=()=>{
            if(lockCard){for(const choice of card.querySelectorAll('button'))choice.disabled=true;}
            else button.disabled=true;
            answer(decision);
        };
        card.append(button);
    }
    return card;
}
function approval(data){
    if($('approvals').querySelector(`[data-approval="${CSS.escape(data.id)}"]`))return;
    const card=createApprovalCard(data,decision=>send('approval',{id:data.id,decision}));
    card.dataset.approval=data.id;
    $('approvals').append(card);
    $('scroll').scrollTop=$('scroll').scrollHeight;
}
let dictationState='idle';
function renderDictation({state: next, message}){
    dictationState=next;
    const active=next==='listening'||next==='stopping';
    const button=$('dictationButton');
    button.disabled=next==='starting'||next==='stopping';
    button.setAttribute('aria-pressed',String(active));
    const label=active?'Stop microphone dictation':'Start microphone dictation';
    button.setAttribute('aria-label',label);
    button.title=label;
    const status=$('dictationStatus');
    status.textContent=next==='listening'?'Listening…':message||'';
    status.hidden=!status.textContent;
}

function appendDictation(text){
    if(dictationState!=='listening'&&dictationState!=='stopping')return;
    const prompt=$('prompt');
    const separator=prompt.value&&!/\s$/.test(prompt.value)?' ':'';
    prompt.setRangeText(separator+text,prompt.value.length,prompt.value.length,
        document.activeElement===prompt?'preserve':'end');
}

function conversationSelection(){
    return {provider:$('provider').value,profileId:state.profileId,model:$('model').value||null,effort:$('effort').value||null};
}
function submit(){
    if(dictationState!=='idle'){
        $('dictationStatus').textContent='Stop the microphone before sending your draft.';
        $('dictationStatus').hidden=false;
        return;
    }
    const text=$('prompt').value;
    if(conversationCommands.submit(text))return;
    if(questionUi.hasBlocking()){questionUi.open();return;}
    if(state.steerPending||(state.leadWorking&&!state.canSteer))return;
    if(pendingAttachmentUploads){receive({type:'error',data:{message:'Wait for the files to finish attaching, then send.'}});return;}
    if(!text.trim()&&!state.attachments.size)return;
    $('error').hidden=true;
    if(state.leadWorking){state.steerPending=true;leadUi.renderState();}
    send(state.leadWorking?'steer':'send',{text,attachments:[...state.attachments.keys()],...conversationSelection()});
}
function history(){const list=$('historyList');list.replaceChildren();for(const item of state.history){const button=document.createElement('button');button.className='profileCard';button.innerHTML='<strong>'+esc(item.title)+'</strong><small>'+esc(runtimes[item.provider]||item.provider)+' · '+esc(new Date(item.updatedUtc).toLocaleString())+'</small>';button.onclick=()=>{send('openHistory',{id:item.id});$('history').close();};list.append(button);}if(!list.children.length)list.textContent='Your saved conversations for this project will appear here.';}
function receive(message){const {type,data}=message;if(type==='composerDraft'){$('prompt').value=data.text||'';$('prompt').dispatchEvent(new Event('input'));return;}switch(type){
case 'workspaceWorkerReveal':helperDock.revealWorkspaceWorker(data);break;
case 'workspaceWorkerApprovals':helperDock.receiveWorkspaceApprovals(data);break;
case 'workspaceWorkerQuestionFailed':helperDock.workspaceQuestionFailed(data);break;
case 'bootstrap':state.linkedCard=!!data.session.taskId;state.profiles=data.profiles||[];state.localProfiles=data.localProfiles||[];state.models=data.models||[];state.history=data.history||[];state.profileId=data.session.profileId;state.provider=data.session.provider;state.locked=!!data.session.threadId||!!data.session.providerLocked;$('provider').value=state.provider;showConversationProject(data.project.name);$('welcomeTitle').textContent='Work on '+data.project.name;const active=state.profiles.find(p=>p.id===state.profileId);$('profileButton').textContent=active?(active.role||active.name)+' | '+active.name:'Choose specialist';const profile=state.profiles.find(p=>p.id===state.profileId);models(data.session.model||profile?.model,data.session.effort||profile?.effort);for(const item of data.messages||[])queueMessage(item);setLocked();history();$('autoCheckpoint').checked=data.autoCheckpoint!==false;leadUi.status({working:data.working,leadWorking:data.leadWorking,leadElapsedMs:data.leadElapsedMs,stopping:data.stopping,canSteer:data.canSteer,text:data.status||'Ready'});leadUi.team();break;case 'message':queueMessage(data);break;case 'messages':for(const item of data)queueMessage(item);break;case 'messageHistory':receiveHistory(data);break;case 'history':state.history=data;history();break;case 'accepted':acceptSubmission(data);break;case 'cliStatus':renderCliStatus(data);break;case 'dictationStatus':renderDictation(data);break;case 'dictationText':appendDictation(data.text);break;case 'status':leadUi.status(data);break;case 'conversationGoal':conversationCommands.goal(data);break;case 'conversationCommandResult':conversationCommands.result(data);break;case 'checkpointResult':leadUi.checkpoint(data);break;case 'streamEvents':for(const event of data)receive(event);break;case 'leadProgress':leadUi.progress(data);break;case 'steerResult':state.steerPending=false;leadUi.renderState();if(!data.accepted){$('error').textContent=data.text;$('error').hidden=false;}else $('leadStateText').textContent=data.text;break;case 'configuration':models(data.model,data.effort);break;case 'chatgptCatalog':{const selected=$('model').value;state.chatgpt=data;if(state.provider==='chatgpt')models(data.applied?data.model:selected||data.model,null);break;}case 'chatgptDisconnected':state.chatgpt=null;if(state.provider==='chatgpt')models(null,null);break;case 'antigravityConnected':state.locked=!!data.threadId;setLocked();break;case 'antigravityCatalog':{const selected=$('model').value,effort=$('effort').value;state.antigravity=data;conversationCommands.catalogChanged();if(state.provider==='antigravity')models(data.applied?data.model:selected||data.model,data.applied?data.effort:effort||data.effort);break;}case 'antigravityContext':renderAntigravityContext(data);break;case 'antigravityTaskUsage':antigravityTaskUsage=normalizeAntigravityTasks(data);if($('usagePanel').open)renderUsageDetails(latestUsageDetails||{});break;case 'antigravityQuota':antigravityQuota=normalizeAntigravityQuota(data);if($('usagePanel').open)renderUsageDetails(latestUsageDetails||{});break;case 'antigravityDisconnected':state.antigravity=null;if(state.provider==='antigravity')models($('model').value,$('effort').value);break;case 'inlineImage':inlineImages.set(data.target,data.preview);for(const button of $('messages').querySelectorAll('[data-image-reference="'+CSS.escape(data.target)+'"]'))showInlineImage(button,data.preview);break;case 'attachment':state.attachments.set(data.id,data);renderAttachments();break;case 'draft':$('prompt').value=data.text;$('draftNote').hidden=false;$('prompt').focus();break;case 'error':state.steerPending=false;leadUi.renderState();$('error').textContent=data.message;$('error').hidden=false;break;case 'activity':activity(data);break;case 'usage':renderUsage(data);break;case 'team':state.team=data;renderTeam();leadUi.team();break;case 'helper':renderHelper(data);break;case 'leadEvent':leadTerminal.event(data);break;case 'helperEvent':helperDock.event(data);break;case 'helperRead':helperDock.readError(data);break;case 'helperIdle':helperDock.idle(data);break;case 'helperViewClosed':helperDock.closeView(data);break;case 'helperAttention':helperDock.attention(data);break;case 'board':taskBoard.receive(data);break;case 'boardResult':taskBoard.result(data);break;case 'approval':if(!questionUi.add(data))approval(data);leadUi.approval(data);helperDock.approval(data);break;case 'questionAnswerFailed':questionUi.failed(data);break;case 'approvalResolved':questionUi.resolve(data.id);leadUi.resolved(data.id);helperDock.resolveApproval(data.id);document.querySelector(`[data-approval="${CSS.escape(data.id)}"]`)?.remove();break;case 'approvalsCleared':questionUi.resolve();leadUi.resolved();helperDock.resolveApproval();$('approvals').replaceChildren();break;case 'specialistChanged':showSwitchedSpecialist(data);break;case 'projectName':showConversationProject(data.name);$('welcomeTitle').textContent='Work on '+data.name;break;case 'showHistory':$('history').showModal();break;}}
window.chrome?.webview?.addEventListener('message',event=>{
    const {type,data}=event.data;
    if(type==='bootstrap')feedbackReasons=data.feedbackReasons||{};
    if(type==='messageFeedback'){
        const message=state.messages.get(data.id);
        if(!message)return;
        Object.assign(message,data);
        const entry=messageElements.get(data.id);
        if(entry?.feedback&&Object.hasOwn(data,'submittedFeedback'))entry.feedback.pending=false;
        renderMessageFeedback(entry,message);
    }else if(type==='attachmentUploadResult'){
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
$('dictationButton').onclick=()=>{
    const stop=dictationState==='listening';
    renderDictation(stop?{state:'stopping',message:'Finishing dictation…'}:{state:'starting',message:'Starting microphone…'});
    send(stop?'dictationStop':'dictationStart');
};
$('send').onclick=submit;$('stop').onclick=()=>send('stop');conversationCommands.init();
const promptResize=$('promptResize');
const prompt=$('prompt');
let promptDrag=null;

// The composer sits below the conversation, so dragging its top edge up grows it.
function resizePrompt(height){
    const paneHeight=$('leadPane').clientHeight;
    const max=Math.floor(Math.max(44,paneHeight*.55));
    prompt.style.height=Math.max(44,Math.min(max,height))+'px';
}
promptResize.addEventListener('pointerdown',event=>{
    if(!event.isPrimary||event.button!==0)return;
    promptDrag={y:event.clientY,height:prompt.offsetHeight};
    promptResize.setPointerCapture(event.pointerId);
});
promptResize.addEventListener('pointermove',event=>{
    if(promptDrag&&promptResize.hasPointerCapture(event.pointerId))
        resizePrompt(promptDrag.height+promptDrag.y-event.clientY);
});
promptResize.addEventListener('lostpointercapture',()=>{promptDrag=null;});
promptResize.addEventListener('keydown',event=>{
    if(event.key!=='ArrowUp'&&event.key!=='ArrowDown')return;
    event.preventDefault();
    resizePrompt(prompt.offsetHeight+(event.key==='ArrowUp'?24:-24));
});
promptResize.addEventListener('dblclick',()=>{prompt.style.removeProperty('height');});

prompt.onkeydown=event=>{
    // Let native editing keys repeat. Holding Enter should only submit once.
    if(event.repeat&&event.key==='Enter'&&!event.shiftKey&&!event.isComposing){
        event.preventDefault();
        return;
    }
    if(conversationCommands.keydown(event))return;
    if(event.key==='Enter'&&!event.shiftKey&&!event.isComposing){
        event.preventDefault();
        submit();
    }
};
$('profileButton').onclick=()=>{profileList();$('profiles').showModal();$('profileSearch').focus();};$('profileSearch').oninput=profileList;$('recommendedOnly').onchange=profileList;
$('provider').onchange=()=>{
    $('error').hidden=true;
    if(['chatgpt','local'].includes($('provider').value)||state.provider==='local'){
        state.profileId=null;
        $('profileButton').textContent='General assistant';
    }
    models(null,null);
};
$('connectAntigravity').onclick=()=>connectAntigravity();
$('connectChatGpt').onclick=()=>connectChatGpt();
$('localReview').onclick=()=>send('openLinkedRuntime',{provider:'local'});
$('openLinkedRuntime').onclick=()=>send('openLinkedRuntime',{provider:state.provider==='chatgpt'?'codex':'chatgpt'});
$('model').onchange=()=>{
    if(state.provider==='antigravity'&&state.antigravity)connectAntigravity($('model').value,'');
    else if(state.provider==='chatgpt'&&state.chatgpt)connectChatGpt($('model').value);
    else efforts($('effort').value);
};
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
const taskDragFormat='application/x-multiterminal-task';
document.addEventListener('dragover',event=>{
    if(event.dataTransfer?.types.includes(taskDragFormat)){
        event.preventDefault();
        event.dataTransfer.dropEffect='copy';
        return;
    }
    if(!event.dataTransfer?.types.includes('Files'))return;
    event.preventDefault();document.body.classList.add('dragging');
});
document.addEventListener('dragleave',event=>{if(!event.relatedTarget)document.body.classList.remove('dragging');});
document.addEventListener('drop',event=>{
    document.body.classList.remove('dragging');
    const data=event.dataTransfer;
    if(data?.types.includes(taskDragFormat)){
        event.preventDefault();
        send('taskDrop',{payload:data.getData(taskDragFormat)});
        return;
    }
    if(!event.dataTransfer?.files.length)return;
    event.preventDefault();
    for(const file of event.dataTransfer.files)upload(file);
});
function newConversation(profile){
    if(profile===undefined){send('new');return;}
    const provider=profile?.runtime||$('provider').value;
    send('new',{profileId:profile?.id||null,provider,model:profile?.model||null,effort:profile?.effort||null});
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

let latestUsageDetails=null,antigravityContext=null,antigravityQuota=null,antigravityTaskUsage=[];
// These records use the host's default PascalCase serializer; the envelope uses camelCase.
function normalizeAntigravityQuota(data){
    const snapshot=data?.snapshot;
    return {...data,snapshot:snapshot?{observedAt:snapshot.ObservedAt,groups:(snapshot.Groups||[]).map(group=>({
        name:group.Name,description:group.Description,buckets:(group.Buckets||[]).map(bucket=>({
            name:bucket.Name,window:bucket.Window,remainingFraction:bucket.RemainingFraction,resetTime:bucket.ResetTime
        }))
    }))}:null};
}
function normalizeAntigravityTasks(data){
    return Array.isArray(data)?data.map(sample=>({taskId:sample.TaskId,model:sample.Model,effort:sample.Effort,
        stopReason:sample.StopReason,elapsedSeconds:sample.ElapsedSeconds,boardCompleted:sample.BoardCompleted,
        poolChanges:(sample.PoolChanges||[]).map(pool=>({group:pool.Group,window:pool.Window,percentagePoints:pool.PercentagePoints}))})):[];
}
function renderAntigravityContext(data){
    antigravityContext=data;
    const button=$('contextStatus'),label=$('contextStatusLabel'),meter=$('contextStatusMeter');
    const percent=data?Math.min(100,Math.round(100*data.tokens/data.capacity)):null;
    label.textContent=percent===null?'—':percent+'%';
    button.dataset.kind=percent===null?'unknown':percent>=95?'critical':percent>=80?'high':'reported';
    meter.hidden=percent===null;
    if(percent!==null)meter.value=percent;
    button.title=data?'Antigravity context: '+data.tokens.toLocaleString()+' / '+data.capacity.toLocaleString()+' tokens.':'Antigravity has not reported context usage yet.';
    latestUsageSummary={tokens:data?data.tokens.toLocaleString()+' context tokens':'Context usage not reported',limits:[]};
    updateUsageCountdowns();
    if($('usagePanel').open)renderUsageDetails({});
}
function renderContextStatus(usage){
    const button=$('contextStatus'),label=$('contextStatusLabel'),meter=$('contextStatusMeter');
    const context=contextOccupancy(usage);
    const nearLimit=context&&context.percent>=80;
    const text=context?context.percent+'%'+(nearLimit?' (High)':''):'—';
    if(label.textContent!==text)label.textContent=text;
    button.dataset.kind=context?(context.percent>=95?'critical':context.percent>=80?'high':'reported'):'unknown';
    meter.hidden=!context;
    if(context)meter.value=context.percent;
    button.title=context?'Last reported request total · '+context.tokens.toLocaleString()+' / '+context.capacity.toLocaleString()+' token capacity. Current context occupancy is unavailable.'+(nearLimit?' Save a compact verified checkpoint at the next work boundary.':'')+' Click for Usage details.'
        :'Codex has not reported request size yet. Click for Usage details.';
}
function renderUsage(data){
    latestUsageDetails=data;
    helperDock.usage(data);
    if(state.provider==='antigravity'){renderAntigravityContext(antigravityContext);return;}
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
    $('usageGeneralNote').hidden=state.provider==='antigravity';
    if(state.provider==='antigravity'){
        const context=document.createElement('p');
        context.textContent=antigravityContext?'Conversation context: '+antigravityContext.tokens.toLocaleString()+' / '+antigravityContext.capacity.toLocaleString()+' tokens.':'Conversation context not reported yet.';
        $('usageContent').append(context);
        const heading=document.createElement('strong');heading.textContent='Antigravity account model-group allowances';$('usageContent').append(heading);
        const snapshot=antigravityQuota?.snapshot;
        const status=document.createElement('p');
        status.textContent=antigravityQuota?.loading?'Refreshing account allowance…':antigravityQuota?.error?'Account allowance unavailable; refresh failed.':snapshot?'Account allowance loaded.':'Account allowance has not been loaded.';
        if(snapshot)status.textContent+=' Observed '+new Date(snapshot.observedAt).toLocaleString()+(antigravityQuota?.loading||antigravityQuota?.error?' (previous result).':'.');
        $('usageContent').append(status);
        const retry=document.createElement('button');retry.type='button';retry.textContent='Refresh account allowance';retry.disabled=!!antigravityQuota?.loading;retry.onclick=()=>send('refreshUsage');$('usageContent').append(retry);
        if(snapshot){
            for(const group of snapshot.groups){
                const row=document.createElement('div');row.className='usageRow';
                const heading=document.createElement('strong');heading.textContent=group.name;row.append(heading);
                if(group.description){const detail=document.createElement('div');detail.textContent=group.description;row.append(detail);}
                for(const bucket of group.buckets){
                    const detail=document.createElement('div');
                    const reset=bucket.resetTime?new Date(bucket.resetTime):null;
                    detail.textContent=(bucket.name||bucket.window||'Allowance')+': '+(bucket.remainingFraction*100).toFixed(2)+'% remaining'+(reset?' · '+(reset.getTime()<=Date.now()?'reset time passed; refresh needed':'resets '+reset.toLocaleString()):'');
                    row.append(detail);
                }
                $('usageContent').append(row);
            }
            const note=document.createElement('p');note.className='subtle';note.textContent='Models in each group share these pools. Changes can include other activity and cannot be attributed to a particular model or task.';$('usageContent').append(note);
        }
        for(const sample of antigravityTaskUsage.slice(-20).reverse()){
            const row=document.createElement('div');row.className='usageRow';
            const heading=document.createElement('strong');heading.textContent=[sample.model||'Model unavailable',sample.effort,sample.boardCompleted?'Board task completed':sample.stopReason].filter(Boolean).join(' · ');row.append(heading);
            const duration=document.createElement('div');duration.textContent='Task '+sample.taskId+' · '+Math.round(sample.elapsedSeconds)+' s';row.append(duration);
            for(const pool of sample.poolChanges||[]){
                const change=document.createElement('div');change.textContent=pool.group+' '+pool.window+' shared pool decreased '+pool.percentagePoints.toFixed(2)+' percentage points during this turn';row.append(change);
            }
            $('usageContent').append(row);
        }
        return;
    }
    if(data.claude?.length){
        for(const observation of data.claude){
            const row=document.createElement('div');row.className='usageRow';
            const title=document.createElement('strong');title.textContent=(observation.taskId?'Task '+observation.taskId:'Claude Code conversation')+' | '+Math.round(observation.elapsedMs/1000)+' s';row.append(title);
            if(observation.status==='available'){
                for(const [model,usage] of Object.entries(observation.models||{})){
                    const detail=document.createElement('span');
                    detail.textContent=model+' | Input '+usage.uncachedInput+' | Cache read '+usage.cacheReadInput+' | Cache creation '+usage.cacheCreationInput+' | Output '+usage.output;row.append(detail);
                }
            }else{
                const detail=document.createElement('span');detail.textContent='Token usage unavailable ('+observation.status+')';row.append(detail);
            }
            if(observation.isError){const detail=document.createElement('span');detail.textContent='Provider reported an error';row.append(detail);}
            $('usageContent').append(row);
        }
        const note=document.createElement('p');note.className='subtle';note.textContent='Claude Code reported these per-model counters. Billing, reasoning tokens and tool timing are unavailable here.';$('usageContent').append(note);
        return;
    }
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
    renderUsageDetails(latestUsageDetails||{});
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
