(function (scope) {
    'use strict';
    const finite = value => value !== null && value !== '' && value !== undefined && Number.isFinite(Number(value));
    const seconds = value => finite(value) && Number(value) > 0 && !Number.isNaN(new Date(Number(value) * 1000).getTime()) ? Number(value) : null;
    const count = value => finite(value) && Number(value) >= 0 ? Math.floor(Number(value)) : null;
    const plusDays = (date, amount) => new Date(date.getFullYear(),date.getMonth(),date.getDate()+amount,12);
    const time = stamp => seconds(stamp) ? new Date(stamp*1000).toLocaleString('zh-CN',{hour12:false}) : '时间未知';
    function normalize(workspace, response, now) {
        const usage=response?.usage || {};
        // The keyed Codex snapshot is authoritative; legacy snapshots may omit their ID.
        const legacy = usage.rateLimits;
        const legacyIsCodex = legacy && (legacy.limitId == null || legacy.limitId === '' || legacy.limitId === 'codex');
        const bucket = usage.rateLimitsByLimitId?.codex ?? (legacyIsCodex ? legacy : null);
        const quotaWindows = [bucket?.primary, bucket?.secondary];
        const windows = {};
        for (const [key, minutes] of [['weekly', 10080], ['fiveHour', 300]]) {
            const raw = quotaWindows.find(value => Number(value?.windowDurationMins) === minutes);
            const value = finite(raw?.usedPercent) ? Number(raw.usedPercent) : null;
            windows[key] = {end: seconds(raw?.resetsAt), duration: minutes * 60,
                remaining: value === null ? null : Math.max(0, Math.min(100, 100 - value))};
        }
        const reset = windows.weekly.end;
        const credits=usage.rateLimitResetCredits;
        const id=String(workspace.id), name=workspace.workspace_name || workspace.name || '工作空间';
        const knownCredits=Array.isArray(credits?.credits);
        const seen=new Set();
        const cards=(knownCredits?credits.credits:[]).filter(card=>{
            if (!card || card.status!=='available' || (seconds(card.expiresAt) && Number(card.expiresAt)<=now)) return false;
            const identity=String(card.id || '');if(identity && seen.has(identity))return false;if(identity)seen.add(identity);return true;
        }).map((card,index)=>({...card,key:`${id}:credit:${card.id || index}`,workspaceId:id,workspaceName:name,at:seconds(card.expiresAt),kind:'expiry'}));
        return {id,name,windows,plan:workspace.plan_type || bucket?.planType || '',remaining:windows.weekly.remaining,
            resetAt:reset,resetPassed:reset!==null && reset<=now,available:count(credits?.availableCount),applicable:count(credits?.applicableCount),
            cards,knownCredits,checkedAt:seconds(response?.checked_at)||seconds(usage.observed_at)||now,stale:false,error:'',loading:false};
    }
    function axisData(now, period, shift = 0) {
        const current = new Date(now * 1000);
        const startDate = period === 'weekly'
            ? new Date(current.getFullYear(), current.getMonth(), current.getDate() - 1 + shift * 14)
            : new Date(current.getFullYear(), current.getMonth(), current.getDate(), current.getHours() - 6 + shift * 24);
        const start = startDate.getTime() / 1000;
        const end = period === 'weekly' ? plusDays(startDate, 14).setHours(0,0,0,0) / 1000 : start + 86400;
        const ticks = Array.from({length: period === 'weekly' ? 14 : 12}, (_, index) => {
            const date = period === 'weekly' ? new Date(startDate.getFullYear(), startDate.getMonth(), startDate.getDate() + index)
                : new Date((start + index * 7200) * 1000);
            return {at: date.getTime() / 1000, label: period === 'weekly' ? `${date.getMonth()+1}/${date.getDate()}` : `${String(date.getHours()).padStart(2,'0')}:00`};
        });
        return {start, end, ticks, nowPosition: (now-start)/(end-start)*100};
    }
    function windowSegments(window, axis, now) {
        if (!window?.end) return [];
        const actual = {start: window.end-window.duration, end: window.end, estimated: false, ended: window.end <= now};
        const future = {start: window.end, end: window.end+window.duration, estimated: true};
        return (actual.ended ? [actual] : [actual,future]).filter(segment=>segment.end>axis.start && segment.start<axis.end).map(segment=>({
            ...segment, left: (Math.max(segment.start,axis.start)-axis.start)/(axis.end-axis.start)*100,
            width: (Math.min(segment.end,axis.end)-Math.max(segment.start,axis.start))/(axis.end-axis.start)*100
        }));
    }
    function options(api) {
        let controller=null, interval=null, routeListener=null, visibilityListener=null;
        const active=()=>scope.location?.hash.split('?')[0]==='#/codex-usage' && !scope.document?.hidden;
        return {
            data:()=>({rows:[],filter:'',loading:false,error:'',epoch:0,now:Math.floor(Date.now()/1000),lastLoaded:0,
                period:'weekly',rangeShift:0,detail:null}),
            computed:{
                visibleRows(){return this.rows.filter(row=>!this.filter||row.id===this.filter);},
                axis(){return axisData(this.now,this.period,this.rangeShift);},
                timelineRows(){return this.visibleRows.map(row=>({...row, window:row.windows?.[this.period],
                    segments:windowSegments(row.windows?.[this.period],this.axis,this.now),
                    markers:row.cards.filter(card=>card.at>=this.axis.start && card.at<this.axis.end).map(card=>({...card,position:(card.at-this.axis.start)/(this.axis.end-this.axis.start)*100}))}));},
                creditRows(){return this.visibleRows.flatMap(row=>row.cards.map(card=>({...card,available:row.available,applicable:row.applicable,stale:row.stale}))).sort((a,b)=>(a.at||Infinity)-(b.at||Infinity));},
                timezone(){return Intl.DateTimeFormat().resolvedOptions().timeZone || '设备本地时区';},
            },
            methods:{
                time,
                countText(value){return value===null?'未知':`${value} 张`;},
                remainingText(row,period='weekly'){const value=row.windows?.[period]?.remaining;return value==null?'未知':`${Math.round(value*10)/10}%`;},
                eventLabel(event){return event.kind==='reset'?(event.label || '周额度重置'):'重置卡到期';},
                currentState(id){const row=this.rows.find(r=>r.id===id);return row?.stale?'状态待刷新':row?.applicable==null?'使用条件未知':row.applicable>0?'当前符合使用条件':'当前不可用';},
                countdown(at){if(!at)return '到期时间未知';const minutes=Math.ceil((at-this.now)/60);if(minutes<=0)return '已到期';if(minutes<60)return `${minutes} 分钟后`;if(minutes<1440)return `${Math.floor(minutes/60)} 小时 ${minutes%60} 分钟后`;return `${Math.floor(minutes/1440)} 天 ${Math.floor(minutes%1440/60)} 小时后`;},
                choosePeriod(period){this.period=period;this.rangeShift=0;this.detail=null;},
                moveRange(step){this.rangeShift+=step;},
                goToday(){this.now=Math.floor(Date.now()/1000);this.rangeShift=0;},
                segmentDetail(row,segment){this.detail={workspaceId:row.id,workspaceName:row.name,kind:'reset',at:segment.end,startAt:segment.start,
                    estimated:segment.estimated,label:segment.estimated?'后续窗口（推算）':this.period==='weekly'?'每周配额窗口':'5 小时配额窗口',stale:row.stale};},
                openDetail(event){this.detail=event;},
                cancel(){this.epoch++;controller?.abort();controller=null;this.loading=false;this.rows=this.rows.map(row=>({...row,loading:false}));this.detail=null;},
                async refresh(){
                    controller?.abort();controller=new AbortController();const signal=controller.signal,epoch=++this.epoch;
                    this.now=Math.floor(Date.now()/1000);this.loading=true;this.error='';this.detail=null;
                    const get=path=>api.request(path,{signal});
                    try {
                        const list=await get('/api/codex/workspaces');if(epoch!==this.epoch)return;
                        const spaces=Array.isArray(list.data)?list.data:[];
                        const old=new Map(this.rows.map(row=>[row.id,row]));
                        this.rows=spaces.map(space=>({...normalize(space,null,this.now),...(old.get(String(space.id)) || {}),name:space.workspace_name||space.name||'工作空间',loading:true}));
                        if(this.filter && !this.rows.some(row=>row.id===this.filter))this.filter='';
                        await Promise.all(spaces.map(async space=>{
                            let result,detailError='';
                            try {
                                result=await get(`/api/codex/workspaces/${encodeURIComponent(space.id)}/rate-limit-resets`);
                                if(result.available===false)throw new Error(result.error || '工作空间用量不可用');
                            } catch(error) {
                                if(signal.aborted||epoch!==this.epoch)return;
                                detailError=error.status===404||error.status===501?'服务端暂不支持重置卡详情':'重置卡详情读取失败';
                                try{result=await get(`/api/codex/workspaces/${encodeURIComponent(space.id)}/usage?refresh=true`);if(result.available===false)throw new Error(result.error || '用量读取失败');}
                                catch(fallback){if(epoch!==this.epoch||signal.aborted)return;this.rows=this.rows.map(row=>row.id===String(space.id)?{...row,loading:false,stale:true,error:fallback.message||'用量读取失败，请重试'}:row);return;}
                            }
                            if(epoch!==this.epoch||signal.aborted)return;
                            const row=normalize(space,result,Math.floor(Date.now()/1000));row.error=detailError;
                            this.rows=this.rows.map(value=>value.id===row.id?row:value);
                        }));
                        if(epoch===this.epoch)this.lastLoaded=Math.floor(Date.now()/1000);
                    } catch(error){if(epoch===this.epoch&&!signal.aborted){this.error=error.status===404?'当前服务端尚不支持工作空间，请更新服务端。':error.message;this.rows=this.rows.map(row=>({...row,stale:true,loading:false}));}}
                    finally{if(epoch===this.epoch)this.loading=false;}
                }
            },
            mounted(){
                const vm=this;
                const sync=()=>{if(active()){if(!interval){vm.refresh();interval=setInterval(()=>{vm.now=Math.floor(Date.now()/1000);},30000);}}else{clearInterval(interval);interval=null;vm.cancel();}};
                routeListener=sync;visibilityListener=sync;scope.addEventListener('workspace-route-change',routeListener);scope.document.addEventListener('visibilitychange',visibilityListener);sync();
            },
            beforeUnmount(){this.cancel();clearInterval(interval);scope.removeEventListener('workspace-route-change',routeListener);scope.document.removeEventListener('visibilitychange',visibilityListener);}
        };
    }
    const exported={normalize,axisData,windowSegments,options};
    if(typeof module==='object' && module.exports){module.exports=exported;return;}
    const root=scope.document.getElementById('codex-usage-app');if(!root)return;
    const app=scope.Vue.createApp(options(scope.RemoteToolApi));app.use(scope.ViewUIPlus);app.mount(root);
})(typeof window==='object'?window:globalThis);
