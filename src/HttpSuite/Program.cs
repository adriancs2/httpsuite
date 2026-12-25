using System.Text.Json;
using HttpSuite;
using HttpSuite.Rules;

return new App().Main(args);

sealed class App
{
    sealed record Result(Rule Rule, IReadOnlyList<(string Case, string Problem)> Problems, int Cases)
    {
        public bool Ok => Problems.Count == 0;
        /// <summary>Failures that servers.json lists as accepted, with the reason.</summary>
        public List<string> Known = [];

        public Result Accept(Dictionary<string, string> known)
        {
            if (Rule.Level is Level.Must or Level.Security) return this;
            var accepted = Problems.Where(p => known.ContainsKey(Rule.Id + ": " + p.Case)).ToList();
            return this with { Problems = Problems.Except(accepted).ToList(), Known = accepted.Select(p => p.Case + ": " + known[Rule.Id + ": " + p.Case]).ToList() };
        }
    }

    static readonly List<Rule> AllRules = [.. Protocol.Rules, .. Messages.Rules, .. Files.Rules, .. Robustness.Rules];

    public int Main(string[] args)
    {
        try
        {
            string command = args.Length > 0 ? args[0] : "help";
            var words = new List<string>();
            var options = new Dictionary<string, string>();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--")) options[args[i][2..]] = i + 1 < args.Length ? args[++i] : throw new ArgumentException(args[i] + " needs a value");
                else words.Add(args[i]);
            }
            switch (command)
            {
                case "list": return List(options);
                case "build": return Build(words);
                case "test": return Test(words, options);
                case "bench": return Benchmark.Run(words, options);
                case "debug": return Debug(words);
                case "send": return Send(words);
                default: Help(); return command is "help" or "--help" or "-h" ? 0 : 2;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 2;
        }
    }

    static void Help() => Console.WriteLine("""
        httpsuite: one black-box HTTP/1.1 test suite for every server in servers.json

          httpsuite build [server ...]                 build the test apps (default: all)
          httpsuite test  [server ...] [options]       run the rules (default: all servers)
              --only <text>      only rules whose id contains the text
              --level <level>    only must, security, should or choice
              --json <file>      also write the results as JSON
          httpsuite bench [server ...] [options]       benchmark servers one by one (default: all)
              --json <file>      also write the benchmark results as JSON
          httpsuite debug <server> <rule>              run one rule and show every byte sent and received
          httpsuite send  <server> "<raw request>"     send your own bytes: \r \n \t \0 \xNN
          httpsuite list  [--only <text>]              show the rules

        Exit code of 'test': 0 when no "must" or "security" rule failed, otherwise 1.
        """);

    static List<Rule> Select(Dictionary<string, string> options)
    {
        IEnumerable<Rule> rules = AllRules;
        if (options.TryGetValue("only", out string only)) rules = rules.Where(r => r.Id.Contains(only, StringComparison.OrdinalIgnoreCase));
        if (options.TryGetValue("level", out string level))
        {
            if (!Enum.TryParse(level, true, out Level l)) throw new ArgumentException("unknown level: " + level);
            rules = rules.Where(r => r.Level == l);
        }
        var list = rules.ToList();
        return list.Count > 0 ? list : throw new ArgumentException("no rule matches");
    }

    static (string Home, List<ServerConfig> Servers) Servers(List<string> names)
    {
        var (home, all) = ServerConfig.Load();
        if (names.Count == 0 || names is ["all"]) return (home, all);
        return (home, names.Select(n => all.Find(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"unknown server: {n} (known: {string.Join(", ", all.Select(s => s.Name))})")).ToList());
    }

    static int List(Dictionary<string, string> options)
    {
        foreach (var r in Select(options)) Console.WriteLine($"{r.Id,-34} {r.Level,-8} {r.Reference,-22} {r.Title}");
        return 0;
    }

