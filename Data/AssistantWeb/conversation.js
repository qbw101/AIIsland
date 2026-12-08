(() => {
  'use strict';
  const root = document.querySelector('main');
  const nodes = new Map();
  let current = [], session = '', follow = true, updating = false, painted = false, canAttach = true;
  const send = value => window.chrome?.webview?.postMessage(value);
  const dropHint = document.createElement('div'); dropHint.className='file-drop-hint'; dropHint.textContent='松开文件以加入助手附件'; document.body.append(dropHint);
  document.addEventListener('dragover',e=>{
    if(![...(e.dataTransfer?.types||[])].includes('Files'))return;
    e.preventDefault(); e.dataTransfer.dropEffect=canAttach?'copy':'none'; document.body.classList.toggle('file-drag',canAttach);
  });
  document.addEventListener('dragleave',e=>{ if(!e.relatedTarget)document.body.classList.remove('file-drag'); });
  document.addEventListener('drop',e=>{
    e.preventDefault(); document.body.classList.remove('file-drag');
    const files=[...(e.dataTransfer?.files||[])]; if(!files.length || !canAttach)return;
    if(window.chrome?.webview?.postMessageWithAdditionalObjects)
      window.chrome.webview.postMessageWithAdditionalObjects({type:'attachment-drop'},files.slice(0,6));
    else send({type:'attachment-drop-unavailable'});
  });
  // Microsoft Fluent System Icons, copy_20_regular (MIT, existing plugin notice).
  const copyIcon = "<svg aria-hidden=\"true\" width=\"20\" height=\"20\" viewBox=\"0 0 20 20\" fill=\"none\" xmlns=\"http://www.w3.org/2000/svg\">\n<path d=\"M7 7H5C3.89543 7 3 7.89543 3 9V15C3 16.1046 3.89543 17 5 17H9C10.1046 17 11 16.1046 11 15H12C12 16.6569 10.6569 18 9 18H5C3.34315 18 2 16.6569 2 15V9C2 7.34315 3.34315 6 5 6H7V7ZM15 2C16.6569 2 18 3.34315 18 5V11C18 12.6569 16.6569 14 15 14H11C9.34315 14 8 12.6569 8 11V5C8 3.34315 9.34315 2 11 2H15ZM11 3C9.89543 3 9 3.89543 9 5V11C9 12.1046 9.89543 13 11 13H15C16.1046 13 17 12.1046 17 11V5C17 3.89543 16.1046 3 15 3H11Z\" fill=\"currentColor\"/>\n</svg>";
  function make(tag, cls, text) {
    const element = document.createElement(tag);
    if (cls) element.className = cls;
    if (text !== undefined) element.textContent = text;
    return element;
  }
  function button(action, text, title) {
    const b = make('button', '', text);
    b.type = 'button'; b.dataset.action = action; b.title = title || text;
    return b;
  }
  function decorate(container) {
    container.querySelectorAll('pre > code').forEach(code => {
      const pre = code.parentElement;
      const box = make('div', 'code-box');
      const tools = make('div', 'code-tools');
      const language = [...code.classList].find(c => c.startsWith('language-'))?.slice(9) || '代码';
      tools.append(make('span', '', language));
      const wrap = button('wrap', '换行', '切换代码自动换行');
      wrap.setAttribute('aria-pressed', 'false');
      const copy = button('copy-code', '复制', '复制代码');
      copy.insertAdjacentHTML('afterbegin', copyIcon);
      tools.append(wrap, copy); pre.replaceWith(box); box.append(tools, pre);
      if (window.hljs && language !== '代码' && hljs.getLanguage(language)) hljs.highlightElement(code);
    });
    container.querySelectorAll('table').forEach(table => {
      const wrap = make('div', 'table-wrap');
      table.replaceWith(wrap); wrap.append(table);
      wrap.tabIndex = 0; wrap.setAttribute('role', 'region'); wrap.setAttribute('aria-label', '表格，可横向滚动');
    });
  }
  function selectedInside(element) {
    const selection = window.getSelection();
    return selection && !selection.isCollapsed && (element.contains(selection.anchorNode) || element.contains(selection.focusNode));
  }
  function html(element, value) {
    if (element._html === value || selectedInside(element)) return;
    const wrapped = [...element.querySelectorAll('.code-box')].map(box => box.classList.contains('wrap'));
    const positions = [...element.querySelectorAll('pre')].map(pre => [pre.scrollLeft,pre.scrollTop]);
    element.innerHTML = value; element._html = value;
    decorate(element);
    element.querySelectorAll('.code-box').forEach((box,i) => {
      if (wrapped[i]) { box.classList.add('wrap'); box.querySelector('[data-action=wrap]').setAttribute('aria-pressed','true'); }
      const pre = box.querySelector('pre'); if (positions[i]) { pre.scrollLeft=positions[i][0]; pre.scrollTop=positions[i][1]; }
    });
  }
  function process(article, cls, title) {
    const d = make('details', cls), summary = make('summary', '', title), content = make('div', 'process');
    d.append(summary,content); article.append(d); return { d, content };
  }
  function showChanges(container, changes) {
    const key = JSON.stringify(changes);
    if (container._changes === key) return;
    container._changes = key;
    container.replaceChildren();
    for (const change of changes) {
      const card = make('section', 'change-card');
      const heading = make('div', 'change-heading');
      heading.append(make('span', 'change-check', '✓'), make('strong', '', change.title));
      card.append(heading, make('div', 'change-summary', change.summary));
      const values = make('div', change.before == null ? 'change-values' : 'change-values comparison');
      for (const [label, text] of [
        ['修改前', change.before], [change.before == null ? '保存内容' : '修改后', change.after]
      ]) {
        if (text == null) continue;
        const value = make('div', 'change-value');
        value.append(make('div', 'change-label', label), make('div', 'change-text', text));
        values.append(value);
      }
      card.append(values);
      if (change.path) card.append(make('div', 'change-path', change.path));
      container.append(card);
    }
  }
  function update(messages) {
    updating = true;
    const present = new Set(messages.map(m => m.id));
    for (const [id,node] of nodes) if (!present.has(id)) { node.article.remove(); nodes.delete(id); }
    messages.forEach((m,index) => {
      let node = nodes.get(m.id);
      if (!node) {
        const article = make('article',m.isUser?'user':'assistant'); article.dataset.id=m.id;
        const meta=make('div','meta'); meta.append(make('strong','',m.isUser?'你':'岛上助手'),make('time','',m.time)); article.append(meta);
        const reasoning=process(article,'reasoning','思考过程'),search=process(article,'search','工具过程');
        const body=make('div',m.isUser?'body':'body markdown'); article.append(body);
        const changes = make('div', 'changes'); changes.setAttribute('aria-live', 'polite'); article.append(changes);
        const error=make('div','error-note'); error.hidden=true; article.append(error);
        const actions=make('div','actions'),copy=button('copy-message','', '复制回答'),regen=button('regenerate','','重新生成 (Ctrl+Alt+R)'); copy.innerHTML=copyIcon; copy.setAttribute('aria-label','复制回答');
        regen.innerHTML='<svg aria-hidden="true" viewBox="0 0 20 20"><path d="M4 10C4 6.68629 6.68629 4 10 4C11.7766 4 13.3732 4.77191 14.4723 6H12.5C12.2239 6 12 6.22386 12 6.5C12 6.77614 12.2239 7 12.5 7H15.5C15.7761 7 16 6.77614 16 6.5V3.5C16 3.22386 15.7761 3 15.5 3C15.2239 3 15 3.22386 15 3.5V5.10109C13.7299 3.80499 11.9591 3 10 3C6.13401 3 3 6.13401 3 10C3 13.866 6.13401 17 10 17C13.866 17 17 13.866 17 10C17 9.8191 16.9931 9.6397 16.9796 9.46207C16.9587 9.18673 16.7185 8.98049 16.4431 9.00144C16.1678 9.02239 15.9615 9.26258 15.9825 9.53793C15.9941 9.69034 16 9.84443 16 10C16 13.3137 13.3137 16 10 16C6.68629 16 4 13.3137 4 10Z"/></svg>';
        regen.setAttribute('aria-label','重新生成');
        const upload = button('upload-message', '反馈', '反馈本轮回答');
        actions.append(copy,regen,upload); actions.hidden=m.isUser; article.append(actions);
        node={article,body,reasoning,search,regen,upload,actions,error,changes}; nodes.set(m.id,node);
      }
      if (root.children[index]!==node.article) root.insertBefore(node.article,root.children[index]||null);
      node.reasoning.d.hidden=!m.reasoning; node.search.d.hidden=!m.search;
      node.actions.hidden=m.isUser;
      node.regen.hidden=!m.canRegenerate;
      node.upload.hidden=!m.canUpload;
      node.error.hidden=!m.error;
      if (m.error) node.error.textContent=m.error;
      html(node.reasoning.content,m.reasoning);
      node.search.content.classList.add('search-log');
      if (node.search.content.textContent!==m.search && !selectedInside(node.search.content)) node.search.content.textContent=m.search;
      if (m.isUser) { if(node.body.textContent!==m.text)node.body.textContent=m.text; }
      else html(node.body,m.html);
      showChanges(node.changes, m.changes || []);
    });
    if (follow) window.scrollTo(0,document.documentElement.scrollHeight);
    requestAnimationFrame(() => { updating=false; });
  }
  window.addEventListener('scroll',() => { if (!updating) follow=document.documentElement.scrollHeight-innerHeight-scrollY<64; },{passive:true});
  document.addEventListener('selectionchange',() => { if(window.getSelection()?.isCollapsed) update(current); });
  document.addEventListener('click',e => {
    const link=e.target.closest('a');
    if(link) { e.preventDefault(); send({type:'link',url:link.getAttribute('href')}); return; }
    const b=e.target.closest('button'); if(!b)return;
    const box=b.closest('.code-box');
    if(b.dataset.action==='wrap') { const on=box.classList.toggle('wrap'); b.setAttribute('aria-pressed',String(on)); return; }
    if(b.dataset.action==='copy-code') send({type:'copy-code',text:box.querySelector('code').textContent});
    if(b.dataset.action==='copy-message') send({type:'copy-message',id:b.closest('article').dataset.id});
    if(b.dataset.action==='upload-message') send({type:'upload-message',id:b.closest('article').dataset.id});
    if(b.dataset.action==='regenerate') send({type:'shortcut',action:'regenerate'});
  });
  document.addEventListener('keydown',e => {
    if(e.ctrlKey && !e.altKey && !e.shiftKey && e.key.toLowerCase()==='u') { e.preventDefault();send({type:'shortcut',action:'attach'}); }
    if(e.key==='Escape') { e.preventDefault();send({type:'shortcut',action:'cancel'}); }
    if(e.ctrlKey && !e.altKey && !e.shiftKey && e.key.toLowerCase()==='n') { e.preventDefault();send({type:'shortcut',action:'new-session'}); }
  });
  window.chrome?.webview?.addEventListener('message',e => {
    const data=e.data;
    if(data.type==='fonts') {
      for(const face of data.faces) {
        const font=new FontFace(face.family,`url("${face.url}")`,{weight:face.weight});
        document.fonts.add(font); font.load().then(() => {if(follow)window.scrollTo(0,document.documentElement.scrollHeight);}).catch(()=>{});
      }
    }
    if(data.type==='theme') {
      for(const [key,value] of Object.entries(data.values)) document.documentElement.style.setProperty(key,value);
      if(follow)window.scrollTo(0,document.documentElement.scrollHeight);
    }
    if(data.type==='messages') {
      canAttach=data.canAttach!==false;
      if(session!==data.session) { session=data.session; follow=true; root.replaceChildren(); nodes.clear(); }
      current=data.messages; update(current);
      // Native loading artwork stays visible until themed content has reached a paint frame.
      if (!painted) {
        painted = true;
        requestAnimationFrame(() => requestAnimationFrame(() => send({type:'rendered'})));
      }
    }
    if(data.type==='end') { follow=true;window.scrollTo(0,document.documentElement.scrollHeight); }
  });
})();
