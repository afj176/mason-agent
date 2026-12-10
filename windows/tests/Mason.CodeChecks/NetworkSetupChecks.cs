using System.Net.Sockets;
using System.Text;
using Mason.Code;
using Microsoft.Win32;

/// <summary>§7 checks that need no administrator rights: the rules the setup installs, that Windows knows their layers and
/// conditions, how the app detects a missing or older setup, the proxy variables, and the proxy's refusals.</summary>
static class NetworkSetupChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var rules = CodeSandboxNetwork.Rules();
        string network = CodeSandboxNetwork.CapabilitySid(CodeSandboxNetwork.NetworkCapability), local = CodeSandboxNetwork.CapabilitySid(CodeSandboxNetwork.LocalServersCapability);
        check(network.StartsWith("S-1-15-3-", StringComparison.Ordinal) && local.StartsWith("S-1-15-3-", StringComparison.Ordinal) && network != local, "Network and Local servers are two distinct capabilities");
        check(rules.All(r => r.RemoteAddress is "127.0.0.1" or "::1"), "Every rule is limited to loopback; nothing permits another address");
        check(rules.Where(r => r.Capability == network).All(r => r.Layer.Contains("CONNECT") && r.FirstPort == CodeSandboxNetwork.FirstProxyPort && r.LastPort == CodeSandboxNetwork.LastProxyPort),
            "The network capability may only connect to Mason's proxy ports");
        check(rules.Where(r => r.Capability == local).Select(r => r.Layer).Distinct().Count() == 6, "Local servers may connect, listen and accept on loopback, IPv4 and IPv6");
        check(rules.Select((r, i) => CodeSandboxFirewall.FilterKey(i)).Distinct().Count() == rules.Count, "Each rule has its own fixed filter key, so re-running the setup replaces it");
        var conditions = CodeSandboxFirewall.Conditions(rules[0]);
        check(conditions.Count == 4 && conditions[1].Value == CodeSandboxFirewall.AnyPackage && conditions[0].Value == "O:SYG:SYD:(A;;CC;;;WD)(A;;CC;;;" + network + ")(A;;CC;;;" + CodeSandboxNetwork.CapabilityGroupSid(CodeSandboxNetwork.NetworkCapability) + ")" && rules.Where(r => r.Capability.Length > 0).All(r => r.CapabilityGroup.StartsWith("S-1-5-32-", StringComparison.Ordinal)) && conditions[3].Value == CodeSandboxNetwork.FirstProxyPort + "-" + CodeSandboxNetwork.LastProxyPort,
            "The proxy rule matches an app container holding the capability (and its group SID, for write-restricted tokens), loopback and the proxy port range");
        var accepts = rules.Where(r => r.Capability.Length == 0).ToArray();
        check(accepts.Length == 2 && accepts.All(r => r.Layer.StartsWith("ALE_AUTH_RECV_ACCEPT", StringComparison.Ordinal) && r.RemoteAddress is "127.0.0.1" or "::1" && r.FirstPort == CodeSandboxNetwork.FirstProxyPort && r.LastPort == CodeSandboxNetwork.LastProxyPort) &&
            CodeSandboxFirewall.Conditions(accepts[0]).Count == 2 && CodeSandboxFirewall.Conditions(accepts[0])[1].Value == CodeSandboxNetwork.FirstProxyPort + "-" + CodeSandboxNetwork.LastProxyPort,
            "Only Mason's proxy ports may accept loopback connections from sandboxed commands; no other loopback port is opened on the receiving side");
        check(CodeSandboxFirewall.Conditions(rules[4]).Count == 3 && CodeSandboxFirewall.Inbound(rules[4]), "A listen rule tests the local address and has no port limit");
        // Reading the filtering engine needs administrator rights; unelevated, every lookup is refused (error 5) and the
        // count says "unknown" instead of zero. Elevated (the setup), every layer must resolve.
        var problems = CodeSandboxFirewall.Problems(rules);
        bool elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        check(elevated ? problems.Count == 0 : problems.All(p => p.Contains("0x00000005")), elevated ? "Windows knows every layer and condition the rules use" + (problems.Count == 0 ? "" : ": " + string.Join(" ", problems)) : "Unelevated, layer lookups are refused (the setup checks them as administrator)");
        int installed = CodeSandboxFirewall.InstalledFilters(rules.Count);
        check(elevated ? installed >= 0 : installed == -1 || installed >= 0, $"Installed filters: {(installed < 0 ? "unknown without administrator rights, so the app reads the setup record" : installed + " of " + rules.Count)}");

        // Detection against a stand-in for HKLM.
        const string area = @"Software\Mason\CodeChecks\NetworkSetup";
        Registry.CurrentUser.DeleteSubKeyTree(area, false);
        using (var root = Registry.CurrentUser.CreateSubKey(area))
        {
            check(CodeSandboxNetwork.State(root) == CodeSandboxNetwork.SetupState.Missing, "No setup record reads as missing");
            using (var record = root.CreateSubKey(CodeSandboxNetwork.SetupKey))
            {
                record.SetValue("State", "Installed"); record.SetValue("Revision", CodeSandboxNetwork.Revision - 1, RegistryValueKind.DWord); record.SetValue("Capability", network);
                check(CodeSandboxNetwork.State(root) == CodeSandboxNetwork.SetupState.Outdated, "An older revision reads as outdated, so the app offers the setup again");
                record.SetValue("Revision", CodeSandboxNetwork.Revision, RegistryValueKind.DWord);
                check(CodeSandboxNetwork.State(root) == CodeSandboxNetwork.SetupState.Current, "The current revision with this capability reads as current");
                record.SetValue("State", "Failed");
                check(CodeSandboxNetwork.State(root) == CodeSandboxNetwork.SetupState.Missing, "A failed install reads as missing");
            }
        }
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Mason\CodeChecks\NetworkSetup", false);

        var plain = CodeSandboxNetwork.ProxyVariables("http://mason:t@127.0.0.1:47800", false).Select(v => v.Name).ToArray();
        check(plain.SequenceEqual(["HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy"]), "Every command gets HTTP_PROXY, HTTPS_PROXY and ALL_PROXY in both spellings");
        var withLocal = CodeSandboxNetwork.ProxyVariables("http://mason:t@127.0.0.1:47800", true);
        check(withLocal.Any(v => v.Name == "NO_PROXY" && v.Value.Contains("localhost")) && withLocal.Any(v => v.Name == "no_proxy"), "Local servers adds NO_PROXY for localhost");

        // The proxy itself, from this process: its token is required and Mason's network rules still apply.
        var asked = new List<string>();
        var access = new CodeNetworkAccess((host, _) => { asked.Add(host); return Task.FromResult(false); });
        using var proxy = new CodeNetworkProxy(access, CancellationToken.None);
        check(proxy.Port is >= CodeSandboxNetwork.FirstProxyPort and <= CodeSandboxNetwork.LastProxyPort && proxy.Url.Contains("@127.0.0.1:"), "The proxy listens on loopback in Mason's port range");
        string credential = Convert.ToBase64String(Encoding.ASCII.GetBytes(new Uri(proxy.Url).UserInfo));
        check((await Ask(proxy.Port, "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n")).StartsWith("HTTP/1.1 407"), "Without the command's token the proxy answers 407");
        check((await Ask(proxy.Port, $"CONNECT example.com:443 HTTP/1.1\r\nProxy-Authorization: Basic {Convert.ToBase64String(Encoding.ASCII.GetBytes("mason:wrong"))}\r\n\r\n")).StartsWith("HTTP/1.1 407"), "A wrong token is refused");
        var declined = await Ask(proxy.Port, $"CONNECT example.com:443 HTTP/1.1\r\nProxy-Authorization: Basic {credential}\r\n\r\n");
        check(declined.StartsWith("HTTP/1.1 403") && asked.Contains("example.com"), "A new host asks first; declined is 403");
        var lan = await Ask(proxy.Port, $"GET http://192.168.1.10/ HTTP/1.1\r\nProxy-Authorization: Basic {credential}\r\n\r\n");
        check(lan.StartsWith("HTTP/1.1 403") && !asked.Contains("192.168.1.10"), "Private addresses are refused without asking");
        var https = await Ask(proxy.Port, $"GET https://example.com/ HTTP/1.1\r\nProxy-Authorization: Basic {credential}\r\n\r\n");
        check(https.StartsWith("HTTP/1.1 400"), "HTTPS must use CONNECT");
    }

    static async Task<string> Ask(int port, string request)
    {
        using var client = new TcpClient(); await client.ConnectAsync("127.0.0.1", port);
        var stream = client.GetStream(); await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[4096]; int read = await stream.ReadAsync(buffer);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }
}
