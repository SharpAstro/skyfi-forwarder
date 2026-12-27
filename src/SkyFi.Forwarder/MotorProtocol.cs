using System.Buffers;
using System.Globalization;
using System.Text;

namespace SkyFi.Forwarder;

/// <summary>What a mount says it is, from its answer to <c>:e1</c>.</summary>
internal readonly record struct MountFirmware(byte Major, byte Minor, byte MountCode)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"firmware {Major}.{Minor:D2}, mount code 0x{MountCode:X2}");
}

/// <summary>
/// As much of the Sky-Watcher motor controller protocol as a forwarder needs: where a frame starts and ends. What the
/// frames mean is between the client and the mount.
/// </summary>
/// <remarks>
/// A command is <c>:</c>, a command letter, an axis, hex data and a carriage return; a reply starts with <c>=</c>, or
/// with <c>!</c> for an error. Over WiFi each travels in a datagram of its own.
/// (https://inter-static.skywatcher.com/downloads/skywatcher_motor_controller_command_set.pdf, sections 4 and 6.)
/// </remarks>
internal static class MotorProtocol
{
    /// <summary>The port a SynScan WiFi adapter listens on, and every client sends to.</summary>
    public const int UdpPort = 11880;

    /// <summary>Longer than any frame there is: the longest documented command is 10 bytes.</summary>
    public const int MaxFrameLength = 64;

    /// <summary>The rates a mount talks at: 9600 on its serial connector, 115200 on a built-in USB port.</summary>
    public static readonly int[] BaudRates = [9600, 115200];

    /// <summary>Asks for the firmware version. It moves nothing, and every mount answers it, initialised or not.</summary>
    public static readonly ReadOnlyMemory<byte> FirmwareQuery = ":e1\r"u8.ToArray();

    public static readonly ReadOnlyMemory<byte> Terminator = "\r"u8.ToArray();

    /// <summary>
    /// The answer to <see cref="IsWifiModeQuery"/>, one datagram each: mode 1, a station on somebody else's network,
    /// which is what this program is.
    /// </summary>
    public static readonly ReadOnlyMemory<byte>[] WifiModeAnswer = ["+CWMODE_CUR:1"u8.ToArray(), "OK"u8.ToArray()];

    private static readonly SearchValues<byte> Alphanumeric =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    /// <summary>
    /// The one command a datagram holds. Anything else is refused, as a mount's own WiFi does: the port is open to the
    /// whole network, and what passes here moves a telescope. A line feed after the carriage return is tolerated, as
    /// there, and not passed on.
    /// </summary>
    public static bool TryGetCommand(ReadOnlyMemory<byte> datagram, out ReadOnlyMemory<byte> command)
    {
        command = default;
        var bytes = datagram.Span;
        var end = bytes.IndexOf((byte)'\r');
        if (end is < 3 or >= MaxFrameLength
            || bytes[0] != ':'
            || bytes[1..end].ContainsAnyExcept(Alphanumeric)
            || bytes[(end + 1)..] is not ([] or [(byte)'\n']))
        {
            return false;
        }

        command = datagram[..(end + 1)];
        return true;
    }

    /// <summary>
    /// The reply in a line read from the mount (without its carriage return), complete with the carriage return. False for
    /// a line that holds none: on a cable that joins the mount's TX and RX, the command comes back first.
    /// </summary>
    public static bool TryGetReply(ReadOnlySpan<byte> line, out byte[] reply)
    {
        var start = line.IndexOfAny((byte)'=', (byte)'!');
        reply = start < 0 ? [] : [.. line[start..], (byte)'\r'];
        return start >= 0;
    }

    /// <summary>Reads the answer to <see cref="FirmwareQuery"/>: <c>=</c> and three bytes in hex, major, minor and mount code.</summary>
    public static bool TryGetFirmware(ReadOnlySpan<byte> reply, out MountFirmware firmware)
    {
        firmware = default;
        Span<byte> version = stackalloc byte[3];
        if (reply is not [(byte)'=', _, _, _, _, _, _, (byte)'\r']
            || Convert.FromHexString(reply[1..7], version, out _, out _) != OperationStatus.Done)
        {
            return false;
        }

        firmware = new MountFirmware(version[0], version[1], version[2]);
        return true;
    }

    /// <summary>
    /// Whether this is the SynScan app asking the WiFi adapter, not the mount, for its mode. The app asks several times
    /// before it goes on without an answer.
    /// </summary>
    public static bool IsWifiModeQuery(ReadOnlySpan<byte> datagram) => datagram.StartsWith("AT+CWMODE_CUR?"u8);

    /// <summary>Bytes as they can be printed, whoever sent them.</summary>
    public static string Display(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder();
        foreach (var b in bytes[..Math.Min(bytes.Length, MaxFrameLength)])
        {
            _ = b switch
            {
                (byte)'\r' => text.Append("\\r"),
                (byte)'\n' => text.Append("\\n"),
                >= 0x20 and < 0x7F => text.Append((char)b),
                _ => text.Append(CultureInfo.InvariantCulture, $"\\x{b:X2}"),
            };
        }

        if (bytes.Length > MaxFrameLength)
        {
            text.Append(CultureInfo.InvariantCulture, $"... ({bytes.Length} bytes)");
        }

        return text.ToString();
    }
}
