using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    internal async Task<IReadOnlyList<DirectRunSubmission>> ListAsync(CancellationToken ct)
    {
        var result=await ssh.RunAsync("python3 -",ct,PythonParameters(new { project=ProjectRoot, home=DirectHome, identity=ProjectIdentity })+List);
        Require(result,"Не удалось прочитать историю SSH-запусков.");
        return (JsonSerializer.Deserialize<DirectRunSubmission[]>(result.Output)??[]).Where(ValidSubmission).ToArray();
    }
    private bool ValidSubmission(DirectRunSubmission submission) => submission.Version==1 && Guid.TryParseExact(submission.Id,"D",out _) &&
        (submission.Root==ProjectRoot+"/"+submission.Id ||
         submission.Root.StartsWith(DirectHome+"/",StringComparison.Ordinal) &&
         System.Text.RegularExpressions.Regex.IsMatch(submission.Root[(DirectHome.Length+1)..],@"^[^/]+/\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d+)?$")) &&
        !submission.Root.Split('/').Any(part=>part is "." or "..") && submission.ConfigurationPath.StartsWith(submission.Root+"/workspace/",StringComparison.Ordinal) &&
        !submission.ConfigurationPath.Split('/').Any(part=>part is "." or "..") && submission.PolicyPath==submission.Root+"/policy.json";

    internal async Task<DirectRunObservation> ReadAsync(DirectRunSubmission submission,CancellationToken ct)
    {
        if(!ValidSubmission(submission)) throw new IOException("SSH-запуск не принадлежит выбранному проекту.");
        var result=await ssh.RunAsync("python3 -",ct,PythonParameters(new { root=submission.Root, config=submission.ConfigurationPath, project=ProjectRoot, identity=ProjectIdentity })+Read);
        Require(result,"Не удалось прочитать состояние SSH-запуска.");
        using var document=JsonDocument.Parse(result.Output);
        var data=document.RootElement;
        RemoteRun? run=null;
        if(data.TryGetProperty("run",out var value) && value.ValueKind==JsonValueKind.Object)
            run=ParseRun(submission,value.GetProperty("id").GetString()!,value.GetProperty("root").GetString()!,value.GetProperty("plan").GetString()!,value.GetProperty("state").GetString()!);
        return new(submission,run,data.GetProperty("console").GetString()??"",data.TryGetProperty("exit",out var exit)&&exit.ValueKind==JsonValueKind.Number?exit.GetInt32():null,data.GetProperty("active").GetBoolean());
    }
    internal static RemoteRun ParseRun(DirectRunSubmission submission,string id,string root,string planJson,string stateJson)
    {
        var expected=submission.ConfigurationPath[..submission.ConfigurationPath.LastIndexOf('/')]+"/build/v8-ci/"+id;
        if(!Guid.TryParseExact(id,"D",out _) || root!=expected) throw new IOException("Некорректный каталог SSH-запуска.");
        using var state=JsonDocument.Parse(stateJson);
        using var planDocument=JsonDocument.Parse(planJson);
        StrictJson.RequireUniqueKeys(state.RootElement); StrictJson.RequireUniqueKeys(planDocument.RootElement);
        var plan=CliPlan.Parse(planJson);
        var planned=plan.ToDictionary(stage=>stage.Id,StringComparer.Ordinal);
        var record=state.RootElement;
        var phase=record.GetProperty("lifecycle").GetProperty("phase").GetString()??"";
        if(phase is not ("running" or "cleanup-pending" or "terminalizing" or "terminal")) throw new IOException("Некорректное состояние SSH-запуска.");
        var stages=new List<ObservedStage>();
        foreach(var stage in record.GetProperty("states").EnumerateObject())
        {
            if(!planned.ContainsKey(stage.Name) || !ManagedHistoryIdentity.SafeComponent(stage.Name)) throw new IOException("Неизвестный этап SSH-запуска.");
            stages.Add(new(stage.Name,stage.Value.GetProperty("state").GetString()??"",[],null));
        }
        var logs=new Dictionary<string,string>(StringComparer.Ordinal);
        if(record.TryGetProperty("stage_logs",out var metadata))
            foreach(var log in metadata.EnumerateObject())
            {
                var name=log.Value.GetProperty("relative_path").GetString()??"";
                var stem=log.Name.ToLowerInvariant().Replace('.','_');
                var suffix=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(log.Name)))[..12];
                if(!planned.TryGetValue(log.Name,out var stage) || log.Value.GetProperty("step_id").GetString()!=log.Name ||
                    log.Value.GetProperty("plan_position").GetInt32()!=stage.Order-1 ||
                    name!=stem+".log" && name!=stem+"__"+suffix+".log" || logs.Values.Contains(name))
                    throw new IOException("Некорректный журнал этапа SSH-запуска.");
                logs.Add(log.Name,name);
            }
        return new(root,id,submission.Id,phase,record.TryGetProperty("terminal_exit",out var terminal)?terminal.GetString():null,stages.OrderBy(stage=>planned[stage.Id].Order).ToArray())
        { Plan=plan,PlanJson=planJson,StateJson=stateJson,Logs=logs,
          StartedAt=record.TryGetProperty("started_unix_ms",out var started)&&started.TryGetInt64(out var ms)&&ms>0?DateTimeOffset.FromUnixTimeMilliseconds(ms):null };
    }
    internal async Task CancelAsync(DirectRunSubmission submission,CancellationToken ct)
    {
        if(!ValidSubmission(submission)) throw new IOException("SSH-запуск не принадлежит выбранному проекту.");
        var result=await ssh.RunAsync("python3 -",ct,PythonParameters(new { root=submission.Root, project=ProjectRoot, identity=ProjectIdentity })+Cancel);
        Require(result,"Не удалось передать отмену SSH-запуску. Состояние процесса необходимо перепроверить.");
    }
    private const string Common="""
import pathlib,os
def physical(path):
 path=pathlib.Path(path)
 if str(path.resolve(strict=True))!=str(path): raise RuntimeError('redirected path')
 return path
def read(path,limit=1048576):
 path=physical(path)
 if not path.is_file() or path.stat().st_size>limit: raise RuntimeError('invalid file')
 return path.read_text()
def owned(root):
 project=physical(root.parent)
 if str(project)!=p['project']:
  if json.loads(read(project/'.project.json')).get('identity')!=p['identity']: raise RuntimeError('foreign project')
 return root

def alive(root):
 try:
  process=json.loads(read(root/'process.json')); stat=pathlib.Path('/proc')/str(process['pid'])/'stat'
  return stat.exists() and stat.read_text().split(') ',1)[1].split()[19]==process['start']
 except (FileNotFoundError,KeyError,ValueError): return False
""";
    private static readonly string List=Common+"\n"+"""
project=pathlib.Path(p['project']); result=[]; candidates=[]
projects=[project] if project.exists() else []
home=pathlib.Path(p['home'])
if home.exists():
 physical(home)
 for candidate in home.iterdir():
  if not candidate.is_dir() or candidate.is_symlink() or candidate==project: continue
  try:
   if json.loads(read(candidate/'.project.json')).get('identity')==p['identity']: projects.append(candidate)
  except (ValueError,OSError,RuntimeError): continue
if projects:
 for project in projects: physical(project)
 for folder in (folder for project in projects for folder in project.iterdir()):
  try:
   if not folder.is_dir(): continue
   physical(folder)
   entry=json.loads(read(folder/'submission.json')); entry.pop('Summary',None)
   config=pathlib.Path(entry.get('ConfigurationPath',''))
   if entry.get('Root')!=str(folder) or not config.is_relative_to(folder/'workspace'): continue
   submitted=entry.get('SubmittedUnixMs',0)
   if not isinstance(submitted,int) or isinstance(submitted,bool): continue
   candidates.append((submitted,folder,config,entry))
  except (ValueError,OSError,RuntimeError,TypeError,AttributeError): continue
# Apply retention after ordering metadata from both layouts, before expensive run enrichment.
for _,folder,config,entry in sorted(candidates,key=lambda value:value[0],reverse=True)[:128]:
 import uuid
 runs=config.parent/'build/v8-ci'; state=None
 try:
  if runs.exists():
   physical(runs)
   for run in runs.iterdir():
    if not run.is_dir(): continue
    try:
     if str(uuid.UUID(run.name))!=run.name: continue
     physical(run); state=json.loads(read(run/'run.json'))
     phase=state.get('lifecycle',{}).get('phase'); terminal=state.get('terminal_exit')
     active=alive(folder)
     if (folder/'exit.json').exists() or not active:
      if phase!='terminal': phase='terminal'; terminal='infra'
     duration=state.get('duration_ms')
     if active and phase!='terminal' and isinstance(state.get('started_unix_ms'),int):
      import time
      duration=max(0,int(time.time()*1000)-state['started_unix_ms'])
     sizes=[v.get('size') for v in state.get('artifacts',{}).values() if isinstance(v,dict)]
     entry['Summary']={'Phase':phase,'Terminal':terminal,'StartedUnixMs':state.get('started_unix_ms'),
      'DurationMs':duration,'ArtifactsBytes':sum(v for v in sizes if isinstance(v,int) and v>=0),
      'RunId':run.name,'RunRoot':str(run),'ExecutionImage':state.get('docker_identity',{}).get('image_id')}
     break
    except (ValueError,OSError,RuntimeError,TypeError,AttributeError): continue
 except (OSError,RuntimeError): pass
 result.append(entry)
print(json.dumps(result))
""";
    private static readonly string Read=Common+"\n"+"""
root=owned(physical(p['root'])); config=physical(p['config'])
active=alive(root); result={'console':'','active':active}
for name in ['stderr.log','bootstrap.log']:
 path=root/name
 if path.exists():
  with open(physical(path),'rb') as stream:
   stream.seek(max(0,path.stat().st_size-65536)); result['console']+=stream.read(65536).decode('utf-8',errors='replace')
if (root/'exit.json').exists(): result['exit']=json.loads(read(root/'exit.json'))['exit']; result['active']=False
elif not active and (root/'process.json').exists():
 result['exit']=3
 result['console']+='\nПроцесс SSH-запуска завершился без подтверждённого результата. Проверьте журнал и состояние ресурсов на сервере.\n'
runs=config.parent/'build/v8-ci'
if runs.exists():
 physical(runs)
 for folder in runs.iterdir():
  import uuid
  try:
   if str(uuid.UUID(folder.name))!=folder.name: continue
   physical(folder)
   state=read(folder/'run.json'); plan=folder/'plan.json'
   if plan.exists(): plan_text=read(plan)
   elif json.loads(state).get('lifecycle',{}).get('phase')=='terminal':
    # Preflight cancellation/failure can terminate before the scheduler writes its plan.
    plan_text=json.dumps({'nodes':[{'id':name,'ordinal':index,'step':{'type':'built-in','kind':name},'dependencies':[]}
      for index,name in enumerate(json.loads(state).get('states',{}))]})
   else: continue
   result['run']={'id':folder.name,'root':str(folder),'state':state,'plan':plan_text}
   break
  except (ValueError,FileNotFoundError): continue
print(json.dumps(result))
""";
    private static readonly string Cancel=Common+"\n"+"""
root=owned(physical(p['root']))
if (root/'exit.json').exists(): print('terminal')
elif not alive(root): raise RuntimeError('worker not alive')
else:
 fd=os.open(root/'cancel',os.O_CREAT|os.O_EXCL|os.O_WRONLY,0o600) if not (root/'cancel').exists() else None
 if fd is not None: os.close(fd)
 print('cancellation requested')
""";
}
