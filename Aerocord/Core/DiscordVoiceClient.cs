using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using Concentus.Enums;
using Concentus.Structs;
using NAudio.Wave;
using Sodium;

namespace Aerocord.Core
{
    public class DiscordVoiceClient
    {
        private readonly DiscordGatewayClient _mainGateway;
        private readonly string _userId;

        private ClientWebSocket _voiceWs;
        private UdpClient _udp;
        private CancellationTokenSource _cts;
        private WaveInEvent _waveIn;
        private WaveOutEvent _waveOut;
        private BufferedWaveProvider _playbackBuffer;
        private OpusEncoder _opusEncoder;
        private OpusDecoder _opusDecoder;
        private readonly object _audioLock = new object();
        private readonly List<byte> _microphoneBytes = new List<byte>();

        private string _guildId, _channelId, _sessionId, _voiceToken, _endpoint;
        private uint _ssrc;
        private ushort _sequence;
        private uint _timestamp;
        private IPEndPoint _voiceServerEndpoint;
        private byte[] _secretKey;
        private string _encryptionMode = "xsalsa20_poly1305";
        private uint _liteNonce;
        private bool _selfMute;
        private bool _selfDeaf;

        public event Action VoiceReady;
        public event Action<string> VoiceError;
        public event Action VoiceLeft;

        public bool IsConnected { get; private set; }
        public bool IsMuted { get { return _selfMute; } }
        public bool IsDeafened { get { return _selfDeaf; } }

        public DiscordVoiceClient(DiscordGatewayClient mainGateway, string userId)
        {
            _mainGateway = mainGateway;
            _userId = userId;
            _mainGateway.VoiceServerUpdated += OnVoiceServerUpdated;
            _mainGateway.VoiceStateSessionUpdated += OnVoiceStateSessionUpdated;
        }

        public async Task JoinAsync(string guildId, string channelId)
        {
            LeaveAudioResources();
            _guildId = guildId;
            _channelId = channelId;
            _sessionId = null;
            _voiceToken = null;
            _endpoint = null;
            _handshakeStarted = false;
            _cts = new CancellationTokenSource();
            _selfMute = false;
            _selfDeaf = false;
            await _mainGateway.SendVoiceStateUpdateAsync(guildId, channelId, false, false).ConfigureAwait(false);
            _ = StartHandshakeTimeoutAsync(guildId, channelId);
        }

        private async Task StartHandshakeTimeoutAsync(string guildId, string channelId)
        {
            await Task.Delay(15000).ConfigureAwait(false);
            if (!IsConnected && _guildId == guildId && _channelId == channelId)
            {
                VoiceError?.Invoke("Voice connection timed out.");
                await LeaveAsync().ConfigureAwait(false);
            }
        }

        public async Task SetMuteDeafenAsync(bool mute, bool deafen)
        {
            _selfMute = mute;
            _selfDeaf = deafen;
            if (_mainGateway != null)
                await _mainGateway.SendVoiceStateUpdateAsync(_guildId, _channelId, mute, deafen).ConfigureAwait(false);

            if (mute || deafen) StopMicrophone();
            else if (IsConnected) StartMicrophone();
        }

        public async Task LeaveAsync()
        {
            try
            {
                if (_guildId != null)
                    await _mainGateway.SendVoiceStateUpdateAsync(_guildId, null, true, true).ConfigureAwait(false);
                if (_cts != null) _cts.Cancel();
                if (_voiceWs != null && _voiceWs.State == WebSocketState.Open)
                    await _voiceWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "leave", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                LeaveAudioResources();
                IsConnected = false;
                _handshakeStarted = false;
                _guildId = null;
                _voiceToken = null;
                _endpoint = null;
                _sessionId = null;
                VoiceLeft?.Invoke();
            }
        }

        private void OnVoiceStateSessionUpdated(string sessionId)
        {
            if (sessionId == null) return;
            _sessionId = sessionId;
            TryBeginHandshake();
        }

        private void OnVoiceServerUpdated(string guildId, string token, string endpoint)
        {
            if (guildId != _guildId) return;
            _voiceToken = token;
            _endpoint = endpoint;
            TryBeginHandshake();
        }

        private bool _handshakeStarted;

