using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Iced.Intel;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.Helpers;
using Reloaded.Hooks.Tools;

namespace Reloaded.Hooks.Internal
{
    /// <summary>
    /// Disassembles provided bytes and tries to detect other function hooks.
    /// Generates <see cref="Internal.Patch"/>es which fix other software's hooks to co-operate with ours.
    /// </summary>
    public class FunctionPatcher
    {
        private bool _is64Bit;
        private FunctionHookOptions _options;

        public FunctionPatcher(bool is64Bit, FunctionHookOptions options = null)
        {
            _is64Bit = is64Bit;
            _options = options ?? new FunctionHookOptions();
        }

        /// <summary>
        /// Rewrites existing functions (supplied as list of bytes) converting relative to absolute jumps as well
        /// as the return addresses from given jumps.
        /// See Source Code for more details.
        /// </summary>
        /// <param name="oldFunction">The function to rewrite.</param>
        /// <param name="baseAddress">The original address of the function.</param>
        /// <returns></returns>
        public unsafe FunctionPatch Patch(List<byte> oldFunction, nuint baseAddress)
        {
            /*
                === What this is ===    

                This function attempts to find and patch other non-Reloaded API hooks.

                It does this by rewriting a given function `oldfunction` converting relative to absolute jumps.
                In addition, it follows the target of all of the original relative jumps, and tries to detect
                and correct existing jumps back to game code to a new address.

                The purpose is to allow to stack Reloaded hooks on non-Reloaded hooks; 
                e.g. Steam hooks DirectX EndScene; we want to hook the Steam hooked scene.         
            */

            /*
                === Cases Handled ===

                Where '*' indicates 0 or more.

                This function patches:
                    1. Relative immediate jumps.        
                        nop*
                        jmp 0x123456
                        nop*
                    
                    2. Push + Return
                        nop*
                        push 0x612403
                        ret
                        nop*

                    3. RIP Relative Addressing (X64)
                        nop*
                        JMP [RIP+0]
                        nop*

                This function ignores:
                    Indirect memory operand pointer jumps.        
                        jmp [0x123456]
             */

            FunctionPatch functionPatch  = new FunctionPatch();
            nuint reloadedHookEndAddress = baseAddress + (nuint)oldFunction.Count; // End of our own hook.

            var oldFunctionArr = oldFunction.ToArray();
            var decoder = Decoder.Create(_is64Bit ? 64 : 32, new ByteArrayCodeReader(oldFunctionArr));
            decoder.IP = baseAddress;
            var endRip  = (nuint)oldFunction.Count + baseAddress;

            var instructions = new List<Instruction>();
            while (decoder.IP < endRip)
                instructions.Add(decoder.Decode());

            for (int x = 0; x < instructions.Count; x++)
            {
                Instruction instruction     = instructions[x];
                Instruction nextInstruction = (x + 1 < instructions.Count) ? instructions[x + 1] : default;
                JumpDetails jumpDetails;

                // Jumps to elsewhere in the overwritten prologue are not hooks; they are left for Iced to relocate.
                if      (IsRelativeJump(instruction) && !IsInPrologue(GetRelativeJumpTarget(instruction)) && !IsJumpTargetInAModule(PC(instruction), GetRelativeJumpTarget(instruction)) )
                    jumpDetails = RewriteRelativeJump(instruction, functionPatch);
                else if (IsRIPRelativeJump(instruction) && TryGetRIPRelativeJumpTarget(instruction, out nuint ripJumpTarget) && !IsJumpTargetInAModule(PC(instruction), ripJumpTarget) )
                    jumpDetails = RewriteRIPRelativeJump(instruction, ripJumpTarget, functionPatch);
                else if (nextInstruction != default && IsPushReturn(instruction, nextInstruction) && !IsJumpTargetInAModule(PC(instruction), GetPushReturnTarget(instruction)) )
                    jumpDetails = RewritePushReturn(instruction, nextInstruction, functionPatch);
                else
                {
                    var offset  = instruction.IP - baseAddress;
                    var oldInsn = oldFunctionArr.AsSpan().Slice((int)offset, instruction.Length);
                    functionPatch.NewFunction.AddRange(oldInsn.ToArray());
                    functionPatch.NewInstructions.Add(instruction);
                    continue; // No patching on no addresses to patch.
                }

                PatchReturnAddresses(jumpDetails, functionPatch, reloadedHookEndAddress);
            }

            return functionPatch;

            bool IsInPrologue(nuint target) => target >= baseAddress && target < endRip;
        }

