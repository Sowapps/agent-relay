// Local presentation controller. Native operations cross one explicit, bounded host bridge.
(() => {
 'use strict';
 const $=selector=>document.querySelector(selector),C=window.RelayComponents;
 let data=null,toastTimer;
 const fullOperations=new Map();
 const ui={view:'general',project:null,tab:'summary',filter:'all',period:'all',participant:'',kind:'',state:'',advanced:false,generalFeed:'tasks',taskLimit:15,query:'',messageFilter:'all',detail:null,settingScope:'general',projectChanges:new Set(),limit:5,sessionId:null,conversationLimit:30};
 ui.cleanup={logs:true,diagnostics:true,busy:false,preview:null,result:null,error:null};
 const R=window.createRelayRenderer(()=>data,()=>ui);
 const pending=new Map(),closingMcp=new Set();
 const byAction={
  'mark-reviewed':['review','Enregistrement…'], 'operation':['result','Chargement…'],
  'operation-events':['events','Chargement…'], 'inspect-partial':['partial','Inspection…'],
  'load-session':['conversation','Chargement…'], 'load-more':['list','Chargement…'], refresh:['refresh','Actualisation…'],
  'session-control':['session','Modification…'], 'inspect-session':['session','Inspection…'],
  'session-workspaces-save':['session','Enregistrement…'],
  'interrupt-operation':['session','Interruption demandée…'], 'close-mcp':['mcp','Fermeture demandée…'],
  'startup-preference':['startup','Modification…'], 'cleanup-analyze':['cleanup','Analyse…'], 'cleanup-execute':['cleanup','Nettoyage…'],
  'project-state':['project-state','Enregistrement…'], 'project-reactions-read':['reactions','Chargement…'],
  'project-reactions-save':['reactions','Enregistrement…'], 'edit-projects':['project-editor','Enregistrement…'],
  'legacy-history':['legacy','Ouverture…']
 };
 function actionKey(action,values={}){
  const rule=byAction[action];if(!rule)return null;
  const target=action==='interrupt-operation'?data?.operations.find(item=>item.id===values.id)?.session||values.id:values.id||values.project;
  return rule[0]+':'+(target||'global');
 }
 function controlKey(element){
  const {action,id,project}=element.dataset;
  const aliases={'session-state':'session-control','rename-session':'session-control','confirm-rename':'session-control','session-workspaces-edit':'session-workspaces-save',
   interrupt:'interrupt-operation','confirm-close-mcp':'close-mcp','startup-toggle':'startup-preference','startup-retry':'startup-preference',
   'confirm-project-state':'project-state','project-state-refresh':'refresh','project-reactions-open':'project-reactions-read',
   'project-reactions-reload':'project-reactions-read','cleanup-confirm':'cleanup-execute','thread-refresh':'load-session',
   'thread-more':'load-session','session-thread':'load-session',more:'load-more'};
  const route=aliases[action]||action;
  return actionKey(route,{id:id|| (route==='load-session'?ui.sessionId:null),
   project:project|| (route==='load-more'?ui.project:route.startsWith('project-reactions-')?reactionEditor?.project:null)});
 }
 function paintPending(root=document){
  for(const button of root.querySelectorAll('button[data-action]')){
   const key=controlKey(button);
   const job=pending.get(key)|| (key?.startsWith('mcp:')&&closingMcp.has(key.slice(4))?{label:'Fermeture demandée…'}:null);
   if(job){
    if(!button.hasAttribute('data-progress'))button.dataset.wasDisabled=String(button.disabled);
    button.disabled=true;button.dataset.progress=job.label;button.setAttribute('aria-busy',job.unconfirmed?'false':'true');
   }else if(button.hasAttribute('data-progress')){
    button.disabled=button.dataset.wasDisabled==='true';delete button.dataset.wasDisabled;
    delete button.dataset.progress;button.removeAttribute('aria-busy');
   }
  }
  for(const label of root.querySelectorAll('[data-progress-for]')){
   const button=label.closest('[data-progress-scope]')?.querySelector('button[data-action="'+label.dataset.progressFor+'"]');
   const text=button?.dataset.progress||'';
   if(label.textContent!==text)label.textContent=text;
   label.hidden=!text;
  }
  const live=$('#action-progress');
  if(live){const text=[...pending.values()].map(item=>item.label).join(' · ');if(live.textContent!==text)live.textContent=text;}
 }
 const host=(action,values={},whenDone=null)=>{
  if(!window.chrome?.webview){if(action!=='ready')toast('Action native indisponible dans cet aperçu.');return;}
  const key=actionKey(action,values);
  if(key&&pending.has(key))return;
  const call=key?crypto.randomUUID():null;
  if(key){pending.set(key,{call,action,values,whenDone,label:byAction[action][1]});paintPending();}
  try{
   if(window.simulateProjectReactions?.(action,{...values,call},message=>{
    receive(message);receive({type:'action-complete',call});
   }))return;
   window.chrome.webview.postMessage({action,...values,call});
  }catch(error){if(key)pending.delete(key);paintPending();toast('Impossible de transmettre l’action.');}
 };
 function toast(text,operation=null,verify=false){
  const element=$('#toast'),message=document.createElement('span');message.className='toast-text';message.textContent=text;element.replaceChildren(message);
  if(operation)element.insertAdjacentHTML('beforeend',C.button('Voir dans l’historique','history-operation',`data-id="${C.escape(operation.id)}"`,'quiet'));
  if(verify)element.insertAdjacentHTML('beforeend',C.button('Vérifier l’état','refresh','','quiet'));
  element.hidden=false;paintPending(element);clearTimeout(toastTimer);toastTimer=setTimeout(()=>element.hidden=true,operation||verify?12000:3500);
 }
 function renderDetail(){
  const scroll=$('.detail-body')?.scrollTop||0;
  const open=[...document.querySelectorAll('#detail-layer details[open]')].map(el=>el.id).filter(Boolean);
  const layer=$('#detail-layer'),key=ui.detail?ui.detail.type+'|'+ui.detail.id:'';C.patch(layer,R.detail()||'',layer.dataset.detail!==key);layer.dataset.detail=key;
  if($('.detail-body'))$('.detail-body').scrollTop=scroll;
  open.forEach(id=>{const el=document.getElementById(id);if(el)el.open=true;});
  paintPending(layer);
 }
 function render(){
  if(!data)return;
  const content=$('#app-content'),key=[ui.view,ui.project,ui.tab,ui.generalFeed,ui.sessionId,ui.view==='settings'?ui.settingScope:''].join('|'),changed=content.dataset.view!==key;
  const scroll=changed?0:content.scrollTop,focused=document.activeElement,focusId=focused?.id;
  const selection=focused instanceof HTMLInputElement?[focused.selectionStart,focused.selectionEnd]:null;
  const openDetails=[...document.querySelectorAll('details[open]')].map(el=>el.id).filter(Boolean);
  C.patch($('#app-nav'),R.nav());
  const current=ui.view==='project'?data.projects.find(p=>p.id===ui.project)?.name:ui.view==='diagnostics'?'Diagnostic du relais':ui.view==='settings'?'Réglages':'Vue générale';
  const scope={general:'Général',projects:'Projets',mcp:'Connexions MCP',storage:'Stockage et nettoyage'}[ui.settingScope];
  const crumbs=ui.view==='project'?['Projets',current,{summary:'Synthèse',tasks:'Tâches',activity:'Activité',messages:'Messages',sessions:'Sessions',conversation:'Conversation',settings:'Réglages'}[ui.tab]]:ui.view==='settings'?['Réglages',scope]:[current];
  C.patch($('#app-topbar'),`<div class="breadcrumb">${crumbs.filter(Boolean).map((text,index)=>`${index?'<span>/</span>':''}<strong>${C.escape(text)}</strong>`).join('')}</div><div class="topbar-meta">Suivi local <i class="dot ${C.escape(data.relay)}"></i></div>`);
  C.patch(content,ui.view==='general'?R.general():ui.view==='project'?R.project():ui.view==='diagnostics'?R.diagnostics():R.settings(),changed);
  content.dataset.view=key;content.scrollTop=scroll;
  renderDetail();
  openDetails.forEach(id=>{const el=document.getElementById(id);if(el instanceof HTMLDetailsElement)el.open=true;});
  if(!changed&&focused?.isConnected&&document.activeElement!==focused)focused.focus({preventScroll:true});
  if(focusId&&document.getElementById(focusId)){
   const el=document.getElementById(focusId);el.focus({preventScroll:true});
   if(selection&&el instanceof HTMLInputElement&&['text','search'].includes(el.type))el.setSelectionRange(...selection);
  }
  paintPending();
 }
 function navigate(view,project=null,tab='summary'){
  if(ui.sessionId)host('stop-session');
  if(view==='settings')ui.settingScope='general';
  Object.assign(ui,{view,project,tab,filter:'all',period:'all',participant:'',kind:'',state:'',query:'',detail:null,limit:5,sessionId:null,advanced:false,messageFilter:'all'});render();
 }
 function detail(type,id){
  ui.detail={type,id};if(type==='task')ui.taskLimit=15;
  if(type==='message'&&data.unreadAvailable!==false){const message=data.messages.find(m=>m.id===id);if(message)message.unread=false;render();}else renderDetail();
  if(type==='operation'&&data.operations.find(operation=>operation.id===id)?.previewOnly!==false)host('operation',{id});
 }
 function modal(title,body,buttons){$('#app-modal').innerHTML=`<div class="app-modal-backdrop"><section class="app-modal-card" role="dialog" aria-modal="true" aria-label="${C.escape(title)}"><h2>${C.escape(title)}</h2>${body}<div class="actions">${C.button('Annuler','close-modal','','quiet')}${buttons}</div></section></div>`;paintPending();}
 let reactionEditor=null;
 function reactionModal(){
  const state=reactionEditor,e=C.escape;
  const options=(entries,value)=>entries.map(([id,label])=>`<option value="${e(id)}"${id===value?' selected':''}>${e(label)}</option>`).join('');
  const busy=state.busy?' disabled':'';
  const sessions=[['','Toutes les sessions'],...data.sessions.filter(s=>s.project===state.project).map(s=>[s.id,s.name])];
  const targets=state.targets.map((target,index)=>[String(index),
   `${target.destination==='wsl'?'WSL':'Windows'} · ${target.environment} · ${target.endpoint} · ${target.workspace} · ${target.command} · ${target.actor}`]);
  const rules=(state.settings?.rules||[]).map((rule,index)=>{
   const targetIndex=state.targets.findIndex(target=>['actorId','endpointId','workspaceId','commandId','destination','environment'].every(key=>target[key]===rule[key]));
   const selectedSession=rule.sessionId||'';
   const sources=sessions.some(([id])=>id===selectedSession)?sessions:[...sessions,[selectedSession,'Session conservée · '+selectedSession]];
   return `<fieldset class="reaction-rule" data-reaction-rule="${index}"><legend>${e(rule.commandId||'Nouvelle réaction')}</legend>
    <label>Session source <select data-reaction="sessionId"${busy}>${options(sources,selectedSession)}</select></label>
    <label>Destination, dossier, commande et participant <select data-reaction="target"${busy}>${options(targetIndex<0?[['','Sélectionner une commande déclarée'],...targets]:targets,targetIndex<0?'':String(targetIndex))}</select></label>
    <label>Mode <select data-reaction="mode"${busy}>${options([['async','Asynchrone'],['blocking','Bloquant pour la suite liée']],rule.mode)}</select></label>
    <label><input type="checkbox" data-reaction="enabled"${rule.enabled?' checked':''}${busy}> Activée</label>
    ${C.iconButton('Retirer la réaction','project-reactions-remove','close',`data-id="${index}"${busy}`)}
    </fieldset>`;
  }).join('');
  modal('Réactions aux événements',`<div id="project-reaction-editor"><p>Seul le code de retour 2 refuse la suite liée en mode bloquant. La remise reste enregistrée.</p>
   <p role="status">${e(state.error|| (state.busy?'Opération en cours…':state.targets.length?'':'Aucune commande déclarée disponible pour ce projet.'))}</p>
   ${rules}${state.settings&&targets.length&&state.settings.rules.length<32?C.button('Ajouter une réaction','project-reactions-add',busy,'','plus'):''}</div>`,
   C.button('Actualiser','project-reactions-reload',busy)+ (state.settings?C.button('Enregistrer','project-reactions-save',busy,'primary'):''));
 }
 function openReactions(project){
  reactionEditor={project,targets:[],settings:null,busy:true,error:null};
  reactionModal();host('project-reactions-read',{project});
 }
 function messageText(type,id){
  if(type==='message')return data.messages.find(m=>m.id===id)?.text||'';
  if(type==='operation')return data.operations.find(o=>o.id===id)?.result||'';
  const session=data.sessions.find(s=>s.id===id);
  return session?[session.name,session.workspace,session.participantId].join('\n'):'';
 }
 document.addEventListener('click',event=>{
  const el=event.target.closest('[data-action]');if(!el||!data||el.disabled||pending.has(controlKey(el)))return;
  const {action,id,value}=el.dataset;
  if(action==='project-reactions-open')openReactions(el.dataset.project);
  else if(action==='project-reactions-reload')openReactions(reactionEditor.project);
  else if(action==='project-reactions-add'){
   reactionEditor.settings.rules.push({id:crypto.randomUUID(),mode:'async',enabled:true});reactionModal();
  }
  else if(action==='project-reactions-remove'){reactionEditor.settings.rules.splice(Number(id),1);reactionModal();}
  else if(action==='project-reactions-save'){
   const state=reactionEditor;
   if(state.settings.rules.some(rule=>!rule.commandId)){state.error='Sélectionnez une destination et une commande pour chaque réaction.';reactionModal();return;}
   state.busy=true;state.error=null;reactionModal();host(action,{project:state.project,settings:state.settings});
  }
  else if(action==='navigate')navigate(el.dataset.view);
  else if(action==='project')navigate('project',el.dataset.project);
  else if(action==='tab'){if(ui.sessionId)host('stop-session');Object.assign(ui,{period:'all',participant:'',kind:'',state:'',advanced:false,messageFilter:'all',sessionId:null});ui.tab=value;ui.detail=null;ui.query='';ui.filter='all';ui.limit=5;render();}
  else if(action==='general-feed'){Object.assign(ui,{period:'all',participant:'',kind:'',state:'',advanced:false,messageFilter:'all'});ui.generalFeed=value;ui.filter='all';ui.query='';ui.limit=5;render();}
  else if(action==='filter'){ui.filter=value;render();}
  else if(action==='message-filter'){ui.messageFilter=value;render();}
  else if(action==='advanced-filters'){ui.advanced=!ui.advanced;render();}
  else if(['clear-filters','clear-history'].includes(action)){Object.assign(ui,{filter:'all',period:'all',participant:'',kind:'',state:'',query:'',limit:5,messageFilter:'all'});render();}
  else if(action==='more'){
   const view=$('#app-content').dataset.view,filter=JSON.stringify([ui.period,ui.participant,ui.state,ui.kind,ui.filter,ui.query]);
   const extend=()=>{if($('#app-content').dataset.view===view&&JSON.stringify([ui.period,ui.participant,ui.state,ui.kind,ui.filter,ui.query])===filter){ui.limit+=10;render();}};
   if(window.createRelayViews(()=>data,()=>ui).more(el.dataset.kind||'tasks'))host('load-more',{project:ui.project},extend);
   else extend();
  }
  else if(action==='session-thread'){const session=data.sessions.find(item=>item.id===id);if(session){navigate('project',session.project,'conversation');ui.sessionId=id;ui.conversationLimit=30;render();host('load-session',{id});}}
  else if(action==='thread-more'){
   const session=ui.sessionId,extend=()=>{if(ui.sessionId===session){ui.conversationLimit+=30;render();}};
   if(data.sessionHistory?.[session]?.hasMore)host('load-session',{id:session,older:true},extend);else extend();
  }
  else if(action==='thread-refresh')host('load-session',{id:ui.sessionId});
  else if(action==='history-operation'){const operation=data.operations.find(item=>item.id===id);if(operation){navigate('project',operation.project,'activity');detail('operation',id);$('#toast').hidden=true;}}
  else if(action==='task-more'){ui.taskLimit+=15;renderDetail();}
  else if(['operation','task','message','session'].includes(action))detail(action,id);
  else if(action==='context')detail('context');
  else if(action==='close-detail'){ui.detail=null;$('#detail-layer').innerHTML='';}
  else if(action==='task-project')navigate('project',el.dataset.project);
  else if(action==='startup-toggle'||action==='startup-retry'){const state=data.startup||{enabled:data.startupEnabled};if(ui.startupPending||typeof state.enabled!=='boolean')return;ui.startupTarget=action==='startup-retry'?ui.startupTarget:!state.enabled;ui.startupPending=true;ui.startupError=null;render();host('startup-preference',{enabled:ui.startupTarget});}
  else if(action==='close-mcp'){modal('Fermer cette connexion MCP ?',"<p>La requête engagée pourra se terminer. Aucun travail ne sera rejoué et les permissions restent conservées.</p><p>La reconnexion dépend du client. Une ancienne connexion nécessite une migration initiale par le mainteneur.</p>",C.button('Fermer la connexion','confirm-close-mcp',`data-id="${C.escape(id)}"`,'primary'));}
  else if(action==='confirm-close-mcp'){$('#app-modal').innerHTML='';host('close-mcp',{id});}
  else if(action==='settings-scope'){ui.settingScope=value;render();}
  else if(action==='cleanup-category'){
   const c=ui.cleanup;if(c.busy||!['logs','diagnostics'].includes(value))return;
   c[value]=!c[value];c.preview=null;c.error=null;render();
  }
  else if(action==='cleanup-analyze'){
   const c=ui.cleanup;if(c.busy||!c.logs&&!c.diagnostics)return;
   c.busy=true;c.preview=null;c.result=null;c.error=null;render();
   host(action,{logs:c.logs,diagnostics:c.diagnostics});
  }
  else if(action==='cleanup-confirm'){
   const c=ui.cleanup,p=c.preview;if(c.busy||!p?.entries.length)return;
   modal('Confirmer le nettoyage',`<p>${p.entries.length} fichier(s) de cet aperçu seront revérifiés avant toute suppression.</p><p>Les fichiers utilisés, modifiés ou protégés seront conservés.</p>`,
    C.button('Annuler','close-modal','','quiet')+C.button('Confirmer le nettoyage','cleanup-execute','','primary'));
  }
  else if(action==='cleanup-execute'){
   const c=ui.cleanup,p=c.preview;if(c.busy||!p?.entries.length)return;
   c.busy=true;c.preview=null;c.error=null;$('#app-modal').innerHTML='';render();host(action,{plan:p.planId});
  }
  else if(action==='project-settings'){const project=el.dataset.project||ui.project;if(project)navigate('project',project,'settings');}
  else if(action==='manage-projects'){navigate('settings');ui.settingScope='projects';render();}
  else if(action==='project-state'){
   const project=data.projects.find(p=>p.id===el.dataset.project);if(!project||ui.projectChanges.has(project.id))return;
   const archived=project.state==='archived',pending=project.archiveRequested,state=archived||pending?'active':'archived';
   modal(pending?'Annuler l’archivage ?':archived?'Réactiver ce projet ?':'Archiver ce projet ?',`<p><strong>${C.escape(project.name)}</strong></p><p>${pending?'Les nouvelles actions seront de nouveau autorisées selon les permissions existantes. Aucun travail ne sera relancé.':archived?'Le projet réapparaîtra dans la navigation. Aucun travail ni aucune session ne sera relancé.':'Les nouvelles actions seront suspendues immédiatement. Le relais attendra la fin du travail engagé, puis archivera le projet automatiquement. Son historique et ses permissions seront conservés.'}</p>${archived||pending?'':'<p>Un résultat incertain ou une vérification impossible maintiendra la demande en attente avec un diagnostic. Aucune interruption ni approbation automatique. Vous pourrez annuler cette demande.</p>'}`,C.button(pending?'Annuler l’archivage':archived?'Réactiver':'Demander l’archivage','confirm-project-state',`data-project="${C.escape(project.id)}" data-value="${state}" data-expected="${archived?'archived':'active'}" data-pending="${Boolean(pending)}"`,'primary'));
  }
  else if(action==='confirm-project-state'){
   const current=data.projects.find(p=>p.id===el.dataset.project);
   if(!current||Boolean(current.archiveRequested)!==(el.dataset.pending==='true')||(current.state||'active')!==el.dataset.expected){modal('Le projet a changé','<p>Son état ou sa demande d’archivage a changé depuis votre ouverture. Actualisez avant de choisir une nouvelle action.</p>',C.button('Actualiser','project-state-refresh','','primary'));return;}
   ui.projectChanges.add(current.id);$('#app-modal').innerHTML='';render();
   host('project-state',{project:current.id,state:value,expectedState:el.dataset.expected});
  }
  else if(action==='project-state-refresh'){$('#app-modal').innerHTML='';host('refresh');}
  else if(action==='mark-reviewed'){const operation=data.operations.find(item=>item.id===id);if(operation)host('mark-reviewed',{id,project:operation.project,reviewToken:operation.reviewToken});}
  else if(action==='copy')host('copy',{text:messageText(el.dataset.type,id)});
  else if(action==='show-evidence'){const evidence=$('#operation-evidence');if(evidence){evidence.open=true;evidence.scrollIntoView({block:'nearest'});}}
  else if(action==='rename-session'){
   const session=data.sessions.find(s=>s.id===id);if(!session)return;
   const maximum=data.sessionNameMaximumLength;
   const limit=Number.isSafeInteger(maximum)&&maximum>0?` maxlength="${maximum}"`:'';
   modal('Renommer la session',`<label for="session-name">Nom de la session</label><input id="session-name"${limit} value="${C.escape(session.name)}">`,C.button('Renommer','confirm-rename',`data-id="${C.escape(id)}"`,'primary'));
   $('#session-name').focus();
  }
  else if(action==='confirm-rename'){const name=$('#session-name').value.trim();if(name)host('session-control',{id,control:'rename:'+name});}
  else if(action==='session-state'){const session=data.sessions.find(s=>s.id===id);if(session)host('session-control',{id,control:session.state==='closed'?'reopen':'close'});}
  else if(action==='interrupt')host('interrupt-operation',{id});
  else if(action==='inspect-session')host('inspect-session',{id});
  else if(action==='session-workspaces-edit'){
   const s=data.sessions.find(item=>item.id===id),w=s?.workspaceConfiguration;if(!w)return;
   const ids=[...new Set([...(s.workspaceChoices||[]),...w.desired])];
   const choices=ids.map(id=>`<div class="setting-row"><label><input type="checkbox" name="session-workspace" value="${C.escape(id)}" ${w.desired.includes(id)?'checked':''}> ${C.escape(data.workspaces.find(item=>item.id===id)?.name||id)}</label></div>`).join('');
   modal('Dossiers complémentaires',`<p>Agent Relay applique les modifications au repos en reprenant la même conversation. Retirer un dossier peut laisser un accès en lecture.</p>${choices}`,
    C.button('Enregistrer','session-workspaces-save',`data-id="${C.escape(id)}" data-revision="${w.revision}"`,'primary'));
   $('#app-modal input[name="session-workspace"]')?.focus();
  }
  else if(action==='session-workspaces-save'){
   const workspaceIds=[...document.querySelectorAll('input[name="session-workspace"]:checked')].map(item=>item.value);
   host(action,{id,workspaceIds,expectedRevision:Number(el.dataset.revision),changeId:crypto.randomUUID()});
  }
  else if(['operation-events','inspect-partial'].includes(action))host(action,{id});
  else if(action==='close-modal')$('#app-modal').innerHTML='';
  else if(['refresh','open-console','edit-projects','legacy-history','quit'].includes(action))host(action);
 });
 document.addEventListener('input',event=>{
  if(event.target.id!=='activity-search')return;
  ui.query=event.target.value;render();
 });
 document.addEventListener('change',event=>{
  const el=event.target;
  if(el.dataset.reaction){
   const rule=reactionEditor.settings.rules[Number(el.closest('[data-reaction-rule]').dataset.reactionRule)];
   const field=el.dataset.reaction;
   if(field==='target'&&el.value!==''){
    const target=reactionEditor.targets[Number(el.value)];
    for(const key of ['actorId','endpointId','workspaceId','commandId','destination','environment'])rule[key]=target[key];
   }else if(field==='enabled')rule.enabled=el.checked;
   else if(field!=='target')rule[field]=el.value||null;
   return;
  }
  if(el.dataset.history){ui[el.dataset.history]=el.value;ui.limit=5;render();}
  if(el.id==='compact-view'){document.body.classList.toggle('compact-rows',el.checked);try{localStorage.setItem('compact-rows',String(el.checked));}catch{} }
 });
 document.addEventListener('keydown',event=>{
  const tab=event.target.closest('[role=tab]');if(tab&&['ArrowLeft','ArrowRight','Home','End'].includes(event.key)){const items=[...tab.closest('[role=tablist]').querySelectorAll('[role=tab]')],i=items.indexOf(tab),n=event.key==='Home'?0:event.key==='End'?items.length-1:(i+(event.key==='ArrowLeft'?-1:1)+items.length)%items.length;event.preventDefault();items[n].click();document.getElementById(items[n].id)?.focus();return;}
  if(event.key==='Tab'&&$('#app-modal').childElementCount){const fields=[...$('#app-modal').querySelectorAll('button:not(:disabled),input:not(:disabled),select:not(:disabled),summary')];if(fields.length){const i=fields.indexOf(document.activeElement);if(event.shiftKey&&i<=0){event.preventDefault();fields.at(-1).focus();}else if(!event.shiftKey&&(i<0||i===fields.length-1)){event.preventDefault();fields[0].focus();}}}
  if(event.key==='Escape'){if($('#app-modal').childElementCount)$('#app-modal').innerHTML='';else{ui.detail=null;$('#detail-layer').innerHTML='';}}
 });
 function receive(message){
  if(!message||typeof message!=='object')return;
  if(message.type==='action-complete'){
   for(const [key,job] of pending)if(job.call===message.call){
    if(message.unconfirmed)pending.set(key,{...job,call:null,label:'État à vérifier',unconfirmed:true});
    else pending.delete(key);
    if(job.action==='project-state'){ui.projectChanges.delete(job.values.project);render();}
    const rename=job.action==='session-control'&&job.values.control?.startsWith('rename:');
    const dialogAction=rename?'confirm-rename':job.action==='session-workspaces-save'?job.action:null;
    const dialog=dialogAction&&$('#app-modal [data-action='+dialogAction+']')?.dataset.id===job.values.id;
    if(message.success!==false){
     if(job.action==='refresh')for(const [target,retained] of pending)if(retained.unconfirmed)pending.delete(target);
     if(dialog)$('#app-modal').innerHTML='';
     job.whenDone?.();
    }else if(message.error){
     if(dialog){
      const alert=document.createElement('p');alert.setAttribute('role','alert');alert.textContent=message.error;
      const card=$('.app-modal-card');card.querySelector('[role=alert]')?.remove();card.insertBefore(alert,card.querySelector('.actions'));
     }else toast(message.error,null,message.unconfirmed===true);
    }
    paintPending();break;
   }
   return;
  }
  if(message.type==='mcp-close-requested'){closingMcp.add(message.id);paintPending();return;}
  if(message.type==='project-reactions-read'||message.type==='project-reactions-save'){
   const state=reactionEditor;
   if(!state||state.project!==message.project||!$('#project-reaction-editor'))return;
   state.busy=false;state.error=message.error||null;
   if(!state.error){
    state.settings=message.settings;
    if(message.targets)state.targets=message.targets;
    if(message.type==='project-reactions-save')toast('Réactions enregistrées.');
   }
   reactionModal();return;
  }
  if(message.type==='cleanup-analyze'||message.type==='cleanup-execute'){
   const c=ui.cleanup;c.busy=false;c.error=message.error||null;
   if(message.type==='cleanup-analyze')c.preview=message.data||null;else c.result=message.data||null;
   render();return;
  }
  if(message.type==='snapshot'){
   if(message.data?.schemaVersion!==1)return;
   const next=message.data;
   const connections=[...(next.mcpConnections||[]),...(next.mcpTransports?.connections||[])];
   for(const id of closingMcp){
    const connection=connections.find(item=>item.instanceId===id);
    if(!connection||['closed','offline','closing'].includes(connection.state))closingMcp.delete(id);
   }
   next.operations=next.operations.map(operation=>{const full=fullOperations.get(operation.id);return full&&full.updatedAt===operation.updatedAt&&full.state===operation.state?{...full,reviewed:operation.reviewed,reviewToken:operation.reviewToken}:operation;});
   for(const id of fullOperations.keys())if(!next.operations.some(operation=>operation.id===id))fullOperations.delete(id);
   if(ui.project&&!next.projects.some(p=>p.id===ui.project))Object.assign(ui,{view:'general',project:null,detail:null});
   if(ui.sessionId&&!next.sessions.some(session=>session.id===ui.sessionId))Object.assign(ui,{sessionId:null,tab:'sessions',detail:null});
   data=next;render();
  }else if(message.type==='startup-preference'){
   ui.startupPending=false;ui.startupError=message.data?.error||null;data.startup=message.data;data.startupEnabled=message.data?.enabled===true;render();if(ui.view==='settings'&&ui.settingScope==='general')$('#startup-switch')?.focus({preventScroll:true});
  }else if(message.type==='project-state'){
   ui.projectChanges.delete(message.project);const project=data?.projects.find(p=>p.id===message.project);if(project&&message.state){project.state=message.state;project.archiveRequested=Boolean(message.archiveRequested);}render();
   if(message.error)modal('Changement d’état non confirmé',`<p>${C.escape(message.error)}</p><p>Consultez l’état actuel avant de réessayer.</p>${message.diagnostic?`<details class="advanced"><summary>Détails techniques</summary><pre>${C.escape(message.diagnostic)}</pre></details>`:''}`,C.button('Actualiser','project-state-refresh','','primary'));
   else toast(message.archiveCancelled?'Archivage annulé. Les nouvelles actions sont de nouveau autorisées selon les permissions existantes.':message.archiveRequested?'Archivage demandé. Les nouveaux travaux sont suspendus pendant la fin du travail engagé.':message.state==='archived'?'Projet archivé. Son historique reste accessible dans Réglages → Projets.':'Projet réactivé. Aucun travail n’a été relancé.');
  }else if(message.type==='action-result'){
   if(message.success)toast(message.text||'Action confirmée.');else toast(message.text||'Action non confirmée. Actualisez l’état avant de réessayer.');
  }else if(message.type==='operation'){
   const index=data?.operations.findIndex(o=>o.id===message.data?.id)??-1;
   if(index>=0){fullOperations.set(message.data.id,message.data);data.operations[index]=message.data;if(ui.detail?.type==='operation'&&ui.detail.id===message.data.id)renderDetail();}
  }else if(message.type==='operation-review'){const operation=data?.operations.find(item=>item.id===message.id&&item.reviewToken===message.reviewToken);if(operation){operation.reviewed=true;toast('Marqué comme examiné.',operation);const full=fullOperations.get(operation.id);if(full)full.reviewed=true;render();}}else if(message.type==='operation-diagnostic'){const operation=data?.operations.find(item=>item.id===message.id);if(operation){operation.diagnostic=message.text;if(ui.detail?.type==='operation'&&ui.detail.id===message.id)renderDetail();}}else if(message.type==='notice'&&!message.text?.startsWith('Marqué comme examiné.'))toast(message.text||'Action terminée.');
 }
 try{document.body.classList.toggle('compact-rows',localStorage.getItem('compact-rows')==='true');}catch{}
 const progress=document.createElement('div');
 progress.id='action-progress';progress.setAttribute('role','status');document.body.append(progress);
 if(window.chrome?.webview)window.chrome.webview.addEventListener('message',event=>receive(event.data));
 window.RelayUI={receive,route:parameters=>{
  Object.assign(ui,{generalFeed:parameters.feed||'tasks',advanced:false,messageFilter:'all'});
  if(parameters.project)navigate('project',parameters.project,parameters.tab||'summary');else if(parameters.view)navigate(parameters.view);else navigate('general');
  if(parameters.feed){ui.generalFeed=parameters.feed;render();}
  if(['general','projects','mcp'].includes(parameters.scope)||parameters.scope==='storage'&&data.manualCleanupAvailable){ui.settingScope=parameters.scope;render();}
  if(parameters.session){ui.sessionId=parameters.session;ui.tab='conversation';render();}
  if(parameters.detail)detail(parameters.detail,parameters.id);
 }};
 host('ready');
})();
