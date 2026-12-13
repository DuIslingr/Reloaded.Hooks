using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.Enums;
using Reloaded.Hooks.Internal;
using Reloaded.Hooks.Tools;

namespace Reloaded.Hooks
{
    /// <summary>
    /// A more barebones Cheat Engine-like hook for advanced scenarios.
    /// </summary>
    public unsafe class AsmHook : IAsmHook
    {
        /// <inheritdoc />
        public bool IsEnabled { get; private set; } = false;

        private Patch _activateHookPatch;
        private Patch _disableHookPatch;
        private Patch _enableHookPatch;
        private bool _activated = false;
        private readonly bool _is64Bit;
        
        private List<Patch>? _otherHookPatches;

        /* Construction - Destruction */

        private AsmHook()
        {
            _is64Bit = sizeof(nuint) == 8;
        }

        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">
        ///     The assembly code to execute, in FASM syntax.
        ///     (Should start with use32/use64)
        /// </param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="behaviour">Defines what should be done with the original code that was replaced with the JMP instruction.</param>
        /// <param name="hookLength">Optional explicit length of hook. Use only in rare cases where auto-length check overflows a jmp/call opcode.</param>
        public AsmHook(string[] asmCode, nuint functionAddress, AsmHookBehaviour behaviour = AsmHookBehaviour.ExecuteFirst, int hookLength = -1) 
            : this(Utilities.Assembler.Assemble(asmCode), functionAddress, new AsmHookOptions() { Behaviour = behaviour, hookLength = hookLength })
        { }
        
        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">
        ///     The assembly code to execute, in FASM syntax.
        ///     (Should start with use32/use64)
        /// </param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="behaviour">Defines what should be done with the original code that was replaced with the JMP instruction.</param>
        /// <param name="hookLength">Optional explicit length of hook. Use only in rare cases where auto-length check overflows a jmp/call opcode.</param>
        public AsmHook(string asmCode, nuint functionAddress, AsmHookBehaviour behaviour = AsmHookBehaviour.ExecuteFirst, int hookLength = -1) 
            : this(Utilities.Assembler.Assemble(asmCode), functionAddress, new AsmHookOptions() { Behaviour = behaviour, hookLength = hookLength })
        { }

        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">The assembly code to execute, precompiled.</param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="behaviour">Defines what should be done with the original code that was replaced with the JMP instruction.</param>
        /// <param name="hookLength">Optional explicit length of hook. Use only in rare cases where auto-length check overflows a jmp/call opcode.</param>
        public AsmHook(byte[] asmCode, nuint functionAddress, AsmHookBehaviour behaviour = AsmHookBehaviour.ExecuteFirst, int hookLength = -1) : this(asmCode, functionAddress,
                new AsmHookOptions() { Behaviour = behaviour, hookLength = hookLength })
        { }

        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">
        ///     The assembly code to execute, in FASM syntax.
        ///     (Should start with use32/use64)
        /// </param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="options">The options used for creating the assembly hook.</param>
        public AsmHook(string[] asmCode, nuint functionAddress, AsmHookOptions options = default) : this(Utilities.Assembler.Assemble(asmCode), functionAddress, options)
        { }
        
        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">
        ///     The assembly code to execute, in FASM syntax.
        /// </param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="options">The options used for creating the assembly hook.</param>
        public AsmHook(string asmCode, nuint functionAddress, AsmHookOptions options = default) : this(Utilities.Assembler.Assemble(asmCode), functionAddress, options)
        { }

