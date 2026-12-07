using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

/// <summary>
/// Source generator for JSONL record binders.
/// Generates inline binder classes for maximum performance, Native AOT-safe parsing.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class JsonlRecordBinderGenerator : IIncrementalGenerator
{
    private static readonly string[] generateAttributeNames =
    [
        "HeroParser.GenerateBinderAttribute"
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
        context.RegisterSourceOutput(provider, static (spc, descriptor) => JsonlBinderCodeEmitter.EmitTypedBinder(spc, descriptor!));

        // Generate registration file
        context.RegisterSourceOutput(provider.Collect(), static (spc, descriptors) =>
        {
            var all = descriptors.Where(x => x is not null).ToList();
            if (all.Count > 0)
                JsonlBinderCodeEmitter.EmitRegistration(spc, all!);
        });
    }

    private static JsonlTypeDescriptor? TransformToDescriptor(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol)
            return null;

        var target = new RecordTypeTarget(symbol);
        if (symbol.IsAbstract || !target.IsAccessible)
            return null;

        return JsonlRecordDescriptorBuilder.BuildDescriptor(target, ct);
    }
}
