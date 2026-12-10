using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Mason.Code;

/// <summary>
/// The Windows Filtering Platform half of §7, used by the administrator setup (Mason.SandboxSetup): persistent permit
/// filters, in Mason's own provider and sublayer, for processes whose token holds Mason's network capability (reach
/// the proxy ports on loopback) or the Local servers capability (bind, reach and accept on loopback). Each filter
/// matches the capability through an ALE user condition, so one install covers every project and every new sandbox
/// identity. Nothing here permits a non-loopback address.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CodeSandboxFirewall
{
    public static readonly Guid Provider = new("4d61736f-6e00-4e65-7477-6f726b000001"), SubLayer = new("4d61736f-6e00-4e65-7477-6f726b000002");
    static readonly Dictionary<string, Guid> Layers = new()
    {
        ["ALE_AUTH_CONNECT_V4"] = new("c38d57d1-05a7-4c33-904f-7fbceee60e82"), ["ALE_AUTH_CONNECT_V6"] = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        ["ALE_AUTH_LISTEN_V4"] = new("88bb5dad-76d7-4227-9c71-df0a3ed7be7e"), ["ALE_AUTH_LISTEN_V6"] = new("7ac9de24-17dd-4814-b4bd-a9fbc95a321b"),
        ["ALE_AUTH_RECV_ACCEPT_V4"] = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"), ["ALE_AUTH_RECV_ACCEPT_V6"] = new("a3b42c97-9f04-4672-b87e-cee9c483257f"),
    };
    static readonly Guid UserId = new("af043a0a-b34d-4f86-979c-c90371af6e66"), RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045"),
        LocalAddress = new("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957"), RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"), LocalPort = new("0c1ba1af-5765-453f-af22-a8f791ac775b");

    /// <summary>Filter keys are fixed per rule index, so remove and re-install find exactly Mason's filters.</summary>
    public static Guid FilterKey(int index) => new($"4d61736f-6e00-4e65-7477-6f726b{0x100 + index:x6}");
    public static Guid LayerKey(string layer) => Layers[layer];
    /// <summary>A listen or accept rule tests the local side of the socket; a connect rule tests where it goes.</summary>
    public static bool Inbound(CodeSandboxNetwork.Rule rule) => !rule.Layer.Contains("CONNECT", StringComparison.Ordinal);
    /// <summary>
    /// The security descriptor of the ALE user condition. The engine runs a full access check against the sandbox token, so
    /// each of its three passes needs a grant (sandbox.md §7). The normal pass sees only the user's own groups, and Everyone
    /// grants it. The app container pass needs the capability, which only a Mason sandbox token with the network allowed
    /// holds. The restricted pass applies because the match right is write-class (FWPM_GENERIC_WRITE holds it), and the
    /// capability's group SID grants it: every sandbox token holds that SID as a restricting SID (CodeSandbox). Everyone
    /// alone would also match ordinary processes, so each rule also requires an app container (<see cref="AnyPackage"/>).
    /// </summary>
    public static string UserCondition(CodeSandboxNetwork.Rule rule) => $"O:SYG:SYD:(A;;CC;;;WD)(A;;CC;;;{rule.Capability})(A;;CC;;;{rule.CapabilityGroup})";
    /// <summary>FWPM_CONDITION_ALE_PACKAGE_ID not equal to the null SID: the socket belongs to an app container.</summary>
    public static readonly Guid PackageId = new("71bc78fa-f17c-4997-a602-6abb261f351c");
    public const string AnyPackage = "S-1-0-0";
    /// <summary>The conditions a rule becomes, by field, for checks.</summary>
    public static IReadOnlyList<(Guid Field, string Value)> Conditions(CodeSandboxNetwork.Rule rule)
    {
        // A rule without a capability is a receiving-side rule for any process (CodeSandboxNetwork.Rules).
        var list = rule.Capability.Length == 0 ? new List<(Guid, string)>() : new List<(Guid, string)> { (UserId, UserCondition(rule)), (PackageId, AnyPackage) };
        list.Add((Inbound(rule) ? LocalAddress : RemoteAddress, rule.RemoteAddress));
        if (rule.FirstPort != 1 || rule.LastPort != 65535) list.Add((Inbound(rule) ? LocalPort : RemotePort, rule.FirstPort + "-" + rule.LastPort));
        return list;
    }

    /// <summary>Checks that Windows knows every layer and condition the rules use. Reading layers needs administrator
    /// rights; the setup runs it before installing.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyList<CodeSandboxNetwork.Rule> rules)
    {
        var problems = new List<string>();
        uint error = FwpmEngineOpen0(null, 10, IntPtr.Zero, IntPtr.Zero, out var engine);
        if (error != 0) return ["The filtering engine could not be opened (0x" + error.ToString("x8") + ")."];
        try
        {
            foreach (var rule in rules)
            {
                error = FwpmLayerGetByKey0(engine, LayerKey(rule.Layer), out var layer);
                if (error != 0) { problems.Add(rule.Layer + " is unknown (0x" + error.ToString("x8") + ")."); continue; }
                try
                {
                    // FWPM_LAYER0: key 16, display 16, flags 4, numFields 4 (at 36), field pointer (at 40).
                    int count = Marshal.ReadInt32(layer, 36); var fields = Marshal.ReadIntPtr(layer, 40);
                    var known = new HashSet<Guid>();
                    for (int i = 0; i < count; i++) known.Add(Marshal.PtrToStructure<Guid>(Marshal.ReadIntPtr(fields, i * 16)));
                    foreach (var (field, _) in Conditions(rule)) if (!known.Contains(field)) problems.Add(rule.Layer + " has no condition " + field + ".");
                }
                finally { FwpmFreeMemory0(ref layer); }
            }
        }
        finally { FwpmEngineClose0(engine); }
        return problems;
    }

    /// <summary>Removes Mason's filters, sublayer and provider (administrator). Missing ones are fine.</summary>
    public static void Remove(int ruleCount = 32)
    {
        Open(out var engine);
        try
        {
            Check(FwpmTransactionBegin0(engine, 0));
            try
            {
                for (int i = 0; i < ruleCount; i++) { var key = FilterKey(i); Check(FwpmFilterDeleteByKey0(engine, ref key), 0x80320003); }
                var sub = SubLayer; Check(FwpmSubLayerDeleteByKey0(engine, ref sub), 0x80320007);
                var provider = Provider; Check(FwpmProviderDeleteByKey0(engine, ref provider), 0x80320005);
                Check(FwpmTransactionCommit0(engine));
            }
            catch { FwpmTransactionAbort0(engine); throw; }
        }
        finally { FwpmEngineClose0(engine); }
    }

    /// <summary>Installs the rules in one transaction (administrator), replacing an older install.</summary>
    public static void Install(IReadOnlyList<CodeSandboxNetwork.Rule> rules)
    {
        var problems = Problems(rules);
        if (problems.Count > 0) throw new IOException(string.Join(" ", problems));
        Remove();
        Open(out var engine);
        var allocations = new List<IntPtr>();
        IntPtr Alloc(int size) { var p = Marshal.AllocHGlobal(size); allocations.Add(p); for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0); return p; }
        IntPtr Text(string text) { var p = Marshal.StringToHGlobalUni(text); allocations.Add(p); return p; }
        try
        {
            Check(FwpmTransactionBegin0(engine, 0));
            try
            {
                // FWPM_PROVIDER0 (64 bytes): key, display name/description, flags (persistent), data, service.
                var provider = Alloc(64); Marshal.StructureToPtr(Provider, provider, false);
                Marshal.WriteIntPtr(provider, 16, Text("Mason sandbox")); Marshal.WriteIntPtr(provider, 24, Text("Lets Mason's sandboxed commands reach Mason's proxy and local servers."));
                Marshal.WriteInt32(provider, 32, 1);
                Check(FwpmProviderAdd0(engine, provider, IntPtr.Zero));
                // FWPM_SUBLAYER0 (72 bytes): key, display, flags (persistent), provider key pointer, data, weight.
                var providerKey = Alloc(16); Marshal.StructureToPtr(Provider, providerKey, false);
                var sublayer = Alloc(72); Marshal.StructureToPtr(SubLayer, sublayer, false);
                Marshal.WriteIntPtr(sublayer, 16, Text("Mason sandbox")); Marshal.WriteIntPtr(sublayer, 24, Text("Mason sandbox network rules"));
                Marshal.WriteInt32(sublayer, 32, 1); Marshal.WriteIntPtr(sublayer, 40, providerKey); Marshal.WriteInt16(sublayer, 64, unchecked((short)0xFFFF));
                Check(FwpmSubLayerAdd0(engine, sublayer, IntPtr.Zero));
                for (int index = 0; index < rules.Count; index++)
                {
                    var rule = rules[index]; bool v6 = rule.Layer.EndsWith("_V6", StringComparison.Ordinal);
                    var conditions = Conditions(rule);
                    var block = Alloc(40 * conditions.Count);
                    for (int c = 0; c < conditions.Count; c++)
                    {
                        // FWPM_FILTER_CONDITION0 (40 bytes): field key, match type (at 16), value type (at 24), value (at 32).
                        var at = block + 40 * c; var (field, value) = conditions[c];
                        Marshal.StructureToPtr(field, at, false);
                        if (field == UserId)
                        {
                            var descriptor = new RawSecurityDescriptor(value); var bytes = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(bytes, 0);
                            var data = Alloc(bytes.Length); Marshal.Copy(bytes, 0, data, bytes.Length);
                            var blob = Alloc(16); Marshal.WriteInt32(blob, 0, bytes.Length); Marshal.WriteIntPtr(blob, 8, data);
                            Marshal.WriteInt32(at, 16, 0); Marshal.WriteInt32(at, 24, 14); Marshal.WriteIntPtr(at, 32, blob);
                        }
                        else if (field == PackageId)
                        {
                            // FWP_MATCH_NOT_EQUAL (10) against an FWP_SID (13): any app container, never an ordinary process.
                            var sid = new SecurityIdentifier(value); var bytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(bytes, 0);
                            var data = Alloc(bytes.Length); Marshal.Copy(bytes, 0, data, bytes.Length);
                            Marshal.WriteInt32(at, 16, 10); Marshal.WriteInt32(at, 24, 13); Marshal.WriteIntPtr(at, 32, data);
                        }
                        else if (field == RemotePort || field == LocalPort)
                        {
                            var range = Alloc(32); var parts = value.Split('-');
                            Marshal.WriteInt32(range, 0, 2); Marshal.WriteInt16(range, 8, unchecked((short)ushort.Parse(parts[0])));
                            Marshal.WriteInt32(range, 16, 2); Marshal.WriteInt16(range, 24, unchecked((short)ushort.Parse(parts[1])));
                            Marshal.WriteInt32(at, 16, 5); Marshal.WriteInt32(at, 24, 0x102); Marshal.WriteIntPtr(at, 32, range);
                        }
                        else if (!v6)
                        {
                            var bytes = IPAddress.Parse(value).GetAddressBytes();
                            Marshal.WriteInt32(at, 16, 0); Marshal.WriteInt32(at, 24, 3); Marshal.WriteInt32(at, 32, (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
                        }
                        else
                        {
                            var address = Alloc(16); Marshal.Copy(IPAddress.Parse(value).GetAddressBytes(), 0, address, 16);
                            Marshal.WriteInt32(at, 16, 0); Marshal.WriteInt32(at, 24, 11); Marshal.WriteIntPtr(at, 32, address);
                        }
                    }
                    // FWPM_FILTER0 (200 bytes): key, display, flags (persistent | clear action right) at 32, provider key at 40,
                    // layer at 64, sublayer at 80, weight (UINT8 15) at 96, condition count at 112, conditions at 120,
                    // action (permit) at 128.
                    var filter = Alloc(200); Marshal.StructureToPtr(FilterKey(index), filter, false);
                    Marshal.WriteIntPtr(filter, 16, Text(rule.Name)); Marshal.WriteIntPtr(filter, 24, Text("Mason sandbox"));
                    Marshal.WriteInt32(filter, 32, 1 | 8); Marshal.WriteIntPtr(filter, 40, providerKey);
                    Marshal.StructureToPtr(LayerKey(rule.Layer), filter + 64, false); Marshal.StructureToPtr(SubLayer, filter + 80, false);
                    Marshal.WriteInt32(filter, 96, 1); Marshal.WriteByte(filter, 104, 15);
                    Marshal.WriteInt32(filter, 112, conditions.Count); Marshal.WriteIntPtr(filter, 120, block);
                    Marshal.WriteInt32(filter, 128, 0x1002);
                    Check(FwpmFilterAdd0(engine, filter, IntPtr.Zero, out _));
                }
                Check(FwpmTransactionCommit0(engine));
            }
            catch { FwpmTransactionAbort0(engine); throw; }
        }
        finally { FwpmEngineClose0(engine); foreach (var p in allocations) Marshal.FreeHGlobal(p); }
    }

    /// <summary>How many of Mason's filters are installed; -1 when Windows will not say (reading the filtering engine
    /// needs administrator rights on current Windows, so the app relies on the setup's record instead).</summary>
    public static int InstalledFilters(int ruleCount)
    {
        if (FwpmEngineOpen0(null, 10, IntPtr.Zero, IntPtr.Zero, out var engine) != 0) return -1;
        try
        {
            int found = 0;
            for (int i = 0; i < ruleCount; i++)
            {
                var key = FilterKey(i); uint error = FwpmFilterGetByKey0(engine, ref key, out var filter);
                if (error == 0) { found++; FwpmFreeMemory0(ref filter); } else if (error != 0x80320003) return -1;
            }
            return found;
        }
        finally { FwpmEngineClose0(engine); }
    }

    static void Open(out IntPtr engine) => Check(FwpmEngineOpen0(null, 10, IntPtr.Zero, IntPtr.Zero, out engine));
    static void Check(uint error, uint allowed = 0) { if (error != 0 && error != allowed) throw new Win32Exception(unchecked((int)error), "Windows Filtering Platform error 0x" + error.ToString("x8") + "."); }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)] static extern uint FwpmEngineOpen0(string? server, uint authn, IntPtr identity, IntPtr session, out IntPtr engine);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmEngineClose0(IntPtr engine);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionCommit0(IntPtr engine);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionAbort0(IntPtr engine);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmProviderAdd0(IntPtr engine, IntPtr provider, IntPtr descriptor);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmProviderDeleteByKey0(IntPtr engine, ref Guid key);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmSubLayerAdd0(IntPtr engine, IntPtr sublayer, IntPtr descriptor);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmSubLayerDeleteByKey0(IntPtr engine, ref Guid key);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterAdd0(IntPtr engine, IntPtr filter, IntPtr descriptor, out ulong id);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterDeleteByKey0(IntPtr engine, ref Guid key);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterGetByKey0(IntPtr engine, ref Guid key, out IntPtr filter);
    [DllImport("fwpuclnt.dll")] static extern uint FwpmLayerGetByKey0(IntPtr engine, in Guid key, out IntPtr layer);
    [DllImport("fwpuclnt.dll")] static extern void FwpmFreeMemory0(ref IntPtr memory);
}
