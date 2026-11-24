namespace Lumen.Terminal;

/// <summary>
/// Text and shape hints for the connection indicator, so the state is not conveyed
/// by colour alone (X-02). The tab dot and the status-bar dot both use this.
/// </summary>
internal static class ConnectionStateText
{
    public static string Describe(bool connected, bool connecting, bool reconnecting)
    {
        if (connected) return "已连接";
        if (connecting) return "连接中";
        return reconnecting ? "自动重连中" : "未连接";
    }

    /// <summary>Hollow dots mark a session that is not up, a filled dot means connected.</summary>
    public static bool IsHollow(bool connected, bool connecting) => !connected && !connecting;
}
