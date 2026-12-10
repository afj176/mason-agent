using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Mason.Code;

public sealed partial class CodeSandbox
{
    static void VerifySidSet(IntPtr data,IntPtr required,IntPtr optional,string error)
    {
        int count=Marshal.ReadInt32(data),expected=optional==IntPtr.Zero?1:2;
        if(count!=expected)throw new UnauthorizedAccessException(error);
        bool first=false,second=optional==IntPtr.Zero;
        for(int i=0;i<count;i++)
        {
            var sid=Marshal.ReadIntPtr(data,8+i*Marshal.SizeOf<SidAttributes>());
            if(EqualSid(sid,required)&&!first)first=true;
            else if(optional!=IntPtr.Zero&&EqualSid(sid,optional)&&!second)second=true;
            else throw new UnauthorizedAccessException(error);
        }
        if(!first||!second)throw new UnauthorizedAccessException(error);
    }
    /// <summary>The token holds exactly these SIDs, each once: the registry-read and logging capabilities and any the
    /// command added (§7 network, Local servers, ancestor folders).</summary>
    static void VerifyExactSids(IntPtr data,IReadOnlyList<IntPtr> expected,string error)
    {
        int count=Marshal.ReadInt32(data);
        if(count!=expected.Count)throw new UnauthorizedAccessException(error);
        var seen=new bool[expected.Count];
        for(int i=0;i<count;i++)
        {
            var sid=Marshal.ReadIntPtr(data,8+i*Marshal.SizeOf<SidAttributes>());
            int match=-1;for(int j=0;j<expected.Count;j++)if(!seen[j]&&EqualSid(sid,expected[j])){match=j;break;}
            if(match<0)throw new UnauthorizedAccessException(error);
            seen[match]=true;
        }
    }
    void VerifyPermanentPolicy(IntPtr token)
    {
        void Query(int kind,Action<IntPtr,int> inspect)
        {
            GetTokenInformationBuffer(token,kind,IntPtr.Zero,0,out int bytes);
            if(bytes is <8 or >16384)throw new UnauthorizedAccessException("Unexpected sandbox token policy size.");
            var memory=Marshal.AllocHGlobal(bytes);
            try{if(!GetTokenInformationBuffer(token,kind,memory,bytes,out _))throw new Win32Exception();inspect(memory,bytes);}
            finally{Marshal.FreeHGlobal(memory);}
        }
        bool Range(IntPtr memory,int bytes,IntPtr pointer,long length)=>length>=0&&(long)pointer>=(long)memory&&(long)pointer<=(long)memory+bytes&&length<=(long)memory+bytes-(long)pointer;
        Query(30,(memory,bytes)=>
        {
            VerifyExactSids(memory,capabilitySids,"Sandbox capabilities changed from the exact approved capability set.");
        });
        Query(25,(memory,bytes)=>
        {
            if(new SecurityIdentifier(Marshal.ReadIntPtr(memory)).Value!="S-1-16-4096")throw new UnauthorizedAccessException("Sandbox integrity policy is not low integrity.");
        });
        Query(39,(memory,bytes)=>
        {
            if(Marshal.ReadInt16(memory)!=1)throw new UnauthorizedAccessException("Unsupported sandbox security-attribute format.");
            uint count=unchecked((uint)Marshal.ReadInt32(memory,4));IntPtr table=Marshal.ReadIntPtr(memory,8);
            if(count>32||!Range(memory,bytes,table,count*40))throw new UnauthorizedAccessException("Invalid sandbox security-attribute bounds.");
            // A plain AppContainer: the LPAC attribute must not be there (it would take sockets away again).
            for(int i=0;i<count;i++)
            {
                IntPtr entry=table+i*40;int length=unchecked((ushort)Marshal.ReadInt16(entry));var text=Marshal.ReadIntPtr(entry,8);
                if((length&1)!=0||!Range(memory,bytes,text,length))throw new UnauthorizedAccessException("Invalid sandbox security-attribute name.");
                if(Marshal.PtrToStringUni(text,length/2)=="WIN://NOALLAPPPKG")throw new UnauthorizedAccessException("The command carries an unexpected LPAC policy.");
            }
        });
    }
}
