using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace Aes67MimoReference;

public sealed record GpuFirConfig(int PartitionP, int Q, int Length, int Outputs = 16, int Inputs = 16);

/// <summary>
/// Reference Vulkan implementation of uniform-partitioned overlap-save frequency-domain
/// delayed-line (FDL) MIMO FIR. It computes causal y blocks; zero-phase slicing is
/// intentionally kept in <see cref="ZeroPhaseTimeline"/> on the host.
/// </summary>
public sealed unsafe class GpuFirEngine : IDisposable
{
    private const int Channels = 16;
    private const int Paths = 256;

    public GpuFirConfig Config { get; }
    public int P => Config.PartitionP;
    public int N => P * 2;
    public int K { get; }
    public int Q => Config.Q;
    public int L => Config.Length;
    public int Bins => P + 1;
    public int Delay => (L - 1) / 2;
    public int XSlots { get; }
    public int XMask => XSlots - 1;
    public int InitChunkRows { get; }
    public ulong HBytes => (ulong)K * (ulong)Paths * (ulong)Bins * 8UL;
    public ulong XBytes => (ulong)XSlots * (ulong)Channels * (ulong)Bins * 8UL;
    public ulong YBytes => (ulong)Q * (ulong)Channels * (ulong)Bins * 8UL;
    public ulong WorkBytes => (ulong)Math.Max(Q * Channels, InitChunkRows) * (ulong)N * 8UL;
    public ulong PcmInBytes => (ulong)(Q + 1) * (ulong)Channels * (ulong)P * 4UL;
    public ulong PcmOutBytes => (ulong)Q * (ulong)Channels * (ulong)P * 4UL;
    public ulong TapsInBytes => (ulong)InitChunkRows * (ulong)P * 4UL;
    public ulong TotalAllocatedBytes => HBytes + XBytes + YBytes + WorkBytes + PcmInBytes + PcmOutBytes * 2 + TapsInBytes;
    public VulkanContext Context { get; }
    public string DeviceName => Context.DeviceName;

