using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Supprocom.NativeAllocationManagement.Tests;

// Marks a class that only compiles and analyzes text, or only drives other processes: it shares no
// process-wide state with any other test, so its tests run beside those of the other marked classes.
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class ParallelTestsAttribute : Attribute;

// Every class that is neither marked nor in a named collection.
[CollectionDefinition(Name, DisableParallelization = true)]
#pragma warning disable CA1515 // xUnit requires collection-definition classes to be public.
public sealed class SerialTestsGroup
#pragma warning restore CA1515
{
    internal const string Name = "Serial tests";
}

// A marked class gets its own collection, a class with [Collection] keeps it, and all others share
// SerialTestsGroup. xUnit runs the parallel collections first and then the others one at a time.
#pragma warning disable CA1515 // xUnit creates the factory by its name.
public sealed class SideBySideCollectionFactory : IXunitTestCollectionFactory
#pragma warning restore CA1515
{
    private readonly CollectionPerClassTestCollectionFactory _perClass;
    private readonly TestCollection _serial;

    public SideBySideCollectionFactory(ITestAssembly testAssembly, IMessageSink diagnosticMessageSink)
    {
        _perClass = new CollectionPerClassTestCollectionFactory(testAssembly, diagnosticMessageSink);
        _serial = new TestCollection(testAssembly, Reflector.Wrap(typeof(SerialTestsGroup)), SerialTestsGroup.Name);
    }

    public string DisplayName => "side-by-side marked classes";

    public ITestCollection Get(ITypeInfo testClass)
    {
        ArgumentNullException.ThrowIfNull(testClass);
        bool ownOrNamed =
            testClass.GetCustomAttributes(typeof(ParallelTestsAttribute).AssemblyQualifiedName).Any()
            || testClass.GetCustomAttributes(typeof(CollectionAttribute).AssemblyQualifiedName).Any();
        return ownOrNamed ? _perClass.Get(testClass) : _serial;
    }
}
