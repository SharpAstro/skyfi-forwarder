using System.Text;

namespace SkyFi.Forwarder.Tests;

public sealed class MotorProtocolTests
{
    [Theory]
    [InlineData(":e1\r", ":e1\r")]
    [InlineData(":G230\r", ":G230\r")]
    [InlineData(":H2098A01\r", ":H2098A01\r")]
    [InlineData(":F3\r", ":F3\r")]
    // A mount's own WiFi takes a line feed after the frame, and nothing else.
    [InlineData(":e1\r\n", ":e1\r")]
    public void ADatagramWithOneCommandIsForwarded(string datagram, string expected)
    {
        MotorProtocol.TryGetCommand(Encoding.Latin1.GetBytes(datagram), out var command).ShouldBeTrue();
        Encoding.Latin1.GetString(command.Span).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r")]
    [InlineData(":\r")]
    [InlineData(":e\r")]
    [InlineData(":e1")]
    [InlineData("e1\r")]
    [InlineData("\0:e1\r")]
    [InlineData(":e1\r\0\0")]
    [InlineData(":e1\r:e2\r")]
    [InlineData(":K1:K2\r")]
    [InlineData(":e1 \r")]
    [InlineData("=0328A5\r")]
    [InlineData("AT+CWMODE_CUR?\r\n")]
    public void AnythingElseIsRefused(string datagram)
        => MotorProtocol.TryGetCommand(Encoding.Latin1.GetBytes(datagram), out _).ShouldBeFalse();

    [Fact]
    public void ACommandLongerThanAnyThereIsIsRefused()
        => MotorProtocol.TryGetCommand(Encoding.Latin1.GetBytes(":e1" + new string('0', 100) + "\r"), out _).ShouldBeFalse();

    [Theory]
    [InlineData("=0328A5", "=0328A5\r")]
    [InlineData("=", "=\r")]
    [InlineData("!2", "!2\r")]
    [InlineData("\0\u00ff=100", "=100\r")]
    public void AReplyIsFoundInItsLine(string line, string expected)
    {
        MotorProtocol.TryGetReply(Encoding.Latin1.GetBytes(line), out var reply).ShouldBeTrue();
        Encoding.Latin1.GetString(reply).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData(":e1")]
    [InlineData("0328A5")]
    public void ALineWithoutAReplyHasNone(string line)
        => MotorProtocol.TryGetReply(Encoding.Latin1.GetBytes(line), out _).ShouldBeFalse();

    [Fact]
    public void AnAzGtiSaysItsFirmwareAndMountCode()
    {
        MotorProtocol.TryGetFirmware("=0328A5\r"u8, out var firmware).ShouldBeTrue();
        firmware.ShouldBe(new MountFirmware(3, 40, 0xA5));
        firmware.ToString().ShouldBe("firmware 3.40, mount code 0xA5");
    }

    [Theory]
    [InlineData("=\r")]
    [InlineData("!0\r")]
    [InlineData("=0328A\r")]
    [InlineData("=0328A5FF\r")]
    [InlineData("=03ZZA5\r")]
    public void AnotherDevicesAnswerIsNoFirmware(string reply)
        => MotorProtocol.TryGetFirmware(Encoding.Latin1.GetBytes(reply), out _).ShouldBeFalse();

    [Fact]
    public void WhatAStrangerSentCannotGarbleTheLog()
        => MotorProtocol.Display("\u001b[2J:e1\r\n"u8).ShouldBe("\\x1B[2J:e1\\r\\n");

    [Fact]
    public void ALongDatagramIsShownShortenedWithItsLength()
        => MotorProtocol.Display(new byte[1000]).ShouldEndWith("... (1000 bytes)");
}
