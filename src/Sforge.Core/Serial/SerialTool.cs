using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Serial;

/// <summary>A serial connection to a device; the real one wraps <see cref="SerialPort"/>, tests use a fake.</summary>
public interface ISerialLink : IDisposable
{
    void Write(string text);

    /// <summary>Returns what arrived since the last call; empty when nothing did.</summary>
    string ReadAvailable();
}

/// <summary>Options shared by the serial commands.</summary>
public sealed record SerialOptions(string Port, int Baud, string NewLine, TimeSpan Timeout, string? LogPath);

/// <summary>
/// The serial verify tool (T4-5): send a command, wait for a reply that matches a pattern within a timeout,
/// and keep everything received as evidence. <c>doctor</c> checks the firmware version, the one command every
/// sforge firmware project must provide.
/// </summary>
public static partial class SerialTool
{
    [GeneratedRegex(@"v?(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.+\-]+)?)")]
    private static partial Regex VersionPattern();

    /// <summary>Opens a real serial port.</summary>
    public static ISerialLink Open(SerialOptions options) => new PortLink(options.Port, options.Baud);

    public static Outcome List() =>
        Outcome.Ok(SerialPort.GetPortNames().Length == 0 ? "No serial ports." : string.Join("\n", SerialPort.GetPortNames().Order()),
            new { ports = SerialPort.GetPortNames().Order().ToArray() });

    /// <summary>Sends <paramref name="send"/> (optional) and waits until the received text matches <paramref name="pattern"/>.</summary>
    public static Outcome Expect(ISerialLink link, SerialOptions options, string? send, string pattern)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Multiline);
        }
        catch (ArgumentException ex)
        {
            return Outcome.Error($"Invalid pattern: {ex.Message}");
        }

        var (match, text, elapsedMs) = WaitFor(link, options, send, regex);
        if (match is not null)
        {
            return Outcome.Ok($"Matched '{match.Value.Trim()}' after {elapsedMs} ms.",
                new { matched = match.Value, groups = match.Groups.Values.Skip(1).Select(g => g.Value).ToArray(), received = text, elapsedMs });
        }

        var tail = text.Length > 400 ? "..." + text[^400..] : text;
        return Outcome.Error($"No match for '{pattern}' within {options.Timeout.TotalSeconds:0.#} s. Received:\n{tail}",
            new { received = text });
    }

    /// <summary>Sends, then reads until the pattern matches or the timeout passes; logs the exchange.</summary>
    private static (Match? Match, string Received, long ElapsedMs) WaitFor(ISerialLink link, SerialOptions options, string? send, Regex regex)
    {
        var received = new StringBuilder();
        if (send is not null)
        {
            link.Write(send + options.NewLine);
        }

        // Devices answer in lines: match only complete lines, so a reply that arrives in pieces is not cut short.
        var watch = Stopwatch.StartNew();
        Match? match = null;
        while (watch.Elapsed < options.Timeout)
        {
            var chunk = link.ReadAvailable();
            if (chunk.Length > 0)
            {
                received.Append(chunk);
                var all = received.ToString();
                var complete = all[..(all.LastIndexOf('\n') + 1)];
                var candidate = regex.Match(complete);
                if (candidate.Success)
                {
                    match = candidate;
                    break;
                }
            }
            else
            {
                Thread.Sleep(20);
            }
        }

        var text = received.ToString();
        if (match is null && regex.Match(text) is { Success: true } last)
        {
            // A last line without a line break.
            match = last;
        }
        WriteLog(options, send, text);
        return (match, text, watch.ElapsedMilliseconds);
    }

    /// <summary>Records everything received for a while (for manual cases the developer drives).</summary>
    public static Outcome Record(ISerialLink link, SerialOptions options, TimeSpan duration)
    {
        var received = new StringBuilder();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration)
        {
            var chunk = link.ReadAvailable();
            if (chunk.Length > 0)
            {
                received.Append(chunk);
            }
            else
            {
                Thread.Sleep(20);
            }
        }

        WriteLog(options, null, received.ToString());
        return Outcome.Ok($"Recorded {received.Length} characters in {duration.TotalSeconds:0.#} s" +
            (options.LogPath is null ? "." : $" to {options.LogPath}."), new { received = received.ToString() });
    }

    /// <summary>
    /// Asks the firmware for its version and compares it with <paramref name="expectedVersion"/> (the build under
    /// test). Without an expected version it reports what the device answered.
    /// </summary>
    public static Outcome Doctor(ISerialLink link, SerialOptions options, string command, string? expectedVersion)
    {
        var (match, text, _) = WaitFor(link, options, command, VersionPattern());
        if (match is null)
        {
            return Outcome.Error($"The device did not answer '{command}' with a version. Check the port, the baud rate, " +
                $"and that the firmware provides the version command. Received:\n{text}");
        }

        var version = match.Groups[1].Value;
        if (expectedVersion is not null && !string.Equals(version, expectedVersion.TrimStart('v'), StringComparison.Ordinal))
        {
            return Outcome.Error($"The device runs {version}, not the build under test ({expectedVersion}). Flash the new build first.",
                new { version, expected = expectedVersion });
        }

        return Outcome.Ok(expectedVersion is null ? $"The device runs {version}." : $"The device runs the build under test ({version}).",
            new { version });
    }

    private static void WriteLog(SerialOptions options, string? sent, string received)
    {
        if (options.LogPath is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.LogPath))!);
        var entry = new StringBuilder();
        entry.Append(System.Globalization.CultureInfo.InvariantCulture, $"--- {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {options.Port} {options.Baud}\n");
        if (sent is not null)
        {
            entry.Append("> ").Append(sent).Append('\n');
        }

        entry.Append(received).Append('\n');
        File.AppendAllText(options.LogPath, entry.ToString());
    }

    /// <summary>The real port.</summary>
    private sealed class PortLink : ISerialLink
    {
        private readonly SerialPort _port;

        public PortLink(string name, int baud)
        {
            _port = new SerialPort(name, baud) { Encoding = Encoding.UTF8, ReadTimeout = 50, WriteTimeout = 1000 };
            _port.Open();
            _port.DiscardInBuffer();
        }

        public void Write(string text) => _port.Write(text);

        public string ReadAvailable() => _port.BytesToRead > 0 ? _port.ReadExisting() : string.Empty;

        public void Dispose() => _port.Dispose();
    }
}