        /// <summary>
        /// Creates a cheat engine style hook, replacing instruction(s) with a JMP to a user provided set of ASM instructions (and optionally the original ones).
        /// </summary>
        /// <param name="asmCode">The assembly code to execute, precompiled.</param>
        /// <param name="functionAddress">The address of the function or mid-function to hook.</param>
        /// <param name="options">The options used for creating the assembly hook.</param>
        public AsmHook(byte[] asmCode, nuint functionAddress, AsmHookOptions options = default) : this()
        {
            options ??= new AsmHookOptions();

            /*
               === Hook Summary ===

               A. Backup Original Code & Generate Function Disable Stub
                   A1. Find amount of bytes required to insert JMP opcode, backup original bytes.
                   B2. Function disable stub will contain original code and jump back to end of hook.

               B. Generate Function Stub. 
                   B1. For stub, generate code combining asmCode and original instructions, depending on AsmHookBehaviour
                   B2. Add jmp back to end of original hook.

               Graph:
                   Original => Stub Entry (JMP To Hook or Original Copy) => Hook/Original Copy with JMP back. 

               Notes: For hook disable, replace jmp address to function disable stub.
                      For hook re-enable, replace jmp address to function hook stub.
            */


            if (options.hookLength == -1)
                options.hookLength = Utilities.GetHookLength(functionAddress, options.MaxOpcodeSize, _is64Bit);

            var originalFunction = Utilities.SafeReadRaw(functionAddress, options.hookLength);

            nuint jumpBackAddress = functionAddress + (nuint)options.hookLength;

            /* Size calculations for buffer, must have sufficient space. */

            // Theoretical largest possible expansion is 2 byte jmp to 6 byte jmp,
            // Which means an increase in 4 bytes per 2 bytes.
            int exceptionHandlingBytes = ((originalFunction.Length / 2) + 1) * 4;
            
            // Stubs:
            // Stub Entry   => Stub Hook.
            // Stub Hook    => Caller.
            // Disable.Original Stub => Caller.

            int codeAlignment          = 16; // Alignment of code in memory.
            int numberOfStubs          = 3;  // Also number of allocations.
            int alignmentRequiredBytes = (codeAlignment * numberOfStubs);

            int pointerSize            = (_is64Bit ? 8 : 4);

            int pointerRequiredBytes   = pointerSize * 2; // 2 calls to AssembleAbsoluteJump
            int stubEntrySize          = Constants.MaxAbsJmpSize;
            int stubHookSize           = asmCode.Length + options.hookLength + Constants.MaxAbsJmpSize;
            int stubOriginalSize       = options.hookLength + Constants.MaxAbsJmpSize + pointerSize; // 1 call to AssembleAbsoluteJump

            int requiredSizeOfBuffer   = stubEntrySize + stubHookSize + stubOriginalSize + alignmentRequiredBytes + pointerRequiredBytes + exceptionHandlingBytes;
            var minMax                 = Utilities.GetRelativeJumpMinMax(functionAddress, Int32.MaxValue - requiredSizeOfBuffer);

            // All stubs are built for a reserved address and then written together.
            // If they turn out larger than the estimate, they are built again in a larger space.
            FunctionPatch functionPatch = null;
            Utilities.AddCode(requiredSizeOfBuffer, minMax.min, minMax.max, codeAlignment, address =>
            {
                if (functionPatch == null)
                {
                    try
                    {
                        return MakeAsmHook(asmCode, functionAddress, options, new IcedPatcher(_is64Bit, originalFunction, functionAddress), address, codeAlignment, jumpBackAddress);
                    }
                    catch (Exception)
                    {
                        // In very exceptional case, we can't re-encode due to another hook, so rewrite as absolute.
                        var functionPatcher = new FunctionPatcher(_is64Bit);
                        functionPatch       = functionPatcher.Patch(originalFunction.ToList(), functionAddress);
                        _otherHookPatches   = functionPatch.Patches;
                    }
                }

                return MakeAsmHook(asmCode, functionAddress, options, new IcedPatcher(_is64Bit, functionPatch.NewInstructions, functionAddress), address, codeAlignment, jumpBackAddress);
            });
        }

