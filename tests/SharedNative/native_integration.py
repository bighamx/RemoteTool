"""Real native binary + shared worker + bridge. All conversations and provider data are isolated."""
import argparse, binascii, datetime, hashlib, http.server, json, os, queue, secrets, socket, struct, subprocess, sys, threading, time, urllib.request, urllib.error, uuid, zlib
from pathlib import Path
from websockets.sync.client import connect

parser=argparse.ArgumentParser();parser.add_argument('--codex',required=True);parser.add_argument('--assembly',required=True);parser.add_argument('--workdir',required=True)
parser.add_argument('--desktop')
args=parser.parse_args();root=Path(args.workdir).resolve();root.mkdir(parents=True,exist_ok=True)
home=root/'home';home.mkdir(exist_ok=True);state=root/'bridge';state.mkdir(exist_ok=True)
shared=root/'home/remotetool-native';shared.mkdir(exist_ok=True)
def free_port():
    with socket.socket() as value:value.bind(('127.0.0.1',0));return value.getsockname()[1]
provider_requests=[]
class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def do_GET(self):
        body=json.dumps({'data':[{'id':'fixture','object':'model','context_window':128000}]}).encode();self.send_response(200);self.send_header('Content-Type','application/json');self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
    def do_POST(self):
        body=json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        provider_requests.append(body)
        ident='resp_'+uuid.uuid4().hex;item='msg_'+uuid.uuid4().hex
        message={'id':item,'type':'message','role':'assistant','status':'completed','content':[{'type':'output_text','text':'shared-native-ok','annotations':[]}]}
        response={'id':ident,'object':'response','created_at':int(time.time()),'status':'completed','model':'fixture','output':[message],'usage':{'input_tokens':100,'output_tokens':10,'total_tokens':110,'input_tokens_details':{'cached_tokens':0},'output_tokens_details':{'reasoning_tokens':0}}}
        events=[{'type':'response.created','response':{**response,'output':[],'status':'in_progress'}},
          {'type':'response.output_item.added','output_index':0,'item':{**message,'status':'in_progress','content':[]}},
          {'type':'response.output_text.delta','output_index':0,'content_index':0,'item_id':item,'delta':'shared-native-ok'},
          {'type':'response.output_item.done','output_index':0,'item':message},{'type':'response.completed','response':response}]
        data=''.join('event: '+e['type']+'\ndata: '+json.dumps(e)+'\n\n' for e in events).encode()
        self.send_response(200);self.send_header('Content-Type','text/event-stream');self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data)
provider=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider);threading.Thread(target=provider.serve_forever,daemon=True).start()
catalog=root/'models.json'
catalog.write_text(json.dumps({'models':[{'slug':'fixture','display_name':'fixture','description':'Isolated model fixture','base_instructions':'Respond using the isolated provider.','default_reasoning_level':'medium','supported_reasoning_levels':[{'effort':'medium','description':'medium'}],'shell_type':'unified_exec','visibility':'list','supported_in_api':True,'priority':0,'supports_reasoning_summaries':True,'default_reasoning_summary':'auto','support_verbosity':False,'truncation_policy':{'mode':'bytes','limit':10000},'context_window':128000,'max_context_window':128000,'effective_context_window_percent':95,'experimental_supported_tools':[],'input_modalities':['text','image']}]}),encoding='utf-8')
configuration=f'model = "fixture"\nmodel_provider = "research"\nmodel_catalog_json = {json.dumps(str(catalog))}\n[model_providers.research]\nname = "Shared native isolated provider"\nbase_url = "http://127.0.0.1:{provider.server_port}/v1"\nwire_api = "responses"\nsupports_websockets = false\n'
configuration+=f'\n[model_providers.research-two]\nname = "Second isolated provider"\nbase_url = "http://127.0.0.1:{provider.server_port}/v1"\nwire_api = "responses"\nsupports_websockets = false\n'
(home/'config.toml').write_text(configuration,encoding='utf-8')
port=free_port();token=secrets.token_urlsafe(48);bridge_token=secrets.token_urlsafe(48)
shared_config=shared/'connection.json';shared_config.write_text(json.dumps({'enabled':True,'home':str(home),'url':f'http://127.0.0.1:{port}/','port':port,'token':token,'executable':str(Path(args.codex).resolve())}),encoding='utf-8')
bridge_config=state/'connection.json';bridge_config.write_text(json.dumps({'token':bridge_token,'home':str(home),'executable':str(Path(args.codex).resolve()),'state_folder':str(state),'account_store':str(root/'accounts'),'working_directory':str(root/'work'),'attachments':str(root/'attachments')}),encoding='utf-8')
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}));worker=bridge=desktop=None;clients=[];checks=0
def check(condition,message):
    global checks
    assert condition,message;checks+=1;print('PASS:',message,flush=True)
