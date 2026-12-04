using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#pragma warning disable CS8981 // Native struct names are kept as in the C headers

namespace Serilog.Sinks.Journald;

/// <summary>
/// Native definitions from the C headers used by <see cref="MemfdSender"/> and the tests.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal static unsafe partial class LibC
{
    public const uint MFD_CLOEXEC = 0x0001;
    public const uint MFD_ALLOW_SEALING = 0x0002;

    public const int MSG_NOSIGNAL = 0x4000;
    public const int MSG_CMSG_CLOEXEC = 0x40000000;

    public const int F_LINUX_SPECIFIC_BASE = 1024;
    public const int F_ADD_SEALS = F_LINUX_SPECIFIC_BASE + 9;
    public const int F_GET_SEALS = F_LINUX_SPECIFIC_BASE + 10;
    public const int F_SEAL_SEAL = 0x0001;
    public const int F_SEAL_SHRINK = 0x0002;
    public const int F_SEAL_GROW = 0x0004;
    public const int F_SEAL_WRITE = 0x0008;

    public const int SOL_SOCKET = 1;
    public const int SCM_RIGHTS = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct msghdr
    {
        public void* msg_name;
        public uint msg_namelen;
        public void* msg_iov;
        public nuint msg_iovlen;
        public void* msg_control;
        public nuint msg_controllen;
        public int msg_flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct cmsghdr
    {
        public nuint cmsg_len;
        public int cmsg_level;
        public int cmsg_type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct iovec
    {
        public void* iov_base;
        public nuint iov_len;
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int memfd_create(string name, uint flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int fcntl(SafeFileHandle fd, int cmd, int arg);

    [LibraryImport("libc", SetLastError = true)]
    public static partial nint sendmsg(SafeSocketHandle sockfd, msghdr* msg, int flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial nint recvmsg(SafeSocketHandle sockfd, msghdr* msg, int flags);

    public static int CMSG_ALIGN(int length)
    {
        return (length + sizeof(nuint) - 1) & ~(sizeof(nuint) - 1);
    }

    public static int CMSG_LEN(int length)
    {
        return CMSG_ALIGN(sizeof(cmsghdr)) + length;
    }

    public static int CMSG_SPACE(int length)
    {
        return CMSG_ALIGN(sizeof(cmsghdr)) + CMSG_ALIGN(length);
    }
}
