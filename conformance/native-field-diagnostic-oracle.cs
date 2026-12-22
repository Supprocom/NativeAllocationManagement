using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Conformance;

// Test-only comparison of every public property of a snapshot with an
// independent expectation. Also compiles in a packaged-library consumer.
internal static class NativeFieldDiagnosticOracle
{
    internal static void Verify<TActual, TExpected>(TActual actual, TExpected expected, string stage)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        PropertyInfo[] actualFields = typeof(TActual).GetProperties(flags)
            .Where(static property => property.GetCustomAttribute<ObsoleteAttribute>()?.IsError != true)
            .ToArray();
        PropertyInfo[] expectedFields = typeof(TExpected).GetProperties(flags);
        if (actualFields.Length != expectedFields.Length) throw new InvalidOperationException($"{stage}: property set differs.");
        foreach (PropertyInfo field in actualFields)
        {
            PropertyInfo? expectedField = typeof(TExpected).GetProperty(field.Name, flags);
            if (expectedField is null || expectedField.PropertyType != field.PropertyType
                || !Equals(field.GetValue(actual), expectedField.GetValue(expected)))
                throw new InvalidOperationException($"{stage}: {field.Name} was {field.GetValue(actual)}, expected {expectedField?.GetValue(expected)}.");
        }
    }
}
