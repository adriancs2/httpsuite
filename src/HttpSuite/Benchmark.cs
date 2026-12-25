using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HttpSuite;

/// <summary>
/// Cross-server HTTP/1.1 benchmark runner ("httpsuite bench").
/// Launches each server in its own separate process via ServerHost so RAM and OS thread metrics
/// are measured strictly from the server process, with zero load-generator contamination.
/// </summary>
static class Benchmark
{
    static readonly byte[] HelloReq = Encoding.ASCII.GetBytes("GET /hello HTTP/1.1\r\nHost: localhost\r\n\r\n");
    static readonly byte[] StaticReq = Encoding.ASCII.GetBytes("GET /static/site.css HTTP/1.1\r\nHost: localhost\r\n\r\n");
    static readonly byte[] Slow15Req = Encoding.ASCII.GetBytes("GET /slow?ms=15 HTTP/1.1\r\nHost: localhost\r\n\r\n");

    sealed record ThroughputRow(
        string Server,
        double Rps,
        double AvgMs,
        double P99Ms,
        int Threads,
        double WorkingSetMb,
        double PrivateMb,
        long Errors);

    sealed record IdleFloodRow(
        string Server,
        int IdleAccepted,
        int IdleTarget,
        double ActiveRps,
        double P99Ms,
        int BaseThreads,
        int IdleThreads,
        double BaseRamMb,
        double IdleRamMb,
        long Errors);

