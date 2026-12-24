using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SonosStreaming.Core.Audio;
using SonosStreaming.Core.Audio.Dsp;
using SonosStreaming.Core.Network;
using SonosStreaming.Core.State;
using Xunit;

namespace SonosStreaming.Tests;

public sealed class ReliabilityTests
{
    [Theory]
    [InlineData("msedge", true)]
    [InlineData("MSEdge", true)]
    [InlineData("msedgewebview2", false)]
    [InlineData("chrome", false)]
    [InlineData("firefox", false)]
    public void DefaultPicker_RecognizesEdgeEvenWithoutAWindow(string processName, bool visible)
    {
        Assert.Equal(visible, ProcessLoopbackSource.IsUserFacingProcess(-1, processName, null, null));
    }

    [Fact]
    public void AllOutputs_RequiresWholeSystemAndExplicitOptIn()
    {
        var selection = new Selection();
        Assert.Null(ProcessCaptureTarget.Resolve(selection, false));
        Assert.Equal(new ProcessCaptureTarget(Environment.ProcessId, ProcessLoopbackMode.ExcludeProcessTree),
            ProcessCaptureTarget.Resolve(selection, true));
        selection.Source = AudioSourceSelection.Process;
        Assert.Throws<InvalidOperationException>(() => ProcessCaptureTarget.Resolve(selection, true));
        selection.ProcessSelection = new AudioSourceProcessSelection { Pid = 123 };
        Assert.Equal(new ProcessCaptureTarget(123, ProcessLoopbackMode.IncludeProcessTree),
            ProcessCaptureTarget.Resolve(selection, true));
    }

    private static Exception Invalidated() => new COMException("lost", unchecked((int)0x88890004));

    [Fact]
    public async Task InvalidatedOutput_ReopensOnce()
    {
        int attempts = 0;
        var output = await AudioDeviceFailure.OpenAsync(
            () => ++attempts == 1 ? throw Invalidated() : "new endpoint", TestContext.Current.CancellationToken);
        Assert.Equal("new endpoint", output);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task PersistentInvalidation_StopsWithActionableError()
    {
        int attempts = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AudioDeviceFailure.OpenAsync<int>(() => { attempts++; throw Invalidated(); }, TestContext.Current.CancellationToken));
        Assert.Equal(2, attempts);
        Assert.Contains("Windows Sound", error.Message);
        Assert.Contains("0x88890004", error.Message);
    }

    [Fact]
    public async Task OtherCaptureFailures_AreNotRetried()
    {
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidCastException>(() =>
            AudioDeviceFailure.OpenAsync<int>(() => { attempts++; throw new InvalidCastException(); }, TestContext.Current.CancellationToken));
        Assert.Equal(1, attempts);
    }

    private sealed class CaptureProbe : WasapiCaptureBase
    {
        public void Fail(Exception error) => _channel.Writer.TryComplete(error);
        protected override unsafe void ConvertToFloat(byte* src, float[] dst, uint frames) { }
    }

    [Fact]
    public async Task TerminalCaptureFault_IsNotIdleOrNormalShutdown()
    {
        using var capture = new CaptureProbe();
        var waiting = capture.NextFrameAsync(TestContext.Current.CancellationToken);
        var failure = AudioDeviceFailure.Describe(Invalidated());
        capture.Fail(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => waiting));
    }

    [Fact]
    public async Task PinnedClient_BindsOutgoingSocketAndAdvertisesSameAddress()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var network = new SpeakerNetwork("127.0.0.2");
        using var discovery = new SsdpDiscovery(network);
        var lookup = discovery.LookupAsync(IPAddress.Loopback, (ushort)((IPEndPoint)server.LocalEndpoint).Port, ct);
        using var peer = await server.AcceptTcpClientAsync(ct);
        Assert.Equal(IPAddress.Parse("127.0.0.2"), ((IPEndPoint)peer.Client.RemoteEndPoint!).Address);
        Assert.Equal(network.BindAddress, network.StreamAddress(IPAddress.Loopback));
        var stream = peer.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.0 200 OK\r\nConnection: close\r\n\r\n<friendlyName>Office</friendlyName><UDN>uuid:RINCON_TEST</UDN>"u8.ToArray(), ct);
        peer.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal("Office", (await lookup).FriendlyName);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("not an ip")]
    [InlineData("::1")]
    public void BadPin_NeverSilentlyUsesAnotherInterface(string address)
    {
        Assert.Throws<InvalidOperationException>(() => new SpeakerNetwork(address).StreamAddress(IPAddress.Loopback));
    }

    [Fact]
    public void StreamPaths_AreRedactedIncludingHistoricalRadioUris()
    {
        const string token = "123456789abCDef0";
        string line = $"x-rincon-mp3radio://host:8000/stream/{token}.aac GET /stream/{token}.wav HTTP/1.0";
        var safe = StreamPrivacy.Redact(line);
        Assert.DoesNotContain(token, safe);
        Assert.Contains("[redacted].wav", safe);
        Assert.Equal(safe, StreamPrivacy.Redact(safe));
    }

    [Fact]
    public void Spectrum_PreservesPartialWindowsAndPublishedFrames()
    {
        var samples = new float[4096 * 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = MathF.Sin(i / 13f);
        var whole = new SpectrumAnalyzer();
        whole.Process(samples, 2);
        var split = new SpectrumAnalyzer();
        split.Process(samples.AsSpan(0, 4800), 2);
        var first = split.Snapshot;
        var copy = first.ToArray();
        split.Process(samples.AsSpan(4800), 2);
        Assert.Equal(whole.Snapshot, split.Snapshot);
        Assert.Equal(copy, first);
        Assert.NotSame(first, split.Snapshot);
        split.Reset();
        Assert.All(split.Snapshot, v => Assert.Equal(0f, v));
    }

    [Theory]
    [InlineData(44100, 1)]
    [InlineData(48000, 2)]
    [InlineData(96000, 6)]
    public void Spectrum_MapsSameFrequencyAcrossFormats(int rate, int channels)
    {
        var samples = new float[2048 * channels];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = MathF.Sin(2 * MathF.PI * 3000 * (i / channels) / rate);
        var analyzer = new SpectrumAnalyzer();
        analyzer.Process(samples, (ushort)channels, (uint)rate);
        Assert.InRange(Array.IndexOf(analyzer.Snapshot, analyzer.Snapshot.Max()), 45, 47);
    }
}
