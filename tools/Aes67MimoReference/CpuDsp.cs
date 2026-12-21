namespace Aes67MimoReference;

/// <summary>Dense 16x16 real FIR matrix with row-major path layout [o][i][k].</summary>
public sealed class FirMatrix
{
    public const int Outputs = 16;
    public const int Inputs = 16;
    public int Length { get; }
    public float[] Taps { get; }

    public FirMatrix(int length, float[] taps)
    {
        if (length < 1 || (length & 1) == 0) throw new ArgumentException("FIR length must be a positive odd number.", nameof(length));
        if (taps.Length != Outputs * Inputs * length) throw new ArgumentException("Tap array has the wrong length.", nameof(taps));
        Length = length;
        Taps = taps;
    }

    public float this[int o, int i, int k] => Taps[(o * Inputs + i) * Length + k];

    public static FirMatrix Create(int length, Func<int, int, float> tapAt)
    {
        var taps = new float[Outputs * Inputs * length];
        for (int path = 0; path < Outputs * Inputs; path++)
            for (int k = 0; k < length; k++)
                taps[path * length + k] = tapAt(path, k);
        return new FirMatrix(length, taps);
    }

    public int CenterDelay => (Length - 1) / 2;

    public long NonZeroCount()
    {
        long count = 0;
        foreach (float v in Taps) if (v != 0) count++;
        return count;
    }
}

/// <summary>In-place radix-2 complex FFT in double precision; used only by CPU oracles.</summary>
public static class CpuFft
{
    public static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        if (n == 0 || (n & (n - 1)) != 0 || im.Length != n) throw new ArgumentException("FFT arrays must have the same power-of-two length.");
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        double sign = inverse ? 1.0 : -1.0;
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = sign * 2.0 * Math.PI / len;
            double wLenRe = Math.Cos(angle);
            double wLenIm = Math.Sin(angle);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int a = i + j, b = a + half;
                    double br = re[b] * wRe - im[b] * wIm;
                    double bi = re[b] * wIm + im[b] * wRe;
                    double ur = re[a], ui = im[a];
                    re[a] = ur + br;
                    im[a] = ui + bi;
                    re[b] = ur - br;
                    im[b] = ui - bi;
                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++) { re[i] *= invN; im[i] *= invN; }
        }
    }
}

/// <summary>Exact direct zero-phase convolution in float64 (the numerical ground truth).</summary>
public static class CpuDirectReference
{
    /// <summary>Returns z[o,n] = y[o,n + D] for n in [0, outputSamples); x is zero outside [0, inputLength).</summary>
    public static double[] ZeroPhase(FirMatrix taps, double[][] input, int inputLength, int outputSamples)
    {
        if (input.Length != FirMatrix.Inputs) throw new ArgumentException("Expected 16 input channels.");
        if (inputLength < 0 || outputSamples < 0) throw new ArgumentOutOfRangeException(nameof(inputLength));
        if (inputLength > 0 && input.Any(c => c.Length < inputLength)) throw new ArgumentException("Input channel shorter than inputLength.");
        int length = taps.Length;
        int delay = (length - 1) / 2;
        var output = new double[FirMatrix.Outputs * outputSamples];
        float[] h = taps.Taps;
        for (int o = 0; o < FirMatrix.Outputs; o++)
        {
            int outBase = o * outputSamples;
            for (int i = 0; i < FirMatrix.Inputs; i++)
            {
                var x = input[i];
                int tapBase = (o * FirMatrix.Inputs + i) * length;
                for (int k = 0; k < length; k++)
                {
                    float hv = h[tapBase + k];
                    if (hv == 0) continue;
                    // t = n - k + D, valid for 0 <= t < inputLength.
                    int nStart = Math.Max(0, k - delay);
                    int nEnd = Math.Min(outputSamples, inputLength + k - delay);
                    for (int n = nStart; n < nEnd; n++)
                        output[outBase + n] += hv * x[n - k + delay];
                }
            }
        }
        return output;
    }
}

/// <summary>CPU float64 uniform-partitioned overlap-save FDL reference.</summary>
public sealed class CpuFdlReference
{
    private readonly FirMatrix _taps;
    private readonly int _p, _n, _k, _bins, _length;
    private readonly double[] _hRe, _hIm;

    public CpuFdlReference(FirMatrix taps, int partitionP)
    {
        if (partitionP < 2 || (partitionP & (partitionP - 1)) != 0) throw new ArgumentException("P must be a power of two >= 2.", nameof(partitionP));
        _taps = taps;
        _p = partitionP;
        _n = partitionP * 2;
        _length = taps.Length;
        _k = (_length + partitionP - 1) / partitionP;
        _bins = partitionP + 1;
        _hRe = new double[_k * 256 * _bins];
        _hIm = new double[_k * 256 * _bins];
        var re = new double[_n];
        var im = new double[_n];
        for (int path = 0; path < 256; path++)
        {
            for (int r = 0; r < _k; r++)
            {
                Array.Clear(re);
                Array.Clear(im);
                for (int j = 0; j < partitionP; j++)
                {
                    int index = r * partitionP + j;
                    if (index < _length) re[j] = taps.Taps[path * _length + index];
                }
                CpuFft.Transform(re, im, inverse: false);
                int dstBase = (r * 256 + path) * _bins;
                for (int b = 0; b < _bins; b++)
                {
                    _hRe[dstBase + b] = re[b];
                    _hIm[dstBase + b] = im[b];
                }
            }
        }
    }

