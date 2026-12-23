using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace WiFiMic
{
    public class AudioDeviceInfo
    {
        public int DeviceId { get; set; }
        public string Name { get; set; }
        public bool IsVirtualCable
        {
            get
            {
                if (string.IsNullOrEmpty(Name)) return false;
                string upper = Name.ToUpperInvariant();
                return upper.Contains("CABLE INPUT") || upper.Contains("VB-AUDIO") || upper.Contains("VOICEMEETER");
            }
        }
        public override string ToString() { return Name; }
    }

    public class AudioEngine : IDisposable
    {
        public const int SampleRate = 48000;
        public const int Channels = 1;
        public const int BitsPerSample = 16;
        public const int FrameSamples = 960; // 20ms at 48kHz
        public const int FrameBytes = FrameSamples * 2; // 1920 bytes

        private const int CALLBACK_NULL = 0;
        private const int WHDR_DONE = 0x00000001;
        private const int BufferCount = 6; // 6 x 20ms = 120ms max ring depth

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [DllImport("winmm.dll")]
        private static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int waveOutGetDevCaps(IntPtr uDeviceID, out WAVEOUTCAPS pwoc, uint cbwoc);

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hwo);

        private class WaveOutStream : IDisposable
        {
            private IntPtr _hWaveOut = IntPtr.Zero;
            private readonly IntPtr[] _hdrPtrs = new IntPtr[BufferCount];
            private readonly IntPtr[] _bufPtrs = new IntPtr[BufferCount];
            private int _nextIdx = 0;
            private readonly object _lock = new object();

            public int DeviceId { get; private set; }
            public bool IsOpen { get { return _hWaveOut != IntPtr.Zero; } }

            public WaveOutStream(int deviceId)
            {
                DeviceId = deviceId;
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1, // PCM
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = BitsPerSample,
                    nBlockAlign = (ushort)(Channels * BitsPerSample / 8),
                    nAvgBytesPerSec = SampleRate * Channels * BitsPerSample / 8,
                    cbSize = 0
                };

                int res = waveOutOpen(out _hWaveOut, deviceId, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
                if (res != 0 || _hWaveOut == IntPtr.Zero)
                {
                    throw new InvalidOperationException("waveOutOpen failed for device " + deviceId + " (err=" + res + ")");
                }

                int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                for (int i = 0; i < BufferCount; i++)
                {
                    _bufPtrs[i] = Marshal.AllocHGlobal(FrameBytes);
                    _hdrPtrs[i] = Marshal.AllocHGlobal(hdrSize);
                    var hdr = new WAVEHDR
                    {
                        lpData = _bufPtrs[i],
                        dwBufferLength = FrameBytes,
                        dwFlags = WHDR_DONE
                    };
                    Marshal.StructureToPtr(hdr, _hdrPtrs[i], false);
                    waveOutPrepareHeader(_hWaveOut, _hdrPtrs[i], (uint)hdrSize);
                    // Mark done initially so first writes don't wait
                    Marshal.WriteInt32(_hdrPtrs[i], Marshal.OffsetOf(typeof(WAVEHDR), "dwFlags").ToInt32(), 0x00000002 | WHDR_DONE);
                }
            }

            public bool TryWriteFrame(byte[] pcmBytes)
            {
                lock (_lock)
                {
                    if (_hWaveOut == IntPtr.Zero) return false;
                    IntPtr hdrPtr = _hdrPtrs[_nextIdx];
                    int flagsOffset = Marshal.OffsetOf(typeof(WAVEHDR), "dwFlags").ToInt32();
                    uint flags = (uint)Marshal.ReadInt32(hdrPtr, flagsOffset);
                    if ((flags & WHDR_DONE) == 0)
                    {
                        return false; // Device buffer queue is full
                    }

                    Marshal.Copy(pcmBytes, 0, _bufPtrs[_nextIdx], FrameBytes);
                    // Clear WHDR_DONE bit, keep WHDR_PREPARED (0x02)
                    Marshal.WriteInt32(hdrPtr, flagsOffset, 0x00000002);
                    int res = waveOutWrite(_hWaveOut, hdrPtr, (uint)Marshal.SizeOf(typeof(WAVEHDR)));
                    _nextIdx = (_nextIdx + 1) % BufferCount;
                    return res == 0;
                }
            }

            public void Dispose()
            {
                lock (_lock)
                {
                    if (_hWaveOut != IntPtr.Zero)
                    {
                        waveOutReset(_hWaveOut);
                        int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                        for (int i = 0; i < BufferCount; i++)
                        {
                            if (_hdrPtrs[i] != IntPtr.Zero)
                            {
                                waveOutUnprepareHeader(_hWaveOut, _hdrPtrs[i], (uint)hdrSize);
                                Marshal.FreeHGlobal(_hdrPtrs[i]);
                                _hdrPtrs[i] = IntPtr.Zero;
                            }
                            if (_bufPtrs[i] != IntPtr.Zero)
                            {
                                Marshal.FreeHGlobal(_bufPtrs[i]);
                                _bufPtrs[i] = IntPtr.Zero;
                            }
                        }
                        waveOutClose(_hWaveOut);
                        _hWaveOut = IntPtr.Zero;
                    }
                }
            }
        }

        private readonly ConcurrentQueue<byte[]> _jitterQueue = new ConcurrentQueue<byte[]>();
        private readonly object _streamLock = new object();
        private WaveOutStream _primaryOut;
        private WaveOutStream _monitorOut;
        private Thread _pumpThread;
        private volatile bool _running = true;
        private volatile bool _muted = false;
        private volatile int _gainPercent = 100;
        private volatile bool _noiseGate = false;
        private volatile float _currentLevel = 0f;
        private readonly byte[] _silenceFrame = new byte[FrameBytes];
        private bool _primed = false;

        public bool Muted { get { return _muted; } set { _muted = value; } }
        public int GainPercent { get { return _gainPercent; } set { _gainPercent = Math.Max(0, Math.Min(250, value)); } }
        public bool NoiseGateEnabled { get { return _noiseGate; } set { _noiseGate = value; } }
        public float CurrentLevel { get { return _currentLevel; } }
        public long FramesPlayed { get; private set; }
        public long FramesDropped { get; private set; }

        public AudioEngine()
        {
            _pumpThread = new Thread(PumpLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "WiFiMicAudioPump"
            };
            _pumpThread.Start();
        }

        public static List<AudioDeviceInfo> GetOutputDevices()
        {
            var list = new List<AudioDeviceInfo>();
            uint count = waveOutGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf(typeof(WAVEOUTCAPS));
            WAVEOUTCAPS caps;
            for (int i = 0; i < count; i++)
            {
                if (waveOutGetDevCaps((IntPtr)i, out caps, capsSize) == 0)
                {
                    list.Add(new AudioDeviceInfo
                    {
                        DeviceId = i,
                        Name = caps.szPname
                    });
                }
            }
            return list;
        }

        public void SetPrimaryDevice(int deviceId)
        {
            lock (_streamLock)
            {
                if (_primaryOut != null)
                {
                    if (_primaryOut.DeviceId == deviceId) return;
                    _primaryOut.Dispose();
                    _primaryOut = null;
                }
                if (deviceId >= 0)
                {
                    try { _primaryOut = new WaveOutStream(deviceId); }
                    catch { _primaryOut = null; }
                }
            }
        }

        public void SetMonitorDevice(int deviceId, bool enabled)
        {
            lock (_streamLock)
            {
                if (!enabled || deviceId < 0)
                {
                    if (_monitorOut != null) { _monitorOut.Dispose(); _monitorOut = null; }
                    return;
                }
                if (_monitorOut != null)
                {
                    if (_monitorOut.DeviceId == deviceId) return;
                    _monitorOut.Dispose();
                    _monitorOut = null;
                }
                try { _monitorOut = new WaveOutStream(deviceId); }
                catch { _monitorOut = null; }
            }
        }

        public void PushFrame(byte[] pcm1920)
        {
            if (pcm1920 == null || pcm1920.Length != FrameBytes) return;
            // Keep max ~8 frames (160ms) in jitter queue to keep latency tight
            byte[] discarded;
            while (_jitterQueue.Count >= 8)
            {
                _jitterQueue.TryDequeue(out discarded);
                FramesDropped++;
            }
            _jitterQueue.Enqueue(pcm1920);
        }

        public void ClearBuffer()
        {
            byte[] discarded;
            while (_jitterQueue.TryDequeue(out discarded)) { }
            _primed = false;
            _currentLevel = 0f;
        }

        private void PumpLoop()
        {
            byte[] workBuf = new byte[FrameBytes];
            while (_running)
            {
                // Prime jitter buffer with 2 frames (40ms) before starting playback
                if (!_primed)
                {
                    if (_jitterQueue.Count >= 2)
                    {
                        _primed = true;
                    }
                    else
                    {
                        _currentLevel *= 0.85f;
                        Thread.Sleep(5);
                        continue;
                    }
                }

                byte[] frame;
                if (_jitterQueue.TryDequeue(out frame))
                {
                    ProcessFrame(frame, workBuf);
                    lock (_streamLock)
                    {
                        if (_primaryOut != null)
                        {
                            // Wait briefly if all waveOut buffers are busy
                            int spins = 0;
                            while (!_primaryOut.TryWriteFrame(workBuf) && spins < 8 && _running)
                            {
                                Thread.Sleep(3);
                                spins++;
                            }
                        }
                        if (_monitorOut != null)
                        {
                            _monitorOut.TryWriteFrame(workBuf);
                        }
                    }
                    FramesPlayed++;
                }
                else
                {
                    // Underrun: wait briefly; if queue stays empty, re-prime
                    _currentLevel *= 0.8f;
                    Thread.Sleep(5);
                    if (_jitterQueue.IsEmpty)
                    {
                        _primed = false;
                    }
                }
            }
        }

        private void ProcessFrame(byte[] input, byte[] output)
        {
            if (_muted)
            {
                Array.Copy(_silenceFrame, output, FrameBytes);
                _currentLevel = 0f;
                return;
            }

            float gain = _gainPercent / 100.0f;
            double sumSq = 0;
            int samples = FrameSamples;

            for (int i = 0; i < samples; i++)
            {
                int idx = i * 2;
                short s = (short)(input[idx] | (input[idx + 1] << 8));
                float v = s * gain;
                if (v > 32767f) v = 32767f;
                else if (v < -32768f) v = -32768f;
                sumSq += v * v;
                short outS = (short)v;
                output[idx] = (byte)(outS & 0xFF);
                output[idx + 1] = (byte)((outS >> 8) & 0xFF);
            }

            float rms = (float)(Math.Sqrt(sumSq / samples) / 32768.0);
            if (_noiseGate && rms < 0.012f)
            {
                Array.Copy(_silenceFrame, output, FrameBytes);
                _currentLevel *= 0.6f;
            }
            else
            {
                // Smooth VU meter
                float normalized = Math.Min(1.0f, rms * 3.5f);
                _currentLevel = normalized > _currentLevel
                    ? normalized
                    : _currentLevel * 0.75f + normalized * 0.25f;
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _pumpThread.Join(500); } catch { }
            lock (_streamLock)
            {
                if (_primaryOut != null) { _primaryOut.Dispose(); _primaryOut = null; }
                if (_monitorOut != null) { _monitorOut.Dispose(); _monitorOut = null; }
            }
        }
    }
}
