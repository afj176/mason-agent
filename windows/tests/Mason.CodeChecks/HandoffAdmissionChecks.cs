using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mason.Code;

static class HandoffAdmissionChecks
{
    public static void Run()
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        int count=0;void Check(bool value,string label){if(!value)throw new Exception("FAIL "+label);Console.WriteLine("PASS "+label);count++;}
        bool Matches(int schema=CodeHandoffAdmission.Schema,int build=CodeHandoffAdmission.MinimumWindowsBuild,Architecture host=Architecture.X64,Architecture os=Architecture.X64)=>CodeHandoffAdmission.Matches(schema,build,host,os);
        Check(Matches(build:Environment.OSVersion.Version.Build,host:RuntimeInformation.ProcessArchitecture,os:RuntimeInformation.OSArchitecture),"this host is admitted: x64 Windows build "+Environment.OSVersion.Version.Build);
        Check(Matches(build:CodeHandoffAdmission.MinimumWindowsBuild+500)&&!Matches(build:CodeHandoffAdmission.MinimumWindowsBuild-1)&&!Matches(schema:1),"later Windows builds stay admitted; older builds and old schemas do not");
        Check(!Matches(host:Architecture.Arm64)&&!Matches(os:Architecture.Arm64)&&!Matches(host:Architecture.X86),"emulated and unsupported architecture combinations fail admission");
        string system=Environment.GetFolderPath(Environment.SpecialFolder.System);
        foreach(string name in CodeHandoffAdmission.Modules)Check(CodeHandoffAdmission.Untrusted(Path.Combine(system,name))==null,name+" is the operating system's protected copy");
        var copy=Path.Combine(Path.GetTempPath(),"mason-admission-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(copy);
        try
        {
            var copied=Path.Combine(copy,"ntdll.dll");File.Copy(Path.Combine(system,"ntdll.dll"),copied);
            Check(CodeHandoffAdmission.Untrusted(copied) is {} why&&why.Contains("System32"),"a copy of ntdll outside System32 is not admitted");
        }
        finally{Directory.Delete(copy,true);}
        var bash=CodeShells.Find(CodeShellKind.GitBash)??throw new Exception("Git Bash fixture missing.");
        var msys=File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(bash))!,"usr","bin","msys-2.0.dll"));
        Check(Convert.ToHexStringLower(SHA256.HashData(msys))==CodeHandoffAdmission.MsysSha256,"actual installed MSYS hash matches inspected call sites");
        CodeMsysHeapSites.Validate(msys);Check(true,"all root, small-fork and large-fork calls match the actual PE preferred base and import thunk");
        var availabilityType=typeof(CodeWorkspace).Assembly.GetType("Mason.Code.CodeHandoffAvailability",true)!;
        var availability=availabilityType.GetProperty("Current",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        bool available=(bool)availability.GetType().GetProperty("Available")!.GetValue(availability)!;
        string detail=(string)availability.GetType().GetProperty("Detail")!.GetValue(availability)!;
        Check(available,"installed Git launcher resolves to the actual usr/bin runtime and verifies the shipped native payload: "+detail);
        Console.WriteLine(count+" handoff admission checks passed.");
    }
}