    /// <summary>Returns causal y in layout [output channel][block][sample within block].</summary>
    public double[] ComputeCausal(double[][] input, int inputLength, int blocks)
    {
        if (input.Length != 16) throw new ArgumentException("Expected 16 channels.");
        if (blocks < 0) throw new ArgumentOutOfRangeException(nameof(blocks));
        int p = _p, n = _n, kCount = _k, bins = _bins;
        var output = new double[16 * blocks * p];
        var xRe = new double[kCount * 16 * bins];
        var xIm = new double[kCount * 16 * bins];
        var re = new double[n];
        var im = new double[n];
        var yRe = new double[bins];
        var yIm = new double[bins];
        for (int m = 0; m < blocks; m++)
        {
            int slotNew = m % kCount;
            long windowStart = ((long)m - 1) * p;
            for (int ch = 0; ch < 16; ch++)
            {
                var x = input[ch];
                for (int j = 0; j < n; j++)
                {
                    long index = windowStart + j;
                    re[j] = index >= 0 && index < inputLength ? x[(int)index] : 0.0;
                    im[j] = 0.0;
                }
                CpuFft.Transform(re, im, inverse: false);
                int baseDst = (slotNew * 16 + ch) * bins;
                for (int b = 0; b < bins; b++) { xRe[baseDst + b] = re[b]; xIm[baseDst + b] = im[b]; }
            }

            for (int o = 0; o < 16; o++)
            {
                Array.Clear(yRe);
                Array.Clear(yIm);
                for (int r = 0; r < kCount; r++)
                {
                    if (m - r < 0) continue;
                    int slot = ((m - r) % kCount + kCount) % kCount;
                    for (int i = 0; i < 16; i++)
                    {
                        int hBase = (r * 256 + o * 16 + i) * bins;
                        int xBase = (slot * 16 + i) * bins;
                        for (int b = 0; b < bins; b++)
                        {
                            double hr = _hRe[hBase + b], hi = _hIm[hBase + b];
                            double xr = xRe[xBase + b], xi = xIm[xBase + b];
                            yRe[b] += hr * xr - hi * xi;
                            yIm[b] += hr * xi + hi * xr;
                        }
                    }
                }
                Array.Clear(re);
                Array.Clear(im);
                for (int b = 0; b < bins; b++) { re[b] = yRe[b]; im[b] = yIm[b]; }
                for (int b = 1; b < p; b++)
                {
                    re[n - b] = yRe[b];
                    im[n - b] = -yIm[b];
                }
                CpuFft.Transform(re, im, inverse: true);
                int outBase = (o * blocks + m) * p;
                for (int j = 0; j < p; j++) output[outBase + j] = re[p + j];
            }
        }
        return output;
    }
}

/// <summary>Pure timeline arithmetic for zero-phase FIR padded into causal FDL blocks.</summary>
public static class ZeroPhaseTimeline
{
    public static int CenterDelay(int length)
    {
        if (length < 1 || (length & 1) == 0) throw new ArgumentException("Length must be positive and odd.");
        return (length - 1) / 2;
    }

    /// <summary>Number of complete P-sample causal blocks needed to cover causal samples [0, delay + samples).</summary>
    public static long BlocksForSamples(int delay, int p, long samples)
    {
        if (delay < 0 || p < 1 || samples < 0) throw new ArgumentOutOfRangeException();
        long needed = (long)delay + samples;
        return (needed + p - 1) / p;
    }

    /// <summary>Input samples that must be presented to the convolver (including trailing zero padding) to emit samples outputs.</summary>
    public static long InputSamplesFed(int delay, int p, long samples) => BlocksForSamples(delay, p, samples) * p;

    /// <summary>Zero inputs required after EOF to emit the normal zero-phase timeline z[0..inputLength).</summary>
    public static long TrailingZerosForInputTimeline(int delay, int p, long inputLength) =>
        InputSamplesFed(delay, p, inputLength) - inputLength;

    /// <summary>Zero inputs required to drain the full two-sided zero-phase response including post-ringing through z[inputLength + delay - 1].</summary>
    public static long TrailingZerosForFullSupport(int delay, int p, long inputLength) =>
        InputSamplesFed(delay, p, inputLength + delay) - inputLength;

    /// <summary>Extracts z[0..outputSamples) from causal y[o][block*P + k].</summary>
    public static double[] SliceCausal(double[] causal, int p, long blocks, int delay, int outputSamples)
    {
        if (causal.Length != 16 * blocks * p) throw new ArgumentException("Causal buffer has the wrong size.");
        if ((long)delay + outputSamples > blocks * p) throw new ArgumentException("Not enough causal blocks to cover requested output.");
        var z = new double[16 * outputSamples];
        for (int o = 0; o < 16; o++)
        {
            for (int n = 0; n < outputSamples; n++)
            {
                long t = (long)n + delay;
                long m = t / p;
                int k = (int)(t % p);
                z[o * outputSamples + n] = causal[(o * blocks + m) * p + k];
            }
        }
        return z;
    }
}
