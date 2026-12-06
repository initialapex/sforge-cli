using Sforge.Core.Serial;

namespace Sforge.Core.Tests;

public class SerialToolTests
{
    /// <summary>A device that answers commands with scripted replies, delivered in small pieces.</summary>
    private sealed class FakeDevice(Dictionary<string, string> replies, string? noise = null) : ISerialLink
    {
        private readonly Queue<string> _pending = new(noise is null ? [] : [noise]);

        public List<string> Sent { get; } = [];

        public void Write(string text)
        {
            Sent.Add(text);
            var command = text.TrimEnd('\r', '\n');
            if (replies.TryGetValue(command, out var reply))
            {
                foreach (var piece in reply.Chunk(5))
                {
                    _pending.Enqueue(new string(piece));
                }
            }
        }

        public string ReadAvailable() => _pending.Count > 0 ? _pending.Dequeue() : string.Empty;

        public void Dispose()
        {
        }
    }

    private static SerialOptions Options(string? log = null, double timeout = 1) =>
        new("COM9", 115200, "\r\n", TimeSpan.FromSeconds(timeout), log);

    [Fact]
    public void Expect_SendsTheCommandAndMatchesAcrossChunks()
    {
        var device = new FakeDevice(new() { ["status"] = "boot ok\r\nstate: CONNECTED rssi=-61\r\n" });

        var outcome = SerialTool.Expect(device, Options(), "status", @"state: (\w+)");

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Equal(["status\r\n"], device.Sent);
        Assert.Contains("state: CONNECTED", outcome.Message);
    }

    [Fact]
    public void Expect_TimesOutWithWhatArrived()
    {
        var device = new FakeDevice(new() { ["status"] = "state: IDLE\r\n" });

        var outcome = SerialTool.Expect(device, Options(timeout: 0.3), "status", "state: CONNECTED");

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("state: IDLE", outcome.Message);
    }

    [Fact]
    public void Expect_KeepsTheExchangeAsEvidence()
    {
        var log = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N"), "serial.log");
        var device = new FakeDevice(new() { ["status"] = "state: CONNECTED\r\n" });

        SerialTool.Expect(device, Options(log), "status", "CONNECTED");
        SerialTool.Expect(device, Options(log), "status", "CONNECTED");

        var text = File.ReadAllText(log);
        Assert.Equal(2, text.Split("> status").Length - 1);
        Assert.Contains("COM9 115200", text);
    }

    [Theory]
    [InlineData("sforge-fw v1.4.2\r\n", "1.4.2", ExitCodes.Ok)]
    [InlineData("version: 1.4.2-rc.1+3f9a\r\n", "1.4.2-rc.1+3f9a", ExitCodes.Ok)]
    [InlineData("sforge-fw v1.4.1\r\n", "1.4.2", ExitCodes.Error)]
    public void Doctor_ComparesTheFirmwareVersionWithTheBuild(string reply, string expected, int exitCode)
    {
        var device = new FakeDevice(new() { ["version"] = reply }, noise: "I (123) wifi: init\r\n");

        var outcome = SerialTool.Doctor(device, Options(), "version", expected);

        Assert.Equal(exitCode, outcome.ExitCode);
    }

    [Fact]
    public void Doctor_ExplainsASilentDevice()
    {
        var outcome = SerialTool.Doctor(new FakeDevice([]), Options(timeout: 0.2), "version", null);
        Assert.Contains("did not answer 'version'", outcome.Message);
    }
}
