using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using MumbleProto;
using MumbleSharp;
using MumbleSharp.Audio;
using MumbleSharp.Audio.Codecs;
using MumbleSharp.Model;
using NAudio.Wave;

namespace NeoLCore
{
    public enum VoiceConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        Connected = 2,
        Reconnecting = 3
    }

    public enum VoiceTransmitMode
    {
        PushToTalk = 0,
        VoiceActivation = 1
    }

    public sealed class VoiceMemberInfo
    {
        public uint Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsSelf { get; set; }
        public bool IsAdmin { get; set; }
        public bool IsSpeaking { get; set; }
        public bool IsMuted { get; set; }
        public string ChannelName { get; set; } = string.Empty;
    }

    public sealed class VoiceSpeakingEventArgs : EventArgs
    {
        public uint UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public bool IsSelf { get; set; }
        public bool IsSpeaking { get; set; }
    }

    public sealed class VoiceStatusEventArgs : EventArgs
    {
        public VoiceConnectionState State { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool IsError { get; set; }
    }

    /// <summary>
    /// 基于 MumbleSharp + NAudio.WinMM 的语音频道客户端。
    /// 支持成员列表、说话状态检测、按键说话 / 语音激活双模式、静音及断线自动重连。
    /// 所有网络与音频异常均在内部捕获并通过事件上报，不向 UI 抛出。
    /// </summary>
    public sealed class VoiceClient : IDisposable
    {
        private const int ConnectSyncTimeoutMs = 10000;
        private const int SpeakingHoldMs = 500;
        private const int VadHoldMs = 350;
        private const int CaptureBufferMs = 20;
        private const int CaptureBufferCount = 3;
        private const int PlaybackLatencyMs = 80;
        private const int PlaybackBufferCount = 3;

        private static readonly object NativeExtractLock = new object();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        private readonly object _lifecycleLock = new object();
        private readonly object _audioLock = new object();
        private readonly ConcurrentDictionary<uint, WaveOutEvent> _players = new ConcurrentDictionary<uint, WaveOutEvent>();
        private readonly ConcurrentDictionary<uint, DateTime> _remoteSpeakingUtc = new ConcurrentDictionary<uint, DateTime>();

        private CancellationTokenSource? _sessionCts;
        private Thread? _workerThread;
        private MumbleConnection? _connection;
        private NeoLMumbleProtocol? _protocol;
        private WaveInEvent? _waveIn;

        private string _host = string.Empty;
        private int _port;
        private string _fallbackHost = string.Empty;
        private int _fallbackPort;
        private string _username = string.Empty;
        private string _password = string.Empty;

        private volatile VoiceConnectionState _state = VoiceConnectionState.Disconnected;
        private volatile VoiceTransmitMode _transmitMode = VoiceTransmitMode.PushToTalk;
        private volatile bool _pushToTalk;
        private volatile bool _isMuted;
        private volatile bool _isLocalSpeaking;
        private volatile bool _shouldStayConnected;
        private volatile bool _disposed;
        private float _voiceActivationThreshold = 0.04f;
        private long _lastVadActiveTicks;
        private int _inputDeviceNumber;
        private int _outputDeviceNumber = -1;

        public event EventHandler<VoiceStatusEventArgs>? StatusChanged;
        /// <summary>诊断日志（连接/断开/异常详情），供 UI 写入启动器日志；不含邀请码等敏感信息。</summary>
        public event EventHandler<string>? LogMessage;
        public event EventHandler<IReadOnlyList<VoiceMemberInfo>>? MembersChanged;
        public event EventHandler<VoiceSpeakingEventArgs>? SpeakingChanged;

        public VoiceConnectionState State => _state;

        public bool IsConnected => _state == VoiceConnectionState.Connected;

        public bool IsLocalSpeaking => _isLocalSpeaking;

        public VoiceTransmitMode TransmitMode
        {
            get => _transmitMode;
            set
            {
                if (_transmitMode == value) return;
                _transmitMode = value;
                if (value == VoiceTransmitMode.PushToTalk && !_pushToTalk)
                {
                    StopLocalTransmission();
                }
            }
        }

        /// <summary>
        /// 按键说话发送开关。处于 PushToTalk 模式且未静音时，置 true 开始发声，置 false 立即停止发声。
        /// </summary>
        public bool PushToTalk
        {
            get => _pushToTalk;
            set
            {
                if (_pushToTalk == value) return;
                _pushToTalk = value;
                if (!value && _transmitMode == VoiceTransmitMode.PushToTalk)
                {
                    StopLocalTransmission();
                }
            }
        }

        /// <summary>
        /// 语音激活电平阈值（0.0 ~ 1.0，默认 0.04）。
        /// </summary>
        public float VoiceActivationThreshold
        {
            get => _voiceActivationThreshold;
            set => _voiceActivationThreshold = Math.Max(0.005f, Math.Min(1.0f, value));
        }

        /// <summary>
        /// 麦克风静音开关。开启后停止发送音频并向服务器同步 SelfMuted 状态。
        /// </summary>
        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                if (_isMuted == value) return;
                _isMuted = value;
                if (value)
                {
                    StopLocalTransmission();
                }

                SyncLocalMuteToServer();
                PublishMembersSnapshot();
            }
        }

        public int InputDeviceNumber
        {
            get => _inputDeviceNumber;
            set => _inputDeviceNumber = Math.Max(-1, value);
        }

        public int OutputDeviceNumber
        {
            get => _outputDeviceNumber;
            set => _outputDeviceNumber = Math.Max(-1, value);
        }

        /// <summary>
        /// 获取当前频道成员快照。
        /// </summary>
        public IReadOnlyList<VoiceMemberInfo> GetMembersSnapshot()
        {
            var proto = _protocol;
            if (proto == null || !proto.ReceivedServerSync)
                return Array.Empty<VoiceMemberInfo>();

            try
            {
                var localId = proto.LocalUser?.Id;
                var list = new List<VoiceMemberInfo>();
                foreach (var user in proto.Users)
                {
                    if (user == null) continue;
                    bool isSelf = localId.HasValue && user.Id == localId.Value;
                    bool speaking = isSelf ? _isLocalSpeaking : _remoteSpeakingUtc.ContainsKey(user.Id);
                    var (cleanName, isAdmin) = ParseAdminSuffix(user.Name);
                    list.Add(new VoiceMemberInfo
                    {
                        Id = user.Id,
                        Name = string.IsNullOrEmpty(cleanName) ? $"用户#{user.Id}" : cleanName,
                        IsSelf = isSelf,
                        IsAdmin = isAdmin,
                        IsSpeaking = speaking,
                        IsMuted = isSelf ? _isMuted : (user.SelfMuted || user.Muted),
                        ChannelName = user.Channel?.Name ?? string.Empty
                    });
                }

                return list
                    .OrderByDescending(m => m.IsSelf)
                    .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return Array.Empty<VoiceMemberInfo>();
            }
        }

        /// <summary>
        /// 连接到 Murmur 语音服务器（后台异步维护连接与断线重连）。
        /// </summary>
        /// <summary>管理员用户名后缀：验码通过才由启动器拼上，普通账号名含不了空格/括号，无法伪造。</summary>
        public const string AdminSuffix = " [Root]";

        public static (string Name, bool IsAdmin) ParseAdminSuffix(string? rawName)
        {
            var name = (rawName ?? string.Empty).Trim();
            if (name.EndsWith(AdminSuffix, StringComparison.Ordinal))
                return (name.Substring(0, name.Length - AdminSuffix.Length).Trim(), true);
            return (name, false);
        }

        public void Connect(string host, int port, string username, string password = "", bool isAdmin = false,
            string fallbackHost = "", int fallbackPort = 0)
        {
            if (_disposed)
            {
                ReportStatus(VoiceConnectionState.Disconnected, "语音模块已释放", isError: true);
                return;
            }

            if (string.IsNullOrWhiteSpace(host) || port <= 0 || string.IsNullOrWhiteSpace(username))
            {
                ReportStatus(VoiceConnectionState.Disconnected, "语音连接参数无效", isError: true);
                return;
            }

            CancellationToken token;
            lock (_lifecycleLock)
            {
                StopSessionLocked();

                _host = host.Trim();
                _port = port;
                var fbHost = (fallbackHost ?? string.Empty).Trim();
                bool hasValidFallback = fbHost.Length > 0 && fallbackPort > 0
                    && !(string.Equals(fbHost, _host, StringComparison.OrdinalIgnoreCase) && fallbackPort == _port);
                _fallbackHost = hasValidFallback ? fbHost : string.Empty;
                _fallbackPort = hasValidFallback ? fallbackPort : 0;
                _username = username.Trim() + (isAdmin ? AdminSuffix : string.Empty);
                _password = password ?? string.Empty;
                _shouldStayConnected = true;

                _sessionCts = new CancellationTokenSource();
                token = _sessionCts.Token;

                _workerThread = new Thread(() => RunConnectionLoop(token))
                {
                    Name = "NeoL-VoiceWorker",
                    IsBackground = true
                };
                _workerThread.Start();
            }
        }

        /// <summary>
        /// 主动断开语音连接并释放音频设备。
        /// </summary>
        public void Disconnect()
        {
            lock (_lifecycleLock)
            {
                _shouldStayConnected = false;
                StopSessionLocked();
            }

            ReportStatus(VoiceConnectionState.Disconnected, "已断开语音连接");
            SafeRaiseMembers(Array.Empty<VoiceMemberInfo>());
        }

        private void StopSessionLocked()
        {
            _shouldStayConnected = false;

            var cts = _sessionCts;
            _sessionCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            var worker = _workerThread;
            _workerThread = null;
            if (worker != null && worker != Thread.CurrentThread && worker.IsAlive)
            {
                try { worker.Join(1500); } catch { }
            }

            CleanupConnectionAndAudio();

            if (cts != null)
            {
                try { cts.Dispose(); } catch { }
            }
        }

        private void RunConnectionLoop(CancellationToken ct)
        {
            if (!TryEnsureOpusNativeLibrary(out string? nativeError))
            {
                string msg = string.IsNullOrWhiteSpace(nativeError)
                    ? "语音组件初始化失败：无法释放原生 opus.dll"
                    : $"语音组件初始化失败：{nativeError}";
                Log(msg);
                _shouldStayConnected = false;
                ReportStatus(VoiceConnectionState.Disconnected, msg, isError: true);
                return;
            }

            int reconnectAttempt = 0;
            bool hasFallback = _fallbackHost.Length > 0 && _fallbackPort > 0;
            bool activeIsFallback = false;
            bool switchedInCurrentCycle = false;

            while (_shouldStayConnected && !ct.IsCancellationRequested)
            {
                string curHost = activeIsFallback ? _fallbackHost : _host;
                int curPort = activeIsFallback ? _fallbackPort : _port;
                bool isReconnect = reconnectAttempt > 0;

                if (!switchedInCurrentCycle)
                {
                    ReportStatus(
                        isReconnect ? VoiceConnectionState.Reconnecting : VoiceConnectionState.Connecting,
                        isReconnect ? $"正在尝试重新连接语音服务器（第 {reconnectAttempt} 次）..." : $"正在连接语音服务器 {curHost}:{curPort}...");
                }

                string? rejectReason = null;
                bool connectedThisAttempt = false;

                try
                {
                    var ip = ResolveIpv4(curHost);
                    if (ip == null)
                    {
                        throw new Exception($"无法解析服务器地址：{curHost}");
                    }

                    var proto = new NeoLMumbleProtocol(this);
                    var conn = new MumbleConnection(new IPEndPoint(ip, curPort), proto, voiceSupport: true);

                    _protocol = proto;
                    _connection = conn;

                    // SNI 只用主机名，避免把用户名拼进 TLS serverName 造成非法 SNI
                    var serverName = curHost;
                    conn.Connect(_username, _password, Array.Empty<string>(), serverName);

                    // 等待 ServerSync 完成握手
                    var deadline = DateTime.UtcNow.AddMilliseconds(ConnectSyncTimeoutMs);
                    while (!ct.IsCancellationRequested && _shouldStayConnected && !proto.ReceivedServerSync && !proto.WasRejected)
                    {
                        if (DateTime.UtcNow > deadline)
                        {
                            throw new TimeoutException("语音服务器握手超时");
                        }

                        if (conn.Process())
                            Thread.Yield();
                        else
                            Thread.Sleep(5);
                    }

                    if (proto.WasRejected)
                    {
                        rejectReason = string.IsNullOrWhiteSpace(proto.RejectReason)
                            ? "服务器拒绝了语音连接"
                            : $"服务器拒绝连接：{proto.RejectReason}";
                    }
                    else if (!ct.IsCancellationRequested && _shouldStayConnected && proto.ReceivedServerSync)
                    {
                        connectedThisAttempt = true;
                        reconnectAttempt = 0;
                        switchedInCurrentCycle = false;
                        Log($"语音已连接 {curHost}:{curPort}，用户 {_username}，频道 {proto.LocalUser?.Channel?.Name}");
                        SyncLocalMuteToServer();
                        StartRecordingSafe();

                        var channelName = proto.LocalUser?.Channel?.Name ?? "主频道";
                        ReportStatus(VoiceConnectionState.Connected, $"已连接（{_username} · {channelName}）");
                        PublishMembersSnapshot();

                        // 网络收包与说话超时检测循环
                        var lastSpeakSweepUtc = DateTime.UtcNow;
                        while (!ct.IsCancellationRequested && _shouldStayConnected && !proto.WasRejected)
                        {
                            if (conn.Process())
                                Thread.Yield();
                            else
                                Thread.Sleep(2);

                            var now = DateTime.UtcNow;
                            if ((now - lastSpeakSweepUtc).TotalMilliseconds >= 150)
                            {
                                lastSpeakSweepUtc = now;
                                SweepExpiredSpeakers(now);
                            }
                        }

                        if (proto.WasRejected)
                        {
                            rejectReason = string.IsNullOrWhiteSpace(proto.RejectReason)
                                ? "已被服务器断开连接"
                                : $"服务器断开连接：{proto.RejectReason}";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log($"语音连接异常（{curHost}:{curPort}，用户 {_username}）：{ex}");
                    bool willTryFallbackNow = !connectedThisAttempt && hasFallback && !switchedInCurrentCycle;
                    if (_shouldStayConnected && !ct.IsCancellationRequested && !willTryFallbackNow)
                    {
                        ReportStatus(VoiceConnectionState.Reconnecting, $"语音连接中断：{ex.Message}", isError: true);
                    }
                }
                finally
                {
                    CleanupConnectionAndAudio();
                    SafeRaiseMembers(Array.Empty<VoiceMemberInfo>());
                }

                if (rejectReason != null)
                {
                    Log($"语音被服务器拒绝/断开：{rejectReason}");
                    _shouldStayConnected = false;
                    ReportStatus(VoiceConnectionState.Disconnected, rejectReason, isError: true);
                    break;
                }

                if (!_shouldStayConnected || ct.IsCancellationRequested)
                    break;

                // 主地址连接失败且配置了备用地址：立即自动切换备用地址尝试一次（不等待重连退避）
                if (!connectedThisAttempt && hasFallback && !switchedInCurrentCycle)
                {
                    activeIsFallback = !activeIsFallback;
                    switchedInCurrentCycle = true;
                    string nextHost = activeIsFallback ? _fallbackHost : _host;
                    int nextPort = activeIsFallback ? _fallbackPort : _port;
                    Log($"语音地址 {curHost}:{curPort} 连接失败，自动切换备用地址 {nextHost}:{nextPort}");
                    ReportStatus(
                        isReconnect ? VoiceConnectionState.Reconnecting : VoiceConnectionState.Connecting,
                        activeIsFallback
                            ? $"主语音地址不可达，正在尝试备用地址 {nextHost}:{nextPort}..."
                            : $"备用语音地址不可达，正在尝试主地址 {nextHost}:{nextPort}...");
                    continue;
                }

                // 若本轮主备均失败，下一轮重连恢复先试主地址再试备用地址
                if (!connectedThisAttempt && hasFallback && switchedInCurrentCycle)
                {
                    activeIsFallback = false;
                    switchedInCurrentCycle = false;
                }

                // 断线自动重连：3s -> 5s -> 10s
                reconnectAttempt++;
                int delaySeconds = reconnectAttempt == 1 ? 3 : (reconnectAttempt == 2 ? 5 : 10);
                ReportStatus(VoiceConnectionState.Reconnecting, $"连接已断开，{delaySeconds} 秒后自动重连...");

                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(delaySeconds)))
                    break;
            }

            if (!_shouldStayConnected || ct.IsCancellationRequested)
            {
                _state = VoiceConnectionState.Disconnected;
            }
        }

        private void CleanupConnectionAndAudio()
        {
            StopLocalTransmission();
            StopRecordingSafe();
            DisposeAllPlayers();
            _remoteSpeakingUtc.Clear();

            var proto = _protocol;
            var conn = _connection;
            _protocol = null;
            _connection = null;

            // 先关闭 Protocol（停止编码线程），再关闭 Socket 连接
            if (proto != null)
            {
                try { proto.Close(); } catch { }
            }

            if (conn != null)
            {
                try { conn.Close(); } catch { }
            }
        }

        private void StartRecordingSafe()
        {
            lock (_audioLock)
            {
                StopRecordingLocked();

                try
                {
                    int deviceCount = WaveInEvent.DeviceCount;
                    if (deviceCount <= 0)
                    {
                        ReportStatus(VoiceConnectionState.Connected, "未检测到麦克风设备（仅收听模式）", isError: true);
                        return;
                    }

                    int deviceIndex = _inputDeviceNumber;
                    if (deviceIndex < 0 || deviceIndex >= deviceCount)
                        deviceIndex = 0;

                    var waveIn = new WaveInEvent
                    {
                        DeviceNumber = deviceIndex,
                        WaveFormat = new WaveFormat(
                            Constants.DEFAULT_AUDIO_SAMPLE_RATE,
                            Constants.DEFAULT_AUDIO_SAMPLE_BITS,
                            Constants.DEFAULT_AUDIO_SAMPLE_CHANNELS),
                        BufferMilliseconds = CaptureBufferMs,
                        NumberOfBuffers = CaptureBufferCount
                    };
                    waveIn.DataAvailable += OnWaveInDataAvailable;
                    waveIn.RecordingStopped += OnWaveInRecordingStopped;
                    waveIn.StartRecording();
                    _waveIn = waveIn;
                }
                catch (Exception ex)
                {
                    StopRecordingLocked();
                    ReportStatus(VoiceConnectionState.Connected, $"麦克风初始化失败（仅收听模式）：{ex.Message}", isError: true);
                }
            }
        }

        private void StopRecordingSafe()
        {
            lock (_audioLock)
            {
                StopRecordingLocked();
            }
        }

        private void StopRecordingLocked()
        {
            var waveIn = _waveIn;
            _waveIn = null;
            if (waveIn == null) return;

            try
            {
                waveIn.DataAvailable -= OnWaveInDataAvailable;
                waveIn.RecordingStopped -= OnWaveInRecordingStopped;
                waveIn.StopRecording();
            }
            catch
            {
            }

            try
            {
                waveIn.Dispose();
            }
            catch
            {
            }
        }

        private void OnWaveInRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null && _state == VoiceConnectionState.Connected)
            {
                ReportStatus(VoiceConnectionState.Connected, $"麦克风采集异常：{e.Exception.Message}", isError: true);
            }
        }

        private void OnWaveInDataAvailable(object? sender, WaveInEventArgs e)
        {
            try
            {
                if (e.BytesRecorded <= 0) return;

                var proto = _protocol;
                var localUser = proto?.LocalUser;
                var channel = localUser?.Channel;
                if (proto == null || !proto.ReceivedServerSync || localUser == null || channel == null)
                    return;

                bool shouldTransmit = false;
                if (!_isMuted)
                {
                    if (_transmitMode == VoiceTransmitMode.PushToTalk)
                    {
                        shouldTransmit = _pushToTalk;
                    }
                    else
                    {
                        float peak = ComputeNormalizedPeak16Bit(e.Buffer, e.BytesRecorded);
                        long nowTicks = DateTime.UtcNow.Ticks;
                        if (peak >= _voiceActivationThreshold)
                        {
                            Interlocked.Exchange(ref _lastVadActiveTicks, nowTicks);
                            shouldTransmit = true;
                        }
                        else
                        {
                            long lastTicks = Interlocked.Read(ref _lastVadActiveTicks);
                            shouldTransmit = (nowTicks - lastTicks) <= TimeSpan.FromMilliseconds(VadHoldMs).Ticks;
                        }
                    }
                }

                if (shouldTransmit)
                {
                    // 复制缓冲，避免 NAudio 回调复用缓冲区与 MumbleSharp 编码线程竞争
                    var pcmCopy = new byte[e.BytesRecorded];
                    Buffer.BlockCopy(e.Buffer, 0, pcmCopy, 0, e.BytesRecorded);
                    channel.SendVoice(new ArraySegment<byte>(pcmCopy, 0, pcmCopy.Length));

                    if (!_isLocalSpeaking)
                    {
                        _isLocalSpeaking = true;
                        RaiseSpeaking(localUser.Id, ParseAdminSuffix(localUser.Name ?? _username).Name, isSelf: true, isSpeaking: true);
                        PublishMembersSnapshot();
                    }
                }
                else if (_isLocalSpeaking)
                {
                    StopLocalTransmission();
                }
            }
            catch
            {
                // 音频回调异常绝不传播导致进程崩溃
            }
        }

        private void StopLocalTransmission()
        {
            if (!_isLocalSpeaking) return;
            _isLocalSpeaking = false;

            var proto = _protocol;
            var localUser = proto?.LocalUser;
            try
            {
                if (proto != null && proto.ReceivedServerSync && localUser?.Channel != null)
                {
                    localUser.Channel.SendVoiceStop();
                }
            }
            catch
            {
            }

            if (localUser != null)
            {
                RaiseSpeaking(localUser.Id, ParseAdminSuffix(localUser.Name ?? _username).Name, isSelf: true, isSpeaking: false);
                PublishMembersSnapshot();
            }
        }

        private void SyncLocalMuteToServer()
        {
            try
            {
                var proto = _protocol;
                var localUser = proto?.LocalUser;
                if (proto != null && proto.ReceivedServerSync && localUser != null)
                {
                    localUser.SelfMuted = _isMuted;
                    localUser.SendMuteDeaf();
                }
            }
            catch
            {
            }
        }

        private void EnsurePlayerForUser(User user)
        {
            if (_players.ContainsKey(user.Id))
                return;

            try
            {
                var waveOut = new WaveOutEvent
                {
                    DeviceNumber = _outputDeviceNumber,
                    DesiredLatency = PlaybackLatencyMs,
                    NumberOfBuffers = PlaybackBufferCount
                };
                waveOut.Init(user.Voice);
                waveOut.Play();

                if (!_players.TryAdd(user.Id, waveOut))
                {
                    try { waveOut.Stop(); waveOut.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                ReportStatus(_state, $"扬声器初始化失败：{ex.Message}", isError: true);
            }
        }

        private void RemovePlayerForUser(uint userId)
        {
            if (_players.TryRemove(userId, out var waveOut))
            {
                try { waveOut.Stop(); } catch { }
                try { waveOut.Dispose(); } catch { }
            }
        }

        private void DisposeAllPlayers()
        {
            foreach (var key in _players.Keys.ToList())
            {
                RemovePlayerForUser(key);
            }
        }

        private void SweepExpiredSpeakers(DateTime nowUtc)
        {
            var proto = _protocol;
            bool changed = false;

            foreach (var kv in _remoteSpeakingUtc.ToArray())
            {
                if ((nowUtc - kv.Value).TotalMilliseconds > SpeakingHoldMs)
                {
                    if (_remoteSpeakingUtc.TryRemove(kv.Key, out _))
                    {
                        changed = true;
                        var user = proto?.Users.FirstOrDefault(u => u.Id == kv.Key);
                        RaiseSpeaking(kv.Key, ParseAdminSuffix(user?.Name).Name, isSelf: false, isSpeaking: false);
                    }
                }
            }

            if (changed)
            {
                PublishMembersSnapshot();
            }
        }

        internal void OnRemoteVoicePacket(User user)
        {
            var proto = _protocol;
            if (proto?.LocalUser != null && user.Id == proto.LocalUser.Id)
                return;

            EnsurePlayerForUser(user);

            bool newlySpeaking = !_remoteSpeakingUtc.ContainsKey(user.Id);
            _remoteSpeakingUtc[user.Id] = DateTime.UtcNow;

            if (newlySpeaking)
            {
                RaiseSpeaking(user.Id, ParseAdminSuffix(user.Name).Name, isSelf: false, isSpeaking: true);
                PublishMembersSnapshot();
            }
        }

        internal void OnUserLeft(User user)
        {
            RemovePlayerForUser(user.Id);
            if (_remoteSpeakingUtc.TryRemove(user.Id, out _))
            {
                RaiseSpeaking(user.Id, ParseAdminSuffix(user.Name).Name, isSelf: false, isSpeaking: false);
            }

            PublishMembersSnapshot();
        }

        internal void OnUsersUpdated()
        {
            PublishMembersSnapshot();
        }

        private static float ComputeNormalizedPeak16Bit(byte[] buffer, int bytesRecorded)
        {
            int sampleCount = bytesRecorded / 2;
            int maxAbs = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
                int abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                if (abs > maxAbs)
                    maxAbs = abs;
            }

            return maxAbs / (float)short.MaxValue;
        }

        private static IPAddress? ResolveIpv4(string host)
        {
            if (IPAddress.TryParse(host, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                return parsed;

            var addresses = Dns.GetHostAddresses(host);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }

        /// <summary>
        /// 在创建 MumbleSharp 协议/连接前确保当前进程位数的原生 opus.dll 已释放就位。
        /// 始终释放到 %LOCALAPPDATA%/PCL-NeoL/native/（含 Audio/Codecs/Opus/Libs/{64bit|32bit}/opus.dll 与根目录 opus.dll）。
        /// MumbleSharp 的 NativeMethods 静态构造只按 AppDomain.BaseDirectory（exe 目录）下的
        /// Audio/Codecs/Opus/Libs/{64bit|32bit}/opus.dll 加载原生库（2026-12-23 反编译+harness 实测：
        /// 程序集目录、cwd、SetDllDirectory、LoadLibrary 预加载均无效），单文件下 exe 旁没有该结构，
        /// 其委托字段全空且同进程不重试，编码线程空引用带崩整个进程。故释放后用反射把
        /// NativeMethods 的委托字段指向 native 目录 opus.dll 的导出函数，再构造一次 OpusCodec 预检，
        /// 加载失败时报错断开语音，避免闪退。
        /// </summary>
        private bool TryEnsureOpusNativeLibrary(out string? errorMessage)
        {
            errorMessage = null;
            try
            {
                lock (NativeExtractLock)
                {
                    bool is64Bit = Environment.Is64BitProcess;
                    string bitFolder = is64Bit ? "64bit" : "32bit";
                    string resourceFileName = is64Bit ? "opus64.dll" : "opus32.dll";
                    string resourceName = $"NeoLCore.Native.{resourceFileName}";

                    if (!TryLoadEmbeddedOpusBytes(resourceName, resourceFileName, out byte[]? dllBytes, out string? resourceError))
                    {
                        errorMessage = resourceError ?? $"无法读取内嵌原生库 {resourceName}";
                        return false;
                    }

                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrWhiteSpace(localAppData))
                    {
                        localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? string.Empty;
                    }

                    if (string.IsNullOrWhiteSpace(localAppData))
                    {
                        errorMessage = "无法定位 %LOCALAPPDATA% 目录";
                        return false;
                    }

                    string nativeBaseDir = Path.Combine(localAppData, "PCL-NeoL", "native");
                    if (!TryExtractOpusToBaseDirectory(nativeBaseDir, bitFolder, dllBytes!, out bool extractedAny, out string? extractError))
                    {
                        errorMessage = $"释放 opus.dll 到本地数据目录失败（{nativeBaseDir}）：{extractError}";
                        return false;
                    }

                    string trimmedNativeDir = nativeBaseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!SetDllDirectory(trimmedNativeDir))
                    {
                        int win32Error = Marshal.GetLastWin32Error();
                        errorMessage = $"设置原生库搜索路径失败（SetDllDirectory 错误码 {win32Error}，路径：{trimmedNativeDir}）";
                        return false;
                    }

                    // MumbleSharp 只认 exe 目录下的 opus 结构路径，单文件下其委托为空；
                    // 用反射把委托字段补指向刚释放的 native opus.dll（已成功加载时不覆盖）
                    string structuredOpusPath = Path.Combine(nativeBaseDir, "Audio", "Codecs", "Opus", "Libs", bitFolder, "opus.dll");
                    if (!TryPatchOpusNativeDelegates(structuredOpusPath, out string? patchError))
                    {
                        errorMessage = $"语音编解码组件初始化失败（opus.dll 加载异常）：{patchError}";
                        Log($"补齐 opus 原生委托失败，已取消语音连接：{patchError}");
                        return false;
                    }

                    // 预检：在当前线程构造一次 OpusCodec 验证 opus 原生库可加载，失败不进入连接
                    try
                    {
                        var probe = new MumbleSharp.Audio.Codecs.Opus.OpusCodec(48000, 16, 1, 960);
                        (probe as IDisposable)?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        errorMessage = $"语音编解码组件初始化失败（opus.dll 加载异常）：{ex.Message}";
                        Log($"OpusCodec 预检失败，已取消语音连接：{ex}");
                        return false;
                    }

                    Log(extractedAny
                        ? $"已释放原生 opus.dll（{bitFolder}）到本地数据目录并设置 SetDllDirectory：{trimmedNativeDir}"
                        : $"已复用本地数据目录中的原生 opus.dll（{bitFolder}）并设置 SetDllDirectory：{trimmedNativeDir}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"初始化原生 opus.dll 异常：{ex.Message}";
                Log($"初始化原生 opus.dll 发生未预期异常：{ex}");
                return false;
            }
        }


        /// <summary>
        /// 把 MumbleSharp NativeMethods 中为空的 opus 委托字段补指向指定 opus.dll 的导出函数。
        /// 字段名即导出符号名，唯 opus_encoder_ctl_out 无此导出，与 MumbleSharp 静态构造一致映射到 opus_encoder_ctl。
        /// 触碰 NativeMethods 类型会先触发其静态构造（按 exe 目录路径尝试加载，单文件下失败留空），之后补字段即可恢复。
        /// </summary>
        private static bool TryPatchOpusNativeDelegates(string opusPath, out string? error)
        {
            error = null;
            try
            {
                var nativeMethods = typeof(MumbleSharp.Audio.Codecs.Opus.OpusCodec).Assembly
                    .GetType("MumbleSharp.Audio.Codecs.Opus.NativeMethods", throwOnError: true)!;
                var fields = nativeMethods.GetFields(
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static);
                bool anyNull = false;
                foreach (var field in fields)
                {
                    if (typeof(Delegate).IsAssignableFrom(field.FieldType) && field.GetValue(null) == null)
                        anyNull = true;
                }
                if (!anyNull)
                    return true; // exe 目录下已有 opus 结构且加载成功，无需补

                IntPtr handle = LoadLibrary(opusPath);
                if (handle == IntPtr.Zero)
                {
                    error = $"LoadLibrary 失败（错误码 {Marshal.GetLastWin32Error()}，路径：{opusPath}）";
                    return false;
                }

                foreach (var field in fields)
                {
                    if (!typeof(Delegate).IsAssignableFrom(field.FieldType) || field.GetValue(null) != null)
                        continue;
                    string symbol = field.Name == "opus_encoder_ctl_out" ? "opus_encoder_ctl" : field.Name;
                    IntPtr proc = GetProcAddress(handle, symbol);
                    if (proc == IntPtr.Zero)
                    {
                        error = $"opus.dll 缺少导出函数 {symbol}（路径：{opusPath}）";
                        return false;
                    }
                    field.SetValue(null, Marshal.GetDelegateForFunctionPointer(proc, field.FieldType));
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryLoadEmbeddedOpusBytes(string expectedResourceName, string resourceFileName, out byte[]? bytes, out string? error)
        {
            bytes = null;
            error = null;
            try
            {
                var assembly = typeof(VoiceClient).Assembly;
                Stream? stream = assembly.GetManifestResourceStream(expectedResourceName);
                if (stream == null)
                {
                    string? matched = assembly.GetManifestResourceNames()
                        .FirstOrDefault(n => n.EndsWith("." + resourceFileName, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(n, resourceFileName, StringComparison.OrdinalIgnoreCase));
                    if (matched != null)
                    {
                        stream = assembly.GetManifestResourceStream(matched);
                    }
                }

                if (stream == null)
                {
                    error = $"程序集未内嵌原生库资源 {expectedResourceName}";
                    return false;
                }

                using (stream)
                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    var data = ms.ToArray();
                    if (data.Length == 0)
                    {
                        error = $"内嵌原生库资源 {expectedResourceName} 内容为空";
                        return false;
                    }

                    bytes = data;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = $"读取内嵌原生库资源 {expectedResourceName} 失败：{ex.Message}";
                return false;
            }
        }

        private static bool TryExtractOpusToBaseDirectory(string baseDir, string bitFolder, byte[] dllBytes, out bool extractedAny, out string? error)
        {
            extractedAny = false;
            error = null;
            try
            {
                string structuredPath = Path.Combine(baseDir, "Audio", "Codecs", "Opus", "Libs", bitFolder, "opus.dll");
                string rootPath = Path.Combine(baseDir, "opus.dll");

                bool wroteStructured = EnsureFileExtracted(structuredPath, dllBytes);
                bool wroteRoot = EnsureFileExtracted(rootPath, dllBytes);
                extractedAny = wroteStructured || wroteRoot;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool EnsureFileExtracted(string targetPath, byte[] expectedBytes)
        {
            if (IsFileMatchingSize(targetPath, expectedBytes.Length))
                return false;

            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, expectedBytes);

                if (File.Exists(targetPath))
                {
                    if (IsFileMatchingSize(targetPath, expectedBytes.Length))
                        return false;

                    File.Copy(tempPath, targetPath, overwrite: true);
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }

                return true;
            }
            catch (IOException)
            {
                if (IsFileMatchingSize(targetPath, expectedBytes.Length))
                    return false;

                throw;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static bool IsFileMatchingSize(string path, long expectedLength)
        {
            try
            {
                if (!File.Exists(path))
                    return false;

                var info = new FileInfo(path);
                return info.Length == expectedLength;
            }
            catch
            {
                return false;
            }
        }

        private void PublishMembersSnapshot()
        {
            SafeRaiseMembers(GetMembersSnapshot());
        }

        private void SafeRaiseMembers(IReadOnlyList<VoiceMemberInfo> members)
        {
            try
            {
                MembersChanged?.Invoke(this, members);
            }
            catch
            {
            }
        }

        private void RaiseSpeaking(uint userId, string userName, bool isSelf, bool isSpeaking)
        {
            try
            {
                SpeakingChanged?.Invoke(this, new VoiceSpeakingEventArgs
                {
                    UserId = userId,
                    UserName = userName,
                    IsSelf = isSelf,
                    IsSpeaking = isSpeaking
                });
            }
            catch
            {
            }
        }

        private void Log(string message)
        {
            try { LogMessage?.Invoke(this, message); } catch { }
        }

        private void ReportStatus(VoiceConnectionState state, string message, bool isError = false)
        {
            _state = state;
            try
            {
                StatusChanged?.Invoke(this, new VoiceStatusEventArgs
                {
                    State = state,
                    Message = message,
                    IsError = isError
                });
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Disconnect();
        }

        private sealed class NeoLMumbleProtocol : BasicMumbleProtocol
        {
            private readonly VoiceClient _owner;

            public bool WasRejected { get; private set; }
            public string RejectReason { get; private set; } = string.Empty;

            public NeoLMumbleProtocol(VoiceClient owner)
            {
                _owner = owner;
            }

            public override void Reject(Reject reject)
            {
                base.Reject(reject);
                WasRejected = true;
                RejectReason = !string.IsNullOrWhiteSpace(reject?.Reason)
                    ? reject!.Reason
                    : (reject?.Type.ToString() ?? string.Empty);
            }

            public override void EncodedVoice(byte[] data, uint userId, long sequence, IVoiceCodec codec, SpeechTarget target)
            {
                base.EncodedVoice(data, userId, sequence, codec, target);
                var user = Users.FirstOrDefault(u => u.Id == userId);
                if (user != null)
                {
                    _owner.OnRemoteVoicePacket(user);
                }
            }

            protected override void UserJoined(User user)
            {
                base.UserJoined(user);
                _owner.OnUsersUpdated();
            }

            protected override void UserStateChanged(User user)
            {
                base.UserStateChanged(user);
                _owner.OnUsersUpdated();
            }

            protected override void UserLeft(User user)
            {
                base.UserLeft(user);
                _owner.OnUserLeft(user);
            }
        }
    }
}
