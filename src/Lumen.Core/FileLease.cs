namespace Lumen.Core;

public static class FileLease
{
    public static async Task<FileStream> AcquireAsync(string path, string busyMessage, CancellationToken token = default)
    {
        string lockPath = path + ".lock";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
            {
                try { await Task.Delay(50, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new IOException(busyMessage, ex); }
            }
        }
    }
}
