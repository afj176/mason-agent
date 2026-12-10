using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace Mason.Code;

[SupportedOSPlatform("windows")]
public static class CodePowerShellLogging
{
    // The DbCowboy names are kept: they are registered machine-wide (capability SID, HKLM key, setup mutex) by the administrator logging setup.
    public const string CapabilityName="DbCowboy.PowerShell.Logging.v1";
    public const string SetupKey=@"SOFTWARE\DbCowboy\PowerShellLoggingV1";
    public static readonly Guid Provider=new("f90714a8-5509-434a-bf6d-b1624c8a19a2");
    public static string CapabilitySid()=>Derive(false);
    public static string CapabilityGroupSid()=>Derive(true);
    static string Derive(bool group)
    {
        if(!DeriveCapabilitySidsFromName(CapabilityName,out var groups,out uint groupCount,out var capabilities,out uint count))throw new Win32Exception();
        try
        {
            if(count!=1||groupCount!=1)throw new IOException("Unexpected PowerShell logging capability.");
            return new SecurityIdentifier(Marshal.ReadIntPtr(group?groups:capabilities)).Value;
        }
        finally
        {
            for(int i=0;i<groupCount;i++)LocalFree(Marshal.ReadIntPtr(groups,i*IntPtr.Size));
            for(int i=0;i<count;i++)LocalFree(Marshal.ReadIntPtr(capabilities,i*IntPtr.Size));
            LocalFree(groups);LocalFree(capabilities);
        }
    }
    public static bool Provisioned
    {
        get
        {
            using var key=Registry.LocalMachine.OpenSubKey(SetupKey);
            return key?.GetValue("State") as string=="Installed"&&key.GetValue("Capability") as string==CapabilitySid()&&key.GetValue("CapabilityGroup") as string==CapabilityGroupSid()&&key.GetValue("Revision") is int revision&&revision==2;
        }
    }
    /// <summary>
    /// Whether this computer asks PowerShell to log what it runs (script block or module logging, or transcription, for
    /// Windows PowerShell or PowerShell 7, by machine or user policy). A sandboxed PowerShell cannot write those logs
    /// without the administrator logging setup, so only then is the setup required; otherwise there is nothing to lose.
    /// </summary>
    public static bool PolicyEnabled
    {
        get
        {
            foreach(var hive in new[]{Registry.LocalMachine,Registry.CurrentUser})
            foreach(var product in new[]{@"SOFTWARE\Policies\Microsoft\Windows\PowerShell",@"SOFTWARE\Policies\Microsoft\PowerShellCore"})
            foreach(var (sub,value) in new[]{("ScriptBlockLogging","EnableScriptBlockLogging"),("ModuleLogging","EnableModuleLogging"),("Transcription","EnableTranscripting")})
            {
                using var key=hive.OpenSubKey(product+"\\"+sub);
                if(key?.GetValue(value) is int on&&on!=0)return true;
            }
            return false;
        }
    }
    /// <summary>PowerShell may run in Auto: its logging is set up, or this computer does not ask for it.</summary>
    public static bool AutoAllowed=>Provisioned||!PolicyEnabled;
    public const string SetupNeeded="This computer logs PowerShell, and a sandboxed PowerShell can only keep those logs after the one-time administrator setup (Settings › Sandbox).";
    [DllImport("kernelbase.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool DeriveCapabilitySidsFromName(string name,out IntPtr groups,out uint groupCount,out IntPtr capabilities,out uint capabilityCount);
    [DllImport("kernel32.dll")]static extern IntPtr LocalFree(IntPtr memory);
}