        /// <summary>
        /// Patches all jumps whose target is mapped by <paramref name="getNewTarget"/> to jump to the mapped address instead.
        /// </summary>
        /// <param name="searchRange">Range of addresses where to patch jumps.</param>
        /// <param name="getNewTarget">Returns the new target for a jump target, or null if jumps to it should be left alone.</param>
        private unsafe List<Patch> PatchJumpTargets_Internal(AddressRange searchRange, Func<nuint, nuint?> getNewTarget)
        {
            var patches = new List<Patch>();
            if (searchRange.EndPointer <= searchRange.StartPointer)
                return patches;

            int length = (int)(searchRange.EndPointer - searchRange.StartPointer);

            // Decode straight from memory when we can; this range can be a whole module.
            CodeReader reader = Utilities.IsReadable(searchRange.StartPointer, length)
                ? new PointerCodeReader((byte*)searchRange.StartPointer, length)
                : new ByteArrayCodeReader(Utilities.SafeReadRaw(searchRange.StartPointer, length));

            var decoder = Decoder.Create(_is64Bit ? 64 : 32, reader);
            decoder.IP = searchRange.StartPointer;
            var endRip = (nuint)length + searchRange.StartPointer;

            var instruction = decoder.Decode();
            while (true)
            {
                bool hasNext = decoder.IP < endRip;
                Instruction nextInstruction = hasNext ? decoder.Decode() : default;

                if (IsRelativeJump(instruction))
                    PatchRelativeJump(instruction, getNewTarget, patches);
                else if (IsRIPRelativeJump(instruction))
                    PatchRIPRelativeJump(instruction, getNewTarget, patches);
                else if (hasNext && IsPushReturn(instruction, nextInstruction))
                    PatchPushReturn(instruction, getNewTarget, patches);

                if (!hasNext)
                    break;

                instruction = nextInstruction;
            }

            // Return all the addresses to patch!.
            return patches;
        }

        /* == Rewrite Functions ==
         
          These functions simply covert a specific jump type such as Relative Immediate Op jmp
          `jmp 0x123456` to absolute jumps.

          ... and add the results to patch.NewFunction
        */

        private nuint GetPushReturnTarget(Instruction pushInstruction) => (nuint)GetOperandOffset(pushInstruction);

        private nuint GetRelativeJumpTarget(Instruction instruction) => (nuint)GetJumpTarget(instruction);

        /// <summary>
        /// Reads the pointer used by a `jmp [rip+x]`. Returns false if the pointer cannot be read.
        /// </summary>
        private bool TryGetRIPRelativeJumpTarget(Instruction instruction, out nuint target)
        {
            var pointerAddress = (nuint)instruction.IPRelativeMemoryAddress;
            if (!Utilities.IsReadable(pointerAddress, IntPtr.Size))
            {
                target = 0;
                return false;
            }

            target = Utilities.Read<nuint>(pointerAddress);
            return true;
        }

        private JumpDetails RewriteRelativeJump(Instruction instruction, FunctionPatch patch)
        {
            nuint originalJmpTarget = GetRelativeJumpTarget(instruction);
            AddReplacement(patch, instruction, Utilities.AssembleAbsoluteJump(originalJmpTarget, _is64Bit));
            return new JumpDetails(PC(instruction), originalJmpTarget);
        }

