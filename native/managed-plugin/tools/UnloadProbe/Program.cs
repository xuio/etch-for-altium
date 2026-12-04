using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Encodings.Web;

if(args.Length is <1 or >3)throw new ArgumentException("Usage: UnloadProbe WORKER_DLL [load|activate|capabilities] [ALTIUM_SYSTEM]");
var path=Path.GetFullPath(args[0]);var mode=args.Length>1?args[1]:"load";
var altium=args.Length>2?Path.GetFullPath(args[2]):@"C:\Program Files\Altium\AD26\System";
AssemblyLoadContext.Default.Resolving+=(context,name)=>
{
    var candidate=Path.Combine(altium,name.Name+".dll");
    return File.Exists(candidate)?context.LoadFromAssemblyPath(candidate):null;
};
var weak=LoadAndRelease(path,mode);
for(var attempt=0;attempt<20&&weak.IsAlive;attempt++){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();Thread.Sleep(25);}
Console.WriteLine($"mode={mode} unloaded={!weak.IsAlive}");
return weak.IsAlive?1:0;

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference LoadAndRelease(string path,string mode)
{
    var context=new ProbeContext();var weak=new WeakReference(context);
    var assembly=context.LoadFromAssemblyPath(path);
    if(mode is "activate" or "capabilities")
    {
        var type=assembly.GetType("Etch.Worker.WorkerEntry",true)!; // etch-self-reflection
        var entry=Activator.CreateInstance(type)!;
        if(mode=="capabilities")_=(string)type.GetMethod("Capabilities")!.Invoke(entry,null)!;
    }
    context.Unload();return weak;
}

sealed class ProbeContext():AssemblyLoadContext("unload-probe",true)
{
    protected override Assembly? Load(AssemblyName name)=>name.Name switch
    {
        "System.Text.Json"=>LoadFromAssemblyPath(typeof(JsonSerializer).Assembly.Location),
        "System.Text.Encodings.Web"=>LoadFromAssemblyPath(typeof(JavaScriptEncoder).Assembly.Location),
        _=>null
    };
}
