using System;
using System.Reflection;
using Xunit.Sdk;

[assembly: ReelBolt.WorkflowEngine.Tests.NoteExecutedClass]

namespace ReelBolt.WorkflowEngine.Tests;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class NoteExecutedClassAttribute : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest)
    {
        PlanEquivalence.NoteExecuted(methodUnderTest.DeclaringType!.Name, methodUnderTest.Name);
    }
}
