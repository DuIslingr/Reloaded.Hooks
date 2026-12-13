using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Iced.Intel;
using Reloaded.Hooks.Tools;
using Xunit;

namespace Reloaded.Hooks.Tests.X64
{
    public class UtilitiesTest
    {
        [Fact]
        public void RelativeJumpReachIsMeasuredFromEndOfJump()
        {
            // An address above 4GB, so that targets 2GB below it still exist.
            var buffer = Utilities.FindOrCreateBufferInRange(64, unchecked((nuint)0x1_0000_0000), unchecked((nuint)0x7FFF_0000_0000));
            nuint source = buffer.Properties.WritePointer;

            // Furthest target backwards: rel32 = -2^31 from the end of the 5 byte jump.
            nuint furthestTarget = source + 5 - 0x8000_0000;
            Utilities.TryAssembleRelativeJumpArray(source, furthestTarget, true, out bool isRelative);
            Assert.True(isRelative);
            Assert.Equal(new byte[] { 0xE9, 0x00, 0x00, 0x00, 0x80 }, Utilities.AssembleRelativeJump(source, furthestTarget, true));

            // Two bytes further: in range when measured from the start of the jump, but not from its end.
            nuint outOfRangeTarget = furthestTarget - 2;
            Utilities.TryAssembleRelativeJumpArray(source, outOfRangeTarget, true, out isRelative);
            Assert.False(isRelative);

            var jump = Utilities.AssembleRelativeJump(source, outOfRangeTarget, true, out bool isProxied);
            Assert.True(isProxied);
            Assert.Equal(outOfRangeTarget, GetAbsoluteJumpTarget(GetRelativeJumpTarget(source, jump)));
        }

        [Fact]
        public void PushReturnRejectsTargetsAPushCannotHold()
        {
            Assert.Equal(new byte[] { 0x68, 0x78, 0x56, 0x34, 0x12, 0xC3 }, Utilities.AssemblePushReturn(0x12345678, true));
            Assert.Throws<ArgumentOutOfRangeException>(() => Utilities.AssemblePushReturn(0x8000_0000, true));
            Assert.Equal(new byte[] { 0x68, 0x00, 0x00, 0x00, 0x80, 0xC3 }, Utilities.AssemblePushReturn(0x8000_0000, false));
        }

        [Fact]
        public void GetHookLengthReadsPast128Bytes()
        {
            var nops = Enumerable.Repeat((byte)0x90, 300).ToArray();
            var buffer = Utilities.FindOrCreateBufferInRange(nops.Length);
            var address = buffer.Add(nops);

            Assert.Equal(200, Utilities.GetHookLength(address, 200, true));
        }

        [Fact]
        public void ConcurrentPointerWritesGetSeparateSlots()
        {
            const int count = 20000;
            var addresses = new nuint[count];
            Parallel.For(0, count, x => addresses[x] = Utilities.WritePointer((nuint)x + 1));

            Assert.Equal(count, addresses.Distinct().Count());
            for (int x = 0; x < count; x++)
                Assert.Equal((nuint)x + 1, Reloaded.Memory.Memory.Instance.Read<nuint>(addresses[x]));
        }

        [Fact]
        public void ConcurrentJumpsAreWrittenWhole()
        {
            const int count = 2000;
            var targets = Enumerable.Range(0, count).Select(x => (nuint)(0x1000_0000 + (x * 16))).ToArray();
            var jumps   = new nuint[count];
            Parallel.For(0, count, x => jumps[x] = Utilities.CreateJump(targets[x], true, 8));

            Assert.Equal(count, jumps.Distinct().Count());
            for (int x = 0; x < count; x++)
                Assert.Equal(targets[x], GetRelativeJumpTarget(jumps[x], Reloaded.Memory.Memory.Instance.ReadRaw(jumps[x], 5)));
        }

        [Fact]
        public void BufferRefusesWritesPastItsEnd()
        {
            var buffer = Utilities.FindOrCreateBufferInRange(16);
            var tooLarge = new byte[(int)(buffer.EndAddress - buffer.Properties.WritePointer) + 1];

            Assert.Throws<InvalidOperationException>(() => buffer.Add(tooLarge, 1));
        }

        private static nuint GetRelativeJumpTarget(nuint address, byte[] bytes)
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes));
            decoder.IP = address;
            var instruction = decoder.Decode();
            Assert.Equal(Mnemonic.Jmp, instruction.Mnemonic);
            return (nuint)instruction.NearBranchTarget;
        }

        private static unsafe nuint GetAbsoluteJumpTarget(nuint address)
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(Reloaded.Memory.Memory.Instance.ReadRaw(address, 16)));
            decoder.IP = address;
            var instruction = decoder.Decode();
            Assert.Equal(Mnemonic.Jmp, instruction.Mnemonic);
            return *(nuint*)instruction.MemoryDisplacement64;
        }
    }
}
