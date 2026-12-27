using Microsoft.Extensions.Logging;
using SharpAstro.Serial;

namespace SkyFi.Forwarder.Tests;

public sealed class MountConnectorTests
{
    private const int Timeout = 10_000; // A guard against a hang. Every test here takes milliseconds.

    private readonly TestClock _clock = new();
    private readonly RecordingLogger _log = new();
    private readonly FakePorts _ports;

    public MountConnectorTests() => _ports = new FakePorts(_clock);

    private MountConnector Connector(ForwarderOptions options) => new(options, _ports, _clock, _log);

    private async Task LetASilentPortPassAsync(int rates = 1)
    {
        for (var i = 0; i < rates * 2; i++)
        {
            await _clock.LetPassAsync(MountConnector.IdentifyTimeout);
        }
    }

    [Fact(Timeout = Timeout)]
    public async Task APortAndARateAreTakenAsGiven()
    {
        var device = _ports.Plug("COM3");
        await using var mount = await Connector(new() { Port = "COM3", BaudRate = 57600 }).ConnectAsync(TestContext.Current.CancellationToken);
        (mount.PortName, mount.BaudRate).ShouldBe(("COM3", 57600));
        device.HasCommand.ShouldBeFalse();
    }

    [Fact(Timeout = Timeout)]
    public async Task ARateThatWasLeftOutIsFound()
    {
        _ports.Plug("COM3", 115200);
        var connecting = Connector(new() { Port = "COM3" }).ConnectAsync(TestContext.Current.CancellationToken);
        await LetASilentPortPassAsync();
        await using var mount = await connecting;
        mount.BaudRate.ShouldBe(115200);
        _ports.Opened.ShouldBe([("COM3", 9600), ("COM3", 115200)]);
    }

    [Fact(Timeout = Timeout)]
    public async Task APortThatWasLeftOutIsFound()
    {
        _ports.Plug("COM1").Answer = static _ => "focuser 1.0\r";
        _ports.Plug("COM2").Busy = true;
        _ports.Plug("COM4");
        var connecting = Connector(new()).ConnectAsync(TestContext.Current.CancellationToken);
        await LetASilentPortPassAsync(rates: 2);
        await using var mount = await connecting;
        (mount.PortName, mount.BaudRate).ShouldBe(("COM4", 9600));
    }

    /// <summary>Opening one dials the device at its far end, and Windows keeps one for every paired headset.</summary>
    [Fact(Timeout = Timeout)]
    public async Task ABluetoothPortIsNotSearched()
    {
        _ports.Plug(new FakeDevice(new SerialPortInfo("COM1") { Bluetooth = new SerialBluetoothDevice(0x001122334455) }, 9600));
        var connecting = Connector(new()).ConnectAsync(TestContext.Current.CancellationToken);
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay);
        _ports.Plug("COM2");
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay * 2);
        await using var mount = await connecting;
        _ports.Opened.ShouldBe([("COM2", 9600)]);
    }

    [Fact(Timeout = Timeout)]
    public async Task AUsbPortIsAskedFirst()
    {
        _ports.Plug(new FakeDevice(new SerialPortInfo("COM2"), 9600));
        _ports.Plug("COM9");
        await using var mount = await Connector(new()).ConnectAsync(TestContext.Current.CancellationToken);
        _ports.Opened.ShouldBe([("COM9", 9600)]);
    }

    [Fact(Timeout = Timeout)]
    public async Task AMountThatIsNotThereYetIsWaitedForAndSaidOnce()
    {
        var connecting = Connector(new() { Port = "COM3", BaudRate = 9600 }).ConnectAsync(TestContext.Current.CancellationToken);
        foreach (var seconds in new[] { 1, 2, 4, 5, 5 })
        {
            await _clock.LetPassAsync(TimeSpan.FromSeconds(seconds));
        }

        _ports.Plug("COM3");
        await _clock.LetPassAsync(TimeSpan.FromSeconds(5));
        await using var mount = await connecting;
        _log.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldContain("There is no serial port COM3");
    }

    [Fact(Timeout = Timeout)]
    public async Task ItIsFoundAgainUnderAnotherNameAndTheLastPlaceIsTriedFirst()
    {
        _ports.Plug("ttyUSB0").Answer = static _ => null;
        var device = _ports.Plug("ttyUSB1", 115200);
        var connector = Connector(new());
        var connecting = connector.ConnectAsync(TestContext.Current.CancellationToken);
        await LetASilentPortPassAsync(rates: 3);
        await (await connecting).DisposeAsync();

        // Closed and opened again: straight to where it was.
        await (await connector.ConnectAsync(TestContext.Current.CancellationToken)).DisposeAsync();
        _ports.Opened[^1].ShouldBe(("ttyUSB1", 115200));
        _ports.Opened.Count.ShouldBe(5);

        _ports.Unplug(device);
        _ports.Plug("ttyUSB2", 115200);
        connecting = connector.ConnectAsync(TestContext.Current.CancellationToken);
        await LetASilentPortPassAsync(rates: 2);
        await using var mount = await connecting;
        (mount.PortName, mount.BaudRate).ShouldBe(("ttyUSB2", 115200));
    }

    /// <summary>With two mounts on one computer, a loose cable must not hand the client the other telescope.</summary>
    [Fact(Timeout = Timeout)]
    public async Task AnotherMountDoesNotTakeThePlaceOfALostOne()
    {
        var first = _ports.Plug("COM3");
        var connector = Connector(new() { BaudRate = 9600 });
        await (await connector.ConnectAsync(TestContext.Current.CancellationToken)).DisposeAsync();

        _ports.Unplug(first);
        _ports.Plug("COM4").Answer = static _ => "=0328A5\r";
        var connecting = connector.ConnectAsync(TestContext.Current.CancellationToken);
        await _clock.LetPassAsync(MountConnector.FirstRetryDelay);
        connecting.IsCompleted.ShouldBeFalse();
        _log.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldContain("is not the one from before");
    }
}
