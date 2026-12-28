using System.IO.Ports;

namespace SerialPortTool.Helpers;

/// <summary>
/// Decides which serial driver errors call for a reconnect.
/// </summary>
/// <remarks>
/// <para>
/// Frame / Overrun / RXOver / RXParity describe bytes the driver lost on an otherwise live port:
/// the stream continues after the bad byte, the port stays open and subsequent data keeps arriving.
/// Closing and reopening the port for them only throws away whatever is still buffered, spends the
/// reconnect delay (3 s by default plus the 500 ms close/reopen pause) with nothing being read, and
/// logs a misleading "reconnected" event for a port that never disconnected.
/// </para>
/// <para>
/// Reconnect stays for the errors that mean the port or device is gone — read/write exceptions and
/// device removal, which reach <see cref="SerialPortService.OnPortError"/> without going through
/// this policy.
/// </para>
/// </remarks>
public static class SerialErrorPolicy
{
    public static bool IsRecoverable(SerialError error) => error switch
    {
        SerialError.Frame or SerialError.Overrun or SerialError.RXOver or SerialError.RXParity => true,
        _ => false
    };
}
