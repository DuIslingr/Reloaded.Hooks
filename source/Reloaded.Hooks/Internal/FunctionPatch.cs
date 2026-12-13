using System.Collections.Generic;
using Iced.Intel;

namespace Reloaded.Hooks.Internal
{
    /// <summary>
    /// Contains a "patched" version of the start of a given native function
    /// as well as a list of patches to apply when hooking function that was "patched".
    /// </summary>
    public class FunctionPatch
    {
        public   List<byte>  NewFunction { get; private set; }
        public   List<Patch> Patches;

        /// <summary>
        /// The instructions of <see cref="NewFunction"/>, each with the address it had in the original function.
        /// </summary>
        internal List<Instruction> NewInstructions { get; } = new List<Instruction>();

        public FunctionPatch()
        {
            NewFunction = new List<byte>();
            Patches  = new List<Patch>();
        }
    }
}
