using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Supprocom.NativeAllocationManagement.Generators;

/// <summary>Emits the data struct, view, allocator extensions and conversions for each [NativeObject] class.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class NativeObjectGenerator : IIncrementalGenerator
{
    private const string AttributeMetadataName = "Supprocom.NativeAllocationManagement.NativeObjectAttribute";
    private const string TextAttributeMetadataName = "Supprocom.NativeAllocationManagement.NativeTextAttribute";
    private const string NativeTextMetadataName = "Supprocom.NativeAllocationManagement.NativeText";
    private const string MarkerInterfaceDisplayPrefix = "Supprocom.NativeAllocationManagement.INativeObject<";
    private const string Category = "Supprocom.NativeAllocationManagement";

    private static readonly DiagnosticDescriptor UnsupportedField = new(
        "NAM1054",
        "Native object field type cannot be held",
        "Member '{0}' of native object '{1}' has unsupported type '{2}'; native objects support unmanaged values, [NativeText(n)] or variable strings, references to [NativeObject] classes, and List<T> or NativeList<T> of unmanaged or [NativeObject] elements",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedShape = new(
        "NAM1055",
        "Native object class shape is not supported",
        "Native object '{0}' must be a non-generic, non-abstract top-level partial class with no base class, interfaces, or virtual/abstract/override members",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<Generated> objects = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeMetadataName,
            static (node, _) => node is ClassDeclarationSyntax,
            static (attribute, _) => Generate((INamedTypeSymbol)attribute.TargetSymbol, (ClassDeclarationSyntax)attribute.TargetNode));
        context.RegisterSourceOutput(objects, static (output, generated) =>
        {
            foreach (Diagnostic diagnostic in generated.Diagnostics)
            {
                output.ReportDiagnostic(diagnostic);
            }

            if (generated.Source is not null)
            {
                output.AddSource(generated.HintName, generated.Source);
            }
        });
    }

    private static Generated Generate(INamedTypeSymbol type, ClassDeclarationSyntax syntax)
    {
        ImmutableArray<Diagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        if (!IsSupportedShape(type, syntax))
        {
            diagnostics.Add(Diagnostic.Create(UnsupportedShape, syntax.Identifier.GetLocation(), type.Name));
            return new(null, string.Empty, diagnostics.ToImmutable());
        }

        ImmutableArray<FieldSpec>.Builder fields = ImmutableArray.CreateBuilder<FieldSpec>();
        bool needsUnsafe = false;
        bool needsByteStorage = false;

        foreach (ISymbol member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared)
            {
                continue;
            }

            if (member is IEventSymbol evt)
            {
                diagnostics.Add(Diagnostic.Create(
                    UnsupportedField,
                    evt.Locations.FirstOrDefault() ?? syntax.Identifier.GetLocation(),
                    evt.Name,
                    type.Name,
                    evt.Type.ToDisplayString()));
                continue;
            }

            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
            {
                continue;
            }

            if (!TryClassifyField(type, field, diagnostics, out FieldSpec spec))
            {
                continue;
            }

            if (spec.IsPointer)
            {
                needsUnsafe = true;
            }

            if (spec.NeedsByteStorage)
            {
                needsByteStorage = true;
            }

            fields.Add(spec);
        }

        if (diagnostics.Count != 0)
        {
            return new(null, string.Empty, diagnostics.ToImmutable());
        }

        bool canConstructObject = HasAccessibleParameterlessConstructor(type);
        string ns = type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString();
        string hint = (ns.Length == 0 ? type.Name : ns + "." + type.Name) + ".NativeObject.g.cs";
        string access = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        string fullTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return new(
            Emit(ns, type.Name, fullTypeName, access, fields.ToImmutable(), needsUnsafe, needsByteStorage, canConstructObject),
            hint,
            diagnostics.ToImmutable());
    }

    private static bool IsSupportedShape(INamedTypeSymbol type, ClassDeclarationSyntax syntax)
    {
        if (type.IsGenericType
            || type.ContainingType is not null
            || type.IsAbstract
            || type.IsStatic
            || !syntax.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
        {
            return false;
        }

        if (type.BaseType is { SpecialType: not SpecialType.System_Object })
        {
            return false;
        }

        foreach (INamedTypeSymbol iface in type.Interfaces)
        {
            if (!iface.ToDisplayString().StartsWith(MarkerInterfaceDisplayPrefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (ISymbol member in type.GetMembers())
        {
            if (!member.IsImplicitlyDeclared && (member.IsVirtual || member.IsAbstract || member.IsOverride))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasAccessibleParameterlessConstructor(INamedTypeSymbol type)
    {
        foreach (IMethodSymbol ctor in type.InstanceConstructors)
        {
            if (ctor.Parameters.IsEmpty
                && ctor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNativeObjectAttribute(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named)
        {
            return false;
        }

        foreach (AttributeData attr in named.GetAttributes())
        {
            if (string.Equals(attr.AttributeClass?.ToDisplayString(), AttributeMetadataName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetNativeTextAttribute(IFieldSymbol field, out int maxBytes)
    {
        maxBytes = 0;
        foreach (AttributeData attr in field.GetAttributes())
        {
            if (string.Equals(attr.AttributeClass?.ToDisplayString(), TextAttributeMetadataName, StringComparison.Ordinal))
            {
                if (attr.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Primitive, Value: int value })
                {
                    maxBytes = value;
                }

                return true;
            }
        }

        return false;
    }

    private static bool TryClassifyField(
        INamedTypeSymbol ownerType,
        IFieldSymbol field,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        out FieldSpec spec)
    {
        spec = default;
        bool hasTextAttr = TryGetNativeTextAttribute(field, out int inlineCapacity);
        if (hasTextAttr)
        {
            if (field.Type.SpecialType != SpecialType.System_String || inlineCapacity <= 0)
            {
                diagnostics.Add(Diagnostic.Create(
                    UnsupportedField,
                    field.Locations.FirstOrDefault(),
                    field.Name,
                    ownerType.Name,
                    field.Type.ToDisplayString()));
                return false;
            }

            spec = new FieldSpec(
                field.Name,
                FieldKind.InlineText,
                ownerType.Name + "InlineText_" + inlineCapacity.ToString(CultureInfo.InvariantCulture),
                string.Empty,
                inlineCapacity,
                isPointer: false,
                needsByteStorage: false);
            return true;
        }

        if (field.Type.SpecialType == SpecialType.System_String)
        {
            spec = new FieldSpec(
                field.Name,
                FieldKind.VariableText,
                "global::Supprocom.NativeAllocationManagement.NativeText",
                string.Empty,
                0,
                isPointer: false,
                needsByteStorage: true);
            return true;
        }

        if (!field.IsFixedSizeBuffer && field.Type.IsUnmanagedType)
        {
            string fqType = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string defDisplay = field.Type is INamedTypeSymbol namedDef
                ? namedDef.OriginalDefinition.ToDisplayString()
                : string.Empty;
            bool isExplicitText = string.Equals(field.Type.ToDisplayString(), NativeTextMetadataName, StringComparison.Ordinal);
            bool isExplicitList = string.Equals(defDisplay, "Supprocom.NativeAllocationManagement.NativeList<T>", StringComparison.Ordinal)
                || (field.Type is INamedTypeSymbol nl
                    && string.Equals(nl.ContainingNamespace?.ToDisplayString(), "Supprocom.NativeAllocationManagement", StringComparison.Ordinal)
                    && string.Equals(nl.MetadataName, "NativeList`1", StringComparison.Ordinal));
            bool isPtr = field.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol;
            spec = new FieldSpec(
                field.Name,
                isExplicitText ? FieldKind.ExplicitNativeText : isExplicitList ? FieldKind.ExplicitNativeList : FieldKind.Value,
                fqType,
                string.Empty,
                0,
                isPointer: isPtr,
                needsByteStorage: isExplicitText || isExplicitList);
            return true;
        }

        if (HasNativeObjectAttribute(field.Type))
        {
            string targetFq = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            spec = new FieldSpec(
                field.Name,
                FieldKind.ObjectRef,
                "global::Supprocom.NativeAllocationManagement.NativeRef<" + targetFq + ">",
                targetFq,
                0,
                isPointer: false,
                needsByteStorage: false);
            return true;
        }

        if (field.Type is INamedTypeSymbol { IsGenericType: true } genericType
            && string.Equals(genericType.OriginalDefinition.ToDisplayString(), "System.Collections.Generic.List<T>", StringComparison.Ordinal))
        {
            ITypeSymbol elem = genericType.TypeArguments[0];
            if (elem.IsUnmanagedType && elem is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol)
            {
                string elemFq = elem.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                spec = new FieldSpec(
                    field.Name,
                    FieldKind.ManagedValueList,
                    "global::Supprocom.NativeAllocationManagement.NativeList<" + elemFq + ">",
                    elemFq,
                    0,
                    isPointer: false,
                    needsByteStorage: true);
                return true;
            }

            if (HasNativeObjectAttribute(elem))
            {
                string elemFq = elem.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string refElemFq = "global::Supprocom.NativeAllocationManagement.NativeRef<" + elemFq + ">";
                spec = new FieldSpec(
                    field.Name,
                    FieldKind.ManagedObjectRefList,
                    "global::Supprocom.NativeAllocationManagement.NativeList<" + refElemFq + ">",
                    elemFq,
                    0,
                    isPointer: false,
                    needsByteStorage: true);
                return true;
            }
        }

        diagnostics.Add(Diagnostic.Create(
            UnsupportedField,
            field.Locations.FirstOrDefault(),
            field.Name,
            ownerType.Name,
            field.Type.ToDisplayString()));
        return false;
    }

    private static string Emit(
        string ns,
        string name,
        string fullTypeName,
        string access,
        ImmutableArray<FieldSpec> fields,
        bool needsUnsafe,
        bool needsByteStorage,
        bool canConstructObject)
    {
        string generatedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"Supprocom.NativeAllocationManagement.Generators\", \""
            + typeof(NativeObjectGenerator).Assembly.GetName().Version.ToString(3) + "\")]";
        string unsafeMod = needsUnsafe ? "unsafe " : string.Empty;

        StringBuilder text = new();
        text.Append("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591, CA1034, CA1051, CA1515, CA1707, CA1716, CA1720, CA1815, CA2225\n");
        if (ns.Length != 0)
        {
            text.Append("namespace ").Append(ns).Append(";\n");
        }

        // 1. Partial class implementing INativeObject<T> for arena.New<T>() and region.New<T>().
        text.Append('\n').Append(access).Append(" partial class ").Append(name)
            .Append(" : global::Supprocom.NativeAllocationManagement.INativeObject<").Append(fullTypeName).Append(">\n{\n")
            .Append("    static global::Supprocom.NativeAllocationManagement.NativeRef<").Append(fullTypeName)
            .Append("> global::Supprocom.NativeAllocationManagement.INativeObject<").Append(fullTypeName)
            .Append(">.AllocateIn(global::Supprocom.NativeAllocationManagement.NativeArena arena)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(arena);\n")
            .Append("        return arena.AllocateObject<").Append(fullTypeName).Append(", ").Append(name).Append("Data>();\n    }\n\n")
            .Append("    static global::Supprocom.NativeAllocationManagement.NativeRef<").Append(fullTypeName)
            .Append("> global::Supprocom.NativeAllocationManagement.INativeObject<").Append(fullTypeName)
            .Append(">.AllocateIn(scoped in global::Supprocom.NativeAllocationManagement.NativeRegion region) =>\n")
            .Append("        region.AllocateObject<").Append(fullTypeName).Append(", ").Append(name).Append("Data>();\n}\n");

        // 2. Inline fixed-capacity UTF-8 helper structs for distinct [NativeText(n)] capacities.
        ImmutableArray<int> inlineCapacities = fields
            .Where(static f => f.Kind == FieldKind.InlineText)
            .Select(static f => f.InlineCapacity)
            .Distinct()
            .OrderBy(static n => n)
            .ToImmutableArray();
        foreach (int cap in inlineCapacities)
        {
            string capStr = cap.ToString(CultureInfo.InvariantCulture);
            string lenType = cap <= byte.MaxValue ? "byte" : cap <= ushort.MaxValue ? "ushort" : "int";
            string bytesStruct = name + "InlineBytes_" + capStr;
            string textStruct = name + "InlineText_" + capStr;
            text.Append('\n').Append(generatedCode).Append('\n')
                .Append("[global::System.Runtime.CompilerServices.InlineArray(").Append(capStr).Append(")]\n")
                .Append(access).Append(" struct ").Append(bytesStruct).Append("\n{\n    private byte _element0;\n}\n\n")
                .Append("/// <summary>Fixed-capacity inline UTF-8 storage (").Append(capStr).Append(" bytes) for <see cref=\"").Append(name).Append("\"/>.</summary>\n")
                .Append(generatedCode).Append('\n')
                .Append(access).Append(" struct ").Append(textStruct).Append("\n{\n")
                .Append("    private ").Append(lenType).Append(" _length;\n    private ").Append(bytesStruct).Append(" _bytes;\n\n")
                .Append("    public int Length => _length;\n\n")
                .Append("    public int Capacity => ").Append(capStr).Append(";\n\n")
                .Append("    [global::System.Diagnostics.CodeAnalysis.UnscopedRef]\n")
                .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                .Append("    public global::System.ReadOnlySpan<byte> AsSpan() =>\n")
                .Append("        global::System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(bytesStruct).Append(", byte>(ref _bytes), _length);\n\n")
                .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                .Append("    public void Set(scoped global::System.ReadOnlySpan<byte> utf8)\n    {\n")
                .Append("        if ((uint)utf8.Length > ").Append(capStr).Append("u)\n        {\n")
                .Append("            throw new global::System.ArgumentOutOfRangeException(nameof(utf8));\n        }\n\n")
                .Append("        utf8.CopyTo((global::System.Span<byte>)_bytes);\n")
                .Append("        _length = (").Append(lenType).Append(")utf8.Length;\n    }\n\n")
                .Append("    public void Set(scoped global::System.ReadOnlySpan<char> value)\n    {\n")
                .Append("        if (!global::System.Text.Encoding.UTF8.TryGetBytes(value, (global::System.Span<byte>)_bytes, out int written))\n        {\n")
                .Append("            throw new global::System.ArgumentOutOfRangeException(nameof(value));\n        }\n\n")
                .Append("        _length = (").Append(lenType).Append(")written;\n    }\n\n")
                .Append("    public override string ToString() => global::System.Text.Encoding.UTF8.GetString(AsSpan());\n}\n");
        }

        // 3. Data struct.
        text.Append('\n').Append("/// <summary>The unmanaged data of <see cref=\"").Append(name).Append("\"/>, with its fields in declaration order.</summary>\n")
            .Append(generatedCode).Append('\n')
            .Append(access).Append(' ').Append(unsafeMod).Append("struct ").Append(name).Append("Data\n{\n");
        foreach (FieldSpec field in fields)
        {
            text.Append("    /// <summary>The value of <see cref=\"").Append(name).Append('.').Append(Id(field.Name)).Append("\"/>.</summary>\n")
                .Append("    public ").Append(field.StoredType).Append(' ').Append(Id(field.Name)).Append(";\n");
        }

        text.Append("}\n\n");

        // 4. View ref struct (4 flat fields: _owner, ref _data, _stamp, _kind -> promoted into registers by CoreCLR).
        text.Append("/// <summary>A view of one <see cref=\"").Append(name).Append("\"/> in native memory.</summary>\n")
            .Append(generatedCode).Append('\n')
            .Append("[global::Supprocom.NativeAllocationManagement.NativeObjectView(typeof(").Append(fullTypeName).Append("))]\n")
            .Append(access).Append(" readonly ").Append(unsafeMod).Append("ref struct ").Append(name).Append("View\n{\n")
            .Append("    private readonly object? _owner;\n")
            .Append("    private readonly ref ").Append(name).Append("Data _data;\n")
            .Append("    private readonly ulong _stamp;\n")
            .Append("    private readonly byte _kind;\n\n")
            .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    internal ").Append(name).Append("View(object owner, ref ").Append(name).Append("Data data, ulong stamp, byte kind)\n    {\n")
            .Append("        _owner = owner;\n        _data = ref data;\n        _stamp = stamp;\n        _kind = kind;\n    }\n\n")
            .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    private ref ").Append(name).Append("Data ValidRef()\n    {\n")
            .Append("        global::Supprocom.NativeAllocationManagement.NativeObjectRuntime.Validate(_owner, ref _data, _stamp, _kind);\n")
            .Append("        return ref _data;\n    }\n\n")
            .Append("    /// <summary>Uses the object's data in place for one bounded borrow, with no per-field checks inside.</summary>\n")
            .Append("    /// <typeparam name=\"TState\">The callback state type.</typeparam>\n")
            .Append("    /// <param name=\"state\">The state passed to <paramref name=\"action\"/>.</param>\n")
            .Append("    /// <param name=\"action\">The callback.</param>\n")
            .Append("    public void Access<TState>(TState state, global::Supprocom.NativeAllocationManagement.NativeObjectAction<")
            .Append(name).Append("Data, TState> action)\n        where TState : allows ref struct =>\n")
            .Append("        global::Supprocom.NativeAllocationManagement.NativeObjectRuntime.Access(_owner, ref _data, _stamp, _kind, state, action);\n");

        foreach (FieldSpec field in fields)
        {
            string id = Id(field.Name);
            if (field.Kind == FieldKind.InlineText)
            {
                text.Append("\n    /// <summary>Gets or sets the inline UTF-8 bytes of <see cref=\"").Append(name).Append('.').Append(id).Append("\"/>.</summary>\n")
                    .Append("    public global::System.ReadOnlySpan<byte> ").Append(id).Append("\n    {\n")
                    .Append("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                    .Append("        get => ValidRef().").Append(id).Append(".AsSpan();\n")
                    .Append("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                    .Append("        set => ValidRef().").Append(id).Append(".Set(value);\n    }\n\n")
                    .Append("    public void Set").Append(field.Name).Append("(scoped global::System.ReadOnlySpan<char> value) => ValidRef().").Append(id).Append(".Set(value);\n\n")
                    .Append("    public string Get").Append(field.Name).Append("String() => ValidRef().").Append(id).Append(".ToString();\n");
                continue;
            }

            text.Append("\n    /// <summary>Gets or sets <see cref=\"").Append(name).Append('.').Append(id).Append("\"/>.</summary>\n")
                .Append("    public ").Append(field.StoredType).Append(' ').Append(id).Append("\n    {\n")
                .Append("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                .Append("        get => ValidRef().").Append(id).Append(";\n")
                .Append("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
                .Append("        set => ValidRef().").Append(id).Append(" = value;\n    }\n");

            if (field.Kind == FieldKind.VariableText)
            {
                EmitVariableTextViewHelpers(text, field.Name, id);
            }
        }

        if (canConstructObject)
        {
            EmitToObjectMethods(text, name, fullTypeName, fields, needsByteStorage);
        }

        text.Append("}\n\n");

        // 5. Allocator extension helpers & From conversions.
        EmitExtensions(text, generatedCode, access, name, fullTypeName, fields, needsByteStorage, canConstructObject);
        return text.ToString();
    }

    private static void EmitVariableTextViewHelpers(StringBuilder text, string rawName, string id)
    {
        text.Append("\n    public global::System.ReadOnlySpan<byte> Get").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes) => ValidRef().").Append(id).Append(".AsSpan(bytes);\n\n")
            .Append("    public global::System.ReadOnlySpan<byte> Get").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativeArena arena) => ValidRef().").Append(id).Append(".AsSpan(arena);\n\n")
            .Append("    public global::System.ReadOnlySpan<byte> Get").Append(rawName)
            .Append("(scoped in global::Supprocom.NativeAllocationManagement.NativeRegion region) => ValidRef().").Append(id).Append(".AsSpan(in region);\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes, scoped global::System.ReadOnlySpan<byte> utf8)\n    {\n")
            .Append("        ref var slot = ref ValidRef().").Append(id).Append(";\n")
            .Append("        var next = global::Supprocom.NativeAllocationManagement.NativeText.Create(bytes, utf8);\n")
            .Append("        if (!slot.IsEmpty)\n        {\n            slot.Free(bytes);\n        }\n\n        slot = next;\n    }\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes, scoped global::System.ReadOnlySpan<char> value)\n    {\n")
            .Append("        ref var slot = ref ValidRef().").Append(id).Append(";\n")
            .Append("        var next = global::Supprocom.NativeAllocationManagement.NativeText.Create(bytes, value);\n")
            .Append("        if (!slot.IsEmpty)\n        {\n            slot.Free(bytes);\n        }\n\n        slot = next;\n    }\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativeArena arena, scoped global::System.ReadOnlySpan<byte> utf8) =>\n")
            .Append("        ValidRef().").Append(id).Append(" = global::Supprocom.NativeAllocationManagement.NativeText.Create(arena, utf8);\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(global::Supprocom.NativeAllocationManagement.NativeArena arena, scoped global::System.ReadOnlySpan<char> value) =>\n")
            .Append("        ValidRef().").Append(id).Append(" = global::Supprocom.NativeAllocationManagement.NativeText.Create(arena, value);\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(scoped in global::Supprocom.NativeAllocationManagement.NativeRegion region, scoped global::System.ReadOnlySpan<byte> utf8) =>\n")
            .Append("        ValidRef().").Append(id).Append(" = global::Supprocom.NativeAllocationManagement.NativeText.Create(in region, utf8);\n\n")
            .Append("    public void Set").Append(rawName)
            .Append("(scoped in global::Supprocom.NativeAllocationManagement.NativeRegion region, scoped global::System.ReadOnlySpan<char> value) =>\n")
            .Append("        ValidRef().").Append(id).Append(" = global::Supprocom.NativeAllocationManagement.NativeText.Create(in region, value);\n");
    }

    private static void EmitToObjectMethods(
        StringBuilder text,
        string name,
        string fullTypeName,
        ImmutableArray<FieldSpec> fields,
        bool needsByteStorage)
    {
        if (!needsByteStorage)
        {
            text.Append("\n    /// <summary>Materializes a managed <see cref=\"").Append(name).Append("\"/> copy; allocates on the GC heap by design.</summary>\n")
                .Append("    public ").Append(fullTypeName).Append(" ToObject()\n    {\n")
                .Append("        ref ").Append(name).Append("Data data = ref ValidRef();\n")
                .Append("        var result = new ").Append(fullTypeName).Append("();\n");
            EmitToObjectBody(text, fields, storageExpr: null);
            text.Append("        return result;\n    }\n");
            return;
        }

        EmitParameterizedToObject(text, name, fullTypeName, fields, "global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes", "bytes");
        EmitParameterizedToObject(text, name, fullTypeName, fields, "global::Supprocom.NativeAllocationManagement.NativeArena arena", "arena");
        EmitParameterizedToObject(text, name, fullTypeName, fields, "scoped in global::Supprocom.NativeAllocationManagement.NativeRegion region", "in region");
    }

    private static void EmitParameterizedToObject(
        StringBuilder text,
        string name,
        string fullTypeName,
        ImmutableArray<FieldSpec> fields,
        string paramDecl,
        string storageExpr)
    {
        text.Append("\n    /// <summary>Materializes a managed <see cref=\"").Append(name).Append("\"/> copy; allocates on the GC heap by design.</summary>\n")
            .Append("    public ").Append(fullTypeName).Append(" ToObject(").Append(paramDecl).Append(")\n    {\n")
            .Append("        ref ").Append(name).Append("Data data = ref ValidRef();\n")
            .Append("        var result = new ").Append(fullTypeName).Append("();\n");
        EmitToObjectBody(text, fields, storageExpr);
        text.Append("        return result;\n    }\n");
    }

    private static void EmitToObjectBody(StringBuilder text, ImmutableArray<FieldSpec> fields, string? storageExpr)
    {
        foreach (FieldSpec field in fields)
        {
            string id = Id(field.Name);
            switch (field.Kind)
            {
                case FieldKind.Value:
                case FieldKind.ExplicitNativeText:
                case FieldKind.ExplicitNativeList:
                    text.Append("        result.").Append(id).Append(" = data.").Append(id).Append(";\n");
                    break;
                case FieldKind.InlineText:
                    text.Append("        result.").Append(id).Append(" = data.").Append(id).Append(".ToString();\n");
                    break;
                case FieldKind.VariableText:
                    text.Append("        result.").Append(id).Append(" = data.").Append(id).Append(".GetString(").Append(storageExpr).Append(");\n");
                    break;
                case FieldKind.ManagedValueList:
                    text.Append("        if (!data.").Append(id).Append(".IsNull)\n        {\n")
                        .Append("            var span = data.").Append(id).Append(".AsSpan(").Append(storageExpr).Append(");\n")
                        .Append("            var list = new global::System.Collections.Generic.List<").Append(field.AuxType).Append(">(span.Length);\n")
                        .Append("            for (int i = 0; i < span.Length; i++)\n            {\n                list.Add(span[i]);\n            }\n")
                        .Append("            result.").Append(id).Append(" = list;\n        }\n")
                        .Append("        else\n        {\n            result.").Append(id).Append(" = new global::System.Collections.Generic.List<").Append(field.AuxType).Append(">();\n        }\n");
                    break;
                case FieldKind.ObjectRef:
                    text.Append("        result.").Append(id).Append(" = default!;\n");
                    break;
                case FieldKind.ManagedObjectRefList:
                    text.Append("        result.").Append(id).Append(" = new global::System.Collections.Generic.List<").Append(field.AuxType).Append(">();\n");
                    break;
            }
        }
    }

    private static void EmitExtensions(
        StringBuilder text,
        string generatedCode,
        string access,
        string name,
        string fullTypeName,
        ImmutableArray<FieldSpec> fields,
        bool needsByteStorage,
        bool canConstructObject)
    {
        string extName = name + "NativeObjectExtensions";
        string poolType = "global::Supprocom.NativeAllocationManagement.NativePool<" + name + "Data>";
        string refType = "global::Supprocom.NativeAllocationManagement.NativeRef<" + fullTypeName + ">";
        string viewType = name + "View";

        text.Append("/// <summary>Allocator helpers for <see cref=\"").Append(name).Append("\"/>.</summary>\n")
            .Append(generatedCode).Append('\n')
            .Append(access).Append(" static class ").Append(extName).Append("\n{\n")
            .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    public static ").Append(refType).Append(" New(this ").Append(poolType).Append(" pool)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
            .Append("        return pool.AllocateObject<").Append(fullTypeName).Append(">();\n    }\n\n")
            .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    public static ").Append(viewType).Append(" Get(this ").Append(poolType).Append(" pool, ").Append(refType).Append(" handle)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
            .Append("        return new ").Append(viewType).Append("(pool, ref pool.ResolveObjectRef(handle), global::Supprocom.NativeAllocationManagement.NativeObjectRuntime.PoolStamp(handle), 2);\n    }\n\n");

        if (!needsByteStorage)
        {
            text.Append("    public static void Free(this ").Append(poolType).Append(" pool, ").Append(refType).Append(" handle)\n    {\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
                .Append("        pool.FreeObject(handle);\n    }\n\n");
        }
        else
        {
            text.Append("    public static void Free(this ").Append(poolType).Append(" pool, ").Append(refType)
                .Append(" handle, global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes)\n    {\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(bytes);\n")
                .Append("        ref ").Append(name).Append("Data data = ref pool.ResolveObjectRef(handle);\n");
            foreach (FieldSpec field in fields)
            {
                string id = Id(field.Name);
                if (field.Kind is FieldKind.VariableText or FieldKind.ExplicitNativeText)
                {
                    text.Append("        if (!data.").Append(id).Append(".IsEmpty)\n        {\n            data.").Append(id).Append(".Free(bytes);\n            data.").Append(id).Append(" = default;\n        }\n");
                }
                else if (field.Kind is FieldKind.ManagedValueList or FieldKind.ManagedObjectRefList or FieldKind.ExplicitNativeList)
                {
                    text.Append("        if (!data.").Append(id).Append(".IsNull)\n        {\n            data.").Append(id).Append(".Free(bytes);\n            data.").Append(id).Append(" = default;\n        }\n");
                }
            }

            text.Append("        pool.FreeObject(handle);\n    }\n\n");
        }

        text.Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    public static ").Append(viewType).Append(" Get(this global::Supprocom.NativeAllocationManagement.NativeArena arena, ").Append(refType).Append(" handle)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(arena);\n")
            .Append("        ref ").Append(name).Append("Data data = ref arena.ResolveObjectRef<").Append(fullTypeName).Append(", ").Append(name).Append("Data>(handle);\n")
            .Append("        object owner = arena.ObjectViewOwner();\n")
            .Append("        return new ").Append(viewType).Append("(owner, ref data, global::Supprocom.NativeAllocationManagement.NativeObjectRuntime.ArenaStamp(owner), 1);\n    }\n\n")
            .Append("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n")
            .Append("    public static ").Append(viewType).Append(" Get(this in global::Supprocom.NativeAllocationManagement.NativeRegion region, ").Append(refType).Append(" handle)\n    {\n")
            .Append("        ref ").Append(name).Append("Data data = ref region.ResolveObjectRef<").Append(fullTypeName).Append(", ").Append(name).Append("Data>(handle);\n")
            .Append("        object owner = region.ObjectViewOwner();\n")
            .Append("        return new ").Append(viewType).Append("(owner, ref data, global::Supprocom.NativeAllocationManagement.NativeObjectRuntime.RegionStamp(owner), 3);\n    }\n");

        if (canConstructObject)
        {
            EmitFromExtensions(text, name, fullTypeName, poolType, refType, fields, needsByteStorage);
        }

        text.Append("}\n");
    }

    private static void EmitFromExtensions(
        StringBuilder text,
        string name,
        string fullTypeName,
        string poolType,
        string refType,
        ImmutableArray<FieldSpec> fields,
        bool needsByteStorage)
    {
        // A copy that fails partway (text too long for its inline field, a refused allocation)
        // returns the pool object and whatever it had already taken from the byte pool.
        bool canFail = fields.Any(static f => f.Kind is FieldKind.InlineText or FieldKind.VariableText or FieldKind.ManagedValueList);

        if (!needsByteStorage)
        {
            text.Append("\n    /// <summary>Copies a managed <see cref=\"").Append(name).Append("\"/> into native pool memory.</summary>\n")
                .Append("    public static ").Append(refType).Append(" From(this ").Append(poolType).Append(" pool, ").Append(fullTypeName).Append(" source)\n    {\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(source);\n")
                .Append("        var handle = pool.AllocateObject<").Append(fullTypeName).Append(">();\n")
                .Append("        ref ").Append(name).Append("Data data = ref pool.ResolveObjectRef(handle);\n");
            text.Append(canFail ? "        try\n        {\n" : string.Empty);
            EmitFromBody(text, fields, storageExpr: null);
            text.Append(canFail ? "        }\n        catch\n        {\n            pool.FreeObject(handle);\n            throw;\n        }\n\n" : string.Empty);
            text.Append("        return handle;\n    }\n");
        }
        else
        {
            text.Append("\n    /// <summary>Copies a managed <see cref=\"").Append(name).Append("\"/> into native pool memory.</summary>\n")
                .Append("    public static ").Append(refType).Append(" From(this ").Append(poolType).Append(" pool, ").Append(fullTypeName)
                .Append(" source, global::Supprocom.NativeAllocationManagement.NativePool<byte> bytes)\n    {\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(pool);\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(source);\n")
                .Append("        global::System.ArgumentNullException.ThrowIfNull(bytes);\n")
                .Append("        var handle = pool.AllocateObject<").Append(fullTypeName).Append(">();\n")
                .Append("        ref ").Append(name).Append("Data data = ref pool.ResolveObjectRef(handle);\n");
            text.Append(canFail ? "        try\n        {\n" : string.Empty);
            EmitFromBody(text, fields, storageExpr: "bytes");
            if (canFail)
            {
                text.Append("        }\n        catch\n        {\n");
                // These came from the source and still belong to the caller.
                foreach (FieldSpec field in fields)
                {
                    if (field.Kind is FieldKind.ExplicitNativeText or FieldKind.ExplicitNativeList)
                    {
                        text.Append("            data.").Append(Id(field.Name)).Append(" = default;\n");
                    }
                }

                text.Append("            Free(pool, handle, bytes);\n            throw;\n        }\n\n");
            }

            text.Append("        return handle;\n    }\n");
        }

        text.Append("\n    /// <summary>Copies a managed <see cref=\"").Append(name).Append("\"/> into native arena memory.</summary>\n")
            .Append("    public static ").Append(refType).Append(" From(this global::Supprocom.NativeAllocationManagement.NativeArena arena, ").Append(fullTypeName).Append(" source)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(arena);\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(source);\n")
            .Append("        var handle = arena.AllocateObject<").Append(fullTypeName).Append(", ").Append(name).Append("Data>();\n")
            .Append("        ref ").Append(name).Append("Data data = ref arena.ResolveObjectRef<").Append(fullTypeName).Append(", ").Append(name).Append("Data>(handle);\n");
        EmitFromBody(text, fields, storageExpr: "arena");
        text.Append("        return handle;\n    }\n\n")
            .Append("    /// <summary>Copies a managed <see cref=\"").Append(name).Append("\"/> into native region memory.</summary>\n")
            .Append("    public static ").Append(refType).Append(" From(this in global::Supprocom.NativeAllocationManagement.NativeRegion region, ").Append(fullTypeName).Append(" source)\n    {\n")
            .Append("        global::System.ArgumentNullException.ThrowIfNull(source);\n")
            .Append("        var handle = region.AllocateObject<").Append(fullTypeName).Append(", ").Append(name).Append("Data>();\n")
            .Append("        ref ").Append(name).Append("Data data = ref region.ResolveObjectRef<").Append(fullTypeName).Append(", ").Append(name).Append("Data>(handle);\n");
        EmitFromBody(text, fields, storageExpr: "in region");
        text.Append("        return handle;\n    }\n");
    }

    private static void EmitFromBody(StringBuilder text, ImmutableArray<FieldSpec> fields, string? storageExpr)
    {
        foreach (FieldSpec field in fields)
        {
            string id = Id(field.Name);
            switch (field.Kind)
            {
                case FieldKind.Value:
                case FieldKind.ExplicitNativeText:
                case FieldKind.ExplicitNativeList:
                    text.Append("        data.").Append(id).Append(" = source.").Append(id).Append(";\n");
                    break;
                case FieldKind.InlineText:
                    text.Append("        if (source.").Append(id).Append(" is not null)\n        {\n            data.").Append(id).Append(".Set(source.").Append(id).Append(");\n        }\n");
                    break;
                case FieldKind.VariableText:
                    text.Append("        if (!string.IsNullOrEmpty(source.").Append(id).Append("))\n        {\n            data.").Append(id)
                        .Append(" = global::Supprocom.NativeAllocationManagement.NativeText.Create(").Append(storageExpr).Append(", source.").Append(id).Append(");\n        }\n");
                    break;
                case FieldKind.ManagedValueList:
                    text.Append("        if (source.").Append(id).Append(" is { Count: > 0 } srcList_").Append(field.Name).Append(")\n        {\n")
                        .Append("            var nl = global::Supprocom.NativeAllocationManagement.NativeList<").Append(field.AuxType).Append(">.Create(").Append(storageExpr).Append(", srcList_").Append(field.Name).Append(".Count);\n")
                        .Append("            for (int i = 0; i < srcList_").Append(field.Name).Append(".Count; i++)\n            {\n                nl.Add(").Append(storageExpr).Append(", srcList_").Append(field.Name).Append("[i]);\n            }\n")
                        .Append("            data.").Append(id).Append(" = nl;\n        }\n");
                    break;
                case FieldKind.ObjectRef:
                case FieldKind.ManagedObjectRefList:
                    break;
            }
        }
    }

    private static string Id(string name) => "@" + name;

    private enum FieldKind
    {
        Value,
        InlineText,
        VariableText,
        ExplicitNativeText,
        ObjectRef,
        ManagedValueList,
        ManagedObjectRefList,
        ExplicitNativeList,
    }

    private readonly struct FieldSpec(
        string name,
        FieldKind kind,
        string storedType,
        string auxType,
        int inlineCapacity,
        bool isPointer,
        bool needsByteStorage)
    {
        internal string Name { get; } = name;
        internal FieldKind Kind { get; } = kind;
        internal string StoredType { get; } = storedType;
        internal string AuxType { get; } = auxType;
        internal int InlineCapacity { get; } = inlineCapacity;
        internal bool IsPointer { get; } = isPointer;
        internal bool NeedsByteStorage { get; } = needsByteStorage;
    }

    private sealed class Generated(string? source, string hintName, ImmutableArray<Diagnostic> diagnostics)
    {
        internal string? Source { get; } = source;
        internal string HintName { get; } = hintName;
        internal ImmutableArray<Diagnostic> Diagnostics { get; } = diagnostics;
    }
}
