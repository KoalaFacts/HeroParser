using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

/// <summary>
/// Source generator for High-Throughput Tabular Binary (HTB) record binders and writers.
/// Generates zero-boxing, Native AOT-safe serialization and deserialization pathways.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class HtbRecordBinderGenerator : IIncrementalGenerator
{
    private static readonly string[] generateAttributeNames =
    [
        "HeroParser.GenerateBinderAttribute"
    ];

    private static readonly string[] columnAttributeNames =
    [
        "HeroParser.TabularMapAttribute"
    ];

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Use ForAttributeWithMetadataName for better caching
        var provider = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                generateAttributeNames[0],
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax,
                transform: static (ctx, ct) => TransformToDescriptor(ctx, ct))
            .Where(static x => x is not null);

        // Generate per-type typed binder files for better incrementality
        context.RegisterSourceOutput(provider, static (spc, descriptor) =>
            default(HtbBinderCodeEmitter).EmitTypedBinder(spc, descriptor!));

        // Generate registration file
        context.RegisterSourceOutput(provider.Collect(), static (spc, descriptors) =>
        {
            var all = descriptors.Where(x => x is not null).Select(static x => x!).ToList();
            if (all.Count > 0)
                default(HtbBinderCodeEmitter).EmitRegistration(spc, all);
        });
    }

    private static HtbTypeDescriptor? TransformToDescriptor(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol)
            return null;

        var target = new RecordTypeTarget(symbol);
        if (symbol.IsAbstract || !target.IsAccessible)
            return null;

        return BuildDescriptor(target, ct);
    }

    private static HtbTypeDescriptor? BuildDescriptor(RecordTypeTarget target, CancellationToken ct)
    {
        var type = target.Symbol;
        var members = new List<HtbMemberDescriptor>();
        var diagnostics = new List<Diagnostic>();

        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            ct.ThrowIfCancellationRequested();

            if (property.IsStatic || property.IsIndexer)
                continue;

            var hasSetter = property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
            var hasGetter = property.GetMethod is { DeclaredAccessibility: Accessibility.Public };

            if (!hasSetter && !hasGetter)
                continue;

            // [TabularMap]
            var mapAttribute = new SymbolAttributes(property).FindFirst(columnAttributeNames);
            string headerName = property.Name;
            int? attributeIndex = null;
            if (mapAttribute is not null)
            {
                foreach (var arg in mapAttribute.NamedArguments)
                {
                    if (arg.Key == "Name" && arg.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
                    {
                        headerName = s;
                    }
                    else if (arg.Key == "Index" && arg.Value.Value is int i && i >= 0)
                    {
                        attributeIndex = i;
                    }
                }
            }

            var typeMeta = new TypeMetadata(property.Type);
            var baseTypeName = typeMeta.BaseTypeName;
            if (HtbSerializationEmitter.ResolveDataType(baseTypeName) == HtbGeneratorDataType.Unknown)
            {
                // Skip unsupported properties
                continue;
            }

            var typeName = typeMeta.FullyQualifiedName;
            var typeofTypeName = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var validation = ParsedValidationRules.ExtractWithoutDiagnostics(property);

            members.Add(new HtbMemberDescriptor(
                property.Name,
                headerName,
                attributeIndex,
                typeName,
                typeofTypeName,
                baseTypeName,
                typeMeta.IsNullableValueType,
                typeMeta.IsReferenceType,
                hasSetter,
                hasGetter,
                validation));
        }

        if (members.Count == 0 && diagnostics.Count == 0)
            return null;

        // Sort members in the exact same sorted order as HtbSchema.FromType<T>() (explicit Index ascending first, then alphabetical fallback)
        var sortedMembers = members
            .OrderBy(m => m.AttributeIndex.HasValue && m.AttributeIndex.Value >= 0 ? m.AttributeIndex.Value : int.MaxValue)
            .ThenBy(m => m.MemberName, StringComparer.Ordinal)
            .ToList();

        return new HtbTypeDescriptor(target.FullyQualifiedName, target.SafeClassName, type.IsValueType, sortedMembers, diagnostics);
    }
}
