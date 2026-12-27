using System.Collections.Specialized;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;

namespace SkyFi.Forwarder.EndToEnd;

/// <summary>
/// TianWen's simulated EQ6 motor controller: it moves its axes at the rates it is told, refuses what a real one refuses, and
/// is what TianWen's own driver is tested against. TianWen talks to it directly; here it is put at the far end of the cable.
/// </summary>
internal sealed class SimulatedMount(ISerialConnection board)
{
    private static readonly ReadOnlyMemory<byte> Terminator = "\r"u8.ToArray();

    private readonly Lock _gate = new();

    public static async Task<SimulatedMount> CreateAsync(IServiceProvider services)
    {
        // The class is internal to TianWen.Lib. This port name of its fake mount is the public way to it.
        var device = new TianWen.Lib.Devices.Fake.FakeDevice(DeviceType.Mount, 1, new NameValueCollection { ["port"] = "SkyWatcher" });
        var board = await device.ConnectSerialDeviceAsync(
            services.GetRequiredService<IExternal>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger("mount"),
            services.GetRequiredService<ITimeProvider>(),
            encoding: Encoding.ASCII,
            cancellationToken: TestContext.Current.CancellationToken);
        return new SimulatedMount(board ?? throw new InvalidOperationException("TianWen.Lib has no simulated Skywatcher mount any more."));
    }

    /// <summary>What the mount answers to a command, or null for nothing.</summary>
    public string? Answer(string command)
    {
        // One exchange at a time: a test asks the mount behind the forwarder's back.
        lock (_gate)
        {
            return AtOnce(board.TryWriteAsync(Encoding.ASCII.GetBytes(command), CancellationToken.None))
                && AtOnce(board.TryReadTerminatedAsync(Terminator, CancellationToken.None)) is { } reply
                    ? reply + "\r"
                    : null;
        }
    }

    private static T AtOnce<T>(ValueTask<T> answer)
        => answer.IsCompletedSuccessfully ? answer.Result : throw new InvalidOperationException("The simulated mount no longer answers at once.");
}
