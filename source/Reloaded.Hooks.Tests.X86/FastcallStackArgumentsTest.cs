using System;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X86;
using Reloaded.Hooks.Tools;
using Xunit;

namespace Reloaded.Hooks.Tests.X86
{
    /// <summary>
    /// Fastcall functions with arguments on the stack. The called function pops them (`ret 4`).
    /// </summary>
    public class FastcallStackArgumentsTest
    {
        [Function(CallingConventions.Fastcall)]
        public delegate int AddThreeFunction(int a, int b, int c);

        private static IHook<AddThreeFunction> _hook;
        private readonly nuint _addThree;

        public FastcallStackArgumentsTest()
        {
            var buffer = Utilities.FindOrCreateBufferInRange(64, 1, int.MaxValue, 16);
            _addThree = buffer.ExecuteWithLock(() =>
            {
                buffer.SetAlignment(16);
                return buffer.Add(Utilities.Assembler.Assemble(new[]
                {
                    "use32",
                    "mov eax, ecx",
                    "add eax, edx",
                    "add eax, [esp + 4]",
                    "ret 4",
                    "nop", "nop", "nop", "nop", "nop", "nop", "nop", "nop"
                }), 1);
            });
        }

        [Fact]
        public void CallThroughWrapper()
        {
            var addThree = ReloadedHooks.Instance.CreateWrapper<AddThreeFunction>((long)_addThree, out _);
            for (int x = 0; x < 100; x++)
                Assert.Equal(x + 2 + 3, addThree(x, 2, 3));
        }

        [Fact]
        public void CallHookedFunction()
        {
            var addThree = ReloadedHooks.Instance.CreateWrapper<AddThreeFunction>((long)_addThree, out _);

            int HookFunction(int a, int b, int c) => _hook.OriginalFunction(a, b, c) * 2;
            _hook = ReloadedHooks.Instance.CreateHook<AddThreeFunction>(HookFunction, (long)_addThree).Activate();

            for (int x = 0; x < 100; x++)
                Assert.Equal((x + 2 + 3) * 2, addThree(x, 2, 3));
        }
    }
}
