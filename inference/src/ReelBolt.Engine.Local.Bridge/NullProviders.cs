using System.Reflection;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Engine.Local.Bridge;

internal sealed class NoTranscriptionClientFactory : ITranscriptionClientFactory
{
    public ITranscriptionClient Get(ResolvedTranscriptionProvider provider) =>
        throw new InvalidOperationException("No transcription provider is configured.");
}

internal class NullProviderResolverProxy : DispatchProxy
{
    private ResolvedTranscriptionProvider? _transcription;

    public static IInferenceProviderResolver Create(ResolvedTranscriptionProvider? transcription = null)
    {
        var proxy = DispatchProxy.Create<IInferenceProviderResolver, NullProviderResolverProxy>();
        ((NullProviderResolverProxy)(object)proxy)._transcription = transcription;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IInferenceProviderResolver.ResolveTranscriptionAsync))
        {
            return Task.FromResult(_transcription);
        }

        var returnType = targetMethod.ReturnType;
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
