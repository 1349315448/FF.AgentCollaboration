"""Read-only, incremental architecture checks against a Git tree. Python 3.10+."""
import argparse
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
HOST = 'src/FF.AgentCollaboration/'
UI = 'web/src/'
PORTAL = 'src/FF.AgentCollaboration.Signaling/PortalAssets/'
TABLE = 'docs/events.md'
APP = HOST+'Application/'
PRESENTATION = HOST+'Presentation/'
LOWER = {HOST+'Infrastructure/':'I-edge', HOST+'Engines/':'E-edge'}
SOURCE = (HOST+'Domain/', APP, PRESENTATION, *LOWER, UI, PORTAL)


def git(*args, data=None):
    return subprocess.check_output(['git','--no-optional-locks',*args],cwd=ROOT,input=data)


def files(base):
    ref = git('rev-parse','--verify','--end-of-options',base+'^{tree}').strip().decode()
    ids = {}
    for item in git('ls-tree','-rz',ref,'--',*SOURCE,TABLE).split(b'\0'):
        if item:
            meta,path = item.split(b'\t',1)
            ids[path.decode()] = meta.split()[2]
    paths = git('ls-files','--cached','--others','--exclude-standard','-z','--',*SOURCE,TABLE)
    names = sorted(set(ids) | set(paths.decode().strip('\0').split('\0')))
    names = [p for p in names if p==TABLE or p.endswith(('.cs','.css','.js','.ts','.tsx','.jsx','.mjs'))]
    old,new = {},{}
    data = git('cat-file','--batch',data=b''.join(ids[p]+b'\n' for p in names if p in ids))
    offset = 0
    for p in names:
        if p in ids:
            end = data.index(b'\n',offset)
            size = int(data[offset:end].split()[-1])
            old[p] = data[end+1:end+1+size].decode('utf-8-sig').replace('\r\n','\n')
            offset = end+size+2
        file = ROOT/p
        if file.is_file():
            if not file.resolve().is_relative_to(ROOT) or file.is_symlink():
                raise ValueError('拒绝链接 '+p)
            new[p] = file.read_text(encoding='utf-8-sig')
    return old,new


# Preserve line numbers. SQL is checked inside strings, other C# edges in code only.
TOKENS = re.compile(r'//[^\n]*|/\*.*?\*/|""".*?"""|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\x27(?:\\.|[^\x27\\])*\x27|`(?:\\.|[^`\\])*`',re.S)
DOMAIN = {
    'D-edge': r'\b(?:Application|Presentation|Infrastructure|Engines|Protocols|Platform|Plugins|Storage|SharedUI)(?:\s*\.\s*\w+)*\b|\b(?:WorkbenchStore|HttpContext|IResult|WebApplication|IServiceCollection)\b',
    'D-framework': r'\b(?:Microsoft|System\.(?:Data|IO|Net|Windows|Web|Drawing|Diagnostics\.Process)|SQLitePCL|Dapper|Newtonsoft|Serilog|AspNetCore)(?:\s*\.\s*\w+)*',
    'D-io': r'(?<!\.)\b(?:(?:Directory|File|Path|Process|Environment|Console)\s*\.\s*\w+|FileInfo|DirectoryInfo|FileStream|StreamReader|StreamWriter|FileSystemWatcher|Sqlite\w+|HttpClient|Socket|TcpClient|WebSocket|DbConnection|DbCommand)\b'
}
# Include namespace imports (ordinary, static and aliases), qualified references and
# unqualified type uses. Index top-level declarations in each tree, not file stems:
# partials need not match the file name, and a type can move between layers.
DECLARATION = re.compile(
    r'^(?:(?:internal|public|static|abstract|sealed|readonly|partial|file)\s+)*'
    r'(?:class|interface|enum|struct|record(?:\s+(?:class|struct))?)\s+(\w+)',re.M)
REFERENCE = re.compile(r'\b(\w+)(?:\s*(?:\.|::)\s*\w+)*')


def upper_types(snapshot):
    return {m[1] for path,text in snapshot.items() if path.startswith((APP,PRESENTATION)) and path.endswith('.cs')
            for m in DECLARATION.finditer(TOKENS.sub(strip,text))}


def reverse_references(code,types):
    for m in REFERENCE.finditer(code):
        name = re.sub(r'\s+','',m[0]).removeprefix('global::')
        first,_,rest = name.removeprefix('FF.AgentCollaboration.').partition('.')
        if first in ('Application','Presentation'):
            # e.g. "string? Application" and "row.Application" are business fields.
            if rest or name.startswith('FF.AgentCollaboration.') or re.search(r'\busing\s+(?:\w+\s*=\s*)?$',code[:m.start()]):
                yield m,name
        elif first in types:
            # A method with the same name as a type is not a constructor.
            if not rest and re.match(r'\s*\(',code[m.end():]) and not re.search(r'\bnew\s+$',code[:m.start()]):
                continue
            yield m,name