    static int Build(List<string> names)
    {
        var (home, servers) = Servers(names);
        int failed = 0;
        Parallel.ForEach(servers, s =>
        {
            string output;
            bool ok;
            try { ok = ServerHost.Build(home, s, out output); }
            catch (System.ComponentModel.Win32Exception ex) { ok = false; output = ex.Message; }
            lock (Console.Out)
            {
                Console.WriteLine($"{s.Name,-10} {(ok ? "built" : "BUILD FAILED")}");
                if (!ok) { failed++; Console.WriteLine(output); }
            }
        });
        return failed == 0 ? 0 : 1;
    }

    static int Test(List<string> names, Dictionary<string, string> options)
    {
        var rules = Select(options);
        var (home, servers) = Servers(names);
        var results = new Dictionary<string, List<Result>>();
        var errors = new List<string>();
        // Servers run side by side; the rules of one server run one after another.
        Parallel.ForEach(servers, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(servers.Count, 1) }, s =>
        {
            try
            {
                using var host = new ServerHost(home, s);
                host.Start();
                var list = rules.Select(r => RunRule(host, r, record: false, out _).Accept(s.Known)).ToList();
                lock (results) results[s.Name] = list;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                lock (errors) errors.Add(s.Name + ": " + ex.Message);
            }
        });

