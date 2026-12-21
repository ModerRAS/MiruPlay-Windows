using System.Diagnostics;
using System.Globalization;

namespace Aes67MimoReference;

public static class TapGenerators
{
    public static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7feb352dU;
        x ^= x >> 15;
        x *= 0x846ca68bU;
        x ^= x >> 16;
        return x;
    }

    /// <summary>Deterministic dense filter with per-path energy normalized to 1/16.</summary>
    public static float DenseUnit(int path, int k, int length, uint seed = 0x5EED1234U)
    {
        uint h = Hash((uint)path * 0x9E3779B1U ^ (uint)k * 0x85EBCA6BU ^ seed);
        float u = ((h & 0x00FFFFFFU) / 8388607.5f) - 1.0f;
        float scale = MathF.Sqrt(3.0f / (16.0f * length));
        return u * scale;
    }

    public static float Identity(int path, int k, int centerK)
    {
        int o = path / 16, i = path % 16;
        return o == i && k == centerK ? 1.0f : 0.0f;
    }

    public static Func<int, int, float> Dense(int length, uint seed = 0x5EED1234U) => (path, k) => DenseUnit(path, k, length, seed);

    public static float[][] MakeInput(int channels, int length, uint seed = 0xC0FFEEU, double amplitude = 1.0)
    {
        // Deterministic, spectrally broad test signal (uniform pseudo-noise plus a slow component).
        var x = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            x[ch] = new float[length];
            uint state = seed ^ ((uint)ch * 0x9E3779B9U);
            for (int n = 0; n < length; n++)
            {
                state = state * 1664525U + 1013904223U;
                double u = ((state >> 8) & 0xFFFF) / 32767.5 - 1.0;
                x[ch][n] = (float)(amplitude * (0.7 * u + 0.3 * Math.Sin(0.03 * (n + ch * 7))));
            }
        }
        return x;
    }

    public static double[][] ToDouble(float[][] input, int length)
    {
        var result = new double[input.Length][];
        for (int ch = 0; ch < input.Length; ch++)
        {
            result[ch] = new double[length];
            for (int n = 0; n < length; n++) result[ch][n] = input[ch][n];
        }
        return result;
    }
}

public sealed record ErrorStats(double MaxAbs, double Rms, double PeakDbfs, double RmsDbfs, double SignalRmsDbfs, int WorstIndex)
{
    public string Format() => $"maxAbs={MaxAbs:E3} rms={Rms:E3} peakErr={PeakDbfs:F1}dBFS rmsErr={RmsDbfs:F1}dBFS signal={SignalRmsDbfs:F1}dBFS worst@{WorstIndex}";

    public static ErrorStats Compare(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        if (expected.Length != actual.Length) throw new ArgumentException("Length mismatch.");
        double max = 0, sumSq = 0, sigSq = 0;
        int worst = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            double e = actual[i] - expected[i];
            double ae = Math.Abs(e);
            if (ae > max) { max = ae; worst = i; }
            sumSq += e * e;
            sigSq += expected[i] * expected[i];
        }
        double rms = Math.Sqrt(sumSq / Math.Max(1, expected.Length));
        double sigRms = Math.Sqrt(sigSq / Math.Max(1, expected.Length));
        return new ErrorStats(max, rms, ToDb(max), ToDb(rms), ToDb(sigRms), worst);
    }

    public static ErrorStats Compare(ReadOnlySpan<double> expected, ReadOnlySpan<float> actual)
    {
        var d = new double[actual.Length];
        for (int i = 0; i < actual.Length; i++) d[i] = actual[i];
        return Compare(expected, d);
    }

    public static double ToDb(double v) => v <= 0 ? double.NegativeInfinity : 20.0 * Math.Log10(v);
}

public static class GpuTestHarness
{
    /// <summary>Runs enough Q-blocks to cover all causal blocks needed and returns float causal y[o][block*P+k].</summary>
    public static float[] RunCausal(GpuFirEngine engine, float[][] input, int inputLength, int causalBlocks)
    {
        int p = engine.P, qCount = engine.Q;
        int batches = (causalBlocks + qCount - 1) / qCount;
        var causal = new float[16 * causalBlocks * p];
        for (int b = 0; b < batches; b++)
        {
            int m0 = b * qCount;
            engine.FillInputFromArrays(m0, input, inputLength);
            engine.ProcessBatch(m0);
            var view = engine.OutputView;
            for (int q = 0; q < qCount; q++)
            {
                int block = m0 + q;
                if (block >= causalBlocks) continue;
                for (int o = 0; o < 16; o++)
                {
                    int dst = (o * causalBlocks + block) * p;
                    int src = (q * 16 + o) * p;
                    for (int k = 0; k < p; k++) causal[dst + k] = view[src + k];
                }
            }
        }
        return causal;
    }

