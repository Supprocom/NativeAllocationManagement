using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Analyzers;

internal static class NativeAllocationDiagnosticDescriptors
{
    internal static readonly DiagnosticDescriptor OwnerAlias = Create(
        "NAM1001",
        "Native owner alias is not permitted",
        "Native owner '{0}' cannot be aliased to '{1}'. A local owner has one ownership binding; retain field ownership only through the declaring field.");

    internal static readonly DiagnosticDescriptor HandleAlias = Create(
        "NAM1002",
        "Owner-derived handle cannot be copied",
        "Owner-derived value '{0}' cannot be copied to '{1}'. Use its bounded Access or Read callback instead of creating a second owner-shaped name.");

    // Same rule as HandleAlias; "using (lease)" over an existing value disposes a compiler-made copy.
    internal static readonly DiagnosticDescriptor HandleUsingCopy = Create(
        "NAM1002",
        "Owner-derived handle cannot be copied",
        "Owner-derived value '{0}' is disposed through a hidden copy made by this using statement, and '{0}' stays in scope after it as a stale handle. Declare the value in the using statement (using var {0} = ...) or call {0}.Dispose().");

    internal static readonly DiagnosticDescriptor LifetimeEscape = Create(
        "NAM1003",
        "Native ownership must end before lexical exit",
        "Native value '{0}' remains active when its lexical lifetime ends. Dispose the pooled lease or complete a whole-generation return on every exit path.");

    internal static readonly DiagnosticDescriptor ReturnedHandle = Create(
        "NAM1004",
        "Native value belongs to a returned generation",
        "Native value '{0}' belongs to a returned generation and cannot be used by '{1}'. A later LeaseFromMemory never revives old values.");

    internal static readonly DiagnosticDescriptor ScopedLifecycle = Create(
        "NAM1005",
        "Using-owner lifecycle is automatic",
        "'{0}' cannot call '{1}' inside a using-owner scope. The generated cleanup owns this lifecycle boundary.");

    internal static readonly DiagnosticDescriptor RegionMustBeUsing = Create(
        "NAM1006",
        "Region construction must be lexical",
        "NativeRegion '{0}' must be the direct resource of a using statement or using declaration. A region is a non-transferable lexical allocation boundary.");

    // Same rule as RegionMustBeUsing, worded for NativeConcurrentScope.
    internal static readonly DiagnosticDescriptor ScopeMustBeUsing = Create(
        "NAM1006",
        "Scope construction must be lexical",
        "NativeConcurrentScope '{0}' must be the direct resource of a using statement or using declaration. A scope is a non-transferable lexical lifetime for its leases.");

    internal static readonly DiagnosticDescriptor GenerationReturnLiveValue = Create(
        "NAM1007",
        "Native return has live generation state",
        "{0}.{1} cannot end the current native generation while '{2}' remains live. {3}");

    internal static readonly DiagnosticDescriptor InvalidLifecycle = Create(
        "NAM1009",
        "Native owner lifecycle transition is invalid",
        "'{0}' cannot call '{1}' in its current generation state. Return a current generation before LeaseFromMemory and do not use returned values.");

    internal static readonly DiagnosticDescriptor AcrossAsync = Create(
        "NAM1011",
        "Native value cannot cross an asynchronous boundary",
        "Native value '{0}' cannot remain active across await or yield. Finish the bounded operation before the continuation boundary.");

    internal static readonly DiagnosticDescriptor LocalEscape = Create(
        "NAM1012",
        "Region-local value escapes its region",
        "Region-local value '{0}' cannot be assigned to '{1}'. The destination can outlive the NativeRegion; copy the required data into independently owned managed storage.");

    internal static readonly DiagnosticDescriptor PooledEscape = Create(
        "NAM1013",
        "Pooled value escapes its owner",
        "Pooled value '{0}' cannot escape to '{1}'. Keep the root lexical and use Access or Read for bounded helper calls.");

    internal static readonly DiagnosticDescriptor FieldDisposal = Create(
        "NAM1015",
        "Deterministic field pool requires disposal",
        "Field pool '{0}' uses NativeMemoryReturn.Free but its containing type does not expose a recognized IDisposable release path for that exact field.");

    internal static readonly DiagnosticDescriptor UnknownCall = Create(
        "NAM1016",
        "Pooled value crosses an unknown call",
        "Pooled value '{0}' cannot cross call '{1}'. The called API does not prove that it is non-retaining; pass copied managed data or invoke a span-based helper inside Access or Read.");

