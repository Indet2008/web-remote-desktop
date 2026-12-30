using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Remote;

internal static partial class Program
{
    static AppConfig config;
    static Database db;
    static bool newEmergencyKey;
    static Mailer mailer;
    static PublicIpWatcher ipWatcher;
    static bool https;
    static CertificateStore certs;
    static readonly AttemptGuard lockouts = new(5);
    static readonly AttemptGuard accountLocks = new(10);
    static readonly AttemptGuard confirmLocks = new(10);
    static readonly AttemptGuard mailLimits = new(5);
    static readonly ConcurrentDictionary<string, DateTime> elevated = new();
    static readonly int[] activeStreams = new int[2];
    static readonly ConcurrentDictionary<long, (string Email, string Ip, DateTime Started, CancellationTokenSource Cts, StreamSession Session, bool View)> liveStreams = new();
    static DateTime startedAt;
    static string CookieName;
    static WebApplication app;
    static GeoFilter geo;
    static VpnFilter vpn;
    static readonly ConcurrentDictionary<string, DateTime> vpnLogged = new();
    static readonly ConcurrentDictionary<string, DateTime> geoLogged = new();
    static readonly ConcurrentDictionary<string, (int Fails, DateTime Until)> emergencyFails = new();
    static readonly ConcurrentDictionary<string, (byte[] Secret, DateTime Expires)> totpSetups = new();
    static readonly ConcurrentDictionary<string, TerminalSession> terminals = new();

    public static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
}
