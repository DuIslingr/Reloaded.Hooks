using System;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Hooks.Tools;
using Reloaded.Memory.Interfaces;
using Xunit;

namespace Reloaded.Hooks.Tests.X64
{
    /// <summary>
    /// Hooks functions that another (non Reloaded) hook already patched with `jmp rel32`.
    /// That hook runs its own code and jumps back into the bytes our hook overwrites,
    /// so the jump back has to be redirected to a copy of those bytes.
    /// </summary>
    public class StackedForeignHookTest
    {
        [Function(CallingConventions.Microsoft)]
        public delegate int CalculateFunction(int a, int b);

        [Function(CallingConventions.Microsoft)]
        [FunctionHookOptions(SearchInModules = true, VerifyJumpTargetsModule = true)]
        public delegate int CalculateWithModuleChecksFunction(int a, int b);

        private const int ForeignHookAddition = 1000;
        private const int OurHookAddition     = 1;

        private IHook<CalculateFunction> _hook;
        private IHook<CalculateWithModuleChecksFunction> _moduleChecksHook;
        private readonly Assembler.Assembler _assembler = Utilities.Assembler;

        [Fact]
        public void RelocatesOverwrittenRipRelativeInstruction()
        {
            // The foreign hook returns to an instruction reading memory relative to RIP.
            // It must still read the same memory when run from somewhere else.
            AssertStackedHook(MakeRipRelativeFunction(), 5, (a, b) => a + b + 100 + ForeignHookAddition);
        }

        [Fact]
        public void ModuleOptionsTreatJumpsOutsideModulesAsHooks()
        {
            // Neither function nor foreign hook is in a module, so the module checks find nothing and the hook is handled as usual.
            var function = MakeRipRelativeFunction();
            InstallForeignHook(function, 5);
            var calculate = ReloadedHooks.Instance.CreateWrapper<CalculateFunction>((long)function, out _);

            int HookFunction(int a, int b) => _moduleChecksHook.OriginalFunction(a, b) + OurHookAddition;
            _moduleChecksHook = ReloadedHooks.Instance.CreateHook<CalculateWithModuleChecksFunction>(HookFunction, (long)function).Activate();

            Assert.Equal(3 + 4 + 100 + ForeignHookAddition + OurHookAddition, calculate(3, 4));
        }

        private nuint MakeRipRelativeFunction()
        {
            nuint constant = Utilities.WritePointer(100);
            return AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ecx", "add eax, edx", "nop",  // 5 bytes replaced by the foreign hook
                $"add eax, dword [{constant}]",         // RIP relative
                "ret"
            });
        }

        [Fact]
        public void JumpsBackToTheSameOverwrittenInstruction()
        {
            // The foreign hook returns past `xchg`, to the second instruction we overwrite.
            var function = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ecx", "add eax, edx", "nop",  // 5 bytes replaced by the foreign hook
                "xchg eax, ecx",                        // skipped by the foreign hook
                "inc eax",
                "add eax, 100",
                "ret"
            });

            AssertStackedHook(function, 6, (a, b) => a + b + ForeignHookAddition + 1 + 100);
        }

        [Fact]
        public void JumpsBackToShortBranchExpandedByRelocation()
        {
            // `jecxz` only has an 8 bit displacement, so its copy, placed after the padding, can't reach `skip`
            // and is expanded into several instructions.
            var function = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ecx", "add eax, edx", "nop",  // 5 bytes replaced by the foreign hook
                "jecxz skip",
                "add eax, 10",
                "skip:",
                "add eax, 100",
                "ret",
                "times 256 int3"
            });

            AssertStackedHook(function, 5, (a, b) => a + b + ForeignHookAddition + (a == 0 ? 100 : 110));
        }

        [Fact]
        public void LeavesJumpBackToEndOfOverwrittenCodeAlone()
        {
            // The foreign hook returns to the first instruction we don't overwrite, skipping `add eax, 10`.
            var function = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ecx", "add eax, edx", "nop",  // 5 bytes replaced by the foreign hook
                "add eax, 10",                          // skipped by the foreign hook
                "add eax, 100",
                "ret"
            });

            AssertStackedHook(function, 8, (a, b) => a + b + ForeignHookAddition + 100);
        }

        /// <summary>
        /// Installs a foreign hook at <paramref name="function"/> which adds <see cref="ForeignHookAddition"/>
        /// and returns to <paramref name="function"/> + <paramref name="returnOffset"/>, then hooks the function with Reloaded.Hooks.
        /// </summary>
        private void AssertStackedHook(nuint function, int returnOffset, Func<int, int, int> expectedWithForeignHook)
        {
            InstallForeignHook(function, returnOffset);

            var calculate = ReloadedHooks.Instance.CreateWrapper<CalculateFunction>((long)function, out _);
            Assert.Equal(expectedWithForeignHook(3, 4), calculate(3, 4));

            int HookFunction(int a, int b) => _hook.OriginalFunction(a, b) + OurHookAddition;
            _hook = ReloadedHooks.Instance.CreateHook<CalculateFunction>(HookFunction, (long)function).Activate();

            for (int x = 0; x < 20; x++)
            for (int y = 1; y < 20; y++)
                Assert.Equal(expectedWithForeignHook(x, y) + OurHookAddition, calculate(x, y));

            // Calling the original function goes through the foreign hook too.
            Assert.Equal(expectedWithForeignHook(5, 6), _hook.OriginalFunction(5, 6));
        }

        private void InstallForeignHook(nuint function, int returnOffset)
        {
            // Foreign hook: redo the 5 bytes it replaces, add a constant, and jump back.
            var foreignHook = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ecx", "add eax, edx",
                $"add eax, {ForeignHookAddition}",
                $"db 0xE9", $"dd {(long)function + returnOffset} - ($ + 4)" // jmp rel32
            });

            var jumpToForeignHook = new byte[5];
            jumpToForeignHook[0] = 0xE9;
            BitConverter.GetBytes((int)((long)foreignHook - ((long)function + 5))).CopyTo(jumpToForeignHook, 1);
            Reloaded.Memory.Memory.Instance.SafeWrite(function, jumpToForeignHook);
        }

        private nuint AddCode(Func<nuint, string[]> assemble)
        {
            var buffer  = Utilities.FindOrCreateBufferInRange(64, 1, int.MaxValue, 16);
            nuint address = 0;
            return buffer.ExecuteWithLock(() =>
            {
                buffer.SetAlignment(16);
                address = buffer.Properties.WritePointer;
                return buffer.Add(_assembler.Assemble(assemble(address)), 1);
            });
        }
    }
}
