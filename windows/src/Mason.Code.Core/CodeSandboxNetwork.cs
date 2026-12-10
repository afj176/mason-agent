using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace Mason.Code;

/// <summary>
/// §7 network for every program, not only the runtimes Mason adapts. Commands reach the internet through Mason's local
/// proxy (HTTP_PROXY and friends); an app container may only reach it after the one-time administrator setup has
/// installed Windows Filtering Platform rules that let processes holding Mason's network capability connect to the
/// proxy ports on loopback, and, for projects with Local servers on, bind and reach any loopback port. The rules match a
/// capability, not a project, so one setup covers every project. Everything else stays blocked as before.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CodeSandboxNetwork
{
    public const string NetworkCapability = "Mason.Sandbox.Network.v1", LocalServersCapability = "Mason.Sandbox.LocalServers.v1";
    public const string SetupKey = @"SOFTWARE\Mason\SandboxNetwork";
    /// <summary>Raised whenever the rules change; an older install is offered again. 2: the rules also grant each
    /// capability's group SID, so write-restricted sandbox tokens pass them (sandbox.md §7).</summary>
    public const int Revision = 2;
    public const int FirstProxyPort = 47800, LastProxyPort = 47899;

    public static string CapabilitySid(string name) => Derive(name, false);
    /// <summary>The capability's group SID (S-1-5-32-…), which a restricted token can hold as a restricting SID.</summary>
    public static string CapabilityGroupSid(string name) => Derive(name, true);
    static string Derive(string name, bool group)
    {
        if (!DeriveCapabilitySidsFromName(name, out var groups, out uint groupCount, out var capabilities, out uint count)) throw new Win32Exception();
        try
        {
            if (count != 1 || groupCount != 1) throw new IOException("Unexpected capability for " + name + ".");
            return new SecurityIdentifier(Marshal.ReadIntPtr(group ? groups : capabilities)).Value;
        }
        finally
        {
            for (int i = 0; i < groupCount; i++) LocalFree(Marshal.ReadIntPtr(groups, i * IntPtr.Size));
            for (int i = 0; i < count; i++) LocalFree(Marshal.ReadIntPtr(capabilities, i * IntPtr.Size));
            LocalFree(groups); LocalFree(capabilities);
        }
    }

    public enum SetupState { Missing, Outdated, Current }
    /// <summary>What the administrator setup left in HKLM: missing, an older revision, or this one.</summary>
    public static SetupState State(RegistryKey? machine = null)
    {
        using var key = (machine ?? Registry.LocalMachine).OpenSubKey(SetupKey);
        if (key?.GetValue("State") as string != "Installed") return SetupState.Missing;
        return key.GetValue("Revision") is int revision && revision == Revision && key.GetValue("Capability") as string == CapabilitySid(NetworkCapability) ? SetupState.Current : SetupState.Outdated;
    }
    public static bool Ready => State() == SetupState.Current;

    /// <summary>One Windows Filtering Platform rule the setup installs: permit, for tokens holding the capability.</summary>
    public sealed record Rule(string Name, string Layer, string Capability, string RemoteAddress, int FirstPort, int LastPort)
    {
        /// <summary>The capability's group SID, granted next to it (CodeSandboxFirewall.UserCondition).</summary>
        public string CapabilityGroup { get; init; } = "";
    }
    /// <summary>The rules, generated here so they can be checked without administrator rights.</summary>
    public static IReadOnlyList<Rule> Rules()
    {
        string network = CapabilitySid(NetworkCapability), local = CapabilitySid(LocalServersCapability), networkGroup = CapabilityGroupSid(NetworkCapability), localGroup = CapabilityGroupSid(LocalServersCapability);
        return
        [
            new("Mason sandbox: reach Mason's proxy (IPv4)", "ALE_AUTH_CONNECT_V4", network, "127.0.0.1", FirstProxyPort, LastProxyPort) { CapabilityGroup = networkGroup },
            new("Mason sandbox: reach Mason's proxy (IPv6)", "ALE_AUTH_CONNECT_V6", network, "::1", FirstProxyPort, LastProxyPort) { CapabilityGroup = networkGroup },
            new("Mason sandbox: reach local servers (IPv4)", "ALE_AUTH_CONNECT_V4", local, "127.0.0.1", 1, 65535) { CapabilityGroup = localGroup },
            new("Mason sandbox: reach local servers (IPv6)", "ALE_AUTH_CONNECT_V6", local, "::1", 1, 65535) { CapabilityGroup = localGroup },
            new("Mason sandbox: run local servers (IPv4)", "ALE_AUTH_LISTEN_V4", local, "127.0.0.1", 1, 65535) { CapabilityGroup = localGroup },
            new("Mason sandbox: run local servers (IPv6)", "ALE_AUTH_LISTEN_V6", local, "::1", 1, 65535) { CapabilityGroup = localGroup },
            new("Mason sandbox: accept local connections (IPv4)", "ALE_AUTH_RECV_ACCEPT_V4", local, "127.0.0.1", 1, 65535) { CapabilityGroup = localGroup },
            new("Mason sandbox: accept local connections (IPv6)", "ALE_AUTH_RECV_ACCEPT_V6", local, "::1", 1, 65535) { CapabilityGroup = localGroup },
            // The receiving side. Windows' app container loopback filter blocks an ordinary process (Mason's proxy) from
            // accepting a loopback connection that comes from an app container, and for write-restricted sandbox tokens that
            // receiving-side block is the loopback boundary (Windows' connect-side block does not match them). So only the
            // proxy ports are opened, never other loopback ports: the proxy itself refuses a connection without the per-run
            // credentials, which only a command with the network allowed is given.
            new("Mason sandbox: Mason's proxy accepts sandboxed commands (IPv4)", "ALE_AUTH_RECV_ACCEPT_V4", "", "127.0.0.1", FirstProxyPort, LastProxyPort),
            new("Mason sandbox: Mason's proxy accepts sandboxed commands (IPv6)", "ALE_AUTH_RECV_ACCEPT_V6", "", "::1", FirstProxyPort, LastProxyPort),
        ];
    }

    /// <summary>The proxy variables programs read. Both spellings: Windows programs read names in any case, but MSYS
    /// programs in Git Bash (curl, git) see names as written and read only the lowercase ones. NO_PROXY keeps loopback
    /// direct when the project runs local servers.</summary>
    public static IReadOnlyList<(string Name, string Value)> ProxyVariables(string proxyUrl, bool localServers)
    {
        var values = new List<(string, string)>();
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) { values.Add((name, proxyUrl)); values.Add((name.ToLowerInvariant(), proxyUrl)); }
        if (localServers) { values.Add(("NO_PROXY", "localhost,127.0.0.1,::1")); values.Add(("no_proxy", "localhost,127.0.0.1,::1")); }
        return values;
    }

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool DeriveCapabilitySidsFromName(string name, out IntPtr groups, out uint groupCount, out IntPtr capabilities, out uint capabilityCount);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
}
