using System.Collections.Immutable;
using System.Linq;
using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace NetShift.Analyzers
{
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public class BannedNetworkTypesAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "NETSHIFT001";
        private static readonly string Title = "Banned dynamic type in network state";
        private static readonly string MessageFormat = "Type '{0}' is dynamically sized and banned in network structures. Use FixedString or C# Arrays instead.";
        private static readonly string Description = "Dynamic types like string and List<T> cause XOR compression byte shifting.";
        private const string Category = "Performance";

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(DiagnosticId, Title, MessageFormat, Category, DiagnosticSeverity.Error, isEnabledByDefault: true, description: Description);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSymbolAction(AnalyzeSymbol, SymbolKind.Field, SymbolKind.Property);
        }

        private static void AnalyzeSymbol(SymbolAnalysisContext context)
        {
            var symbol = context.Symbol;
            
            ITypeSymbol typeSymbol = null;
            if (symbol is IFieldSymbol fieldSymbol)
            {
                if (fieldSymbol.IsStatic || fieldSymbol.IsConst) return;
                typeSymbol = fieldSymbol.Type;
            }
            else if (symbol is IPropertySymbol propertySymbol)
            {
                if (propertySymbol.IsStatic) return;
                typeSymbol = propertySymbol.Type;
            }

            if (typeSymbol == null) return;

            bool isNetworkType = false;
            var containingType = symbol.ContainingType;
            if (containingType != null)
            {
                foreach (var iface in containingType.AllInterfaces)
                {
                    if (iface.Name == "INetSerializable" || iface.Name == "INetShiftEntityPrediction")
                    {
                        isNetworkType = true;
                        break;
                    }
                }
            }

            if (!isNetworkType) return;

            bool isBanned = false;
            if (typeSymbol.SpecialType == SpecialType.System_String)
            {
                isBanned = true;
            }
            else if (typeSymbol.Name == "List" && typeSymbol.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
            {
                isBanned = true;
            }

            if (isBanned)
            {
                var diagnostic = Diagnostic.Create(Rule, symbol.Locations.FirstOrDefault(), typeSymbol.ToDisplayString());
                context.ReportDiagnostic(diagnostic);
            }
        }
    }
}
