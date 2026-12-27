using System.Net;
using Microsoft.Extensions.Logging;

namespace SkyFi.Forwarder.Tests;

public sealed class ForwarderTests : IAsyncLifetime
{
    private const int Timeout = 10_000; // A guard against a hang. Every test here takes milliseconds.

    private static readonly IPEndPoint Client = new(IPAddress.Parse("192.168.1.20"), 50001);
    private static readonly IPEndPoint OtherClient = new(IPAddress.Parse("192.168.1.21"), 50002);
    private static readonly ForwarderOptions Options = new() { Port = "COM3", BaudRate = 9600 };

    private readonly TestClock _clock = new();
    private readonly FakeNetwork _network = new();
    private readonly RecordingLogger _log = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly FakePorts _ports;
    private readonly FakeDevice _mount;
    private Task _running = Task.CompletedTask;

    public ForwarderTests()
    {
        _ports = new FakePorts(_clock);
        _mount = _ports.Plug("COM3");
    }

    public ValueTask InitializeAsync()
    {
        _running = new Forwarder(_network, new MountConnector(Options, _ports, _clock, _log), Options, _clock, _log).RunAsync(_stop.Token);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private async Task ShouldAnswerAsync(IPEndPoint client, string command, string reply)
    {
        _network.Send(client, command);
        (await _network.NextReplyAsync()).ShouldBe((client, reply));
    }

    /// <summary>
    /// Version 1 looked for the carriage return in the first byte of what it had just read, so a reply that arrived in
    /// one piece was waited on forever.
    /// </summary>
    [Fact(Timeout = Timeout)]
    public async Task AReplyThatArrivesInOnePieceGoesToWhoeverAsked()
    {
        await ShouldAnswerAsync(Client, ":e1\r", "=042723\r");
        await ShouldAnswerAsync(OtherClient, ":F1\r", "=\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task AReplyThatArrivesInPiecesIsSentWhole()
    {
        _mount.Answer = static _ => null;
        _network.Send(Client, ":e1\r");
        await _mount.NextCommandAsync();
        await _mount.SayAsync("=04");
        await _mount.SayAsync("2723");
        _network.HasReply.ShouldBeFalse();
        await _mount.SayAsync("\r");
        (await _network.NextReplyAsync()).ShouldBe((Client, "=042723\r"));
    }

    [Fact(Timeout = Timeout)]
    public async Task ARefusalIsAReplyToo()
    {
        _mount.Answer = static _ => "!2\r";
        await ShouldAnswerAsync(Client, ":G130\r", "!2\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task TheEchoOfTheCommandIsNotTheReply()
    {
        _mount.Answer = static command => command + "=042723\r";
        await ShouldAnswerAsync(Client, ":e1\r", "=042723\r");
        await ShouldAnswerAsync(Client, ":f1\r", "=042723\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task AMountThatDoesNotAnswerDoesNotStopTheNextCommand()
    {
        _mount.Answer = static command => command == ":j1\r" ? null : "=100\r";
        _network.Send(Client, ":j1\r");
        await _clock.LetPassAsync(Options.ReplyTimeout);
        await ShouldAnswerAsync(Client, ":f1\r", "=100\r");
    }

    /// <summary>Passed on, it would put every later reply one command behind.</summary>
    [Fact(Timeout = Timeout)]
    public async Task AReplyThatComesTooLateIsNotGivenToTheNextCommand()
    {
        _mount.Answer = static command => command == ":j1\r" ? null : "=100\r";
        _network.Send(Client, ":j1\r");
        await _clock.LetPassAsync(Options.ReplyTimeout);

        // Answered, so the wait for :j1 is over.
        await ShouldAnswerAsync(Client, ":f1\r", "=100\r");
        await _mount.SayAsync("=E6028F\r");
        await ShouldAnswerAsync(Client, ":f2\r", "=100\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task ASilentMountIsReportedOnceAndSoIsItsReturn()
    {
        _mount.Answer = static command => command == ":f1\r" ? "=100\r" : null;
        foreach (var command in new[] { ":j1\r", ":j2\r", ":a1\r", ":a2\r", ":b1\r" })
        {
            _network.Send(Client, command);
            await _clock.LetPassAsync(Options.ReplyTimeout);
        }

        await ShouldAnswerAsync(Client, ":f1\r", "=100\r");
        _log.At(LogLevel.Warning).Count(line => line.Contains("does not answer")).ShouldBe(1);
        _log.At(LogLevel.Information).Count(line => line.Contains("answers again")).ShouldBe(1);
    }

    /// <summary>
    /// The SynScan app repeats a command every few hundred milliseconds until it has a reply. Two replies would leave it
    /// one behind.
    /// </summary>
    [Fact(Timeout = Timeout)]
    public async Task ARepeatOfACommandUnderWayIsForwardedAndAnsweredOnce()
    {
        _mount.Answer = static command => command == ":j1\r" ? null : "=100\r";
        _network.Send(Client, ":j1\r");
        await _mount.NextCommandAsync();
        _network.Send(Client, ":j1\r");
        _network.Send(Client, ":j1\r");
        _network.Send(Client, ":f1\r");
        // From somebody else it is no repeat.
        _network.Send(OtherClient, ":f1\r");
        await _network.AllHandledAsync();

        await _mount.SayAsync("=E6028F\r");
        (await _network.NextReplyAsync()).ShouldBe((Client, "=E6028F\r"));
        (await _network.NextReplyAsync()).ShouldBe((Client, "=100\r"));
        (await _network.NextReplyAsync()).ShouldBe((OtherClient, "=100\r"));
        (await _mount.NextCommandAsync()).ShouldBe(":f1\r");
    }

    /// <summary>Taken for a repeat, the second stop would be dropped and the mount left moving.</summary>
    [Fact(Timeout = Timeout)]
    public async Task AStopAfterAMoveIsNoRepeatOfAnEarlierStop()
    {
        _mount.Answer = static command => command == ":f1\r" ? null : "=\r";
        _network.Send(OtherClient, ":f1\r");
        (await _mount.NextCommandAsync()).ShouldBe(":f1\r");
        // All of it waits behind the other client's question.
        _network.Send(Client, ":K1\r");
        _network.Send(Client, ":J1\r");
        _network.Send(Client, ":K1\r");
        await _network.AllHandledAsync();

        await _mount.SayAsync("=111\r");
        (await _mount.NextCommandAsync()).ShouldBe(":K1\r");
        (await _mount.NextCommandAsync()).ShouldBe(":J1\r");
        (await _mount.NextCommandAsync()).ShouldBe(":K1\r");
    }

    /// <summary>A port can die without an error, when the adapter was unplugged for a moment.</summary>
    [Fact(Timeout = Timeout)]
    public async Task AMountThatStaysSilentHasItsPortOpenedAgain()
    {
        _mount.Answer = static _ => null;
        for (var i = 0; i < Forwarder.SilencesBeforeReopening; i++)
        {
            _ports.Opened.Count.ShouldBe(1);
            _network.Send(Client, $":j{i}\r");
            await _clock.LetPassAsync(Options.ReplyTimeout);
        }

        _mount.Answer = static _ => "=100\r";
        await _clock.LetPassAsync(Forwarder.RetryDelay);
        await ShouldAnswerAsync(Client, ":f1\r", "=100\r");
        _ports.Opened.Count.ShouldBe(2);
        _log.At(LogLevel.Information).Count(line => line.StartsWith("Forwarding to")).ShouldBe(1);
    }

    [Fact(Timeout = Timeout)]
    public async Task ACommandOnceAnsweredCanBeSentAgain()
    {
        for (var i = 0; i < 50; i++)
        {
            await ShouldAnswerAsync(Client, ":e1\r", "=042723\r");
        }
    }

    [Theory(Timeout = Timeout)]
    [InlineData("hello")]
    [InlineData(":e1\r:K1\r")]
    [InlineData("AT+CWJAP_DEF=\"home\",\"secret\"\r\n")]
    public async Task WhatIsNoCommandNeverReachesTheMount(string datagram)
    {
        _network.Send(Client, datagram);
        await ShouldAnswerAsync(Client, ":f1\r", "=\r");
        (await _mount.NextCommandAsync()).ShouldBe(":f1\r");
        _mount.HasCommand.ShouldBeFalse();
    }

    [Fact(Timeout = Timeout)]
    public async Task TheQuestionForTheWifiAdapterIsAnsweredWithoutTheMount()
    {
        _network.Send(Client, "AT+CWMODE_CUR?\r\n");
        (await _network.NextReplyAsync()).ShouldBe((Client, "+CWMODE_CUR:1"));
        (await _network.NextReplyAsync()).ShouldBe((Client, "OK"));
        _mount.HasCommand.ShouldBeFalse();
    }

    [Fact(Timeout = Timeout)]
    public async Task ACableThatIsPulledAndPutBackIsPickedUpAgain()
    {
        await ShouldAnswerAsync(Client, ":f1\r", "=\r");
        _ports.Unplug(_mount);
        _network.Send(Client, ":f1\r");
        await _clock.LetPassAsync(Forwarder.RetryDelay);

        // Not there yet at the first try.
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay);
        var again = _ports.Plug("COM3");
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay * 2);

        await ShouldAnswerAsync(Client, ":f2\r", "=\r");
        (await again.NextCommandAsync()).ShouldBe(":f2\r");
    }

    /// <summary>A mount must not start to move when its cable is put back, for a client that gave up long ago.</summary>
    [Fact(Timeout = Timeout)]
    public async Task ACommandFromBeforeTheCableWasPutBackIsNotSent()
    {
        await ShouldAnswerAsync(Client, ":f1\r", "=\r");
        _ports.Unplug(_mount);
        _network.Send(Client, ":f1\r");
        _network.Send(Client, ":J1\r");
        await _network.AllHandledAsync();
        await _clock.LetPassAsync(Forwarder.RetryDelay);
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay);
        var again = _ports.Plug("COM3");
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay * 2);

        await ShouldAnswerAsync(Client, ":f2\r", "=\r");
        (await again.NextCommandAsync()).ShouldBe(":f2\r");
        again.HasCommand.ShouldBeFalse();
    }

    [Fact(Timeout = Timeout)]
    public async Task AnUnreachableClientDoesNotStopTheOthers()
    {
        _network.Unreachable = Client;
        _network.Send(Client, ":e1\r");
        await ShouldAnswerAsync(OtherClient, ":e1\r", "=042723\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task ANetworkErrorIsWaitedOut()
    {
        _network.FailNextReceive();
        await _clock.LetPassAsync(Forwarder.RetryDelay);
        await ShouldAnswerAsync(Client, ":e1\r", "=042723\r");
    }

    [Fact(Timeout = Timeout)]
    public async Task ANetworkThatStaysBrokenEndsTheProgramSoItCanBeStartedAgain()
    {
        for (var i = 0; i < 10; i++)
        {
            _network.FailNextReceive();
        }

        for (var i = 0; i < 9; i++)
        {
            await _clock.LetPassAsync(Forwarder.RetryDelay);
        }

        await Should.ThrowAsync<System.Net.Sockets.SocketException>(_running);
    }
}
