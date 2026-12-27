using System.Net;

namespace SkyFi.Forwarder;

/// <summary>What the user asked for.</summary>
internal sealed record ForwarderOptions
{
    /// <summary>
    /// A mount answers within some 20 ms, and INDI gives one on a cable 200 ms. This has to be less than a client waits before it sends a command again, 500 ms with TianWen: a repeat
    /// that comes while the first is still waited for is dropped (<see cref="Forwarder"/>), and a stop that got lost on the cable would wait for the repeat after that.
    /// </summary>
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromMilliseconds(400);

    /// <summary>The serial port the mount is on; null to look for the mount on every port.</summary>
    public string? Port { get; init; }

    /// <summary>The rate the mount talks at; null to try each of <see cref="MotorProtocol.BaudRates"/>.</summary>
    public int? BaudRate { get; init; }

    public IPEndPoint Listen { get; init; } = new(IPAddress.Any, MotorProtocol.UdpPort);

    /// <summary>How long the mount may take to answer one command.</summary>
    public TimeSpan ReplyTimeout { get; init; } = DefaultReplyTimeout;

    public bool Verbose { get; init; }
}
