using System.Security.Cryptography;
using System.Text;
using Lumen.Core;
using Lumen.Ssh;

internal static class LiveSshCheck
{
    public static async Task RunAsync(SshEndpoint endpoint, string[] fingerprints)
    {
        Console.WriteLine("Enter the SSH password (input is hidden).");
        byte[] password = ReadPassword();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        try
        {
            var initial = new TerminalSize(90, 29);
            await using var connection = await SshConnection.OpenAsync(endpoint, password, initial, (key, _) =>
            {
                if (!fingerprints.Contains(key.Fingerprint, StringComparer.Ordinal))
                    throw new IOException($"The received fingerprint differs from known_hosts: {key.Fingerprint}.");
                Console.WriteLine($"Verified known host key {key.Algorithm} {key.Fingerprint}");
                return Task.CompletedTask;
            }, token);
            Console.WriteLine("Authenticated and opened the remote PTY.");

            await connection.WriteAsync("printf '\\nCR_TEST_%s\\n' \"$(stty size)\"\r"u8.ToArray(), token);
            await ExpectOutputAsync(connection, "CR_TEST_29 90", token);
            Console.WriteLine("Remote command and PTY check passed: 29 rows × 90 columns.");

            await ((IPtyConnection)connection).ResizeAsync(new(103, 49), token);
            await connection.WriteAsync("printf '\\nRESIZE_TEST_%s\\n' \"$(stty size)\"\r"u8.ToArray(), token);
            await ExpectOutputAsync(connection, "RESIZE_TEST_49 103", token);
            Console.WriteLine("Remote resize verified: 49 rows × 103 columns.");
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static byte[] ReadPassword()
    {
        if (Console.IsInputRedirected) return Encoding.UTF8.GetBytes(Console.ReadLine() ?? throw new IOException("No password supplied."));
        char[] input = new char[512];
        int length = 0;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) return Encoding.UTF8.GetBytes(input, 0, length);
                if (key.Key == ConsoleKey.Backspace && length > 0) input[--length] = '\0';
                else if (!char.IsControl(key.KeyChar) && length < input.Length) input[length++] = key.KeyChar;
            }
        }
        finally { Array.Clear(input); }
    }

    private static async Task ExpectOutputAsync(IConnection connection, string marker, CancellationToken token)
    {
        var collected = new StringBuilder();
        byte[] buffer = new byte[4096];
        while (true)
        {
            int count = await connection.ReadAsync(buffer, token);
            if (count == 0) throw new IOException("Remote shell closed before returning the marker.");
            collected.Append(Encoding.UTF8.GetString(buffer.AsSpan(0, count)));
            if (collected.ToString().Contains(marker, StringComparison.Ordinal)) return;
            if (collected.Length > 32768) collected.Remove(0, 16384);
        }
    }
}
