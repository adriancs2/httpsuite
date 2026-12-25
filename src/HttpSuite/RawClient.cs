using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HttpSuite;

/// <summary>The server closed or reset the connection while the client was waiting for data.</summary>
sealed class ClosedException(string message) : Exception(message);

/// <summary>The server sent nothing within the read timeout.</summary>
sealed class NoAnswerException(string message) : Exception(message);

/// <summary>The server sent something that is not a well-formed HTTP response.</summary>
sealed class BadResponseException(string message) : Exception(message);

static class Bytes
{
    /// <summary>Latin-1: one char is one byte, so tests can write any byte as \x00-\xff.</summary>
    public static byte[] Of(string s) => Encoding.Latin1.GetBytes(s);
    public static string Text(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b);

    public static string Escape(ReadOnlySpan<byte> b, int max = int.MaxValue)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < b.Length; i++)
        {
            if (i >= max) { sb.Append($"... [{b.Length} bytes in total]"); break; }
            byte x = b[i];
            if (x == '\r') sb.Append("\\r");
            else if (x == '\n') sb.Append("\\n");
            else if (x < 32 || x > 126) sb.Append("\\x").Append(x.ToString("x2"));
            else sb.Append((char)x);
        }
        return sb.ToString();
    }

    /// <summary>Turns \r \n \t \0 \\ and \xNN into bytes (for requests typed on the command line).</summary>
    public static string Unescape(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 == s.Length) { sb.Append(s[i]); continue; }
            char c = s[++i];
            if (c == 'x' && i + 2 < s.Length) { sb.Append((char)Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; }
            else sb.Append(c switch { 'r' => '\r', 'n' => '\n', 't' => '\t', '0' => '\0', _ => c });
        }
        return sb.ToString();
    }
}

sealed class Response
{
    public int Status;
    public string Version = "";
    public readonly List<KeyValuePair<string, string>> Headers = [];
    public byte[] Body = [];
    public bool Chunked;

    public string Text => Encoding.UTF8.GetString(Body);

