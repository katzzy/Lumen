using Lumen.Models;

namespace Lumen.Terminal;

public enum ScriptStepKind
{
    Send,
    SendLine,
    Wait,
    Expect,
    Log
}

public sealed record ScriptStep(
    ScriptStepKind Kind,
    string Text,
    int TimeoutMs = 10000,
    bool IsRegex = true,
    bool ContinueOnTimeout = false);

public static class AutomationScript
{
    /// <summary>Separators between a script command and its argument.</summary>
    private static readonly System.Buffers.SearchValues<char> ArgumentSeparators =
        System.Buffers.SearchValues.Create(" \t");

    public const int DefaultExpectTimeoutMs = 10000;
    public const int MinExpectTimeoutMs = 100;
    public const int MaxExpectTimeoutMs = 600000;

    public const string HelpText =
        "脚本命令：\n" +
        "  send <转义文本>           发送原始字节，支持 \\x1B、\\r\\n、^C、\\^\n" +
        "  sendline <文本>           发送文本并追加回车（首尾空格原样发送）\n" +
        "  wait <毫秒>               等待\n" +
        "  expect @<毫秒> <正则>     等待设备输出匹配；超时中止脚本\n" +
        "  expect? @<毫秒> <正则>    同上，但超时后继续执行\n" +
        "  expect! @<毫秒> <文本>    按字面量等待，超时中止\n" +
        "  expect!? @<毫秒> <文本>   字面量 + 超时继续\n" +
        "  log <文本>                在终端显示本地提示\n" +
        "# 开头为注释；超时只能写成 @<毫秒>，行尾数字属于匹配模式";

    public static bool TryParse(string? script, out List<ScriptStep> steps, out string error)
    {
        steps = new List<ScriptStep>();
        error = "";
        var lines = (script ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            // Only leading whitespace is ignored: send/sendline must be able to
            // transmit trailing spaces.
            var line = lines[i].TrimStart();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            int space = line.IndexOfAny(ArgumentSeparators);
            var command = (space < 0 ? line : line[..space]).ToLowerInvariant();
            var argument = space < 0 ? "" : line[(space + 1)..];

            switch (command)
            {
                case "send":
                    if (argument.Length == 0) return Fail(i, "send 缺少内容", out steps, out error);
                    steps.Add(new ScriptStep(ScriptStepKind.Send, argument));
                    break;
                case "sendline":
                    steps.Add(new ScriptStep(ScriptStepKind.SendLine, argument));
                    break;
                case "wait":
                case "sleep":
                    if (!int.TryParse(argument.Trim(), out int waitMs) || waitMs < 0 || waitMs > 3600000)
                        return Fail(i, "wait 需要 0 - 3600000 毫秒", out steps, out error);
                    steps.Add(new ScriptStep(ScriptStepKind.Wait, argument.Trim(), waitMs));
                    break;
                case "expect":
                case "expect?":
                    if (!TryParseExpect(
                            argument, isRegex: true, continueOnTimeout: command.EndsWith('?'),
                            out var expectStep, out var expectError))
                    {
                        return Fail(i, expectError, out steps, out error);
                    }
                    steps.Add(expectStep!);
                    break;
                case "expect!":
                case "expect!?":
                    if (!TryParseExpect(
                            argument, isRegex: false, continueOnTimeout: command.EndsWith('?'),
                            out var literalStep, out var literalError))
                    {
                        return Fail(i, literalError, out steps, out error);
                    }
                    steps.Add(literalStep!);
                    break;
                case "log":
                    steps.Add(new ScriptStep(ScriptStepKind.Log, argument.Trim()));
                    break;
                default:
                    return Fail(i, $"未知脚本命令：{command}", out steps, out error);
            }
        }

        return true;
    }

    private static bool TryParseExpect(
        string argument, bool isRegex, bool continueOnTimeout, out ScriptStep? step, out string error)
    {
        step = null;
        error = "";

        var text = argument.Trim();
        int timeout = DefaultExpectTimeoutMs;

        // Only the explicit "@500" form sets the timeout. An implicit trailing
        // number made "expect Listening on port 80" fail (and "port 8080" wait
        // for a pattern with the port cut off).
        if (text.Length > 2 && text[0] == '@')
        {
            int firstSpace = text.IndexOfAny(ArgumentSeparators);
            if (firstSpace > 1 && int.TryParse(text[1..firstSpace], out int explicitMs))
            {
                if (explicitMs < MinExpectTimeoutMs || explicitMs > MaxExpectTimeoutMs)
                {
                    error = $"expect 超时需在 {MinExpectTimeoutMs} - {MaxExpectTimeoutMs} 毫秒之间";
                    return false;
                }
                timeout = explicitMs;
                text = text[(firstSpace + 1)..].Trim();
            }
        }

        if (text.Length == 0)
        {
            error = "expect 缺少匹配模式";
            return false;
        }

        if (isRegex && !RegexFactory.TryCompile(text, out _, out string regexError))
        {
            error = $"expect 正则无效：{regexError}";
            return false;
        }

        step = new ScriptStep(ScriptStepKind.Expect, text, timeout, isRegex, continueOnTimeout);
        return true;
    }

    private static bool Fail(
        int lineIndex, string message, out List<ScriptStep> steps, out string error)
    {
        steps = new List<ScriptStep>();
        error = $"第 {lineIndex + 1} 行：{message}";
        return false;
    }
}

public static class AutomationScriptRunner
{
    public static async Task RunAsync(
        IReadOnlyList<ScriptStep> steps,
        TerminalSession session,
        IProgress<string>? progress,
        CancellationToken token)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (session.InputLocked) throw new OperationCanceledException();
            var step = steps[i];
            progress?.Report($"脚本 {i + 1}/{steps.Count}：{step.Kind}");

            switch (step.Kind)
            {
                case ScriptStepKind.Send:
                case ScriptStepKind.SendLine:
                    if (!session.TryEncodeEscaped(step.Text, out var bytes, out string encodeError))
                    {
                        throw new InvalidOperationException($"无法解析转义文本：{encodeError}");
                    }
                    if (step.Kind == ScriptStepKind.SendLine)
                    {
                        Array.Resize(ref bytes, bytes.Length + 1);
                        bytes[^1] = 0x0D;
                    }
                    // Exclude output from before this command from the next
                    // expect window, while still capturing a synchronous echo.
                    session.MarkExpectBoundary();
                    if (!session.SendBytes(bytes))
                    {
                        throw new InvalidOperationException("发送失败，会话未连接或已锁定");
                    }
                    break;

                case ScriptStepKind.Wait:
                    await Task.Delay(step.TimeoutMs, token).ConfigureAwait(false);
                    break;

                case ScriptStepKind.Expect:
                    bool matched = await session.WaitForOutputAsync(
                        step.Text, step.IsRegex, step.TimeoutMs, token).ConfigureAwait(false);
                    if (!matched)
                    {
                        // Sending the next step after a missed prompt could type a
                        // password or command into the wrong context, so a timeout
                        // ends the script unless the step opted out with "?".
                        if (!step.ContinueOnTimeout)
                        {
                            throw new InvalidOperationException($"等待输出超时（{step.TimeoutMs} ms）：{step.Text}");
                        }
                        session.InjectSystem($"脚本：等待输出超时，继续执行：{step.Text}", true);
                    }
                    break;

                case ScriptStepKind.Log:
                    session.InjectSystem($"脚本：{step.Text}");
                    break;
            }
        }

        progress?.Report("脚本执行完成");
    }
}
