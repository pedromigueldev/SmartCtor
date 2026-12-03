using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SmartCtor.CtorGenerator;

[Generator]
public class CtorGeneratorAttribute : IIncrementalGenerator {
    public void Initialize(IncrementalGeneratorInitializationContext context) {

        context.RegisterPostInitializationOutput(ctx =>
        {
            var theCode = $$"""
            namespace SmartCtor.Attribute;

            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
            public sealed class SmartCtorAttribute : System.Attribute {
                public bool GenerateOptional = false;
            };
            """;

            ctx.AddSource("SmartCtorAttribute.g.cs", theCode);
        });

        var provider = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: "SmartCtor.Attribute.SmartCtorAttribute",
            predicate: static (node, _) => node is TypeDeclarationSyntax,
            transform: static (ctx, _) => {
            var attribute = ctx.Attributes[0];
            var generateOptional = attribute.NamedArguments.FirstOrDefault(x => x.Key == "GenerateOptional").Value.Value as bool? ?? false;
            return (Symbol: (INamedTypeSymbol)ctx.TargetSymbol, GenerateOptional: generateOptional);
        });

        var compilation = context.CompilationProvider.Combine(provider.Collect());
        context.RegisterSourceOutput(provider, Execute);
    }

    private static void Execute(SourceProductionContext context, (INamedTypeSymbol type, bool generateOptional) value) {
        (var type, var generateOptional) = value;

        var namespaceName = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace;
        var paramsList = type.TypeParameters.Select(e => $"{e.TypeKind} {e.Name}");

        var constructor = type.InstanceConstructors
            .FirstOrDefault(c => c.DeclaredAccessibility == Accessibility.Public);

        if (constructor is null)
            return;

        var classType = type.IsRecord 
            ? type.IsReferenceType ? "record class" : "record struct"
            : type.IsReferenceType ? "class" : "struct";

        var constructorParams = JoinStringComma(constructor.Parameters.Select(e => $"{e.Type} {e.Name}"));
        var constructorParamsMayHaveDefault = JoinStringComma(constructor.Parameters.Select(e => $"{e.Type} {e.Name} {(e.HasExplicitDefaultValue ? $"= {FormatDefault(e)}" : "")}"));
        var constructorParamsNames = JoinStringComma(constructor.Parameters.Select(e => $"{e.Name}"));
        var constructorParamsTypes = JoinStringComma(constructor.Parameters.Select(e => $"{e.Type}"));

        List<(string, string)> fieldAndValidator =
            [.. constructor.Parameters.Select(e => (e.Name, JoinStringComma(e.GetAttributes().Select(e => $"new {e.AttributeClass}({JoinStringComma(e.ConstructorArguments.Select(e => e.Kind == TypedConstantKind.Array ? $"new {e.Type}{e.ToCSharpString()}" : e.ToCSharpString()))}) {(JoinStringComma(e.NamedArguments.Select(e => $"{e.Key} = {e.Value.ToCSharpString()}")) is { Length: > 0 } list ? $"{{ {list} }}" : "")}"))))];

        var arrays = fieldAndValidator.Where(e => !string.IsNullOrWhiteSpace(e.Item2)).Select((n) => CreateStaticValidationArray(n.Item1, n.Item2)).ToList();
        var validations = fieldAndValidator.Where(e => !string.IsNullOrWhiteSpace(e.Item2)).Select((n) => CreateValidations(n.Item1)).ToList();
        var nonRecordFields = string.Join("\n", constructor.Parameters.Select(e => $"public {e.Type} {e.Name} = {e.Name};"));


        var code = $$"""
            {{(namespaceName?.ToDisplayString() is { Length: > 0 } ? $"namespace {namespaceName};" : "")}}
            using System.ComponentModel.DataAnnotations;
            using SmartCtor.Monadics;

            #nullable enable
            public partial {{classType}} {{type.Name}}
            {
                {{(!type.IsRecord ? nonRecordFields : "")}}

                {{(type.IsReferenceType ? CreateEmptyConstructor(type.Name, constructor) : "")}}

                public static Result<{{type.Name}}, List<ValidationResult>> Create ({{constructorParamsMayHaveDefault}}) {
                    var stub = new {{type.Name}}({{constructorParamsNames}});
                    var stub_context = new ValidationContext(stub, nameof({{type.Name}}), null, null);
                    var validationResults = new List<ValidationResult>();
                    {{string.Join("\n", arrays)}}
                    {{string.Join("\n", validations)}}
                    if (validationResults.Count > 0) return validationResults;
                    return stub;
                }
            }

            {{(generateOptional ? GenerateOptional(classType, type.Name, constructor) : "")}}
            {{(generateOptional ? GenerateOptionalPatch(classType, type.Name, constructor) : "")}}

            #nullable disable
        """;

        context.AddSource($"{type.Name}SmartCtor.g.cs", code);
    }

    public static string JoinStringComma(IEnumerable<string> strings) => string.Join(", ", strings);

    public static string FormatDefault(IParameterSymbol e) => e.ExplicitDefaultValue is { } value
        ? $"({StripNullable(e).ToDisplayString()}){SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)}"
        : "default!";

    public static string CreateValidations(string member) {
        return $$"""
            stub_context.MemberName = "{{member}}";
            stub_context.DisplayName = "{{member}}";
            Validator.TryValidateValue({{member}}, stub_context, validationResults, _{{member}});
        """;
    }

    public static string CreateStaticValidationArray(string member, string newAttributeExpression) {
        return $$"""
            ValidationAttribute[] _{{member}} = [{{newAttributeExpression}}];
        """;
    }

    public static string CreateContextArray(string member) {
        return $$"""
            ValidationContext _{{member}}_Context = new (stub, _stub_type, null, null) { MemberName = "{{member}}" };
        """;
    }

    public static string CreateEmptyConstructor(string name, IMethodSymbol namedType) {

        var defautls = string.Join(", ", namedType.Parameters.Select(e => $"{(e.HasExplicitDefaultValue ? FormatDefault(e) : $"({e.Type.ToDisplayString()})default!")}"));
        return $$"""
            private {{name}} ()
                : this ({{defautls}}) { }
        """;
    }

    public static ITypeSymbol StripNullable (IParameterSymbol e) {
        var type = e.Type is INamedTypeSymbol namedType &&
            namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T 
            ? namedType.TypeArguments[0]
            : e.Type;


        return type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }
    static string GetOptionalOfType (IParameterSymbol e) {
        return $"Option<Option<{StripNullable(e).ToDisplayString()}>> {e.Name}";
    }

    public static string GenerateOptional (string classType, string name, IMethodSymbol constructor) {

        var optionalFields = string.Join("\n", constructor.Parameters.Select(e =>
            $"public {GetOptionalOfType(e)} = {e.Name};"));
            
        var constructorParams = JoinStringComma(constructor.Parameters.Select(e => $"{GetOptionalOfType(e)} = default!"));

        return $$"""
        public partial record {{name}}Optional({{constructorParams}});
        """;
    }

    public static string ToCamelCase(string input)
    {
        if (string.IsNullOrEmpty(input) || char.IsLower(input[0]))
            return input;

        return char.ToLowerInvariant(input[0]) + input.Substring(1);
    }


    public static string GenerateOptionalPatch(string classType, string name, IMethodSymbol constructor) {
        var modelSetParams = constructor.Parameters.Select(e => (e, StripNullable(e))).Select((values) => {
            var (e, t) = values;
           return $$"""
            {{e.Name}} switch {
                Option<{{t}}> t => t switch {
                    {{t}} a => a,
                    _ => ({{e.Type}})default!
                },
                None => self.{{e.Name}}
            }
           """;
        });

        var modelSet = constructor.Parameters.Select(e => (e, StripNullable(e))).Select((values) => {
            var (e, t) = values;
           return $$"""
            {{ToCamelCase(name)}}Optional.{{e.Name}} switch {
                Option<{{t}}> t => t switch {
                    {{t}} a => a,
                    _ => ({{e.Type}})default!
                },
                None => self.{{e.Name}}
            }
           """;
        });

        var constructorParams = JoinStringComma(constructor.Parameters.Select(e => $"{GetOptionalOfType(e)}"));

        return $$"""
        public static class {{name}}OptionalExt {
            extension ({{name}} self) {
                public Result<{{name}}, List<ValidationResult>> CreatePathced({{name}}Optional {{ToCamelCase(name)}}Optional) {
                    return {{name}}.Create({{JoinStringComma(modelSet)}});
                }

                public Result<{{name}}, List<ValidationResult>> CreatePathced({{constructorParams}}) {
                    return {{name}}.Create({{JoinStringComma(modelSetParams)}});
                }
            }
        }
        """;
    }
}
