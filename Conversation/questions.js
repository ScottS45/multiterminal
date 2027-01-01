'use strict';

const questionUi=(()=>{
    const kind='item/tool/requestUserInput', requests=new Map();
    const view=new URLSearchParams(location.search);
    const canAnswer=!view.has('helper')&&!view.has('board');
    let selectedId=null;
    let suggestedList=null;
    let suggestionDraft=null;

    function node(tag,text,className){
        const element=document.createElement(tag);
        if(text)element.textContent=text;
        if(className)element.className=className;
        return element;
    }

    function makeField(question,index,prefix="question"){
        const field=node('fieldset'),legend=node('legend',question.question||question.header||'Question');
        field.append(legend);
        const options=Array.isArray(question.options)?question.options:[];
        const custom=node('input');
        custom.type=question.isSecret?'password':'text';
        custom.autocomplete='off';
        custom.required=true;
        custom.setAttribute('aria-label',question.question||question.header||'Answer');
        if(!options.length){
            field.append(custom);
            return {field,value:()=>custom.value};
        }

        function radio(label,description,isCustom=false){
            const choice=node('label',null,'questionOption'),input=node('input'),text=node('span');
            input.type='radio';input.name=prefix+'-'+index;input.value=label;input.required=true;
            if(isCustom)input.dataset.custom='true';
            text.append(node('strong',label));
            if(description)text.append(node('small',description));
            choice.append(input,text);field.append(choice);
        }
        for(const option of options)radio(option.label,option.description);
        if(question.isOther){
            radio('Write my own answer',null,true);
            custom.hidden=true;custom.disabled=true;
            field.append(custom);
            field.addEventListener('change',()=>{
                const writing=field.querySelector('input[type=radio]:checked')?.dataset.custom==='true';
                custom.hidden=!writing;custom.disabled=!writing;
                if(writing)custom.focus();
            });
        }
        return {field,value:()=>{
            const chosen=field.querySelector('input[type=radio]:checked');
            return chosen?.dataset.custom==='true'?custom.value:chosen?.value||'';
        }};
    }

    function buildRequest(data){
        const form=node('form'),fields=node('div',null,'questionFields'),answers=new Map();
        for(const [index,question] of (data.data.questions||[]).entries()){
            const entry=makeField(question,index,'question-'+data.id);
            answers.set(question.id,entry.value);fields.append(entry.field);
        }
        const error=node('p',null,'questionError');error.setAttribute('role','alert');
        const actions=node('div',null,'questionActions');
        const submit=node('button','Send answers','primary');
        submit.type='submit';submit.disabled=!answers.size;
        actions.append(submit);form.append(fields,error,actions);
        if(!answers.size)error.textContent='Codex did not include a question to answer.';
        form.onsubmit=event=>{
            event.preventDefault();
            if(submit.disabled)return;
            const payload=Object.create(null);
            for(const [id,read] of answers){
                const answer=read();
                if(!answer.trim()){error.textContent='Answer each question before sending.';return;}
                payload[id]={answers:[answer]};
            }
            error.textContent='';submit.disabled=true;submit.textContent='Sending…';
            for(const field of fields.children)field.disabled=true;
            entry.submitted=payload;
            send('answerQuestion',{id:data.id,answers:payload});
        };
        const card=node('article',null,'message assistant inlineQuestion');
        const heading=node('div','Codex has a question','author');
        card.append(heading,form);
        const entry={data:data.data,form,fields,error,submit,card,submitted:null};
        return entry;
    }

    function render(){
        const ids=[...requests.keys()],badge=$('questionsButton');
        badge.hidden=!canAnswer||ids.length===0;
        badge.textContent=ids.length?'Questions ('+ids.length+')':'Questions';
        if(!requests.has(selectedId))selectedId=ids[0]??null;
    }

    function open(){
        if(!canAnswer||!requests.size)return false;
        const entry=requests.get(selectedId)||requests.values().next().value;
        leadTerminal.ensureConversation();
        entry.card.scrollIntoView({block:'nearest'});
        entry.card.querySelector('input:not([hidden]):not([disabled]),button:not([disabled])')?.focus();
        return true;
    }

    function add(data){
        if(data.kind!==kind)return false;
        if(canAnswer&&!requests.has(data.id)){
            const entry=buildRequest(data);
            const helper=(state.team?.helpers||[]).find(item=>item.id===entry.data.threadId);
            if(helper?.name)entry.card.querySelector('.author').textContent=helper.name+' has a question';
            requests.set(data.id,entry);
            render();
            requestAnimationFrame(()=>{
                if(!requests.has(data.id))return;
                $('messages').append(entry.card);
                $('welcome').hidden=true;
                document.body.classList.remove('leadIsEmpty');
                scrollDown();
            });
        }
        return true;
    }

    function resolve(id){
        const resolved=id?[requests.get(id)].filter(Boolean):[...requests.values()];
        for(const entry of resolved){
            const summary=node('div',null,'questionResolution');
            for(const question of entry.data.questions||[]){
                summary.append(node('p',question.question||question.header||'Question'));
                if(entry.submitted){
                    const answer=question.isSecret?'Answer submitted':entry.submitted[question.id]?.answers?.[0]||'';
                    summary.append(node('strong',answer));
                }
            }
            summary.append(node('p',entry.submitted?'Answers sent':'Question closed'));
            entry.form.replaceWith(summary);
        }
        if(id)requests.delete(id);else requests.clear();
        render();
    }

    function failed(data){
        const entry=requests.get(data.id);
        if(!entry)return;
        entry.submitted=null;
        entry.error.textContent=data.message||'The answers could not be sent.';
        entry.submit.disabled=false;entry.submit.textContent='Send answers';
        for(const field of entry.fields.children)field.disabled=false;
    }

    function useSuggestion(answer){
        const prompt=$('prompt');
        // Switching choices replaces the generated part of an unedited draft.
        const prefix=suggestionDraft?.text===prompt.value?suggestionDraft.prefix:prompt.value;
        const separator=prefix.trim()&&!prefix.endsWith('\n')?'\n':'';
        const text=prefix+separator+answer;
        suggestionDraft={prefix,text};
        prompt.value=text;
        prompt.dispatchEvent(new Event('input',{bubbles:true}));
        prompt.focus();
        prompt.setSelectionRange(text.length,text.length);
    }

    // Plain-text questions have no native request ID. Offer replies only on the latest
    // settled Codex message, with a question immediately before a short, flat list.
    function renderSuggestions(messagesPending){
        if(!canAnswer||messagesPending)return;
        const content=$('messages').lastElementChild?.querySelector('.assistant > .markdown');
        const list=state.provider==='codex'&&!state.leadWorking&&!requests.size?content?.lastElementChild:null;
        if(list===suggestedList)return;
        if(suggestedList){
            for(const button of suggestedList.querySelectorAll('.suggestedAnswer'))
                button.replaceWith(...button.childNodes);
            suggestedList=null;
            suggestionDraft=null;
        }
        if(!list?.matches('ul,ol')||!list.previousElementSibling?.matches('p')||
            !list.previousElementSibling.textContent.trimEnd().endsWith('?'))return;

        const options=Array.from(list.children,item=>item.firstElementChild);
        if(options.length<2||options.length>6||options.some(option=>!option?.matches('p:only-child')||
            !option.textContent.trim()||option.textContent.trim().length>240||
            option.querySelector('a,button,img,br')))return;

        suggestedList=list;
        for(const option of options){
            const answer=option.textContent.trim();
            const button=node('button',null,'suggestedAnswer');
            button.type='button';
            button.title='Use this answer in your reply';
            button.append(...option.childNodes);
            button.onclick=()=>useSuggestion(answer);
            option.append(button);
        }
    }

    function init(){
        $('questionsButton').onclick=open;
    }

    return {init,add,resolve,failed,open,renderSuggestions,makeField,hasBlocking:()=>[...requests.values()].some(entry=>entry.data.isBlocking!==false)};
})();
