using System.Runtime.InteropServices;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The names of the operating system's users, as the C library resolves them (getpwuid_r): local accounts, and
/// those of a directory service the system uses. For peer logins on Linux, whose kernel tells a Unix socket's
/// server the connecting process's user id.
/// </summary>
static unsafe partial class UnixUsers
{
  const int RangeError = 34;

  // Larger than struct passwd of the C libraries (glibc, musl), whose first member is the name: only that is read.
  const int PasswdBytes = 256;

  [LibraryImport("libc", EntryPoint = "getpwuid_r")]
  private static partial int GetPasswordEntry(uint uid, byte* passwd, byte* buffer, nuint length, byte** result);

  /// <summary>The name of the user with an id; null when the system has none, or cannot tell.</summary>
  public static string NameOf(uint uid)
  {
    var passwd = stackalloc byte[PasswdBytes];
    // The strings of the entry go into the buffer; one too small for them gets a larger one.
    for (var length = 1024; length <= 1 << 20; length *= 4)
    {
      var buffer = new byte[length];
      fixed (byte* strings = buffer)
      {
        byte* result;
        var error = GetPasswordEntry(uid, passwd, strings, (nuint)length, &result);
        if (error == 0)
          return result == null ? null : Marshal.PtrToStringUTF8((nint)(*(byte**)passwd));
        if (error != RangeError)
          return null;
      }
    }
    return null;
  }
}
