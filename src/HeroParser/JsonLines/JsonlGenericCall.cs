using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace HeroParser.JsonLines;

/// <summary>Calls private generic methods of an object with type arguments known only at run time.</summary>
/// <param name="target">The object.</param>
/// <param name="type">Its type, which tells the trimmer to keep the methods.</param>
internal readonly struct JsonlGenericCall(
    object target, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicMethods)] Type type)
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicMethods)]
    private readonly Type type = type;

    /// <summary>Calls the method and returns its result.</summary>
    [RequiresDynamicCode("Calls a generic method with type arguments known only at run time.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The called methods put no trimming requirements on their type arguments.")]
    public object? Invoke(string method, Type[] typeArguments, params object?[] arguments)
        => type
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeArguments)
            .Invoke(target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
}
