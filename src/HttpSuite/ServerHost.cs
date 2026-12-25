using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HttpSuite;

/// <summary>One entry of servers.json.</summary>
sealed class ServerConfig
{
    public string Name { get; set; }
    /// <summary>Folder of the test app, relative to servers.json.</summary>
    public string Dir { get; set; }
    public string[] Build { get; set; } = [];
    /// <summary>Command to start it. "{port}" and "{root}" are replaced.</summary>
    public string[] Run { get; set; } = [];
    /// <summary>Accepted differences: "rule id: case" -> why. Only for should and choice rules.</summary>
    public Dictionary<string, string> Known { get; set; } = [];

    public static (string Home, List<ServerConfig> Servers) Load()
    {
        // Next to the executable's project, or in the current folder or any folder above.
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            {
                string f = Path.Combine(d.FullName, "servers.json");
                if (!File.Exists(f)) continue;
                var list = JsonSerializer.Deserialize<List<ServerConfig>>(File.ReadAllText(f), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return (d.FullName, list);
            }
        throw new FileNotFoundException("servers.json was not found in the current folder or any folder above it.");
    }
}

/// <summary>Starts and stops one server under test, with its own port and its own copy of the test files.</summary>
sealed class ServerHost : IDisposable
{
    static readonly List<ServerHost> Live = [];

    readonly string _home;
    readonly ServerConfig _config;
    readonly string _work;
    readonly StringBuilder _output = new();
    Process _process;

    static ServerHost()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { ServerHost[] all; lock (Live) all = [.. Live]; foreach (var h in all) h.Dispose(); };
    }

    public ServerHost(string home, ServerConfig config)
    {
        _home = home;
        _config = config;
        _work = Path.Combine(Path.GetTempPath(), "httpsuite-" + config.Name + "-" + Guid.NewGuid().ToString("N")[..8]);
        TestFiles.Create(_work);
        lock (Live) Live.Add(this);
    }

    public string Name => _config.Name;
    public string ContentRoot => Path.Combine(_work, "root");
    public IPEndPoint Endpoint { get; private set; }
    public bool HasExited => _process == null || _process.HasExited;
    /// <summary>A crashing process drops its connections a moment before it is gone.</summary>
    public bool ExitsWithin(int ms) => _process == null || _process.WaitForExit(ms);
    public string Output { get { lock (_output) return _output.ToString(); } }

    /// <summary>Reads Working Set (MB), Private Memory (MB), and OS thread count from the separate server process.</summary>
    public (double WorkingSetMb, double PrivateMb, int Threads) SampleProcessMetrics()
    {
        if (_process == null || _process.HasExited) return (0, 0, 0);
        try
        {
            _process.Refresh();
            return (
                _process.WorkingSet64 / (1024.0 * 1024.0),
                _process.PrivateMemorySize64 / (1024.0 * 1024.0),
                _process.Threads.Count
            );
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    public void Start()
    {
        int port = FreePort();
        Endpoint = new IPEndPoint(IPAddress.Loopback, port);
        string dir = Path.Combine(_home, _config.Dir);
        var psi = Command(_config.Run, dir, s => s.Replace("{port}", port.ToString()).Replace("{root}", ContentRoot));
        _process = Process.Start(psi);
        _process.OutputDataReceived += Collect;
        _process.ErrorDataReceived += Collect;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (_process.HasExited) throw new InvalidOperationException($"{Name} stopped while starting:\n{Output}");
            try
            {
                using var c = new RawClient(Endpoint, 2000, null);
                var r = c.Get("/hello");
                if (r.Status == 200 && r.Text == "hello") return;
                throw new InvalidOperationException($"{Name}: /hello answered {r.Status} <{r.Text}>, see CONTRACT.md");
            }
            catch (Exception ex) when (ex is ClosedException or NoAnswerException)
            {
                if (clock.ElapsedMilliseconds > 15000) throw new InvalidOperationException($"{Name} did not answer /hello within 15 s:\n{Output}");
                Thread.Sleep(50);
            }
        }
    }

    void Collect(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        lock (_output) if (_output.Length < 200_000) _output.AppendLine(e.Data);
    }

    void Stop()
    {
        try { if (_process is { HasExited: false }) { _process.Kill(entireProcessTree: true); _process.WaitForExit(5000); } } catch { }
        _process?.Dispose();
        _process = null;
    }

    public void Restart() { Stop(); Start(); }

    public void Dispose()
    {
        lock (Live) if (!Live.Remove(this)) return;
        Stop();
        try { Directory.Delete(_work, true); } catch { }
    }

    public static bool Build(string home, ServerConfig config, out string output)
    {
        output = "";
        if (config.Build.Length == 0) return true;
        using var p = Process.Start(Command(config.Build, Path.Combine(home, config.Dir), s => s));
        var err = p.StandardError.ReadToEndAsync();
        output = p.StandardOutput.ReadToEnd() + err.Result;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    static ProcessStartInfo Command(string[] command, string dir, Func<string, string> expand)
    {
        string exe = command[0];
        if (exe.Contains('/'))
        {
            exe = Path.GetFullPath(Path.Combine(dir, exe));
            if (OperatingSystem.IsWindows() && File.Exists(exe + ".exe")) exe += ".exe";
            if (!File.Exists(exe)) throw new InvalidOperationException($"{exe} does not exist. Run 'httpsuite build' first.");
        }
        else exe = SkipStoreShortcut(exe);
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in command.Skip(1)) psi.ArgumentList.Add(expand(a));
        // Hosting variables would change the port the server listens on.
        foreach (string v in new[] { "PORT", "ASPNETCORE_PORT", "HTTP_PLATFORM_PORT", "ASPNETCORE_URLS" }) psi.Environment.Remove(v);
        return psi;
    }

    /// <summary>
    /// On Windows "python" may first find the Microsoft Store shortcut in WindowsApps, which starts nothing.
    /// Any other match on the PATH is preferred.
    /// </summary>
    static string SkipStoreShortcut(string name)
    {
        if (!OperatingSystem.IsWindows()) return name;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (dir.TrimEnd('\\', '/').EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            string file = Path.Combine(dir, name + ".exe");
            if (File.Exists(file)) return file;
        }
        return name;
    }

    static int FreePort()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint).Port;
    }
}

/// <summary>The files every server under test serves or must keep private. Described in CONTRACT.md.</summary>
static class TestFiles
{
    public const string Css = "body { color: red; }";

    /// <summary>Private files, relative to the content root. Each holds Check.Secret.</summary>
    public static readonly string[] Private =
        ["app_data/config.json", "secret.txt", "public-private/x.txt", "../outside.txt", "../root-private/x.txt"];

    public static readonly string[] DotFiles = [".env", ".env.json", ".git/config", ".git/config.txt", "sub/.hidden.txt"];

    public static void Create(string work)
    {
        string root = Path.Combine(work, "root");
        void Put(string rel, string text)
        {
            string f = Path.GetFullPath(Path.Combine(root, rel));
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllText(f, text);
        }
        Put("public/static/site.css", Css);
        Put("public/static/sub/a b.txt", "spaced");
        Put("public/static/.well-known/token.txt", "token");
        Put("mapped/ok.txt", "ok");
        Put("mapped/sub/deep.txt", "deep");
        foreach (string f in Private) Put(f, Check.Secret);
        foreach (string f in DotFiles) Put("public/static/" + f, Check.Secret);
    }
}
