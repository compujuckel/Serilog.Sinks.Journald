using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Serilog.Sinks.Journald.LibC;

namespace Serilog.Sinks.Journald;

/// <summary>
/// Sends journal payloads that are too large for a single datagram the same way <c>sd_journal_sendv</c> does:
/// the payload is written to a sealed memfd and the file descriptor is passed to journald in an empty datagram via <c>SCM_RIGHTS</c>.
/// </summary>
internal static unsafe class MemfdSender
{
    /// <summary>
    /// Sends <paramref name="payload"/> to the journal socket at <paramref name="address"/> through a sealed memfd.
    /// </summary>
    /// <exception cref="Win32Exception">Creating, sealing or sending the memfd failed.</exception>
    public static void Send(Socket socket, SocketAddress address, ReadOnlySpan<byte> payload)
    {
        using var memfd = CreateSealedMemfd(payload);
        SendFileDescriptor(socket, address, memfd);
    }

    private static SafeFileHandle CreateSealedMemfd(ReadOnlySpan<byte> payload)
    {
        var fd = memfd_create("serilog-journald", MFD_CLOEXEC | MFD_ALLOW_SEALING);
        if (fd < 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            RandomAccess.Write(handle, payload, 0);

            if (fcntl(handle, F_ADD_SEALS, F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL) < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void SendFileDescriptor(Socket socket, SocketAddress address, SafeFileHandle memfd)
    {
        var addressBytes = address.Buffer.Span[..address.Size];

        Span<byte> control = stackalloc byte[CMSG_SPACE(sizeof(int))];
        control.Clear();
        Unsafe.WriteUnaligned(ref control[0], new cmsghdr
        {
            cmsg_len = (nuint)CMSG_LEN(sizeof(int)),
            cmsg_level = SOL_SOCKET,
            cmsg_type = SCM_RIGHTS,
        });
        Unsafe.WriteUnaligned(ref control[CMSG_LEN(0)], (int)memfd.DangerousGetHandle());

        fixed (byte* name = addressBytes)
        fixed (byte* controlPointer = control)
        {
            var msg = new msghdr
            {
                msg_name = name,
                msg_namelen = (uint)addressBytes.Length,
                msg_control = controlPointer,
                msg_controllen = (nuint)control.Length,
            };

            if (sendmsg(socket.SafeHandle, &msg, MSG_NOSIGNAL) < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }
}