        private JumpDetails RewriteRIPRelativeJump(Instruction instruction, nuint targetAddress, FunctionPatch patch)
        {
            AddReplacement(patch, instruction, Utilities.AssembleAbsoluteJump(targetAddress, _is64Bit));
            return new JumpDetails(PC(instruction), targetAddress);
        }

        private JumpDetails RewritePushReturn(Instruction pushInstruction, Instruction retInstruction, FunctionPatch patch)
        {
            // Push does not support 64bit immediates. This makes our life considerably easier.
            nuint originalJmpTarget = GetPushReturnTarget(pushInstruction);
            AddReplacement(patch, pushInstruction, Utilities.AssembleAbsoluteJump(originalJmpTarget, _is64Bit));
            return new JumpDetails(PC(retInstruction), originalJmpTarget);
        }

        /// <summary>
        /// Adds the code replacing <paramref name="original"/> to the patch.
        /// The replacement keeps the original instruction's address, so the instructions after it keep theirs too when Iced relocates them.
        /// </summary>
        private void AddReplacement(FunctionPatch patch, Instruction original, byte[] replacement)
        {
            patch.NewFunction.AddRange(replacement);

            var decoder = Decoder.Create(_is64Bit ? 64 : 32, new ByteArrayCodeReader(replacement));
            decoder.IP  = original.IP;
            var endRip  = original.IP + (ulong)replacement.Length;
            while (decoder.IP < endRip)
                patch.NewInstructions.Add(decoder.Decode());
        }

        /* == Patch Function ==
         
          First a function stub is generated containing:
          1. Opcodes between Instruction.IP and "newAddress", relocated to the stub's address.
          2. a jmp to "newAddress".

          Then these functions look at the original JMP target and look for jumps back to 
          the opcodes we overwrite.
          
          Patches are then generated that convert those jumps back to jumps to the same
          instruction in the function stub.

          Patches are added to patch.Patches.
        */

        private void PatchReturnAddresses(JumpDetails jumpDetails, FunctionPatch patch, nuint newAddress)
        {
            nuint originalJmpTarget    = jumpDetails.JumpOpcodeTarget;
            nuint initialSearchPointer = originalJmpTarget;
            GetSearchRange(ref initialSearchPointer, out nuint searchLength);

            /* Get original opcodes after original JMP instruction. */

            // Jumps back to newAddress or later land on code we don't overwrite, and need no patch.
            nuint startRemainingOpcodes = jumpDetails.JumpOpcodeEnd;
            if (startRemainingOpcodes >= newAddress)
                return;

            int lengthRemainingOpcodes   = (int)(newAddress - startRemainingOpcodes);
            var remainingBytes           = Utilities.SafeReadRaw(startRemainingOpcodes, lengthRemainingOpcodes);
            var remainingInstructions    = new InstructionList();
            var decoder                  = Decoder.Create(_is64Bit ? 64 : 32, new ByteArrayCodeReader(remainingBytes));
            decoder.IP                   = startRemainingOpcodes;
            while (decoder.IP < newAddress)
                decoder.Decode(out remainingInstructions.AllocUninitializedElement());

            /* Build function stub + patches. */

            // Must guarantee relative jumps to be patches can reach our new prologue
            // as such must get range of search first before creating stub.
            int estimatedStubSize  = (lengthRemainingOpcodes * 2) + 32;
            long maxDisplacement   = Int32.MaxValue - (long)searchLength - estimatedStubSize;
            var minMax             = Utilities.GetRelativeJumpMinMax(originalJmpTarget, (nint)Math.Max(maxDisplacement, UInt16.MaxValue));

            uint[] newOffsets = null;
            byte[] stub = null;
            nuint newOriginalPrologue = Utilities.AddCode(estimatedStubSize, minMax.min, minMax.max, 16, address => stub = EncodeStub(remainingInstructions, newAddress, address, out newOffsets));

            // Each overwritten instruction maps to its copy in the stub.
            var stubTargets = new Dictionary<nuint, nuint>(remainingInstructions.Count);
            var unmappedTargets = new HashSet<nuint>();
            for (int x = 0; x < remainingInstructions.Count; x++)
            {
                uint offset = newOffsets[x];

                // Iced reports no offset for an instruction it expanded into several (LOOP/JRCXZ that can't reach
                // their target). The expansion starts where the previous instruction's copy ends.
                if (offset == uint.MaxValue)
                {
                    if (x == 0)
                        offset = 0;
                    else if (newOffsets[x - 1] != uint.MaxValue)
                        offset = newOffsets[x - 1] + (uint)DecodeLength(stub, newOffsets[x - 1], newOriginalPrologue);
                }

                if (offset != uint.MaxValue)
                    stubTargets[(nuint)remainingInstructions[x].IP] = newOriginalPrologue + offset;
                else
                    unmappedTargets.Add((nuint)remainingInstructions[x].IP);
            }

            // Catch all return addresses in page range.
            var pageRange = new AddressRange(initialSearchPointer, initialSearchPointer + searchLength);
            var patches   = PatchJumpTargets(pageRange, originalJmpTarget, target =>
            {
                if (stubTargets.TryGetValue(target, out var newTarget))
                    return newTarget;

                // Leaving this jump alone would send it into the code the hook overwrites.
                if (unmappedTargets.Contains(target))
                    throw new HookException($"Reloaded.Hooks: Cannot redirect a jump back to {target:X} into the relocated copy of the code overwritten by the hook.");

                return null;
            });
            AddPatches(patch.Patches, patches);
        }

