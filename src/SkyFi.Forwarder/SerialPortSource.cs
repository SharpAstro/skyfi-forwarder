using SharpAstro.Serial;

namespace SkyFi.Forwarder;

/// <summary>The serial ports of this computer. A seam: a unit test has none.</summary>
internal interface ISerialPortSource
{
    IReadOnlyList<SerialPortInfo> Enumerate();

    /// <exception cref="SerialException">The port did not open.</exception>
    ValueTask<ISerialPort> OpenAsync(string portName, int baudRate, CancellationToken cancellationToken);
}

internal sealed class SystemSerialPorts : ISerialPortSource
{
    public IReadOnlyList<SerialPortInfo> Enumerate() => SerialPorts.Enumerate();

    public ValueTask<ISerialPort> OpenAsync(string portName, int baudRate, CancellationToken cancellationToken)
        => SerialPorts.OpenAsync(portName, new SerialSettings(baudRate), cancellationToken);
}
