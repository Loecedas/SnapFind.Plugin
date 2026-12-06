using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnapFind.Plugin.SnapStudio;

internal sealed class WasapiLoopbackRecorder : IDisposable
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _paused;
    private readonly MemoryStream _pcmBuffer = new();
    private readonly object _lock = new();

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;
    public int BitsPerSample { get; private set; } = 16;
    public bool HasAudio { get; private set; }

    public void SetPaused(bool paused) => _paused = paused;

    public bool TryStart()
    {
        try
        {
            _stopRequested = false;
            _thread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Name = "SnapStudio-WASAPI-Loopback"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public byte[] StopAndGetPcm16(out int sampleRate, out int channels)
    {
        _stopRequested = true;
        _thread?.Join(1500);
        lock (_lock)
        {
            sampleRate = SampleRate;
            channels = Channels;
            return _pcmBuffer.ToArray();
        }
    }

    public static void WriteWavFile(string wavPath, byte[] pcm16, int sampleRate, int channels)
    {
        using var fs = File.Create(wavPath);
        using var bw = new BinaryWriter(fs);
        int byteRate = sampleRate * channels * 2;
        short blockAlign = (short)(channels * 2);

        bw.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        bw.Write(36 + pcm16.Length);
        bw.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        bw.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write((short)16);
        bw.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        bw.Write(pcm16.Length);
        bw.Write(pcm16);
    }

    private void CaptureLoop()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr waveFmtPtr = IntPtr.Zero;

        try
        {
            var enumType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (enumType == null) return;
            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator == null) return;

            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device);
            if (hr != 0 || device == null) return;

            Guid iidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            hr = device.Activate(ref iidAudioClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj);
            if (hr != 0) return;
            audioClient = (IAudioClient)clientObj;

            hr = audioClient.GetMixFormat(out waveFmtPtr);
            if (hr != 0 || waveFmtPtr == IntPtr.Zero) return;

            var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(waveFmtPtr);
            SampleRate = fmt.nSamplesPerSec;
            Channels = Math.Clamp((int)fmt.nChannels, 1, 2);
            bool isFloat = fmt.wFormatTag == 3 || (fmt.wFormatTag == 0xFFFE && fmt.wBitsPerSample == 32);
            int srcChannels = fmt.nChannels;
            int srcBytesPerSample = fmt.wBitsPerSample / 8;

            long hnsDuration = 10_000_000; // 1s buffer
            hr = audioClient.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK,
                hnsDuration,
                0,
                waveFmtPtr,
                IntPtr.Zero);
            if (hr != 0) return;

            Guid iidCapture = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
            hr = audioClient.GetService(ref iidCapture, out object capObj);
            if (hr != 0) return;
            captureClient = (IAudioCaptureClient)capObj;

            hr = audioClient.Start();
            if (hr != 0) return;
            HasAudio = true;

            while (!_stopRequested)
            {
                Thread.Sleep(15);
                if (_paused) continue;

                while (captureClient.GetNextPacketSize(out int packetFrames) == 0 && packetFrames > 0)
                {
                    if (captureClient.GetBuffer(out IntPtr dataPtr, out int numFrames, out int flags, out _, out _) != 0)
                        break;

                    try
                    {
                        if (numFrames > 0)
                        {
                            byte[] converted = ConvertToPcm16(
                                dataPtr,
                                numFrames,
                                srcChannels,
                                Channels,
                                srcBytesPerSample,
                                isFloat,
                                (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0);

                            lock (_lock)
                            {
                                _pcmBuffer.Write(converted, 0, converted.Length);
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }
                }
            }

            audioClient.Stop();
        }
        catch
        {
            // 无音频设备或权限受限时静默降级
        }
        finally
        {
            if (waveFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(waveFmtPtr);
            if (captureClient != null) Marshal.ReleaseComObject(captureClient);
            if (audioClient != null) Marshal.ReleaseComObject(audioClient);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static byte[] ConvertToPcm16(
        IntPtr dataPtr,
        int frames,
        int srcChannels,
        int dstChannels,
        int srcBytesPerSample,
        bool isFloat,
        bool silent)
    {
        byte[] outBytes = new byte[frames * dstChannels * 2];
        if (silent || dataPtr == IntPtr.Zero) return outBytes;

        int srcFrameBytes = srcChannels * srcBytesPerSample;
        byte[] raw = new byte[frames * srcFrameBytes];
        Marshal.Copy(dataPtr, raw, 0, raw.Length);

        for (int f = 0; f < frames; f++)
        {
            int srcFrameOff = f * srcFrameBytes;
            for (int c = 0; c < dstChannels; c++)
            {
                int sc = Math.Min(c, srcChannels - 1);
                int sOff = srcFrameOff + sc * srcBytesPerSample;
                short sample16 = 0;

                if (isFloat && srcBytesPerSample == 4)
                {
                    float val = BitConverter.ToSingle(raw, sOff);
                    sample16 = (short)Math.Clamp(val * 32767f, -32768f, 32767f);
                }
                else if (srcBytesPerSample == 2)
                {
                    sample16 = BitConverter.ToInt16(raw, sOff);
                }

                int dOff = (f * dstChannels + c) * 2;
                outBytes[dOff] = (byte)(sample16 & 0xFF);
                outBytes[dOff + 1] = (byte)((sample16 >> 8) & 0xFF);
            }
        }

        return outBytes;
    }

    public void Dispose()
    {
        _stopRequested = true;
        _thread?.Join(500);
        _pcmBuffer.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
        int GetBufferSize(out uint pNumBufferFrames);
        int GetStreamLatency(out long phnsLatency);
        int GetCurrentPadding(out uint pNumPaddingFrames);
        int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        int GetMixFormat(out IntPtr ppDeviceFormat);
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr eventHandle);
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr ppData, out int pNumFramesToRead, out int pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        int ReleaseBuffer(int NumFramesRead);
        int GetNextPacketSize(out int pNumFramesInNextPacket);
    }
}