    private readonly BufferResource _h;
    private readonly BufferResource _x;
    private readonly BufferResource _y;
    private readonly BufferResource _work;
    private readonly BufferResource _tapsIn;
    private readonly BufferResource _pcmIn;
    private readonly BufferResource _pcmOut;
    private readonly BufferResource _pcmOutStaging;
    private readonly ComputeProgram _fft;
    private readonly ComputeProgram _packInput;
    private readonly ComputeProgram _packTaps;
    private readonly ComputeProgram _storeH;
    private readonly ComputeProgram _storeX;
    private readonly ComputeProgram _mimo;
    private readonly ComputeProgram _unpackY;
    private readonly ComputeProgram _extractY;
    private readonly VkCommandBuffer _cmd;
    private double _lastInitMs;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct FftPc { public uint n, rows, inverse, pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PackInputPc { public uint n, p, q, pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PackTapsPc { public uint n, p, rows, pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StoreXPc { public uint n, bins, q, m0, xMask, pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StoreHPc { public uint n, bins, kCount, paths, rowStart, rowCount; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MimoPc { public uint bins, kCount, m0, xMask; }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnpackPc { public uint n, p, q, bins, pad0, pad1; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtractPc { public uint n, p, q, pad; }

    public GpuFirEngine(GpuFirConfig config, VulkanContext? context = null, string? shaderDirectory = null)
    {
        Config = config;
        if ((P & (P - 1)) != 0 || P < 64) throw new ArgumentException("PartitionP must be a power of two >= 64.");
        if ((L & 1) == 0) throw new ArgumentException("Filter length must be odd for zero-phase center alignment.");
        if (L < 1) throw new ArgumentException("Filter length must be positive.");
        if (Q is not (1 or 2 or 4 or 8)) throw new ArgumentException("Q must be one of 1, 2, 4, 8.");
        if (config.Outputs != Channels || config.Inputs != Channels) throw new NotSupportedException("Reference engine is fixed at 16x16.");
        K = (int)(((long)L + P - 1) / P);
        int neededSlots = K + Q - 1;
        XSlots = 1;
        while (XSlots < neededSlots) XSlots <<= 1;
        int chunkBudget = 32 * 1024 * 1024;
        int rowsByBudget = Math.Max(1, chunkBudget / (N * 8));
        InitChunkRows = Math.Min(K * Paths, rowsByBudget);
        Context = context ?? VulkanContext.Create();
        string dir = shaderDirectory ?? Path.Combine(AppContext.BaseDirectory, "Shaders");
        try
        {
            _h = Context.CreateDeviceStorage(HBytes);
            _x = Context.CreateDeviceStorage(XBytes);
            _y = Context.CreateDeviceStorage(YBytes);
            _work = Context.CreateDeviceStorage(WorkBytes);
            _tapsIn = Context.CreateHostStaging(TapsInBytes, storageUsage: true);
            _pcmIn = Context.CreateHostStaging(PcmInBytes, storageUsage: true);
            _pcmOut = Context.CreateDeviceStorage(PcmOutBytes);
            // Readback is CPU-bound: on a discrete/UMA split memory type table, requesting
            // the cached coherent type avoids very slow reads from uncached host memory.
            _pcmOutStaging = Context.CreateHostStaging(PcmOutBytes, storageUsage: true, preferCached: true);

            _fft = new ComputeProgram(Context, Path.Combine(dir, "fft.spv"), 1, 16);
            _packInput = new ComputeProgram(Context, Path.Combine(dir, "pack_input.spv"), 2, 16);
            _packTaps = new ComputeProgram(Context, Path.Combine(dir, "pack_taps.spv"), 2, 16);
            _storeH = new ComputeProgram(Context, Path.Combine(dir, "store_h.spv"), 2, 24);
            _storeX = new ComputeProgram(Context, Path.Combine(dir, "store_x.spv"), 2, 24);
            _mimo = new ComputeProgram(Context, Path.Combine(dir, $"mimo_q{Q}.spv"), 3, 16);
            _unpackY = new ComputeProgram(Context, Path.Combine(dir, "unpack_y.spv"), 2, 24);
            _extractY = new ComputeProgram(Context, Path.Combine(dir, "extract_y.spv"), 2, 16);

            _fft.Bind(_work);
            _packInput.Bind(_pcmIn, _work);
            _packTaps.Bind(_tapsIn, _work);
            _storeH.Bind(_work, _h);
            _storeX.Bind(_work, _x);
            _mimo.Bind(_h, _x, _y);
            _unpackY.Bind(_y, _work);
            _extractY.Bind(_work, _pcmOut);
            _cmd = Context.CommandBuffer;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Converts float32 taps to partitioned half-spectra on the GPU, streaming in bounded chunks.</summary>
    public double InitializeCoefficients(Func<int, int, float> tapAt)
    {
        if (tapAt == null) throw new ArgumentNullException(nameof(tapAt));
        var sw = Stopwatch.StartNew();
        int totalRows = Paths * K;
        int rowsDone = 0;
        while (rowsDone < totalRows)
        {
            int rows = Math.Min(InitChunkRows, totalRows - rowsDone);
            var host = _tapsIn.AsFloatSpan();
            for (int j = 0; j < rows; j++)
            {
                int globalRow = rowsDone + j;
                int path = globalRow / K;
                int r = globalRow % K;
                int tapBase = path * L + r * P;
                int dstBase = j * P;
                for (int k = 0; k < P; k++)
                {
                    int index = r * P + k;
                    host[dstBase + k] = index < L ? tapAt(path, index) : 0.0f;
                }
            }
            int rowStart = rowsDone;
            Context.Execute(cmd =>
            {
                var pack = new PackTapsPc { n = (uint)N, p = (uint)P, rows = (uint)rows };
                _packTaps.Dispatch(cmd, (uint)((N + 255) / 256), (uint)rows, 1, &pack, 16);
                Context.Barrier(cmd, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
                var fft = new FftPc { n = (uint)N, rows = (uint)rows, inverse = 0 };
                _fft.Dispatch(cmd, (uint)rows, 1, 1, &fft, 16);
                Context.Barrier(cmd, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead);
                var store = new StoreHPc { n = (uint)N, bins = (uint)Bins, kCount = (uint)K, paths = Paths, rowStart = (uint)rowStart, rowCount = (uint)rows };
                _storeH.Dispatch(cmd, (uint)((Bins + 255) / 256), (uint)rows, 1, &store, 24);
            });
            rowsDone += rows;
        }
        sw.Stop();
        _lastInitMs = sw.Elapsed.TotalMilliseconds;
        return _lastInitMs;
    }

    /// <summary>Fills the pinned input staging buffer with [(m0-1)P, (m0+Q)P) per channel.</summary>
    public void FillInput(int m0, Func<int, long, float> sampleAt)
    {
        int span = (Q + 1) * P;
        long firstSample = ((long)m0 - 1) * P;
        var host = _pcmIn.AsFloatSpan();
        for (int ch = 0; ch < Channels; ch++)
        {
            int baseOffset = ch * span;
            for (int j = 0; j < span; j++)
                host[baseOffset + j] = sampleAt(ch, firstSample + j);
        }
    }

    /// <summary>Fills staging from host channel arrays; samples outside [0, length) become zero.</summary>
    public void FillInputFromArrays(int m0, float[][] channels, int length)
    {
        if (channels.Length != Channels) throw new ArgumentException("Expected 16 channels.");
        int span = (Q + 1) * P;
        long firstSample = ((long)m0 - 1) * P;
        var host = _pcmIn.AsFloatSpan();
        for (int ch = 0; ch < Channels; ch++)
        {
            var src = channels[ch];
            int baseOffset = ch * span;
            for (int j = 0; j < span; j++)
            {
                long index = firstSample + j;
                host[baseOffset + j] = index >= 0 && index < length ? src[(int)index] : 0.0f;
            }
        }
    }

    /// <summary>Runs one Q-block GPU batch over the samples currently in the input staging buffer.</summary>
    public void ProcessBatch(int m0)
    {
        VkCommandBuffer cmd = _cmd;
        Context.Execute(c =>
        {
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var pack = new PackInputPc { n = (uint)N, p = (uint)P, q = (uint)Q };
            _packInput.Dispatch(c, (uint)((N + 255) / 256), (uint)(Q * Channels), 1, &pack, 16);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var fftFwd = new FftPc { n = (uint)N, rows = (uint)(Q * Channels), inverse = 0 };
            _fft.Dispatch(c, (uint)(Q * Channels), 1, 1, &fftFwd, 16);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var storeX = new StoreXPc { n = (uint)N, bins = (uint)Bins, q = (uint)Q, m0 = (uint)m0, xMask = (uint)XMask };
            _storeX.Dispatch(c, (uint)((Bins + 255) / 256), (uint)(Q * Channels), 1, &storeX, 24);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var mimo = new MimoPc { bins = (uint)Bins, kCount = (uint)K, m0 = (uint)m0, xMask = (uint)XMask };
            _mimo.Dispatch(c, (uint)((Bins + 15) / 16), 1, 1, &mimo, 16);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var unpack = new UnpackPc { n = (uint)N, p = (uint)P, q = (uint)Q, bins = (uint)Bins };
            _unpackY.Dispatch(c, (uint)((N + 255) / 256), (uint)(Q * Channels), 1, &unpack, 24);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
            var fftInv = new FftPc { n = (uint)N, rows = (uint)(Q * Channels), inverse = 1 };
            _fft.Dispatch(c, (uint)(Q * Channels), 1, 1, &fftInv, 16);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead);
            var extract = new ExtractPc { n = (uint)N, p = (uint)P, q = (uint)Q };
            _extractY.Dispatch(c, (uint)((P + 255) / 256), (uint)(Q * Channels), 1, &extract, 16);
            Context.Barrier(c, VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderWrite, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferRead);
            var copy = new VkBufferCopy { srcOffset = 0, dstOffset = 0, size = PcmOutBytes };
            Context.Api.vkCmdCopyBuffer(c, _pcmOut.Buffer, _pcmOutStaging.Buffer, 1, &copy);
        });
    }

    public ReadOnlySpan<float> OutputView => _pcmOutStaging.AsFloatSpan();

    /// <summary>Experimental streaming hook: expose the planar pinned input staging buffer.</summary>
    public Span<float> InputView => _pcmIn.AsFloatSpan();

    /// <summary>Zero the FDL history slots of the input spectrum buffer between generations.</summary>
    public void ClearHistory()
    {
        Context.Execute(c =>
        {
            Context.Api.vkCmdFillBuffer(c, _x.Buffer, 0, (ulong)XBytes, 0u);
            Context.Barrier(c, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite,
                VkPipelineStageFlags.ComputeShader, VkAccessFlags.ShaderRead | VkAccessFlags.ShaderWrite);
        });
    }

    public void CopyOutput(Span<float> destination) => _pcmOutStaging.CopyFromMapped(destination);

    /// <summary>Convenience helper: causal output for q-th block, channel o, sample k.</summary>
    public static float GetCausalSample(ReadOnlySpan<float> batchOutput, int p, int q, int o, int k) => batchOutput[(q * Channels + o) * p + k];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Context.WaitIdle(); } catch { }
        _fft?.Dispose();
        _packInput?.Dispose();
        _packTaps?.Dispose();
        _storeH?.Dispose();
        _storeX?.Dispose();
        _mimo?.Dispose();
        _unpackY?.Dispose();
        _extractY?.Dispose();
        _h?.Dispose();
        _x?.Dispose();
        _y?.Dispose();
        _work?.Dispose();
        _tapsIn?.Dispose();
        _pcmIn?.Dispose();
        _pcmOut?.Dispose();
        _pcmOutStaging?.Dispose();
    }
}
