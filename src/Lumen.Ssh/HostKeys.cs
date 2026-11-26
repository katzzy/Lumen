using System.Text.Json;
using Lumen.Core;

namespace Lumen.Ssh;

public sealed record SshHostKey(string Algorithm, string Fingerprint);

public sealed class HostKeys(string path)
{
    private readonly string destination = Path.GetFullPath(path);

    public async Task VerifyAsync(SshEndpoint endpoint, SshHostKey key,
        Func<SshHostKey, CancellationToken, Task<bool>> accept, CancellationToken token)
    {
        var known = await ReadAsync(token).ConfigureAwait(false);
        if (known.TryGetValue(endpoint.HostId, out var existing))
        {
            if (existing != key)
                throw new IOException($"SSH host key changed for {endpoint.Host}. Expected {existing.Fingerprint}, received {key.Fingerprint}.");
            return;
        }

        if (!await accept(key, token).ConfigureAwait(false))
            throw new IOException("SSH host key was not accepted.");

        await using var lease = await AcquireAsync(token).ConfigureAwait(false);
        known = await ReadAsync(token).ConfigureAwait(false);
        if (known.TryGetValue(endpoint.HostId, out existing))
        {
            if (existing != key) throw new IOException($"A different SSH host key was saved for {endpoint.Host}.");
            return;
        }
        known.Add(endpoint.HostId, key);
        await SaveAsync(known, token).ConfigureAwait(false);
    }

    public async Task ForgetAsync(SshEndpoint endpoint, CancellationToken token = default)
    {
        await using var lease = await AcquireAsync(token).ConfigureAwait(false);
        var keys = await ReadAsync(token).ConfigureAwait(false);
        if (keys.Remove(endpoint.HostId)) await SaveAsync(keys, token).ConfigureAwait(false);
    }

    private Task<FileStream> AcquireAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        return FileLease.AcquireAsync(destination, "The SSH host key store is busy. Try again.", token);
    }

    private async Task<Dictionary<string, SshHostKey>> ReadAsync(CancellationToken token)
    {
        try
        {
            await using var input = new FileStream(destination, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            return await JsonSerializer.DeserializeAsync<Dictionary<string, SshHostKey>>(input, cancellationToken: token)
                .ConfigureAwait(false) ?? throw new IOException("The SSH host key store is empty.");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    private async Task SaveAsync(Dictionary<string, SshHostKey> keys, CancellationToken token)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(output, keys, cancellationToken: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
