using System.Net;
using System.Text.Json.Serialization;

namespace Lumen.Core;

public sealed record SshEndpoint(string Host, int Port, string User)
{
    [JsonIgnore] public string Display => $"{User}@{(Host.Contains(':') ? $"[{Host}]" : Host)}" + (Port == 22 ? "" : $":{Port}");
    [JsonIgnore] public string HostId => $"{Host.ToLowerInvariant()}|{Port}";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(User) ||
            Port is < 1 or > 65535 || User.Length > 128 ||
            User.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '@') ||
            (!IPAddress.TryParse(Host, out _) && Uri.CheckHostName(Host) != UriHostNameType.Dns))
            throw new FormatException("Use ssh [-p port] user@host.");
    }

    public static SshEndpoint Parse(string command)
    {
        var words = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is not (2 or 4) || !words[0].Equals("ssh", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Use ssh [-p port] user@host.");
        int port = 22;
        if (words.Length == 4 && (words[1] != "-p" || !int.TryParse(words[2], out port)))
            throw new FormatException("Use ssh [-p port] user@host.");
        string target = words[^1];
        int separator = target.IndexOf('@');
        if (separator < 1) throw new FormatException("Specify the SSH username, for example ssh user@host.");
        string host = target[(separator + 1)..];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        var endpoint = new SshEndpoint(host, port, target[..separator]);
        endpoint.Validate();
        return endpoint;
    }
}
