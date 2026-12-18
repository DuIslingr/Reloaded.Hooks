using System;
using Reloaded.Memory.Buffers.Structs;

namespace Reloaded.Hooks.Internal
{
    /// <summary>
    /// A linearly written, executable (RWX) memory buffer backed by a private allocation
    /// made through <see cref="Reloaded.Memory.Buffers"/>.
    /// </summary>
    public class MemoryBuffer
    {
        // Kept alive for the lifetime of the buffer; the allocation is freed by the
        // garbage collector once this reference is dropped, which would invalidate generated code.
        private readonly PrivateAllocation _allocation;

        /// <summary>
        /// One lock shared by every buffer. Choosing a buffer and writing to it happen under the same lock,
        /// so two threads can never pick the same free space.
        /// </summary>
        internal static readonly object GlobalLock = new object();

        /// <summary>
        /// Base address of the underlying allocation.
        /// </summary>
        public nuint BaseAddress { get; }

        /// <summary>
        /// Address one past the end of the underlying allocation.
        /// </summary>
        public nuint EndAddress { get; }

        /// <summary>
        /// Address at which the next item will be written.
        /// </summary>
        public nuint WritePointer { get; private set; }

        /// <summary>
        /// Exposes the current state of the buffer.
        /// </summary>
        public MemoryBufferProperties Properties => new MemoryBufferProperties(WritePointer);

        public MemoryBuffer(PrivateAllocation allocation)
        {
            _allocation = allocation;
            BaseAddress = allocation.BaseAddress;
            EndAddress = allocation.BaseAddress + allocation.Size;
            WritePointer = BaseAddress;
        }

        /// <summary>
        /// Advances the write pointer to the next boundary defined by <paramref name="alignment"/>.
        /// </summary>
        public void SetAlignment(int alignment)
        {
            lock (GlobalLock)
                WritePointer = Align(WritePointer, alignment);
        }

        private static nuint Align(nuint address, int alignment)
        {
            if (alignment <= 1)
                return address;

            var remainder = address % (nuint)alignment;
            return remainder != 0 ? address + ((nuint)alignment - remainder) : address;
        }

        /// <summary>
        /// Aligns the write pointer and returns the address where <paramref name="numBytes"/> bytes can be written.
        /// Throws if the buffer does not have room for them.
        /// </summary>
        private nuint AlignAndCheck(int numBytes, int alignment)
        {
            var address = Align(WritePointer, alignment);
            if (numBytes < 0 || address < WritePointer || address + (nuint)numBytes > EndAddress || address + (nuint)numBytes < address)
                throw new InvalidOperationException($"Reloaded.Hooks: Memory buffer at {BaseAddress:X} does not have room for {numBytes} more bytes.");

            return address;
        }

        /// <summary>
        /// Writes an array of bytes to the buffer and returns the address they were written to.
        /// </summary>
        public unsafe nuint Add(byte[] bytesToWrite, int alignment = 4)
        {
            lock (GlobalLock)
            {
                var address = AlignAndCheck(bytesToWrite.Length, alignment);
                var destination = new Span<byte>((void*)address, bytesToWrite.Length);
                bytesToWrite.AsSpan().CopyTo(destination);
                WritePointer = address + (nuint)bytesToWrite.Length;
                return address;
            }
        }

        /// <summary>
        /// Reserves a given amount of bytes in the buffer and returns the address of the reserved region.
        /// </summary>
        public nuint Add(int numBytes, int alignment)
        {
            lock (GlobalLock)
            {
                var address = AlignAndCheck(numBytes, alignment);
                WritePointer = address + (nuint)numBytes;
                return address;
            }
        }

        /// <summary>
        /// Writes an unmanaged value to the buffer and returns the address it was written to.
        /// </summary>
        public unsafe nuint Add<T>(ref T item, int alignment = 4) where T : unmanaged
        {
            lock (GlobalLock)
            {
                var address = AlignAndCheck(sizeof(T), alignment);
                *(T*)address = item;
                WritePointer = address + (nuint)sizeof(T);
                return address;
            }
        }

        /// <summary>
        /// Gives back the unused end of a region returned by <see cref="Add(int, int)"/>, if nothing was added after it.
        /// </summary>
        /// <param name="address">Start of the reserved region.</param>
        /// <param name="reservedBytes">Size of the reserved region.</param>
        /// <param name="usedBytes">Number of bytes at the start of the region that are in use.</param>
        internal void TrimReservation(nuint address, int reservedBytes, int usedBytes)
        {
            lock (GlobalLock)
            {
                if (WritePointer == address + (nuint)reservedBytes && usedBytes <= reservedBytes)
                    WritePointer = address + (nuint)usedBytes;
            }
        }

        /// <summary>
        /// Writes an unmanaged value to the buffer and returns the address it was written to.
        /// </summary>
        /// <remarks>
        /// The <paramref name="marshalElement"/> parameter is retained for source compatibility and is ignored;
        /// only unmanaged (non-marshalled) writes are supported by this buffer.
        /// </remarks>
        public nuint Add<T>(ref T item, bool marshalElement, int alignment = 4) where T : unmanaged
            => Add(ref item, alignment);

        /// <summary>
        /// Executes the supplied function while holding the buffer's lock.
        /// </summary>
        /// <remarks>
        /// The lock is shared by all buffers, so no other thread can add to any buffer while <paramref name="code"/> runs.
        /// </remarks>
        public T ExecuteWithLock<T>(Func<T> code)
        {
            lock (GlobalLock)
                return code();
        }

        /// <summary>
        /// Returns true if an item of the given size can be written to the buffer within the specified address range.
        /// </summary>
        public bool CanFit(int size, nuint minimumAddress, nuint maximumAddress)
        {
            lock (GlobalLock)
            {
                var start = WritePointer;
                var end = start + (nuint)size;

                return start >= minimumAddress &&
                       end >= start &&
                       end <= maximumAddress &&
                       end <= EndAddress;
            }
        }
    }

    /// <summary>
    /// Describes the current write state of a <see cref="MemoryBuffer"/>.
    /// </summary>
    public readonly struct MemoryBufferProperties
    {
        /// <summary>
        /// Address at which the next item will be written.
        /// </summary>
        public nuint WritePointer { get; }

        public MemoryBufferProperties(nuint writePointer) => WritePointer = writePointer;
    }
}
