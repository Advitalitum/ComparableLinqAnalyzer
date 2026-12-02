using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace ComparableLinqAnalyzer;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ComparableKeyAnalyzer : DiagnosticAnalyzer
{
    private static readonly LocalizableString Title = new LocalizableResourceString(nameof(Resources.AB0003Title),
        Resources.ResourceManager, typeof(Resources));

    private static readonly LocalizableString MessageFormat =
        new LocalizableResourceString(nameof(Resources.AB0003MessageFormat), Resources.ResourceManager,
            typeof(Resources));

    private static readonly LocalizableString Description =
        new LocalizableResourceString(nameof(Resources.AB0003Description), Resources.ResourceManager,
            typeof(Resources));

    private const string Category = "Usage";

    private const string DiagnosticId = "CLA0001";

    private static readonly DiagnosticDescriptor ComparableRule = new(
        DiagnosticId, Title, MessageFormat, Category, DiagnosticSeverity.Error,
        isEnabledByDefault: true, description: Description);

    private const string GenericComparableMetadataName = "System.IComparable`1";
    private const string NonGenericComparableMetadataName = "System.IComparable";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(ComparableRule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation invocationOperation)
        {
            return;
        }

        IMethodSymbol methodSymbol = invocationOperation.TargetMethod;

        LinqSymbols linqSymbols = GetLinqSymbols(context.Compilation);

        ITypeSymbol? targetType = GetComparableTarget(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols);

        if (targetType is null or ITypeParameterSymbol or IErrorTypeSymbol)
        {
            return;
        }

        targetType = UnwrapNullable(targetType);

        if (IsComparable(type: targetType, compilation: context.Compilation))
        {
            return;
        }

        var diagnostic = Diagnostic.Create(
            descriptor: ComparableRule,
            location: invocationOperation.Syntax.GetLocation(),
            messageArgs: [targetType.ToDisplayString(), methodSymbol.Name]);

        context.ReportDiagnostic(diagnostic);
    }

    private static ITypeSymbol? GetComparableTarget(IMethodSymbol methodSymbol, IInvocationOperation invocationOperation, LinqSymbols linqSymbols)
    {
        if (!IsLinqMethod(methodSymbol: methodSymbol, linqSymbols: linqSymbols))
        {
            return null;
        }

        ITypeSymbol? result = methodSymbol.Name switch
        {
            "MinBy" or "MaxBy" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"
                => GetKeySelectorTarget(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols),
            "Order" or "OrderDescending"
                => GetElementTarget(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols),
            "Min" or "Max"
                => GetMinMaxTarget(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols),
            _ => null,
        };

        return result;
    }

    // Determines whether the passed comparer does not control the comparison: no comparer at all,
    // a literal null/default, or an explicit Comparer<T>.Default. In all these cases the runtime
    // compares elements via the type's own CompareTo, so the key type must still be comparable.
    private static bool HasDefaultComparerArgument(IMethodSymbol methodSymbol, IInvocationOperation invocationOperation, LinqSymbols linqSymbols)
    {
        // All analyzed comparer overloads have at least two parameters (source + comparer).
        if (methodSymbol.Parameters.Length < 2)
        {
            return false;
        }

        bool result = methodSymbol.Parameters
            .Select((parameter, index) => (Parameter: parameter, Index: index))
            .Where(item => IsComparerType(item.Parameter, linqSymbols))
            .Select(item => invocationOperation.Arguments[item.Index].Value)
            .Any(argumentValue => IsDefaultComparerValue(argumentValue: argumentValue, linqSymbols: linqSymbols));

        return result;
    }

    private static bool IsDefaultComparerValue(IOperation argumentValue, LinqSymbols linqSymbols)
    {
        if (argumentValue.ConstantValue is { HasValue: true, Value: null })
        {
            return true;
        }

        IOperation value = argumentValue is IConversionOperation conversion ? conversion.Operand : argumentValue;

        bool result = value is IPropertyReferenceOperation propertyReference
            && propertyReference.Property.Name == "Default"
            && linqSymbols.ComparerClass is not null
            && SymbolEqualityComparer.Default.Equals(propertyReference.Property.ContainingType?.OriginalDefinition, linqSymbols.ComparerClass);

        return result;
    }

    private static bool IsLinqMethod(IMethodSymbol methodSymbol, LinqSymbols linqSymbols)
    {
        if (!methodSymbol.IsExtensionMethod)
        {
            return false;
        }

        bool result = linqSymbols.Enumerable is not null
            && SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingType, linqSymbols.Enumerable);

        return result;
    }

    // The comparer overload has three parameters. With a real comparer comparison is controlled
    // by the caller, so the key does not need to be comparable. But when the comparer is a
    // literal null or Comparer<T>.Default, comparison goes through the key's CompareTo and the key
    // must still be comparable.
    private static ITypeSymbol? GetKeySelectorTarget(IMethodSymbol methodSymbol, IInvocationOperation invocationOperation, LinqSymbols linqSymbols)
    {
        if (methodSymbol.Parameters.Length >= 3 && !HasDefaultComparerArgument(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols))
        {
            return null;
        }

        if (methodSymbol.TypeArguments.Length < 2)
        {
            return null;
        }

        ITypeSymbol result = methodSymbol.TypeArguments[1];

        return result;
    }

    // Order/OrderDescending comparer overload has two parameters. As with the key selector
    // above, it is analyzed only when the comparer does not control the comparison (null or
    // Comparer<T>.Default).
    private static ITypeSymbol? GetElementTarget(IMethodSymbol methodSymbol, IInvocationOperation invocationOperation, LinqSymbols linqSymbols)
    {
        if (methodSymbol.Parameters.Length >= 2 && !HasDefaultComparerArgument(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols))
        {
            return null;
        }

        if (methodSymbol.TypeArguments.Length < 1)
        {
            return null;
        }

        ITypeSymbol result = methodSymbol.TypeArguments.First();

        return result;
    }

    // Min/Max also have comparer overloads: (source, comparer). A real comparer makes the element
    // valid regardless of comparability, so the element is analyzed only when the comparer does not
    // control the comparison (null or Comparer<T>.Default) or there is no comparer at all. Selector
    // overloads (source, Func<TSource,TResult>) compare TResult - the selector result. For the selector
    // overloads TResult may be a separate type argument or fixed inside the Func delegate
    // (e.g. Min<TSource>(source, Func<TSource,int>)), so it is always read from the delegate.
    private static ITypeSymbol? GetMinMaxTarget(IMethodSymbol methodSymbol, IInvocationOperation invocationOperation, LinqSymbols linqSymbols)
    {
        if (methodSymbol.Parameters.FirstOrDefault(parameter => IsFuncType(parameter, linqSymbols)) is { } selectorParameter)
        {
            if (selectorParameter.Type is not INamedTypeSymbol { TypeArguments.Length: > 0 } selectorType)
            {
                return null;
            }

            ITypeSymbol result = selectorType.TypeArguments[selectorType.TypeArguments.Length - 1];

            return result;
        }

        if (methodSymbol.TypeArguments.Length == 0)
        {
            return null;
        }

        if (methodSymbol.Parameters.Any(parameter => IsComparerType(parameter, linqSymbols)) && !HasDefaultComparerArgument(methodSymbol: methodSymbol, invocationOperation: invocationOperation, linqSymbols: linqSymbols))
        {
            return null;
        }

        ITypeSymbol elementResult = methodSymbol.TypeArguments[methodSymbol.TypeArguments.Length - 1];

        return elementResult;
    }

    private static bool IsFuncType(IParameterSymbol parameter, LinqSymbols linqSymbols)
    {
        bool result = linqSymbols.Func is not null
            && parameter.Type.TypeKind == TypeKind.Delegate
            && SymbolEqualityComparer.Default.Equals(parameter.Type.OriginalDefinition, linqSymbols.Func);

        return result;
    }

    private static bool IsComparerType(IParameterSymbol parameter, LinqSymbols linqSymbols)
    {
        bool result = linqSymbols.ComparerInterface is not null
            && SymbolEqualityComparer.Default.Equals(parameter.Type.OriginalDefinition, linqSymbols.ComparerInterface);

        return result;
    }

    private static ITypeSymbol UnwrapNullable(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            return typeSymbol;
        }

        ITypeSymbol result = nullable.TypeArguments.Single();

        return result;
    }

    private static bool IsComparable(ITypeSymbol type, Compilation compilation)
    {
        ITypeSymbol? nonGenericComparable = compilation.GetTypeByMetadataName(NonGenericComparableMetadataName);
        ITypeSymbol? genericComparableOpen = compilation.GetTypeByMetadataName(GenericComparableMetadataName);

        if (nonGenericComparable is null && genericComparableOpen is null)
        {
            return false;
        }

        bool result = type.AllInterfaces.Any(interfaceSymbol =>
            IsComparableImplementation(
                interfaceSymbol: interfaceSymbol,
                type: type,
                nonGenericComparable: nonGenericComparable,
                genericComparableOpen: genericComparableOpen));

        return result;
    }

    private static bool IsComparableImplementation(
        INamedTypeSymbol interfaceSymbol,
        ITypeSymbol type,
        ITypeSymbol? nonGenericComparable,
        ITypeSymbol? genericComparableOpen)
    {
        bool result = SymbolEqualityComparer.Default.Equals(interfaceSymbol, nonGenericComparable)
            || (genericComparableOpen is not null
                && SymbolEqualityComparer.Default.Equals(interfaceSymbol.OriginalDefinition, genericComparableOpen)
                && interfaceSymbol.TypeArguments.Length == 1
                && SymbolEqualityComparer.Default.Equals(interfaceSymbol.TypeArguments.Single(), type));

        return result;
    }

    // Symbols of the BCL types used to identify the analyzed methods/parameters. Resolving them via
    // GetTypeByMetadataName guarantees exact system types are matched, not their namesakes from
    // user-defined namespaces.
    private static LinqSymbols GetLinqSymbols(Compilation compilation)
    {
        var result = new LinqSymbols(
            enumerable: compilation.GetTypeByMetadataName("System.Linq.Enumerable"),
            comparerInterface: compilation.GetTypeByMetadataName("System.Collections.Generic.IComparer`1"),
            comparerClass: compilation.GetTypeByMetadataName("System.Collections.Generic.Comparer`1"),
            func: compilation.GetTypeByMetadataName("System.Func`2"));

        return result;
    }

    private sealed class LinqSymbols
    {
        public INamedTypeSymbol? Enumerable { get; }

        public INamedTypeSymbol? ComparerInterface { get; }

        public INamedTypeSymbol? ComparerClass { get; }

        public INamedTypeSymbol? Func { get; }

        public LinqSymbols(
            INamedTypeSymbol? enumerable,
            INamedTypeSymbol? comparerInterface,
            INamedTypeSymbol? comparerClass,
            INamedTypeSymbol? func)
        {
            Enumerable = enumerable;
            ComparerInterface = comparerInterface;
            ComparerClass = comparerClass;
            Func = func;
        }
    }
}
