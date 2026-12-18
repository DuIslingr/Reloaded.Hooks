using System;
using System.Collections.Generic;
using Iced.Intel;
using Reloaded.Hooks.Tools;

namespace Reloaded.Hooks.Internal
{
    /// <summary>
    /// Implement a second pass to internal function patching via iced.
    /// Second pass catches regular application code. My function patcher is only for patching existing hooks and their return addresses.
    /// Iced handles the rest, such as patching short jumps to elsewhere in same function, call instructions etc.
    /// </summary>
    public class IcedPatcher
    {
        // In
        private int _bitness;
        private byte[] _bytes;
        private IList<Instruction> _instructions;
        private nuint _originalFunctionAddress;

        // Out
        private nuint _newPrologueAddress;

        /// <summary>
        /// Creates a patcher, which patches an existing function prologue using Iced.
        /// </summary>
        /// <param name="is64Bit">Set to true if the prologue is 64bit code, else false.</param>
        /// <param name="bytes">The bytes of the prologue of the hooked function.</param>
        /// <param name="originalFunctionAddress">Address of the original function being patched by iced.</param>
        public IcedPatcher(bool is64Bit, byte[] bytes, nuint originalFunctionAddress)
        {
            _bitness = is64Bit ? 64 : 32;
            _bytes   = bytes;
            _originalFunctionAddress = originalFunctionAddress;
        }

        /// <summary>
        /// Creates a patcher from already decoded instructions.
        /// Each instruction's IP must be its address in the original function, even where the instruction itself was replaced.
        /// </summary>
        /// <param name="is64Bit">Set to true if the prologue is 64bit code, else false.</param>
        /// <param name="instructions">The instructions of the prologue of the hooked function.</param>
        /// <param name="originalFunctionAddress">Address of the original function being patched by iced.</param>
        internal IcedPatcher(bool is64Bit, IList<Instruction> instructions, nuint originalFunctionAddress)
        {
            _bitness = is64Bit ? 64 : 32;
            _instructions = instructions;
            _originalFunctionAddress = originalFunctionAddress;
        }

        /// <summary>
        /// Encodes the original bytes for a new address fixing e.g. branches, calls, jumps for execution at a given address.
        /// </summary>
        /// <param name="newAddress">The new address to encode the original instructions for.</param>
        public byte[] EncodeForNewAddress(nuint newAddress) => Encode(newAddress, null, null);

        /// <summary>
        /// Encodes the original instructions for a new address, optionally followed by extra bytes and a jump.
        /// </summary>
        /// <param name="newAddress">The new address to encode the original instructions for.</param>
        /// <param name="suffix">Bytes copied unchanged after the original instructions. Can be null.</param>
        /// <param name="jumpTarget">If set, a jump to this address is added as the last instruction.</param>
        /// <remarks>
        ///     Iced puts any data it needs (e.g. targets of branches it had to turn into `jmp [rip+x]`) after the last instruction.
        ///     Encoding the suffix and the jump in the same block keeps that data after the jump, where it is never executed.
        /// </remarks>
        internal byte[] Encode(nuint newAddress, byte[] suffix, nuint? jumpTarget)
        {
            var instructions = new InstructionList(GetPrologue());
            if (suffix != null)
            {
                // IP 0: these bytes are not original code, so nothing should be treated as branching to them.
                const int maxBytesPerInstruction = 16;
                for (int offset = 0; offset < suffix.Length; offset += maxBytesPerInstruction)
                    instructions.Add(Instruction.CreateDeclareByte(suffix, offset, Math.Min(maxBytesPerInstruction, suffix.Length - offset)));
            }

            if (jumpTarget != null)
                instructions.Add(Instruction.CreateBranch(_bitness == 64 ? Code.Jmp_rel32_64 : Code.Jmp_rel32_32, jumpTarget.Value));

            return EncodeBlock(_bitness, instructions, newAddress);
        }

        /// <summary>
        /// Encodes a jump from <paramref name="address"/> to <paramref name="jumpTarget"/>, using an indirect jump if the target is out of range.
        /// </summary>
        internal static byte[] EncodeJump(bool is64Bit, nuint address, nuint jumpTarget)
        {
            int bitness = is64Bit ? 64 : 32;
            var instructions = new[] { Instruction.CreateBranch(is64Bit ? Code.Jmp_rel32_64 : Code.Jmp_rel32_32, jumpTarget) };
            return EncodeBlock(bitness, instructions, address);
        }

        private static byte[] EncodeBlock(int bitness, IList<Instruction> instructions, nuint address)
        {
            var writer = new CodeWriterImpl(instructions.Count * 8);
            var block  = new InstructionBlock(writer, instructions, address);
            if (!BlockEncoder.TryEncode(bitness, block, out var error, out _))
            {
                throw new Exception($"Reloaded Hooks: Internal Error in {nameof(Reloaded.Hooks.Internal)}/{nameof(IcedPatcher)}. " +
                                    $"Failed to re-encode code for new address. Process will probably die." +
                                    $"Error: {error}");
            }

            return writer.ToArray();
        }

        /// <summary>
        /// Patches the prologue of a function with iced, writes to <see cref="MemoryBuffer"/>
        /// and returns the new address of the prologue.
        /// </summary>
        /// <param name="jumpTarget">Appends a relative jump to this address at the end of the patched code. Set null to not add a jump.</param>
        /// <returns>
        ///     Address of the patched function added to a <see cref="MemoryBuffer"/>.
        ///     If this function has already been executed, returns the address of previously patched function.
        /// </returns>
        public nuint ToMemoryBuffer(nuint? jumpTarget)
        {
            if (_newPrologueAddress != 0)
                return _newPrologueAddress;

            int alignment       = 16;
            var estimateLength  = (GetPrologueLength() * 2) + alignment + Constants.MaxAbsJmpSize; // Exact length not known till relocated. If it is longer, a bigger space is picked.
            var minMax          = Utilities.GetRelativeJumpMinMax(jumpTarget ?? 0, Int32.MaxValue - estimateLength);
            _newPrologueAddress = Utilities.AddCode(estimateLength, minMax.min, minMax.max, alignment, address => Encode(address, null, jumpTarget));
            return _newPrologueAddress;
        }

        private int GetPrologueLength()
        {
            if (_bytes != null)
                return _bytes.Length;

            int length = 0;
            foreach (var instruction in _instructions)
                length += instruction.Length;

            return length;
        }

        private IList<Instruction> GetPrologue() => _instructions ?? DecodePrologue();

        /// <summary>
        /// Returns a set of instructions represented by the prologue this type was instantiated with.
        /// </summary>
        private IList<Instruction> DecodePrologue()
        {
            var codeReader = new ByteArrayCodeReader(_bytes);
            var decoder    = Decoder.Create(_bitness, codeReader);
            decoder.IP     = _originalFunctionAddress;
            ulong endRip   = decoder.IP + (uint)_bytes.Length;

            var instructions = new InstructionList();
            while (decoder.IP < endRip)
                decoder.Decode(out instructions.AllocUninitializedElement());

            return instructions;
        }
        
        /// <summary>
        /// Simple and inefficient code writer that stores data in a List(byte) with a ToArray method to get data.
        /// </summary>
        private sealed class CodeWriterImpl : CodeWriter
        {
            private List<byte> _allBytes;
            public override void WriteByte(byte value) => _allBytes.Add(value);
            public byte[] ToArray() => _allBytes.ToArray();

            public CodeWriterImpl(int capacity)
            {
                _allBytes = new List<byte>(capacity);
            }
        }
    }
}
