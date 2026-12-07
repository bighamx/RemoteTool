const {test}=require('node:test');
const assert=require('node:assert/strict');
const usage=require('../../WebApplication/wwwroot/js/codex-usage.js');
const payload={available:true,usage:{rateLimits:{secondary:{windowDurationMins:10080,usedPercent:100,resetsAt:200}},rateLimitResetCredits:{availableCount:2,applicableCount:0,credits:[{id:'valid',status:'available',expiresAt:300},{id:'expired',status:'available',expiresAt:50},{id:'used',status:'used',expiresAt:400}]}}};
test('quota zero remains known and current eligibility differs from inventory',()=>{
 const row=usage.normalize({id:'one'},payload,100);
 assert.equal(row.remaining,0);assert.equal(row.available,2);assert.equal(row.applicable,0);
 assert.equal(row.cards.length,1);assert.equal(usage.normalize({id:'unknown'},null,100).remaining,null);
});
test('time axis has proportional local-date ticks and supports both quota periods',()=>{
 const now=Date.now()/1000;
 const weekly=usage.axisData(now,'weekly');
 assert.equal(weekly.ticks.length,14);
 assert.equal(new Date(weekly.start*1000).getHours(),0);
 assert.ok(weekly.nowPosition>0 && weekly.nowPosition<100);
 const short=usage.axisData(now,'fiveHour');
 assert.equal(short.end-short.start,86400);
 assert.equal(short.ticks.length,12);
 assert.equal(short.ticks[1].at-short.ticks[0].at,7200);
 assert.equal(usage.axisData(now,'weekly',1).start,weekly.end);
});
test('actual and inferred windows clip at viewport edges without forecasting elapsed snapshots',()=>{
 const axis={start:100,end:300};
 const spans=usage.windowSegments({end:200,duration:200},axis,150);
 assert.deepEqual(spans.map(s=>[s.left,s.width,s.estimated]),[[0,50,false],[50,50,true]]);
 assert.equal(usage.windowSegments({end:200,duration:200},axis,250).length,1);
 assert.equal(usage.windowSegments(null,axis,150).length,0);
});
test('failed workspace retains prior data and successful workspace still refreshes',async()=>{
 const config=usage.options({request:async path=>{
  if(path.endsWith('/workspaces'))return {data:[{id:'one'},{id:'two'}]};
  if(path.includes('/two/'))throw new Error('offline');
  return payload;
 }});
 const vm=Object.assign(config.data(),config.methods);
 vm.rows=[usage.normalize({id:'two'},payload,100)];
 await vm.refresh();
 assert.equal(vm.rows.find(row=>row.id==='one').remaining,0);
 assert.equal(vm.rows.find(row=>row.id==='two').remaining,0);
 assert.equal(vm.rows.find(row=>row.id==='two').stale,true);
 assert.equal(vm.loading,false);
});

const window = (windowDurationMins, usedPercent, resetsAt) => ({windowDurationMins, usedPercent, resetsAt});
const normalizeLimits = limits => usage.normalize({id:'one'}, {usage:limits}, 100);

test('keyed Codex snapshot never fills a missing window from legacy or another bucket',()=>{
 const row=normalizeLimits({
  rateLimits:{limitId:'codex',primary:window(300,60,200)},
  rateLimitsByLimitId:{
   other:{primary:window(300,85,300),secondary:window(10080,75,800)},
   codex:{secondary:window(10080,20,700)}
  }
 });
 assert.deepEqual(row.windows.fiveHour,{end:null,duration:18000,remaining:null});
 assert.deepEqual(row.windows.weekly,{end:700,duration:604800,remaining:80});
 assert.equal(row.remaining,80);
 assert.equal(row.resetAt,700);
});

test('keyed-only windows use durations and keep absent fields distinct from zero remaining',()=>{
 const row=normalizeLimits({rateLimitsByLimitId:{codex:{
  primary:window(10080,100),secondary:window(300,null,200)
 }}});
 assert.deepEqual(row.windows.weekly,{end:null,duration:604800,remaining:0});
 assert.deepEqual(row.windows.fiveHour,{end:200,duration:18000,remaining:null});
 assert.equal(row.remaining,0);
 assert.equal(row.resetAt,null);
});

test('legacy-only Codex compatibility does not admit explicitly unrelated snapshots',()=>{
 const secondary=window(10080,20,400);
 assert.equal(normalizeLimits({rateLimits:{secondary}}).remaining,80);
 assert.equal(normalizeLimits({rateLimits:{limitId:'codex',secondary}}).remaining,80);
 assert.equal(normalizeLimits({rateLimits:{limitId:'other',secondary},rateLimitsByLimitId:{other:{secondary}}}).remaining,null);
 assert.equal(normalizeLimits({rateLimitsByLimitId:{other:{secondary}}}).remaining,null);
});
