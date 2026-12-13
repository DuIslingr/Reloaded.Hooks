using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X86;
using Reloaded.Hooks.Tools;
using Xunit;

namespace Reloaded.Hooks.Tests.X86
{
    /// <summary>
    /// Fastcall functions whose arguments all fit in ecx/edx, so nothing is on the stack and they return with a plain `ret`.
    /// </summary>
    public class FastcallRegisterOnlyTest
    {
        [Function(CallingConventions.Fastcall)]
        public delegate int AddOneFunction(int a);

        [Function(CallingConventions.Fastcall)]
        public delegate int GetFortyTwoFunction();

        private static IHook<AddOneFunction> _addOneHook;
        private static IHook<GetFortyTwoFunction> _getFortyTwoHook;

        [Fact]
        public void HookWithOneParameter()
        {
            var address = Assemble("mov eax, ecx", "add eax, 1", "ret");
            var addOne = ReloadedHooks.Instance.CreateWrapper<AddOneFunction>((long)address, out _);

            int HookFunction(int a) => _addOneHook.OriginalFunction(a) * 2;
            _addOneHook = ReloadedHooks.Instance.CreateHook<AddOneFunction>(HookFunction, (long)address).Activate();

            for (int x = 0; x < 100; x++)
                Assert.Equal((x + 1) * 2, addOne(x));
        }

        [Fact]
        public void HookWithNoParameters()
        {
            var address = Assemble("mov eax, 42", "ret");
            var getFortyTwo = ReloadedHooks.Instance.CreateWrapper<GetFortyTwoFunction>((long)address, out _);

            int HookFunction() => _getFortyTwoHook.OriginalFunction() + 1;
            _getFortyTwoHook = ReloadedHooks.Instance.CreateHook<GetFortyTwoFunction>(HookFunction, (long)address).Activate();

            for (int x = 0; x < 100; x++)
                Assert.Equal(43, getFortyTwo());
        }

        private static nuint Assemble(params string[] code)
        {
            var buffer = Utilities.FindOrCreateBufferInRange(64, 1, int.MaxValue, 16);
            return buffer.ExecuteWithLock(() =>
            {
                buffer.SetAlignment(16);
                var lines = new string[code.Length + 9];
                lines[0] = "use32";
                code.CopyTo(lines, 1);
                for (int x = code.Length + 1; x < lines.Length; x++)
                    lines[x] = "nop"; // Room for the hook's jump.

                return buffer.Add(Utilities.Assembler.Assemble(lines), 1);
            });
        }
    }
}