def http(port,path,body=None,auth=token):
    headers={'Authorization':'Bearer '+auth,'Content-Type':'application/json','Idempotency-Key':uuid.uuid4().hex}
    request=urllib.request.Request(f'http://127.0.0.1:{port}/'+path,data=None if body is None else json.dumps(body).encode(),headers=headers)
    try:
        with opener.open(request,timeout=40) as response:return response.status,json.load(response)
    except urllib.error.HTTPError as error:return error.code,json.load(error)
def wait_ready(getter):
    until=time.monotonic()+25
    while time.monotonic()<until:
        try:
            result=getter()
            if result:return result
        except (OSError,urllib.error.URLError,json.JSONDecodeError):pass
        time.sleep(.1)
    raise TimeoutError('isolated service readiness')
class Client:
    def __init__(self):
        self.ws=connect(f'ws://127.0.0.1:{port}/rpc',additional_headers={'Authorization':'Bearer '+token},proxy=None,max_size=16*1024*1024);self.seq=0;self.events=[];clients.append(self)
        assert 'result' in self.call('initialize',{'clientInfo':{'name':'shared-native-isolated-test','version':'1'},'capabilities':{'experimentalApi':True}})
        self.ws.send(json.dumps({'method':'initialized'}))
    def call(self,method,params):
        self.seq+=1;ident=self.seq;self.ws.send(json.dumps({'id':ident,'method':method,'params':params}))
        until=time.monotonic()+30
        while time.monotonic()<until:
            row=json.loads(self.ws.recv(timeout=30))
            if row.get('id')==ident:return row
            self.events.append(row)
        raise TimeoutError(method)
    def finish(self):
        until=time.monotonic()+20
        while time.monotonic()<until:
            row=json.loads(self.ws.recv(timeout=20));self.events.append(row)
            if row.get('method')=='turn/completed':return row['params']['turn']
        raise TimeoutError('native turn completion')
    def close(self):self.ws.close()
