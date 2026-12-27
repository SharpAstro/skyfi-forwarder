using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SkyFi.Forwarder;

// The token fires on Ctrl+C and on SIGTERM, which is how a service manager stops a program.
return await CommandLine.Create(RunAsync).Parse(args).InvokeAsync();

static async Task<int> RunAsync(ForwarderOptions options, CancellationToken cancellationToken)
{
    using var logging = LoggerFactory.Create(builder => builder
        .SetMinimumLevel(options.Verbose ? LogLevel.Debug : LogLevel.Information)
        .AddSimpleConsole(static console =>
        {
            console.SingleLine = true;
            console.TimestampFormat = "HH:mm:ss.fff ";
        }));
    var logger = logging.CreateLogger("skyfi-forwarder");

    try
    {
        using var socket = new UdpDatagramSocket(options.Listen);
        logger.LogInformation("Listening for mount commands on UDP {Address}", options.Listen);

        var connector = new MountConnector(options, new SystemSerialPorts(), TimeProvider.System, logger);
        await new Forwarder(socket, connector, options, TimeProvider.System, logger).RunAsync(cancellationToken);
        return 0;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        logger.LogInformation("Stopped");
        return 0;
    }
    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
    {
        logger.LogCritical("Another program is listening on UDP {Address} already, perhaps another forwarder", options.Listen);
        return 1;
    }
    catch (Exception ex)
    {
        logger.LogCritical(ex, "The forwarder stopped");
        return 1;
    }
}
