// Run under Linux/macOS with the workbench assembly path as the first argument.
using System.Reflection;

if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
Type Find(string name) => app.GetType("FF.AgentCollaboration." + name, true)!;
const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
var host = Find("Infrastructure.Processes.HostCommand");
string? Locate(string name) => (string?)host.GetMethod("OnUnixPath", Internal)!.Invoke(null, [new[]{name}]);
async Task CheckVersion(string path)
{
    var version = (Task<string?>)host.GetMethod("Version",Internal)!.Invoke(null,[path,CancellationToken.None])!;
    if (await version != "fixture-ok") throw new Exception(path);
}
var temp = Directory.CreateTempSubdirectory("ff-unix-");
try
{
    string home = temp.FullName + "/test user";
    Environment.SetEnvironmentVariable("HOME", home);
    Environment.SetEnvironmentVariable("PATH", "/usr/bin:/bin");
    Environment.SetEnvironmentVariable("FF_CODEX_EXE", null);
    Directory.CreateDirectory(home);
    string Script(string relative, string code)
    {
        var file = Path.Combine(home,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file,code);
        File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserExecute);
        return file;
    }
    if (Locate("ff-path-test") != null) throw new Exception("unexpected preinstall");
    foreach (var bin in new[]{".local/bin",".npm-global/bin",".volta/bin",".asdf/shims",".local/share/mise/shims",
        ".local/share/fnm/node-versions/v20.1.0/installation/bin",".nvm/versions/node/v22.1.0/bin"})
    {
        var file=Script(bin+"/ff-path-test","#!/bin/sh\nexit 0\n");
        if (Locate("ff-path-test") != file) throw new Exception(bin);
        File.Delete(file);
    }
    // Isolate the simulated GUI from system Node and exercise env-based shebangs.
    Environment.SetEnvironmentVariable("PATH", home+"/minimal");
    File.CreateSymbolicLink(Directory.CreateDirectory(home+"/minimal").FullName+"/sh","/bin/sh");
    Script(".nvm/versions/node/v9.0.0/bin/node","#!/bin/sh\nexit 1\n");
    var node=Script(".nvm/versions/node/v22.1.0/bin/node","#!/bin/sh\necho fixture-ok\n");
    var npm=Script(".nvm/versions/node/v22.1.0/bin/npm","#!/usr/bin/env node\n");
    var cli=Script(".npm-global/bin/codex","#!/usr/bin/env node\n");
    if (Locate("node")!=node || Locate("npm")!=npm ||
        (string?)Find("Engines.EngineExecutable").GetMethod("FindExecutable",Internal)!.Invoke(null,["codex"])!=cli)
        throw new Exception("wrong executable");
    foreach(var file in new[]{node,npm,cli}) await CheckVersion(file);
    Console.WriteLine("PASS Unix discovery, fresh installation, version order and env node");
    var pty = Find("Infrastructure.Terminal.UnixTerminalProcess");
    using var terminal=(IDisposable)Activator.CreateInstance(pty,BindingFlags.Instance|BindingFlags.NonPublic,null,
        [cli,Array.Empty<string>(),home,"test",80,24,new Dictionary<string,string>{{"PATH","/nonexistent"}}],null)!;
    using var reader=new StreamReader((Stream)pty.GetProperty("Output")!.GetValue(terminal)!);
    if ((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)))?.Trim()!="fixture-ok")
        throw new Exception("PTY did not inherit resolved PATH");
    Console.WriteLine("PASS native PTY with overridden PATH");
}
finally { temp.Delete(true); }
