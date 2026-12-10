using System.Net;
using System.Text.Json;

namespace Mason.Code;

/// <summary>The session's internet setting for the web tools. Default: web_fetch/web_search ask per new host. Off: the web
/// tools are not offered. Commands always have the user's own internet on Windows (no command sandbox since 2026-12-10).
/// Sessions saved before the web tools wrote 0 ("Offline"), and the retired 1 ("Ask", which also let sandboxed commands
/// ask), both read as Default; the explicit Off is 3.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CodeNetworkModeJson))]
public enum CodeNetworkMode { Default = 0, Off = 3 }

/// <summary>Reads the numbers and names any version wrote; writes the number.</summary>
public sealed class CodeNetworkModeJson : System.Text.Json.Serialization.JsonConverter<CodeNetworkMode>
{
    public override CodeNetworkMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.GetInt32() switch { 3 => CodeNetworkMode.Off, 0 or 1 or 2 => CodeNetworkMode.Default, _ => throw new JsonException("Unknown network setting.") },
        JsonTokenType.String => reader.GetString() switch { "Off" => CodeNetworkMode.Off, "Ask" or "Offline" or "Default" => CodeNetworkMode.Default, _ => throw new JsonException("Unknown network setting.") },
        _ => throw new JsonException("Unknown network setting.")
    };
    public override void Write(Utf8JsonWriter writer, CodeNetworkMode value, JsonSerializerOptions options) => writer.WriteNumberValue((int)value);
}

/// <summary>Exact destination policy for the web tools: public DNS hosts and public addresses only.</summary>
public static class CodeNetworkPolicy
{
    public static string Host(string value,int port)
    {
        if(port is not (443 or 80)||value.Length is <3 or >253||value!=value.Trim()||value.EndsWith('.')||IPAddress.TryParse(value,out _)||Uri.CheckHostName(value)!=UriHostNameType.Dns)
            throw new UnauthorizedAccessException("Web access requires a DNS hostname and port 443 (HTTPS) or 80 (HTTP).");
        value=value.ToLowerInvariant();
        if(!value.Contains('.')||value=="localhost"||value.EndsWith(".localhost")||value.EndsWith(".local")||value.Split('.').Any(p=>p.Length is <1 or >63||p[0]=='-'||p[^1]=='-'||p.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-')))
            throw new UnauthorizedAccessException("Local or malformed network destination denied.");
        return value;
    }
    public static bool Public(IPAddress address)
    {
        if(address.IsIPv4MappedToIPv6)address=address.MapToIPv4();
        var b=address.GetAddressBytes();
        if(b.Length==4)return b[0]!=0&&b[0]!=10&&b[0]!=127&&b[0]<224&&!(b[0]==169&&b[1]==254)&&!(b[0]==172&&b[1]>=16&&b[1]<=31)&&!(b[0]==192&&(b[1]==168||b[1]==0||b[1]==2))&&!(b[0]==100&&b[1]>=64&&b[1]<=127)&&!(b[0]==198&&(b[1] is 18 or 19||b[1]==51&&b[2]==100))&&!(b[0]==203&&b[1]==0&&b[2]==113);
        // Admit global unicast only. Reject documentation, transition and embedded-v4 forms.
        return b.Length==16&&(b[0]&0xe0)==0x20&&!(b[0]==0x20&&b[1]==0x01&&(b[2]<2||b[2]==0x0d&&b[3]==0xb8))&&!(b[0]==0x20&&b[1]==0x02);
    }
}
