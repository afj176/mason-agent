using System.Diagnostics;
using Mason.Code;

/// <summary>--native-window-check: app_find and app_act on a real WinForms window through Mason's accessibility helper
/// (computer-use.md §5). It presses and sets controls with UI Automation only; it never moves the mouse or types.</summary>
internal static class DesktopIntegration
{
    internal static async Task Run()
    {
        string exe=CodeCommand.ResolveExecutable("pwsh",AppContext.BaseDirectory);
        var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
        foreach(string a in new[]{"-NoProfile","-STA","-File",Path.Combine(AppContext.BaseDirectory,"WindowFixture.ps1")})start.ArgumentList.Add(a);
        using var process=Process.Start(start)??throw new Exception("Unable to launch test window.");
        try{
            var host=CodeComputerWindows.Shared;
            CodeComputerTarget? target=null;
            for(int i=0;i<50&&target==null;i++){await Task.Delay(200);target=host.RunningApps().FirstOrDefault(w=>w.ProcessId==process.Id);}
            if(target==null)throw new Exception("Test window never appeared. "+(process.HasExited?process.StandardError.ReadToEnd():""));
            var controls=await host.Find(target,null,default);
            CodeComputerControl Named(IReadOnlyList<CodeComputerControl> all,string name)=>all.First(c=>c.Name==name);
            await host.Act(target,Named(controls,"Receipt input"),"set","MASON-42",default);
            await host.Act(target,Named(controls,"Record receipt"),"press",null,default);
            bool recorded=false;
            for(int i=0;i<10&&!recorded;i++){await Task.Delay(150);recorded=(await host.Find(target,"Recorded",default)).Any(c=>c.Name=="Recorded MASON-42");}
            if(!recorded)throw new Exception("Native UI result missing.");
            if(controls.Any(c=>c.Name=="Receipt input" && c.X==null))throw new Exception("A shown control has no centre.");
            Console.WriteLine("PASS: app_find, then app_act set and press, then app_find again on a native Windows window ("+target.Name+", "+target.Tier+").");
        }finally{if(!process.HasExited){process.CloseMainWindow();if(!process.WaitForExit(2500))process.Kill(true);}}
    }
}