        /// <summary>
        /// Encodes <paramref name="instructions"/> for execution at <paramref name="address"/>, followed by a jump to <paramref name="jumpTarget"/>.
        /// </summary>
        private byte[] EncodeStub(InstructionList instructions, nuint jumpTarget, nuint address, out uint[] newOffsets)
        {
            var block = new InstructionList(instructions);
            block.Add(Instruction.CreateBranch(_is64Bit ? Code.Jmp_rel32_64 : Code.Jmp_rel32_32, jumpTarget));

            var writer = new ByteListCodeWriter();
            if (!BlockEncoder.TryEncode(_is64Bit ? 64 : 32, new InstructionBlock(writer, block, address), out var error, out var result, BlockEncoderOptions.ReturnNewInstructionOffsets))
                throw new HookException($"Reloaded.Hooks: Failed to relocate code overwritten by the hook to {address:X}. Error: {error}");

            newOffsets = result.NewInstructionOffsets;
            return writer.Bytes.ToArray();
        }

        /// <summary>
        /// Returns the length of the instruction at <paramref name="offset"/> in <paramref name="code"/>, which is located at <paramref name="codeAddress"/>.
        /// </summary>
        private int DecodeLength(byte[] code, uint offset, nuint codeAddress)
        {
            var reader  = new ByteArrayCodeReader(code, (int)offset, code.Length - (int)offset);
            var decoder = Decoder.Create(_is64Bit ? 64 : 32, reader);
            decoder.IP  = codeAddress + offset;
            return decoder.Decode().Length;
        }

        /// <summary>
        /// Adds patches to a list, leaving out any that overlap a patch already in it.
        /// </summary>
        private static void AddPatches(List<Patch> existing, List<Patch> newPatches)
        {
            foreach (var newPatch in newPatches)
            {
                bool overlaps = false;
                foreach (var patch in existing)
                {
                    if (newPatch.Address < patch.Address + (nuint)patch.Length && patch.Address < newPatch.Address + (nuint)newPatch.Length)
                    {
                        overlaps = true;
                        break;
                    }
                }

                if (!overlaps)
                    existing.Add(newPatch);
            }
        }

