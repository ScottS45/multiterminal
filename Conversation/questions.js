'use strict';

const questionUi=(()=>{
    const kind='item/tool/requestUserInput', requests=new Map();
    const view=new URLSearchParams(location.search);
    const canAnswer=!view.has('helper')&&!view.has('board');
    let selectedId=null;

    function node(tag,text,className){
        const element=document.createElement(tag);
        if(text)element.textContent=text;
        if(className)element.className=className;
        return element;
    }

    function makeField(question,index){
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
            input.type='radio';input.name='question-'+index;input.value=label;input.required=true;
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
            const entry=makeField(question,index);
            answers.set(question.id,entry.value);fields.append(entry.field);
        }
        const error=node('p',null,'questionError');error.setAttribute('role','alert');
        const actions=node('div',null,'questionActions');
        const later=node('button','Later'),submit=node('button','Send answers','primary');
        later.type='button';later.onclick=()=>$('questionDialog').close();
        submit.type='submit';submit.disabled=!answers.size;
        actions.append(later,submit);form.append(fields,error,actions);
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
            send('answerQuestion',{id:data.id,answers:payload});
        };
        return {data:data.data,form,fields,error,submit};
    }

    function render(){
        const ids=[...requests.keys()],dialog=$('questionDialog'),badge=$('questionsButton');
        badge.hidden=!canAnswer||ids.length===0;
        badge.textContent=ids.length?'Questions ('+ids.length+')':'Questions';
        if(!requests.has(selectedId))selectedId=ids[0]??null;
        if(!selectedId){$('questionContent').replaceChildren();if(dialog.open)dialog.close();return;}
        if(!dialog.open)return;
        const index=ids.indexOf(selectedId),entry=requests.get(selectedId);
        const helper=(state.team?.helpers||[]).find(item=>item.id===entry.data.threadId);
        $('questionDialogTitle').textContent=helper?.name?helper.name+' has a question':'Codex has a question';
        $('questionPosition').textContent=ids.length>1?(index+1)+' of '+ids.length:'';
        $('previousQuestion').hidden=$('nextQuestion').hidden=ids.length<2;
        $('previousQuestion').disabled=index===0;
        $('nextQuestion').disabled=index===ids.length-1;
        if($('questionContent').firstChild!==entry.form)$('questionContent').replaceChildren(entry.form);
    }

    function open(){
        if(!canAnswer||!requests.size)return false;
        if(!$('questionDialog').open)$('questionDialog').showModal();
        render();
        $('questionContent').querySelector('input:not([hidden]),button:not([disabled])')?.focus();
        return true;
    }

    function step(direction){
        const ids=[...requests.keys()],next=ids[ids.indexOf(selectedId)+direction];
        if(next){selectedId=next;render();}
    }

    function add(data){
        if(data.kind!==kind)return false;
        if(canAnswer&&!requests.has(data.id)){requests.set(data.id,buildRequest(data));render();}
        return true;
    }

    function resolve(id){
        const moveFocus=!!id&&id===selectedId&&$('questionDialog').open;
        if(id)requests.delete(id);else requests.clear();
        render();
        if(moveFocus&&requests.size)
            $('questionContent').querySelector('input:not([hidden]),button:not([disabled])')?.focus();
    }

    function failed(data){
        const entry=requests.get(data.id);
        if(!entry)return;
        entry.error.textContent=data.message||'The answers could not be sent.';
        entry.submit.disabled=false;entry.submit.textContent='Send answers';
        for(const field of entry.fields.children)field.disabled=false;
    }

    function init(){
        $('questionsButton').onclick=open;
        $('previousQuestion').onclick=()=>step(-1);
        $('nextQuestion').onclick=()=>step(1);
    }

    return {init,add,resolve,failed,open,hasBlocking:()=>[...requests.values()].some(entry=>entry.data.isBlocking!==false)};
})();
