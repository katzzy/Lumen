using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows.Automation;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: Lumen.Bench <absolute-exe> <uia|json-file> [warm-samples] [first-path-exe ...]");
    return 2;
}

string exe = Path.GetFullPath(args[0]);
if (args[1] == "demo" && args.Length == 5)
{
    using var process = Launch(exe);
    try
    {
        var ready = await Ready(process);
        var root = AutomationElement.FromHandle(ready);
        await Task.Delay(300);
        var button = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, args[2]))
            ?? throw new InvalidOperationException("Demo button missing: " + args[2]);
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await Task.Delay(1100);
        var terminal = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document))
            ?? throw new InvalidOperationException("Terminal UI Automation provider missing.");
        terminal.SetFocus();
        string text()
        {
            if (terminal.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) return ((ValuePattern)value).Current.Value;
            if (terminal.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) return ((TextPattern)pattern).DocumentRange.GetText(-1);
            throw new InvalidOperationException("The terminal has no Value or Text pattern.");
        }
        var counter = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, args[3]));
        long rx()
        {
            var match = Regex.Match(counter?.Current.Name ?? "", @"RX\s+([\d,]+)");
            return match.Success ? long.Parse(match.Groups[1].Value.Replace(",", "")) : -1;
        }
        void type(string value)
        {
            foreach (char c in value)
                if (!Native.PostMessage(ready, 0x102, c, 1))
                    throw new InvalidOperationException("Could not post WM_CHAR.");
        }
        void enter()
        {
            Native.PostMessage(ready, 0x100, 13, 0x1c0001);
            Native.PostMessage(ready, 0x101, 13, unchecked((int)0xc01c0001));
        }
        await Task.Delay(200);
        process.Refresh();
        long workingSet = process.WorkingSet64, privateBytes = process.PrivateMemorySize64;
        var demoSamples = new List<double>();
        string? note = null;
        try
        {
            for (int i = 0; i < 30; i++)
            {
                string word = $"z{i:x2}z";
                long sampleStart = Stopwatch.GetTimestamp();
                type(word);
                while (!text().Replace("\r", "").Replace("\n", "").Contains(word, StringComparison.Ordinal))
                {
                    if (Stopwatch.GetElapsedTime(sampleStart).TotalSeconds > 2)
                        throw new TimeoutException("Terminal has not exposed the expected echoed text: " + word);
                    await Task.Delay(2);
                }
                demoSamples.Add(Stopwatch.GetElapsedTime(sampleStart).TotalMilliseconds);
            }
        }
        catch (Exception ex) { note = ex.Message; }
        long before = rx();
        long sent = 0;
        long burstStart = Stopwatch.GetTimestamp();
        const string burstCommand = "show version";
        if (demoSamples.Count == 30)
        {
            enter();
            while (Stopwatch.GetElapsedTime(burstStart).TotalSeconds < 10)
            {
                type(burstCommand);
                enter();
                sent += burstCommand.Length + 1;
                await Task.Delay(30);
            }
            await Task.Delay(500);
        }
        long after = rx();
        File.WriteAllText(args[4], JsonSerializer.Serialize(new
        {
            SamplesMs = demoSamples, P95Ms = demoSamples.Count == 0 ? (double?)null : Percentile(demoSamples, .95),
            IdleWorkingSetBytes = workingSet, IdlePrivateBytes = privateBytes, InputChars = sent,
            RxDelta = before < 0 || after < 0 ? (long?)null : after - before,
            DurationIncludingDrain = Stopwatch.GetElapsedTime(burstStart).TotalSeconds, Note = note
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
    finally { await Close(process); }
    return 0;
}
if (args[1] == "uia")
{
    using var process = Launch(exe);
    try
    {
        var ready = await Ready(process);
        var root = AutomationElement.FromHandle(ready);
        void dump(AutomationElement node, int depth)
        {
            if (depth > 14) return;
            var data = node.Current;
            Console.WriteLine($"{new string(' ', depth)}{data.ControlType.ProgrammaticName} id={data.AutomationId} name={data.Name} hwnd={data.NativeWindowHandle}");
            foreach (AutomationElement child in node.FindAll(TreeScope.Children, Condition.TrueCondition)) dump(child, depth + 1);
        }
        await Task.Delay(400);
        if (args.Length > 2)
        {
            var button = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, args[2]));
            if (button?.GetCurrentPattern(InvokePattern.Pattern) is InvokePattern click)
            {
                click.Invoke();
                await Task.Delay(700);
            }
        }
        dump(root, 0);
    }
    finally { await Close(process); }
    return 0;
}
int samples = args.Length > 2 ? int.Parse(args[2]) : 20;
var firstPath = new List<double>();
foreach (string path in args.Skip(3))
    firstPath.Add((await Measure(Path.GetFullPath(path), readIdle: false)).Milliseconds);
var hot = new List<double>();
var memory = new List<(long WorkingSet, long Private)>();
await Measure(exe, readIdle: false);
for (int i = 0; i < samples; i++)
{
    var measurement = await Measure(exe, readIdle: i < 5);
    hot.Add(measurement.Milliseconds);
    if (measurement.WorkingSet > 0) memory.Add((measurement.WorkingSet, measurement.Private));
}
File.WriteAllText(args[1], JsonSerializer.Serialize(new
{
    StartupProxyFirstPathMs = firstPath,
    StartupWarmMs = hot,
    FirstPathP95Ms = firstPath.Count > 0 ? Percentile(firstPath, .95) : (double?)null,
    WarmP95Ms = Percentile(hot, .95),
    IdleWorkingSetBytes = memory.Select(x => x.WorkingSet),
    IdlePrivateBytes = memory.Select(x => x.Private)
}, new JsonSerializerOptions { WriteIndented = true }));
return 0;

static double Percentile(List<double> samples, double p) => samples.Order().ElementAt((int)Math.Ceiling(p * samples.Count) - 1);

static async Task<(double Milliseconds, long WorkingSet, long Private)> Measure(string exe, bool readIdle)
{
    long start = Stopwatch.GetTimestamp();
    using var process = Launch(exe);
    try
    {
        await Ready(process);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!readIdle) return (elapsed, 0, 0);
        await Task.Delay(1200);
        process.Refresh();
        return (elapsed, process.WorkingSet64, process.PrivateMemorySize64);
    }
    finally { await Close(process); }
}

static Process Launch(string exe) => Process.Start(new ProcessStartInfo(exe)
{
    UseShellExecute = false,
    WorkingDirectory = Path.GetDirectoryName(exe)!
}) ?? throw new InvalidOperationException("Could not create a process for " + exe);

static async Task<IntPtr> Ready(Process process)
{
    long start = Stopwatch.GetTimestamp();
    while (Stopwatch.GetElapsedTime(start).TotalSeconds < 12)
    {
        if (process.HasExited) throw new InvalidOperationException($"Process exited with status {process.ExitCode}.");
        process.Refresh();
        IntPtr handle = process.MainWindowHandle;
        if (handle != IntPtr.Zero && Native.SendMessageTimeout(handle, 0, 0, 0, 2, 100, out _) != 0)
            return handle;
        await Task.Delay(3);
    }
    throw new TimeoutException("No responsive main window.");
}

static async Task Close(Process process)
{
    if (process.HasExited) return;
    process.CloseMainWindow();
    using var timeout = new CancellationTokenSource(3000);
    try { await process.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) { process.Kill(); await process.WaitForExitAsync(); }
}

internal static class Native
{
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessage(IntPtr hwnd, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, nint wparam, nint lparam,
        uint flags, uint timeout, out nint result);
}
