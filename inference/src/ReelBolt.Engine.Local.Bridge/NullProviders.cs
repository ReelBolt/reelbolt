using System.Reflection;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Engine.Local.Bridge;

internal sealed class NullTranscriptionClientFactory : ITranscriptionClientFactory
{
    public ITranscriptionClient Get(ResolvedTranscriptionProvider provider) =>
        throw new InvalidOperationException("No transcription provider exists on the local engine.");
}

internal class NullProviderResolverProxy : DispatchProxy
{
    public static IInferenceProviderResolver Create() => DispatchProxy.Create<IInferenceProviderResolver, NullProviderResolverProxy>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var returnType = targetMethod!.ReturnType;
        if (returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = returnType.GetGenericArguments()[0];
            var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
            return fromResult.Invoke(null, [inner.IsValueType ? Activator.CreateInstance(inner) : null]);
        }

        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
