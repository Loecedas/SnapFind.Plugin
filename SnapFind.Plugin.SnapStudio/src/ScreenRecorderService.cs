using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace SnapFind.Plugin.SnapStudio;

internal sealed record RecordingProfile(
    string Format,
    string Quality,
    int TargetFps,
    double ScaleFactor,
    uint VideoBitrate,
    AudioEncodingQuality AudioQuality)
{
    public static RecordingProfile Create(string? format, string? quality)
    {
        string fmt = SnapStudioConfig.NormalizeVideoFormat(format);
        string q = SnapStudioConfig.NormalizeVideoQuality(quality);

        if (fmt == "gif")
        {
            return q switch
            {
                "medium" => new RecordingProfile("gif", "medium", 10, 0.75, 0, AudioEncodingQuality.Medium),
                "low" => new RecordingProfile("gif", "low", 6, 0.50, 0, AudioEncodingQuality.Low),
                _ => new RecordingProfile("gif", "high", 15, 1.0, 0, AudioEncodingQuality.High)
            };
        }

        if (fmt == "mp3")
        {
            return q switch
            {
                "medium" => new RecordingProfile("mp3", "medium", 0, 1.0, 0, AudioEncodingQuality.Medium),
                "low" => new RecordingProfile("mp3", "low", 0, 1.0, 0, AudioEncodingQuality.Low),
                _ => new RecordingProfile("mp3", "high", 0, 1.0, 0, AudioEncodingQuality.High)
            };
        }

        return q switch
        {
            "medium" => new RecordingProfile("mp4", "medium", 24, 0.75, 3_500_000, AudioEncodingQuality.Medium),
            "low" => new RecordingProfile("mp4", "low", 15, 0.50, 1_500_000, AudioEncodingQuality.Low),
            _ => new RecordingProfile("mp4", "high", 30, 1.0, 8_000_000, AudioEncodingQuality.High)
        };
    }
}

internal sealed class ScreenRecorderSession : IDisposable
{
    private readonly int _physX;
    private readonly int _physY;
    private readonly int _physW;
    private readonly int _physH;
    private readonly RecordingProfile _profile;
    private readonly bool _captureAudio;

    private readonly string _tempRawFramesPath;
    private FileStream? _rawFrameStream;
    private WasapiLoopbackRecorder? _audioRecorder;
    private Thread? _captureThread;
    private volatile bool _stopRequested;
    private volatile bool _paused;
    private readonly Stopwatch _elapsedWatch = new();
    private readonly List<long> _frameTimestampsMs = new();
    private bool _captureStopped;
    private byte[] _capturedPcm16 = Array.Empty<byte>();
    private int _capturedSampleRate = 48000;
    private int _capturedChannels = 2;

    public int FrameCount { get; private set; }
    public TimeSpan Elapsed => _elapsedWatch.Elapsed;

    public ScreenRecorderSession(int physX, int physY, int physW, int physH, RecordingProfile profile, bool captureAudio)
    {
        _physX = physX;
        _physY = physY;
        _physW = Math.Max(32, physW & ~1);
        _physH = Math.Max(32, physH & ~1);
        _profile = profile;
        _captureAudio = captureAudio || profile.Format == "mp3";
        _tempRawFramesPath = Path.Combine(Path.GetTempPath(), $"snapstudio_rec_{Guid.NewGuid():N}.raw");
    }

