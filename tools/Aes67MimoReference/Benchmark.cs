using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Aes67MimoReference;

public sealed record BenchmarkOptions(
    int[] PartitionP,
    int[] QValues,
    int Length = 625001,
    int Warmup = 2,
    int Batches = 16,
    string? Device = null,
    uint Seed = 0x5EED1234U,
    string? CsvPath = null);

public static class BenchmarkRunner
{
    private static float BenchSample(int channel, long sample)
    {
        uint v = (uint)(sample + channel * 131);
        v = v * 1664525U + 1013904223U;
        return ((v >> 9) & 0xFFFF) / 32767.5f - 1.0f;
    }

    public static int Run(BenchmarkOptions options)
    {
        using var ctx = VulkanContext.Create(options.Device, verbose: true);
        Console.WriteLine($"Device: {ctx.DeviceName} | {ctx.DeviceType} | Vulkan API {ctx.ApiVersion} | 48 kHz, 16x16, L={options.Length} taps/path");
        string csvHeader = "P,Q,L,K,H_MiB,X_MiB,Work_MiB,Alloc_MiB,InitMs,Batches,AudioSecPerBatch,HostFillMeanMs,HostCopyMeanMs,ProcessMedianMs,ProcessP95Ms,ProcessMaxMs,TotalMeanMs,TotalMedianMs,TotalP95Ms,TotalMinMs,TotalMaxMs,RealtimeX,WorstCaseRealtimeX";
        if (!string.IsNullOrEmpty(options.CsvPath))
        {
            bool exists = File.Exists(options.CsvPath);
            if (!exists) File.WriteAllText(options.CsvPath, csvHeader + Environment.NewLine, Encoding.UTF8);
        }
        int failures = 0;
        foreach (int p in options.PartitionP)
        {
            foreach (int q in options.QValues)
            {
                if (q is not (1 or 2 or 4 or 8))
                {
                    Console.WriteLine($"SKIP P={p} Q={q}: supported Q are 1,2,4,8.");
                    failures++;
                    continue;
                }
                try
                {
                    if (!RunOne(ctx, p, q, options)) failures++;
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.WriteLine($"FAIL P={p} Q={q}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static bool RunOne(VulkanContext ctx, int p, int q, BenchmarkOptions options)
    {
        int length = options.Length;
        var config = new GpuFirConfig(p, q, length);
        var swInit = Stopwatch.StartNew();
        using var engine = new GpuFirEngine(config, ctx);
        double initMs = engine.InitializeCoefficients((path, k) => TapGenerators.DenseUnit(path, k, length, options.Seed));
        swInit.Stop();
        int outFloats = checked(q * 16 * p);
        var hostOutput = new float[outFloats];
        int m0 = 0;
        // Prime the full K-block FDL history with real input so measured batches
        // are in steady state (every r contributes a populated input spectrum).
        int preRollBatches = (engine.K + q - 1) / q;
        for (int b = 0; b < preRollBatches; b++)
        {
            engine.FillInput(m0, BenchSample);
            engine.ProcessBatch(m0);
            m0 += q;
        }
        for (int w = 0; w < options.Warmup; w++)
        {
            engine.FillInput(m0, BenchSample);
            engine.ProcessBatch(m0);
            engine.CopyOutput(hostOutput);
            m0 += q;
        }
        var totalMs = new double[options.Batches];
        var processMs = new double[options.Batches];
        var fillMs = new double[options.Batches];
        var copyMs = new double[options.Batches];
        for (int i = 0; i < options.Batches; i++)
        {
            var sw = Stopwatch.StartNew();
            engine.FillInput(m0, BenchSample);
            fillMs[i] = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            engine.ProcessBatch(m0);
            processMs[i] = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            engine.CopyOutput(hostOutput);
            copyMs[i] = sw.Elapsed.TotalMilliseconds;
            sw.Stop();
            totalMs[i] = fillMs[i] + processMs[i] + copyMs[i];
            m0 += q;
        }
        double[] sorted = (double[])totalMs.Clone();
        Array.Sort(sorted);
        double[] sortedProcess = (double[])processMs.Clone();
        Array.Sort(sortedProcess);
        double mean = totalMs.Average();
        double median = Percentile(sorted, 0.50);
        double p95 = Percentile(sorted, 0.95);
        double min = sorted[0], max = sorted[^1];
        double processMedian = Percentile(sortedProcess, 0.50);
        double processP95 = Percentile(sortedProcess, 0.95);
        double processMax = sortedProcess[^1];
        double audioSec = q * p / 48000.0;
        double realtimeX = audioSec / (median / 1000.0);
        double worstRealtimeX = audioSec / (max / 1000.0);
        const double MiB = 1024.0 * 1024.0;
        double hMiB = engine.HBytes / MiB, xMiB = engine.XBytes / MiB, workMiB = engine.WorkBytes / MiB, allocMiB = engine.TotalAllocatedBytes / MiB;
        Console.WriteLine($"P={p} Q={q} K={engine.K} | H={hMiB:F1} MiB X={xMiB:F1} MiB Work={workMiB:F1} MiB Alloc={allocMiB:F1} MiB | init={initMs:F0} ms | batch audio={audioSec:F3}s");
        Console.WriteLine($"  submit->fence+copy: median={processMedian:F2} ms p95={processP95:F2} max={processMax:F2} ms | end-to-end total: median={median:F2} ms p95={p95:F2} max={max:F2} ms | fill mean={fillMs.Average():F2} copy mean={copyMs.Average():F2} ms | RT x{realtimeX:F2} (worst x{worstRealtimeX:F2})");
        double outSq = 0, outMax = 0; long nonFinite = 0;
        foreach (float v in hostOutput)
        {
            if (!float.IsFinite(v)) { nonFinite++; continue; }
            double d = v;
            outSq += d * d;
            if (Math.Abs(v) > outMax) outMax = Math.Abs(v);
        }
        double outRms = Math.Sqrt(outSq / hostOutput.Length);
        Console.WriteLine($"  output sanity (last batch): rms={outRms:F4} peak={outMax:F4} nonFinite={nonFinite}");
        if (nonFinite != 0 || outRms == 0)
        {
            Console.WriteLine("  ERROR: output is non-finite or identically zero.");
            return false;
        }
        if (!string.IsNullOrEmpty(options.CsvPath))
        {
            string row = string.Join(",", new[] {
                p.ToString(CultureInfo.InvariantCulture), q.ToString(CultureInfo.InvariantCulture), length.ToString(CultureInfo.InvariantCulture), engine.K.ToString(CultureInfo.InvariantCulture),
                (engine.HBytes / MiB).ToString("F3", CultureInfo.InvariantCulture), (engine.XBytes / MiB).ToString("F3", CultureInfo.InvariantCulture), (engine.WorkBytes / MiB).ToString("F3", CultureInfo.InvariantCulture), (engine.TotalAllocatedBytes / MiB).ToString("F3", CultureInfo.InvariantCulture),
                initMs.ToString("F2", CultureInfo.InvariantCulture), options.Batches.ToString(CultureInfo.InvariantCulture), audioSec.ToString("F6", CultureInfo.InvariantCulture), fillMs.Average().ToString("F3", CultureInfo.InvariantCulture), copyMs.Average().ToString("F3", CultureInfo.InvariantCulture), processMedian.ToString("F3", CultureInfo.InvariantCulture), processP95.ToString("F3", CultureInfo.InvariantCulture), processMax.ToString("F3", CultureInfo.InvariantCulture), mean.ToString("F3", CultureInfo.InvariantCulture), median.ToString("F3", CultureInfo.InvariantCulture), p95.ToString("F3", CultureInfo.InvariantCulture), min.ToString("F3", CultureInfo.InvariantCulture), max.ToString("F3", CultureInfo.InvariantCulture), realtimeX.ToString("F3", CultureInfo.InvariantCulture), worstRealtimeX.ToString("F3", CultureInfo.InvariantCulture)
            });
            File.AppendAllText(options.CsvPath, row + Environment.NewLine, Encoding.UTF8);
        }
        return true;
    }

    private static double Percentile(double[] sorted, double fraction)
    {
        if (sorted.Length == 1) return sorted[0];
        int index = (int)Math.Ceiling(fraction * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