        internal List<Patch> PatchJumpTargets(AddressRange searchRange, nuint originalJmpTarget, Func<nuint, nuint?> getNewTarget)
        {
            /*
                On both modern Intel and AMD CPUs, the instruction decoder fetches instructions 16 bytes per cycle.
                These 16 bytes are always aligned, so you can only fetch 16 bytes from a multiple of 16.

                Some hooks, such as Reloaded.Hooks itself exploit this for micro-optimisation.
                Valve seems to be doing this with the Steam overlay too.
            */
            const int intelCodeAlignment = 16;
            const int immediateAreaSize = intelCodeAlignment * 4; // Keep as multiple of code alignment.
            var result = new List<Patch>();

            /*
                When looking at a whole page range, there are occasional cases where the 
                padding (e.g. with 00 padding) may lead to having the instruction incorrectly decoded 
                if we start disassembling from the page.

                Therefore we first test only the immediate area at specifically crafted starting points
                to take account either the code being aligned or unaligned.

                This should fix e.g. the odd case of Steam Overlay hooks not being patched.
                A hook can jump back from more than one place, so all three areas are checked.
                Patches that overlap one already found are left out.
            */

            // Case 1: Our jump target is part of an aligned 16 byte code frame.
            // Check 1 frame before + 3 frames ahead
            TryCodeAlignmentRange(AddressRange.FromStartAndLength(originalJmpTarget / intelCodeAlignment * intelCodeAlignment, immediateAreaSize));

            // Case 2: Original code comes before jump target and is in the frame before.
            // Check 2 frame before + 0 frames ahead
            TryCodeAlignmentRange(AddressRange.FromStartAndLength((originalJmpTarget / intelCodeAlignment * intelCodeAlignment) - intelCodeAlignment, intelCodeAlignment * 2));

            // Case 3: Code is unaligned and original code comes right after the jump target.
            // 0 frames before + 2 frames ahead.
            TryCodeAlignmentRange(AddressRange.FromStartAndLength(originalJmpTarget, intelCodeAlignment * 2));

            if (result.Count > 0)
                return result;

            // Case 4: Fall back to searching whole memory page.
            // This is successful 90% of the time, but sometimes fails due to code misalignment
            // (disassembler can interpret 00 as beginning of an instruction when it's padding).
            // It is only used when the areas above found nothing, so a misdecoded page can't add patches next to real ones.
            AddPatches(result, PatchJumpTargets_Internal(searchRange, getNewTarget));
            return result;

            void TryCodeAlignmentRange(AddressRange range)
            {
                // Clamp to current memory page if the start/end cannot be read.
                if (range.StartPointer < searchRange.StartPointer && Utilities.IsBadReadPtr(range.StartPointer.ToSigned()))
                    range.StartPointer = searchRange.StartPointer;

                if (range.EndPointer > searchRange.EndPointer && Utilities.IsBadReadPtr(range.EndPointer.ToSigned()))
                    range.EndPointer = searchRange.EndPointer;

                AddPatches(result, PatchJumpTargets_Internal(range, getNewTarget));
            }
        }

        /// <summary>
        /// Creates patch for a relative jump, if necessary.
        /// </summary>
        private void PatchRelativeJump(Instruction instruction, Func<nuint, nuint?> getNewTarget, List<Patch> patches)
        {
            nuint jumpTargetAddress = (nuint)GetJumpTarget(instruction);
            if (getNewTarget(jumpTargetAddress) is nuint newJmpTarget)
                AddRelativeJumpPatch(instruction, newJmpTarget, patches);
        }

        /// <summary>
        /// Creates patch for a RIP relative jump, if necessary.
        /// </summary>
        private void PatchRIPRelativeJump(Instruction instruction, Func<nuint, nuint?> getNewTarget, List<Patch> patches)
        {
            if (!TryGetRIPRelativeJumpTarget(instruction, out var jumpTargetAddress))
                return;

            // newJmpTarget is guaranteed to be in range.
            // Relative jump uses less bytes, so using it is also safe.
            if (getNewTarget(jumpTargetAddress) is nuint newJmpTarget)
                AddRelativeJumpPatch(instruction, newJmpTarget, patches);
        }

