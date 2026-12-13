using System;
using System.Collections.Generic;

namespace Reloaded.Hooks.Internal.Testing
{
    /// <summary>
    /// [TESTING USE ONLY]
    /// </summary>
    public static class FunctionPatcherTesting
    {
        /// <summary>
        /// [TESTING USE ONLY]
        /// </summary>
        public static List<Patch> PatchJumpTargets(FunctionPatcher patcher, AddressRange searchRange, AddressRange jumpTargetRange, nuint newJmpTarget)
        {
            return patcher.PatchJumpTargets(searchRange, jumpTargetRange.StartPointer, target => jumpTargetRange.Contains(target) ? newJmpTarget : (nuint?)null);
        }

        /// <summary>
        /// [TESTING USE ONLY]
        /// </summary>
        public static void GetSearchRange(FunctionPatcher patcher, ref nuint searchPointer, out nuint searchLength)
        {
            patcher.GetSearchRange(ref searchPointer, out searchLength);
        }
    }
}
