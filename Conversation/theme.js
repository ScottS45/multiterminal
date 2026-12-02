'use strict';

// The query initializes the first paint. Native theme changes update the same document.
const themeRoot=document.documentElement;
themeRoot.dataset.theme=new URLSearchParams(location.search).get('theme')==='light'?'light':'dark';
window.chrome?.webview?.addEventListener('message',({data:message})=>{
    if(message.type!=='theme')return;
    const theme=message.data;
    themeRoot.dataset.theme=theme.dark?'dark':'light';
    for(const name of ['background','foreground','surface','selection','selectionText'])
        themeRoot.style.setProperty('--'+name,theme[name]);
});
