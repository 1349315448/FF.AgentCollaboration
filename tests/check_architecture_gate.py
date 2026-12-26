"""In-memory regression fixtures. No checkout files are changed."""
import sys
from pathlib import Path
sys.dont_write_bytecode=True
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'scripts'))
import architecture_gate as gate

d=gate.HOST+'Domain/Test.cs'
p=gate.HOST+'Presentation/Http/Test.cs'
j=gate.UI+'runtime/old.js'
ui=gate.UI+'App.tsx'
old={d:'using FF.AgentCollaboration.Application;\nFile.ReadAllText("old");',
     p:'app.MapPost("/test",Action).RequireFullControlPage();',j:'run();',
     ui:'window.dispatchEvent(new Event("resize"))',
     gate.TABLE:'|ff:known|web/src/App.tsx|View|window|无|卸载|'}
assert not list(gate.changes(old,{k:'\n\n'+s for k,s in old.items()}))
assert not list(gate.changes(old,{**old,d:'// using System.IO;\nstring s="File.ReadAllText";'}))
assert not list(gate.changes(old,{**old,ui:old[ui]+'\nwindow.addEventListener("ff:x",fn);'}))
for line in ['record T(string Path,string? Directory);','var p=rec.Path;',
             'var g=app.MapGroup("/v");g.RequireLoopback();g.MapPut("/a",save);',
             'app.MapPost("/v",save).RequirePage("x");',
             'app.MapPut("/v",()=>{if(change) RequireActive(http,events);save();});']:
    assert not list(gate.changes({},{d if 'app.' not in line else p:line})),line
for rule,path,text in [
    ('P-write',p,'app.MapPost("/new",save);other.RequireLoopback();'),
    ('P-write',p,'app.MapPost("/new",(string s)=>RequireTitle(s));'),
    ('D-edge',d,'using FF.AgentCollaboration.Infrastructure.Storage;'),
    ('D-io',d,'File.WriteAllText("old","");'),
    ('D-framework',d,'using System.Net.Http;'),
    ('D-framework',d,'using Microsoft.AspNetCore.Http;'),
    ('P-sql',p,'var sql = """SELECT x\nFROM tab""";'),
    ('P-bypass',p,'app.MapGet("/admin",Run).AllowAnonymous();'),
    ('P-guard',p,'app.MapPost("/test",Action);'),
    ('P-write',p,'app.MapDelete("/new",Run);'),
    ('runtime',gate.UI+'runtime/fresh.js',''),
    ('event',ui,'window.dispatchEvent(new CustomEvent("ff:new"));'),
    ('event',ui,'window.dispatchEvent(new Event("ff:known"));'),
    ('event',ui,'const what="ff:x";const ev=new Event(what);window.dispatchEvent(ev);'),
    ('color',gate.UI+'x.css','.absent { color: #ffeedd }'),
    ('shadow',gate.UI+'x.css','.absent { box-shadow: 0 1px 2px black }'),
    ('css',gate.UI+'x.css','.absent { color: inherit }'),
    ('size',ui,'ok\n'*501)
]:
    new={**old,path:text}
    if rule=='runtime': del new[j]
    found=list(gate.changes(old,new))
    assert any(r==rule and f==path and line>=1 for f,line,r,_ in found),(rule,found)
    print('PASS',rule)
# Real layer prefixes and top-level symbols, including partials and unrelated file names.
app=gate.HOST+'Application/Collaboration/Definitions.cs'
upper={app:'internal static partial class AgentOperations {}\ninternal sealed record AgentReply(string Body);',
       gate.HOST+'Presentation/AgentCli.cs':'internal static class AgentCli {}'}
