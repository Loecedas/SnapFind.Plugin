using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.TableOcr;

/// <summary>
/// 短命独立子进程客户端：将 SLANet ONNX 推理隔离到独立进程，
/// 5 秒空闲后自动退出，由 OS 100% 回收 onnxruntime.dll 与模型权重，主进程零 AI 残留。
/// </summary>
internal sealed class TableOcrWorkerClient : IDisposable
{
    private readonly object _lock = new();
    private Process? _process;
    private bool _disposed;

    private sealed class WorkerRequestMeta
    {
        public string ModelPath { get; set; } = string.Empty;
        public IReadOnlyList<OcrTextBlock> Blocks { get; set; } = Array.Empty<OcrTextBlock>();
    }

    private sealed class WorkerResponse
    {
        public bool Ok { get; set; }
        public List<List<string>>? Matrix { get; set; }
    }

    public bool TryReconstruct(
        string modelPath,
        byte[] pngImage,
        IReadOnlyList<OcrTextBlock> blocks,
        out List<List<string>>? matrix)
    {
        matrix = null;
        if (string.IsNullOrWhiteSpace(modelPath) || pngImage == null || pngImage.Length == 0 || blocks == null || blocks.Count == 0)
            return false;

        string? workerExe = ResolveWorkerExePath();
        if (workerExe == null)
            return false;

        lock (_lock)
        {
            if (_disposed) return false;

            try
            {
                Process proc = EnsureProcessLocked(workerExe);
                Stream stdin = proc.StandardInput.BaseStream;
                Stream stdout = proc.StandardOutput.BaseStream;

                byte[] metaBytes = JsonSerializer.SerializeToUtf8Bytes(new WorkerRequestMeta
                {
                    ModelPath = modelPath,
                    Blocks = blocks
                });

                WriteInt32(stdin, metaBytes.Length);
                stdin.Write(metaBytes, 0, metaBytes.Length);
                WriteInt32(stdin, pngImage.Length);
                stdin.Write(pngImage, 0, pngImage.Length);
                stdin.Flush();

                if (!TryReadInt32(stdout, out int respLen) || respLen <= 0 || respLen > 32 * 1024 * 1024)
                {
                    ResetProcessLocked();
                    return false;
                }

                byte[] respBytes = ReadExact(stdout, respLen);
                if (respBytes.Length != respLen)
                {
                    ResetProcessLocked();
                    return false;
                }

                var resp = JsonSerializer.Deserialize<WorkerResponse>(respBytes);
                if (resp != null && resp.Ok && resp.Matrix != null)
                {
                    matrix = resp.Matrix;
                    return true;
                }
                return false;
            }
            catch
            {
                ResetProcessLocked();
                return false;
            }
        }
    }

    private Process EnsureProcessLocked(string workerExe)
    {
        if (_process != null && !_process.HasExited)
            return _process;

        ResetProcessLocked();

        var psi = new ProcessStartInfo
        {
            FileName = workerExe,
            Arguments = $"--host-base \"{AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false
        };

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start TableOcr Worker.");
        return _process;
    }

    private void ResetProcessLocked()
    {
        if (_process != null)
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch { }
            try { _process.Dispose(); } catch { }
            _process = null;
        }
    }

    private static string? ResolveWorkerExePath()
    {
        string? pluginDir = Path.GetDirectoryName(typeof(TableOcrWorkerClient).Assembly.Location);
        if (string.IsNullOrEmpty(pluginDir)) return null;
        string candidate = Path.Combine(pluginDir, "SnapFind.Plugin.TableOcr.Worker.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static void WriteInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static bool TryReadInt32(Stream s, out int value)
    {
        Span<byte> buf = stackalloc byte[4];
        int read = 0;
        while (read < 4)
        {
            int n = s.Read(buf.Slice(read));
            if (n <= 0)
            {
                value = 0;
                return false;
            }
            read += n;
        }
        value = BinaryPrimitives.ReadInt32LittleEndian(buf);
        return true;
    }

    private static byte[] ReadExact(Stream s, int count)
    {
        byte[] buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read == count ? buf : Array.Empty<byte>();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            ResetProcessLocked();
        }
    }
}
