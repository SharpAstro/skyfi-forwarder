using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkyFi.Forwarder.Tests;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Extensions;

namespace SkyFi.Forwarder.EndToEnd;

/// <summary>
/// The whole way, over real UDP sockets and on the real clock: a client, the forwarder, a serial cable in memory and
/// TianWen's simulated mount at its far end. Explicit, so not part of a plain <c>dotnet test</c>: they take seconds, and need UDP
/// port 11880, the only one TianWen's driver sends to.
/// </summary>
public sealed class RealClientTests : IClassFixture<TianWenData>, IAsyncLifetime
{
    private const int Timeout = 60_000; // A guard against a hang.

    private static readonly ForwarderOptions Options = new() { Listen = new IPEndPoint(IPAddress.Loopback, MotorProtocol.UdpPort) };

    private readonly ILoggerFactory _logging = LoggerFactory.Create(static builder => builder
        .SetMinimumLevel(LogLevel.Debug)
        .AddSimpleConsole(static console => console.SingleLine = true));
    private readonly CancellationTokenSource _stop = new();
    private readonly FakePorts _ports = new(TimeProvider.System);
    private readonly UdpDatagramSocket _socket = new(Options.Listen);
    private readonly ServiceProvider _tianWen;
    private readonly FakeDevice _mount;
    private Task _running = Task.CompletedTask;

    public RealClientTests()
    {
        _tianWen = new ServiceCollection().AddSingleton(_logging).AddLogging().AddExternal().AddSkywatcher().BuildServiceProvider();
        _mount = _ports.Plug("COM3");
    }

    public async ValueTask InitializeAsync()
    {
        _mount.Answer = (await SimulatedMount.CreateAsync(_tianWen)).Answer;
        var logger = _logging.CreateLogger("skyfi-forwarder");
        _running = new Forwarder(_socket, new MountConnector(Options, _ports, TimeProvider.System, logger), Options, TimeProvider.System, logger)
            .RunAsync(_stop.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _socket.Dispose();
        _stop.Dispose();
        await _tianWen.DisposeAsync();
        _logging.Dispose();
    }

    [Fact(Timeout = Timeout, Explicit = true)]
    public async Task TianWenTracksAndSlewsThroughTheForwarder()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var mount = await ConnectAsync(cancellationToken);

        await mount.SetTrackingAsync(true, cancellationToken);
        (await mount.IsTrackingAsync(cancellationToken)).ShouldBeTrue();
        AxisIsRunning(1).ShouldBeTrue();
        AxisIsRunning(2).ShouldBeFalse();

        // From the pole, where it starts: three degrees, on the declination axis alone.
        var rightAscension = await mount.GetRightAscensionAsync(cancellationToken);
        await mount.BeginSlewRaDecAsync(rightAscension, 87, cancellationToken);
        AxisIsRunning(2).ShouldBeTrue();
        while (await mount.IsSlewingAsync(cancellationToken))
        {
            await Task.Delay(100, cancellationToken);
        }

        (await mount.GetDeclinationAsync(cancellationToken)).ShouldBe(87, 0.01);
        AxisIsRunning(2).ShouldBeFalse();

        await mount.SetTrackingAsync(false, cancellationToken);
        AxisIsRunning(1).ShouldBeFalse();
        await mount.DisconnectAsync(cancellationToken);
    }

    /// <summary>
    /// The forwarder sends nothing a second time: whether a command may be repeated only the client can judge. So the client has to do it, and its next try has to get through. It
    /// comes after 500 ms. Were the forwarder still waiting for the mount then, it would drop it as a repeat, and the axis would run on until the one after that, at 2.5 s.
    /// </summary>
    [Fact(Timeout = Timeout, Explicit = true)]
    public async Task AStopThatTheMountMissesIsSentAgainAndGetsThrough()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var mount = await ConnectAsync(cancellationToken);
        await mount.SetTrackingAsync(true, cancellationToken);
        AxisIsRunning(1).ShouldBeTrue();
        var stops = new ConcurrentQueue<long>();
        var answer = _mount.Answer;
        _mount.Answer = command =>
        {
            if (command != ":K1\r")
            {
                return answer(command);
            }
            stops.Enqueue(Stopwatch.GetTimestamp());
            return stops.Count == 1 ? null : answer(command);
        };