    public static int Run(List<string> names, Dictionary<string, string> options)
    {
        ThreadPool.SetMinThreads(256, 256);

        var (home, all) = ServerConfig.Load();
        List<ServerConfig> servers = (names.Count == 0 || names is ["all"])
            ? all
            : names.Select(n => all.Find(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"unknown server: {n}")).ToList();

        var helloRows = new List<ThroughputRow>();
        var staticRows = new List<ThroughputRow>();
        var slowRows = new List<ThroughputRow>();
        var idleRows = new List<IdleFloodRow>();

        Console.WriteLine("=====================================================================================================");
        Console.WriteLine("  httpsuite bench - Cross-Server HTTP/1.1 Benchmark (Separate Server Process Measurements)");
        Console.WriteLine("=====================================================================================================\n");

        // Scenario 1: Keep-Alive Throughput (/hello, 32 persistent connections, 3s)
        Console.WriteLine("--- SCENARIO 1: Keep-Alive Throughput (GET /hello, 32 Persistent Connections, 3s) ---");
        PrintThroughputHeader();
        foreach (var s in servers)
        {
            var r = RunThroughput(home, s, 32, HelloReq, warmupMs: 500, durationMs: 3000);
            helloRows.Add(r);
            PrintThroughputRow(r);
        }
        Console.WriteLine();

        // Scenario 2: Static File Serving (/static/site.css, 32 persistent connections, 3s)
        Console.WriteLine("--- SCENARIO 2: Static File Serving (GET /static/site.css, 32 Persistent Connections, 3s) ---");
        PrintThroughputHeader();
        foreach (var s in servers)
        {
            var r = RunThroughput(home, s, 32, StaticReq, warmupMs: 500, durationMs: 3000);
            staticRows.Add(r);
            PrintThroughputRow(r);
        }
        Console.WriteLine();

        // Scenario 3: Blocking / Slow Handler Concurrency (/slow?ms=15, 128 concurrent clients, 3s)
        Console.WriteLine("--- SCENARIO 3: Blocking Handler Burst (GET /slow?ms=15, 128 Concurrent Clients, 3s) ---");
        PrintThroughputHeader();
        foreach (var s in servers)
        {
            var r = RunThroughput(home, s, 128, Slow15Req, warmupMs: 500, durationMs: 3000);
            slowRows.Add(r);
            PrintThroughputRow(r);
        }
        Console.WriteLine();

        // Scenario 4: Idle Keep-Alive Flood (1,500 idle sockets + 50 active clients on /hello, 2s)
        Console.WriteLine("--- SCENARIO 4: Idle Keep-Alive Flood (1,500 Idle Sockets + 50 Active Clients on /hello, 2s) ---");
        PrintIdleHeader();
        foreach (var s in servers)
        {
            var r = RunIdleFlood(home, s, targetIdle: 1500, activeWorkers: 50, durationMs: 2000);
            idleRows.Add(r);
            PrintIdleRow(r);
        }
        Console.WriteLine();

        if (options.TryGetValue("json", out string file))
        {
            var payload = new
            {
                timestampUtc = DateTime.UtcNow.ToString("O"),
                scenarios = new
                {
                    keepAliveHello32 = helloRows,
                    staticFile32 = staticRows,
                    slowHandler15ms128 = slowRows,
                    idleFlood1500Plus50 = idleRows,
                }
            };
            File.WriteAllText(file, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }

        return 0;
    }

    static ThroughputRow RunThroughput(string home, ServerConfig config, int concurrency, byte[] reqBytes, int warmupMs, int durationMs)
    {
        using var host = new ServerHost(home, config);
        host.Start();
        Thread.Sleep(100);

        // Warmup
        RunLoadWorkers(host.Endpoint, concurrency, reqBytes, warmupMs);

        // Measured run
        var m = RunLoadWorkers(host.Endpoint, concurrency, reqBytes, durationMs);
        var (wsMb, privMb, threads) = host.SampleProcessMetrics();

        return new ThroughputRow(config.Name, m.Rps, m.AvgMs, m.P99Ms, threads, wsMb, privMb, m.Errors);
    }

    static IdleFloodRow RunIdleFlood(string home, ServerConfig config, int targetIdle, int activeWorkers, int durationMs)
    {
        using var host = new ServerHost(home, config);
        host.Start();
        Thread.Sleep(100);
        var (baseWs, _, baseThreads) = host.SampleProcessMetrics();

        var idleSockets = new ConcurrentBag<Socket>();
        int accepted = 0;

        // Open 1,500 keep-alive sockets in parallel so opening finishes well within the 3s KeepAliveTimeout.
        int openers = 50;
        int perOpener = targetIdle / openers;
        var openTasks = new Task[openers];
        for (int o = 0; o < openers; o++)
        {
            openTasks[o] = Task.Run(() =>
            {
                byte[] buf = new byte[512];
                for (int i = 0; i < perOpener; i++)
                {
                    Socket sock = null;
                    try
                    {
                        sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        sock.NoDelay = true;
                        sock.ReceiveTimeout = 1500;
                        sock.SendTimeout = 1500;
                        sock.Connect(host.Endpoint);
                        sock.Send(HelloReq);
                        int read = ReadCompleteResponseSync(sock, buf);
                        if (read > 0)
                        {
                            idleSockets.Add(sock);
                            Interlocked.Increment(ref accepted);
                            sock = null;
                        }
                    }
                    catch
                    {
                        // Refused or reset
                    }
                    finally
                    {
                        if (sock != null) { try { sock.Close(0); } catch { } }
                    }
                }
            });
        }
        Task.WaitAll(openTasks);

        Thread.Sleep(150);
        var (idleWs, _, idleThreads) = host.SampleProcessMetrics();

        // Run active workers while the idle sockets remain open
        var m = RunLoadWorkers(host.Endpoint, activeWorkers, HelloReq, durationMs);

        foreach (var s in idleSockets)
        {
            try { s.Close(0); } catch { }
        }

        return new IdleFloodRow(
            config.Name,
            accepted,
            targetIdle,
            m.Rps,
            m.P99Ms,
            baseThreads,
            idleThreads,
            baseWs,
            idleWs,
            m.Errors);
    }

    sealed class BenchMetrics
    {
        public double Rps;
        public double AvgMs;
        public double P99Ms;
        public long Errors;
    }

    static BenchMetrics RunLoadWorkers(IPEndPoint ep, int concurrency, byte[] reqBytes, int durationMs)
    {
        long totalRequests = 0;
        long totalErrors = 0;
        var latenciesUs = new ConcurrentBag<long>();
        long stopTick = Stopwatch.GetTimestamp() + (long)(durationMs / 1000.0 * Stopwatch.Frequency);

        var tasks = new Task[concurrency];
        for (int w = 0; w < concurrency; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                byte[] recvBuf = new byte[4096];
                Socket sock = null;
                NetworkStream ns = null;
                long sampleCounter = 0;

                try
                {
                    while (Stopwatch.GetTimestamp() < stopTick)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        try
                        {
                            if (sock == null)
                            {
                                sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                                sock.NoDelay = true;
                                await sock.ConnectAsync(ep.Address, ep.Port).ConfigureAwait(false);
                                ns = new NetworkStream(sock, false);
                            }

                            await ns.WriteAsync(reqBytes, 0, reqBytes.Length).ConfigureAwait(false);
                            int readTotal = 0;
                            int expectedTotal = -1;
                            while (true)
                            {
                                int n = await ns.ReadAsync(recvBuf, readTotal, recvBuf.Length - readTotal).ConfigureAwait(false);
                                if (n <= 0)
                                {
                                    ns.Dispose();
                                    sock.Close();
                                    sock = null;
                                    ns = null;
                                    if (readTotal == 0) throw new IOException("Closed before response");
                                    break;
                                }
                                readTotal += n;
                                if (expectedTotal < 0) expectedTotal = TryGetExpectedResponseLength(recvBuf, readTotal);
                                if (expectedTotal > 0 && readTotal >= expectedTotal) break;
                            }

                            long elapsedTicks = Stopwatch.GetTimestamp() - t0;
                            Interlocked.Increment(ref totalRequests);
                            if ((sampleCounter++ & 7) == 0)
                            {
                                latenciesUs.Add(elapsedTicks * 1_000_000 / Stopwatch.Frequency);
                            }
                        }
                        catch
                        {
                            Interlocked.Increment(ref totalErrors);
                            if (ns != null) { try { ns.Dispose(); } catch { } ns = null; }
                            if (sock != null) { try { sock.Close(0); } catch { } sock = null; }
                        }
                    }
                }
                finally
                {
                    if (ns != null) { try { ns.Dispose(); } catch { } }
                    if (sock != null) { try { sock.Close(0); } catch { } }
                }
            });
        }

        Task.WaitAll(tasks);

        var arr = latenciesUs.ToArray();
        Array.Sort(arr);
        double avgMs = 0, p99Ms = 0;
        if (arr.Length > 0)
        {
            long sum = 0;
            for (int i = 0; i < arr.Length; i++) sum += arr[i];
            avgMs = (sum / (double)arr.Length) / 1000.0;
            p99Ms = arr[Math.Min(arr.Length - 1, (int)(arr.Length * 0.99))] / 1000.0;
        }

        return new BenchMetrics
        {
            Rps = totalRequests / (durationMs / 1000.0),
            AvgMs = avgMs,
            P99Ms = p99Ms,
            Errors = totalErrors
        };
    }

    static int ReadCompleteResponseSync(Socket sock, byte[] buf)
    {
        int total = 0;
        int expected = -1;
        while (total < buf.Length)
        {
            int n = sock.Receive(buf, total, buf.Length - total, SocketFlags.None);
            if (n <= 0) return total;
            total += n;
            if (expected < 0) expected = TryGetExpectedResponseLength(buf, total);
            if (expected > 0 && total >= expected) return total;
        }
        return total;
    }

    static int TryGetExpectedResponseLength(byte[] buf, int len)
    {
        int headEnd = -1;
        for (int i = 0; i + 3 < len; i++)
        {
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
            {
                headEnd = i + 4;
                break;
            }
        }
        if (headEnd < 0) return -1;
        string head = Encoding.ASCII.GetString(buf, 0, headEnd);
        int contentLength = 0;
        foreach (string line in head.Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line[(colon + 1)..].Trim(), out int cl)) contentLength = cl;
                break;
            }
        }
        return headEnd + contentLength;
    }

    static void PrintThroughputHeader()
    {
        Console.WriteLine($"{"Server",-14} | {"Req/sec",10} | {"Avg (ms)",9} | {"p99 (ms)",9} | {"Threads",8} | {"RAM (MB)",9} | {"Errors",7}");
        Console.WriteLine(new string('-', 82));
    }

    static void PrintThroughputRow(ThroughputRow r)
    {
        Console.WriteLine($"{r.Server,-14} | {r.Rps,10:N0} | {r.AvgMs,9:F2} | {r.P99Ms,9:F2} | {r.Threads,8} | {r.WorkingSetMb,9:F1} | {r.Errors,7}");
    }

    static void PrintIdleHeader()
    {
        Console.WriteLine($"{"Server",-14} | {"Idle Conns",11} | {"Active RPS",10} | {"p99 (ms)",9} | {"Threads (+d)",13} | {"RAM MB (+d)",15} | {"Errors",7}");
        Console.WriteLine(new string('-', 97));
    }

    static void PrintIdleRow(IdleFloodRow r)
    {
        int dt = Math.Max(0, r.IdleThreads - r.BaseThreads);
        double dr = Math.Max(0, r.IdleRamMb - r.BaseRamMb);
        Console.WriteLine(
            $"{r.Server,-14} | {$"{r.IdleAccepted}/{r.IdleTarget}",11} | {r.ActiveRps,10:N0} | {r.P99Ms,9:F2} | {$"{r.IdleThreads} (+{dt})",13} | {$"{r.IdleRamMb:F1} (+{dr:F1})",15} | {r.Errors,7}");
    }
}
