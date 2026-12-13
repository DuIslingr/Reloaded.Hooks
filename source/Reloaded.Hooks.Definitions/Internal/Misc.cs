using System;

namespace Reloaded.Hooks.Definitions.Internal
{
    /// <summary>
    /// Miscellaneous Functions
    /// </summary>
    public class Misc
    {
        /// <summary>
        /// Attempts to find a given attribute for a given generic type
        /// </summary>
        public static bool TryGetAttribute<TType, TAttribute>(out TAttribute result) where TAttribute : class
        {
            result = AttributeCache<TType, TAttribute>.Value;
            return result != null;
        }

        /// <summary>
        /// Looks up each attribute of each type once, because GetCustomAttributes creates every attribute of the type on each call.
        /// </summary>
        private static class AttributeCache<TType, TAttribute> where TAttribute : class
        {
            internal static readonly TAttribute Value = Find();

            private static TAttribute Find()
            {
                foreach (Attribute attribute in typeof(TType).GetCustomAttributes(false))
                {
                    if (attribute.GetType() == typeof(TAttribute))
                        return attribute as TAttribute;
                }

                return null;
            }
        }

        /// <summary>
        /// Attempts to find a given attribute for a given generic type.
        /// </summary>
        public static TAttribute TryGetAttributeOrDefault<TType, TAttribute>() where TAttribute : class
        {
            if (TryGetAttribute<TType, TAttribute>(out var result))
                return result;

            return default;
        }
    }
}
