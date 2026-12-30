using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Remote;

internal sealed class StreamSession
{
    private const int MaxInFlight = 5;
    private static readonly TimeSpan RefineAfter = TimeSpan.FromMilliseconds(700);

    private readonly WebSocket _ws;
    private readonly AppConfig _config;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _credits = new(MaxInFlight, MaxInFlight);
    private readonly Action<string> _log;

    private volatile int _fps;
    private volatile int _width;
    private volatile int _quality;
    private volatile int _monitor = -1;
    private volatile bool _forceFull = true;
    private volatile bool _game;
    private volatile int _maxMbps;
    private readonly RateControl _rate = new();

    public StreamSession(WebSocket ws, AppConfig config, Action<string> log)
    {
        _ws = ws;
        _config = config;
        _log = log;
        _fps = Math.Clamp(config.MaxFps, 1, 60);
        _width = config.MaxWidth;
        _quality = Math.Clamp(config.JpegQuality, 10, 95);
    }

    public Rectangle Region { get; private set; } = ScreenCapture.VirtualBounds;

    private static readonly ConcurrentDictionary<StreamSession, byte> Live = new();

    public string User { get; init; } = "원격 사용자";

    public bool ViewOnly { get; init; }

    public bool Guest { get; init; }

    public string Client { get; init; }

    public static int LiveCount => Live.Count;

    public Action Stop { get; init; }

    private string _endReason;

    public string EndReason => _endReason;

    public void Ended(string reason) => Interlocked.CompareExchange(ref _endReason, reason, null);

    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Closed => _closed.Task;

    public void MarkClosed() => _closed.TrySetResult();

    public static object ClosedMessage() => new { t = "hostClosed", min = Math.Max(1, HostGuard.MinutesLeft) };

