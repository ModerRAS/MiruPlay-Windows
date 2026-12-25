using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MpvLookaheadSpike;

/// <summary>Runs reproducible stock-mpv lifecycle probes for the AES67 lookahead spike.</summary>
public static class ScenarioRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed record Scenario(
        string Name, string Fixture, int BufferMs, double Duration, double PauseAt = -1, double PauseFor = 2,
        double SeekAt = -1, double SeekTo = 0, double Seek2At = -1, double Seek2To = 0, double Seek3At = -1, double Seek3To = 0,
        string? Af = null, string Expectation = "");

    private sealed class ScenarioResult
    {
        public string Name = "", Fixture = "", Expectation = "", Verdict = "", Note = "";
        public bool NaturalExit; public int? ExitCode; public double ProbeWallSeconds;
        public double? PauseRequestMs, PauseAckMs, PauseAckCmdMs, ResumeAckCmdMs, SeekAckMs;
        public int SeekAckCount; public double? SeekAckMaxCmdMs;
        public double? LastTimePos, MaxTimePos; public int MaxFrames; public double MaxWorkingSetMb, MaxPrivateMb;
        public double? MpvAudioEofLogSec, MpvDrainTimeoutLogSec, MpvStartAudioLogSec, MpvFirstDelayDiffSec;
        public bool PauseTimeStayedFrozen, AlignedSamples;
    }

    public static async Task<int> RunAsync(Dictionary<string, string> options)
    {
        var mpv = Program.Required(options, "mpv");
        var fixtures = Program.Required(options, "fixtures");
        var outDir = Path.GetFullPath(Program.Required(options, "out"));
        var only = Program.Opt(options, "scenario") ?? "all";
        var f12 = Path.Combine(fixtures, "mimo16_12s.mkv");
        var f75 = Path.Combine(fixtures, "mimo16_75s.mkv");
        foreach (var f in new[] { f12, f75 })
            if (!File.Exists(f)) throw new FileNotFoundException("Fixture missing; run make-fixtures.ps1 first", f);
        Directory.CreateDirectory(outDir);

        var scenarios = new List<Scenario>
        {
            new("eof_drain_buf30", f12, 30000, 18, Expectation: "12 s program must drain naturally at about 12 s"),
            new("pause_pre_eof_buf30", f75, 30000, 6, PauseAt: 2, PauseFor: 2, Expectation: "pause/resume before audio EOF should be acknowledged promptly"),
            new("pause_after_audio_eof_buf30", f12, 30000, 26, PauseAt: 2, PauseFor: 2, Expectation: "pause after audio EOF with queued PCM must not block and lose audio"),
            new("seek_buf30", f12, 30000, 13, SeekAt: 2, SeekTo: 4, Expectation: "seek must be prompt, re-anchor time, and still drain at natural EOF"),
            new("rapid_seek_buf30", f12, 30000, 9, SeekAt: 2, SeekTo: 4, Seek2At: 2.15, Seek2To: 10, Seek3At: 2.3, Seek3To: 8, Expectation: "three rapid seeks must all be prompt and the last target must win without stale playback"),
            new("seek_while_paused_buf30", f75, 30000, 7, PauseAt: 1, PauseFor: 4, SeekAt: 2, SeekTo: 20, Expectation: "seek while paused must be prompt and keep the session paused"),
            new("adelay_startup_6500ms", f12, 200, 7, Af: "adelay=6500:all=1", Expectation: "lookahead filter must not shift A/V or skip early audio"),
            new("adelay_natural_eof_6500ms", f12, 200, 22, Af: "adelay=6500:all=1", Expectation: "lookahead filter must not extend program duration by D"),
            new("prefill_startup_6500ms", f12, 200, 7, Af: "lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]", Expectation: "upstream node that prefills then preserves original timestamps must start aligned"),
            new("prefill_eof_6500ms", f12, 200, 14, Af: "lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]", Expectation: "prefill model must end at program duration without an extra D tail"),
            new("prefill_seek_6500ms", f12, 200, 11, SeekAt: 2, SeekTo: 4, Af: "lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]", Expectation: "prefill model must re-prime after seek and preserve the new target timeline"),
            new("prefill_pause_6500ms", f12, 200, 16, PauseAt: 2, PauseFor: 2, Af: "lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]", Expectation: "prefill model with a small AO queue must pause and resume without blocking"),
            new("memory_buf200_default", f75, 200, 2.5, Expectation: "reference process memory with default audio buffer"),
            new("memory_buf30", f75, 30000, 2.5, Expectation: "measure memory cost of 30 s AO buffer at 16ch float32"),
        };
        var selected = only.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? scenarios
            : scenarios.Where(s => s.Name.Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0) throw new ArgumentException("Unknown scenario: " + only);

        WriteEnvironment(mpv, outDir);
        var results = new List<ScenarioResult>();
        foreach (var sc in selected)
        {
            Console.WriteLine($"=== {sc.Name} ===");
            var prefix = Path.Combine(outDir, sc.Name);
            var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mpv"] = mpv, ["file"] = sc.Fixture, ["out"] = prefix,
                ["buffer"] = sc.BufferMs.ToString(CultureInfo.InvariantCulture),
                ["duration"] = sc.Duration.ToString("0.###", CultureInfo.InvariantCulture),
            };
            if (sc.PauseAt >= 0) { opt["pause-at"] = sc.PauseAt.ToString("0.###", CultureInfo.InvariantCulture); opt["pause-for"] = sc.PauseFor.ToString("0.###", CultureInfo.InvariantCulture); }
            if (sc.SeekAt >= 0) { opt["seek-at"] = sc.SeekAt.ToString("0.###", CultureInfo.InvariantCulture); opt["seek-to"] = sc.SeekTo.ToString("0.###", CultureInfo.InvariantCulture); }
            if (sc.Seek2At >= 0) { opt["seek2-at"] = sc.Seek2At.ToString("0.###", CultureInfo.InvariantCulture); opt["seek2-to"] = sc.Seek2To.ToString("0.###", CultureInfo.InvariantCulture); }
            if (sc.Seek3At >= 0) { opt["seek3-at"] = sc.Seek3At.ToString("0.###", CultureInfo.InvariantCulture); opt["seek3-to"] = sc.Seek3To.ToString("0.###", CultureInfo.InvariantCulture); }
            if (!string.IsNullOrWhiteSpace(sc.Af)) opt["af"] = sc.Af!;
            var runExit = await Program.ProbeAsync(opt);
            if (runExit != 0) throw new InvalidOperationException("probe failed for " + sc.Name);
            results.Add(Analyze(sc, prefix));
        }

        WriteSummary(outDir, results);
        Console.WriteLine("=== summary ===");
        foreach (var x in results) Console.WriteLine($"{x.Name,-32} {x.Verdict,-12} {x.Note}");
        return 0;
    }

    private static ScenarioResult Analyze(Scenario sc, string prefix)
    {
        var r = new ScenarioResult { Name = sc.Name, Fixture = Path.GetFileName(sc.Fixture), Expectation = sc.Expectation };
        var samples = ReadCsv(prefix + ".samples.csv").Where(x => x.TryGetValue("wall_ms", out var w) && double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out _)).ToList();
        var events = ReadCsv(prefix + ".events.csv");
        foreach (var e in events)
        {
            var ev = e.GetValueOrDefault("event", "");
            var wall = ParseD(e.GetValueOrDefault("wall_ms", ""));
            var cmd = ParseD(e.GetValueOrDefault("command_ms", ""));
            switch (ev)
            {
                case "pause_request": r.PauseRequestMs = wall; break;
                case "pause_ack": r.PauseAckMs = wall; r.PauseAckCmdMs = cmd; break;
                case "resume_ack": r.ResumeAckCmdMs = cmd; break;
                case "seek_ack": r.SeekAckMs = cmd; r.SeekAckCount++; r.SeekAckMaxCmdMs = Math.Max(r.SeekAckMaxCmdMs ?? 0, cmd ?? 0); break;
                case "probe_end":
                    var detail = e.GetValueOrDefault("detail", "");
                    r.NaturalExit = detail.Contains("exited=True", StringComparison.Ordinal);
                    var mExit = Regex.Match(detail, @"exit=(-?\d+)");
                    if (mExit.Success) r.ExitCode = int.Parse(mExit.Value[5..], CultureInfo.InvariantCulture);
                    var mWall = Regex.Match(detail, @"elapsed=([0-9.]+)");
                    if (mWall.Success) r.ProbeWallSeconds = ParseD(mWall.Groups[1].Value) ?? 0;
                    break;
            }
        }
        if (r.ProbeWallSeconds == 0) r.ProbeWallSeconds = ParseD(samples.LastOrDefault()?.GetValueOrDefault("wall_ms", "") ?? "") is { } ms ? ms / 1000.0 : 0;
        double maxPos = double.NegativeInfinity;
        foreach (var s in samples)
        {
            if (ParseD(s.GetValueOrDefault("time_pos", "")) is { } tp)
            {
                r.LastTimePos = tp;
                if (tp > maxPos) maxPos = tp;
            }
            if (int.TryParse(s.GetValueOrDefault("estimated_frame_number", ""), out var f)) r.MaxFrames = Math.Max(r.MaxFrames, f);
            if (ParseD(s.GetValueOrDefault("time_pos", "")) is { } samplePos && ParseD(s.GetValueOrDefault("audio_pts", "")) is { } sampleAudio && Math.Abs(sampleAudio - samplePos) < 0.25)
                r.AlignedSamples = true;
            var ws = ParseD(s.GetValueOrDefault("working_set_mb", "")) ?? 0;
            var priv = ParseD(s.GetValueOrDefault("private_mb", "")) ?? 0;
            r.MaxWorkingSetMb = Math.Max(r.MaxWorkingSetMb, ws);
            r.MaxPrivateMb = Math.Max(r.MaxPrivateMb, priv);
        }
        if (double.IsNegativeInfinity(maxPos)) r.MaxTimePos = null; else r.MaxTimePos = maxPos;
        if (sc.SeekAt >= 0)
        {
            var before = samples.Where(s => (ParseD(s.GetValueOrDefault("wall_ms", "")) ?? 0) < (r.PauseAckMs ?? sc.SeekAt * 1000) && ParseD(s.GetValueOrDefault("time_pos", "")) is { } p && p < sc.SeekTo - 0.2).ToList();
            var after = samples.Where(s => (ParseD(s.GetValueOrDefault("wall_ms", "")) ?? 0) > (r.PauseAckMs ?? sc.SeekAt * 1000) + 250 && ParseD(s.GetValueOrDefault("time_pos", "")) is { } p && p >= sc.SeekTo - 0.1).ToList();
            if (before.Count > 0 && after.Count > 0) r.PauseTimeStayedFrozen = true; // reused field: saw position jump across seek
        }

        var logPath = prefix + ".mpv.log";
        if (File.Exists(logPath))
        {
            foreach (var line in File.ReadLines(logPath))
            {
                if (line.Contains("audio EOF reached", StringComparison.Ordinal)) r.MpvAudioEofLogSec ??= ExtractMpvTime(line);
                if (line.Contains("drain timeout", StringComparison.Ordinal)) r.MpvDrainTimeoutLogSec ??= ExtractMpvTime(line);
                if (line.Contains("starting audio playback", StringComparison.Ordinal)) r.MpvStartAudioLogSec ??= ExtractMpvTime(line);
                if (line.Contains("delaying audio start", StringComparison.Ordinal) && r.MpvFirstDelayDiffSec == null)
                {
                    var m = Regex.Match(line, @"delaying audio start ([0-9.]+) vs\. ([0-9.]+), diff=([0-9.]+)");
                    if (m.Success) r.MpvFirstDelayDiffSec = ParseD(m.Groups[3].Value);
                }
            }
        }
        DecideVerdict(sc, r);
        return r;
    }

    private static void DecideVerdict(Scenario sc, ScenarioResult r)
    {
        switch (sc.Name)
        {
            case "eof_drain_buf30":
                r.Verdict = r.NaturalExit && r.ProbeWallSeconds is > 11.5 and < 14.5 ? "PASS" : "FAIL";
                r.Note = $"natural_exit={r.NaturalExit} wall={r.ProbeWallSeconds:F2}s frames={r.MaxFrames}";
                break;
            case "pause_pre_eof_buf30":
                r.Verdict = (r.PauseAckCmdMs ?? 9999) < 500 && (r.ResumeAckCmdMs ?? 9999) < 500 ? "PASS" : "FAIL";
                r.Note = $"pause_ack={r.PauseAckCmdMs:F1}ms resume_ack={r.ResumeAckCmdMs:F1}ms audio_eof_log={r.MpvAudioEofLogSec?.ToString("F2", CultureInfo.InvariantCulture) ?? "none"}";
                break;
            case "pause_after_audio_eof_buf30":
                r.Verdict = (r.PauseAckCmdMs ?? 0) > 5000 ? "FAIL" : "PASS";
                r.Note = $"pause_ack={r.PauseAckCmdMs?.ToString("F1", CultureInfo.InvariantCulture) ?? "never"}ms drain_timeout_log={r.MpvDrainTimeoutLogSec?.ToString("F2", CultureInfo.InvariantCulture) ?? "none"} wall={r.ProbeWallSeconds:F2}s";
                break;
            case "seek_buf30":
                r.Verdict = (r.SeekAckMs ?? 9999) < 500 && r.NaturalExit && r.PauseTimeStayedFrozen ? "PASS" : "FAIL";
                r.Note = $"seek_ack={r.SeekAckMs:F1}ms wall={r.ProbeWallSeconds:F2}s natural_exit={r.NaturalExit}";
                break;
            case "seek_while_paused_buf30":
                r.Verdict = (r.PauseAckCmdMs ?? 9999) < 500 && (r.SeekAckMs ?? 9999) < 500 && r.PauseTimeStayedFrozen ? "PASS" : "FAIL";
                r.Note = $"pause_ack={r.PauseAckCmdMs:F1}ms seek_ack={r.SeekAckMs:F1}ms max_time_pos={r.MaxTimePos:F2}s";
                break;
            case "rapid_seek_buf30":
                r.Verdict = r.SeekAckCount == 3 && (r.SeekAckMaxCmdMs ?? 9999) < 500 && r.NaturalExit && (r.LastTimePos ?? 0) > 11.5 ? "PASS" : "FAIL";
                r.Note = $"seek_acks={r.SeekAckCount} max_seek_ack={r.SeekAckMaxCmdMs:F1}ms final_time_pos={r.LastTimePos:F2}s natural_exit={r.NaturalExit} wall={r.ProbeWallSeconds:F2}s";
                break;
            case "adelay_startup_6500ms":
                r.Verdict = (r.MpvStartAudioLogSec ?? 0) > 6.0 ? "FAIL" : "PASS";
                r.Note = $"mpv_delays_audio_start={r.MpvFirstDelayDiffSec:F3}s audio_starts_at={r.MpvStartAudioLogSec:F2}s video_time_plays_from_0";
                break;
            case "adelay_natural_eof_6500ms":
                r.Verdict = r.NaturalExit && r.ProbeWallSeconds > 17.5 ? "FAIL" : "PASS";
                r.Note = $"program=12.0s wall={r.ProbeWallSeconds:F2}s natural_exit={r.NaturalExit} (extra tail)";
                break;
            case "prefill_startup_6500ms":
                r.Verdict = r.MpvFirstDelayDiffSec == null && (r.MpvStartAudioLogSec ?? 99) < 1.0 && r.AlignedSamples && (r.MaxTimePos ?? 0) > 6.0 ? "PASS" : "FAIL";
                r.Note = $"audio_start={r.MpvStartAudioLogSec:F3}s delay_start_diff={(r.MpvFirstDelayDiffSec?.ToString("F3", CultureInfo.InvariantCulture) ?? "none")} aligned_props={r.AlignedSamples} max_pos={r.MaxTimePos:F2}s";
                break;
            case "prefill_eof_6500ms":
                r.Verdict = r.NaturalExit && r.ProbeWallSeconds is > 11.5 and < 13.5 && r.AlignedSamples ? "PASS" : "FAIL";
                r.Note = $"program=12.0s wall={r.ProbeWallSeconds:F2}s natural_exit={r.NaturalExit} aligned_props={r.AlignedSamples}";
                break;
            case "prefill_seek_6500ms":
                r.Verdict = r.NaturalExit && r.ProbeWallSeconds is > 9.0 and < 11.5 && (r.SeekAckMs ?? 9999) < 500 && r.AlignedSamples ? "PASS" : "FAIL";
                r.Note = $"seek={sc.SeekTo:F1}s seek_ack={r.SeekAckMs:F1}ms wall={r.ProbeWallSeconds:F2}s natural_exit={r.NaturalExit} aligned_props={r.AlignedSamples}";
                break;
            case "prefill_pause_6500ms":
                r.Verdict = (r.PauseAckCmdMs ?? 9999) < 500 && (r.ResumeAckCmdMs ?? 9999) < 500 ? "PASS" : "FAIL";
                r.Note = $"pause_ack={r.PauseAckCmdMs:F1}ms resume_ack={r.ResumeAckCmdMs:F1}ms wall={r.ProbeWallSeconds:F2}s natural_exit={r.NaturalExit}";
                break;
            default:
                r.Verdict = "INFO";
                r.Note = $"peak_ws={r.MaxWorkingSetMb:F1}MiB peak_private={r.MaxPrivateMb:F1}MiB";
                break;
        }
    }

    private static double? ExtractMpvTime(string line)
    {
        var m = Regex.Match(line, @"^\[\s*([0-9.]+)\]");
        return m.Success ? ParseD(m.Groups[1].Value) : null;
    }

    private static double? ParseD(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static List<Dictionary<string, string>> ReadCsv(string path)
    {
        var rows = new List<Dictionary<string, string>>();
        if (!File.Exists(path)) return rows;
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0) return rows;
        var header = lines[0].Split(',');
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            var cells = line.Split(',');
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Length; i++) row[header[i]] = i < cells.Length ? cells[i] : "";
            rows.Add(row);
        }
        return rows;
    }

    private static void WriteEnvironment(string mpv, string outDir)
    {
        var sb = new StringBuilder();
        try
        {
            var psi = new ProcessStartInfo(mpv) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
            p.WaitForExit(5000);
            sb.AppendLine(stdout.GetAwaiter().GetResult()); sb.AppendLine(stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex) { sb.AppendLine("version query failed: " + ex.Message); }
        sb.AppendLine($"host={Environment.MachineName} os={Environment.OSVersion} cpus={Environment.ProcessorCount}");
        sb.AppendLine($"utc={DateTimeOffset.UtcNow:O}");
        File.WriteAllText(Path.Combine(outDir, "environment.txt"), sb.ToString());
    }

    private static void WriteSummary(string outDir, List<ScenarioResult> results)
    {
        var csv = new StringBuilder();
        csv.AppendLine("scenario,fixture,verdict,expectation,natural_exit,exit_code,probe_wall_s,pause_ack_cmd_ms,resume_ack_cmd_ms,seek_ack_ms,last_time_pos_s,max_time_pos_s,max_frames,peak_working_set_mib,peak_private_mib,mpv_audio_eof_log_s,mpv_drain_timeout_log_s,mpv_start_audio_log_s,first_delay_diff_s,note");
        foreach (var r in results)
        {
            string F(double? v, string fmt = "F2") => v?.ToString(fmt, CultureInfo.InvariantCulture) ?? "";
            csv.AppendLine(string.Join(",", r.Name, r.Fixture, r.Verdict, r.Expectation.Replace(",", ";"), r.NaturalExit, r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "", F(r.ProbeWallSeconds), F(r.PauseAckCmdMs, "F1"), F(r.ResumeAckCmdMs, "F1"), F(r.SeekAckMs, "F1"), F(r.LastTimePos, "F3"), F(r.MaxTimePos, "F3"), r.MaxFrames.ToString(CultureInfo.InvariantCulture), F(r.MaxWorkingSetMb, "F1"), F(r.MaxPrivateMb, "F1"), F(r.MpvAudioEofLogSec), F(r.MpvDrainTimeoutLogSec), F(r.MpvStartAudioLogSec, "F3"), F(r.MpvFirstDelayDiffSec, "F3"), r.Note.Replace(",", ";")));
        }
        File.WriteAllText(Path.Combine(outDir, "summary.csv"), csv.ToString());
        File.WriteAllText(Path.Combine(outDir, "summary.json"), JsonSerializer.Serialize(results, JsonOptions));
    }
}
