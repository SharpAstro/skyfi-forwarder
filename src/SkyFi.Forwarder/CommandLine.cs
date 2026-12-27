using System.CommandLine;
using System.Net;

namespace SkyFi.Forwarder;

/// <summary>The arguments. The first two are positional, as they have been since 1.0.</summary>
internal static class CommandLine
{
    public static RootCommand Create(Func<ForwarderOptions, CancellationToken, Task<int>> run)
    {
        var port = new Argument<string?>("port")
        {
            Description = "The serial port the mount is on, such as COM3 or /dev/ttyUSB0. Left out, every port is asked for a mount.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var baud = new Argument<int?>("baud")
        {
            Description = "The rate the mount talks at: 9600 on its serial connector, 115200 on a built-in USB port. Left out, both are tried.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        baud.Validators.Add(static result =>
        {
            if (result.Tokens is [var token] && !(int.TryParse(token.Value, out var rate) && rate > 0))
            {
                result.AddError($"'{token.Value}' is not a baud rate.");
            }
        });
        var listen = new Option<IPEndPoint>("--listen")
        {
            Description = "The address to listen on, with or without a port. Naming one address limits who can reach the mount; "
                + "on Linux and macOS it also stops clients from finding it by themselves.",
            HelpName = "address[:port]",
            DefaultValueFactory = static _ => new IPEndPoint(IPAddress.Any, MotorProtocol.UdpPort),
            CustomParser = static result =>
            {
                var text = result.Tokens[0].Value;
                if (!IPEndPoint.TryParse(text, out var endpoint))
                {
                    result.AddError($"'{text}' is not an IP address, or an IP address and a port.");
                    return null;
                }

                return endpoint.Port == 0 ? new IPEndPoint(endpoint.Address, MotorProtocol.UdpPort) : endpoint;
            },
        };
        var timeout = new Option<int>("--timeout")
        {
            Description = "How many milliseconds the mount may take to answer a command.",
            HelpName = "ms",
            DefaultValueFactory = static _ => (int)ForwarderOptions.DefaultReplyTimeout.TotalMilliseconds,
        };
        timeout.Validators.Add(static result =>
        {
            if (result.Tokens is [var token] && !(int.TryParse(token.Value, out var ms) && ms > 0))
            {
                result.AddError($"'{token.Value}' is not a time in milliseconds.");
            }
        });
        var verbose = new Option<bool>("--verbose", "-v")
        {
            Description = "Show every command and reply.",
        };

        var root = new RootCommand("Makes a Sky-Watcher mount on a serial cable reachable over the network, as a SynScan WiFi adapter does.")
        {
            port, baud, listen, timeout, verbose,
        };
        root.SetAction((parsed, cancellationToken) => run(
            new ForwarderOptions
            {
                Port = parsed.GetValue(port),
                BaudRate = parsed.GetValue(baud),
                Listen = parsed.GetRequiredValue(listen),
                ReplyTimeout = TimeSpan.FromMilliseconds(parsed.GetValue(timeout)),
                Verbose = parsed.GetValue(verbose),
            },
            cancellationToken));
        return root;
    }
}
