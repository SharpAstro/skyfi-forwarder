using System.Text;
using System.Threading.Channels;
using SharpAstro.Serial;

namespace SkyFi.Forwarder.Tests;

/// <summary>What is at the far end of a cable.</summary>
internal sealed class FakeDevice(SerialPortInfo port, int baudRate)
{
    private readonly Channel<string> _received = Channel.CreateUnbounded<string>();

    public SerialPortInfo Port { get; } = port;

    public int BaudRate { get; } = baudRate;

    /// <summary>The bytes that answer a command, or null for none. An EQ6-R on firmware 4.39 unless a test says otherwise.</summary>
    public Func<string, string?> Answer { get; set; } = static command => command switch
    {
        ":e1\r" => "=042723\r",
        _ => "=\r",
    };

    public bool Busy { get; set; }

    /// <summary>The wire as it is now, once the port has been opened: what is written here the forwarder reads.</summary>
    public ISerialPort? Wire { get; set; }

    /// <summary>The next command that reached the device.</summary>
    public ValueTask<string> NextCommandAsync() => _received.Reader.ReadAsync(TestContext.Current.CancellationToken);

    public bool HasCommand => _received.Reader.TryPeek(out _);

    public ValueTask SayAsync(string text)
        => (Wire ?? throw new InvalidOperationException("The port is not open yet.")).WriteAsync(Encoding.Latin1.GetBytes(text));

    public async Task RunAsync(ISerialPort wire, bool rateMatches, CancellationToken cancellationToken)
    {
        var line = new byte[256];
        while (true)
        {
            var length = await wire.ReadTerminatedAsync(line, "\r"u8.ToArray(), Timeout.InfiniteTimeSpan, cancellationToken);
            var command = Encoding.Latin1.GetString(line, 0, length) + "\r";
            if (!rateMatches)
            {
                continue;
            }

            _received.Writer.TryWrite(command);
            if (Answer(command) is { } answer)
            {
                await wire.WriteAsync(Encoding.Latin1.GetBytes(answer), cancellationToken);
            }
        }
    }
}

/// <summary>The serial ports of a computer that has none: each opens onto a <see cref="FakeDevice"/>.</summary>
internal sealed class FakePorts(TimeProvider time) : ISerialPortSource
{
    private readonly Lock _gate = new();
    private readonly List<FakeDevice> _plugged = [];
    private readonly Dictionary<string, CancellationTokenSource> _cables = [];
    private readonly List<(string Port, int BaudRate)> _opened = [];

    /// <summary>Every open there was, in order.</summary>
    public IReadOnlyList<(string Port, int BaudRate)> Opened
    {
        get
        {
            lock (_gate)
            {
                return [.. _opened];
            }
        }
    }

    public FakeDevice Plug(string portName, int baudRate = 9600)
        => Plug(new FakeDevice(new SerialPortInfo(portName) { VendorId = 0x0403, ProductId = 0x6001, SerialNumber = portName }, baudRate));

    public FakeDevice Plug(FakeDevice device)
    {
        lock (_gate)
        {
            _plugged.Add(device);
            _cables[device.Port.PortName] = new CancellationTokenSource();
        }

        return device;
    }

    public void Unplug(FakeDevice device)
    {
        CancellationTokenSource cable;
        lock (_gate)
        {
            _plugged.Remove(device);
            cable = _cables[device.Port.PortName];
        }

        cable.Cancel();
    }

    public IReadOnlyList<SerialPortInfo> Enumerate()
    {
        lock (_gate)
        {
            return [.. _plugged.Select(device => device.Port)];
        }
    }

    public ValueTask<ISerialPort> OpenAsync(string portName, int baudRate, CancellationToken cancellationToken)
    {
        FakeDevice? device;
        CancellationToken unplugged;
        lock (_gate)
        {
            _opened.Add((portName, baudRate));
            device = _plugged.Find(plugged => plugged.Port.PortName == portName);
            if (device is null)
            {
                throw new SerialPortNotFoundException(portName);
            }

            if (device.Busy)
            {
                throw new SerialPortBusyException(portName);
            }

            unplugged = _cables[portName].Token;
        }

        var (near, far) = SerialLoopback.CreatePair(new SerialSettings(baudRate), time);
        var port = new FakePort(near, portName, unplugged);
        device.Wire = far;
        _ = device.RunAsync(far, baudRate == device.BaudRate, port.Closed);
        return ValueTask.FromResult<ISerialPort>(port);
    }

    /// <summary>One end of a loopback cable that can be pulled out.</summary>
    private sealed class FakePort(ISerialPort wire, string portName, CancellationToken unplugged) : ISerialPort
    {
        private readonly CancellationTokenSource _closed = new();

        public CancellationToken Closed => _closed.Token;

        public string PortName => portName;

        public SerialSettings Settings => wire.Settings;

        public bool IsOpen => wire.IsOpen;

        public DateTimeOffset OpenedAt => wire.OpenedAt;

        public bool Dtr { get; set; }

        public bool Rts { get; set; }

        public bool HasAbandonedIo => wire.HasAbandonedIo;

        public async ValueTask<int> ReadTerminatedAsync(Memory<byte> buffer, ReadOnlyMemory<byte> terminators, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ThrowIfUnplugged();
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, unplugged);
            try
            {
                return await wire.ReadTerminatedAsync(buffer, terminators, timeout, either.Token);
            }
            catch (OperationCanceledException) when (unplugged.IsCancellationRequested)
            {
                throw new SerialPortRemovedException(portName);
            }
        }

        public ValueTask ReadExactlyAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            ThrowIfUnplugged();
            return wire.WriteAsync(data, cancellationToken);
        }

        public int DiscardInput(Span<byte> drained)
        {
            ThrowIfUnplugged();
            return wire.DiscardInput(drained);
        }

        public async ValueTask<bool> CloseAsync()
        {
            await _closed.CancelAsync();
            return await wire.CloseAsync();
        }

        public async ValueTask DisposeAsync() => await CloseAsync();

        private void ThrowIfUnplugged()
        {
            if (unplugged.IsCancellationRequested)
            {
                throw new SerialPortRemovedException(portName);
            }
        }
    }
}
