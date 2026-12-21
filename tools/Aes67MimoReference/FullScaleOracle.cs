using System.Diagnostics;
using System.Globalization;

namespace Aes67MimoReference;

/// <summary>
/// Independent float64 oracle for one steady-state FDL block at full 160M-tap scale.
/// It deliberately does not use the GPU FDL engine for reference math.
/// </summary>
public static class FullScaleOracle
{
    public static int Run(int p, int q, int length, uint seed, int? forceM0 = null)
    {
        if (length != 625001) Console.WriteLine($"Note: non-baseline length {length} is supported; output will reflect that length.");
        int n = p * 2;
        int kCount = (length + p - 1) / p;
        int bins = p + 1;
        int delay = (length - 1) / 2;
        int lastBlock = kCount - 1;
        if (forceM0.HasValue) lastBlock = Math.Max(0, Math.Min(forceM0.Value, kCount - 1));
        int inputLength = (lastBlock + 1) * p;
        Console.WriteLine($"Full-scale check: P={p} Q={q} L={length} K={kCount} D={delay}; checking causal block m={lastBlock} against CPU float64; input={inputLength} samples/ch ({inputLength / 48000.0:F1}s)");
        var inputF = TapGenerators.MakeInput(16, inputLength, 0xABCD1234U, 1.0);

        // === GPU output for block lastBlock ===
        float[] gpuBlock;
        using (var ctx = VulkanContext.Create())
        using (var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx))
        {
            var swInit = Stopwatch.StartNew();
            gpu.InitializeCoefficients((path, k) => TapGenerators.DenseUnit(path, k, length, seed));
            swInit.Stop();
            int batches = lastBlock / q + 1;
            var hostOut = new float[q * 16 * p];
            var swRun = Stopwatch.StartNew();
            int m0 = 0;
            for (int b = 0; b < batches; b++)
            {
                gpu.FillInputFromArrays(m0, inputF, inputLength);
                gpu.ProcessBatch(m0);
                if (b == batches - 1) gpu.CopyOutput(hostOut);
                m0 += q;
            }
            swRun.Stop();
            int actualM0 = (batches - 1) * q;
            int qIndex = lastBlock - actualM0;
            gpuBlock = new float[16 * p];
            for (int o = 0; o < 16; o++)
                Array.Copy(hostOut, (qIndex * 16 + o) * p, gpuBlock, o * p, p);
            Console.WriteLine($"  GPU init={swInit.Elapsed.TotalMilliseconds:F0} ms, {batches} batches={swRun.Elapsed.TotalMilliseconds:F0} ms, device={gpu.DeviceName}");
        }

        // === CPU float64 reference ===
        long hCount = (long)kCount * 256 * bins;
        Console.WriteLine($"  CPU oracle arrays: H={(hCount * 16.0 / (1024 * 1024 * 1024)):F2} GiB, X={(hCount / 256 * 16 * 16.0 / (1024 * 1024 * 1024)):F2} GiB");
        var swH = Stopwatch.StartNew();
        var hRe = new double[hCount];
        var hIm = new double[hCount];
        var re = new double[n];
        var im = new double[n];
        for (int path = 0; path < 256; path++)
        {
            for (int r = 0; r < kCount; r++)
            {
                Array.Clear(re);
                Array.Clear(im);
                int baseTap = r * p;
                int count = Math.Min(p, length - baseTap);
                for (int j = 0; j < count; j++) re[j] = TapGenerators.DenseUnit(path, baseTap + j, length, seed);
                CpuFft.Transform(re, im, inverse: false);
                long dstBase = ((long)r * 256 + path) * bins;
                for (int b = 0; b < bins; b++) { hRe[dstBase + b] = re[b]; hIm[dstBase + b] = im[b]; }
            }
        }
        swH.Stop();
        Console.WriteLine($"  CPU H FFTs: {swH.Elapsed.TotalSeconds:F1}s");

        var swX = Stopwatch.StartNew();
        int blocks = lastBlock + 1;
        long xCount = (long)blocks * 16 * bins;
        var xRe = new double[xCount];
        var xIm = new double[xCount];
        for (int l = 0; l < blocks; l++)
        {
            long windowStart = ((long)l - 1) * p;
            for (int ch = 0; ch < 16; ch++)
            {
                var x = inputF[ch];
                for (int j = 0; j < n; j++)
                {
                    long index = windowStart + j;
                    re[j] = index >= 0 && index < inputLength ? x[(int)index] : 0.0;
                    im[j] = 0.0;
                }
                CpuFft.Transform(re, im, inverse: false);
                long dstBase = ((long)l * 16 + ch) * bins;
                for (int b = 0; b < bins; b++) { xRe[dstBase + b] = re[b]; xIm[dstBase + b] = im[b]; }
            }
        }
        swX.Stop();
        Console.WriteLine($"  CPU input FFTs: {swX.Elapsed.TotalSeconds:F1}s");

        var swAcc = Stopwatch.StartNew();
        var reference = new double[16 * p];
        var yRe = new double[bins];
        var yIm = new double[bins];
        int m = lastBlock;
        for (int o = 0; o < 16; o++)
        {
            Array.Clear(yRe);
            Array.Clear(yIm);
            for (int r = 0; r < kCount; r++)
            {
                int l = m - r;
                if (l < 0) continue;
                for (int i = 0; i < 16; i++)
                {
                    long hBase = ((long)r * 256 + o * 16 + i) * bins;
                    long xBase = ((long)l * 16 + i) * bins;
                    for (int b = 0; b < bins; b++)
                    {
                        double hr = hRe[hBase + b], hi = hIm[hBase + b];
                        double xr = xRe[xBase + b], xi = xIm[xBase + b];
                        yRe[b] += hr * xr - hi * xi;
                        yIm[b] += hr * xi + hi * xr;
                    }
                }
            }
            Array.Clear(re);
            Array.Clear(im);
            for (int b = 0; b < bins; b++) { re[b] = yRe[b]; im[b] = yIm[b]; }
            for (int b = 1; b < p; b++) { re[n - b] = yRe[b]; im[n - b] = -yIm[b]; }
            CpuFft.Transform(re, im, inverse: true);
            for (int j = 0; j < p; j++) reference[o * p + j] = re[p + j];
        }
        swAcc.Stop();
        Console.WriteLine($"  CPU MIMO accumulator + IFFT: {swAcc.Elapsed.TotalSeconds:F1}s");

        var stats = ErrorStats.Compare(reference, gpuBlock);
        Console.WriteLine($"  GPU f32 vs CPU f64: {stats.Format()}");
        double signalDbfs = stats.SignalRmsDbfs;
        double relativeDb = stats.RmsDbfs - signalDbfs;
        Console.WriteLine($"  relative RMS error = {relativeDb:F1} dB re signal; sample format floor for this signal ~= {ErrorStats.ToDb(Math.Sqrt(1.0 / 12.0) / Math.Pow(2, 23)):F1} dBFS (ideal 24-bit rounding)");
        bool pass = stats.RmsDbfs < -110 && stats.PeakDbfs < -65;
        Console.WriteLine(pass ? "VERIFY-FULL PASS" : "VERIFY-FULL FAIL");
        return pass ? 0 : 1;
    }
}
