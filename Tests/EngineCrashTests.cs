using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>A Go panic exits with code 2 like a bad configuration: the first is restarted soon, the second is not hammered.</summary>
public static class EngineCrashTests
{
    private static bool UnixWithPython => OperatingSystem.IsLinux() && new[] { "/usr/bin/python3", "/bin/python3", "/usr/local/bin/python3" }.Any(File.Exists);

    public static async Task RunAsync(Action<bool, string> check)
    {
        Classify(check);
        Describe(check);
        if (!UnixWithPython)
        {
            Console.WriteLine("SKIP engine crash: needs Linux with python3");
            return;
        }

        await HealthSinceAsync(check);
        await CrashAsync(check);
        await BadConfigAsync(check);
    }

    private static void Classify(Action<bool, string> check)
    {
        check(EngineCrash.Classify("panic: runtime error: index out of range [3] with length 3") == EngineCrash.Line.Start, "crash: 'panic: …' starts a crash");
        check(EngineCrash.Classify("fatal error: all goroutines are asleep - deadlock!") == EngineCrash.Line.Start, "crash: 'fatal error: …' starts a crash");
        check(EngineCrash.Classify("   panic: with spaces") == EngineCrash.Line.Start && EngineCrash.Classify("\"panic: quoted") == EngineCrash.Line.Start && EngineCrash.Classify("  \"fatal error: quoted") == EngineCrash.Line.Start, "crash: leading spaces and quotes are allowed");
        check(EngineCrash.Classify("goroutine 123 [running]:") == EngineCrash.Line.GoroutineDump && EngineCrash.Classify("goroutine 1 [chan receive, 2 minutes]:") == EngineCrash.Line.GoroutineDump, "crash: a goroutine dump line");
        check(EngineCrash.Classify("t2j-stream: configuration: bad value") == EngineCrash.Line.Other && EngineCrash.Classify("") == EngineCrash.Line.Other && EngineCrash.Classify(null) == EngineCrash.Line.Other, "crash: an ordinary line, an empty one and null are Other");
        check(EngineCrash.Classify("no panic: here") == EngineCrash.Line.Other && EngineCrash.Classify("panic:nospace") == EngineCrash.Line.Other && EngineCrash.Classify("goroutine x [running]:") == EngineCrash.Line.Other, "crash: only a line that starts like a crash counts");
    }

    private static void Describe(Action<bool, string> check)
    {
        var engine = new EngineConfiguration { ApiPort = 18091 };
        var crashed = EngineManager.DescribeExit(2, "last line", engine, "panic: runtime error: nil pointer");
        check(crashed.Contains("crashed") && crashed.Contains("panic: runtime error: nil pointer") && !crashed.Contains("invalid configuration"), "describe: a crash line gives 'crashed (panic: …)', not a configuration error");
        check(EngineManager.DescribeExit(0, null, engine, "fatal error: x").Contains("crashed") && EngineManager.DescribeExit(137, null, engine, "panic: y").Contains("crashed"), "describe: a crash is a crash whatever the exit code");
        check(EngineManager.DescribeExit(2, "t2j-stream: configuration: bad", engine) == "invalid configuration or arguments: t2j-stream: configuration: bad", "describe: code 2 without a crash stays 'invalid configuration or arguments: …'");
        check(EngineManager.DescribeExit(4, null, engine).Contains("18091") && EngineManager.DescribeExit(2, null, engine, "  ") == "invalid configuration or arguments", "describe: code 4 names the port; a blank crash line is no crash");
    }

    private static (EngineModeTests.Stack Stack, PluginConfiguration Cfg, string Root, Plugin? Previous) Setup(string script)
    {
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        var plugin = EngineModeTests.NewPlugin(EngineModeTests.AppPaths(root));
        var cfg = plugin.Configuration;
        File.WriteAllText(Path.Combine(root, "engine"), script);
        File.SetUnixFileMode(Path.Combine(root, "engine"), (UnixFileMode)0b111101101);
        cfg.Engine.Enabled = true;
        cfg.Engine.Mode = "Embedded";
        cfg.Engine.ApiPort = EngineTests.FreePort();
        cfg.Engine.BinaryPath = Path.Combine(root, "engine");
        cfg.Engine.DataDirectory = Path.Combine(root, "eng-data");
        cfg.Engine.CacheDirectory = Path.Combine(root, "eng-cache");
        return (EngineModeTests.Stack.Create(root, cfg), cfg, root, previous);
    }

