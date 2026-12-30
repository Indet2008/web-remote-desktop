using Remote;

internal sealed record LoginRequest(string Email, string Password, string Code);

internal sealed record TotpRequest(string Password, string Code);

internal sealed record ActionRequest(string Action);

internal sealed record PasswordRequest(string Current, string Next);

internal sealed record NewUserRequest(string Email, string Password, string Code, string Role = null, string[] Pcs = null);

internal sealed record RevokeRequest(string Id);

internal sealed record ToggleRequest(bool Enabled);

internal sealed record LogFolderRequest(string Path, bool Save);

internal sealed record PathRequest(string Path);

internal sealed record TermRequest(string Id, string Shell, string Text, long Since);

internal sealed record PidRequest(int Pid);

internal sealed record ServiceRequest(string Name, string Action);

internal sealed record ScheduleRequest(string Action, int Minutes);
internal sealed record DisplayRequest(int Width, int Height);

internal sealed record VirtualDisplayRequest(string Mode, bool Install);

internal sealed record EmergencyRequest(string Key, string Action);

internal sealed record UpdateManifest(string Version, string Url, string Sha256, string Notes, string Signature)
{
    public bool Signed => UpdateSignature.Valid(Version, Sha256, Signature);
}

internal sealed record EmailChangeRequest(string Email, string Code);

internal sealed record PcRequest(string Id, string Name);

internal sealed record ShareRequest(string Id, string Pc, int Minutes, string Token);