        private void TryBeginHandshake()
        {
            if (_handshakeStarted) return;
            if (string.IsNullOrEmpty(_sessionId) || string.IsNullOrEmpty(_voiceToken) || string.IsNullOrEmpty(_endpoint)) return;
            _handshakeStarted = true;
            _ = ConnectVoiceWebSocketAsync();
        }

        private async Task ConnectVoiceWebSocketAsync()
        {
            try
            {
                string host = _endpoint.Split(':')[0];
                _voiceWs = new ClientWebSocket();
                await _voiceWs.ConnectAsync(new Uri("wss://" + host + "/?v=8"), _cts.Token).ConfigureAwait(false);
                _ = ReceiveLoopAsync();

                var identify = new Dictionary<string, object>
                {
                    { "op", 0 },
                    { "d", new Dictionary<string, object>
                        {
                            { "server_id", _guildId },
                            { "user_id", _userId },
                            { "session_id", _sessionId },
                            { "token", _voiceToken }
                        }
                    }
                };
                await SendAsync(identify).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                VoiceError?.Invoke("Voice connect failed: " + ex.Message);
                _ = LeaveAsync();
            }
        }

        private async Task ReceiveLoopAsync()
        {
            var buffer = new byte[8 * 1024];
            try
            {
                while (_voiceWs.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    using (var ms = new System.IO.MemoryStream())
                    {
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await _voiceWs.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close) return;
                            ms.Write(buffer, 0, result.Count);
                        } while (!result.EndOfMessage);
                        await HandleVoiceFrameAsync(Encoding.UTF8.GetString(ms.ToArray())).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    VoiceError?.Invoke("Voice socket error: " + ex.Message);
            }
        }

        private async Task HandleVoiceFrameAsync(string json)
        {
            JNode n = Json.ParseNode(json);
            int op = (int)n["op"].AsLong(-1);
            switch (op)
            {
                case 8:
                    int interval = (int)n["d"]["heartbeat_interval"].AsLong(5000);
                    _ = VoiceHeartbeatLoopAsync(interval);
                    break;
                case 2:
                    _ssrc = (uint)n["d"]["ssrc"].AsLong();
                    string ip = n["d"]["ip"].AsString();
                    int port = (int)n["d"]["port"].AsLong();
                    _encryptionMode = "xsalsa20_poly1305";
                    foreach (var mode in n["d"]["modes"].Items())
                    {
                        string value = mode.AsString();
                        if (value == "xsalsa20_poly1305_lite")
                        {
                            _encryptionMode = value;
                            break;
                        }
                    }
                    _voiceServerEndpoint = new IPEndPoint(IPAddress.Parse(ip), port);
                    await DoIpDiscoveryAsync().ConfigureAwait(false);
                    break;
                case 4:
                    var keyList = n["d"]["secret_key"];
                    _secretKey = new byte[keyList.Count];
                    for (int i = 0; i < keyList.Count; i++)
                        _secretKey[i] = (byte)keyList[i].AsLong();
                    await StartAudioAsync().ConfigureAwait(false);
                    break;
            }
        }

        private async Task DoIpDiscoveryAsync()
        {
            _udp = new UdpClient();
            _udp.Connect(_voiceServerEndpoint);

            byte[] packet = new byte[74];
            packet[0] = 0x00;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = 70;
            byte[] ssrcBytes = BitConverter.GetBytes(_ssrc);
            if (BitConverter.IsLittleEndian) Array.Reverse(ssrcBytes);
            Array.Copy(ssrcBytes, 0, packet, 4, 4);

            await _udp.SendAsync(packet, packet.Length).ConfigureAwait(false);
            UdpReceiveResult result = await _udp.ReceiveAsync().ConfigureAwait(false);
            string externalIp = Encoding.ASCII.GetString(result.Buffer, 8, 64).TrimEnd('\0');
            int externalPort = result.Buffer[72] | (result.Buffer[73] << 8);

            var selectProtocol = new Dictionary<string, object>
            {
                { "op", 1 },
                { "d", new Dictionary<string, object>
                    {
                        { "protocol", "udp" },
                        { "data", new Dictionary<string, object>
                            {
                                { "address", externalIp },
                                { "port", externalPort },
                                { "mode", _encryptionMode }
                            }
                        }
                    }
                }
            };
            await SendAsync(selectProtocol).ConfigureAwait(false);
        }

