"""Run a disposable Codex app server with a loopback-only Responses test double."""
import json, os, pathlib, subprocess, shutil, threading, time, http.server, sqlite3, sys, uuid, queue
root=pathlib.Path('work/trial').resolve()/uuid.uuid4().hex
h=root/'home';h.mkdir(parents=True)
class Provider(http.server.BaseHTTPRequestHandler):
 def log_message(self,*a):pass
 def do_GET(self): self.send_error(404)
 def do_POST(self):
  data=self.rfile.read(int(self.headers.get("Content-Length","0")))
  print("mock request",self.path,len(data),'is_resume',b'MCR-' in data,flush=True)
  if getattr(server,"hold",False):
   (h/".received").touch()
   time.sleep(15)
   return
  if getattr(server,"limited",False):
   self.send_response(429);self.send_header("Content-Type","application/json");self.end_headers()
   self.wfile.write(json.dumps(dict(error=dict(type="usage_limit_reached",message="Mock limit",plan_type="plus",resets_at=int(time.time())+10,resets_in_seconds=10))).encode())
   return
  if getattr(server,"one_turn",False):
   # Bound the test. The next autonomous turn hits a second simulated limit.
   server.limited=True
   server.one_turn=False
  self.send_response(200);self.send_header("Content-Type","text/event-stream");self.end_headers()
  def emit(t,**d):self.wfile.write(('event: '+t+'\ndata: '+json.dumps(dict(type=t,**d))+'\n\n').encode())
  rid='resp_'+uuid.uuid4().hex
  emit('response.created',response=dict(id=rid,status='in_progress'))
  emit('response.output_item.done',output_index=0,item=dict(id='msg_'+uuid.uuid4().hex,type='message',role='assistant',content=[dict(type='output_text',text='OK')]))
  emit('response.completed',response=dict(id=rid,status='completed',output=[]))
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider)
threading.Thread(target=server.serve_forever,daemon=True).start()
(h/'config.toml').write_text(f'''model = "gpt-5.4"
model_provider = "localtest"
[model_providers.localtest]
name = "Local test"
base_url = "http://127.0.0.1:{server.server_port}/v1"
wire_api = "responses"
requires_openai_auth = false
supports_websockets = false
''')
env={k:v for k,v in os.environ.items() if not k.startswith(('CODEX_','OPENAI_'))};env['CODEX_HOME']=str(h)
exe=shutil.which('codex')
if not exe: raise RuntimeError("codex.exe must be on PATH")
p=subprocess.Popen([exe,'app-server','--stdio'],cwd=root,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=open(root/'stderr','wb'))
q=queue.Queue()
def read():
 for line in p.stdout:q.put(json.loads(line))
threading.Thread(target=read,daemon=True).start()
def send(**kw):p.stdin.write(json.dumps(kw).encode()+b'\n');p.stdin.flush()
def wait(f,timeout=40):
 end=time.time()+timeout
 while True:
  m=q.get(timeout=max(.1,end-time.time()))
  if m.get('method')=='error':print(str(m)[:350])
  if f(m):return m
def call(i,m,args):
 send(id=i,method=m,params=args)
 a=wait(lambda m:m.get('id')==i)
 if 'error' in a:raise Exception(a['error'])
 return a['result']
def done():
 a=wait(lambda m:m.get('method')=='turn/completed')
 if a['params']['threadId']!=tid or a['params']['turn']['status']!='completed':
  raise RuntimeError('Expected a completed turn in the same test thread')
 print('finished',a['params']['turn']['status'],flush=True)
try:
 print(root,flush=True)
 call(1,'initialize',{'clientInfo':{'name':'resume_test','version':'1.0'}})
 send(method='initialized')
 tid=call(2,'thread/start',dict(cwd=str(root),threadSource='user',sandbox='read-only',approvalPolicy='never'))['thread']['id']
 call(3,'turn/start',dict(threadId=tid,input=[dict(type='text',text='test only',text_elements=[])]))
 done()
 time.sleep(1)
 print('locks',[f.name for f in (h/'thread-writer-locks').glob('*')],flush=True)
 goal_mode="--goal" in sys.argv
 if goal_mode:
  server.limited=True
  call(4,"thread/goal/set",dict(threadId=tid,objective="Local test only. Reply OK without tools.",origin="user",status="active",tokenBudget=100000))
  limited=wait(lambda m:m.get("method")=="turn/completed")["params"]["turn"]
  assert limited["status"]=="failed" and limited["error"]["codexErrorInfo"]=="usageLimitExceeded",limited
  time.sleep(1)
  initial=call(5,"thread/goal/get",dict(threadId=tid))["goal"]
  assert initial["status"]=="usageLimited"
  server.limited=False
  server.one_turn=True
  print("PASS real Codex goal stopped by simulated HTTP 429")
 cold="--cold" in sys.argv
 stopping="--stop" in sys.argv
 if cold:
  if not goal_mode:
   server.limited=True
   call(8,'turn/start',dict(threadId=tid,input=[dict(type='text',text='test limit',text_elements=[])]))
   failure=wait(lambda a:a.get("method")=="turn/completed")["params"]["turn"]
   assert failure['error']['codexErrorInfo']=='usageLimitExceeded'
   server.limited=False
   server.hold=stopping
  time.sleep(.5)
  p.stdin.close()
  p.wait(timeout=8)
  print("PASS original client closed")
 if len(sys.argv)>1:
  (h/'.isolated-test').touch()
  subprocess.run([str(pathlib.Path(sys.argv[1]).resolve()),('--cold-stop' if stopping else '--cold-goal' if goal_mode else '--cold') if cold else ('--goal' if goal_mode else '--trial'),str(h),tid],cwd=root,env=env,timeout=60,check=True)
 else:
  sub=subprocess.run([exe,'queue','--thread',tid,'--message','MCR-test'],cwd=root,env=env,timeout=15,capture_output=True)
  print(sub.returncode,sub.stdout[:200],sub.stderr[:200],flush=True)
 if not cold:done()
 if goal_mode and not cold:
  # Verify automatic follow-up, not just a status change or the queued prompt.
  followup=wait(lambda m:m.get('method')=='turn/completed')['params']
  assert followup['threadId']==tid and followup['turn']['error']['codexErrorInfo']=='usageLimitExceeded'
  final=call(6,"thread/goal/get",dict(threadId=tid))["goal"]
  for k in ("status","tokenBudget","createdAt","objective","threadId"):
   assert final[k]==initial[k],k
  print("PASS autonomous follow-up, original objective and budget retained")
 time.sleep(1)
 with sqlite3.connect(h/'thread_history_1.sqlite') as db:
  states=db.execute('select status from thread_turns where thread_id=? order by rollout_ordinal',(tid,)).fetchall()
 expected=[('failed',),('completed',)] if len(sys.argv)>1 else [('completed',),('completed',)]
 if cold:expected=[('completed',),('failed',),('completed',)]
 if stopping:
  assert states==[("completed",),("failed",),("interrupted",)],states
  print("PASS stopped by user",states)
  sys.exit(0)
 if goal_mode:expected=[('completed',),('failed',),('completed',),('failed',)]
 if states!=expected: raise RuntimeError(f'Unexpected test history: {states}')
 print('PASS same-thread delivery',states,flush=True)
finally:
 p.terminate(); server.shutdown()
