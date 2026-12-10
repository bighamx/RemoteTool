const assert=require('node:assert/strict');
const {test}=require('node:test');
const {createHarness}=require('./agent-send.test.cjs');
const receipt=()=>({status:'unknown',session_id:'session-1',run_id:'lost-run',admission_id:'admitted-old-turn',execution_generation:5});

test('a queued Hermes run exposes its native blocker without automatically acknowledging it',async()=>{
    const {state,api,options,posts}=createHarness([],'hermes');
    const run={run_id:'queued-run',status:'queued',session_id:'session-1',blocked_by:receipt()};
    api.get=async()=>run;
    await options.methods.loadStatus.call(state);
    assert.equal(state.activeRun,'queued-run');assert.equal(state.hermesRecovery.run_id,'lost-run');
    assert.equal(state.sendBlocked,true);assert.equal(posts.length,0);
});

test('explicit Hermes recovery uses the observed admission and generation, then reloads status',async()=>{
    const {state,api,context,posts,bodies}=createHarness([],'hermes');
    state.hermesRecovery=receipt();state.hermesRecoverySupported=true;
    state.openHermesRecovery();assert.equal(state.showHermesRecoveryConfirm,true);assert.equal(posts.length,0);
    state.showHermesRecoveryConfirm=false;await state.recoverHermesRun();assert.equal(posts.length,0);
    state.openHermesRecovery();
    api.post=async(path,body)=>{posts.push(path);bodies.push(body);return {status:'terminal',admission_id:body.admission_id,execution_generation:body.execution_generation};};
    let refreshed=0;state.loadStatus=async()=>refreshed++;state.loadHistory=async()=>{};state.stopEventStream=()=>{};
    await state.recoverHermesRun();
    assert.equal(posts[0],'/api/hermes/runs/lost-run/resolve-unknown');
    assert.equal(JSON.stringify(bodies[0]),JSON.stringify({admission_id:'admitted-old-turn',execution_generation:5}));
    assert.equal(refreshed,1);assert.equal(state.hermesRecovery,null);
});

test('failed or mismatched recovery acknowledgements retain the unknown state',async()=>{
    const {state,api,context}=createHarness([],'hermes');
    state.hermesRecovery=receipt();state.hermesRecoverySupported=true;state.openHermesRecovery();
    api.post=async()=>{throw new Error('HTTP 409');};
    await state.recoverHermesRun();assert.equal(state.hermesRecovery.run_id,'lost-run');assert.match(state.error,/恢复未确认/);
    api.post=async()=>({status:'terminal',admission_id:'other',execution_generation:5});
    state.openHermesRecovery();
    await state.recoverHermesRun();assert.equal(state.hermesRecovery.run_id,'lost-run');assert.equal(state.hermesRecoveryBusy,false);
});

test('legacy servers and incomplete native receipts do not offer an invalid recovery action',()=>{
    const {state}=createHarness([],'hermes');state.hermesRecovery=receipt();
    assert.equal(state.canRecoverHermesRun(),false);state.hermesRecoverySupported=true;
    assert.equal(state.canRecoverHermesRun(),true);state.hermesRecovery.execution_generation=null;
    assert.equal(state.canRecoverHermesRun(),false);
});

test('a turn settled elsewhere closes a stale confirmation without submitting recovery',async()=>{
    const {state,posts}=createHarness([],'hermes');state.hermesRecovery=receipt();state.hermesRecoverySupported=true;
    state.openHermesRecovery();state.hermesRecovery=null;
    await state.recoverHermesRun();assert.equal(state.showHermesRecoveryConfirm,false);assert.equal(posts.length,0);
    assert.match(state.error,/执行状态已变化/);
});