for rule,layer in [('I-edge','Infrastructure/Storage'),('E-edge','Engines/PlatformTerminal')]:
    path=gate.HOST+layer+'/Test.cs'
    assert rule in gate.REASONS and rule not in gate.WARN
    for code in [
        'using FF.AgentCollaboration.Application;',
        'global using A = global::FF.AgentCollaboration.Application.Workspace;',
        'using static FF /*gap*/ . AgentCollaboration . Application . AgentOperations;',
        'global::FF.AgentCollaboration.Application.WorkbenchKnowledge.PaneRecords(db,t,w);',
        'Application.AgentOperations.Call();',
        'using A = Application;',
        'AgentOperations.Commands.TryGetValue(name,out _);',
        'new AgentReply("ok");',
        'AgentReply? Get();',
        'using FF.AgentCollaboration.Presentation;',
        'AgentCli.Arguments(args,schema);'
    ]:
        found=list(gate.changes(upper,{**upper,path:'// header\n'+code}))
        assert len(found)==1 and found[0][:3]==(path,2,rule),(code,found)
    for code in [
        'using FF.AgentCollaboration.Domain; AgentCommands.All.TryGetValue(k,out _);',
        'using FF.AgentCollaboration.Shared; using FF.AgentCollaboration.Infrastructure.Files;',
        'using FF.AgentCollaboration.ApplicationSupport; var x=row.Application.Id;',
        'record Entry(string? Application); bool ok=Application==null;',
        'void AgentReply() {}',
        '// using FF.AgentCollaboration.Application;\n/* AgentOperations.Commands */',
        'var s="Application.Workbench"; var t=@"AgentCli.Arguments";',
        'var sql="""SELECT AgentOperations FROM Application"""; var bytes=File.ReadAllBytes(path);'
    ]:
        assert not list(gate.changes(upper,{**upper,path:code})),code
    call='AgentOperations.Call();'
    prior={**upper,path:call}
    assert not list(gate.changes(prior,{**upper,path:'\n\n'+call}))
    for changed in [{**upper,path:call+'\n'+call},{**upper,path:'AgentOperations.Caller();'},
                    {**upper,path+'2.cs':call}]:
        findings=list(gate.changes(prior,changed))
        assert len(findings)==1 and findings[0][2]==rule,findings
    # The former Application symbol has moved to Infrastructure. No hard-coded ban on its name.
    ref='WorkbenchKnowledge.PaneRecords(db,t,w);'
    moved={path:ref,gate.HOST+'Infrastructure/WorkbenchKnowledge.cs':'internal sealed class WorkbenchKnowledge {}'}
    assert not list(gate.changes({},moved))
    assert list(gate.changes(moved,{path:ref,app:'internal static class WorkbenchKnowledge {}'}))[0][2]==rule
    print('PASS',rule,'imports, aliases, qualified and bare names, moves, multiplicity and negatives')

base,current=gate.files('HEAD')
assert all(any(path.startswith(prefix) and path.endswith('.cs') for path in current)
           for prefix in (gate.APP,gate.PRESENTATION,*gate.LOWER))
assert {'AgentOperations','AgentCli'} <= gate.upper_types(current)

registered={k[1] for k,_ in gate.registered(current[gate.TABLE])}
assert registered=={'ff:portal-resync'}
assert not [item for item in gate.inventory(current) if item[1]=='event' and item[0].startswith(gate.UI)]
portal=gate.PORTAL+'client.js'
empty={gate.TABLE:''}
for sender,event in [(ui,'ff:open-settings'),(ui,'ff:chat-reply'),(ui,'ff:portal-resync'),(portal,'ff:portal-resync')]:
    source='window.dispatchEvent(new Event("'+event+'"));'
    assert any(r=='event' for _,_,r,_ in gate.changes(empty,{**empty,sender:source}))
source='window.dispatchEvent(new Event("ff:portal-resync"));'
allowed={gate.TABLE:current[gate.TABLE],portal:source}
assert not list(gate.changes(empty,allowed))
assert [r for _,_,r,_ in gate.changes(allowed,{**allowed,portal:source+source})]==['event']
assert not [r for r in gate.changes(base,current) if r[2] not in gate.WARN]
print('PASS zero UI dispatch, empty registry, single external Portal producer, retired events rejected and baseline')