        private Task StartAudioAsync()
        {
            try
            {
                _opusEncoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
                _opusEncoder.Bitrate = 64000;
                _opusEncoder.Complexity = 10;
                _opusEncoder.UseDTX = false;
                _opusDecoder = new OpusDecoder(48000, 1);

                _playbackBuffer = new BufferedWaveProvider(new WaveFormat(48000, 16, 1))
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true
                };
                _waveOut = new WaveOutEvent();
                _waveOut.Init(_playbackBuffer);
                _waveOut.Play();

                IsConnected = true;
                _ = ReceiveUdpAsync();
                if (!_selfMute) StartMicrophone();
                VoiceReady?.Invoke();
            }
            catch (Exception ex)
            {
                VoiceError?.Invoke("Audio start failed: " + ex.Message);
                _ = LeaveAsync();
            }
            return Task.CompletedTask;
        }

        private void StartMicrophone()
        {
            if (_waveIn != null || _selfMute || _selfDeaf) return;
            try
            {
                _waveIn = new WaveInEvent
                {
                    DeviceNumber = 0,
                    WaveFormat = new WaveFormat(48000, 16, 1),
                    BufferMilliseconds = 20
                };
                _waveIn.DataAvailable += WaveIn_DataAvailable;
                _waveIn.StartRecording();
            }
            catch (Exception ex)
            {
                VoiceError?.Invoke("Microphone unavailable: " + ex.Message);
                StopMicrophone();
            }
        }

        private void StopMicrophone()
        {
            if (_waveIn == null) return;
            try
            {
                _waveIn.StopRecording();
                _waveIn.DataAvailable -= WaveIn_DataAvailable;
                _waveIn.Dispose();
            }
            catch { }
            _waveIn = null;
            lock (_audioLock) _microphoneBytes.Clear();
        }

        private void WaveIn_DataAvailable(object sender, WaveInEventArgs e)
        {
            if (_cts == null || _cts.IsCancellationRequested || _selfMute || _opusEncoder == null) return;
            lock (_audioLock)
            {
                _microphoneBytes.AddRange(e.Buffer);
                int bytesPerFrame = 960 * 2;
                while (_microphoneBytes.Count >= bytesPerFrame)
                {
                    byte[] pcmBytes = _microphoneBytes.GetRange(0, bytesPerFrame).ToArray();
                    _microphoneBytes.RemoveRange(0, bytesPerFrame);
                    short[] pcm = new short[960];
                    for (int i = 0; i < pcm.Length; i++)
                        pcm[i] = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                    byte[] opus = new byte[1275];
                    int opusLength;
                    try
                    {
                        opusLength = _opusEncoder.Encode(pcm, 0, 960, opus, 0, opus.Length);
                    }
                    catch
                    {
                        continue;
                    }
                    if (opusLength > 0)
                        _ = SendOpusPacketAsync(opus, opusLength);
                }
            }
        }

        private async Task SendOpusPacketAsync(byte[] opus, int opusLength)
        {
            if (_udp == null || _secretKey == null) return;
            byte[] opusPacket = new byte[opusLength];
            Array.Copy(opus, opusPacket, opusLength);

            byte[] header = new byte[12];
            header[0] = 0x80;
            header[1] = 0x78;
            WriteUInt16BigEndian(header, 2, _sequence++);
            WriteUInt32BigEndian(header, 4, _timestamp);
            WriteUInt32BigEndian(header, 8, _ssrc);
            _timestamp += 960;

            byte[] nonce = new byte[24];
            Array.Copy(header, nonce, 12);
            byte[] cipher = SecretBox.Create(opusPacket, nonce, _secretKey);
            byte[] packet;
            if (_encryptionMode == "xsalsa20_poly1305_lite")
            {
                uint nonceValue = ++_liteNonce;
                byte[] nonceSuffix = new byte[4];
                nonce[0] = 0;
                nonce[1] = 0;
                nonce[2] = 0;
                nonce[3] = 0;
                nonce[4] = 0;
                nonce[5] = 0;
                nonce[6] = 0;
                nonce[7] = 0;
                nonce[8] = 0;
                nonce[9] = 0;
                nonce[10] = 0;
                nonce[11] = 0;
                WriteUInt32BigEndian(nonceSuffix, 0, nonceValue);
                nonce[12] = nonceSuffix[0];
                nonce[13] = nonceSuffix[1];
                nonce[14] = nonceSuffix[2];
                nonce[15] = nonceSuffix[3];
                cipher = SecretBox.Create(opusPacket, nonce, _secretKey);
                packet = new byte[header.Length + cipher.Length + 4];
                Array.Copy(header, packet, header.Length);
                Array.Copy(cipher, 0, packet, header.Length, cipher.Length);
                Array.Copy(nonceSuffix, 0, packet, packet.Length - 4, 4);
            }
            else
            {
                packet = new byte[header.Length + cipher.Length];
                Array.Copy(header, packet, header.Length);
                Array.Copy(cipher, 0, packet, header.Length, cipher.Length);
            }
            await _udp.SendAsync(packet, packet.Length).ConfigureAwait(false);
        }