    internal static readonly DiagnosticDescriptor DeferredReturnLiveValue = Create(
        "NAM1017",
        "Deferred pool return has live generation state",
        "{0}.{1} ends its current pool generation while '{2}' is still live. {3}",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor ScopedAcquisitionEscape = Create(
        "NAM1018",
        "Scoped acquisition must initialize a scoped local",
        "Scoped acquisition '{0}' must directly initialize a scoped local. It cannot be returned, passed, discarded, stored, aggregated, or hidden behind a helper.");

    internal static readonly DiagnosticDescriptor OrdinaryAcquisitionScopedWarning = Create(
        "NAM1019",
        "Ordinary native acquisition does not recycle scoped storage",
        "'{0}' is a scoped local initialized by an ordinary native acquisition. Use the matching scoped acquisition when scoped recycling is intended.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor MissingScopedCompletion = Create(
        "NAM1020",
        "Scoped native storage is not recycled on every exit",
        "Scoped allocations from '{0}' leave this lexical region without a proven RecycleScoped completion. Place the same operation after the scope or in finally.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor TransferAlias = Create(
        "NAM1021",
        "Transfer ownership cannot be copied",
        "Native ownership value '{0}' cannot be copied to '{1}'. Use the matching destructive Move for unique ownership, or an explicit share, observer or upgrade operation for independent shared ownership.");

    internal static readonly DiagnosticDescriptor InactiveTransferUse = Create(
        "NAM1022",
        "Inactive transfer cannot be used",
        "Native transfer '{0}' cannot run '{1}' because its ownership is {2}.");

    internal static readonly DiagnosticDescriptor InvalidTransferMove = Create(
        "NAM1023",
        "Transfer move requires active ownership",
        "The destructive ownership operation cannot consume '{0}' because its ownership is {1}.");

    internal static readonly DiagnosticDescriptor TransferViewEscape = Create(
        "NAM1024",
        "Native transfer view cannot escape",
        "Callback view '{0}' cannot escape through '{1}'. Use it only during its bounded synchronous initializer, Access or Read callback.");

    internal static readonly DiagnosticDescriptor TransferLifetime = Create(
        "NAM1025",
        "Transfer ownership must end",
        "Native transfer '{0}' remains active at lexical exit. Dispose it or move ownership before exit.");

    internal static readonly DiagnosticDescriptor TransferAcquisitionEscape = Create(
        "NAM1026",
        "Transfer acquisition requires a local source",
        "'{0}' must initialize a local native ownership capability. Destructively move a unique local before storage, return or channel transfer; use explicit shared acquisition for independent shared ownership.");

    internal static readonly DiagnosticDescriptor UnsupportedTransferParameter = Create(
        "NAM1027",
        "Transfer parameter must own its value",
        "Native transfer parameter '{0}' uses '{1}'. Use a by-value owner, and borrow only through Access or Read callback views.");

    internal static readonly DiagnosticDescriptor BuilderAlias = Create(
        "NAM1028",
        "Native builder ownership cannot be copied",
        "Native builder '{0}' owns unpublished storage. Keep one local binding instead of copying it to '{1}'.");

    internal static readonly DiagnosticDescriptor InactiveBuilderUse = Create(
        "NAM1029",
        "Inactive native builder cannot be used",
        "Native builder '{0}' cannot run '{1}' because its ownership is {2}.");

    internal static readonly DiagnosticDescriptor InvalidBuilderCompletion = Create(
        "NAM1030",
        "Native builder completion requires active ownership",
        "NativeBuilder<T>.Complete cannot complete '{0}' because its ownership is {1}.");

    internal static readonly DiagnosticDescriptor BuilderLifetime = Create(
        "NAM1031",
        "Native builder ownership must end",
        "Native builder '{0}' remains active at lexical exit. Complete or dispose it before exit.");

    internal static readonly DiagnosticDescriptor BuilderAcquisitionEscape = Create(
        "NAM1032",
        "Native builder acquisition requires one local owner",
        "'{0}' must directly initialize a local NativeBuilder<T>. It cannot be returned, passed, discarded, stored, or aggregated.");

    internal static readonly DiagnosticDescriptor UnsupportedBuilderParameter = Create(
        "NAM1033",
        "Native builder parameter is not permitted",
        "Native builder parameter '{0}' creates an ownership alias. Keep the builder in its declaring method and publish one NativeTransfer<T>.");

    internal static readonly DiagnosticDescriptor BuilderCompletionEscape = Create(
        "NAM1034",
        "Native builder completion requires a typed transfer destination",
        "NativeBuilder<T>.Complete for '{0}' must publish directly to an exact NativeTransfer<T> destination.");

    internal static readonly DiagnosticDescriptor WorkspaceAlias = Create(
        "NAM1036",
        "Native workspace ownership cannot be copied",
        "Native workspace '{0}' owns one persistent range. Keep one local or proven worker field instead of copying it to '{1}'.");

    internal static readonly DiagnosticDescriptor InactiveWorkspaceUse = Create(
        "NAM1037",
        "Native workspace operation requires active authority",
        "Native workspace '{0}' cannot run '{1}' because its authority is {2}.");

    internal static readonly DiagnosticDescriptor WorkspaceLifetime = Create(
        "NAM1038",
        "Native workspace ownership must end",
        "Native workspace '{0}' remains active at lexical exit. Dispose it before exit.");

    internal static readonly DiagnosticDescriptor WorkspaceAcquisitionEscape = Create(
        "NAM1039",
        "Native workspace acquisition requires one proven owner",
        "'{0}' must directly initialize one local or one private readonly field in a sealed deterministic owner. It cannot escape that owner.");

    internal static readonly DiagnosticDescriptor UnsupportedWorkspaceParameter = Create(
        "NAM1040",
        "Native workspace parameter must be a scoped read-only borrow",
        "Native workspace parameter '{0}' is passed {1}. Use scoped in for a bounded borrow, or keep ownership in the declaring method.");

    internal static readonly DiagnosticDescriptor ManagedAllocationInRegion = Create(
        "NAM1035",
        "NativeRegion scope has a managed allocation",
        "Managed allocation '{0}' occurs at '{1}' in NativeRegion scope '{2}'. The allocation source is '{3}'.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor AnalyzerMissing = Create(
        "NAM9001",
        "Bundled analyzer is required",
        "Supprocom.NativeAllocationManagement requires its bundled analyzer asset. Restore the package with analyzer assets enabled.");

    internal static readonly DiagnosticDescriptor PreparedAcquisitionGuard = Create(
        "NAM1050",
        "Prepared lease requires a successful acquisition guard",
        "Native value '{0}' is not proven initialized by a successful prepared acquisition and cannot be used by '{1}'. Guard the acquisition result before using or disposing its output.",
        helpLinkUri: "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/NAM1050.md");

    internal static ImmutableArray<DiagnosticDescriptor> All { get; } = ImmutableArray.Create(
        OwnerAlias,
        HandleAlias,
        HandleUsingCopy,
        LifetimeEscape,
        ReturnedHandle,
        ScopedLifecycle,
        RegionMustBeUsing,
        ScopeMustBeUsing,
        GenerationReturnLiveValue,
        InvalidLifecycle,
        AcrossAsync,
        LocalEscape,
        PooledEscape,
        FieldDisposal,
        UnknownCall,
        DeferredReturnLiveValue,
        ScopedAcquisitionEscape,
        OrdinaryAcquisitionScopedWarning,
        MissingScopedCompletion,
        TransferAlias,
        InactiveTransferUse,
        InvalidTransferMove,
        TransferViewEscape,
        TransferLifetime,
        TransferAcquisitionEscape,
        UnsupportedTransferParameter,
        BuilderAlias,
        InactiveBuilderUse,
        InvalidBuilderCompletion,
        BuilderLifetime,
        BuilderAcquisitionEscape,
        UnsupportedBuilderParameter,
        BuilderCompletionEscape,
        WorkspaceAlias,
        InactiveWorkspaceUse,
        WorkspaceLifetime,
        WorkspaceAcquisitionEscape,
        UnsupportedWorkspaceParameter,
        ManagedAllocationInRegion,
        PreparedAcquisitionGuard,
        AnalyzerMissing);

    private static DiagnosticDescriptor Create(
        string id,
        string title,
        string message,
        DiagnosticSeverity severity = DiagnosticSeverity.Error,
        string? helpLinkUri = null)
    {
        return new DiagnosticDescriptor(
            id,
            title,
            message,
            "Supprocom.NativeAllocationManagement",
            severity,
            isEnabledByDefault: true,
            description: message,
            helpLinkUri: helpLinkUri ?? "https://github.com/Supprocom/NativeAllocationManagement/blob/main/docs/diagnostics/" + id + ".md",
            customTags: WellKnownDiagnosticTags.Telemetry);
    }
}
