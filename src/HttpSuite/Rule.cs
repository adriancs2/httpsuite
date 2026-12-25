using System.Net;

namespace HttpSuite;

enum Level
{
    /// <summary>The RFC says MUST, or the response would be broken without it.</summary>
    Must,
    /// <summary>A security weakness, whatever the RFC says.</summary>
    Security,
    /// <summary>The RFC says SHOULD, or recommends it.</summary>
    Should,
    /// <summary>The RFC leaves it open; this is how our servers agreed to behave.</summary>
    Choice,
}

sealed record Rule(string Id, Level Level, string Reference, string Title, Action<Check> Run);

sealed class CheckFailed(string message) : Exception(message);

/// <summary>The server process ended while a rule was running; the rest of the rule makes no sense.</summary>
sealed class ServerDiedException() : Exception("the server process ended");

/// <summary>What a rule uses to talk to one server and to report what it found.</summary>
sealed class Check(IPEndPoint endpoint, string contentRoot, Func<bool> serverIsDead, bool record)
{
    public const string Secret = "TOP-SECRET";

    readonly List<(string Case, string Problem)> _problems = [];
    readonly List<Transcript> _transcripts = [];
    string _case = "";

    public IReadOnlyList<(string Case, string Problem)> Problems => _problems;
    public IReadOnlyList<Transcript> Transcripts => _transcripts;
    public int Cases { get; private set; }
    /// <summary>Folder the server under test serves from. See CONTRACT.md for its content.</summary>
    public string ContentRoot => contentRoot;
    public IPEndPoint Endpoint => endpoint;

    bool _maybeDead;

    /// <summary>A connection ended where that is acceptable; still look whether the server is alive.</summary>
    public void MaybeDead() => _maybeDead = true;

    public RawClient Connect(int timeoutMs = 3000)
    {
        Transcript t = null;
        if (record) { t = new Transcript(_case == "" ? "connection " + (_transcripts.Count + 1) : _case); lock (_transcripts) _transcripts.Add(t); }
        return new RawClient(endpoint, timeoutMs, t);
    }

    /// <summary>Runs one example of the rule. A failure is noted and the rule goes on with the next example.</summary>
    public void Case(string name, Action body)
    {
        _case = name;
        Cases++;
        try { body(); }
        catch (Exception ex) when (ex is CheckFailed or ClosedException or NoAnswerException or BadResponseException) { _problems.Add((name, ex.Message)); }
        finally { _case = ""; }
        // Only after trouble: looking at the process takes far longer than a request.
        bool trouble = _maybeDead || _problems.Count > 0 && _problems[^1].Case == name;
        _maybeDead = false;
        if (!trouble || !serverIsDead()) return;
        _problems.RemoveAll(p => p.Case == name);
        _problems.Add((name, "THE SERVER CRASHED"));
        throw new ServerDiedException();
    }

    public static void That(bool ok, string message) { if (!ok) throw new CheckFailed(message); }

    public static void Same<T>(T want, T got, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(want, got)) throw new CheckFailed($"{what}: expected <{Show(want)}>, got <{Show(got)}>");
    }

    static string Show(object o) => o == null ? "nothing" : Bytes.Escape(System.Text.Encoding.UTF8.GetBytes(o.ToString()), 120);

    /// <summary>The status code the raw request gets, or "closed" / "no answer".</summary>
    public string Outcome(string raw, int timeoutMs = 1500)
    {
        using var c = Connect(timeoutMs);
        c.Send(raw);
        try { return c.Read().Status.ToString(); }
        catch (ClosedException) { MaybeDead(); return "closed"; }
        catch (NoAnswerException) { return "no answer"; }
    }

    /// <summary>The server must answer the raw request with one of the statuses.</summary>
    public void Refuses(string name, string raw, params int[] statuses) => Case(name, () =>
    {
        string got = Outcome(raw);
        That(statuses.Any(s => s.ToString() == got), $"expected {string.Join(" or ", statuses)}, got {Describe(got)}");
    });

    /// <summary>As Refuses, and the connection must be closed: what follows on it cannot be trusted.</summary>
    public void RefusesAndCloses(string name, string raw, params int[] statuses) => Case(name, () =>
    {
        using var c = Connect(1500);
        c.Send(raw);
        string got;
        try { got = c.Read().Status.ToString(); }
        catch (ClosedException) { got = "closed"; }
        catch (NoAnswerException) { got = "no answer"; }
        That(statuses.Any(s => s.ToString() == got), $"expected {string.Join(" or ", statuses)}, got {Describe(got)}");
        That(c.ClosesWithin(2000), $"answered {got} but kept the connection open");
    });

    public void Accepts(string name, string raw, string body = null) => Case(name, () =>
    {
        using var c = Connect();
        c.Send(raw);
        var r = c.Read();
        Same(200, r.Status, "status");
        if (body != null) Same(body, r.Text, "body");
    });

    static string Describe(string got) => got is "closed" or "no answer" ? got : got[0] == '2' ? got + " (accepted)" : got;
}
