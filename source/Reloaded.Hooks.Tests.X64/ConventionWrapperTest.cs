using System;
using System.Runtime.InteropServices;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Hooks.Tools;
using Xunit;
using X86Attribute = Reloaded.Hooks.Definitions.X86.FunctionAttribute;

namespace Reloaded.Hooks.Tests.X64
{
    /// <summary>
    /// Wrappers between the Microsoft convention and custom conventions.
    /// </summary>
    public class ConventionWrapperTest
    {
        [Function(new[] { FunctionAttribute.Register.rdi, FunctionAttribute.Register.rsi }, FunctionAttribute.Register.rbx, false)]
        public delegate int ReturnsInRbxFunction(int a, int b);

        [Function(new[] { FunctionAttribute.Register.rbp, FunctionAttribute.Register.rsi }, FunctionAttribute.Register.rax, false)]
        public delegate int TakesRbpFunction(int a, int b);

        [Function(CallingConventions.SystemV)]
        public delegate int SystemVAddFunction(int a, int b);

        [Function(CallingConventions.Microsoft)]
        public delegate long CallAndReadXmm6Function(IntPtr function);

        private IHook<ReturnsInRbxFunction> _returnsInRbxHook;
        private IHook<TakesRbpFunction> _takesRbpHook;

        [Fact]
        public void HookReturnsValueInCalleeSavedRegister()
        {
            // rbx is in the default list of registers the function preserves, but here it also holds the result.
            var function = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov ebx, edi", "add ebx, esi", "ret",
                "nop", "nop", "nop", "nop", "nop", "nop", "nop", "nop"
            });

            var add = ReloadedHooks.Instance.CreateWrapper<ReturnsInRbxFunction>((long)function, out _);
            Assert.Equal(7, add(3, 4));

            int HookFunction(int a, int b) => _returnsInRbxHook.OriginalFunction(a, b) + 1000;
            _returnsInRbxHook = ReloadedHooks.Instance.CreateHook<ReturnsInRbxFunction>(HookFunction, (long)function).Activate();

            for (int x = 0; x < 20; x++)
                Assert.Equal(x + 4 + 1000, add(x, 4));
        }

        [Fact]
        public void HookReceivesParameterPassedInRbp()
        {
            var function = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "mov eax, ebp", "add eax, esi", "ret",
                "nop", "nop", "nop", "nop", "nop", "nop", "nop", "nop"
            });

            var add = ReloadedHooks.Instance.CreateWrapper<TakesRbpFunction>((long)function, out _);
            Assert.Equal(7, add(3, 4));

            int HookFunction(int a, int b) => _takesRbpHook.OriginalFunction(a, b) + (a * 1000);
            _takesRbpHook = ReloadedHooks.Instance.CreateHook<TakesRbpFunction>(HookFunction, (long)function).Activate();

            for (int x = 0; x < 20; x++)
                Assert.Equal(x + 4 + (x * 1000), add(x, 4));
        }

        [Fact]
        public void WrapperPreservesNonVolatileXmmRegisters()
        {
            // SystemV treats every XMM register as scratch; Microsoft x64 callers expect XMM6-XMM15 to survive a call.
            var systemVFunction = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "pxor xmm6, xmm6", "pxor xmm15, xmm15",
                "mov eax, edi", "add eax, esi", "ret"
            });

            var add = ReloadedHooks.Instance.CreateWrapper<SystemVAddFunction>((long)systemVFunction, out IntPtr wrapperAddress);
            Assert.Equal(7, add(3, 4));

            // Microsoft convention caller: puts a value in xmm6, calls the wrapper and returns xmm6.
            const long marker = 0x1122334455667788;
            var caller = AddCode(address => new[]
            {
                "use64", $"org {address}",
                "sub rsp, 56",
                "movdqu [rsp + 32], xmm6",
                $"mov rax, {marker}",
                "movq xmm6, rax",
                "mov rax, rcx",
                "mov ecx, 3",
                "mov edx, 4",
                "call rax",
                "movq rax, xmm6",
                "movdqu xmm6, [rsp + 32]",
                "add rsp, 56",
                "ret"
            });

            var callAndReadXmm6 = ReloadedHooks.Instance.CreateWrapper<CallAndReadXmm6Function>((long)caller, out _);
            Assert.Equal(marker, callAndReadXmm6(wrapperAddress));
        }

        [Fact]
        public void X86ReservedStackSpaceIsPartOfConvention()
        {
            var cdeclWithReservedSpace = new X86Attribute(new X86Attribute.Register[0], X86Attribute.Register.eax, X86Attribute.StackCleanup.Caller, 16);

            Assert.False(cdeclWithReservedSpace.Equals(X86Attribute.Cdecl));
            Assert.False(cdeclWithReservedSpace.IsEquivalent(new UnmanagedFunctionPointerAttribute(CallingConvention.Cdecl)));
            Assert.True(new X86Attribute(new X86Attribute.Register[0], X86Attribute.Register.eax, X86Attribute.StackCleanup.Caller).Equals(X86Attribute.Cdecl));
        }

        [Fact]
        public void X86FastcallIsCalleeCleanup()
        {
            Assert.Equal(X86Attribute.StackCleanup.Callee, X86Attribute.Fastcall.Cleanup);
        }

        private static nuint AddCode(Func<nuint, string[]> assemble)
        {
            var buffer = Utilities.FindOrCreateBufferInRange(128, 1, int.MaxValue, 16);
            return buffer.ExecuteWithLock(() =>
            {
                buffer.SetAlignment(16);
                return buffer.Add(Utilities.Assembler.Assemble(assemble(buffer.Properties.WritePointer)), 1);
            });
        }
    }
}
