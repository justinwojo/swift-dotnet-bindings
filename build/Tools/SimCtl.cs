// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common.Tooling;
using Serilog;

/// <summary>
/// Manages iOS Simulator lifecycle: device discovery, boot, app install/launch,
/// and crash diagnostics. Replaces the simctl bash patterns in run-runtime-tests.sh.
/// </summary>
public static class SimCtl
{
    public record SimDevice(string Udid, string Name, string State, bool IsAvailable, string Runtime);

    /// <summary>
    /// Describes a family of Apple simulators (iOS iPhone, tvOS Apple TV, ...) for device discovery.
    /// Keeping the selection criteria in one record avoids sprawling per-family EnsureBooted overloads
    /// and makes it obvious why a given booted device was picked.
    /// </summary>
    public record SimDeviceFamily(
        string DisplayName,
        string RuntimeFilter,
        string NameContains,
        IReadOnlyList<string> PreferredDevices);

    public static readonly SimDeviceFamily IOSiPhoneFamily = new(
        DisplayName: "iPhone",
        RuntimeFilter: "iOS",
        NameContains: "iPhone",
        PreferredDevices: ["iPhone 16", "iPhone 16 Pro", "iPhone 15 Pro", "iPhone 15"]);

    public static readonly SimDeviceFamily TvOSAppleTVFamily = new(
        DisplayName: "Apple TV",
        RuntimeFilter: "tvOS",
        NameContains: "Apple TV",
        PreferredDevices: ["Apple TV 4K (3rd generation)", "Apple TV 4K", "Apple TV"]);

    static readonly string CrashLogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library/Logs/DiagnosticReports");

    // --- Device Discovery ---

