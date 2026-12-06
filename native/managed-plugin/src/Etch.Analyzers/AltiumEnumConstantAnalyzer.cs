using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Etch.Analyzers;

/// <summary>
/// ETCH001: a member of an enum declared in an Altium assembly is referenced directly. C# bakes its value into etch at
/// compile time, so a later Altium that renumbers the enum would get the old number. Use
/// <c>AltiumEnum.Value&lt;T&gt;("member")</c>, <c>AltiumEnum.Is</c> or a switch on <c>AltiumEnum.NameOf</c> instead.
/// ETCH002: a constant number is converted to an Altium enum type (the same baked value, written as a number).
/// <c>nameof(T.member)</c> stays allowed: it compiles to the name, not the value.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AltiumEnumConstantAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Assemblies whose enums count as Altium enums: Altium.* (the references in the plugin projects).</summary>
    public const string AltiumAssemblyPrefix = "Altium.";

    public static readonly DiagnosticDescriptor BakedMember = new(
        "ETCH001",
        "Altium enum value baked at compile time",
        "'{0}.{1}' is an Altium enum member and would be baked as a number; use AltiumEnum.Value<{0}>(\"{1}\") (or AltiumEnum.Is / AltiumEnum.NameOf)",
        "Etch.Compatibility",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Altium renumbers enums between releases; etch looks enum values up by name at run time.");

    public static readonly DiagnosticDescriptor BakedNumber = new(
        "ETCH002",
        "Constant converted to an Altium enum",
        "The constant {1} is converted to the Altium enum '{0}' and would be baked as a number; look the member up by name with AltiumEnum.Value<{0}>(\"...\")",
        "Etch.Compatibility",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(BakedMember, BakedNumber);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeName, SyntaxKind.IdentifierName);
        context.RegisterSyntaxNodeAction(AnalyzeCast, SyntaxKind.CastExpression);
    }

    public static bool IsAltiumEnum(ITypeSymbol? type)
        => type is { TypeKind: TypeKind.Enum } && type.ContainingAssembly?.Name.StartsWith(AltiumAssemblyPrefix, StringComparison.Ordinal) == true;

    private static void AnalyzeName(SyntaxNodeAnalysisContext context)
    {
        var name = (IdentifierNameSyntax)context.Node;
        if (context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol is not IFieldSymbol field) return;
        if (!IsAltiumEnum(field.ContainingType) || InsideNameOf(name)) return;
        context.ReportDiagnostic(Diagnostic.Create(BakedMember, name.GetLocation(), field.ContainingType.ToDisplayString(), field.Name));
    }

    private static void AnalyzeCast(SyntaxNodeAnalysisContext context)
    {
        var cast = (CastExpressionSyntax)context.Node;
        var target = context.SemanticModel.GetTypeInfo(cast.Type, context.CancellationToken).Type;
        if (target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) target = nullable.TypeArguments[0];
        if (!IsAltiumEnum(target)) return;
        var operand = context.SemanticModel.GetConstantValue(cast.Expression, context.CancellationToken);
        if (!operand.HasValue) return;
        context.ReportDiagnostic(Diagnostic.Create(BakedNumber, cast.GetLocation(), target!.ToDisplayString(), operand.Value));
    }

    private static bool InsideNameOf(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } }) return true;
            if (current is StatementSyntax or MemberDeclarationSyntax) return false;
        }
        return false;
    }
}
