namespace Remote;

internal sealed record Access(string Role, string[] Pcs)
{
    public const string GuestPrefix = "guest:";

    public bool Admin => Role == "admin";

    public bool Guest => Role == "guest";

    public bool View => Role is not ("admin" or "control");

    public bool Sees(string pcId) => Admin || Pcs == null || Pcs.Contains(pcId ?? "");

    public static bool ValidRole(string role) => role is "admin" or "control" or "view";

    public static bool IsGuest(string email) => email?.StartsWith(GuestPrefix, StringComparison.Ordinal) == true;

    private static readonly string[] AccountPaths =
    {
        "/api/confirm", "/api/account", "/api/account/password", "/api/account/email", "/api/account/email/code",
        "/api/account/sessions/revoke", "/api/totp/setup", "/api/totp/enable", "/api/totp/disable",
    };

    private static readonly string[] ControlPaths =
    {
        "/api/files/list", "/api/files/upload", "/api/files/ticket", "/api/files/download", "/api/clipboard/image",
        "/api/display", "/api/procs", "/api/procs/kill",
    };

    public bool Allows(string path, bool get, string pcId)
    {
        if (Admin)
            return true;
        path = (path ?? "").ToLowerInvariant();
        if (path is "/api/me" or "/api/logout" || path == "/api/pcs" && get)
            return true;
        if (path == "/ws")
            return Sees(pcId);
        if (Guest)
            return false;
        if (AccountPaths.Contains(path))
            return true;
        return Role == "control" && Sees(pcId) && (ControlPaths.Contains(path) || path == "/api/system" && get);
    }

    public static bool MaySend(string type, bool guest) =>
        type is "ping" or "ack" or "cfg" or "keyframe" || !guest && type is ("chat" or "audio");

    public static bool MayReceive(string type, bool guest) =>
        type is "info" or "net" or "cursor" or "codec" or "blocked" or "hostClosed" or "guard" or "kicked" or "offline" or "viewOnly" or "audioErr" or "pong"
        || !guest && type == "chat";
}
