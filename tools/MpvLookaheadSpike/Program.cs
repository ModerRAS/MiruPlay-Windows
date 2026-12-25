using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MpvLookaheadSpike;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  probe --mpv <mpv.exe> --file <media> --out <prefix> [--buffer 30] [--af <mpv-audio-filter>] [--duration 15]");
            Console.WriteLine("        [--pause-at 2 --pause-for 3] [--seek-at 3 --seek-to 25] [--observe-ao-paused-ms 300]");
            Console.WriteLine("  run --mpv <mpv.exe> --fixture <media> --out <dir> [--scenario all|baseline|pause|near-end-pause|seek|near-end-seek|adelay|adelay-seek] [--buffer 30] [--delay-ms 6500]");
            return args.Length == 0 ? 2 : 0;
        }
        try
        {
            return args[0] switch
            {
                "probe" => await ProbeAsync(ParseOptions(args[1..])),
                "run" => await ScenarioRunner.RunAsync(ParseOptions(args[1..])),
                _ => throw new ArgumentException($"Unknown command: {args[0]}"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    public static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) throw new ArgumentException("Expected --option: " + a);
            var key = a[2..];
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw new ArgumentException("Missing value for " + a);
            result[key] = args[++i];
        }
        return result;
    }

    public static string Required(Dictionary<string, string> o, string key) =>
        o.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new ArgumentException("Missing --" + key);

    public static string? Opt(Dictionary<string, string> o, string key) => o.TryGetValue(key, out var v) ? v : null;

    public static double OptDouble(Dictionary<string, string> o, string key, double fallback) =>
        o.TryGetValue(key, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public static int OptInt(Dictionary<string, string> o, string key, int fallback) =>
        o.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public static string FormatValue(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Number => e.GetRawText(),
        _ => e.GetRawText(),
    };

    public static async Task<double?> TryGetNumberAsync(MpvIpcSession mpv, string name, int timeoutMs = 500)
    {
        try
        {
            var v = await mpv.GetPropertyAsync(name, timeoutMs);
            return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        }
        catch { return null; }
    }

    public static async Task<string> TryGetTextAsync(MpvIpcSession mpv, string name, int timeoutMs = 500)
    {
        try { return FormatValue(await mpv.GetPropertyAsync(name, timeoutMs)); } catch { return ""; }
    }

    public static List<string> BuildMpvArguments(string mpvFileLog, int bufferSeconds, string? audioFilter, string media, bool audioFilterIsRaw = false, bool loadScripts = true, string? captureWav = null, string channelLayout = "16", string? aoDriver = null, IReadOnlyList<string>? extraMpvArgs = null)
    {
        var a = new List<string>
        {
            "--no-config", "--terminal=no", "--input-terminal=no",
            "--vo=null",
            "--audio-channels=" + channelLayout, "--audio-samplerate=48000", "--audio-format=float",
            "--video-sync=audio", "--keep-open=no", "--idle=no", "--force-window=no",
            "--msg-level=all=v", "--log-file=" + mpvFileLog,
        };
        if (!string.IsNullOrWhiteSpace(captureWav))
        {
            a.Add("--ao=pcm");
            a.Add("--ao-pcm-file=" + captureWav);
            a.Add("--ao-pcm-waveheader=yes");
            a.Add("--ao-pcm-append=no");
            // Content capture only: ao=pcm's timed pacing is not a real device clock.
            a.Add("--untimed=yes");
        }
        else if (!string.IsNullOrWhiteSpace(aoDriver) && aoDriver != "null")
        {
            a.Add("--ao=" + aoDriver);
            if (extraMpvArgs != null) a.AddRange(extraMpvArgs);
        }
        else
        {
            a.Add("--ao=null");
            a.Add($"--ao-null-buffer={Format(bufferSeconds / 1000.0, "0.###")}");
            a.Add("--ao-null-outburst=1024");
            a.Add("--ao-null-latency=0");
            a.Add("--ao-null-untimed=no");
            a.Add("--ao-null-format=float");
        }
        if (loadScripts) a.Add("--load-scripts=no");
        if (!string.IsNullOrWhiteSpace(audioFilter)) a.Add(audioFilterIsRaw ? audioFilter : "--af=" + audioFilter);
        a.Add(media);
        return a;
    }

    private static string Format(double value, string fmt) => value.ToString(fmt, CultureInfo.InvariantCulture);

    public static readonly string[] ProbeProps =
    {
        "time-pos", "playback-time", "audio-pts", "video-pts", "pause", "eof-reached", "core-idle",
        "avsync", "total-avsync-change", "audio-delay", "vo-delay", "audio-speed-correction",
        "demuxer-cache-duration", "estimated-frame-number", "current-ao",
    };

    public static async Task<int> ProbeAsync(Dictionary<string, string> o)
    {
        var mpvPath = Required(o, "mpv");
        var file = Required(o, "file");
        var outPrefix = Required(o, "out");
        // --buffer is in ms for the probe (the mpv option takes seconds, fractional values work).
        var bufferMs = OptInt(o, "buffer", 30000);
        var duration = OptDouble(o, "duration", 15);
        var pauseAt = OptDouble(o, "pause-at", -1);
        var pauseFor = OptDouble(o, "pause-for", 3);
        var seekAt = OptDouble(o, "seek-at", -1);
        var seekTo = OptDouble(o, "seek-to", 0);
        var seek2At = OptDouble(o, "seek2-at", -1);
        var seek2To = OptDouble(o, "seek2-to", 0);
        var seek3At = OptDouble(o, "seek3-at", -1);
        var seek3To = OptDouble(o, "seek3-to", 0);
        var log = outPrefix + ".mpv.log";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPrefix))!);
        var gpuWorker = Opt(o, "gpu-worker") ?? "";
        var mpvArgs = BuildMpvArguments(log, bufferMs, Opt(o, "af"), file,
            loadScripts: string.IsNullOrWhiteSpace(gpuWorker) &&
                         Environment.GetEnvironmentVariable("MPV_LOOKAHEAD_NATIVE") != "1" &&
                         Environment.GetEnvironmentVariable("MPV_LOOKAHEAD_VK") != "1",
            captureWav: Opt(o, "capture"),
            channelLayout: Opt(o, "audio-channels") ?? "16",
            aoDriver: Opt(o, "ao"),
            extraMpvArgs: Opt(o, "extra-mpv-args")?.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.StartsWith("--") ? x : "--" + x).ToArray());
        var sw = Stopwatch.StartNew();
        var samples = new List<string>();
        var events = new List<ProbeEvent>();
        var gate = new object();
        Process? worker = null;
        var workerOut = new StringBuilder();
        var workerErr = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(gpuWorker))
        {
            var pipe = "miruplay-vk-" + Guid.NewGuid().ToString("N")[..16];
            var workerArgs = new List<string> { "--pipe", pipe };
            if (o.TryGetValue("gpu-p", out var gp)) { workerArgs.Add("--p"); workerArgs.Add(gp); }
            if (o.TryGetValue("gpu-q", out var gq)) { workerArgs.Add("--q"); workerArgs.Add(gq); }
            if (o.TryGetValue("gpu-length", out var gl)) { workerArgs.Add("--length"); workerArgs.Add(gl); }
            if (o.TryGetValue("gpu-taps", out var gt)) { workerArgs.Add("--taps"); workerArgs.Add(gt); }
            if (o.TryGetValue("gpu-shader-dir", out var gs)) { workerArgs.Add("--shader-dir"); workerArgs.Add(gs); }
            if (o.TryGetValue("gpu-device", out var gd)) { workerArgs.Add("--gpu-device"); workerArgs.Add(gd); }
            if (o.TryGetValue("worker-channels", out var wc)) { workerArgs.Add("--channels"); workerArgs.Add(wc); }
            var psi = new ProcessStartInfo(gpuWorker)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in workerArgs) psi.ArgumentList.Add(a);
            worker = Process.Start(psi) ?? throw new InvalidOperationException("failed to start GPU worker");
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.OutputDataReceived += (_, e) => { if (e.Data != null) lock (workerOut) workerOut.AppendLine(e.Data); };
            worker.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (workerErr) workerErr.AppendLine(e.Data);
                if (e.Data.StartsWith("WORKER_READY", StringComparison.Ordinal)) ready.TrySetResult(true);
                if (e.Data.StartsWith("WORKER_ERROR", StringComparison.Ordinal) || e.Data.StartsWith("WORKER_FATAL", StringComparison.Ordinal)) ready.TrySetResult(false);
            };
            worker.BeginOutputReadLine();
            worker.BeginErrorReadLine();
            var readyTask = await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(120)));
            if (readyTask != ready.Task || !await ready.Task || worker.HasExited)
            {
                if (!worker.HasExited) worker.Kill(true);
                throw new InvalidOperationException("GPU worker did not become ready: " + workerErr);
            }
            Environment.SetEnvironmentVariable("MPV_LOOKAHEAD_VK", "1");
            Environment.SetEnvironmentVariable("MPV_LOOKAHEAD_PIPE", pipe);
            Environment.SetEnvironmentVariable("MPV_LOOKAHEAD_ACCEPT_ANY", "1");
            AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "worker_ready", "pid=" + worker.Id, null));
        }
        var header = "wall_ms," + string.Join(",", ProbeProps.Select(p => p.Replace("-", "_"))) + ",working_set_mb,private_mb,peak_working_set_mb,worker_ws_mb,worker_private_mb,worker_peak_ws_mb";
        samples.Add(header);
        void AddEvent(ProbeEvent ev) { lock (gate) events.Add(ev); }
        void Flush()
        {
            File.WriteAllLines(outPrefix + ".samples.csv", samples);
            var eventLines = new List<string> { "wall_ms,event,detail,command_ms" };
            eventLines.AddRange(events.OrderBy(e => e.WallMs).Select(e => string.Join(",", e.WallMs, e.Event, e.Detail.Replace(",", ";"), e.CommandMs?.ToString("F1", CultureInfo.InvariantCulture) ?? "")));
            File.WriteAllLines(outPrefix + ".events.csv", eventLines);
        }
        var stdout = new StringBuilder(); var stderr = new StringBuilder();
        MpvIpcSession mpv;
        try
        {
            mpv = await MpvIpcSession.StartAsync(mpvPath, mpvArgs,
                stdout: s => { lock (stdout) stdout.AppendLine(s); },
                stderr: s => { lock (stderr) stderr.AppendLine(s); }, connectTimeoutMs: 30000);
        }
        catch
        {
            await Task.Delay(150);
            File.WriteAllText(outPrefix + ".startup-error.log",
                "---stdout---\n" + stdout + "\n---stderr---\n" + stderr + "\n---worker---\n" + workerErr);
            if (worker is { HasExited: false }) { try { worker.Kill(true); } catch { } }
            throw;
        }
        await using var mpvScope = mpv;
        AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "started", "pipe=" + mpv.PipeName, null));
        bool pauseStarted = false, seekStarted = false, seek2Started = false, seek3Started = false;
        double nextSample = 0;
        int pauseSeq = 0, seekSeq = 0;
        var controlTasks = new List<Task>();

        async Task PauseFlowAsync()
        {
            var seq = ++pauseSeq;
            var reqMs = sw.Elapsed.TotalMilliseconds;
            AddEvent(new ProbeEvent(reqMs, "pause_request", "seq=" + seq, null));
            try
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                await mpv.SetPropertyAsync("pause", true, 60000);
                var ackMs = sw.Elapsed.TotalMilliseconds;
                AddEvent(new ProbeEvent(ackMs, "pause_ack", "seq=" + seq, ackMs - t0));
                if (pauseFor > 0)
                {
                    var tHold = sw.Elapsed.TotalMilliseconds;
                    await Task.Delay(TimeSpan.FromSeconds(pauseFor));
                    AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "resume_request", "seq=" + seq + ";held_ms=" + Format(sw.Elapsed.TotalMilliseconds - tHold, "F1"), null));
                    var t1 = sw.Elapsed.TotalMilliseconds;
                    await mpv.SetPropertyAsync("pause", false, 60000);
                    var rMs = sw.Elapsed.TotalMilliseconds;
                    AddEvent(new ProbeEvent(rMs, "resume_ack", "seq=" + seq, rMs - t1));
                }
            }
            catch (Exception ex) { AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "pause_error", "seq=" + seq + ";err=" + ex.GetType().Name + ":" + ex.Message.Replace(",", ";"), null)); }
        }

        async Task SeekFlowAsync(double target)
        {
            var seq = ++seekSeq;
            AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "seek_request", "seq=" + seq + ";target=" + Format(target, "F3"), null));
            try
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                await mpv.SeekAsync(target, timeoutMs: 60000);
                var ackMs = sw.Elapsed.TotalMilliseconds;
                AddEvent(new ProbeEvent(ackMs, "seek_ack", "seq=" + seq, ackMs - t0));
            }
            catch (Exception ex) { AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "seek_error", "seq=" + seq + ";err=" + ex.GetType().Name + ":" + ex.Message.Replace(",", ";"), null)); }
        }

        while (sw.Elapsed.TotalSeconds < duration && !mpv.HasExited)
        {
            var t = sw.Elapsed.TotalSeconds;
            if (pauseAt >= 0 && !pauseStarted && t >= pauseAt) { pauseStarted = true; controlTasks.Add(Task.Run(PauseFlowAsync)); }
            if (seekAt >= 0 && !seekStarted && t >= seekAt) { seekStarted = true; controlTasks.Add(Task.Run(() => SeekFlowAsync(seekTo))); }
            if (seek2At >= 0 && !seek2Started && t >= seek2At) { seek2Started = true; controlTasks.Add(Task.Run(() => SeekFlowAsync(seek2To))); }
            if (seek3At >= 0 && !seek3Started && t >= seek3At) { seek3Started = true; controlTasks.Add(Task.Run(() => SeekFlowAsync(seek3To))); }
            if (t >= nextSample)
            {
                var vals = new List<string>();
                foreach (var p in ProbeProps) vals.Add(await TryGetTextAsync(mpv, p, 400));
                var mem = mpv.GetMemorySnapshot();
                vals.Add(Format(mem.WorkingSet / 1048576.0, "F1"));
                vals.Add(Format(mem.PrivateBytes / 1048576.0, "F1"));
                vals.Add(Format(mem.PeakWorkingSet / 1048576.0, "F1"));
                if (worker != null && !worker.HasExited)
                {
                    worker.Refresh();
                    vals.Add(Format(worker.WorkingSet64 / 1048576.0, "F1"));
                    vals.Add(Format(worker.PrivateMemorySize64 / 1048576.0, "F1"));
                    vals.Add(Format(worker.PeakWorkingSet64 / 1048576.0, "F1"));
                }
                else { vals.Add(""); vals.Add(""); vals.Add(""); }
                var wall = sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
                samples.Add(wall + "," + string.Join(",", vals));
                nextSample += 0.2;
                Flush();
            }
            await Task.Delay(20);
        }
        var exit = mpv.HasExited ? mpv.SafeExit() : null;
        AddEvent(new ProbeEvent(sw.Elapsed.TotalMilliseconds, "probe_end", "exit=" + (exit?.ToString() ?? "running") + ";exited=" + mpv.HasExited, null));
        if (worker != null)
        {
            try
            {
                if (!worker.WaitForExit(3000)) { worker.Kill(true); worker.WaitForExit(3000); }
            }
            catch { }
            File.WriteAllText(outPrefix + ".worker.log", workerOut.ToString());
            File.WriteAllText(outPrefix + ".worker.err.log", workerErr.ToString());
            Environment.SetEnvironmentVariable("MPV_LOOKAHEAD_VK", null);
            Environment.SetEnvironmentVariable("MPV_LOOKAHEAD_PIPE", null);
        }
        Flush();
        File.WriteAllText(outPrefix + ".stderr.log", stderr.ToString());
        var rows = samples.Count - 1;
        Console.WriteLine($"probe done: wall={sw.Elapsed.TotalSeconds:F3}s exit={exit?.ToString() ?? "running"} rows={rows} prefix={outPrefix}");
        foreach (var ev in events.OrderBy(e => e.WallMs)) Console.WriteLine($"  event {ev.WallMs,9:F1} ms {ev.Event,-14} {ev.Detail} {(ev.CommandMs.HasValue ? "ack_ms=" + ev.CommandMs.Value.ToString("F1", CultureInfo.InvariantCulture) : "")}");
        return 0;
    }
}

public sealed record ProbeEvent(double WallMs, string Event, string Detail, double? CommandMs);
