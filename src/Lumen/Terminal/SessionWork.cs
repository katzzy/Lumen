namespace Lumen.Terminal;

/// <summary>
/// Names the work in progress that closing a tab or the window would interrupt.
/// The close paths ask before throwing such work away.
/// </summary>
internal static class SessionWork
{
    public const string TransferLabel = "文件传输";
    public const string ScriptLabel = "脚本执行";
    public const string PasteLabel = "粘贴";

    /// <summary>Returns the running work, or null when the session is idle.</summary>
    public static string? Describe(TerminalSession? session)
    {
        if (session is null) return null;
        // A transfer owns the transport while it runs, so it is reported first.
        if (session.IsTransferActive) return TransferLabel;
        if (session.IsScriptRunning) return ScriptLabel;
        if (session.IsPasting) return PasteLabel;
        return null;
    }
}