        /// <summary>
        /// Replaces a jump with a relative jump to a new target, if the relative jump fits in the bytes of the original instruction.
        /// </summary>
        private void AddRelativeJumpPatch(Instruction instruction, nuint newJmpTarget, List<Patch> patches)
        {
            // A longer jump (e.g. 5 byte jmp replacing a 2 byte jmp short) would overwrite the next instruction.
            if (Utilities.TryEncodeRelativeJump((long)instruction.IP, (long)newJmpTarget, _is64Bit, out var relativeJumpBytes) &&
                relativeJumpBytes.Length <= instruction.Length)
            {
                patches.Add(new Patch((nuint)instruction.IP, relativeJumpBytes));
            }
        }

        /// <summary>
        /// Creates patch for a push + return combo, if necessary.
        /// </summary>
        private void PatchPushReturn(Instruction instruction, Func<nuint, nuint?> getNewTarget, List<Patch> patches)
        {
            nuint jumpTargetAddress = GetPushReturnTarget(instruction);

            if (getNewTarget(jumpTargetAddress) is nuint newJmpTarget)
            {
                // Push + Return & JMP Absolute use the same number of bytes in X86. but not in X64.
                // We must create a new Push + Return to an absolute jump.
                // The absolute jump is placed below 2GB, which a push immediate can hold on x64.
                var absoluteJmpPointer = Utilities.AddCode(Constants.MaxAbsJmpSize, 1, int.MaxValue, 4, _ => Utilities.AssembleAbsoluteJump(newJmpTarget, _is64Bit));

                byte[] newPushReturn = Utilities.AssemblePushReturn(absoluteJmpPointer, _is64Bit);
                patches.Add(new Patch((nuint)instruction.IP, newPushReturn));
            }
        }

        /// <summary>
        /// [Part of PatchJumpTargets_Internal]
        /// Obtains the address range to perform search for jumps back by modifying a given searchPointer and giving a searchRange.
        /// </summary>
        /// <param name="searchPointer">The initial pointer from which to deduce the search range.</param>
        /// <param name="searchLength"> The length of the search.</param>
        internal void GetSearchRange(ref nuint searchPointer, out nuint searchLength)
        {
            searchLength = 0;

            // Search in modules (if necessary).
            if (_options.SearchInModules && TryGetModule(searchPointer, out nuint moduleBase, out nuint moduleSize))
            {
                searchPointer = moduleBase;
                searchLength  = moduleSize;
            }

            // If the search range is 0 (our address is not in a module),
            // consider instead scanning the whole memory page.
            if (searchLength == 0)
            {
                searchLength = (nuint)Environment.SystemPageSize;
                searchPointer -= searchPointer % searchLength;
            }
        }

