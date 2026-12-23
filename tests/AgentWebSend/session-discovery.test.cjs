const assert=require('node:assert/strict');
const {test}=require('node:test');
const {createHarness}=require('./agent-send.test.cjs');

test('background refresh discovers sessions and desktop renames without changing the active conversation',async()=>{
    const {state,api}=createHarness([]);
    const row={id:'session-1',title:'old name',status:'idle'};
    state.sessions=[row,{id:'older',title:'loaded older page'}];state.selected={...row};state.selectedStatusKnown=true;
    state.draft='unsent draft';state.activeRun='run';
    api.get=async()=>({data:[{id:'new',title:'desktop session'},{id:'session-1',title:'renamed',status:'active'}]});
    await state.refreshSessionStatuses();
    assert.equal(state.sessions[0].id,'new');assert.equal(state.sessions[1],row);assert.equal(row.title,'renamed');assert.equal(row.status,'idle');
    assert.equal(state.sessions[2].id,'older');assert.equal(state.selected.title,'renamed');assert.equal(state.selectedId,'session-1');assert.equal(state.draft,'unsent draft');assert.equal(state.activeRun,'run');
    await state.refreshSessionStatuses();assert.equal(state.sessions.filter(row=>row.id==='new').length,1);
});

test('a linked session beyond the first page is fetched explicitly rather than opening an unrelated session',async()=>{
    const {state,api,context}=createHarness([]);state.selectedId='';context.location.search='?session=older';
    const routes=[];api.get=async route=>{routes.push(route);return route.endsWith('/sessions')?{data:[{id:'unrelated'}],has_more:true,next_cursor:'next'}:{session:{id:'older',title:'target'}};};
    state.select=async row=>{state.selectedId=row.id;state.selected=row;};
    await state.refreshSessions();
    assert.equal(state.selectedId,'older');assert.equal(state.sessions[0].id,'older');assert.equal(state.hasMore,true);
    assert.ok(routes.includes('/api/codex/sessions/older'));
});

test('an unreadable linked session stays explicit and never silently switches to another session',async()=>{
    const {state,api,context}=createHarness([]);state.selectedId='';context.location.search='?session=missing';
    api.get=async route=>{if(route.endsWith('/sessions'))return {data:[{id:'unrelated'}]};throw Object.assign(new Error('会话不存在'),{status:404});};
    state.select=async()=>{throw new Error('must not select an unrelated session');};
    await state.refreshSessions();assert.equal(state.selectedId,'');assert.equal(state.listError,'会话不存在');assert.equal(state.loadingList,false);
});

test('changing an already-mounted workspace URL opens the requested session',async()=>{
    const {state,api,context}=createHarness([]);context.window.RemoteToolWorkspace={};context.location.hash='#/codex?session=target';
    api.get=async()=>({session:{id:'target',title:'target'}});state.refreshSessionStatuses=async()=>{};
    state.select=async row=>{state.selectedId=row.id;};state.search='stale filter';
    await state.onWorkspaceRouteChange();assert.equal(state.selectedId,'target');assert.equal(state.sessions[0].id,'target');assert.equal(state.search,'');
});

test('a deleted remembered Hermes session is cleared while the list remains usable',async()=>{
    const {state,api,context}=createHarness([],'hermes');state.selectedId='';
    const saved='remotetool:web:selected:hermes';context.localStorage.setItem(saved,'missing');
    api.get=async route=>{if(route.endsWith('/sessions'))return {data:[{id:'available'}]};throw Object.assign(new Error('deleted'),{status:404});};
    state.select=async row=>{state.selectedId=row.id;};
    await state.refreshSessions();assert.equal(state.listError,'');assert.equal(state.selectedId,'available');
    assert.equal(context.localStorage.getItem(saved),null);
});

test('an older linked-session response cannot replace a newer manual selection',async()=>{
    const {state,api,context}=createHarness([]);context.window.RemoteToolWorkspace={};context.location.hash='#/codex?session=target';
    let finish;api.get=()=>new Promise(resolve=>finish=resolve);state.refreshSessionStatuses=async()=>{};
    state.select=async()=>{throw new Error('stale link must not select');};
    const pending=state.onWorkspaceRouteChange();++state.epoch;state.selectedId='manual';finish({session:{id:'target'}});await pending;
    assert.equal(state.selectedId,'manual');assert.equal(state.sessions.length,0);
});

test('session ID remains searchable when the desktop name differs from the original title',()=>{
    const {state,options}=createHarness([]);state.sessions=[{id:'wanted-id',title:'优化web'},{id:'other'}];state.search='wanted-id';
    assert.equal(options.computed.filteredSessions.call(state)[0].title,'优化web');
});

test('older native pins appear first while preserving native order, selection and pagination',async()=>{
 const {state,api,options}=createHarness([],'hermes');
 const recent={id:'recent',title:'match recent'},pin={id:'old-pin',pinned:true,title:'match pin'};
 state.sessions=[recent,pin];state.search='';state.offset=50;state.hasMore=true;
 const visible=()=>Array.from(options.computed.filteredSessions.call(state),row=>row.id);
 assert.deepEqual(visible(),['old-pin','recent']);assert.equal(state.sessions[0],recent);
 api.get=async()=>({data:[{id:'older',title:'match older'},{id:'second-pin',pinned:true,title:'match second'}],limit:50,has_more:false});
 await state.moreSessions();
 assert.deepEqual(visible(),['old-pin','second-pin','recent','older']);assert.equal(state.offset,100);
 pin.pinned=false;state.search='match';
 assert.deepEqual(visible(),['second-pin','recent','old-pin','older']);
 state.search='old-pin';assert.deepEqual(visible(),['old-pin']);
});

