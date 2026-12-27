using Microsoft.Extensions.Logging;
using SharpAstro.Serial;

namespace SkyFi.Forwarder;

/// <summary>
/// Opens the port the mount is on, for as long as it takes. What the user left out, the port or the rate, is found by
/// asking for the mount's firmware; when both are given the port is opened as told and nothing is asked.
/// </summary>
internal sealed class MountConnector(ForwarderOptions options, ISerialPortSource ports, TimeProvider time, ILogger logger)
{
    /// <summary>How long a port may take to answer as a mount. A mount answers in tens of milliseconds.</summary>
    internal static readonly TimeSpan IdentifyTimeout = TimeSpan.FromMilliseconds(500);

    internal static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);

    private const int IdentifyAttempts = 2;

    // Looking through every port opens those of other devices too, and opening resets some boards. So that is not done
    // every few seconds while the mount is off.
    private readonly TimeSpan _maxRetryDelay = options.Port is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5);

    private string? _lastPortIdentity;
    private int? _lastBaudRate;
    private MountFirmware? _mount;

    /// <summary>Tries until there is a mount. Only the token ends it otherwise.</summary>
    public async Task<MountLink> ConnectAsync(CancellationToken cancellationToken)
    {
        var delay = FirstRetryDelay;
        string? reported = null;
        while (true)
        {
            var problems = new List<string>();
            if (await TryConnectAsync(problems, cancellationToken) is { } mount)
            {
                return mount;
            }

            // Said once, and again when it is something else: this can go on all day.
            var problem = string.Join(" ", problems.Distinct());
            logger.Log(problem == reported ? LogLevel.Debug : LogLevel.Warning, "No mount yet, still trying. {Problem}", problem);
            reported = problem;

            await Task.Delay(delay, time, cancellationToken);
            delay = delay * 2 < _maxRetryDelay ? delay * 2 : _maxRetryDelay;
        }
    }

    private async Task<MountLink?> TryConnectAsync(List<string> problems, CancellationToken cancellationToken)
    {
        var candidates = Candidates();
        if (candidates.Count == 0)
        {
            problems.Add("There is no serial port a mount could be on: is the cable plugged in?");
        }

        foreach (var candidate in candidates)
        {
            int[] baudRates = options.BaudRate is { } given
                ? [given]
                : [.. MotorProtocol.BaudRates.OrderByDescending(rate => rate == _lastBaudRate)];
            foreach (var baudRate in baudRates)
            {
                ISerialPort port;
                try
                {
                    port = await ports.OpenAsync(candidate.PortName, baudRate, cancellationToken);
                }
                catch (SerialException ex)
                {
                    problems.Add(ex is SerialPortBusyException && OperatingSystem.IsLinux()
                        ? $"{ex.Message} Or this user may not open it (is it in the group dialout?)."
                        : ex.Message);
                    break; // It will not open at another rate either.
                }

                var mount = new MountLink(port, time, logger);
                var accepted = false;
                try
                {
                    accepted = await IsTheMountAsync(mount, problems, cancellationToken);
                }
                finally
                {
                    if (!accepted)
                    {
                        await mount.DisposeAsync();
                    }
                }

                if (accepted)
                {
                    _lastPortIdentity = candidate.IdentityKey;
                    _lastBaudRate = baudRate;
                    return mount;
                }
            }
        }

        return null;
    }

    /// <summary>The port the user named, or every port a mount may be on, the likeliest first.</summary>
    private IReadOnlyList<SerialPortInfo> Candidates()
        => options.Port is { } given
            ? [new SerialPortInfo(given)]
            : [.. ports.Enumerate()
                // Opening one dials the device at its far end, which can take many seconds.
                .Where(static port => port.Bluetooth is null)
                .OrderByDescending(port => port.IdentityKey == _lastPortIdentity)
                .ThenByDescending(static port => port.VendorId is not null)];

    private async ValueTask<bool> IsTheMountAsync(MountLink mount, List<string> problems, CancellationToken cancellationToken)
    {
        if (options is { Port: not null, BaudRate: not null })
        {
            return true;
        }

        try
        {
            for (var attempt = 0; attempt < IdentifyAttempts; attempt++)
            {
                if (await mount.ExchangeAsync(MotorProtocol.FirmwareQuery, IdentifyTimeout, cancellationToken) is not { } reply
                    || !MotorProtocol.TryGetFirmware(reply, out var firmware))
                {
                    continue;
                }

                // With two mounts on this computer, a client must not find itself moving the other one because the cable of
                // its own came loose.
                if (options.Port is null && _mount is { } known && known != firmware)
                {
                    problems.Add($"The mount on {mount.PortName} ({firmware}) is not the one from before ({known}). To use it, start again.");
                    return false;
                }

                _mount = firmware;
                logger.LogInformation("Found a mount on {Port} at {BaudRate} baud: {Firmware}", mount.PortName, mount.BaudRate, firmware);
                return true;
            }

            problems.Add($"Nothing on {mount.PortName} answers as a mount at {mount.BaudRate} baud: is it powered on?");
        }
        catch (SerialException ex)
        {
            problems.Add(ex.Message);
        }

        return false;
    }
}
