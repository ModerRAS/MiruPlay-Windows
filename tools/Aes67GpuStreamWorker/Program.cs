using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Aes67MimoReference;

namespace Aes67GpuStreamWorker;

public static class Program
{
    private const int Magic = 0x4D494D4F; // MIMO
    private const int Version = 1;

    public static int Main(string[] args)
    {
        try
        {
            var o = Parse(args);
            string pipeName = Get(o, "pipe", null) ?? throw new ArgumentException("--pipe required");
            int p = int.Parse(Get(o, "p", "32768")!);
            int q = int.Parse(Get(o, "q", "4")!);
            int length = int.Parse(Get(o, "length", "625001")!);
            int channels = int.Parse(Get(o, "channels", "16")!);
            if (channels < 1 || channels > 16) throw new ArgumentException("--channels must be 1..16");
            string tapsMode = Get(o, "taps", "dense")!;
            string? gpuDevice = Get(o, "gpu-device", null);
            if (string.IsNullOrWhiteSpace(gpuDevice)) gpuDevice = null;
            string shaderDir = Get(o, "shader-dir", Path.Combine(AppContext.BaseDirectory, "Shaders"))!;
            string spv = Path.Combine(shaderDir, "spv");
            if (!Directory.Exists(spv)) spv = shaderDir;

            var sw = Stopwatch.StartNew();
            // Optional case-insensitive device-name substring; no match is an error (never silently fall back).
            using var ctx = VulkanContext.Create(gpuDevice, verbose: false);
            var cfg = new GpuFirConfig(p, q, length);
            using var eng = new GpuFirEngine(cfg, ctx, spv);
            Func<int, int, float> taps = tapsMode switch
            {
                "dense" => TapGenerators.Dense(length),
                "identity" => (path, k) => TapGenerators.Identity(path, k, (length - 1) / 2),
                _ => throw new ArgumentException("--taps must be dense or identity"),
            };
            double initMs = eng.InitializeCoefficients(taps);
            eng.ClearHistory();
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 1 << 20, 1 << 20);
            Console.Error.WriteLine($"WORKER_READY device={eng.DeviceName} P={p} Q={q} L={length} K={eng.K} D={eng.Delay} Dq={eng.Delay / p} Dr={eng.Delay % p} taps={tapsMode} channels={channels} initMs={sw.Elapsed.TotalMilliseconds:F0} H_MiB={eng.HBytes / 1048576.0:F1} X_MiB={eng.XBytes / 1048576.0:F1} alloc_MiB={eng.TotalAllocatedBytes / 1048576.0:F1}");
            Console.Error.Flush();
            pipe.WaitForConnection();
            var pipeRead = pipe;
            // BufferedStream owns read buffering but not the pipe; flush not needed for reads.
            using var output = new BufferedStream(pipe, 1 << 20);

            var banner = new byte[24];
            WriteI32(banner, 0, Magic); WriteI32(banner, 4, Version);
            WriteI32(banner, 8, p); WriteI32(banner, 12, q); WriteI32(banner, 16, length); WriteI32(banner, 20, eng.Delay);
            output.Write(banner); output.Flush();

            const int EngineChannels = 16;
            int ch = channels, span = (q + 1) * p;
            int Dq = eng.Delay / p, Dr = eng.Delay % p;
            byte[] inBuf = new byte[checked(ch * span * 4)];
            float[] outBuf = new float[checked((q - 1) * p * ch)];
            byte[] respHdr = new byte[36];
            byte[] cmdBuf = new byte[4];
            byte[] body = new byte[24];
            long jobs = 0;

            while (true)
            {
                if (!ReadExact(pipeRead, cmdBuf, 4, true)) break;
                int cmd = BinaryPrimitives.ReadInt32LittleEndian(cmdBuf);
                if (cmd == 1)
                {
                    ReadExact(pipeRead, body, 24, false);
                    ulong gen = BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(0, 8));
                    ulong jobId = BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(8, 8));
                    int m0 = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(16, 4));
                    int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(20, 4));
                    if (sampleCount != span) throw new InvalidDataException($"expected window {span}, got {sampleCount}");
                    ReadExact(pipeRead, inBuf, inBuf.Length, false);
                    var dst = eng.InputView;
                    if (dst.Length != span * EngineChannels) throw new InvalidDataException("engine input span mismatch");
                    if (ch == EngineChannels)
                    {
                        inBuf.AsSpan().CopyTo(MemoryMarshal.AsBytes(dst));
                    }
                    else
                    {
                        // Upstream FIR remains the full 16x16 baseline; embedded
                        // AO layouts (e.g. 7.1 for merged ao_aes67) use the first
                        // ch lanes and zero the unused lanes.
                        dst.Clear();
                        var wire = MemoryMarshal.Cast<byte, float>(inBuf.AsSpan());
                        for (int s = 0; s < span; s++)
                            for (int c = 0; c < ch; c++)
                                dst[s * EngineChannels + c] = wire[s * ch + c];
                    }

                    var totalSw = Stopwatch.StartNew();
                    var gpuSw = Stopwatch.StartNew();
                    eng.ProcessBatch(m0);
                    ctx.WaitIdle();
                    double gpuMs = gpuSw.Elapsed.TotalMilliseconds;

                    long jStart = (long)m0 - Dq;
                    long jEnd = jStart + q - 2;
                    int startBlock = (int)Math.Max(0, jStart);
                    int blocks = jEnd >= startBlock ? (int)(jEnd - startBlock + 1) : 0;
                    int outSamples = blocks * p;
                    if (outSamples > outBuf.Length) throw new InvalidOperationException("output buffer too small");
                    if (outSamples > 0)
                    {
                        var y = eng.OutputView;
                        int w = 0;
                        for (int b = 0; b < blocks; b++)
                        {
                            long j = (long)startBlock + b;
                            int q0 = (int)(j + Dq - m0);
                            int q1 = q0 + 1;
                            for (int n = 0; n < p; n++)
                            {
                                int pos = n + Dr;
                                int qq = pos < p ? q0 : q1;
                                int off = pos < p ? pos : pos - p;
                                int baseOff = (qq * EngineChannels) * p + off;
                                for (int c = 0; c < ch; c++)
                                    outBuf[w++] = y[baseOff + c * p];
                            }
                        }
                    }
                    double totalMs = totalSw.Elapsed.TotalMilliseconds;
                    WriteI32(respHdr, 0, 0);
                    WriteU64(respHdr, 4, gen);
                    WriteU64(respHdr, 12, jobId);
                    WriteI32(respHdr, 20, startBlock);
                    WriteI32(respHdr, 24, outSamples);
                    WriteI32(respHdr, 28, (int)Math.Round(gpuMs * 100));
                    WriteI32(respHdr, 32, (int)Math.Round(totalMs * 100));
                    output.Write(respHdr);
                    if (outSamples > 0)
                        output.Write(MemoryMarshal.AsBytes(outBuf.AsSpan(0, outSamples * ch)));
                    output.Flush();
                    jobs++;
                    Console.Error.WriteLine($"JOB n={jobs} gen={gen} id={jobId} m0={m0} startBlock={startBlock} outSamples={outSamples} gpuMs={gpuMs:F2} totalMs={totalMs:F2} rssMiB={Environment.WorkingSet / 1048576.0:F1}");
                    if ((jobs & 7) == 0) Console.Error.Flush();
                }
                else if (cmd == 2)
                {
                    ReadExact(pipeRead, body, 8, false);
                    ulong gen = BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(0, 8));
                    eng.ClearHistory();
                    var ack = new byte[16];
                    WriteI32(ack, 0, 0); WriteI32(ack, 4, 0); WriteU64(ack, 8, gen);
                    output.Write(ack); output.Flush();
                    Console.Error.WriteLine($"RESET gen={gen} clearMs=history-cleared jobs={jobs}");
                    Console.Error.Flush();
                }
                else if (cmd == 3)
                {
                    Console.Error.WriteLine($"QUIT jobs={jobs}");
                    break;
                }
                else throw new InvalidDataException("unknown command " + cmd);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WORKER_ERROR " + ex);
            Console.Error.Flush();
            return 1;
        }
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--") || i + 1 >= args.Length) throw new ArgumentException("bad args");
            d[args[i][2..]] = args[++i];
        }
        return d;
    }
    private static string? Get(Dictionary<string, string> d, string k, string? def) => d.TryGetValue(k, out var v) ? v : def;
    private static void WriteI32(byte[] b, int off, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(off), v);
    private static void WriteU64(byte[] b, int off, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(off), v);

    private static bool ReadExact(Stream s, byte[] buf, int count, bool allowEof)
    {
        int got = 0;
        while (got < count)
        {
            int n = s.Read(buf, got, count - got);
            if (n == 0)
            {
                if (allowEof && got == 0) return false;
                throw new EndOfStreamException($"got {got}/{count}");
            }
            got += n;
        }
        return true;
    }
}
