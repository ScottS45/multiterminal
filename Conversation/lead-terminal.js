'use strict';
const leadTerminal=(()=>{
    const entries=new Map(),nodes=new Map(),painted=new Map();
    let order=[],first=0,last=0,following=true,mode='conversation',ratio=.5,repaint=0;
    const windowSize=120,pageSize=40,edge=72;
    const placeholder='Commands, output and agent responses appear here when work starts. Use the message box below to direct the lead.';
    const formatMessage=data=>'['+(data.role==='user'?'You':'Lead')+']\n'+data.text;
    const format=entry=>typeof entry==='string'?entry:formatMessage(entry);

    function paintWindow(start,end,anchor){
        const output=$('leadTerminalOutput'),text=$('leadTerminalText');
        const offset=anchor?.getBoundingClientRect().top??0;
        const visible=new Set(order.slice(start,end));
        for(const [key,node] of nodes){
            if(visible.has(key))continue;
            node.remove();nodes.delete(key);painted.delete(key);
        }
        if(!visible.size){text.textContent=placeholder;first=last=0;return;}
        if(!text.firstElementChild)text.textContent='';
        let cursor=text.firstChild;
        for(let i=start;i<end;i++){
            const key=order[i],entry=entries.get(key);
            let node=nodes.get(key);
            if(!node){node=document.createElement('span');nodes.set(key,node);}
            if(painted.get(key)!==entry){node.textContent=format(entry);painted.set(key,entry);}
            if(node!==cursor)text.insertBefore(node,cursor);
            cursor=node.nextSibling;
        }
        first=start;last=end;
        if(anchor?.isConnected)output.scrollTop+=anchor.getBoundingClientRect().top-offset;
    }

    function visibleAnchor(){
        const top=$('leadTerminalOutput').getBoundingClientRect().top;
        return Array.from($('leadTerminalText').children).find(node=>node.getBoundingClientRect().bottom>top);
    }

    function render(){
        if(mode==='conversation')return;
        const output=$('leadTerminalOutput');
        if(following||first===last){
            paintWindow(Math.max(0,order.length-windowSize),order.length);
            if(following)output.scrollTop=output.scrollHeight;
        }else paintWindow(first,last,visibleAnchor());
    }

    // Page at the scrolling edges while keeping the previously visible output in place.
    function pageHistory(){
        if(following||mode==='conversation'||first===last)return;
        const output=$('leadTerminalOutput'),anchor=visibleAnchor();
        if(output.scrollTop<=edge){
            if(first>0){
                const start=Math.max(0,first-pageSize);
                paintWindow(start,Math.min(last,start+windowSize),anchor);
            }else requestOlderMessages();
        }else if(last<order.length&&output.scrollHeight-output.scrollTop-output.clientHeight<=edge){
            const end=Math.min(order.length,last+pageSize);
            paintWindow(Math.max(first,end-windowSize),end,anchor);
        }
    }
    // Command output is retained in conversation-only mode and painted on demand.
    function scheduleRender(){
        if(mode==='conversation'||repaint)return;
        repaint=requestAnimationFrame(()=>{repaint=0;if(mode!=='conversation')render();});
    }
    function prependMessages(messages){
        const older=[];
        for(const data of messages){
            const key='message:'+data.id;
            if(!entries.has(key))older.push(key);
            entries.set(key,data);
        }
        order=older.concat(order);
        first+=older.length;last+=older.length;
        const output=$('leadTerminalOutput');
        if(!following&&mode!=='conversation'&&output.scrollTop<=edge){pageHistory();return;}
        scheduleRender();
    }
    function store(key,value){
        if(!entries.has(key))order.push(key);
        entries.set(key,value);
        if(following||nodes.has(key))scheduleRender();
    }
    function message(data){store('message:'+data.id,data);}
    function activity(data){
        const item=data.detail;let text='['+data.kind+'] '+(data.status||'')+'\n';
        if(item){if(item.command)text+='$ '+item.command+'\n';text+=item.aggregatedOutput||item.text||JSON.stringify(item,null,2);if(item.exitCode!=null)text+='\nExit: '+item.exitCode;}
        else text+=data.title||'';
        store('item:'+data.id,text);
    }
    function event(frame){const data=frame.data||{},key='item:'+data.itemId;store(key,(entries.get(key)||'[commandExecution]\n')+(data.delta||''));}
    function setMode(value){
        mode=value;$('leadTerminal').hidden=mode==='conversation';$('scroll').hidden=mode==='terminal';$('leadSplitSeparator').hidden=mode!=='both';
        $('leadConversationTab').setAttribute('aria-pressed',String(mode==='conversation'));$('leadTerminalTab').setAttribute('aria-pressed',String(mode==='terminal'));
        $('leadBothTab').setAttribute('aria-pressed',String(mode==='both'));document.body.classList.toggle('leadDual',mode==='both');
        document.body.classList.toggle('leadTerminalMode',mode==='terminal');render();
        try{localStorage.setItem('multiterminal.leadView',JSON.stringify({mode,ratio}));}catch{}
    }
    function init(){
        $('leadConversationTab').onclick=()=>setMode('conversation');$('leadTerminalTab').onclick=()=>setMode('terminal');
        $('leadBothTab').onclick=()=>setMode('both');
        $('leadFollow').onclick=()=>{following=!following;$('leadFollow').textContent=following?'Follow on':'Follow off';render();};
        $('leadLatest').onclick=()=>{following=true;$('leadFollow').textContent='Follow on';render();};
        $('leadCopy').onclick=()=>send('copy',{text:order.map(key=>format(entries.get(key))).join('\n\n')||placeholder});
        const output=$('leadTerminalOutput');
        const pause=()=>{if(output.scrollHeight-output.scrollTop-output.clientHeight>60){following=false;$('leadFollow').textContent='Follow off';}pageHistory();};
        output.addEventListener('scroll',pageHistory,{passive:true});
        output.addEventListener('wheel',()=>setTimeout(pause,100),{passive:true});output.addEventListener('keydown',()=>setTimeout(pause,0));
        output.addEventListener('pointerup',()=>setTimeout(pause,0));
        new ResizeObserver(()=>{if(following)output.scrollTop=output.scrollHeight;}).observe(output);
        const divider=$('leadSplitSeparator');let dragging=false;
        const size=()=>document.documentElement.style.setProperty('--lead-chat-width',Math.round(ratio*100)+'%');
        divider.onpointerdown=event=>{if(event.button===0){dragging=true;divider.setPointerCapture(event.pointerId);}};
        divider.onpointermove=event=>{if(dragging){const rect=$('leadPanes').getBoundingClientRect();ratio=Math.max(.25,Math.min(.75,(matchMedia('(max-width:750px)').matches?(event.clientY-rect.top)/rect.height:(event.clientX-rect.left)/rect.width)));size();}};
        const finish=()=>{dragging=false;setMode(mode);};divider.onpointerup=finish;divider.onlostpointercapture=finish;
        divider.onkeydown=event=>{if(['ArrowLeft','ArrowRight','ArrowUp','ArrowDown'].includes(event.key)){event.preventDefault();ratio=Math.max(.25,Math.min(.75,ratio+((event.key==='ArrowRight'||event.key==='ArrowDown')?.05:-.05)));size();setMode(mode);}};
        try{const saved=JSON.parse(localStorage.getItem('multiterminal.leadView')||'null');if(Number.isFinite(saved?.ratio))ratio=Math.max(.25,Math.min(.75,saved.ratio));if(['both','terminal','conversation'].includes(saved?.mode))mode=saved.mode;}catch{}
        size();setMode(mode);
    }
    return {init,prependMessages,message,activity,event,setMode,ensureConversation:()=>{if(mode==='terminal')setMode('both');}};
})();