    /// <summary>
    /// Lists all available simulator devices, optionally filtered by runtime keyword (e.g., "iOS").
    /// Replaces the inline Python JSON parsing in run-runtime-tests.sh.
    /// </summary>
    public static IReadOnlyList<SimDevice> ListDevices(string? runtimeFilter = null)
    {
        var json = RunSimctl(ListBound, "list", "devices", "available", "-j");

        var doc = JsonDocument.Parse(json);
        var devices = new List<SimDevice>();

        foreach (var runtime in doc.RootElement.GetProperty("devices").EnumerateObject())
        {
            if (runtimeFilter != null &&
                !runtime.Name.Contains(runtimeFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var device in runtime.Value.EnumerateArray())
            {
                devices.Add(new SimDevice(
                    Udid: device.GetProperty("udid").GetString()!,
                    Name: device.GetProperty("name").GetString()!,
                    State: device.GetProperty("state").GetString()!,
                    IsAvailable: device.GetProperty("isAvailable").GetBoolean(),
                    Runtime: runtime.Name));
            }
        }

        return devices;
    }

    /// <summary>
    /// Returns an already-booted simulator, or finds a preferred one and boots it.
    /// Defaults to the iPhone family for backwards compatibility with the iOS runner.
    /// </summary>
    public static SimDevice EnsureBootedDevice(SimDeviceFamily? family = null)
    {
        family ??= IOSiPhoneFamily;

        // Check for already-booted
        var booted = ListDevices(family.RuntimeFilter)
            .FirstOrDefault(d => d.State == "Booted"
                && d.Name.Contains(family.NameContains, StringComparison.OrdinalIgnoreCase));
        if (booted != null)
        {
            Log.Information("Using already-booted {Family} simulator: {Name} ({Udid})",
                family.DisplayName, booted.Name, booted.Udid);
            return booted;
        }

        var available = ListDevices(family.RuntimeFilter)
            .Where(d => d.IsAvailable
                && d.Name.Contains(family.NameContains, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var device = family.PreferredDevices
            .Select(pref => available.FirstOrDefault(d => d.Name == pref))
            .FirstOrDefault(d => d != null)
            ?? available.FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"No available {family.DisplayName} simulator found. Install one via Xcode.");

        Log.Information("Booting {Family} simulator: {Name} ({Udid})",
            family.DisplayName, device.Name, device.Udid);
        Boot(device.Udid);
        return device;
    }

    // --- Lifecycle ---

    public static void Boot(string udid)
    {
        ProcessTasks.StartProcess("xcrun", $"simctl boot {udid}",
                timeout: 60_000)
            .AssertWaitForExit();
        Log.Information("Waiting for simulator to finish booting...");
        ProcessTasks.StartProcess("xcrun", $"simctl bootstatus {udid} -b",
                timeout: 120_000)
            .AssertWaitForExit();
        Log.Information("Simulator booted.");
    }

    public static void Install(string udid, string appPath)
    {
        Log.Information("Installing app...");
        RunSimctl(InstallBound, "install", udid, appPath);
    }

    /// <summary>
    /// Removes the app and its data container. An app that is not installed is not an error, so the
    /// next <see cref="Install"/> cannot be mistaken for an earlier build under the same bundle ID.
    /// </summary>
    public static void Uninstall(string udid, string bundleId) =>
        RunSimctl(InstallBound, "uninstall", udid, bundleId);

    // Generous: a loaded host takes minutes over a call that is normally instant. They exist so a
    // CoreSimulator that stopped answering fails the run instead of hanging it.
    static readonly TimeSpan ListBound = TimeSpan.FromMinutes(3);
    static readonly TimeSpan InstallBound = TimeSpan.FromMinutes(10);

    /// <summary>Runs one simctl command and returns its stdout; a failure or an overrun throws, naming the command.</summary>
    static string RunSimctl(TimeSpan bound, params string[] arguments)
    {
        var command = "simctl " + string.Join(" ", arguments);
        var info = new ProcessStartInfo("xcrun")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("simctl");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{command}: could not start xcrun.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // The pipes count against the bound too: a descendant that outlives simctl can hold them open.
        var clock = Stopwatch.StartNew();
        if (!process.WaitForExit((int)bound.TotalMilliseconds) ||
            !Task.WaitAll([stdout, stderr], bound - clock.Elapsed + TimeSpan.FromSeconds(5)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* Best-effort */ }
            throw new InvalidOperationException($"{command}: no answer within {bound.TotalSeconds:0} s.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command}: exit {process.ExitCode}: {stderr.Result.Trim()}");
        return stdout.Result;
    }

    /// <summary>
    /// Whether the app's process ever existed, for a launch that ran out of its budget: the PID simctl
    /// printed or launchd listed while it was still running, else a crash report or a log line from
    /// the app since <paramref name="launchedAt"/>. It tells a slow or broken app from a simulator that
    /// never started one.
    /// </summary>
    public static string DescribeAppProcess(string udid, string bundleId, string appName, LaunchResult launch, DateTime launchedAt)
    {
        if ((launch.HungStacks?.Pid ?? HungProcessSampler.ParseSimctlLaunchPid(launch.Output, bundleId)) is { } pid)
            return $"the app process existed (pid {pid})";
        if (FindLatestCrashLog(appName) is { } crash && File.GetLastWriteTime(crash) >= launchedAt)
            return $"the app process existed and crashed ({crash})";
        // ReadLog looks back in whole minutes, far enough to reach an earlier launch of the same app.
        var logged = ReadLog(udid, DateTime.Now - launchedAt, appName).Split('\n')
            .FirstOrDefault(l => l.Contains($" {appName}[", StringComparison.Ordinal)
                && l.Length >= 23 && DateTime.TryParse(l[..23], CultureInfo.InvariantCulture, out var at) && at >= launchedAt);
        return logged != null
            ? $"the app process existed and logged: {logged.Trim()}"
            : "the app process never existed as far as the simulator shows: simctl printed no PID, launchd listed no job, and there is no crash report or log line from it";
    }

    /// <summary>
    /// Launches app on simulator, captures console output, and detects test completion or crash.
    /// Waits for RESULTS FLUSHED marker before checking TEST SUCCESS/TEST FAILURE to ensure
    /// JSONL results are fully written before the process is killed.
    /// <paramref name="appName"/> identifies which crash logs to search for on the non-happy-path
    /// (prefix-matched against <c>{appName}*.ips</c>); callers MUST pass the exact basename of
    /// the app they launched — bundleId is shared across iOS and tvOS so we can't derive it.
    /// </summary>
    public static LaunchResult Launch(string udid, string bundleId, string[] args, TimeSpan timeout, string appName)
    {
        var launchArgs = string.Join(" ", args);
        var output = new ConcurrentQueue<string>();

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "xcrun",
            Arguments = $"simctl launch --console --terminate-running-process {udid} {bundleId} {launchArgs}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        process.OutputDataReceived += (_, e) => { if (e.Data != null) output.Enqueue(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) output.Enqueue(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var sw = Stopwatch.StartNew();
        var result = TestResult.Timeout;
        bool resultsFlushed = false;

        while (sw.Elapsed < timeout)
        {
            if (process.HasExited)
            {
                // Let buffered output flush
                Thread.Sleep(100);
                var text = string.Join("\n", output);
                resultsFlushed = text.Contains("RESULTS FLUSHED");

                // Classify after redirected readers have drained, not from this partial snapshot.
                result = TestResult.LaunchFailure;
                break;
            }

            // Check for completion markers while still running.
            // Wait for RESULTS FLUSHED before acting on TEST SUCCESS/FAILURE to ensure
            // JSONL file is fully written before we kill the process.
            // NOTE: Do NOT check for crash signals during active polling.
            // Mono's malloc assertion fires during background cleanup but the app
            // continues running and produces the test summary.
            var currentText = string.Join("\n", output);
            if (currentText.Contains("RESULTS FLUSHED"))
            {
                resultsFlushed = true;
                if (currentText.Contains("TEST SUCCESS")) { result = TestResult.Success; break; }
                if (currentText.Contains("TEST FAILURE")) { result = TestResult.Failure; break; }
            }

            Thread.Sleep(250); // 0.25s polling interval matching shell script
        }

        // A launch that ran out of budget with the app still running is a stall: take the app's
        // stacks before anything kills it. The capture is bounded and never changes the result.
        HungProcessStacks? hungStacks = null;
        if (result == TestResult.Timeout && !process.HasExited)
            hungStacks = CaptureHungApp(udid, bundleId, appName, string.Join("\n", output));

        // Kill process if still running
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* Best-effort */ }
        }

        // Terminate the app via simctl (with its own timeout to avoid hangs)
        Terminate(udid, bundleId);

        // Drain in-flight async output before snapshotting. The poll-break path (RESULTS FLUSHED +
        // TEST SUCCESS) kills the process immediately, so buffered OutputDataReceived/ErrorDataReceived
        // callbacks may still be delivering queued lines. Without this, a late line — e.g. an ObjC
        // "Class X is implemented in both ..." duplicate-registration warning the mixed legs grep for —
        // could be dropped from finalOutput and read as a false green.
        //
        // Use the parameterless WaitForExit() rather than a fixed sleep: it is documented to block
        // until the redirected async readers reach EOF (the OutputDataReceived/ErrorDataReceived
        // callbacks have all fired), whereas the timeout overload does NOT wait for them. We bound the
        // process-exit wait first (the process was just Killed, so it terminates promptly), then the
        // parameterless call deterministically flushes the readers — no guessed interval to outrun.
        try
        {
            if (process.WaitForExit(5000))
                process.WaitForExit();
        }
        catch { /* Best-effort drain; snapshot whatever was captured. */ }

        var finalOutput = string.Join("\n", output);
        resultsFlushed |= finalOutput.Contains("RESULTS FLUSHED", StringComparison.Ordinal);
        result = LaunchDiagnostics.ClassifyFinalOutput(result, finalOutput);
        int? exitCode = null;
        try { if (process.HasExited) exitCode = process.ExitCode; } catch { }

        // Check crash logs if no clear test result
        string? crashLog = null;
        if (LaunchDiagnostics.ShouldInspectTermination(result, finalOutput))
            crashLog = FindLatestCrashLog(appName);

        return new LaunchResult(result, finalOutput, exitCode, crashLog, resultsFlushed, hungStacks);
    }

    /// <summary>
    /// Every thread's backtrace of a simulator app that stopped making progress. A simulator app
    /// is a process on this Mac, so the host debugger attaches to it directly; its PID is the one
    /// <c>simctl launch</c> printed, or the one the simulator's launchd lists for the bundle.
    /// </summary>
    static HungProcessStacks CaptureHungApp(string udid, string bundleId, string appName, string output)
    {
        var pid = HungProcessSampler.ParseSimctlLaunchPid(output, bundleId) ?? FindRunningPid(udid, bundleId);
        Log.Warning("Launch budget ran out with {App} (pid {Pid}) still running; taking its stacks before the kill...",
            appName, pid?.ToString() ?? "?");
        var stacks = HungProcessSampler.CaptureHost($"{appName} on simulator {udid}", pid);
        Log.Warning("Hung-app stacks: {Outcomes}", string.Join(", ", stacks.Samples.Select(s => $"#{s.Index} {s.Outcome}")));
        return stacks;
    }

    /// <summary>The PID the simulator's launchd lists for <paramref name="bundleId"/>'s app job, or null.</summary>
    static int? FindRunningPid(string udid, string bundleId)
    {
        var run = HungProcessSampler.RunBounded(
            new HungProcessSampler.Command("xcrun", ["simctl", "spawn", udid, "launchctl", "list"]), TimeSpan.FromSeconds(15));
        if (run.TimedOut) return null;
        foreach (var line in run.Output.Split('\n'))
        {
            var columns = line.Split('\t');
            if (columns.Length == 3 && columns[2].StartsWith($"UIKitApplication:{bundleId}[", StringComparison.Ordinal)
                && int.TryParse(columns[0], out var pid) && pid > 0)
                return pid;
        }
        return null;
    }

    /// <summary>
    /// Copies JSONL test results from the app's sandbox Documents directory on the simulator.
    /// Returns the file contents, or null if retrieval failed.
    /// </summary>
    /// <param name="expectedRunToken">
    /// The token this launch passed to the app via <c>--run-token</c>. The recovered file must carry
    /// a matching <c>run_token</c> line or it is discarded (returns null, exactly as a missing file
    /// does). `simctl install` over an existing app PRESERVES the data container, so a launch that
    /// never started the process (or a resume attempt that died before writing) would otherwise
    /// recover the previous run's results and have them scored as this run's.
    /// </param>
    /// <param name="appOutput">
    /// This launch's captured console output. The app announces its results path there
    /// (<c>JSONL output: …</c>), which is used as an extra candidate when the container lookup fails
    /// — still subject to the same run-token check. See
    /// <see cref="SandboxResultProbe.ParseAnnouncedResultsPath"/>.
    /// </param>
    public static string? CopyResultsFromSandbox(string udid, string bundleId, string expectedRunToken, string? appOutput)
    {
        var announcedPath = SandboxResultProbe.ParseAnnouncedResultsPath(appOutput, udid);
        var content = SandboxResultProbe.FetchWithRetries(ResultsFetchAttempts,
            attempt => TryCopyResultsFromSandbox(udid, bundleId, expectedRunToken, announcedPath, attempt),
            attempt =>
            {
                var delay = TimeSpan.FromSeconds(2 * attempt);
                Log.Warning("No simulator JSONL recovered for this launch (attempt {Attempt}/{Max}); retrying in {Delay} s.",
                    attempt, ResultsFetchAttempts, delay.TotalSeconds);
                Thread.Sleep(delay);
            });
        if (content == null)
            Log.Warning("No simulator JSONL carrying this launch's run token after {Max} attempts.", ResultsFetchAttempts);
        return content;
    }

    /// <summary>
    /// The whole results fetch, lookup and probe, retried by <see cref="CopyResultsFromSandbox"/>:
    /// on a loaded hosted runner either half has come back empty for a run that completed and
    /// flushed its results.
    /// </summary>
    const int ResultsFetchAttempts = 3;

    /// <summary>One attempt of <see cref="CopyResultsFromSandbox"/>: the file's contents, or null.</summary>
    static string? TryCopyResultsFromSandbox(string udid, string bundleId, string expectedRunToken,
        string? announcedPath, int attempt)
    {
        try
        {
            var containerPath = GetAppDataContainer(udid, bundleId, attempt);

            if (string.IsNullOrEmpty(containerPath))
            {
                if (announcedPath == null)
                {
                    Log.Warning(
                        "Cannot locate simulator JSONL: the app data container lookup failed (see above) " +
                        "and the app announced no readable results path in its output.");
                    return null;
                }

                Log.Warning("Falling back to the results path the app announced: {Path}", announcedPath);
            }

            // The runners write to Environment.SpecialFolder.MyDocuments, which does NOT
            // resolve to <container>/Documents on every Apple platform. tvOS has no
            // persistent per-app Documents directory, so the runtime maps MyDocuments to
            // <container>/Library/Caches/Documents — the iOS-shaped probe alone misses a
            // tvOS run's artifact entirely, and the caller then (correctly) refuses to
            // certify a green run that had no results file. Probe both shapes rather than
            // branching on platform: the names are distinct, so the first hit carrying THIS
            // launch's token is unambiguous, and an iOS container is unaffected by the
            // extra check. The app's announced path follows as a further candidate.
            var candidates = SandboxResultProbe.SimulatorCandidates(containerPath, announcedPath);

            // Fail closed per candidate: no token, or a token from an earlier launch, means THAT file
            // cannot be attributed to this launch — but it says nothing about the other shape, which
            // may hold the real results. A stale Documents/ file left by an earlier iOS run must not
            // hide a live tvOS result at the Library/Caches/ path. If nothing carries a matching
            // token the probe yields null, so the caller's existing "JSONL retrieval failed" path
            // runs — an honest "no results recovered" rather than a silent false green built out of a
            // stale container artifact.
            var probe = SandboxResultProbe.Probe(
                candidates, expectedRunToken,
                path => File.Exists(path) ? File.ReadAllText(path) : null);

            // States only what a single rejected candidate proves — that THIS file is stale — because
            // a later candidate may still be accepted. The outcome of the probe is reported by the
            // accepted/none-found lines below; a per-candidate "treating it as no results recovered"
            // would read as false to an operator whose results were in fact recovered from the other
            // container shape.
            foreach (var stale in probe.Rejected)
            {
                Log.Warning(
                    "Skipping simulator JSONL at {Path}: run-token mismatch (expected {Expected}, " +
                    "file carries {Actual}). The data container survives install, so this file is left " +
                    "over from an earlier run and cannot be attributed to this launch.",
                    stale.Path, expectedRunToken, stale.ActualToken);
            }

            if (probe.Content != null)
            {
                Log.Debug("Reading JSONL from sandbox: {Path}", probe.AcceptedPath);
                return probe.Content;
            }

            // Whether nothing was found or only stale files were, the outcome is the same — this
            // launch recovered no results — but a container holding a stale file is worth saying out
            // loud, since that is the state a false green would have been built out of. That
            // statement lives here, once, where it is actually true.
            if (probe.Rejected.Count > 0)
            {
                Log.Warning(
                    "No JSONL carrying this launch's run token in the sandbox — {Stale} stale file(s) " +
                    "skipped, nothing recovered for this launch. Probed: {Paths}",
                    probe.Rejected.Count, string.Join(", ", candidates));
            }
            else
            {
                Log.Debug("No JSONL attributable to this launch in sandbox; probed: {Paths}",
                    string.Join(", ", candidates));
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Warning("Failed to copy JSONL from sandbox: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// <c>simctl get_app_container … data</c>, once; <see cref="CopyResultsFromSandbox"/> retries it
    /// with the rest of the fetch. Returns null on failure, after logging its exit code and stderr:
    /// on a loaded CI runner this query has come back empty right after a completed run, and a silent
    /// null there lost a green run's results with nothing in the log to say why.
    /// </summary>
    static string? GetAppDataContainer(string udid, string bundleId, int attempt)
    {
        // Shortly after a boot, on a loaded CI runner, this query has taken over 10 s; a timeout here
        // loses the run's results, so the first lookup gets the same bound as the boot itself. The
        // retries get less, so three lookups (60 + 20 + 20 s plus the backoff) stay well inside the
        // allowance the CI launcher gives an attempt beyond the app's own --timeout.
        var timeoutSeconds = attempt == 1 ? 60 : 20;
        string failure;
        try
        {
            var process = ProcessTasks.StartProcess(
                "xcrun", $"simctl get_app_container {udid} {bundleId} data",
                logOutput: false, timeout: timeoutSeconds * 1000);
            if (!process.WaitForExit())
            {
                failure = $"timed out after {timeoutSeconds} s";
            }
            else
            {
                var stdout = process.Output.Where(o => o.Type == OutputType.Std)
                    .Select(o => o.Text).LastOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim();
                if (process.ExitCode == 0 && !string.IsNullOrEmpty(stdout))
                    return stdout;

                var stderr = string.Join(" | ", process.Output
                    .Where(o => o.Type == OutputType.Err && !string.IsNullOrWhiteSpace(o.Text))
                    .Select(o => o.Text.Trim()));
                failure = $"exit code {process.ExitCode}, " +
                    (string.IsNullOrEmpty(stdout) ? "no stdout" : $"stdout '{stdout}'") +
                    $", stderr: {(stderr.Length > 0 ? stderr : "<empty>")}";
            }
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}: {ex.Message}";
        }

        Log.Warning("simctl get_app_container for {BundleId} failed (attempt {Attempt}/{Max}): {Failure}",
            bundleId, attempt, ResultsFetchAttempts, failure);
        return null;
    }

    /// <summary>
    /// Terminates the app with its own timeout. simctl terminate can hang on GHA runners,
    /// so we run it in a background process and kill after 5 seconds.
    /// </summary>
    public static void Terminate(string udid, string bundleId)
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "xcrun",
                Arguments = $"simctl terminate {udid} {bundleId}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            process.Start();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch { /* Best-effort */ }
            }
        }
        catch { /* Best-effort termination */ }
    }

    /// <summary>
    /// Reads the simulator device log for crash diagnostics.
    /// Replaces: xcrun simctl spawn {udid} log show --last 3m --predicate '...'
    /// </summary>
    public static string ReadLog(string udid, TimeSpan interval, string processName)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(interval.TotalMinutes));
        // The eventMessage CONTAINS fallback is a substring match and would
        // otherwise let an iOS `RuntimeTestsApp` query sweep up any ReportCrash
        // line that mentions `RuntimeTestsApp.tvOS`. Exclude the tvOS sibling
        // explicitly when querying for the plain iOS app name.
        var crashMessageClause = $"eventMessage CONTAINS \"{processName}\"";
        if (!processName.Contains(".tvOS"))
            crashMessageClause += $" AND NOT eventMessage CONTAINS \"{processName}.tvOS\"";
        try
        {
            var process = ProcessTasks.StartProcess(
                "xcrun",
                $"simctl spawn {udid} log show --last {minutes}m " +
                $"--predicate 'process == \"{processName}\" OR (process == \"ReportCrash\" AND {crashMessageClause})' " +
                "--style compact",
                logOutput: false,
                timeout: 15000);
            process.WaitForExit();
            return process.Output.StdToText();
        }
        catch
        {
            return string.Empty;
        }
    }

    // --- Crash Log Helpers ---

    /// <summary>
    /// Counts existing crash logs for an app. Used for before/after delta detection.
    /// </summary>
    public static int CountCrashLogs(string appName)
    {
        if (!Directory.Exists(CrashLogDir)) return 0;
        return EnumerateCrashLogsForApp(appName).Count();
    }

    /// <summary>
    /// Returns the path to the most recent crash log for an app, or null.
    /// </summary>
    public static string? FindLatestCrashLog(string appName)
    {
        if (!Directory.Exists(CrashLogDir)) return null;
        return EnumerateCrashLogsForApp(appName)
            .OrderByDescending(File.GetLastWriteTime)
            .FirstOrDefault();
    }

    // Crash report filenames follow `<appName>-<timestamp>-<host>.ips` or
    // `<appName>_<timestamp>.ips`. A plain glob of `{appName}*.ips` also
    // matches sibling bundles that start with the same prefix, e.g. querying
    // `RuntimeTestsApp` would sweep up `RuntimeTestsApp.tvOS-*.ips`. Require
    // that whatever follows the prefix is a real separator so we don't
    // cross-contaminate diagnostics across platforms.
    static IEnumerable<string> EnumerateCrashLogsForApp(string appName)
    {
        return Directory.GetFiles(CrashLogDir, $"{appName}*.ips")
            .Where(path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length == appName.Length) return true;
                if (!name.StartsWith(appName)) return false;
                var sep = name[appName.Length];
                return sep == '-' || sep == '_';
            });
    }

    /// <summary>
    /// Detects Mono JIT crash signatures in crash log content or device log.
    /// </summary>
    public static bool IsMonoJitCrash(string text)
    {
        return text.Contains("jit-info") ||
               text.Contains("mono_jit") ||
               text.Contains("ReleaseHandle") ||
               text.Contains("jit-info.c:918");
    }

}