SQL = re.compile(r'\b(?:select\s+(?:\d+|\*|[^;"]*?\bfrom)|insert\s+(?:or\s+\w+\s+)?into|replace\s+into|delete\s+from|update\s+[\w.]+\s+set|(?:create|alter|drop)\s+(?:table|index)|pragma)\b',re.I)
GUARD = re.compile(r'\b(?:Require(?:Loopback|FullControlPage|Page|Active|PhysicalLocalPage|BoundRemotePage|LocalCliAction|Authorization|For)|CheckWindow)\s*(?=\()')
ROUTE = re.compile(r'\b(\w+)\s*\.\s*(Map(?:Get|Post|Put|Delete|Patch|Methods|Group))\s*\(\s*"([^"]*)"')
REASONS = {'D-edge':'领域层反向依赖','D-framework':'领域层框架或 I/O 依赖','D-io':'领域层 I/O',
           'I-edge':'基础设施层反向依赖应用或接入层','E-edge':'引擎层反向依赖应用或接入层',
           'P-sql':'接入层 SQL','P-bypass':'直接底层访问或跳过权限','P-guard':'原守卫被移除','P-write':'新写路由缺少显式守卫',
           'runtime':'新增 runtime JS','event':'未登记的事件派发点','size':'文件超过 500 行',
           'css':'疑似未使用选择器','color':'硬编码色值','shadow':'硬编码阴影'}
WARN = {'size','css','color','shadow'}


def strip(m):
    return re.sub(r'[^\n]',' ',m[0])


def statement_end(code,start):
    depth = 0
    for i in range(start,len(code)):
        if code[i] in '({[': depth+=1
        if code[i] in ')}]': depth-=1
        if depth<0 or (depth==0 and code[i]==';'): return i
    return len(code)


def edges(path,s,used,types=()):
    def at(rule,m,key=None):
        return (rule,re.sub(r'\s+','',key or m[0]),s.count('\n',0,m.start())+1)
    if len(s.splitlines())>500:
        yield 'size','500+',501
    if path.startswith(UI+'runtime/') and path.endswith('.js'):
        yield 'runtime',path,1
    if path.endswith('.cs'):
        code = TOKENS.sub(strip,s)
        for prefix,rule in LOWER.items():
            if path.startswith(prefix):
                for m,key in reverse_references(code,types):
                    yield at(rule,m,key)
                return
        literal = TOKENS.sub(lambda m:strip(m) if m[0].startswith('/') else m[0],s)
        if path.startswith(HOST+'Domain/'):
            for m in SQL.finditer(literal):
                yield at('D-io',m)
            for rule,pattern in DOMAIN.items():
                for m in re.finditer(pattern,code):
                    yield at(rule,m)
        elif path.startswith(PRESENTATION):
            for m in SQL.finditer(literal):
                yield at('P-sql',m)
            for m in re.finditer(r'\b(?:AllowAnonymous|SkipAuthorization|IgnoreAntiforgery|DisableAntiforgery|DisableAuthorization|BypassGuard|BypassAuthorization|SkipGuard|ExecuteSqlRaw|ExecuteSql|ExecuteReaderAsync|ExecuteNonQueryAsync|SqlConnection|SqlCommand|Sqlite\w+|DbCommand|ExecuteNonQuery|ExecuteReader|ExecuteScalar|CreateCommand|LocalState|File\.\w+|Directory\.\w+)\b',code):
                yield at('P-bypass',m)
            routes = list(ROUTE.finditer(literal))
            groups = {}
            for i,m in enumerate(routes):
                # Leave a local group behind when its enclosing block ends.
                for group,(start,guarded) in list(groups.items()):
                    block = code[start:m.start()]
                    if block.count('}')>block.count('{'): del groups[group]
                stop = statement_end(code,m.start())
                keys = [g[0].strip() for g in GUARD.finditer(code,m.start(),stop)]
                assignment = re.search(r'(\w+)\s*=\s*$',code[:m.start()])
                if assignment:
                    name = assignment[1]
                    # Only a guard on the assigned builder in the same block applies.
                    tail = routes[i+1].start() if i+1<len(routes) else len(code)
                    for g in GUARD.finditer(code,stop,tail):
                        if '}' in code[stop:g.start()]: break
                        if re.search(r'\b'+re.escape(name)+r'\s*\.\s*$',code[stop:g.start()]):
                            keys.append(g[0].strip())
                    if m[2]=='MapGroup':
                        groups[name] = (stop,bool(keys) or groups.get(m[1],(0,False))[1])
                name = '/'.join(m.groups())
                yield at('route',m,name)
                for k in keys:
                    yield at('guard',m,name+'@'+k)
                if m[2] not in ('MapGroup','MapGet') and not keys and not groups.get(m[1],(0,False))[1]:
                    yield at('P-write',m,name)
        return
    if path.endswith('.css'):
        clean = re.sub(r'/\*.*?\*/',strip,s,flags=re.S)
        for m in re.finditer(r'\.([A-Za-z_][\w-]*)\b(?=[^{};]*\{)',clean):
            if m[1] not in used: yield at('css',m)
        for m in re.finditer(r'(?:box|text)-shadow\s*:\s*(?!\s*(?:var\(|none|inherit))[^;}\n]+',clean):
            yield at('shadow',m)
    else:
        clean = TOKENS.sub(lambda m:strip(m) if m[0].startswith('/') else m[0],s)
        constants = dict(re.findall(r"""(?:const|let|var)\s+(\w+)\s*=\s*["'`](ff:[^"'`]+)""",clean))
        events = {}
        for m in re.finditer(r"""(?:\b(\w+)\s*=\s*)?new\s+(?:window\.)?(?:Custom)?Event(?:<[^>]*>)?\s*\(\s*(?:["'`](ff:[^"'`]*)["'`]|(\w+))""",clean):
            key = m[2] or constants.get(m[3])
            if not key: continue
            if m[1]: events[m[1]]=key
            if re.search(r'\bdispatchEvent\s*\(\s*$',clean[:m.start()]):
                yield at('event',m,key)
        for m in re.finditer(r'\bdispatchEvent\s*\(\s*(\w+)\s*\)',clean):
            if m[1] in events: yield at('event',m,events[m[1]])
    for m in re.finditer(r'#[a-fA-F0-9]{3,8}\b|\b(?:rgb|hsl)a?\([\d.,% /]+\)',clean):
        yield at('color',m)