    public string Header(string name)
    {
        foreach (var h in Headers) if (h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return h.Value;
        return null;
    }

    public int Count(string name) => Headers.Count(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What went over one connection, for the debug command.</summary>
sealed class Transcript(string label)
{
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly List<(long Ms, string What, byte[] Data)> _events = [];
    public string Label => label;

    public void Add(string what, ReadOnlySpan<byte> data) { lock (_events) _events.Add((_clock.ElapsedMilliseconds, what, data.ToArray())); }

    public void Print(TextWriter w)
    {
        w.WriteLine($"  --- {label} ---");
        lock (_events)
            foreach (var (ms, what, data) in _events)
            {
                w.WriteLine($"  {ms,6} ms  {what}" + (data.Length > 0 ? $" {data.Length} bytes" : ""));
                if (data.Length == 0) continue;
                string text = Bytes.Escape(data, 1500);
                foreach (string line in text.Replace("\\r\\n", "\\r\\n\n").Split('\n'))
                    if (line.Length > 0) w.WriteLine("             " + line);
            }
    }
}

/// <summary>
/// A minimal HTTP/1.1 client over a plain socket. It shares no code with any server under test,
/// sends exactly the bytes it is given, and checks the framing of what comes back.
/// </summary>
sealed class RawClient : IDisposable
{
    readonly Socket _s;
    readonly Transcript _log;
    readonly byte[] _buf = new byte[64 * 1024];
    int _start, _end;

    public RawClient(IPEndPoint ep, int timeoutMs, Transcript log)
    {
        _log = log;
        _s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { _s.Connect(ep); }
        catch (SocketException ex) { _s.Dispose(); throw new ClosedException("cannot connect: " + ex.SocketErrorCode); }
        TimeoutMs = timeoutMs;
        _s.SendTimeout = 10000;
    }

    public int TimeoutMs { set => _s.ReceiveTimeout = value; }

    public void Send(string s) => Send(Bytes.Of(s));

    public void Send(ReadOnlySpan<byte> b)
    {
        _log?.Add("sent", b);
        try { while (b.Length > 0) b = b[_s.Send(b)..]; }
        catch (SocketException ex)
        {
            // The server may answer and close before it has read everything; the answer can still be read.
            _log?.Add("send failed: " + ex.SocketErrorCode, []);
        }
    }

    public Response Get(string target, string headers = "")
    {
        Send($"GET {target} HTTP/1.1\r\nHost: test\r\n{headers}\r\n");
        return Read();
    }

    public Response Read(bool headRequest = false)
    {
        var r = new Response();
        string line = ReadLine();
        string[] p = line.Split(' ', 3);
        if (p.Length < 2 || !p[0].StartsWith("HTTP/1.") || p[1].Length != 3 || !int.TryParse(p[1], out r.Status))
            throw new BadResponseException("bad status line: " + Bytes.Escape(Bytes.Of(line), 100));
        r.Version = p[0];
        while ((line = ReadLine()).Length > 0)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new BadResponseException("bad header line: " + Bytes.Escape(Bytes.Of(line), 100));
            r.Headers.Add(new(line[..colon], line[(colon + 1)..].Trim()));
        }
        if (headRequest || r.Status < 200 || r.Status is 204 or 304) return r;

        string te = r.Header("Transfer-Encoding"), cl = r.Header("Content-Length");
        if (te != null && cl != null) throw new BadResponseException("response has both Transfer-Encoding and Content-Length");
        if (te != null)
        {
            r.Chunked = true;
            var ms = new MemoryStream();
            while (true)
            {
                string size = ReadLine().Split(';')[0].Trim();
                if (!int.TryParse(size, System.Globalization.NumberStyles.AllowHexSpecifier, null, out int n) || n < 0)
                    throw new BadResponseException("bad chunk size: " + Bytes.Escape(Bytes.Of(size), 100));
                if (n == 0) { while (ReadLine().Length > 0) { } break; }
                ms.Write(ReadBytes(n));
                if (ReadLine().Length != 0) throw new BadResponseException("missing CRLF after a chunk");
            }
            r.Body = ms.ToArray();
        }
        else if (cl != null)
        {
            if (!int.TryParse(cl, out int n) || n < 0) throw new BadResponseException("bad Content-Length: " + cl);
            r.Body = ReadBytes(n);
        }
        else r.Body = ReadToEnd();
        return r;
    }

    /// <summary>True when the server closes the connection within the time without sending more data.</summary>
    public bool ClosesWithin(int ms)
    {
        if (_end > _start) return false;
        TimeoutMs = ms;
        try { Fill(); return false; }
        catch (ClosedException) { return true; }
        catch (NoAnswerException) { return false; }
    }

    string ReadLine()
    {
        int scanned = 0;
        while (true)
        {
            int i = _buf.AsSpan(_start + scanned, _end - _start - scanned).IndexOf("\r\n"u8);
            if (i >= 0)
            {
                string line = Bytes.Text(_buf.AsSpan(_start, scanned + i));
                _start += scanned + i + 2;
                return line;
            }
            scanned = Math.Max(0, _end - _start - 1);
            Fill();
        }
    }

    byte[] ReadBytes(int count)
    {
        var result = new byte[count];
        for (int got = 0; got < count;)
        {
            if (_end == _start) Fill();
            int n = Math.Min(count - got, _end - _start);
            _buf.AsSpan(_start, n).CopyTo(result.AsSpan(got));
            _start += n;
            got += n;
        }
        return result;
    }

    byte[] ReadToEnd()
    {
        var ms = new MemoryStream();
        while (true)
        {
            ms.Write(_buf, _start, _end - _start);
            _start = _end = 0;
            try { Fill(); } catch (ClosedException) { return ms.ToArray(); }
        }
    }

    void Fill()
    {
        if (_start > 0)
        {
            _buf.AsSpan(_start, _end - _start).CopyTo(_buf);
            _end -= _start;
            _start = 0;
        }
        if (_end == _buf.Length) throw new BadResponseException("a line in the response is longer than 64 KB");
        int n;
        try { n = _s.Receive(_buf, _end, _buf.Length - _end, SocketFlags.None); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
        {
            _log?.Add("no answer (timeout)", []);
            throw new NoAnswerException("no answer");
        }
        catch (SocketException ex)
        {
            _log?.Add("connection reset by the server", []);
            throw new ClosedException("connection reset (" + ex.SocketErrorCode + ")");
        }
        if (n == 0)
        {
            _log?.Add("closed by the server", []);
            throw new ClosedException("connection closed");
        }
        _log?.Add("received", _buf.AsSpan(_end, n));
        _end += n;
    }

    public void Dispose() => _s.Dispose();
}
