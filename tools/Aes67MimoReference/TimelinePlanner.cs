using System.Globalization;

namespace Aes67MimoReference;

/// <summary>Closed-form timeline/buffering figures for the design document.</summary>
public static class TimelinePlanner
{
    public static void Print(int length, int sampleRate = 48000)
    {
        if (length < 1 || (length & 1) == 0) throw new ArgumentException("Length must be positive and odd.");
        int delay = (length - 1) / 2;
        double sec = 1.0 / sampleRate;
        Console.WriteLine($"L={length} taps/path, D={delay} samples ({delay / (double)sampleRate:F4}s), 16 ch float32 PCM={16L * 4 * sampleRate / 1_000_000.0:F3}MB/s");
        Console.WriteLine("Time to first z[0] with full-Q batches started at block 0:");
        Console.WriteLine("  P      Q  K     m(z0)  prefillSamples  prefillSec  extraVsD(s)  extraVsSingleQ(s)  batchAudio(s)");
        foreach (int p in new[] { 4096, 8192, 32768 })
        {
            int k = (int)(((long)length + p - 1) / p);
            int zBlock = delay / p;
            int singleBlocks = zBlock + 1;
            double singlePrefill = singleBlocks * (double)p / sampleRate;
            foreach (int q in new[] { 1, 2, 4, 8 })
            {
                int batchIndex = zBlock / q;
                long blocks = (long)(batchIndex + 1) * q;
                long samples = blocks * p;
                double prefill = samples / (double)sampleRate;
                Console.WriteLine($"  {p,5} {q,2} {k,4} {zBlock,7} {samples,15} {prefill,11:F4} {prefill - delay / (double)sampleRate,11:F4} {prefill - singlePrefill,17:F4} {q * p / (double)sampleRate,15:F4}");
            }
        }
        Console.WriteLine();
        Console.WriteLine("EOF zero-input padding for a 60s input (same value depends on N mod P):");
        long inputLength = (long)sampleRate * 60;
        Console.WriteLine("  P      normalZeros(s)  fullSupportZeros(s)  extra(s)");
        foreach (int p in new[] { 4096, 8192, 32768 })
        {
            long normal = ZeroPhaseTimeline.TrailingZerosForInputTimeline(delay, p, inputLength);
            long full = ZeroPhaseTimeline.TrailingZerosForFullSupport(delay, p, inputLength);
            Console.WriteLine($"  {p,5} {normal / (double)sampleRate,15:F4} {full / (double)sampleRate,21:F4} {(full - normal) / (double)sampleRate,10:F4}");
        }
        Console.WriteLine();
        Console.WriteLine("Host PCM ring arithmetic (16ch float32, MB = 10^6 bytes), using inputLead = D + P + outputTarget:");
        double mbPerSec = 16.0 * 4.0 * sampleRate / 1_000_000.0;
        foreach (int target in new[] { 5, 15, 30, 40, 60 })
        {
            double inputSec = delay / (double)sampleRate + 4096 / (double)sampleRate + target;
            Console.WriteLine($"  outputTarget={target,2}s: input={inputSec:F2}s ({inputSec * mbPerSec:F1}MB) + output={target * mbPerSec:F1}MB = {(inputSec + target) * mbPerSec:F1}MB");
        }
    }
}
