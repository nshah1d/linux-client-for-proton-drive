using System.Net.Sockets;
using System.Text;

namespace DriveLinux.Service;

/// <summary>
/// Tells systemd how the service stands, through the datagram socket systemd names in NOTIFY_SOCKET; outside systemd, or
/// under a unit that does not ask, nothing is sent. A unit of type notify counts the service started only once it has
/// said it is ready, so a service that cannot open its state or its socket is reported as failing to start.
/// </summary>
internal static class SystemdNotify
{
    public static void Send(string state)
    {
        var path = Environment.GetEnvironmentVariable("NOTIFY_SOCKET");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        // A leading '@' names a socket in the abstract namespace, whose address begins with a NUL byte.
        var address = path[0] == '@' ? "\0" + path[1..] : path;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(address));
            socket.Send(Encoding.UTF8.GetBytes(state));
        }
        catch (SocketException exception)
        {
            Console.Error.WriteLine($"systemd was not told {state}: {exception.Message}");
        }
    }
}