test('background pin changes immediately update presentation without replacing the active chat',async()=>{
 const {state,api,options}=createHarness([],'hermes');
 state.sessions=[{id:'session-1'},{id:'pinned-later'}];state.search='';state.draft='keep draft';
 api.get=async()=>({data:[{id:'session-1'},{id:'pinned-later',pinned:true}],has_more:false});
 await state.refreshSessionStatuses();
 assert.equal(options.computed.filteredSessions.call(state)[0].id,'pinned-later');
 assert.equal(state.selectedId,'session-1');assert.equal(state.draft,'keep draft');
});

test('Hermes native cron-sourced conversations survive repeated automatic refreshes',async()=>{
 const {state,api}=createHarness([],'hermes');
 const id='local-a400087420900f69624f9178c4acb6b420f119a53215200b8ef793d75ceda71d';
 const native={id,source:'cron',status:'running',title:'local session'};
 state.sessions=[native];state.selectedId=id;state.selected={...native};state.draft='draft';
 api.get=async()=>({data:[{...native}],has_more:false});
 await state.refreshSessionStatuses();await state.refreshSessionStatuses();
 assert.equal(state.sessions.length,1);assert.equal(state.sessions[0].id,id);assert.equal(state.sessions[0].status,'running');assert.equal(state.selectedId,id);assert.equal(state.draft,'draft');
 state.sessions=[];
 await state.refreshSessionStatuses();assert.equal(state.sessions[0].id,id);
});

test('Hermes archive view paginates independently without replacing the active conversation',async()=>{
 const {state,api}=createHarness([],'hermes');state.selectedId='active';state.selected={id:'active'};state.draft='keep';
 const calls=[];api.get=async path=>{calls.push(path);return path.includes('offset=50')?{data:[{id:'old-2',archived:true}],has_more:false,offset:50,limit:50}:{data:[{id:'old-1',archived:true}],has_more:true,offset:0,limit:50};};
 await state.toggleArchivedSessions(true);
 assert.equal(state.sessions[0].id,'old-1');assert.equal(state.selectedId,'active');assert.equal(state.draft,'keep');assert.equal(state.offset,50);
 await state.refreshSessionStatuses();assert.equal(calls.length,1,'live polling must not overwrite the archive view');
 await state.moreSessions();assert.ok(calls[1].includes('/sessions/archived?offset=50'));assert.equal(state.sessions.length,2);assert.equal(state.hasMore,false);
});

test('an in-flight live poll cannot replace a newly selected archive view',async()=>{
 const {state,api}=createHarness([],'hermes');let finish;
 api.get=()=>new Promise(resolve=>finish=resolve);
 const pending=state.refreshSessionStatuses();
 api.get=async()=>({data:[{id:'archived',archived:true}],has_more:false,offset:0,limit:50});
 await state.toggleArchivedSessions(true);
 finish({data:[{id:'live'}],has_more:false});await pending;
 assert.equal(state.sessions.length,1);assert.equal(state.sessions[0].id,'archived');
});

test('linked active-session hydration stays out of the archive list',async()=>{
 const {state,api,context}=createHarness([],'hermes');
 context.window.RemoteToolWorkspace={};context.location.hash='#/hermes?session=active';
 state.showArchivedSessions=true;state.sessions=[{id:'archived',archived:true}];state.selectedId='';
 api.get=async()=>({session:{id:'active'}});state.select=async row=>{state.selectedId=row.id;};
 await state.onWorkspaceRouteChange();
 assert.equal(state.sessions.length,1);assert.equal(state.sessions[0].id,'archived');assert.equal(state.selectedId,'active');
});

test('render input guards tolerate missing model and draft fields',()=>{
 const {state}=createHarness([],'hermes');
 for(const value of [undefined,null,{},false,'','   '])assert.equal(state.hasInput(value),false);
 assert.equal(state.hasInput('valid model'),true);
});

test('Hermes archive entry follows the connected server capability',async()=>{
 const {state,api}=createHarness([],'hermes');
 api.get=async()=>({chuckie_features:{archived_sessions:true}});
 await state.loadCapabilities();assert.equal(state.hermesArchivedSupported,true);
 api.get=async()=>({chuckie_features:{}});
 await state.loadCapabilities();assert.equal(state.hermesArchivedSupported,false);
});

test('returning to current sessions keeps an archived conversation open without adding it to the list',async()=>{
 const {state,api}=createHarness([],'hermes');
 state.showArchivedSessions=true;state.selectedId='archived';state.selected={id:'archived',archived:true};
 api.get=async path=>path.endsWith('/sessions')?{data:[{id:'current'}],has_more:false}:{session:{id:'archived',archived:true}};
 await state.toggleArchivedSessions(false);
 assert.equal(state.sessions.length,1);assert.equal(state.sessions[0].id,'current');assert.equal(state.selectedId,'archived');
});
