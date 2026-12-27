using System.CommandLine;
using System.Net;

namespace SkyFi.Forwarder.Tests;

public sealed class CommandLineTests
{
    private static async Task<ForwarderOptions?> ParseAsync(params string[] args)
    {
        ForwarderOptions? parsed = null;
        var root = CommandLine.Create((options, _) =>
        {
            parsed = options;
            return Task.FromResult(0);
        });
        await root.Parse(args).InvokeAsync(
            new InvocationConfiguration { Output = TextWriter.Null, Error = TextWriter.Null }, TestContext.Current.CancellationToken);
        return parsed;
    }

    [Fact]
    public async Task WithoutArgumentsTheMountIsLookedFor()
    {
        var options = (await ParseAsync()).ShouldNotBeNull();
        options.Port.ShouldBeNull();
        options.BaudRate.ShouldBeNull();
        options.Listen.ShouldBe(new IPEndPoint(IPAddress.Any, 11880));
        options.ReplyTimeout.ShouldBe(TimeSpan.FromMilliseconds(400));
        options.Verbose.ShouldBeFalse();
    }

    [Fact]
    public async Task ThePortAndTheRateArePositionalAsInVersion1()
    {
        var options = (await ParseAsync("/dev/ttyUSB1", "115200")).ShouldNotBeNull();
        options.Port.ShouldBe("/dev/ttyUSB1");
        options.BaudRate.ShouldBe(115200);
    }

    [Fact]
    public async Task EverythingElseIsAnOption()
    {
        var options = (await ParseAsync("COM3", "--listen", "192.168.1.5:12000", "--timeout", "250", "-v")).ShouldNotBeNull();
        options.Port.ShouldBe("COM3");
        options.Listen.ShouldBe(new IPEndPoint(IPAddress.Parse("192.168.1.5"), 12000));
        options.ReplyTimeout.ShouldBe(TimeSpan.FromMilliseconds(250));
        options.Verbose.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAddressAloneKeepsThePortEveryClientSendsTo()
        => (await ParseAsync("--listen", "127.0.0.1")).ShouldNotBeNull().Listen.ShouldBe(new IPEndPoint(IPAddress.Loopback, 11880));

    /// <summary>Version 1 took a rate it could not read for 9600, and then nothing answered.</summary>
    [Theory]
    [InlineData("COM3", "115,200")]
    [InlineData("COM3", "0")]
    [InlineData("COM3", "9600", "--timeout", "-5")]
    [InlineData("COM3", "9600", "--listen", "localhost")]
    [InlineData("COM3", "9600", "extra")]
    public async Task WhatCannotBeReadIsAnErrorAndNotADefault(params string[] args)
        => (await ParseAsync(args)).ShouldBeNull();
}
