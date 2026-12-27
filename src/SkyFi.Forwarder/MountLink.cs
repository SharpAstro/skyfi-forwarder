using Microsoft.Extensions.Logging;
using SharpAstro.Serial;

namespace SkyFi.Forwarder;

/// <summary>One open serial port with a mount at the far end: one command out, one reply back.</summary>
internal sealed class MountLink(ISerialPort port, TimeProvider time, ILogger logger) : IAsyncDisposable
{
    public string PortName => port.PortName;

    public int BaudRate => port.Settings.BaudRate;

    /// <summary>Sends a command and waits for its reply.</summary>
    /// <returns>The reply as the client gets it, or null when none came in time.</returns>
    /// <exception cref="SerialException">The port is at fault, not the mount: it has to be opened again.</exception>
    public async ValueTask<byte[]?> ExchangeAsync(ReadOnlyMemory<byte> command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var line = new byte[MotorProtocol.MaxFrameLength];

        // What is here now answers an earlier command, one given up on. Passed on, it would be taken for this one's reply,
        // and every reply after it for the next one's.
        var late = port.DiscardInput(line);
        if (late > 0)
        {
            logger.LogDebug("Dropped {Bytes}: it came too late", MotorProtocol.Display(line.AsSpan(0, late)));
        }

        await port.WriteAsync(command, cancellationToken);

        var written = time.GetTimestamp();
        while (true)
        {
            var left = timeout - time.GetElapsedTime(written);
            if (left <= TimeSpan.Zero)
            {
                return null;
            }

            int length;
            try
            {
                length = await port.ReadTerminatedAsync(line, MotorProtocol.Terminator, left, cancellationToken);
            }
            catch (SerialTimeoutException)
            {
                return null;
            }
            catch (SerialFramingException ex)
            {
                // Noise: no reply is that long. The real one may still follow.
                logger.LogDebug("Dropped {Bytes}: no reply is that long", MotorProtocol.Display(ex.Received.Span));
                continue;
            }

            if (MotorProtocol.TryGetReply(line.AsSpan(0, length), out var reply))
            {
                return reply;
            }

            logger.LogDebug("Skipped {Bytes}: not a reply", MotorProtocol.Display(line.AsSpan(0, length)));
        }
    }

    public ValueTask DisposeAsync() => port.DisposeAsync();
}
