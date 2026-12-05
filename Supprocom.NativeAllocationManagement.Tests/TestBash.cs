namespace Supprocom.NativeAllocationManagement.Tests;

// The bash that tests start. validate.sh passes its own as NAM_BASH: on Windows a bare "bash"
// resolves to System32's WSL launcher before PATH is searched.
internal static class TestBash
{
    internal static string Path => Environment.GetEnvironmentVariable("NAM_BASH") is { Length: > 0 } bash ? bash : "bash";
}
