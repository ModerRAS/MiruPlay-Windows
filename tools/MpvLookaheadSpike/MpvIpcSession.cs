using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace MpvLookaheadSpike;

/// <summary>Small mpv JSON IPC client for the lookahead spike. It only drives a stock mpv CLI; no product code is linked into mpv.</summary>
public sealed class MpvIpcSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _readLoop;
    private long _nextId;
    public string PipeName { get; }
    public int ProcessId => _process.Id;

    private MpvIpcSession(Process process, NamedPipeClientStream pipe, string pipeName)
    {
        _process = process;
        _pipe = pipe;
        PipeName = pipeName;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 16384, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 16384, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public static async Task<MpvIpcSession> StartAsync(
        string mpvPath, IReadOnlyList<string> arguments, string? workingDirectory = null,
        Action<string>? stdout = null, Action<string>? stderr = null, int connectTimeoutMs = 10000)
    {
        var pipeName = "mpv-lookahead-" + Guid.NewGuid().ToString("N")[..12];
        var psi = new ProcessStartInfo(mpvPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--input-ipc-server=" + @"\\.\pipe\" + pipeName);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mpv");
        if (stdout != null) process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout(e.Data); };
        if (stderr != null) process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(connectTimeoutMs);
        try
        {
            await pipe.ConnectAsync(cts.Token);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            pipe.Dispose();
            throw new TimeoutException($"Could not connect to mpv IPC pipe {pipeName} (exit={SafeExit(process)})");
        }
        return new MpvIpcSession(process, pipe, pipeName);
    }

    public async Task<JsonElement> RequestAsync(int timeoutMs, params object?[] args)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[id] = tcs;
        var json = JsonSerializer.Serialize(new { command = args, request_id = id });
        await _writeLock.WaitAsync();
        try { await _writer.WriteLineAsync(json); } finally { _writeLock.Release(); }
        using var delayCts = new CancellationTokenSource();
        var delay = Task.Delay(timeoutMs, delayCts.Token);
        var done = await Task.WhenAny(tcs.Task, delay);
        if (done != tcs.Task)
        {
            lock (_gate) _pending.Remove(id);
            throw new TimeoutException($"mpv command timed out after {timeoutMs} ms: {json}");
        }
        delayCts.Cancel();
        var response = await tcs.Task;
        if (response.TryGetProperty("error", out var err) && err.GetString() != "success")
            throw new InvalidOperationException($"mpv command failed ({err}): {json}");
        return response.TryGetProperty("data", out var data) ? data : default;
    }

    public async Task<JsonElement> GetPropertyAsync(string name, int timeoutMs = 5000) => await RequestAsync(timeoutMs, "get_property", name);

    public async Task SetPropertyAsync(string name, object value, int timeoutMs = 5000) { await RequestAsync(timeoutMs, "set_property", name, value); }

    public async Task SeekAsync(double seconds, string flags = "absolute+exact", int timeoutMs = 5000) { await RequestAsync(timeoutMs, "seek", seconds, flags); }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _reader.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("request_id", out var rid) && rid.TryGetInt64(out var id))
                {
                    TaskCompletionSource<JsonElement>? tcs;
                    lock (_gate) { _pending.Remove(id, out tcs); }
                    tcs?.TrySetResult(root.Clone());
                }
            }
            List<TaskCompletionSource<JsonElement>> ended;
            lock (_gate) { ended = _pending.Values.ToList(); _pending.Clear(); }
            foreach (var t in ended) t.TrySetException(new EndOfStreamException("mpv IPC closed"));
        }
        catch (Exception ex)
        {
            List<TaskCompletionSource<JsonElement>> waiting;
            lock (_gate) { waiting = _pending.Values.ToList(); _pending.Clear(); }
            foreach (var t in waiting) t.TrySetException(ex);
        }
    }

    public bool HasExited => _process.HasExited;
    public (long WorkingSet, long PrivateBytes, long PeakWorkingSet) GetMemorySnapshot()
    {
        try
        {
            _process.Refresh();
            return (_process.WorkingSet64, _process.PrivateMemorySize64, _process.PeakWorkingSet64);
        }
        catch { return (0, 0, 0); }
    }
    public int? SafeExit() => _process.HasExited ? _process.ExitCode : null;
    private static int? SafeExit(Process p) { try { return p.HasExited ? p.ExitCode : null; } catch { return null; } }
    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try { await _process.WaitForExitAsync(cts.Token); return true; } catch (OperationCanceledException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        try { if (!_process.HasExited) await RequestAsync(500, "quit"); } catch { }
        if (!await WaitForExitAsync(TimeSpan.FromSeconds(5)))
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        }
        try { _writer.Dispose(); } catch { }
        try { _pipe.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
    }
}
