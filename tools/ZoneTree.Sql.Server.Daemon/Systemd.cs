using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// What systemd asks of a service, without a library: readiness notification (<c>NOTIFY_SOCKET</c>, sd_notify) and
/// socket activation (<c>LISTEN_FDS</c>, sd_listen_fds). Outside systemd both do nothing.
/// </summary>
static class Systemd
{
  /// <summary>The first descriptor systemd passes (SD_LISTEN_FDS_START).</summary>
  const int FirstListenDescriptor = 3;

  /// <summary>Tells the service manager a state, such as <c>READY=1</c>, when <c>NOTIFY_SOCKET</c> names one.</summary>
  public static bool Notify(string state) => OperatingSystem.IsLinux() && Notify(Environment.GetEnvironmentVariable("NOTIFY_SOCKET"), state);

  /// <summary>
  /// Sends a state as one datagram on the Unix socket at <paramref name="socket"/>: a path, or an abstract name
  /// written with a leading '@'.
  /// </summary>
  public static bool Notify(string socket, string state)
  {
    if (string.IsNullOrEmpty(socket) || socket[0] is not ('/' or '@'))
      return false;
    // An abstract name starts with a NUL byte; '@' stands for it in the variable.
    var path = socket[0] == '@' ? "\0" + socket[1..] : socket;
    try
    {
      using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
      notify.SendTo(Encoding.UTF8.GetBytes(state), new UnixDomainSocketEndPoint(path));
      return true;
    }
    catch (SocketException e)
    {
      Log.Warn($"cannot notify the service manager socket={socket}: {e.Message}");
      return false;
    }
  }

  /// <summary>
  /// The listening sockets systemd passed this process (socket activation): <c>LISTEN_FDS</c> descriptors from 3
  /// on, when <c>LISTEN_PID</c> is this process. The variables are cleared, as sd_listen_fds does, so a child
  /// process would not take the sockets for its own.
  /// </summary>
  public static List<Socket> ListenSockets(Func<string, string> environment)
  {
    if (!OperatingSystem.IsLinux())
      return [];
    var count = environment("LISTEN_FDS");
    if (count == null)
      return [];
    var pid = environment("LISTEN_PID");
    if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || owner != Environment.ProcessId)
      return [];
    if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var descriptors) || descriptors < 1)
      return [];
    Environment.SetEnvironmentVariable("LISTEN_PID", null);
    Environment.SetEnvironmentVariable("LISTEN_FDS", null);
    Environment.SetEnvironmentVariable("LISTEN_FDNAMES", null);
    var sockets = new List<Socket>(descriptors);
    for (var i = 0; i < descriptors; ++i)
      sockets.Add(new Socket(new SafeSocketHandle(FirstListenDescriptor + i, ownsHandle: true)));
    return sockets;
  }
}
