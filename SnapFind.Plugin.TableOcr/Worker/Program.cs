using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using SnapFind.Plugin.Abstractions;

namespace SnapFind.Plugin.TableOcr;

internal static class WorkerProgram
{
    private const int IdleExitMs = 5_000;

    private sealed class WorkerRequestMeta
    {
        public string ModelPath { get; set; } = string.Empty;
        public List<OcrTextBlock> Blocks { get; set; } = new();
    }

    private sealed class WorkerResponse
    {
        public bool Ok { get; set; }
        public List<List<string>>? Matrix { get; set; }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string? hostBaseDir = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--host-base")
            {
                hostBaseDir = args[i + 1];
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(hostBaseDir))
        {
            try
            {
                NativeLibrary.SetDllImportResolver(
                    typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly,
                    (libraryName, _, _) =>
                    {
                        if (libraryName.Equals("onnxruntime", StringComparison.OrdinalIgnoreCase))
                        {
                            string hostRapid = Path.Combine(hostBaseDir, "libs", "rapid", "onnxruntime.dll");
                            if (File.Exists(hostRapid) && NativeLibrary.TryLoad(hostRapid, out IntPtr handle))
                                return handle;
                        }
                        return IntPtr.Zero;
                    });
            }
            catch { }
        }

        using var engine = new SlaNetTableEngine();
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var idleTimer = new Timer(_ => Environment.Exit(0), null, IdleExitMs, Timeout.Infinite);

        while (true)
        {
            if (!TryReadInt32(stdin, out int metaLen) || metaLen <= 0 || metaLen > 16 * 1024 * 1024)
                break;

            idleTimer.Change(Timeout.Infinite, Timeout.Infinite);

            byte[] metaBuf = ReadExact(stdin, metaLen);
            if (metaBuf.Length != metaLen) break;

            if (!TryReadInt32(stdin, out int pngLen) || pngLen < 0 || pngLen > 128 * 1024 * 1024)
                break;

            byte[] pngBuf = pngLen > 0 ? ReadExact(stdin, pngLen) : Array.Empty<byte>();
            if (pngBuf.Length != pngLen) break;

            var resp = new WorkerResponse();
            try
            {
                var meta = JsonSerializer.Deserialize<WorkerRequestMeta>(metaBuf);
                if (meta != null && !string.IsNullOrWhiteSpace(meta.ModelPath))
                {
                    resp.Matrix = engine.TryReconstruct(meta.ModelPath, pngBuf, meta.Blocks);
                    resp.Ok = resp.Matrix != null;
                }
            }
            catch
            {
                resp.Ok = false;
            }

            byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
            WriteInt32(stdout, respBytes.Length);
            stdout.Write(respBytes, 0, respBytes.Length);
            stdout.Flush();

            idleTimer.Change(IdleExitMs, Timeout.Infinite);
        }

        return 0;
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

    private static void WriteInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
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
}