    public static double[] SliceFloatCausal(float[] causal, int p, int blocks, int delay, int outputSamples)
    {
        var z = new double[16 * outputSamples];
        for (int o = 0; o < 16; o++)
            for (int n = 0; n < outputSamples; n++)
            {
                long t = (long)n + delay;
                long m = t / p;
                int k = (int)(t % p);
                z[o * outputSamples + n] = causal[(o * blocks + (int)m) * p + k];
            }
        return z;
    }

    public static double[] GpuZeroPhase(GpuFirEngine engine, float[][] input, int inputLength, int outputSamples)
    {
        int blocks = (int)ZeroPhaseTimeline.BlocksForSamples(engine.Delay, engine.P, outputSamples);
        float[] causal = RunCausal(engine, input, inputLength, blocks);
        return SliceFloatCausal(causal, engine.P, blocks, engine.Delay, outputSamples);
    }
}

public sealed class SelfTestSuite
{
    private int _passed;
    private int _failed;
    public int Passed => _passed;
    public int Failed => _failed;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private void Run(string name, Action action)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            action();
            sw.Stop();
            _passed++;
            Console.WriteLine($"PASS {name} ({sw.Elapsed.TotalMilliseconds:F0} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _failed++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
        }
    }

    public void RunAll(bool includeLarge = true)
    {
        Run("cpu-fdl-vs-direct", TestCpuFdlVsDirect);
        Run("timeline-eof-semantics", TestTimelineEofSemantics);
        Run("gpu-dense-p64-q1", () => TestGpuDense(64, 1, 193, 1024));
        Run("gpu-dense-p64-q4", () => TestGpuDense(64, 4, 257, 1024));
        Run("gpu-dense-p128-q2", () => TestGpuDense(128, 2, 385, 1536));
        Run("gpu-dense-p128-q8", () => TestGpuDense(128, 8, 513, 1536));
        Run("gpu-routing-sign", TestGpuRoutingSign);
        Run("gpu-impulse-delay", TestGpuImpulsePlacement);
        Run("gpu-short-input-prefill", TestGpuShortInput);
        Run("gpu-eof-post-ringing", TestGpuEofPostRinging);
        Run("gpu-p4096-dense-q1", () => TestGpuDense(4096, 1, 8193, 4096));
        if (includeLarge)
        {
            Run("gpu-p8192-identity-q2", () => TestGpuIdentity(8192, 2, 65537, 8192));
            Run("gpu-p32768-identity-q1", () => TestGpuIdentity(32768, 1, 65537, 16384));
        }
        Console.WriteLine($"SUMMARY passed={_passed} failed={_failed}");
        if (_failed > 0) throw new Exception($"{_failed} self-test(s) failed.");
    }

    private static void TestCpuFdlVsDirect()
    {
        int p = 16, length = 65;
        var taps = FirMatrix.Create(length, TapGenerators.Dense(length, 123));
        var inputF = TapGenerators.MakeInput(16, 257, 456, 1.0);
        var inputD = TapGenerators.ToDouble(inputF, 257);
        int delay = (length - 1) / 2;
        int outputSamples = 257;
        int blocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, outputSamples);
        var direct = CpuDirectReference.ZeroPhase(taps, inputD, 257, outputSamples);
        var cpu = new CpuFdlReference(taps, p);
        var causal = cpu.ComputeCausal(inputD, 257, blocks);
        var fdl = ZeroPhaseTimeline.SliceCausal(causal, p, blocks, delay, outputSamples);
        var stats = ErrorStats.Compare(direct, fdl);
        Require(stats.RmsDbfs < -250, $"FDL vs direct error too high: {stats.Format()}");
        Console.WriteLine("  " + stats.Format());
    }

    private static void TestTimelineEofSemantics()
    {
        // Symmetric 3-tap kernel at offsets 4..6 of an L=11 filter (D=5). Its
        // zero-phase output is z[n] = .25*x[n-1] + .5*x[n] + .25*x[n+1], so after
        // input EOF z[N] = .25*x[N-1] is real post-ringing on the original timeline.
        int p = 4, length = 11, delay = 5, n = 8;
        var taps = new float[256 * length];
        for (int path = 0; path < 256; path++)
        {
            if (path / 16 == path % 16)
            {
                taps[path * length + 4] = 0.25f;
                taps[path * length + 5] = 0.5f;
                taps[path * length + 6] = 0.25f;
            }
        }
        var matrix = new FirMatrix(length, taps);
        var x = new float[16][];
        for (int ch = 0; ch < 16; ch++) x[ch] = new float[n];
        for (int ch = 0; ch < 16; ch++) x[ch][n - 1] = ch + 1;
        var xd = TapGenerators.ToDouble(x, n);
        var cpu = new CpuFdlReference(matrix, p);
        int normalSamples = n;
        int normalBlocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, normalSamples);
        var normalCausal = cpu.ComputeCausal(xd, n, (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, n));
        var normal = ZeroPhaseTimeline.SliceCausal(normalCausal, p, normalBlocks, delay, normalSamples);
        var directNormal = CpuDirectReference.ZeroPhase(matrix, xd, n, normalSamples);
        Require(ErrorStats.Compare(directNormal, normal).MaxAbs < 1e-12, "normal EOF output mismatch");
        long zerosNormal = ZeroPhaseTimeline.TrailingZerosForInputTimeline(delay, p, n);
        long zerosTail = ZeroPhaseTimeline.TrailingZerosForFullSupport(delay, p, n);
        Require(zerosNormal == 8 && zerosTail == 12, $"unexpected trailing-zero counts {zerosNormal}/{zerosTail}");
        int fullSamples = n + delay;
        int fullBlocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, fullSamples);
        var fullCausal = cpu.ComputeCausal(xd, n, fullBlocks);
        var full = ZeroPhaseTimeline.SliceCausal(fullCausal, p, fullBlocks, delay, fullSamples);
        var directFull = CpuDirectReference.ZeroPhase(matrix, xd, n, fullSamples);
        var stats = ErrorStats.Compare(directFull, full);
        Require(stats.MaxAbs < 1e-12, "full-support output mismatch");
        double tail = full[0 * fullSamples + n];
        Require(Math.Abs(tail - 0.25 * x[0][n - 1]) < 1e-12, $"unexpected zero-phase post-ringing {tail}");
        long blocksForNormalFromFull = ZeroPhaseTimeline.BlocksForSamples(delay, p, n);
        Require(blocksForNormalFromFull < fullBlocks, "example should show normal blocks truncate at least one tail block");
        Console.WriteLine($"  kernel [.25,.5,.25] at center N={n}: post-ringing z[N]={tail:F3}; normal blocks={blocksForNormalFromFull}, full-support blocks={fullBlocks}; zeros normal={zerosNormal} full={zerosTail}");
        // Larger realistic numbers from the proposal.
        int dBig = 312500, pBig = 4096;
        long nBig = 2048;
        long normalZeros = ZeroPhaseTimeline.TrailingZerosForInputTimeline(dBig, pBig, nBig);
        long fullZeros = ZeroPhaseTimeline.TrailingZerosForFullSupport(dBig, pBig, nBig);
        Console.WriteLine($"  baseline D={dBig}: zeros for z[0..N)={normalZeros} ({normalZeros / 48000.0:F2}s), zeros for full post-ringing z[0..N+D)={fullZeros} ({fullZeros / 48000.0:F2}s)");
    }

    private static void TestGpuDense(int p, int q, int length, int inputLength)
    {
        var taps = FirMatrix.Create(length, TapGenerators.Dense(length, 0xBEEF));
        var inputF = TapGenerators.MakeInput(16, inputLength, 0x1234, 1.0);
        var inputD = TapGenerators.ToDouble(inputF, inputLength);
        int delay = (length - 1) / 2;
        int outputSamples = inputLength;
        int blocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, outputSamples);
        var cpuEngine = new CpuFdlReference(taps, p);
        var cpuCausal = cpuEngine.ComputeCausal(inputD, inputLength, blocks);
        var expected = ZeroPhaseTimeline.SliceCausal(cpuCausal, p, blocks, delay, outputSamples);
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => taps.Taps[path * length + k]);
        var actual = GpuTestHarness.GpuZeroPhase(gpu, inputF, inputLength, outputSamples);
        var stats = ErrorStats.Compare(expected, actual);
        Require(stats.RmsDbfs < -115, $"RMS error exceeds -115 dBFS: {stats.Format()}");
        Require(stats.PeakDbfs < -70, $"peak error exceeds -70 dBFS: {stats.Format()}");
        Console.WriteLine($"  P={p} Q={q} L={length} K={gpu.K} blocks={blocks}: {stats.Format()}");
    }

    private static void TestGpuRoutingSign()
    {
        int p = 128, q = 2, length = 385, delay = (length - 1) / 2, inputLength = 1024;
        var matrix = new float[256];
        for (int o = 0; o < 16; o++)
            for (int i = 0; i < 16; i++)
                matrix[o * 16 + i] = ((o * 3 + i * 5) % 11 - 5) * 0.125f;
        var taps = new float[256 * length];
        for (int path = 0; path < 256; path++) taps[path * length + delay] = matrix[path];
        var fir = new FirMatrix(length, taps);
        var inputF = TapGenerators.MakeInput(16, inputLength, 0x777, 0.75);
        var inputD = TapGenerators.ToDouble(inputF, inputLength);
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => fir.Taps[path * length + k]);
        int blocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, inputLength);
        var causal = GpuTestHarness.RunCausal(gpu, inputF, inputLength, blocks);
        var actual = GpuTestHarness.SliceFloatCausal(causal, p, blocks, delay, inputLength);
        var expected = CpuDirectReference.ZeroPhase(fir, inputD, inputLength, inputLength);
        var stats = ErrorStats.Compare(expected, actual);
        Require(stats.MaxAbs < 2e-5, $"routing/sign mismatch: {stats.Format()}");
        Require(stats.RmsDbfs < -110, $"routing RMS mismatch: {stats.Format()}");
        // Ensure every output channel actually depends on every input channel in the expected signal.
        for (int o = 0; o < 16; o++)
        {
            double energy = 0; for (int n = 0; n < inputLength; n++) energy += expected[o * inputLength + n] * expected[o * inputLength + n];
            Require(energy > 1.0, $"expected output channel {o} unexpectedly silent");
        }
        Console.WriteLine("  " + stats.Format());
    }

    private static void TestGpuImpulsePlacement()
    {
        int p = 128, q = 2, length = 385, delay = (length - 1) / 2;
        int kAhead = delay + 13, kBehind = delay - 10;
        var taps = new float[256 * length];
        taps[(15 * 16 + 0) * length + kAhead] = -1.0f;
        taps[(2 * 16 + 7) * length + kBehind] = 1.0f;
        var fir = new FirMatrix(length, taps);
        int inputLength = 1024;
        var inputF = new float[16][];
        for (int ch = 0; ch < 16; ch++) inputF[ch] = new float[inputLength];
        inputF[0][300] = 1.0f;
        inputF[7][700] = 1.0f;
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => fir.Taps[path * length + k]);
        int blocks = (int)ZeroPhaseTimeline.BlocksForSamples(delay, p, inputLength);
        var causal = GpuTestHarness.RunCausal(gpu, inputF, inputLength, blocks);
        var actual = GpuTestHarness.SliceFloatCausal(causal, p, blocks, delay, inputLength);
        var inputD = TapGenerators.ToDouble(inputF, inputLength);
        var expected = CpuDirectReference.ZeroPhase(fir, inputD, inputLength, inputLength);
        var stats = ErrorStats.Compare(expected, actual);
        Require(stats.MaxAbs < 1e-5, $"impulse placement mismatch: {stats.Format()}");
        int expectedPosA = 300 + (kAhead - delay);
        int expectedPosB = 700 + (kBehind - delay);
        Require(Math.Abs(actual[15 * inputLength + expectedPosA] + 1.0) < 1e-5, "advanced negative impulse missing");
        Require(Math.Abs(actual[2 * inputLength + expectedPosB] - 1.0) < 1e-5, "delayed positive impulse missing");
        Require(Math.Abs(actual[15 * inputLength + 300]) < 1e-6, "impulse leaked to original position");
        Console.WriteLine($"  shifted taps land at {expectedPosA} and {expectedPosB}; {stats.Format()}");
    }

    private static void TestGpuShortInput()
    {
        int p = 256, q = 1, length = 777, delay = (length - 1) / 2, inputLength = 50;
        var fir = FirMatrix.Create(length, TapGenerators.Dense(length, 0x999));
        var inputF = TapGenerators.MakeInput(16, inputLength, 42, 1.0);
        var inputD = TapGenerators.ToDouble(inputF, inputLength);
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => fir.Taps[path * length + k]);
        var actual = GpuTestHarness.GpuZeroPhase(gpu, inputF, inputLength, inputLength);
        var expected = CpuDirectReference.ZeroPhase(fir, inputD, inputLength, inputLength);
        var stats = ErrorStats.Compare(expected, actual);
        Require(stats.RmsDbfs < -115, $"short input error: {stats.Format()}");
        Console.WriteLine("  " + stats.Format());
    }

    private static void TestGpuIdentity(int p, int q, int length, int inputLength)
    {
        int delay = (length - 1) / 2;
        var inputF = TapGenerators.MakeInput(16, inputLength, 77, 0.9);
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => TapGenerators.Identity(path, k, delay));
        var actual = GpuTestHarness.GpuZeroPhase(gpu, inputF, inputLength, inputLength).AsSpan();
        // Compare directly to input because identity zero-phase output equals x.
        double max = 0;
        for (int ch = 0; ch < 16; ch++) for (int n = 0; n < inputLength; n++) max = Math.Max(max, Math.Abs(actual[ch * inputLength + n] - inputF[ch][n]));
        Require(max < 2e-4, $"identity P={p} maxAbs={max:E3}");
        Console.WriteLine($"  P={p} Q={q} L={length} K={gpu.K} maxAbs={max:E3}");
    }

    private static void TestGpuEofPostRinging()
    {
        // L=257, D=128, P=64: normal z[0..N) needs 6 causal blocks / 128 zero inputs,
        // but the full two-sided tail z[0..N+D) needs 8 blocks / 256 zero inputs.
        int p = 64, q = 2, length = 257, delay = 128, inputLength = 256;
        int outputSamples = inputLength + delay;
        var taps = new float[256 * length];
        for (int path = 0; path < 256; path++)
        {
            if (path / 16 == path % 16)
            {
                taps[path * length + delay - 1] = 0.25f;
                taps[path * length + delay] = 0.5f;
                taps[path * length + delay + 1] = 0.25f;
            }
        }
        var fir = new FirMatrix(length, taps);
        var inputF = TapGenerators.MakeInput(16, inputLength, 0xE0F, 1.0);
        var inputD = TapGenerators.ToDouble(inputF, inputLength);
        long normalZeros = ZeroPhaseTimeline.TrailingZerosForInputTimeline(delay, p, inputLength);
        long fullZeros = ZeroPhaseTimeline.TrailingZerosForFullSupport(delay, p, inputLength);
        Require(normalZeros == 128 && fullZeros == 256, $"unexpected EOF zero counts {normalZeros}/{fullZeros}");
        using var ctx = VulkanContext.Create();
        using var gpu = new GpuFirEngine(new GpuFirConfig(p, q, length), ctx);
        gpu.InitializeCoefficients((path, k) => fir.Taps[path * length + k]);
        var actual = GpuTestHarness.GpuZeroPhase(gpu, inputF, inputLength, outputSamples);
        var expected = CpuDirectReference.ZeroPhase(fir, inputD, inputLength, outputSamples);
        var stats = ErrorStats.Compare(expected, actual);
        double tailPeak = 0;
        for (int o = 0; o < 16; o++) for (int n = inputLength; n < outputSamples; n++) tailPeak = Math.Max(tailPeak, Math.Abs(expected[o * outputSamples + n]));
        Require(tailPeak > 0.1, "test kernel should produce nonzero post-ringing");
        Require(stats.MaxAbs < 2e-5 && stats.RmsDbfs < -110, $"EOF tail mismatch: {stats.Format()}");
        Console.WriteLine($"  zeros normal/full={normalZeros}/{fullZeros}; tailPeak={tailPeak:F3}; {stats.Format()}");
    }
}
