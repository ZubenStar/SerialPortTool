using System.IO.Ports;
using SerialPortTool.Helpers;
using Xunit;

namespace SerialPortTool.Tests;

/// <summary>
/// Which serial driver errors must not trigger the auto-reconnect.
/// </summary>
/// <remarks>
/// Reconnecting on a line-level receive error discards the driver buffer and leaves the port unread
/// for the reconnect delay, so an Overrun that cost one byte turned into seconds of missing log in
/// the UI. Every enum member is asserted so a future addition cannot silently default into the
/// reconnect bucket.
/// </remarks>
public sealed class SerialErrorPolicyTests
{
    [Theory]
    [InlineData(SerialError.Frame)]
    [InlineData(SerialError.Overrun)]
    [InlineData(SerialError.RXOver)]
    [InlineData(SerialError.RXParity)]
    public void IsRecoverable_TrueForLineLevelReceiveErrors(SerialError error)
    {
        Assert.True(SerialErrorPolicy.IsRecoverable(error));
    }

    [Fact]
    public void IsRecoverable_FalseForTransmitBufferFull()
    {
        Assert.False(SerialErrorPolicy.IsRecoverable(SerialError.TXFull));
    }

    [Fact]
    public void IsRecoverable_CoversEveryMember()
    {
        // Guards against a new SerialError value being added without a deliberate decision.
        foreach (SerialError error in System.Enum.GetValues<SerialError>())
        {
            var result = SerialErrorPolicy.IsRecoverable(error);
            Assert.True(result || error == SerialError.TXFull,
                $"SerialError.{error} has no deliberate policy");
        }
    }
}