assembly=str(Path(args.assembly).resolve())
def start_bridge():return subprocess.Popen(['dotnet',assembly,'--codex-bridge',str(bridge_config)],stdout=(root/'bridge.log').open('a'),stderr=subprocess.STDOUT)
try:
    worker=subprocess.Popen(['dotnet',assembly,'--codex-shared-host',str(shared_config)],stdout=(root/'worker.log').open('a'),stderr=subprocess.STDOUT)
    health=wait_ready(lambda:http(port,'health')[1] if worker.poll() is None else None);check(health['ready'],'managed native worker starts with the actual binary')
    native_pid=health['native_pid'];a=Client()
    created=a.call('thread/start',{'cwd':str(root),'model':'fixture','modelProvider':'research','sandbox':'read-only','approvalPolicy':'never'})
    assert 'result' in created,created.get('error');sid=created['result']['thread']['id']
    started=a.call('turn/start',{'threadId':sid,'input':[{'type':'text','text':'Isolated shared native transport test.'}]});assert 'result' in started,started.get('error')
    completed=a.finish();check(completed['status']=='completed','real native turn completes through the isolated Responses provider')
    b=Client();resumed=b.call('thread/resume',{'threadId':sid,'modelProvider':'research'});check('result' in resumed,'second connection resumes the same native thread without writer conflict')
    command=b.call('command/exec',{'command':['cmd.exe','/d','/c','echo shared-native-command-ok'],'cwd':str(root),'sandboxPolicy':{'type':'dangerFullAccess'}})
    check(command.get('result',{}).get('exitCode')==0 and 'shared-native-command-ok' in command['result'].get('stdout',''),'native command tool executes through the shared gateway')
    process_handle='fixture-background'
    spawned=b.call('process/spawn',{'command':[sys.executable,'-c','import time; time.sleep(1.5)'],'cwd':str(root),'processHandle':process_handle,'streamStdin':False,'streamStdoutStderr':False,'tty':False,'timeoutMs':5000})
    assert 'result' in spawned,spawned.get('error')
    denied,_=http(port,'reload',{})
    check(denied==409,'native background process prevents an otherwise idle service reload')
    until=time.monotonic()+10
    while time.monotonic()<until:
        event=json.loads(b.ws.recv(timeout=10));b.events.append(event)
        if event.get('method')=='process/exited' and event.get('params',{}).get('processHandle')==process_handle:
            check(event['params']['exitCode']==0,'background process completes normally without being interrupted');break
    else:raise TimeoutError('native background process completion')
    b.close();check('result' in a.call('thread/read',{'threadId':sid,'includeTurns':False}),'disconnecting one client preserves the other client and native process')
    if args.desktop:
        profile=root/'desktop-profile';profile.mkdir(exist_ok=True)
        desktop_env=os.environ.copy();desktop_env['CODEX_HOME']=str(home);desktop_env['CODEX_ELECTRON_USER_DATA_PATH']=str(profile)
        desktop_env['CODEX_APP_SERVER_WS_URL']=f'ws://127.0.0.1:{port}/desktop';desktop_env.pop('CODEX_APP_SERVER_FORCE_CLI',None);desktop_env.pop('ELECTRON_RUN_AS_NODE',None)
        desktop=subprocess.Popen([args.desktop,'--user-data-dir='+str(profile)],env=desktop_env,stdout=(root/'desktop.log').open('a'),stderr=subprocess.STDOUT)
        connected=wait_ready(lambda:http(port,'health')[1].get('desktop_connections',0)>0)
        check(connected,'installed desktop passes OS process identity checks and connects without debug flags or bearer injection')
        def desktop_settled():
            health=http(port,'health')[1]
            return health.get('desktop_connections',0)>0 and not health.get('pending_configuration',True)
        wait_ready(desktop_settled)
        tool_result=queue.Queue()
        def desktop_tools():
            try:
                name='RemoteTool-CodexTools-'+hashlib.sha256(str(home).encode()).hexdigest()[:24]
                with open('\\\\.\\pipe\\'+name,'r+b',buffering=0) as pipe:
                    data=json.dumps({'jsonrpc':'2.0','id':101,'method':'tools/list','params':{'threadStartKind':'all'}}).encode()
                    pipe.write(struct.pack('<I',len(data))+data)
                    def exact(size):
                        result=b''
                        while len(result)<size:
                            chunk=pipe.read(size-len(result))
                            if not chunk:raise EOFError('desktop tools pipe closed')
                            result+=chunk
                        return result
                    length=struct.unpack('<I',exact(4))[0];tool_result.put(json.loads(exact(length)))
            except Exception as error:tool_result.put({'error':{'type':type(error).__name__}})
        threading.Thread(target=desktop_tools,daemon=True).start()
        tools=tool_result.get(timeout=12)
        check(len(tools.get('result',{}).get('tools',[]))>0,'stable MCP pipe resolves the correct connected desktop and reads its native tool catalog')
    bridge=start_bridge()
    bridge_port=wait_ready(lambda:json.loads((state/'status.json').read_text())['port'] if (state/'status.json').exists() else None)
    def shared_bridge_ready():
        # Desktop startup can legitimately refresh config and cause an idle native reload.
        # Exercise the normal read entry point, then require an eventually consistent ready snapshot.
        status,_=http(bridge_port,f'sessions/{sid}',auth=bridge_token)
        if status!=200:return None
        bridge_health=http(bridge_port,'health',auth=bridge_token)[1];native_health=http(port,'health')[1]
        if bridge_health.get('ready') and native_health.get('ready') and not native_health.get('pending_configuration') and bridge_health.get('cli_pid')==native_health.get('native_pid'):
            return bridge_health
        return None
    ready=wait_ready(shared_bridge_ready);native_pid=ready['cli_pid'];check(ready['shared_native'],'actual RemoteTool bridge connects to the existing native process')
    status,history=http(bridge_port,f'sessions/{sid}/messages',auth=bridge_token)
    check(status==200 and any(row.get('content')=='shared-native-ok' for row in history.get('data',[])),'bridge history uses the same authoritative native conversation')
    attachment_dir=root/'attachments'/sid;attachment_dir.mkdir(parents=True,exist_ok=True)
    document=attachment_dir/'fixture.txt';document.write_text('isolated-attachment-data',encoding='utf-8')
    def chunk(kind,data):return struct.pack('>I',len(data))+kind+data+struct.pack('>I',binascii.crc32(kind+data)&0xffffffff)
    image=attachment_dir/'fixture.png'
    image.write_bytes(bytes([137,80,78,71,13,10,26,10])+chunk(b'IHDR',struct.pack('>IIBBBBB',2,2,8,2,0,0,0))+chunk(b'IDAT',zlib.compress((bytes([0,255,0,0,255,0,0]))*2))+chunk(b'IEND',b''))
    status,run=http(bridge_port,'runs',{'session_id':sid,'input':'Second isolated message through RemoteTool.','attachment_paths':[str(document),str(image)]},auth=bridge_token)
    assert status==200,run
    until=time.monotonic()+25;result={}
    while time.monotonic()<until:
        _,result=http(bridge_port,'runs/'+run['run_id'],auth=bridge_token)
        if result.get('status') in ['completed','failed','interrupted']:break
        time.sleep(.1)
    check(result.get('status')=='completed' and 'shared-native-ok' in result.get('output',''),'bridge message sending and native event lifecycle complete on the shared host')
    def input_types(value):
        if isinstance(value,dict):return ({str(value['type'])} if 'type' in value else set()).union(*(input_types(v) for v in value.values()))
        if isinstance(value,list):return set().union(*(input_types(v) for v in value))
        return set()
    print('Fixture provider input metadata:',[{'model':r.get('model'),'types':sorted(input_types(r.get('input',[]))),'document_reference':'fixture.txt' in json.dumps(r.get('input',[]))} for r in provider_requests],flush=True)
    print('Fixture image diagnostics:',[c.get('text','')[-500:] for r in provider_requests for row in r.get('input',[]) if isinstance(row,dict) and row.get('role')=='user' for c in row.get('content',[]) if isinstance(c,dict) and ('image' in c.get('text','').lower() or 'png' in c.get('text','').lower())],flush=True)
    check(any("fixture.txt" in json.dumps(request.get("input",[])) and "input_image" in json.dumps(request.get("input",[])) for request in provider_requests),"text attachment references and local images reach the actual native provider")
    status,native_queue=http(bridge_port,f'sessions/{sid}/queue',auth=bridge_token)
    check(status==200 and native_queue.get('mode')=='native','shared server writer ownership does not hide the native queue')
    event_request=urllib.request.Request(f'http://127.0.0.1:{bridge_port}/runs/{run["run_id"]}/events',headers={'Authorization':'Bearer '+bridge_token})
    with opener.open(event_request,timeout=10) as event_response:events=event_response.read().decode()
    check('run.completed' in events,'shared bridge exposes the completed native lifecycle through SSE')
    d=Client();second=d.call('thread/start',{'cwd':str(root),'model':'fixture','modelProvider':'research-two','sandbox':'read-only','approvalPolicy':'never'})
    assert 'result' in second,second.get('error');second_id=second['result']['thread']['id']
    d.call('turn/start',{'threadId':second_id,'input':[{'type':'text','text':'Persist second isolated provider thread.'}]});d.finish()
    check(second['result']['thread']['modelProvider']=='research-two','one native service supports threads with different explicit providers')
    status,second_run=http(bridge_port,'runs',{'session_id':second_id,'input':'Resume the second isolated provider through RemoteTool.'},auth=bridge_token)
    assert status==200,second_run
    until=time.monotonic()+25
    while time.monotonic()<until:
        _,second_result=http(bridge_port,'runs/'+second_run['run_id'],auth=bridge_token)
        if second_result.get('status') in ['completed','failed','interrupted']:break
        time.sleep(.1)
    check(second_result.get('status')=='completed','bridge preserves per-thread provider routing on the shared native process')
    d.close()
    wait_ready(lambda:not http(port,'health')[1].get('pending_configuration',True))
    native_pid=http(port,'health')[1]['native_pid']
    bridge.terminate();bridge.wait(timeout=10);bridge=None
    check(http(port,'health')[1]['native_pid']==native_pid,'bridge shutdown does not terminate the native service')
    if desktop and desktop.poll() is None:
        subprocess.run(['taskkill','/PID',str(desktop.pid),'/T','/F'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL);desktop.wait(timeout=10);desktop=None
    worker.terminate();worker.wait(timeout=10)
    worker=subprocess.Popen(['dotnet',assembly,'--codex-shared-host',str(shared_config)],stdout=(root/'worker.log').open('a'),stderr=subprocess.STDOUT)
    recovered=wait_ready(lambda:http(port,'health')[1] if worker.poll() is None else None)
    check(recovered['native_pid']==native_pid,'worker recovery adopts its verified surviving native process instead of creating a competing writer')
    transition=uuid.uuid4().hex
    status,held=http(port,'quiesce',{'transition_id':transition})
    held_health=http(port,'health')[1]
    check(status==200 and held_health['paused'] and not held_health['ready'],'credential transition stops the old idle native process before any credential change')
    denied,_=http(port,'release',{})
    check(denied==409,'another connection cannot prematurely release the credential transition')
    status,reloaded=http(port,'reload',{'transition_id':transition})
    check(status==200 and reloaded.get('reloaded'),'idle native service safely reloads')
    check(http(port,'health')[1]['native_pid']!=native_pid,'reload actually replaces the owned native process')
    c=Client();check('result' in c.call('thread/resume',{'threadId':sid,'modelProvider':'research'}),'conversation survives the native process reload')
    c.close();print(f'{checks} actual-native integration checks passed; all data isolated at {root}',flush=True)
finally:
    if desktop and desktop.poll() is None:subprocess.run(['taskkill','/PID',str(desktop.pid),'/T','/F'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL);desktop.wait(timeout=10)
    for client in clients:
        try:client.close()
        except Exception:pass
    if bridge and bridge.poll() is None:bridge.terminate();bridge.wait(timeout=10)
    if worker and worker.poll() is None:
        try:http(port,'shutdown',{})
        except Exception:pass
        try:worker.wait(timeout=10)
        except subprocess.TimeoutExpired:
            subprocess.run(['taskkill','/PID',str(worker.pid),'/T','/F'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    provider.shutdown()