def inventory(snapshot):
    used = set(re.findall(r'[\w-]+',' '.join(s for p,s in snapshot.items() if p.startswith(UI) and not p.endswith('.css'))))
    findings = {}
    types = upper_types(snapshot)
    for path,s in snapshot.items():
        if path==TABLE or path.startswith(APP): continue
        for rule,key,line in edges(path,s,used,types):
            findings.setdefault((path,rule,key),[]).append(line)
    return findings


def registered(table):
    for line in table.splitlines():
        parts = line.strip('|').split('|')
        if len(parts)==6 and parts[0].startswith('ff:') and all(parts):
            for sender in parts[1].split(', '):
                name,_,n = sender.partition('×')
                yield (name,parts[0]), int(n or 1)


def changes(old,new):
    before,after = inventory(old),inventory(new)
    allowed = dict(registered(new.get(TABLE,'')))
    for (path,rule,key),lines in after.items():
        if rule in ('route','guard'): continue
        prior = len(before.get((path,rule,key),[]))
        if rule=='event':
            pair = (path,key)
            # The external Portal is the sole legacy producer. No registration can
            # enable a new in-workbench dispatch, even under a retired name.
            prior = min(1,allowed.get(pair,0)) if pair==(PORTAL+'client.js','ff:portal-resync') else 0
        for line in lines[prior:]:
            yield path,line,rule,key
    for (path,rule,key),lines in before.items():
        if rule=='guard' and len(after.get((path,rule,key),[]))<len(lines):
            routes = after.get((path,'route',key.rsplit('@',1)[0]))
            if routes: yield path,routes[0],'P-guard',key


def main():
    cmd=argparse.ArgumentParser(description=__doc__)
    cmd.add_argument('--base',default='HEAD')
    cmd.add_argument('--warn',action='append',choices=sorted(REASONS),default=[],help='只降级指定规则')
    args=cmd.parse_args()
    old,new=files(args.base)
    fail=warn=0
    for path,line,rule,key in sorted(changes(old,new)):
        blocking=rule not in WARN and rule not in args.warn
        fail+=blocking
        warn+=not blocking
        print(f'{"BLOCK" if blocking else "WARN"} {path}:{line} [{rule}] {REASONS[rule]} {key[:96]}')
    print(f'阻断 {fail}，警告 {warn}。复验 python -B scripts/architecture_gate.py --base {args.base}',
          ' '.join('--warn '+rule for rule in args.warn))
    return int(fail>0)


if __name__=='__main__':
    sys.exit(main())