        var shown = servers.Where(s => results.ContainsKey(s.Name)).Select(s => s.Name).ToList();
        PrintTable(rules, shown, results);
        PrintFailures(rules, shown, results);
        foreach (string e in errors) Console.WriteLine("NOT TESTED  " + e);
        if (options.TryGetValue("json", out string file))
            File.WriteAllText(file, JsonSerializer.Serialize(shown.ToDictionary(n => n, n => results[n].Select(r => new
            {
                id = r.Rule.Id, level = r.Rule.Level.ToString().ToLowerInvariant(), reference = r.Rule.Reference, ok = r.Ok, cases = r.Cases, known = r.Known,
                problems = r.Problems.Select(p => new { example = p.Case, problem = p.Problem }),
            })), new JsonSerializerOptions { WriteIndented = true }));
        bool bad = errors.Count > 0 || results.Values.Any(l => l.Any(r => !r.Ok && (r.Rule.Level is Level.Must or Level.Security)));
        return bad ? 1 : 0;
    }

    static Result RunRule(ServerHost host, Rule rule, bool record, out Check check)
    {
        var c = check = new Check(host.Endpoint, host.ContentRoot, () => host.ExitsWithin(100), record);
        var problems = new List<(string, string)>();
        try { rule.Run(c); }
        catch (Exception ex) when (ex is CheckFailed or ClosedException or NoAnswerException or BadResponseException) { problems.Add(("", ex.Message)); }
        catch (ServerDiedException) { }
        problems.InsertRange(0, c.Problems);
        if (host.HasExited)
        {
            var lines = host.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string why = lines.LastOrDefault(l => l.Contains("panic", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? "no output";
            problems.Add(("", "the server process ended and was restarted: " + why));
            host.Restart();
        }
        return new Result(rule, problems, Math.Max(c.Cases, 1));
    }

    static void PrintTable(List<Rule> rules, List<string> names, Dictionary<string, List<Result>> results)
    {
        Console.WriteLine($"{"rule",-34} {"level",-9}" + string.Concat(names.Select(n => $"{n,-14}")));
        Console.WriteLine(new string('-', 44 + 14 * names.Count));
        for (int i = 0; i < rules.Count; i++)
        {
            Console.Write($"{rules[i].Id,-34} {rules[i].Level.ToString().ToLowerInvariant(),-9}");
            foreach (string n in names)
            {
                var r = results[n][i];
                Console.Write($"{(r.Ok ? r.Known.Count > 0 ? "known" : "ok" : r.Cases > 1 ? $"FAIL {r.Problems.Count}/{r.Cases}" : "FAIL"),-14}");
            }
            Console.WriteLine();
        }
        Console.WriteLine();
        foreach (string n in names)
        {
            var l = results[n];
            Console.WriteLine($"{n,-10} {l.Count(r => r.Ok)}/{l.Count} rules ok, {l.Sum(r => r.Cases)} cases" + string.Concat(
                Enum.GetValues<Level>().Select(v => (v, l.Count(r => !r.Ok && r.Rule.Level == v))).Where(x => x.Item2 > 0).Select(x => $", {x.Item2} {x.v.ToString().ToLowerInvariant()} failed")));
        }
    }

    static void PrintFailures(List<Rule> rules, List<string> names, Dictionary<string, List<Result>> results)
    {
        foreach (string n in names)
            foreach (var r in results[n])
                foreach (string k in r.Known) Console.WriteLine($"known      {n} {r.Rule.Id}, {k}");
        const int max = 6;
        for (int i = 0; i < rules.Count; i++)
            foreach (string n in names)
            {
                var r = results[n][i];
                if (r.Ok) continue;
                Console.WriteLine($"\n{n}  {r.Rule.Id}  [{r.Rule.Level}, {r.Rule.Reference}]  {r.Rule.Title}");
                foreach (var (name, problem) in r.Problems.Take(max)) Console.WriteLine("    " + (name == "" ? "" : name + ": ") + problem);
                if (r.Problems.Count > max) Console.WriteLine($"    ... and {r.Problems.Count - max} more (httpsuite debug {n} {r.Rule.Id})");
            }
        Console.WriteLine();
    }

    static int Debug(List<string> words)
    {
        if (words.Count != 2) throw new ArgumentException("usage: httpsuite debug <server> <rule>");
        var (home, servers) = Servers([words[0]]);
        var matches = AllRules.Where(r => r.Id.Equals(words[1], StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) matches = AllRules.Where(r => r.Id.Contains(words[1], StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1) throw new ArgumentException(matches.Count == 0 ? "unknown rule: " + words[1] : "several rules match: " + string.Join(", ", matches.Select(r => r.Id)));
        using var host = new ServerHost(home, servers[0]);
        host.Start();
        Result r = RunRule(host, matches[0], record: true, out Check check);
        Console.WriteLine($"{host.Name}  {r.Rule.Id}  [{r.Rule.Level}, {r.Rule.Reference}]\n{r.Rule.Title}\n");
        // Failed examples when there are any, otherwise the first few.
        var failed = r.Problems.Select(p => p.Case).ToHashSet();
        var show = check.Transcripts.Where(t => failed.Contains(t.Label)).ToList();
        if (show.Count == 0) show = [.. check.Transcripts];
        foreach (var t in show.Take(12)) { t.Print(Console.Out); Console.WriteLine(); }
        if (show.Count > 12) Console.WriteLine($"  ... {show.Count - 12} more connections not shown\n");
        foreach (var (name, problem) in r.Problems) Console.WriteLine("  FAIL " + (name == "" ? "" : name + ": ") + problem);
        if (r.Ok) Console.WriteLine($"  ok, {r.Cases} case(s)");
        if (host.Output.Length > 0) Console.WriteLine("\n  output of the server:\n" + host.Output);
        return r.Ok ? 0 : 1;
    }

    static int Send(List<string> words)
    {
        if (words.Count != 2) throw new ArgumentException("usage: httpsuite send <server> \"GET / HTTP/1.1\\r\\nHost: h\\r\\n\\r\\n\"");
        var (home, servers) = Servers([words[0]]);
        using var host = new ServerHost(home, servers[0]);
        host.Start();
        var t = new Transcript(host.Name);
        using (var c = new RawClient(host.Endpoint, 1000, t))
        {
            c.Send(Bytes.Unescape(words[1]));
            try { while (true) c.Read(); }
            catch (Exception ex) when (ex is ClosedException or NoAnswerException) { }
            catch (BadResponseException ex) { Console.WriteLine("not a valid response: " + ex.Message); }
        }
        t.Print(Console.Out);
        return 0;
    }
}
