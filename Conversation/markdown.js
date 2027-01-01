
'use strict';

const escapeMarkdownHtml=value=>String(value??'').replace(/[&<>"']/g,character=>({
    '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'
}[character]));

// Attribute content is escaped and references are inert until validated by the native host.
function inlineMarkdown(text,depth=0){
    if(depth>=12)return escapeMarkdownHtml(text);
    const tokens=/\\([\\!()[\]_*~<>#.+-])|(`+)(.+?)\2|(!?)\[([^\]\n]+)\]\((<[^>\n]+>|(?:[^()\s]|\([^()\n]*\))+)(?:\s+"[^"\n]*")?\)|<(https?:\/\/[^\s<>]+)>|(\*\*|__|~~|\*|_)(?=\S)(.+?)\8/g;
    let html='',offset=0;
    for(const match of text.matchAll(tokens)){
        html+=escapeMarkdownHtml(text.slice(offset,match.index));
        const [token,escaped,fence,code,image,label,destination,autolink,delimiter,formatted]=match;
        if(escaped)html+=escapeMarkdownHtml(escaped);
        else if(fence)html+='<code>'+escapeMarkdownHtml(code)+'</code>';
        else if(destination||autolink){
            const target=escapeMarkdownHtml(autolink||destination.replace(/^<|>$/g,''));
            const caption=autolink?target:inlineMarkdown(label,depth+1);
            html+=image
                ? '<button type="button" class="markdownLink" data-image-reference="'+target+'">'+caption+'</button>'
                : '<a href="#" aria-haspopup="menu" data-open-reference="'+target+'">'+caption+'</a>';
        }else if(delimiter){
            const tag=delimiter==='~~'?'del':delimiter.length===2?'strong':'em';
            html+='<'+tag+'>'+inlineMarkdown(formatted,depth+1)+'</'+tag+'>';
        }
        offset=match.index+token.length;
    }
    return html+escapeMarkdownHtml(text.slice(offset));
}

const codeKeywords=/^(?:async|await|bool|break|case|catch|class|const|continue|def|else|enum|export|false|finally|for|foreach|from|function|if|import|in|int|interface|let|namespace|new|null|private|public|return|select|static|string|switch|then|throw|true|try|using|var|void|where|while)$/i;
function markdownCode(lines,language){
    const raw=lines.join('\n');
    if(!language)return escapeMarkdownHtml(raw);
    const tokens=/(\/\/[^\n]*|#[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|("(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*')|\b(\d+(?:\.\d+)?)\b|\b([A-Za-z_]\w*)\b/g;
    let html='',offset=0;
    for(const match of raw.matchAll(tokens)){
        html+=escapeMarkdownHtml(raw.slice(offset,match.index));
        const kind=match[1]?'comment':match[2]?'string':match[3]?'number':codeKeywords.test(match[4])?'keyword':'';
        const value=escapeMarkdownHtml(match[0]);
        html+=kind?'<span class="syntax-'+kind+'">'+value+'</span>':value;
        offset=match.index+match[0].length;
    }
    return html+escapeMarkdownHtml(raw.slice(offset));
}

const markdownFence=/^ {0,3}(`{3,}|~{3,})[ \t]*([\w+-]*)/;
const markdownHeading=/^ {0,3}(#{1,6})\s+(.*)$/;
const markdownList=/^ {0,3}(?:([-+*])|(\d{1,9})[.)])\s+(.*)$/;
const markdownRule=/^ {0,3}(?:(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})$/;
const markdownQuote=/^ {0,3}> ?/;
const markdownCells=line=>line.trim().replace(/^\||(?<!\\)\|$/g,'').split(/(?<!\\)\|/).map(cell=>cell.trim().replace(/\\\|/g,'|'));

function markdown(text,depth=0){
    if(depth>=12)return escapeMarkdownHtml(text);
    const lines=String(text??'').replace(/\r\n?/g,'\n').split('\n');
    const html=[];
    for(let index=0;index<lines.length;){
        const line=lines[index++];
        if(!line.trim())continue;
        const fence=line.match(markdownFence);
        if(fence){
            const contents=[];
            const closing=new RegExp('^ {0,3}'+fence[1][0]+'{'+fence[1].length+',}\\s*$');
            while(index<lines.length&&!closing.test(lines[index]))contents.push(lines[index++]);
            if(index<lines.length)index++;
            const label=escapeMarkdownHtml(fence[2]);
            html.push('<div class="markdownCode"><div class="codeToolbar"><span>'+label+
                '</span><button type="button" data-copy-code>Copy code</button></div><pre><code>'+
                markdownCode(contents,fence[2])+'</code></pre></div>');
            continue;
        }
        const heading=line.match(markdownHeading);
        if(heading){
            const tag='h'+heading[1].length;
            html.push('<'+tag+'>'+inlineMarkdown(heading[2].replace(/\s+#+\s*$/,''))+'</'+tag+'>');
            continue;
        }
        if(markdownRule.test(line)){html.push('<hr>');continue;}
        if(markdownQuote.test(line)){
            const quote=[line.replace(markdownQuote,'')];
            while(index<lines.length&&markdownQuote.test(lines[index]))quote.push(lines[index++].replace(markdownQuote,''));
            html.push('<blockquote>'+markdown(quote.join('\n'),depth+1)+'</blockquote>');
            continue;
        }
        const alignment=line.includes('|')&&lines[index]?.includes('|')?markdownCells(lines[index]):[];
        const headers=alignment.length?markdownCells(line):[];
        if(alignment.length&&alignment.length===headers.length&&alignment.every(cell=>/^:?-{3,}:?$/.test(cell))){
            index++;
            const cells=(row,tag)=>headers.map((_,column)=>{
                const marker=alignment[column];
                const align=marker.endsWith(':')?(marker.startsWith(':')?'center':'right'):'left';
                return '<'+tag+' class="align-'+align+'">'+inlineMarkdown(row[column]||'')+'</'+tag+'>';
            }).join('');
            html.push('<div class="markdownTable"><table><thead><tr>'+cells(headers,'th')+'</tr></thead><tbody>');
            while(lines[index]?.includes('|')&&lines[index].trim())html.push('<tr>'+cells(markdownCells(lines[index++]),'td')+'</tr>');
            html.push('</tbody></table></div>');
            continue;
        }
        const item=line.match(markdownList);
        if(item){
            const ordered=Boolean(item[2]);
            html.push(ordered?'<ol start="'+Number(item[2])+'">':'<ul>');
            let current=item;
            do{
                const body=[current[3]];
                while(index<lines.length&&/^ {2,}\S/.test(lines[index]))body.push(lines[index++].replace(/^ {2}/,''));
                html.push('<li>'+markdown(body.join('\n'),depth+1)+'</li>');
                current=lines[index]?.match(markdownList);
                if(!current||Boolean(current[2])!==ordered)break;
                index++;
            }while(true);
            html.push(ordered?'</ol>':'</ul>');
            continue;
        }
        const paragraph=[line];
        while(lines[index]?.trim()&&![markdownFence,markdownHeading,markdownList,markdownQuote,markdownRule].some(pattern=>pattern.test(lines[index])))paragraph.push(lines[index++]);
        html.push('<p>'+paragraph.map(entry=>inlineMarkdown(entry)).join('<br>')+'</p>');
    }
    return html.join('');
}