        private async Task ReceiveUdpAsync()
        {
            try
            {
                while (_udp != null && !_cts.IsCancellationRequested)
                {
                    UdpReceiveResult result = await _udp.ReceiveAsync().ConfigureAwait(false);
                    byte[] packet = result.Buffer;
                    if (packet.Length < 12 + 16 || _selfDeaf) continue;

                    byte[] nonce = new byte[24];
                    Array.Copy(packet, nonce, 12);
                    byte[] cipher;
                    if (_encryptionMode == "xsalsa20_poly1305_lite")
                    {
                        cipher = new byte[packet.Length - 16];
                        Array.Copy(packet, 12, cipher, 0, cipher.Length);
                        Array.Copy(packet, packet.Length - 4, nonce, 12, 4);
                    }
                    else
                    {
                        cipher = new byte[packet.Length - 12];
                        Array.Copy(packet, 12, cipher, 0, cipher.Length);
                    }
                    byte[] opus;
                    try { opus = SecretBox.Open(cipher, nonce, _secretKey); }
                    catch { continue; }

                    short[] pcm = new short[5760];
                    int samples;
                    try { samples = _opusDecoder.Decode(opus, 0, opus.Length, pcm, 0, pcm.Length, false); }
                    catch { continue; }
                    if (samples <= 0) continue;

                    byte[] pcmBytes = new byte[samples * 2];
                    for (int i = 0; i < samples; i++)
                    {
                        pcmBytes[i * 2] = (byte)(pcm[i] & 0xff);
                        pcmBytes[i * 2 + 1] = (byte)((pcm[i] >> 8) & 0xff);
                    }
                    _playbackBuffer.AddSamples(pcmBytes, 0, pcmBytes.Length);
                }
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    VoiceError?.Invoke("Voice audio receive failed: " + ex.Message);
            }
        }

        private void LeaveAudioResources()
        {
            StopMicrophone();
            try { if (_waveOut != null) _waveOut.Stop(); } catch { }
            try { if (_waveOut != null) _waveOut.Dispose(); } catch { }
            try { if (_opusEncoder != null) _opusEncoder.Dispose(); } catch { }
            try { if (_opusDecoder != null) _opusDecoder.Dispose(); } catch { }
            try { if (_udp != null) _udp.Close(); } catch { }
            _waveOut = null;
            _opusEncoder = null;
            _opusDecoder = null;
            _udp = null;
            _playbackBuffer = null;
            _channelId = null;
        }

        private async Task VoiceHeartbeatLoopAsync(int intervalMs)
        {
            while (_voiceWs != null && _voiceWs.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var hb = new Dictionary<string, object> { { "op", 3 }, { "d", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
                try { await SendAsync(hb).ConfigureAwait(false); } catch { return; }
                try { await Task.Delay(intervalMs, _cts.Token).ConfigureAwait(false); } catch { return; }
            }
        }

        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private async Task SendAsync(object payload)
        {
            if (_voiceWs == null || _voiceWs.State != WebSocketState.Open) return;
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Write(payload));
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _voiceWs.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }

        private static void WriteUInt16BigEndian(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value >> 8);
            buffer[offset + 1] = (byte)value;
        }

        private static void WriteUInt32BigEndian(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }
    }
}
