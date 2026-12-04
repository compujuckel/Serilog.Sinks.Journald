using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Serilog.Sinks.Journald.LibC;

namespace Serilog.Sinks.Journald.Tests;

/// <summary>
/// Receives a datagram together with a file descriptor passed via SCM_RIGHTS, the way journald does.
/// </summary>
internal static unsafe class FileDescriptorReceiver
{
    public static (byte[] Data, SafeFileHandle? FileDescriptor) Receive(Socket socket)
    {
        if (!socket.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead))
        {
            throw new TimeoutException("No datagram received.");
        }

        var data = new byte[256 * 1024];
        Span<byte> control = stackalloc byte[64];

        nint received;
        nuint controlLength;
        fixed (byte* dataPointer = data)
        fixed (byte* controlPointer = control)
        {
            var iov = new iovec { iov_base = dataPointer, iov_len = (nuint)data.Length };
            var msg = new msghdr
            {
                msg_iov = &iov,
                msg_iovlen = 1,
                msg_control = controlPointer,
                msg_controllen = (nuint)control.Length,
            };

            received = recvmsg(socket.SafeHandle, &msg, MSG_CMSG_CLOEXEC);
            if (received < 0)
            {
                throw new InvalidOperationException($"recvmsg failed with errno {Marshal.GetLastPInvokeError()}.");
            }

            controlLength = msg.msg_controllen;
        }

        SafeFileHandle? fileDescriptor = null;
        if (controlLength >= (nuint)CMSG_LEN(sizeof(int)))
        {
            var cmsg = Unsafe.ReadUnaligned<cmsghdr>(ref control[0]);
            if (cmsg.cmsg_level == SOL_SOCKET && cmsg.cmsg_type == SCM_RIGHTS)
            {
                fileDescriptor = new SafeFileHandle(Unsafe.ReadUnaligned<int>(ref control[CMSG_LEN(0)]), ownsHandle: true);
            }
        }

        return (data.AsSpan(0, (int)received).ToArray(), fileDescriptor);
    }

    public static int GetSeals(SafeFileHandle fileDescriptor)
    {
        return fcntl(fileDescriptor, F_GET_SEALS, 0);
    }

    public static byte[] ReadAll(SafeFileHandle fileDescriptor)
    {
        var bytes = new byte[RandomAccess.GetLength(fileDescriptor)];
        var read = RandomAccess.Read(fileDescriptor, bytes, 0);
        Assert.Equal(bytes.Length, read);
        return bytes;
    }
}