    public void Start()
    {
        if (_profile.Format != "mp3")
        {
            _rawFrameStream = new FileStream(_tempRawFramesPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        }

        if (_captureAudio)
        {
            _audioRecorder = new WasapiLoopbackRecorder();
            _audioRecorder.TryStart();
        }

        _elapsedWatch.Start();
        if (_profile.Format != "mp3")
        {
            _captureThread = new Thread(VideoCaptureLoop)
            {
                IsBackground = true,
                Name = "SnapStudio-ScreenRecorder"
            };
            _captureThread.Start();
        }
    }

    public void TogglePause(bool paused)
    {
        _paused = paused;
        if (paused) _elapsedWatch.Stop();
        else _elapsedWatch.Start();
        _audioRecorder?.SetPaused(paused);
    }

    private void VideoCaptureLoop()
    {
        int intervalMs = Math.Max(16, 1000 / Math.Max(1, _profile.TargetFps));
        var sw = Stopwatch.StartNew();
        byte[] frameBuffer = new byte[_physW * _physH * 4];

        while (!_stopRequested)
        {
            long frameStart = sw.ElapsedMilliseconds;
            if (!_paused && _rawFrameStream != null)
            {
                try
                {
                    ScreenCaptureService.CaptureRegionPixelsInto(_physX, _physY, _physW, _physH, frameBuffer);
                    _rawFrameStream.Write(frameBuffer, 0, frameBuffer.Length);
                    _frameTimestampsMs.Add(_elapsedWatch.ElapsedMilliseconds);
                    FrameCount++;
                }
                catch
                {
                    // 忽略瞬时抓屏异常
                }
            }

            long spent = sw.ElapsedMilliseconds - frameStart;
            int wait = (int)Math.Max(4, intervalMs - spent);
            Thread.Sleep(wait);
        }
    }

    public void StopCapture()
    {
        if (_captureStopped) return;
        _captureStopped = true;
        _stopRequested = true;
        _elapsedWatch.Stop();
        _captureThread?.Join(2000);
        _rawFrameStream?.Dispose();
        _rawFrameStream = null;

        if (_audioRecorder != null)
        {
            _capturedPcm16 = _audioRecorder.StopAndGetPcm16(out _capturedSampleRate, out _capturedChannels);
            _audioRecorder.Dispose();
            _audioRecorder = null;
        }
    }

    public async Task ExportAsync(string outputPath, RecordingProfile? overrideProfile = null)
    {
        StopCapture();
        var activeProfile = overrideProfile ?? _profile;

        byte[] pcm16 = _capturedPcm16;
        int sampleRate = _capturedSampleRate;
        int channels = _capturedChannels;

        if (activeProfile.Format == "gif")
        {
            await Task.Run(() => ExportGif(outputPath, activeProfile)).ConfigureAwait(false);
        }
        else if (activeProfile.Format == "mp3")
        {
            await ExportMp3Async(outputPath, activeProfile, pcm16, sampleRate, channels).ConfigureAwait(false);
        }
        else
        {
            await ExportMp4Async(outputPath, activeProfile, pcm16, sampleRate, channels).ConfigureAwait(false);
        }
    }

    private void ExportGif(string outputPath, RecordingProfile activeProfile)
    {
        if (!File.Exists(_tempRawFramesPath) || _frameTimestampsMs.Count == 0)
            throw new InvalidOperationException("No video frames were captured.");

        int srcStride = _physW * 4;
        int frameBytes = srcStride * _physH;
        double scale = activeProfile.ScaleFactor;
        int outW = Math.Max(16, (int)Math.Round(_physW * scale));
        int outH = Math.Max(16, (int)Math.Round(_physH * scale));

        var encoder = new GifBitmapEncoder();
        byte[] buf = new byte[frameBytes];
        int frameStep = Math.Max(1, _profile.TargetFps / Math.Max(1, activeProfile.TargetFps));

        using (var fs = File.OpenRead(_tempRawFramesPath))
        {
            int count = _frameTimestampsMs.Count;
            for (int i = 0; i < count; i++)
            {
                int read = fs.Read(buf, 0, frameBytes);
                if (read < frameBytes) break;
                if (i % frameStep != 0) continue;

                BitmapSource bmp = BitmapSource.Create(_physW, _physH, 96, 96, PixelFormats.Bgra32, null, buf, srcStride);
                if (Math.Abs(scale - 1.0) > 0.01)
                {
                    bmp = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
                }
                bmp.Freeze();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
            }
        }

        using var ms = new MemoryStream();
        encoder.Save(ms);
        byte[] gifBytes = InjectGifLoopAndDelay(ms.ToArray(), Math.Max(2, 100 / Math.Max(1, activeProfile.TargetFps)));
        File.WriteAllBytes(outputPath, gifBytes);
    }

    internal static byte[] InjectGifLoopAndDelay(byte[] rawGif, int delayCentiseconds)
    {
        if (rawGif.Length < 14) return rawGif;

        // 注入 NETSCAPE2.0 无限循环扩展块，并替换每帧 Graphic Control Extension 的延迟时间
        byte lo = (byte)(delayCentiseconds & 0xFF);
        byte hi = (byte)((delayCentiseconds >> 8) & 0xFF);

        using var outMs = new MemoryStream(rawGif.Length + 32);
        // Header (6) + Logical Screen Descriptor (7)
        int pos = 13;
        byte packed = rawGif[10];
        if ((packed & 0x80) != 0)
        {
            int gctSize = 3 * (1 << ((packed & 0x07) + 1));
            pos += gctSize;
        }

        if (pos > rawGif.Length) return rawGif;
        outMs.Write(rawGif, 0, pos);

        // 写入 NETSCAPE2.0 Application Extension
        byte[] netscapeExt =
        {
            0x21, 0xFF, 0x0B,
            (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E',
            (byte)'2', (byte)'.', (byte)'0',
            0x03, 0x01, 0x00, 0x00, 0x00
        };
        outMs.Write(netscapeExt, 0, netscapeExt.Length);

        // 复制剩余数据并更新 GCE (0x21 0xF9 0x04) 中的 delay 字段
        int i = pos;
        while (i < rawGif.Length)
        {
            if (i + 7 < rawGif.Length && rawGif[i] == 0x21 && rawGif[i + 1] == 0xF9 && rawGif[i + 2] == 0x04)
            {
                outMs.Write(rawGif, i, 4);
                outMs.WriteByte(lo);
                outMs.WriteByte(hi);
                outMs.Write(rawGif, i + 6, 2);
                i += 8;
            }
            else
            {
                outMs.WriteByte(rawGif[i]);
                i++;
            }
        }

        return outMs.ToArray();
    }

    private async Task ExportMp3Async(string outputPath, RecordingProfile activeProfile, byte[] pcm16, int sampleRate, int channels)
    {
        if (pcm16.Length == 0)
            throw new InvalidOperationException(SnapStudioPlugin.L("未采集到系统音频数据。", "No system audio data was captured."));

        string tempWav = Path.Combine(Path.GetTempPath(), $"snapstudio_aud_{Guid.NewGuid():N}.wav");
        try
        {
            WasapiLoopbackRecorder.WriteWavFile(tempWav, pcm16, sampleRate, channels);
            StorageFile srcFile = await StorageFile.GetFileFromPathAsync(tempWav);
            File.Create(outputPath).Dispose();
            StorageFile dstFile = await StorageFile.GetFileFromPathAsync(outputPath);

            var profile = MediaEncodingProfile.CreateMp3(activeProfile.AudioQuality);
            var transcoder = new MediaTranscoder();
            var prep = await transcoder.PrepareFileTranscodeAsync(srcFile, dstFile, profile);
            if (!prep.CanTranscode)
                throw new InvalidOperationException($"MP3 transcode unavailable: {prep.FailureReason}");

            await prep.TranscodeAsync();
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }

    private async Task ExportMp4Async(string outputPath, RecordingProfile activeProfile, byte[] pcm16, int sampleRate, int channels)
    {
        if (!File.Exists(_tempRawFramesPath) || _frameTimestampsMs.Count == 0)
            throw new InvalidOperationException("No video frames were captured.");

        int outW = Math.Max(32, ((int)Math.Round(_physW * activeProfile.ScaleFactor)) & ~1);
        int outH = Math.Max(32, ((int)Math.Round(_physH * activeProfile.ScaleFactor)) & ~1);
        int srcFrameBytes = _physW * _physH * 4;

        var videoProps = VideoEncodingProperties.CreateUncompressed(
            MediaEncodingSubtypes.Bgra8,
            (uint)_physW,
            (uint)_physH);
        videoProps.FrameRate.Numerator = (uint)_profile.TargetFps;
        videoProps.FrameRate.Denominator = 1;

        var videoDesc = new VideoStreamDescriptor(videoProps);
        MediaStreamSource mss;

        bool hasAudio = _captureAudio && pcm16.Length >= sampleRate * channels * 2 / 4;
        AudioStreamDescriptor? audioDesc = null;
        if (hasAudio)
        {
            var audioProps = AudioEncodingProperties.CreatePcm((uint)sampleRate, (uint)channels, 16);
            audioDesc = new AudioStreamDescriptor(audioProps);
            mss = new MediaStreamSource(videoDesc, audioDesc);
        }
        else
        {
            mss = new MediaStreamSource(videoDesc);
        }

        TimeSpan totalDuration = _frameTimestampsMs[^1] > 0
            ? TimeSpan.FromMilliseconds(_frameTimestampsMs[^1] + (1000 / Math.Max(1, _profile.TargetFps)))
            : TimeSpan.FromSeconds(1);
        mss.Duration = totalDuration;
        mss.CanSeek = false;

        using var rawFs = File.OpenRead(_tempRawFramesPath);
        int videoIndex = 0;
        int audioOffset = 0;
        int audioBytesPerChunk = sampleRate * channels * 2 / 10; // 100ms chunk

        mss.SampleRequested += (_, args) =>
        {
            if (ReferenceEquals(args.Request.StreamDescriptor, videoDesc))
            {
                if (videoIndex >= _frameTimestampsMs.Count)
                {
                    args.Request.Sample = null;
                    return;
                }

                byte[] buf = new byte[srcFrameBytes];
                int read = rawFs.Read(buf, 0, srcFrameBytes);
                if (read < srcFrameBytes)
                {
                    args.Request.Sample = null;
                    return;
                }

                long tsMs = _frameTimestampsMs[videoIndex];
                long nextTsMs = (videoIndex + 1 < _frameTimestampsMs.Count)
                    ? _frameTimestampsMs[videoIndex + 1]
                    : tsMs + (1000 / Math.Max(1, _profile.TargetFps));
                long durMs = Math.Max(16, nextTsMs - tsMs);

                // MediaFoundation H.264/ColorConverter MFT 将未压缩 BGRA8 默认视为自下而上 (bottom-up)，
                // 将 top-down 抓屏像素垂直翻转后传入，输出视频方向才正确正立。
                FlipVerticalInPlace(buf, _physW, _physH);

                var sample = MediaStreamSample.CreateFromBuffer(buf.AsBuffer(), TimeSpan.FromMilliseconds(tsMs));
                sample.Duration = TimeSpan.FromMilliseconds(durMs);
                videoIndex++;
                args.Request.Sample = sample;
            }
            else if (audioDesc != null && ReferenceEquals(args.Request.StreamDescriptor, audioDesc))
            {
                if (audioOffset >= pcm16.Length)
                {
                    args.Request.Sample = null;
                    return;
                }

                int len = Math.Min(audioBytesPerChunk, pcm16.Length - audioOffset);
                byte[] chunk = new byte[len];
                System.Buffer.BlockCopy(pcm16, audioOffset, chunk, 0, len);

                double startSec = (double)audioOffset / (sampleRate * channels * 2);
                double durSec = (double)len / (sampleRate * channels * 2);
                var sample = MediaStreamSample.CreateFromBuffer(chunk.AsBuffer(), TimeSpan.FromSeconds(startSec));
                sample.Duration = TimeSpan.FromSeconds(durSec);
                audioOffset += len;
                args.Request.Sample = sample;
            }
        };

        File.Create(outputPath).Dispose();
        StorageFile dstFile = await StorageFile.GetFileFromPathAsync(outputPath);
        using var dstStream = await dstFile.OpenAsync(FileAccessMode.ReadWrite);

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Video.Width = (uint)outW;
        profile.Video.Height = (uint)outH;
        profile.Video.Bitrate = activeProfile.VideoBitrate;
        profile.Video.FrameRate.Numerator = (uint)activeProfile.TargetFps;
        profile.Video.FrameRate.Denominator = 1;
        if (!hasAudio) profile.Audio = null;

        var transcoder = new MediaTranscoder();
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, dstStream, profile);
        if (!prep.CanTranscode)
            throw new InvalidOperationException($"MP4 transcode unavailable: {prep.FailureReason}");

        await prep.TranscodeAsync();
    }

    internal static void FlipVerticalInPlace(byte[] bgra, int width, int height)
    {
        int stride = width * 4;
        byte[] rowTmp = new byte[stride];
        for (int y = 0; y < height / 2; y++)
        {
            int topOff = y * stride;
            int botOff = (height - 1 - y) * stride;
            System.Buffer.BlockCopy(bgra, topOff, rowTmp, 0, stride);
            System.Buffer.BlockCopy(bgra, botOff, bgra, topOff, stride);
            System.Buffer.BlockCopy(rowTmp, 0, bgra, botOff, stride);
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        _captureThread?.Join(1000);
        _rawFrameStream?.Dispose();
        _audioRecorder?.Dispose();
        try { if (File.Exists(_tempRawFramesPath)) File.Delete(_tempRawFramesPath); } catch { }
    }
}