        /// <summary>
        /// Builds the hook stub, the original code stub and the entry stub for execution at <paramref name="address"/>.
        /// </summary>
        private byte[] MakeAsmHook(byte[] asmCode, nuint functionAddress, AsmHookOptions options, IcedPatcher patcher, nuint address, int codeAlignment, nuint jumpBackAddress)
        {
            var bytes = new List<byte>();
            nuint CurrentAddress() => address + (nuint)bytes.Count;
            void Align()
            {
                while (CurrentAddress() % (nuint)codeAlignment != 0)
                    bytes.Add(0xCC);
            }

            // Make Hook and Original Stub
            Align();
            nuint hookStubAddr = CurrentAddress();
            bytes.AddRange(MakeHookStub(patcher, asmCode, hookStubAddr, jumpBackAddress, options.Behaviour));

            Align();
            nuint originalStubAddr = CurrentAddress();
            bytes.AddRange(patcher.Encode(originalStubAddr, null, jumpBackAddress));

            // Make Jump to Entry, Original Stub
            Align();
            nuint entryStubAddr = CurrentAddress();
            byte[] jmpToOriginal = Utilities.AssembleRelativeJump(entryStubAddr, originalStubAddr, _is64Bit);
            byte[] jmpToHook = Utilities.AssembleRelativeJump(entryStubAddr, hookStubAddr, _is64Bit);

            // Make Entry Stub, with room for either jump.
            bytes.AddRange(jmpToHook);
            for (int x = jmpToHook.Length; x < jmpToOriginal.Length; x++)
                bytes.Add(0xCC);

            // Make Disable/Enable
            _disableHookPatch = new Patch(entryStubAddr, jmpToOriginal);
            _enableHookPatch = new Patch(entryStubAddr, jmpToHook);

            // Make Hook Enabler
            var jumpOpcodes = options.PreferRelativeJump
                ? Utilities.AssembleRelativeJump(functionAddress, entryStubAddr, _is64Bit).ToList()
                : Utilities.AssembleAbsoluteJump(entryStubAddr, _is64Bit).ToList();
            Utilities.FillArrayUntilSize<byte>(jumpOpcodes, 0x90, options.hookLength);
            _activateHookPatch = new Patch(functionAddress, jumpOpcodes.ToArray());
            return bytes.ToArray();
        }

        private byte[] MakeHookStub(IcedPatcher patcher, byte[] asmCode, nuint stubAddress, nuint jumpBackAddress, AsmHookBehaviour behaviour)
        {
            // The jump back is encoded together with the code before it, so that any data Iced adds goes after the jump.
            switch (behaviour)
            {
                case AsmHookBehaviour.ExecuteFirst:
                    return asmCode.Concat(patcher.Encode(stubAddress + (nuint)asmCode.Length, null, jumpBackAddress)).ToArray();

                case AsmHookBehaviour.ExecuteAfter:
                    return patcher.Encode(stubAddress, asmCode, jumpBackAddress);

                case AsmHookBehaviour.DoNotExecuteOriginal:
                    return asmCode.Concat(IcedPatcher.EncodeJump(_is64Bit, stubAddress + (nuint)asmCode.Length, jumpBackAddress)).ToArray();

                default:
                    throw new ArgumentOutOfRangeException(nameof(behaviour), behaviour, null);
            }
        }

        /* User Functionality */

        /// <inheritdoc />
        public IAsmHook Activate()
        {
            if (_activated) 
                return this;
            
            _activated = true;
            _activateHookPatch.Apply();
            _enableHookPatch.ApplyUnsafe();

            if (_otherHookPatches == null) 
                return this;
            
            foreach (var hookPatch in _otherHookPatches)
                hookPatch.Apply();

            return this;
        }

        /// <inheritdoc />
        public void Enable()
        {
            _enableHookPatch.ApplyUnsafe();
            IsEnabled = true;
        }

        /// <inheritdoc />
        public void Disable()
        {
            _disableHookPatch.ApplyUnsafe();
            IsEnabled = false;
        }
    }
}
