using System.Buffers;
using System.Runtime.InteropServices;

namespace Serilog.Sinks.Journald;

internal static class ArrayBufferWriterExtensions
{
    extension<T>(ArrayBufferWriter<T> writer)
    {
        internal ArraySegment<T> WrittenArray
        {
            get {
                MemoryMarshal.TryGetArray(writer.WrittenMemory, out var segment);
                return segment;
            }
        }
    }
}