        await mount.SetTrackingAsync(false, cancellationToken);

        AxisIsRunning(1).ShouldBeFalse();
        stops.Count.ShouldBe(2);
        Stopwatch.GetElapsedTime(stops.First(), stops.Last()).ShouldBeLessThan(TimeSpan.FromSeconds(2));
        await mount.DisconnectAsync(cancellationToken);
    }

    /// <summary>A mount of the test's own: TianWen writes down where each one stood, and takes one that is back at home for one that lost its power.</summary>
    private async Task<IMountDriver> ConnectAsync(CancellationToken cancellationToken, [CallerMemberName] string id = "")
    {
        var device = new SkywatcherDevice(DeviceType.Mount, id, "Forwarded mount", IPAddress.Loopback.ToString());
        device.TryInstantiateDriver<IMountDriver>(_tianWen, out var driver).ShouldBeTrue();
        var mount = driver.ShouldNotBeNull();
        await mount.ConnectAsync(cancellationToken);
        mount.Connected.ShouldBeTrue();
        await mount.SetSiteLatitudeAsync(48.2, cancellationToken);
        await mount.SetSiteLongitudeAsync(16.4, cancellationToken);
        (await mount.IsTrackingAsync(cancellationToken)).ShouldBeFalse();
        return mount;
    }

    /// <summary>Asks the mount itself, not through the forwarder: the second digit of its status.</summary>
    private bool AxisIsRunning(int axis)
    {
        var status = _mount.Answer($":f{axis}\r").ShouldNotBeNull();
        status.Length.ShouldBe(5, status);
        return ((status[2] - '0') & 1) != 0;
    }

    /// <summary>
    /// On Windows a reply to a client that has gone comes back as an error of the forwarder's next receive (10054), which
    /// ended version 1.
    /// </summary>
    [Fact(Timeout = Timeout, Explicit = true)]
    public async Task AClientThatIsGoneBeforeItsReplyDoesNotStopTheForwarder()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = _mount.Answer;
        _mount.Answer = command =>
        {
            if (command != ":j1\r")
            {
                return answer(command);
            }

            asked.TrySetResult();
            return null;
        };
        using (var quitter = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            await quitter.SendAsync(":j1\r"u8.ToArray(), Options.Listen, TestContext.Current.CancellationToken);
            await asked.Task.WaitAsync(TestContext.Current.CancellationToken);
        }

        await _mount.SayAsync("=000080\r");
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        for (var i = 0; i < 3; i++)
        {
            (await AskAsync(client, ":e1\r")).ShouldBe("=032700\r");
        }

        _running.IsCompleted.ShouldBeFalse();
    }

    [Fact(Timeout = Timeout, Explicit = true)]
    public async Task ACableThatIsPulledAndPutBackIsPickedUpAgain()
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        (await AskAsync(client, ":e1\r")).ShouldBe("=032700\r");
        _ports.Unplug(_mount);

        var again = _ports.Plug("COM7");
        again.Answer = _mount.Answer;
        (await AskAsync(client, ":a1\r")).ShouldBe("=00B289\r");
    }

    /// <summary>Asks as clients do: again, until there is a reply.</summary>
    private static async Task<string> AskAsync(UdpClient client, string command)
    {
        while (true)
        {
            await client.SendAsync(Encoding.ASCII.GetBytes(command), Options.Listen, TestContext.Current.CancellationToken);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            patience.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                return Encoding.ASCII.GetString((await client.ReceiveAsync(patience.Token)).Buffer);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
            }
        }
    }
}