    public static void StopAll()
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(ClosedMessage());
        foreach (StreamSession s in Live.Keys)
        {
            s.Ended("PC 앞에서 원격을 끊음");
            _ = Task.Run(async () =>
            {
                try
                {
                    await s.Send(data, WebSocketMessageType.Text, s._ct).WaitAsync(TimeSpan.FromSeconds(1));
                    await Task.Delay(200);
                }
                catch
                {
                }
                try { s.Stop?.Invoke(); } catch { }
            });
        }
    }

    public static int ChatAll(string text) => SendAll(new { t = "chat", s = text, from = Environment.MachineName }, false);

    public static int SendAll(object message, bool guests = true)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        int n = 0;
        foreach (StreamSession s in Live.Keys)
        {
            if (s.Guest && !guests)
                continue;
            n++;
            _ = Task.Run(async () =>
            {
                try { await s.Send(data, WebSocketMessageType.Text, s._ct); } catch { }
            });
        }
        return n;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _ct = ct;
        Live[this] = 0;
        Native.timeBeginPeriod(1);
        PreciseTimer.StopThrottling();
        ChatWindow.Notice($"{User} 님이 원격 접속했습니다");
        if (!ViewOnly)
            VirtualDisplay.Enter();
        try
        {
            await SendInfo(ct);
            if (HostGuard.ViewOnly)
                await Send(Encoding.UTF8.GetBytes("{\"t\":\"guard\",\"view\":true}"), WebSocketMessageType.Text, ct);
            _ = Task.Run(() => ReportNetwork(ct), ct);
            if (!ViewOnly)
                _ = Task.Run(() => WatchClipboard(ct), ct);
            _ = Task.Run(() => PumpAudio(ct));
            for (int fails = 0; ;)
            {
                Stopwatch ran = Stopwatch.StartNew();
                try
                {
                    await RunCore(ct);
                    return;
                }
                catch (Exception e) when (e is not OperationCanceledException && !ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                {
                    fails = ran.Elapsed > TimeSpan.FromMinutes(1) ? 1 : fails + 1;
                    if (fails > 5)
                        throw;
                    _log($"화면 전송 오류로 다시 시작합니다 ({fails}번째): {e.GetBaseException().Message}");
                    FileLog.Error("화면 전송 오류 상세", e);
                }
                _forceFull = true;
                _forceKey = true;
                await Task.Delay(500, ct);
            }
        }
        finally
        {
            Live.TryRemove(this, out _);
            if (!ViewOnly)
                VirtualDisplay.Leave();
            Native.timeEndPeriod(1);
            ChatWindow.Notice($"{User} 님의 원격 접속이 끝났습니다");
        }
    }

    private async Task RunCore(CancellationToken ct)
    {
        _wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using ScreenCapture capture = new() { FastCapture = _config.FastCapture && !ViewOnly };
        using PreciseTimer timer = new();
        double tick = Math.Round(timer.Measure(), 1);
        double ackMs = 0, stageMs = 0;
        int turns = 0, sent = 0;
        long videoBytes = 0;
        long perfAt = Stopwatch.GetTimestamp();
        capture.ClientDrawsCursor = ClientDrawsCursor;
        string cursorSent = "default";
        Stopwatch clock = Stopwatch.StartNew();
        double due = 0, frameAt = 0;
        Stopwatch sinceChange = Stopwatch.StartNew();
        bool refined = true;
        List<Rectangle> monitors = null, told = null;
        Stopwatch monitorsAge = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            double perfMs = Stopwatch.GetElapsedTime(perfAt).TotalMilliseconds;
            if (perfMs >= 1000)
            {
                double n = Math.Max(1, turns);
                int desktop = capture.TakeDesktopFrames();
                long bytes = Interlocked.Exchange(ref videoBytes, 0);
                _perf = new
                {
                    grab = Math.Round(capture.GrabMs / n, 1),
                    conv = Math.Round(Math.Max(0, stageMs - capture.GrabMs - capture.IdleMs) / n, 1),
                    enc = Math.Round(capture.EncodeMs / Math.Max(1, sent), 1),
                    ack = Math.Round(ackMs / n, 1),
                    sent = Math.Round(sent * 1000 / perfMs),
                    desk = desktop < 0 ? (double?)null : Math.Round(desktop * 1000 / perfMs),
                    tick,
                    hz = DisplayModes.HzAt(Region),
                    video = Math.Round(bytes * 8 / 1000.0 / perfMs, 1),
                    trim = _game ? Math.Round(_rate.Trim, 2) : (double?)null,
                    rate = _game ? capture.RateMode : null,
                    virt = VirtualDisplay.On,
                    screen = Region.X == 0 && Region.Y == 0 ? "주 모니터" : "보조 모니터",
                    cap = capture.CaptureName,
                    gpu = capture.GpuActive ? (bool?)true : null,
                    note = _game ? capture.GpuNote : null,
                    delay = Math.Round(_rate.Delay),
                    mbps = _game ? Math.Round(_rate.Rate(GameBitrate(Region)) / _rate.Trim / 1e6, 1) : (double?)null,
                    encoder = _codec == "jpeg" ? "JPEG" : capture.EncoderName,
                };
                capture.GrabMs = capture.IdleMs = capture.EncodeMs = ackMs = stageMs = 0;
                turns = sent = 0;
                perfAt = Stopwatch.GetTimestamp();
            }
            long ackAt = Stopwatch.GetTimestamp();
            if (!await _credits.WaitAsync(TimeSpan.FromSeconds(5), ct))
            {
                while (_credits.CurrentCount < MaxInFlight - 1)
                    GiveCredit();
                _rate.Lost();
                _forceFull = true;
                continue;
            }
            ackMs += Stopwatch.GetElapsedTime(ackAt).TotalMilliseconds;
            turns++;
            byte[] frame = null;
            Func<List<byte[]>> job = null;
            string jobCodec = _codec;
            long stageAt = Stopwatch.GetTimestamp();
            try
            {
                frame = await Task.Run(() =>
                {
                    if (monitorsAge.ElapsedMilliseconds > 2000 || monitors == null)
                    {
                        monitors = ScreenCapture.Monitors();
                        monitorsAge.Restart();
                    }
                    int index = _monitor;
                    Rectangle region = index >= 0 && index < monitors.Count ? monitors[index] : ScreenCapture.VirtualBounds;
                    Region = region;
                    capture.FrameWait = _fps > 30 && sinceChange.ElapsedMilliseconds < 500 ? 10u : 0u;
                    bool game = _game && _clientCursor && !ViewOnly && _codec != "jpeg";
                    if (game)
                    {
                        bool fresh = _forceKey || _forceFull;
                        jobCodec = _codec;
                        if (capture.CaptureGpu(jobCodec == "hevc", region, _width, Math.Max(_fps, 1), _rate.Rate(GameBitrate(region)), fresh, sinceChange.ElapsedMilliseconds < 500 ? 40u : 90u, out job))
                        {
                            if (fresh && job != null)
                                _forceKey = _forceFull = false;
                            if (job != null)
                            {
                                sinceChange.Restart();
                                refined = false;
                            }
                            else if (!refined && sinceChange.Elapsed >= RefineAfter)
                            {
                                refined = true;
                                if (!capture.ReadBackGpu())
                                    return null;
                                return _quality >= 90 ? capture.RefineLossless() : capture.RefineFull(Math.Max(88, Math.Min(95, _quality + 20)));
                            }
                            return null;
                        }
                    }
                    if (_forceFull)
                    {
                        _forceFull = false;
                        capture.ForceFull();
                    }
                    if (_codec != "jpeg")
                    {
                        bool hevc = _codec == "hevc";
                        bool key = _forceKey;
                        _forceKey = false;
                        jobCodec = hevc ? "hevc" : "h264";
                        byte[] tiles = capture.CaptureVideo(hevc, region, _width, Math.Max(_fps, 1), Bitrate(region), key, Math.Max(80, Math.Min(92, _quality + 10)), out job);
                        if (tiles != null || job != null)
                        {
                            sinceChange.Restart();
                            refined = false;
                            return tiles;
                        }
                        if (!refined && sinceChange.Elapsed >= RefineAfter)
                        {
                            refined = true;
                            return _quality >= 90 ? capture.RefineLossless() : capture.RefineFull(Math.Max(88, Math.Min(95, _quality + 20)));
                        }
                        return null;
                    }
                    byte[] data = capture.CaptureFrame(region, _width, _quality);
                    if (data != null)
                    {
                        sinceChange.Restart();
                        refined = false;
                        return data;
                    }
                    if (!refined && sinceChange.Elapsed >= RefineAfter)
                    {
                        refined = true;
                        return _quality >= 90 ? capture.RefineLossless() : capture.RefineFull(Math.Min(92, _quality + 30));
                    }
                    return null;
                }, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                _forceFull = true;
                _forceKey = true;
                if (!_blocked)
                {
                    _blocked = true;
                    _log($"화면을 캡처할 수 없습니다 (잠금 화면·UAC·절전일 수 있음): {e.Message}");
                    await Send(Encoding.UTF8.GetBytes("{\"t\":\"blocked\",\"on\":true}"), WebSocketMessageType.Text, ct);
                }
                await Task.Delay(1000, ct);
            }

            List<Rectangle> seen = monitors;
            if (seen is { Count: > 0 } && (told == null || !told.SequenceEqual(seen)))
            {
                if (told != null)
                    await SendInfo(ct);
                told = seen;
            }

            stageMs += Stopwatch.GetElapsedTime(stageAt).TotalMilliseconds;

            if ((frame != null || job != null) && _blocked)
            {
                _blocked = false;
                _forceFull = true;
                _log("화면 캡처가 다시 됩니다.");
                await Send(Encoding.UTF8.GetBytes("{\"t\":\"blocked\",\"on\":false}"), WebSocketMessageType.Text, ct);
            }

            if (_clientCursor && capture.CursorName != cursorSent)
            {
                cursorSent = capture.CursorName;
                await Send(Encoding.UTF8.GetBytes(capture.CursorImage ?? $"{{\"t\":\"cursor\",\"v\":\"{cursorSent}\"}}"), WebSocketMessageType.Text, ct);
            }

            if (frame != null || job != null)
                await capture.Running;
            if (job != null)
            {
                Func<List<byte[]>> encode = job;
                capture.Running = Task.Run(async () =>
                {
                    List<byte[]> packets = EncodeJob(capture, encode, jobCodec, ct);
                    if (packets == null || packets.Count == 0)
                    {
                        GiveCredit();
                        return;
                    }
                    if (_game && capture.GpuActive)
                        _rate.Encoded(packets.Sum(p => p.Length));
                    foreach (byte[] packet in packets)
                    {
                        Interlocked.Add(ref videoBytes, packet.Length);
                        Interlocked.Increment(ref sent);
                        _rate.Sent();
                        await Send(packet, WebSocketMessageType.Binary, ct);
                    }
                }, CancellationToken.None);
            }
            else if (frame != null)
            {
                Interlocked.Increment(ref sent);
                Interlocked.Add(ref videoBytes, frame.Length);
                _rate.Sent();
                await Send(frame, WebSocketMessageType.Binary, ct);
            }
            else
                GiveCredit();

            double interval = 1000.0 / _fps;
            _idle = frame == null && job == null && sinceChange.ElapsedMilliseconds > 3000 && sinceInput.ElapsedMilliseconds > 3000;
            if (frame == null && job == null && sinceChange.ElapsedMilliseconds > 3000 && sinceInput.ElapsedMilliseconds > 3000)
                interval = Math.Max(interval, 200);
            double now = clock.Elapsed.TotalMilliseconds;
            due = Math.Max(due + interval, now - interval);
            double wait = due - now;
            if (capture.GpuActive)
            {
                due = now;
                wait = job == null ? 0 : frameAt + interval * 0.7 - now;
                if (job != null)
                    frameAt = Math.Max(now, now + wait);
            }
            if (wait > 0)
            {
                WaitHandle wake = _wake.Token.WaitHandle;
                await Task.Run(() => timer.Wait(wait, wake), CancellationToken.None);
            }
            ct.ThrowIfCancellationRequested();
            if (_wake.IsCancellationRequested)
            {
                CancellationTokenSource old = _wake;
                _wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                old.Dispose();
                due = clock.Elapsed.TotalMilliseconds;
            }
        }
    }

    private List<byte[]> EncodeJob(ScreenCapture capture, Func<List<byte[]>> encode, string codec, CancellationToken ct)
    {
        try
        {
            List<byte[]> packet = encode();
            if (capture.HardwareFailed != null)
            {
                _log(capture.HardwareFailed);
                capture.HardwareFailed = null;
                _videoLogged = "";
            }
            if (packet != null && _videoLogged != codec)
            {
                _videoLogged = codec;
                _log($"{(codec == "hevc" ? "HEVC" : "H.264")} 영상 전송 시작 ({capture.EncoderName})");
            }
            return packet;
        }
        catch (ScreenCapture.VideoException ve)
        {
            string next = codec == "hevc" ? "h264" : "jpeg";
            _log($"{(codec == "hevc" ? "HEVC" : "H.264")} 인코더를 쓸 수 없어 {(codec == "hevc" ? "H.264" : "JPEG")} 방식으로 바꿉니다: {ve.Message}");
            if (_codec == codec)
                _codec = next;
            _forceKey = true;
            _forceFull = true;
            _ = Send(Encoding.UTF8.GetBytes($"{{\"t\":\"codec\",\"v\":\"{next}\"}}"), WebSocketMessageType.Text, ct);
            return null;
        }
    }

    public void Handle(JsonElement msg)
    {
        string type = msg.TryGetProperty("t", out JsonElement t) ? t.GetString() : null;
        if (ViewOnly && !Access.MaySend(type, Guest))
            return;
        if (HostGuard.Blocked || HostGuard.ViewOnly && type is not ("ping" or "ack" or "cfg" or "chat" or "keyframe" or "audio"))
        {
            if (type is "down" or "key" or "text" or "paste" or "clip")
                Warn("{\"t\":\"viewOnly\"}");
            return;
        }
        switch (type)
        {
            case "ping":
                if (msg.TryGetProperty("v", out _))
                    Pong();
                return;
            case "ack":
                _rate.Acked();
                GiveCredit();
                return;
            case "cfg":
                if (msg.TryGetProperty("fps", out JsonElement f))
                    _fps = Math.Clamp(f.GetInt32(), 1, ViewOnly ? 30 : 60);
                if (msg.TryGetProperty("width", out JsonElement w))
                    _width = Math.Clamp(w.GetInt32(), 0, 7680);
                if (msg.TryGetProperty("quality", out JsonElement q))
                    _quality = Math.Clamp(q.GetInt32(), 10, 95);
                if (msg.TryGetProperty("monitor", out JsonElement m))
                    _monitor = m.GetInt32();
                _maxMbps = msg.TryGetProperty("mbps", out JsonElement mb) && mb.TryGetInt32(out int most) && most > 0 ? Math.Clamp(most, 5, 80) : 0;
                _game = msg.TryGetProperty("game", out JsonElement g) && g.ValueKind == JsonValueKind.True;
                _clientCursor = msg.TryGetProperty("cursor", out JsonElement cc) && cc.ValueKind == JsonValueKind.True;
                if (msg.TryGetProperty("codec", out JsonElement cd))
                {
                    string want = cd.GetString() switch { "h264" => "h264", "hevc" => "hevc", _ => "jpeg" };
                    if (want != _codec)
                    {
                        _codec = want;
                        _forceKey = true;
                    }
                }
                _forceFull = true;
                try { _wake.Cancel(); } catch { }
                return;
            case "chat":
            {
                string text = msg.TryGetProperty("s", out JsonElement cs) && cs.ValueKind == JsonValueKind.String ? cs.GetString().Trim() : "";
                if (text.Length == 0)
                    return;
                if (text.Length > 2000)
                    text = text[..2000];
                ChatWindow.Receive(User, text);
                return;
            }
            case "keyframe":
                _forceKey = true;
                try { _wake.Cancel(); } catch { }
                return;
            case "audio":
                _hiFi = msg.TryGetProperty("hq", out JsonElement hq) && hq.ValueKind == JsonValueKind.True;
                SetAudio(msg.TryGetProperty("on", out JsonElement on) && on.ValueKind == JsonValueKind.True);
                return;
            case "clip":
            case "paste":
            {
                string text = msg.TryGetProperty("s", out JsonElement c) ? c.GetString() : null;
                if (text == null)
                    return;
                Inputs = Inputs.ContinueWith(_ =>
                {
                    if (!ClipboardSync.SetText(text))
                        return;
                    _clipSeq = ClipboardSync.GetClipboardSequenceNumber();
                    if (type != "paste")
                        return;
                    Thread.Sleep(30);
                    if (MayInput && !InputInjector.Paste())
                        Warn("{\"t\":\"chatGuard\"}");
                }, TaskScheduler.Default);
                return;
            }
            default:
                if (type is "move" or "down" or "up" && msg.TryGetProperty("x", out _))
                    TrackPointer(msg);
                if (Inputs.IsCompleted)
                {
                    Inject(msg);
                }
                else
                {
                    JsonElement later = msg.Clone();
                    Inputs = Inputs.ContinueWith(_ => { if (MayInput) Inject(later); }, TaskScheduler.Default);
                }
                sinceInput.Restart();
                if (_idle)
                    try { _wake.Cancel(); } catch { }
                return;
        }
    }

    public Task Inputs { get; private set; } = Task.CompletedTask;

    private bool MayInput => !_ct.IsCancellationRequested && !HostGuard.Blocked && !HostGuard.ViewOnly;

    private void Inject(JsonElement msg)
    {
        if (!InputInjector.Handle(msg, Region, this))
            Warn("{\"t\":\"chatGuard\"}");
    }

    private void GiveCredit()
    {
        try
        {
            if (_credits.CurrentCount < MaxInFlight)
                _credits.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private int _ponging;

    private void Pong()
    {
        if (Interlocked.Exchange(ref _ponging, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try { await Send("{\"t\":\"pong\"}"u8.ToArray(), WebSocketMessageType.Text, _ct); }
            catch { }
            finally { Volatile.Write(ref _ponging, 0); }
        });
    }

    private long _warnedAt = long.MinValue;

    private void Warn(string message)
    {
        long now = Environment.TickCount64;
        if (_warnedAt != long.MinValue && now - _warnedAt < 4000)
            return;
        _warnedAt = now;
        _ = Task.Run(async () =>
        {
            try { await Send(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, _ct); } catch { }
        });
    }

    private volatile bool _clientCursor;
    private volatile object _perf;
    private long _pointer = long.MinValue;
    private long _pointerAt;

    private void TrackPointer(JsonElement msg)
    {
        Rectangle region = Region;
        int x = (int)Math.Round(region.X + Math.Clamp(msg.GetProperty("x").GetDouble(), 0, 1) * (region.Width - 1));
        int y = (int)Math.Round(region.Y + Math.Clamp(msg.GetProperty("y").GetDouble(), 0, 1) * (region.Height - 1));
        Interlocked.Exchange(ref _pointer, ((long)x << 32) | (uint)y);
        Interlocked.Exchange(ref _pointerAt, Environment.TickCount64);
    }

    private bool ClientDrawsCursor(Point at)
    {
        long p = Interlocked.Read(ref _pointer);
        if (!_clientCursor || p == long.MinValue)
            return false;
        if (Environment.TickCount64 - Interlocked.Read(ref _pointerAt) < 300)
            return true;
        return Math.Abs(at.X - (int)(p >> 32)) <= 2 && Math.Abs(at.Y - (int)p) <= 2;
    }

    private readonly object _audioLock = new();
    private AudioCapture _audio;
    private volatile bool _hiFi;
    private readonly BlockingCollection<byte[]> _audioQueue = new(new ConcurrentQueue<byte[]>());
    private CancellationToken _ct;

    private bool _audioWanted;

    private void SetAudio(bool on, bool again = false)
    {
        lock (_audioLock)
        {
            _audioWanted = on;
            _audio?.Dispose();
            _audio = null;
            if (!on || _ct.IsCancellationRequested)
                return;
            try
            {
                AudioCapture capture = new(chunk =>
                {
                    while (_audioQueue.Count > (_hiFi ? 20 : 8))
                        _audioQueue.TryTake(out _);
                    _audioQueue.TryAdd(chunk);
                }, _hiFi);
                capture.Start();
                _audio = capture;
            }
            catch (Exception) when (again)
            {
            }
            catch (Exception ex)
            {
                _log($"소리 캡처 실패: {ex.Message}");
                _ = Send(Encoding.UTF8.GetBytes("{\"t\":\"audioErr\"}"), WebSocketMessageType.Text, _ct);
            }
        }
    }

    private void RefreshAudio()
    {
        lock (_audioLock)
            if (_audioWanted && (_audio == null || _audio.Stale()))
                SetAudio(true, true);
    }

    private async Task PumpAudio(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[] chunk = await Task.Run(() => _audioQueue.Take(ct), ct);
                await Send(chunk, WebSocketMessageType.Binary, ct);
            }
        }
        catch
        {
        }
        finally
        {
            lock (_audioLock)
            {
                _audio?.Dispose();
                _audio = null;
            }
        }
    }

    private volatile string _codec = "jpeg";
    private volatile bool _forceKey;
    private string _videoLogged = "";

    private int Bitrate(Rectangle region)
    {
        int w = _width > 0 && _width < region.Width ? _width : region.Width;
        int h = (int)((long)region.Height * w / Math.Max(1, region.Width));
        double bpp = _quality >= 75 ? 0.12 : _quality >= 55 ? 0.08 : 0.05;
        return (int)Math.Clamp(w * (double)h * (Math.Clamp(_fps, 10, 30) + Math.Max(0, _fps - 30) * 0.4) * bpp, 400_000, 16_000_000);
    }

    private int GameBitrate(Rectangle region)
    {
        int chosen = _maxMbps;
        if (chosen > 0)
            return chosen * 1_000_000;
        int w = _width > 0 && _width < region.Width ? _width : region.Width;
        int h = (int)((long)region.Height * w / Math.Max(1, region.Width));
        return (int)Math.Clamp(w * (double)h * _fps * (_codec == "hevc" ? 0.14 : 0.2), 4_000_000, 40_000_000);
    }

    private volatile uint _clipSeq;
    private volatile bool _idle;
    private volatile CancellationTokenSource _wake = new();
    private readonly Stopwatch sinceInput = Stopwatch.StartNew();
    private bool _blocked;

    private async Task WatchClipboard(CancellationToken ct)
    {
        _clipSeq = ClipboardSync.GetClipboardSequenceNumber();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(700, ct);
                uint seq = ClipboardSync.GetClipboardSequenceNumber();
                if (seq == _clipSeq)
                    continue;
                _clipSeq = seq;
                if (seq == ClipboardSync.OwnSeq)
                    continue;
                string text = await Task.Run(ClipboardSync.GetText);
                if (!string.IsNullOrEmpty(text))
                {
                    await Send(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "clip", s = text })), WebSocketMessageType.Text, ct);
                    continue;
                }
                byte[] png = await Task.Run(ClipboardSync.GetImagePng);
                if (png != null)
                    await Send(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "clipimg", d = Convert.ToBase64String(png) })), WebSocketMessageType.Text, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
        }
    }

    private async Task ReportNetwork(CancellationToken ct)
    {
        using SystemStats stats = new();
        stats.CpuPercent();
        (long rx, long tx) last = NetworkTotals();
        Stopwatch sw = Stopwatch.StartNew();
        Task<double?> reading = null;
        int turn = 0;
        double? temp = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                reading ??= Task.Run(stats.CpuTemperature);
                if (await Task.WhenAny(reading, Task.Delay(1500, ct)) == reading)
                {
                    temp = reading.IsCompletedSuccessfully ? reading.Result : null;
                    reading = null;
                }
                (long rx, long tx) now = NetworkTotals();
                double sec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                sw.Restart();
                (ulong used, ulong total) = stats.Memory();
                string json = JsonSerializer.Serialize(new
                {
                    t = "net",
                    down = (long)((now.rx - last.rx) / sec),
                    up = (long)((now.tx - last.tx) / sec),
                    cpu = Math.Round(stats.CpuPercent()),
                    temp,
                    tempSource = stats.TemperatureSource,
                    memUsed = used,
                    memTotal = total,
                    ver = SystemControl.Version,
                    perf = _perf,
                });
                last = now;
                if (++turn % 3 == 0)
                    RefreshAudio();
                Native.SetThreadExecutionState(Native.ES_DISPLAY_REQUIRED);
                await Send(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
        }
    }

    private static (long, long) NetworkTotals()
    {
        long rx = 0, tx = 0;
        foreach (System.Net.NetworkInformation.NetworkInterface n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                || n.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                continue;
            System.Net.NetworkInformation.IPInterfaceStatistics st = n.GetIPStatistics();
            rx += st.BytesReceived;
            tx += st.BytesSent;
        }
        return (rx, tx);
    }

    private async Task SendInfo(CancellationToken ct)
    {
        List<Rectangle> monitors = ScreenCapture.Monitors();
        string json = JsonSerializer.Serialize(new
        {
            t = "info",
            fps = _fps,
            width = _width,
            quality = _quality,
            monitors = monitors.Select((r, i) => new { index = i, width = r.Width, height = r.Height, primary = r.X == 0 && r.Y == 0 }),
        });
        await Send(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, ct);
    }

    public async Task Kick(string byIp)
    {
        using CancellationTokenSource t = new(TimeSpan.FromSeconds(2));
        await Send(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "kicked", ip = byIp })), WebSocketMessageType.Text, t.Token);
    }

    private async Task Send(byte[] data, WebSocketMessageType type, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            await _ws.SendAsync(data, type, true, timeout.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