        /* Condition check methods for class. */

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsRelativeJump(Instruction instruction)
        {
            return instruction.Mnemonic == Mnemonic.Jmp &&
                   instruction.OpCount > 0 &&
                   (instruction.Op0Kind == OpKind.NearBranch16 ||
                    instruction.Op0Kind == OpKind.NearBranch32 ||
                    instruction.Op0Kind == OpKind.NearBranch64);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsPushReturn(Instruction instruction, Instruction nextInstruction)
        {
            return instruction.Mnemonic == Mnemonic.Push &&
                   instruction.OpCount >= 1 &&
                   instruction.Op0Kind is OpKind.Immediate32 or OpKind.Immediate32to64 && // Does not support 64bit immediates.
                   nextInstruction.Mnemonic == Mnemonic.Ret &&
                   nextInstruction.OpCount == 0; // `ret imm16` also pops arguments, so it is not a plain jump.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsRIPRelativeJump(Instruction instruction)
        {
            return instruction.Mnemonic == Mnemonic.Jmp &&
                   _is64Bit &&
                   instruction.OpCount >= 1 &&
                   instruction.IsIPRelativeMemoryOperand;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsJumpTargetInAModule(nuint source, nuint target)
        {
            if (!_options.VerifyJumpTargetsModule)
                return false;

            return TryGetModule(source, out nuint sourceModule, out _) &&
                   TryGetModule(target, out nuint targetModule, out _) &&
                   sourceModule == targetModule;
        }

        /// <summary>
        /// Finds the loaded module containing an address.
        /// </summary>
        /// <remarks>
        ///     Asks the loader directly instead of listing every module of the process, so each call is cheap and sees modules loaded since the last call.
        /// </remarks>
        private static bool TryGetModule(nuint address, out nuint moduleBase, out nuint moduleSize)
        {
            moduleBase = 0;
            moduleSize = 0;

            const uint flags = Native.GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | Native.GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT;
            if (!Native.GetModuleHandleExW(flags, address.ToSigned(), out var module) || module == IntPtr.Zero)
                return false;

            if (!Native.K32GetModuleInformation(Native.GetCurrentProcess(), module, out var info, (uint)Marshal.SizeOf<Native.MODULEINFO>()))
                return false;

            moduleBase = info.lpBaseOfDll.ToUnsigned();
            moduleSize = info.SizeOfImage;
            return true;
        }

        /* Other Utility Functions */

        /// <summary>
        /// Obtains the offset of a relative immediate operand, else throws exception,
        /// </summary>
        private ulong GetJumpTarget(Instruction instruction)
        {
            return instruction.Op0Kind switch
            {
                OpKind.NearBranch16 => instruction.NearBranch16,
                OpKind.NearBranch32 => instruction.NearBranch32,
                OpKind.NearBranch64 => instruction.NearBranch64,
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        /// <summary>
        /// Obtains the offset of a relative immediate operand, else throws exception,
        /// </summary>
        private ulong GetOperandOffset(Instruction instruction)
        {
            return instruction.Op0Kind switch
            {
                OpKind.Immediate8 => instruction.Immediate8,
                OpKind.Immediate16 => instruction.Immediate16,
                OpKind.Immediate32 => instruction.Immediate32,
                OpKind.Immediate64 => instruction.Immediate64,
                OpKind.Immediate32to64 => (ulong)instruction.Immediate32to64,
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        private struct JumpDetails
        {
            /// <summary>
            /// Pointer to end of the opcode combination that causes the jump.
            /// </summary>
            public nuint JumpOpcodeEnd;

            /// <summary>
            /// Where the opcode jumps to.
            /// </summary>
            public nuint JumpOpcodeTarget;

            public JumpDetails(nuint jumpOpcodeEnd, nuint jumpOpcodeTarget)
            {
                JumpOpcodeEnd = jumpOpcodeEnd;
                JumpOpcodeTarget = jumpOpcodeTarget;
            }
        }

        /// <summary>
        /// Gets the address of the next instruction following an instruction.
        /// </summary>
        /// <param name="instruction">The instruction.</param>
        private static nuint PC(Instruction instruction) => (nuint)instruction.IP + (nuint)instruction.Length;

        /// <summary>
        /// Reads code straight from memory. The caller must check the memory is readable.
        /// </summary>
        private sealed unsafe class PointerCodeReader : CodeReader
        {
            private byte* _current;
            private readonly byte* _end;

            public PointerCodeReader(byte* start, int length)
            {
                _current = start;
                _end     = start + length;
            }

            public override int ReadByte() => _current < _end ? *_current++ : -1;
        }

        /// <summary>
        /// Collects the bytes written by Iced.
        /// </summary>
        private sealed class ByteListCodeWriter : CodeWriter
        {
            public readonly List<byte> Bytes = new List<byte>();
            public override void WriteByte(byte value) => Bytes.Add(value);
        }
    }
}