    private static void Restore(Plugin? previous) => typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);

    private static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;

    private static async Task HealthSinceAsync(Action<bool, string> check)
    {
        var (stack, _, root, previous) = Setup(EngineTests.FakeEngine);
        try
        {
            var m = stack.Manager;
            var update = typeof(EngineManager).GetMethod("UpdateHealth", BindingFlags.Instance | BindingFlags.NonPublic)!;
            DateTime? Since() => Field<DateTime?>(m, "_healthySinceUtc");
            update.Invoke(m, new object[] { new EngineHealth { Status = "degraded", StatusReason = "vpn down" } });
            var since = Since();
            check(since != null, "backoff: a degraded engine counts as stable (the process answers)");
            update.Invoke(m, new object[] { new EngineHealth { Status = "ok" } });
            check(Since() == since, "backoff: running after degraded keeps the original 'stable since'");
            update.Invoke(m, new object[] { new EngineHealth { Status = "starting" } });
            check(Since() == null, "backoff: a starting engine is not stable");
            update.Invoke(m, new object[] { new EngineHealth { Status = "ok" } });
            check(Since() != null, "backoff: running counts as stable again");
        }
        finally { Restore(previous); EngineTests.Rm(root); await Task.CompletedTask; }
    }

    private const string CrashOnce = """
        import time
        marker = os.path.join(data_dir, "crashed.flag")
        if not os.path.exists(marker):
            def crash():
                time.sleep(1)
                open(marker, "w").close()
                sys.stderr.write("panic: runtime error: invalid memory address or nil pointer dereference\n[signal SIGSEGV: segmentation violation]\n\ngoroutine 1 [running]:\nmain.main()\n\t/src/main.go:10 +0x1d\n")
                sys.stderr.flush()
                os._exit(2)
            threading.Thread(target=crash, daemon=True).start()

        """;

    private static async Task CrashAsync(Action<bool, string> check)
    {
        var script = EngineTests.FakeEngine.Replace("signal.signal(signal.SIGTERM", CrashOnce + "signal.signal(signal.SIGTERM");
        var (stack, cfg, root, previous) = Setup(script);
        var pids = new List<int>();
        try
        {
            var m = stack.Manager;
            await m.StartAsync(CancellationToken.None);
            check(await EngineTests.WaitAsync(() => m.GetStatus().State == EngineState.Running, 40), "crash: the engine first runs");
            if (m.GetStatus().Pid is { } p0) pids.Add(p0);

            // The panic comes a second later; the manager notices it on its next look (up to 10 s).
            EngineRuntimeStatus? seen = null;
            DateTime seenAt = default;
            var found = await EngineTests.WaitAsync(() =>
            {
                var s = m.GetStatus();
                if (s.Message.Contains("crashed")) { seen = s; seenAt = DateTime.UtcNow; return true; }
                return false;
            }, 40);
            check(found && seen!.State == EngineState.Waiting && seen.Message.Contains("panic: runtime error") && !seen.Message.Contains("invalid configuration"), $"crash: the state is Waiting and the message says it crashed with the panic ({seen?.State}: {seen?.Message})");
            check(seen != null && seen.LastExitCode == 2 && seen.Restarts >= 1, "crash: exit code 2 and the restart is counted");
            var wait = seen?.NextAttemptUtc is { } next ? next - seenAt : TimeSpan.MaxValue;
            check(wait <= TimeSpan.FromSeconds(6), $"crash: the next attempt is soon, not in 5 minutes ({wait.TotalSeconds:0.0} s)");

            check(await EngineTests.WaitAsync(() => m.GetStatus().State == EngineState.Running, 40), "crash: the manager starts the engine again by itself and it runs");
            if (m.GetStatus().Pid is { } p1) pids.Add(p1);
            check(m.GetStatus().Restarts >= 1 && File.Exists(Path.Combine(cfg.Engine.DataDirectory, "crashed.flag")), "crash: Restarts >= 1 after the recovery");

            // A stable engine starts the backoff over: pretend it was stable for 11 minutes with a long backoff behind it.
            typeof(EngineManager).GetField("_backoffIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(m, 3);
            typeof(EngineManager).GetField("_healthySinceUtc", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(m, (DateTime?)DateTime.UtcNow.AddMinutes(-11));
            check(await EngineTests.WaitAsync(() => Field<int>(m, "_backoffIndex") == 0, 30), "backoff: after 10 minutes of a running engine the backoff starts again at the shortest delay");
            await m.StopAsync(CancellationToken.None);
            m.Dispose();
        }
        finally
        {
            foreach (var pid in pids.Distinct().Where(EngineTests.Alive))
            {
                try { System.Diagnostics.Process.GetProcessById(pid).Kill(true); } catch { /* gone */ }
            }

            Restore(previous);
            EngineTests.Rm(root);
        }
    }

    private static async Task BadConfigAsync(Action<bool, string> check)
    {
        const string Script = "#!/bin/sh\nif [ \"$1\" = \"version\" ]; then echo '{\"version\":\"9.9.9-test\",\"api\":1,\"os\":\"linux\",\"arch\":\"amd64\"}'; exit 0; fi\necho 't2j-stream: configuration: bad value' >&2\nexit 2\n";
        var (stack, _, root, previous) = Setup(Script);
        try
        {
            var m = stack.Manager;
            await m.StartAsync(CancellationToken.None);
            EngineRuntimeStatus? seen = null;
            var found = await EngineTests.WaitAsync(() =>
            {
                var s = m.GetStatus();
                if (s.State is EngineState.Failed or EngineState.Waiting && s.Message.Contains("invalid configuration")) { seen = s; return true; }
                return false;
            }, 40);
            check(found && !seen!.Message.Contains("crashed") && seen.Message.Contains("bad value"), $"bad config: code 2 without a panic says 'invalid configuration' ({seen?.State}: {seen?.Message})");
            var wait = Field<DateTime>(m, "_nextAttemptUtc") - DateTime.UtcNow; // the status shows it only while Waiting
            check(wait > TimeSpan.FromMinutes(4), $"bad config: the next attempt is about 5 minutes away, not soon ({wait.TotalSeconds:0} s)");
            await m.StopAsync(CancellationToken.None);
            m.Dispose();
        }
        finally { Restore(previous); EngineTests.Rm(root); }
    }
}
