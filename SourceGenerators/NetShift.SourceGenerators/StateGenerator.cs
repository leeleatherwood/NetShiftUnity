using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace NetShift.SourceGenerators
{
    [Generator]
    public class StateGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var structDeclarations = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (s, _) => s is StructDeclarationSyntax,
                    transform: static (ctx, _) => GetSemanticTargetForGeneration(ctx))
                .Where(static m => m != null);

            var compilationAndStructs = context.CompilationProvider.Combine(structDeclarations.Collect());

            context.RegisterSourceOutput(compilationAndStructs, static (spc, source) => Execute(source.Left, source.Right, spc));
        }

        private static readonly DiagnosticDescriptor MissingMarshalAsDescriptor = new DiagnosticDescriptor(
            id: "NSG001",
            title: "Missing MarshalAs attribute on boolean state",
            messageFormat: "State boolean member '{0}.{1}' must specify '[field: MarshalAs(UnmanagedType.U1)]' (for auto-properties) or '[MarshalAs(UnmanagedType.U1)]' (for fields) to ensure memory layout alignment with native FFI",
            category: "LayoutSafety",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Boolean state fields or backing fields must use MarshalAs(UnmanagedType.U1) to occupy 1 byte in memory."
        );

        // A ulong shift count is masked to its low 6 bits by the CLR, so a [NetShiftRange]
        // packed group whose accumulated bit width reaches 64 wraps silently: field N's
        // `<< 64` becomes `<< 0` and ORs into field 0's bits, field 65 lands on bit 1, and
        // so on. Both writer and reader agree on the same wrong layout, so there is no
        // desync error - values are just silently corrupted, with no diagnostic before
        // this one. Multi-word packing would let a struct exceed 64 bits legitimately;
        // until that exists, this is a hard error.
        private static readonly DiagnosticDescriptor PackedGroupOverflowDescriptor = new DiagnosticDescriptor(
            id: "NSG002",
            title: "Packed [NetShiftRange] group exceeds 64 bits",
            messageFormat: "Struct '{0}' packs {1} total bits across its [NetShiftRange]/bounded fields, exceeding the 64-bit packing word ({2}). A ulong shift count wraps modulo 64, so fields beyond bit 63 silently corrupt earlier fields' bits instead of failing loudly. Reduce the field count/ranges or split into multiple structs.",
            category: "WireFormatSafety",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "All [NetShiftRange]-bounded fields on a single struct are packed into one 64-bit word. Exceeding 64 total bits silently corrupts field values because the shift amount wraps modulo 64."
        );

        /// <summary>
        /// Selects which serialization family the emitted code targets.
        ///
        /// State goes over NetShiftBitWriter/NetShiftBitReader, so a field costs exactly its
        /// declared width; input still goes over NetDataWriter/Reader byte-aligned, because those
        /// two implementations are what Phase C unifies. Both families expose the same
        /// width-named primitives (WriteByte/WriteUShort/...), so only the compression helpers and
        /// the truncation guards actually differ between them - hence this is three hooks, not a
        /// second copy of the emitter.
        /// </summary>
        private sealed class CodecProfile
        {
            public bool BitPacked;

            /// <summary>Backing type for a [NetShiftRange] packed group's accumulator.</summary>
            public string PackingBackingType = "ulong";

            /// <summary>Byte-path only: the width-named primitive the group is written with.</summary>
            public string PackingWriteMethod = "WriteULong";
            public string PackingReadMethod = "ReadULong";
            public int PackingSize = 8;

            /// <summary>Bit-path only: the group's exact accumulated width.</summary>
            public int PackingBits;

            private const string Utils = "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils";

            public string WriteCall(string fn, string args)
                => BitPacked
                    ? $"writer.{fn}({args})"
                    : $"{Utils}.{fn}(ref writer, {args})";

            public string ReadCall(string fn, string args)
                => BitPacked
                    ? $"reader.{fn}({args})"
                    : $"{Utils}.{fn}(ref reader, {args})";

            /// <summary>Guard that at least <paramref name="bytes"/> bytes remain readable.</summary>
            public string HasBytes(int bytes)
                => BitPacked
                    ? $"reader.BitsRemaining >= {bytes * 8}"
                    : $"reader.GetBytesRead() + {bytes} <= reader.Length";

            /// <summary>
            /// Guard for a field measured in bits. The byte path can only express whole bytes, so
            /// it rounds up - which is exactly the imprecision bit-packing removes.
            /// </summary>
            public string HasBits(int bits)
                => BitPacked
                    ? $"reader.BitsRemaining >= {bits}"
                    : $"reader.GetBytesRead() + {(bits + 7) / 8} <= reader.Length";

            /// <summary>Guard for a run of bytes whose length is only known at runtime.</summary>
            public string HasBytesExpr(string bytesExpr)
                => BitPacked
                    ? $"reader.BitsRemaining >= ({bytesExpr}) * 8"
                    : $"reader.GetBytesRead() + ({bytesExpr}) <= reader.Length";
        }

        private static StructDeclarationSyntax GetSemanticTargetForGeneration(GeneratorSyntaxContext context)
        {
            var structDeclarationSyntax = (StructDeclarationSyntax)context.Node;
            
            var symbol = context.SemanticModel.GetDeclaredSymbol(structDeclarationSyntax) as INamedTypeSymbol;
            if (symbol != null)
            {
                foreach (var iface in symbol.AllInterfaces)
                {
                    if (iface.Name == "IStateData" || iface.Name == "IInputData")
                    {
                        return structDeclarationSyntax;
                    }
                }
            }
            return null;
        }

        private static bool ValidateStateStructLayout(INamedTypeSymbol structSymbol, SourceProductionContext context)
        {
            return ValidateStructLayoutRecursive(structSymbol, structSymbol, context, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        }

        private static bool ValidateStructLayoutRecursive(INamedTypeSymbol rootSymbol, INamedTypeSymbol currentSymbol, SourceProductionContext context, HashSet<ISymbol> visited)
        {
            if (!visited.Add(currentSymbol)) return true;
            bool isValid = true;

            foreach (var member in currentSymbol.GetMembers())
            {
                if (member is IFieldSymbol field && !field.IsStatic && !field.IsConst)
                {
                    if (field.Type.SpecialType == SpecialType.System_Boolean)
                    {
                        bool hasMarshalAsU1 = false;
                        foreach (var attr in field.GetAttributes())
                        {
                            if (attr.AttributeClass != null && attr.AttributeClass.Name == "MarshalAsAttribute")
                            {
                                if (attr.ConstructorArguments.Length > 0)
                                {
                                    var argVal = attr.ConstructorArguments[0].Value;
                                    string argStr = argVal?.ToString();
                                    // UnmanagedType.I1 = 3 and U1 = 4 are the only values that give
                                    // a 1-byte field matching Rust's bool. This previously also
                                    // accepted "10" (U8, eight bytes) and "20" (LPStr, a string
                                    // marshaller) - waving through the exact layout mismatch the
                                    // diagnostic exists to catch. The "U1"/"I1" spellings were dead
                                    // code: ConstructorArguments[0].Value is the boxed underlying
                                    // int for an enum argument, so ToString() yields "4"/"3".
                                    if (argStr == "3" || argStr == "4")
                                    {
                                        hasMarshalAsU1 = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!hasMarshalAsU1)
                        {
                            string memberName = field.Name;
                            Location loc = field.Locations.FirstOrDefault() ?? Location.None;
                            if (field.IsImplicitlyDeclared && field.AssociatedSymbol != null)
                            {
                                memberName = field.AssociatedSymbol.Name;
                                loc = field.AssociatedSymbol.Locations.FirstOrDefault() ?? loc;
                            }

                            string fullMemberPath = currentSymbol.Equals(rootSymbol, SymbolEqualityComparer.Default)
                                ? memberName
                                : $"{currentSymbol.Name}.{memberName}";

                            context.ReportDiagnostic(Diagnostic.Create(
                                MissingMarshalAsDescriptor,
                                loc,
                                rootSymbol.Name,
                                fullMemberPath
                            ));
                            isValid = false;
                        }
                    }
                    else if (IsCustomStruct(field.Type) && field.Type is INamedTypeSymbol nestedStruct)
                    {
                        if (!ValidateStructLayoutRecursive(rootSymbol, nestedStruct, context, visited))
                        {
                            isValid = false;
                        }
                    }
                }
            }

            return isValid;
        }

        private static bool ImplementsInterface(INamedTypeSymbol symbol, string interfaceName)
        {
            foreach (var iface in symbol.AllInterfaces)
            {
                if (iface.Name == interfaceName) return true;
            }
            return false;
        }

        private static void Execute(Compilation compilation, System.Collections.Immutable.ImmutableArray<StructDeclarationSyntax> structs, SourceProductionContext context)
        {
            var stateSymbols = new List<INamedTypeSymbol>();
            var inputSymbols = new List<INamedTypeSymbol>();
            if (!structs.IsDefaultOrEmpty)
            {
                foreach (var structSyntax in structs)
                {
                    var semanticModel = compilation.GetSemanticModel(structSyntax.SyntaxTree);
                    if (semanticModel.GetDeclaredSymbol(structSyntax) is INamedTypeSymbol structSymbol)
                    {
                        if (ValidateStateStructLayout(structSymbol, context))
                        {
                            if (ImplementsInterface(structSymbol, "IStateData"))
                            {
                                stateSymbols.Add(structSymbol);
                            }
                            else if (ImplementsInterface(structSymbol, "IInputData"))
                            {
                                inputSymbols.Add(structSymbol);
                            }
                        }
                    }
                }
            }

            if (stateSymbols.Count == 0 && inputSymbols.Count == 0) return;

            // IStateData.Tick is written into every keyframe/delta and then unconditionally
            // overwritten by the receiver one line after deserializing it (see
            // NetShiftPredictedBehaviour.cs) - it is never read off the wire. Because Tick
            // changes every server tick, its dirty-mask bit is ALWAYS set, so it is never
            // elided by the delta path either: every entity in every snapshot pays for a
            // value nothing ever uses. Resolved once here (not per-struct) since it is the
            // same interface member for every state struct; IInputData carries no such
            // contract, so this only ever applies to stateSymbols below.
            var stateDataInterface = compilation.GetTypeByMetadataName("BATTLEOVERRIDE.NetShift.LLAPI.Prediction.IStateData");
            var stateDataTickProperty = stateDataInterface?.GetMembers("Tick").OfType<IPropertySymbol>().FirstOrDefault();

            // Generated members are named after the type's SHORT name, so two state (or two input)
            // types sharing a short name in different namespaces of one assembly would emit
            // duplicate members inside NetShiftStateGenerated (CS0111). Count short names up front
            // so only the genuinely colliding ones get qualified - the ordinary case keeps the
            // short, hand-callable identifier that existing code depends on (for example
            // NetShiftStateGenerated.DeserializeKeyframe_MockStateData in StateReplicationFuzzTests).
            // State and input names are counted separately because their method prefixes differ and
            // therefore never collide with each other.
            var stateNameCounts = BuildShortNameCounts(stateSymbols);
            var inputNameCounts = BuildShortNameCounts(inputSymbols);

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("using Unity.Collections;");
            sb.AppendLine("using UnityEngine;");
            sb.AppendLine("using System.Runtime.CompilerServices;");
            // IStateData and IInputData both live here. There is deliberately no HLAPI using: this
            // file is emitted into EVERY assembly the analyzer runs on, LLAPI included, so a using
            // pointing at the facade makes the low layer unable to compile without the high one -
            // an inverted dependency that no grep over source can find, because the offending line
            // only exists in generated code.
            sb.AppendLine("using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;");
            sb.AppendLine("using Unity.Burst;");
            sb.AppendLine("using Unity.Collections.LowLevel.Unsafe;");
            // NetShiftBitWriter/NetShiftBitReader - the state path's codec.
            sb.AppendLine("using BATTLEOVERRIDE.NetShift.LLAPI.Core;");
            sb.AppendLine("");            sb.AppendLine("using BATTLEOVERRIDE.NetShift.LLAPI.Serialization;");
            // Use the assembly name for the namespace to avoid collisions if multiple assemblies run this
            string assemblyName = compilation.AssemblyName?.Replace(".", "").Replace("-", "_") ?? "Generated";
            sb.AppendLine($"namespace BATTLEOVERRIDE.NetShift.Generated.{assemblyName}");
            sb.AppendLine("{");
            sb.AppendLine("    [BurstCompile]");
            sb.AppendLine("    public static class NetShiftStateGenerated");
            sb.AppendLine("    {");
 
            sb.AppendLine("        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]");
            sb.AppendLine("        public static unsafe void Register()");
            sb.AppendLine("        {");
            sb.AppendLine("            UnityEngine.Debug.Log(\"[NetShiftGenerated] Registering State & Input Delegates...\");");
            foreach (var symbol in stateSymbols)
            {
                string fullName = symbol.ToDisplayString();
                string safeName = SafeMemberName(symbol, stateNameCounts);
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.SerializeKeyframe = SerializeKeyframe_{safeName};");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.DeserializeKeyframe = DeserializeKeyframe_{safeName};");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.SerializeDelta = SerializeDelta_{safeName};");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.HasChanged = HasChanged_{safeName};");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.DeserializeDelta = DeserializeDelta_{safeName};");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.SerializeKeyframeRaw = BurstCompiler.CompileFunctionPointer<SerializeKeyframeRawDelegate>(SerializeKeyframeRaw_{safeName});");
                sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.SerializeDeltaRaw = BurstCompiler.CompileFunctionPointer<SerializeDeltaRawDelegate>(SerializeDeltaRaw_{safeName});");
                // Must use the SAME predicate as the definition site below, which gates on
                // GetNetShiftVars (only vars carrying a non-empty OnChange). HasNetShiftVars is a
                // strict superset, so a state whose [NetShiftVar]s all omit OnChange - the normal
                // shape of [NetShiftVar(ControllerOnly = true)], which has no constructor - would
                // register a reference to a method that is never emitted (CS0103).
                if (GetNetShiftVars(symbol).Count > 0 && FindBehaviourTypeForState(compilation, symbol) != null)
                {
                    sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.DetectChanges = DetectChanges_{safeName};");
                }
                // Same strict-predicate discipline as DetectChanges above: register only when the
                // definition site will actually emit the method, or this is a CS0103 reference to
                // something that does not exist.
                if (GetInterpolatedMembers(symbol).Count > 0)
                {
                    sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.Interpolate = Interpolate_{safeName};");
                    sb.AppendLine($"            NetShiftStateSerializerRegistry.Cache<{fullName}>.InterpolateCatmull = InterpolateCatmull_{safeName};");
                }
            }
            foreach (var symbol in inputSymbols)
            {
                string fullName = symbol.ToDisplayString();
                string safeName = SafeMemberName(symbol, inputNameCounts);
                sb.AppendLine($"            BATTLEOVERRIDE.NetShift.LLAPI.Messages.NetShiftSerializer.RegisterInputType<{fullName}>(SerializeInput_{safeName}, DeserializeInput_{safeName});");
            }
            sb.AppendLine("        }");
 
            foreach (var symbol in stateSymbols)
            {
                string fullName = symbol.ToDisplayString();
                string safeName = SafeMemberName(symbol, stateNameCounts);

                var members = new List<ISymbol>();
                foreach (var member in symbol.GetMembers())
                {
                    if (member is IFieldSymbol field && !field.IsStatic && !field.IsConst && !field.IsImplicitlyDeclared)
                    {
                        members.Add(field);
                    }
                    else if (member is IPropertySymbol prop && !prop.IsStatic && !prop.IsIndexer && prop.GetMethod != null && prop.SetMethod != null)
                    {
                        // Skip this struct's implementation of IStateData.Tick - see the
                        // comment where stateDataTickProperty is resolved.
                        if (stateDataTickProperty != null &&
                            SymbolEqualityComparer.Default.Equals(symbol.FindImplementationForInterfaceMember(stateDataTickProperty), prop))
                        {
                            continue;
                        }
                        members.Add(prop);
                    }
                }

                var units = new List<SerializationUnit>();
                var boundedFields = new List<BoundedFieldInfo>();
                int currentShift = 0;
                foreach (var member in members)
                {
                    if (IsBounded(member))
                    {
                        var (min, max, bits, mask) = GetBounds(member);
                        boundedFields.Add(new BoundedFieldInfo
                        {
                            Member = member,
                            Min = min,
                            Max = max,
                            Bits = bits,
                            Mask = mask,
                            Shift = currentShift
                        });
                        currentShift += bits;
                    }
                }

                if (currentShift > 64)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        PackedGroupOverflowDescriptor,
                        symbol.Locations.FirstOrDefault(),
                        safeName, currentShift, 64
                    ));
                }

                // State is bit-packed, so the group is always accumulated in a ulong and then
                // written at its exact width - there is no smallest-containing-primitive to pick.
                // NSG002 above still bounds it to one 64-bit word.
                var codec = new CodecProfile
                {
                    BitPacked = true,
                    PackingBackingType = "ulong",
                    PackingBits = currentShift
                };

                if (boundedFields.Count > 0)
                {
                    bool isGrpControllerOnly = false;
                    foreach (var bf in boundedFields) if (IsControllerOnly(bf.Member)) isGrpControllerOnly = true;
                    units.Add(new SerializationUnit
                    {
                        IsPackedGroup = true,
                        PackedFields = boundedFields,
                        IsControllerOnly = isGrpControllerOnly
                    });
                }

                foreach (var member in members)
                {
                    if (!IsBounded(member))
                    {
                        units.Add(new SerializationUnit
                        {
                            IsPackedGroup = false,
                            SingleMember = member,
                            IsControllerOnly = IsControllerOnly(member)
                        });
                    }
                }

                bool hasFixedBuffers = HasFixedBuffers(symbol);
                Func<string, string> getPtr = (tVar) => tVar == "c" ? "pC" : (tVar == "typed" ? "pT" : "pB");



                Func<SerializationUnit, string, string, string> generateUnitEquality = (unit, cVar, bVar) =>
                {
                    if (unit.IsPackedGroup)
                    {
                        var conditions = new List<string>();
                        foreach (var f in unit.PackedFields)
                        {
                            conditions.Add($"!BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftStateSerializerRegistry.AreUnmanagedEqual({cVar}.{f.Member.Name}, {bVar}.{f.Member.Name})");
                        }
                        return "(" + string.Join(" || ", conditions) + ")";
                    }
                    else
                    {
                        var member = unit.SingleMember;
                        var typeName = member is IFieldSymbol f2 ? f2.Type.ToString() : ((IPropertySymbol)member).Type.ToString();
                        if (IsNullable(typeName, out var underlyingType))
                        {
                            return $"({cVar}.{member.Name}.HasValue != {bVar}.{member.Name}.HasValue || ({cVar}.{member.Name}.HasValue && !BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftStateSerializerRegistry.AreUnmanagedEqual({cVar}.{member.Name}.Value, {bVar}.{member.Name}.Value)))";
                        }
                        if (member is IFieldSymbol f && f.IsFixedSizeBuffer)
                        {
                            return $"Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCmp(pC->{member.Name}, pB->{member.Name}, {GetFixedBufferByteSize(f)}) != 0";
                        }
                        return $"!BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftStateSerializerRegistry.AreUnmanagedEqual({cVar}.{member.Name}, {bVar}.{member.Name})";
                    }
                };

                // SerializeKeyframe
                sb.AppendLine($"        public static unsafe void SerializeKeyframe_{safeName}(ref NetShiftBitWriter writer, ref {fullName} typed, bool isController = true)");
                sb.AppendLine("        {");
                if (hasFixedBuffers)
                {
                    sb.AppendLine($"            fixed ({fullName}* pT = &typed)");
                    sb.AppendLine("            {");
                }
                foreach (var unit in units)
                {
                    if (unit.IsControllerOnly) {
                        sb.AppendLine("            if (isController) {");
                        GenerateWriteUnit(sb, unit, "typed", null, null, codec, getPtr);
                        sb.AppendLine("            } else {");
                        sb.AppendLine($"                var dummy = default({fullName});");
                        GenerateWriteUnit(sb, unit, "dummy", null, null, codec, getPtr);
                        sb.AppendLine("            }");
                    } else {
                        GenerateWriteUnit(sb, unit, "typed", null, null, codec, getPtr);
                    }
                }
                if (hasFixedBuffers)
                {
                    sb.AppendLine("            }");
                }
                sb.AppendLine("        }");

                // DeserializeKeyframe
                sb.AppendLine($"        public static unsafe void DeserializeKeyframe_{safeName}(ref NetShiftBitReader reader, out {fullName} typed)");
                sb.AppendLine("        {");
                sb.AppendLine("            typed = default;");
                if (hasFixedBuffers)
                {
                    sb.AppendLine($"            fixed ({fullName}* pT = &typed)");
                    sb.AppendLine("            {");
                }
                foreach (var unit in units)
                {
                    GenerateReadUnit(sb, unit, "typed", null, null, codec, getPtr);
                }
                if (hasFixedBuffers)
                {
                    sb.AppendLine("            }");
                }
                sb.AppendLine("        }");

                // SerializeDelta & DeserializeDelta with optimization
                int unitsCount = units.Count;

                // The dirty mask now costs one bit per unit rather than being rounded up to the
                // smallest primitive that holds it. A five-field struct spent a whole byte to
                // carry five bits on every delta - the most frequently sent bytes in the protocol.
                // Accumulated in a ulong regardless, since the emitted shifts are the same.
                string maskType = "ulong";

                if (unitsCount <= 64)
                {
                    // Single mask optimization
                    // SerializeDelta
                    sb.AppendLine($"        public static unsafe bool SerializeDelta_{safeName}(ref NetShiftBitWriter writer, ref {fullName} c, ref {fullName} b, bool isController = true)");
                    sb.AppendLine("        {");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine($"            fixed ({fullName}* pC = &c)");
                        sb.AppendLine($"            fixed ({fullName}* pB = &b)");
                        sb.AppendLine("            {");
                    }
                    sb.AppendLine($"            {maskType} mask = 0;");
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        if (unit.IsControllerOnly) {
                            sb.AppendLine($"            if (isController && {generateUnitEquality(unit, "c", "b")}) mask |= (({maskType})(({maskType})1 << {i}));");
                        } else {
                            sb.AppendLine($"            if ({generateUnitEquality(unit, "c", "b")}) mask |= (({maskType})(({maskType})1 << {i}));");
                        }
                    }
                    sb.AppendLine($"            writer.WriteBits64(mask, {unitsCount});");
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        sb.AppendLine($"            if ((mask & (({maskType})1 << {i})) != 0)");
                        sb.AppendLine("            {");
                        GenerateWriteUnit(sb, unit, "c", null, null, codec, getPtr, null, DeltaBaselineFor(unit, "b"));
                        sb.AppendLine("            }");
                    }
                    // "Unchanged -> emit nothing". The mask is already computed; handing back
                    // whether it was empty is what lets SerializeDeltaRaw report zero bytes and the
                    // native packer elide the record entirely, rather than spending nine header
                    // bytes framing a mask that says nothing happened.
                    sb.AppendLine("            return mask != 0;");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine("        }");

                    // DeserializeDelta
                    sb.AppendLine($"        public static unsafe void DeserializeDelta_{safeName}(ref NetShiftBitReader reader, ref {fullName} baseline, out {fullName} typed)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            typed = baseline;");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine($"            fixed ({fullName}* pB = &baseline)");
                        sb.AppendLine($"            fixed ({fullName}* pT = &typed)");
                        sb.AppendLine("            {");
                    }
                    sb.AppendLine($"            {maskType} mask = 0; if (reader.BitsRemaining >= {unitsCount}) mask = reader.ReadBits64({unitsCount}); else return;");
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        sb.AppendLine($"            if ((mask & (({maskType})1 << {i})) != 0)");
                        sb.AppendLine("            {");
                        GenerateReadUnit(sb, unit, "typed", null, null, codec, getPtr, "return;", null, DeltaBaselineFor(unit, "baseline"));
                        sb.AppendLine("            }");
                    }
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine("        }");
                }
                else
                {
                    // Cascade of multiple ulong masks
                    int numMasks = (unitsCount + 63) / 64;
                    // SerializeDelta
                    sb.AppendLine($"        public static unsafe bool SerializeDelta_{safeName}(ref NetShiftBitWriter writer, ref {fullName} c, ref {fullName} b, bool isController = true)");
                    sb.AppendLine("        {");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine($"            fixed ({fullName}* pC = &c)");
                        sb.AppendLine($"            fixed ({fullName}* pB = &b)");
                        sb.AppendLine("            {");
                    }
                    for (int m = 0; m < numMasks; m++)
                    {
                        sb.AppendLine($"            ulong mask{m} = 0;");
                    }
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        int m = i / 64;
                        int bit = i % 64;
                        if (unit.IsControllerOnly) {
                            sb.AppendLine($"            if (isController && {generateUnitEquality(unit, "c", "b")}) mask{m} |= (1UL << {bit});");
                        } else {
                            sb.AppendLine($"            if ({generateUnitEquality(unit, "c", "b")}) mask{m} |= (1UL << {bit});");
                        }
                    }
                    for (int m = 0; m < numMasks; m++)
                    {
                        sb.AppendLine($"            writer.WriteBits64(mask{m}, {Math.Min(64, unitsCount - m * 64)});");
                    }
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        int m = i / 64;
                        int bit = i % 64;
                        sb.AppendLine($"            if ((mask{m} & (1UL << {bit})) != 0)");
                        sb.AppendLine("            {");
                        GenerateWriteUnit(sb, unit, "c", null, null, codec, getPtr, null, DeltaBaselineFor(unit, "b"));
                        sb.AppendLine("            }");
                    }
                    // See the single-mask branch: "did anything change" is the OR of every mask,
                    // and it is what makes record elision possible at all.
                    sb.Append("            return (");
                    for (int m = 0; m < numMasks; m++)
                    {
                        if (m > 0) sb.Append(" | ");
                        sb.Append($"mask{m}");
                    }
                    sb.AppendLine(") != 0;");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine("        }");

                    // DeserializeDelta
                    sb.AppendLine($"        public static unsafe void DeserializeDelta_{safeName}(ref NetShiftBitReader reader, ref {fullName} baseline, out {fullName} typed)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            typed = baseline;");
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine($"            fixed ({fullName}* pB = &baseline)");
                        sb.AppendLine($"            fixed ({fullName}* pT = &typed)");
                        sb.AppendLine("            {");
                    }
                    for (int m = 0; m < numMasks; m++)
                    {
                        sb.AppendLine($"            ulong mask{m} = 0; if (reader.BitsRemaining >= {Math.Min(64, unitsCount - m * 64)}) mask{m} = reader.ReadBits64({Math.Min(64, unitsCount - m * 64)}); else return;");
                    }
                    for (int i = 0; i < unitsCount; i++)
                    {
                        var unit = units[i];
                        int m = i / 64;
                        int bit = i % 64;
                        sb.AppendLine($"            if ((mask{m} & (1UL << {bit})) != 0)");
                        sb.AppendLine("            {");
                        GenerateReadUnit(sb, unit, "typed", null, null, codec, getPtr, "return;", null, DeltaBaselineFor(unit, "baseline"));
                        sb.AppendLine("            }");
                    }
                    if (hasFixedBuffers)
                    {
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine("        }");
                }

                sb.AppendLine($"        [BurstCompile]");
                // Without this, IL2CPP with Burst compilation disabled (or an AOT step
                // that did not run for this assembly) crashes at boot: CompileFunctionPointer
                // falls back to Marshal.GetFunctionPointerForDelegate, which requires the
                // reverse P/Invoke wrapper this attribute generates.
                sb.AppendLine($"        [AOT.MonoPInvokeCallback(typeof(SerializeKeyframeRawDelegate))]");
                sb.AppendLine($"        public static unsafe void SerializeKeyframeRaw_{safeName}(byte* bufferPtr, int bufferCapacity, int* bytesWritten, void* statePtr, uint targetConnectionId, ulong controllerId)");
                sb.AppendLine("        {");
                sb.AppendLine($"            var writer = new NetShiftBitWriter(bufferPtr, bufferCapacity);");
                sb.AppendLine($"            ref {fullName} typed = ref Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AsRef<{fullName}>(statePtr);");
                sb.AppendLine($"            bool isController = (targetConnectionId == controllerId);");
                sb.AppendLine($"            SerializeKeyframe_{safeName}(ref writer, ref typed, isController);");
                // Flush first: a bit-packed payload almost always ends mid-byte, and BytesWritten
                // only counts the trailing partial byte once the scratch has been emitted.
                sb.AppendLine($"            writer.Flush();");
                sb.AppendLine($"            *bytesWritten = writer.BytesWritten;");
                sb.AppendLine("        }");

                // Whether ANY replicated field moved between two captures of this state.
                //
                // The same dirty-mask computation as SerializeDelta with the writing removed, and
                // generated from the same `units` list in the same pass so the two cannot disagree
                // about what "changed" means. It exists because the packer needs the answer once
                // per entity per tick rather than once per (peer, entity) pair - and because a
                // native memcmp of current against baseline can never say "equal", since
                // IStateData.Tick differs on every capture and the core does not know its offset.
                //
                // ControllerOnly units are included unconditionally. Whether one of them reaches
                // the wire depends on WHICH peer is being served, which this cannot know, so it
                // answers conservatively: an entity whose only movement was controller-only is
                // polled for every peer, and every non-controller peer's delta then reports an
                // empty mask and is elided one step later. The other answer would silently withhold
                // the controller's own update.
                sb.AppendLine($"        public static unsafe bool HasChanged_{safeName}(ref {fullName} c, ref {fullName} b)");
                sb.AppendLine("        {");
                if (hasFixedBuffers)
                {
                    sb.AppendLine($"            fixed ({fullName}* pC = &c)");
                    sb.AppendLine($"            fixed ({fullName}* pB = &b)");
                    sb.AppendLine("            {");
                }
                foreach (var unit in units)
                {
                    sb.AppendLine($"            if ({generateUnitEquality(unit, "c", "b")}) return true;");
                }
                sb.AppendLine("            return false;");
                if (hasFixedBuffers)
                {
                    sb.AppendLine("            }");
                }
                sb.AppendLine("        }");

                sb.AppendLine($"        [BurstCompile]");
                sb.AppendLine($"        [AOT.MonoPInvokeCallback(typeof(SerializeDeltaRawDelegate))]");
                sb.AppendLine($"        public static unsafe void SerializeDeltaRaw_{safeName}(byte* bufferPtr, int bufferCapacity, int* bytesWritten, void* currentPtr, void* baselinePtr, uint targetConnectionId, ulong controllerId)");
                sb.AppendLine("        {");
                sb.AppendLine($"            var writer = new NetShiftBitWriter(bufferPtr, bufferCapacity);");
                sb.AppendLine($"            ref {fullName} c = ref Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AsRef<{fullName}>(currentPtr);");
                sb.AppendLine($"            ref {fullName} b = ref Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AsRef<{fullName}>(baselinePtr);");
                sb.AppendLine($"            bool isController = (targetConnectionId == controllerId);");
                sb.AppendLine($"            bool changed = SerializeDelta_{safeName}(ref writer, ref c, ref b, isController);");
                // Flush first: a bit-packed payload almost always ends mid-byte, and BytesWritten
                // only counts the trailing partial byte once the scratch has been emitted.
                sb.AppendLine($"            writer.Flush();");
                // "Unchanged -> emit nothing". The encoder writes its dirty mask before it writes
                // any field, so BytesWritten is never zero and the native packer could not tell an
                // empty delta from a full one - a completely static world cost ~10 bytes per entity
                // per tick where Quake 3 costs zero. Reporting zero is what lets the packer drop
                // the record, its nine-byte header and all.
                sb.AppendLine($"            *bytesWritten = changed ? writer.BytesWritten : 0;");
                sb.AppendLine("        }");

                var netShiftVars = GetNetShiftVars(symbol);
                if (netShiftVars.Count > 0)
                {
                    var behaviourSymbol = FindBehaviourTypeForState(compilation, symbol);
                    if (behaviourSymbol != null)
                    {
                        string behaviourFullName = behaviourSymbol.ToDisplayString();
                        sb.AppendLine($"        public static void DetectChanges_{safeName}(ref {fullName} current, ref {fullName} baseline, object behaviourObj)");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            if (behaviourObj is {behaviourFullName} behavior)");
                        sb.AppendLine("            {");
                        foreach (var item in netShiftVars)
                        {
                            sb.AppendLine($"                if (!BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftStateSerializerRegistry.AreUnmanagedEqual(current.{item.member.Name}, baseline.{item.member.Name}))");
                            sb.AppendLine("                {");
                            sb.AppendLine($"                    behavior.{item.callbackMethod}(baseline.{item.member.Name}, current.{item.member.Name});");
                            sb.AppendLine("                }");
                        }
                        sb.AppendLine("            }");
                        sb.AppendLine("        }");
                    }
                }

                // Remote interpolation. Emitted only when at least one field opted in with
                // [NetShiftInterpolate], so a struct that says nothing gets no method and its
                // registry slots stay null - which the runtime reads as "snap to newest", the
                // behaviour every existing state struct already had.
                //
                // Two methods, one per blending rung of the degradation ladder documented on
                // HitboxTimeline::get_interpolated_state in NetShiftCore/src/state/lag_comp.rs.
                // That comment is the wire contract; these are the client half of it. The rung is
                // CHOSEN by the caller from how many control points it holds - neither method
                // second-guesses it, and in particular the Catmull one never substitutes a missing
                // endpoint with its neighbour.
                var interpolatedMembers = GetInterpolatedMembers(symbol);
                if (interpolatedMembers.Count > 0)
                {
                    // Rung 2: lerp.
                    sb.AppendLine($"        public static void Interpolate_{safeName}(in {fullName} a, in {fullName} b, float t, out {fullName} result)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            float _t = t < 0f ? 0f : (t > 1f ? 1f : t);");
                    // Every unmarked field - ints, bools, enums, fixed buffers, anything whose
                    // in-between values the server never authored - STEPS rather than blends: it
                    // holds `a` for the whole interval and only takes `b` at the far end. The server
                    // held that value from tick A until tick B, so `a` is what it actually was
                    // throughout; taking `b` early renders a value from the future, which is how a
                    // door reads as open before the tick that opened it.
                    sb.AppendLine("            result = _t >= 1f ? b : a;");
                    foreach (var m in interpolatedMembers)
                    {
                        sb.AppendLine($"            result.{m.Member.Name} = {m.LerpExpression};");
                    }
                    sb.AppendLine("        }");

                    // Rung 3: Catmull-Rom. Only reachable with four evenly spaced control points.
                    sb.AppendLine($"        public static void InterpolateCatmull_{safeName}(in {fullName} p0, in {fullName} p1, in {fullName} p2, in {fullName} p3, float t, out {fullName} result)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            float _t = t < 0f ? 0f : (t > 1f ? 1f : t);");
                    // Same step rule, applied to the bracketing pair. p0/p3 are tangent sources
                    // only - a stepped field never takes a value from outside the interval being
                    // rendered.
                    sb.AppendLine("            result = _t >= 1f ? p2 : p1;");
                    foreach (var m in interpolatedMembers)
                    {
                        sb.AppendLine($"            result.{m.Member.Name} = {m.CatmullExpression};");
                    }
                    sb.AppendLine("        }");
                }
            }

            foreach (var symbol in inputSymbols)
            {
                string fullName = symbol.ToDisplayString();
                string safeName = SafeMemberName(symbol, inputNameCounts);

                var members = GetSerializableMembers(symbol);
                var units = new List<SerializationUnit>();
                var boundedFields = new List<BoundedFieldInfo>();
                int currentShift = 0;
                foreach (var member in members)
                {
                    if (IsBounded(member))
                    {
                        var (min, max, bits, mask) = GetBounds(member);
                        boundedFields.Add(new BoundedFieldInfo
                        {
                            Member = member,
                            Min = min,
                            Max = max,
                            Bits = bits,
                            Mask = mask,
                            Shift = currentShift
                        });
                        currentShift += bits;
                    }
                }

                if (currentShift > 64)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        PackedGroupOverflowDescriptor,
                        symbol.Locations.FirstOrDefault(),
                        safeName, currentShift, 64
                    ));
                }

                // Input uses the same bit-packed profile as state. Two codec implementations that
                // had to agree byte-for-byte produced three wire-compatibility bugs on their own;
                // there is now one implementation and nothing left to disagree.
                var codec = new CodecProfile
                {
                    BitPacked = true,
                    PackingBackingType = "ulong",
                    PackingBits = currentShift
                };

                if (boundedFields.Count > 0)
                {
                    units.Add(new SerializationUnit
                    {
                        IsPackedGroup = true,
                        PackedFields = boundedFields
                    });
                }

                foreach (var member in members)
                {
                    if (!IsBounded(member))
                    {
                        units.Add(new SerializationUnit
                        {
                            IsPackedGroup = false,
                            SingleMember = member
                        });
                    }
                }

                bool hasFixedBuffers = HasFixedBuffers(symbol);
                Func<string, string> getPtr = (tVar) => "pB";

                // SerializeInput
                sb.AppendLine($"        public static unsafe void SerializeInput_{safeName}(ref NetShiftBitWriter writer, {fullName} input)");
                sb.AppendLine("        {");
                if (hasFixedBuffers)
                {
                    sb.AppendLine($"            fixed ({fullName}* pB = &input)");
                    sb.AppendLine("            {");
                }
                else
                {
                    sb.AppendLine($"            {fullName}* pB = &input;");
                }
                foreach (var unit in units)
                {
                    GenerateWriteUnit(sb, unit, "input", null, null, codec, getPtr);
                }
                if (hasFixedBuffers)
                {
                    sb.AppendLine("            }");
                }
                sb.AppendLine("        }");
                sb.AppendLine("");

                // DeserializeInput
                sb.AppendLine($"        public static unsafe {fullName} DeserializeInput_{safeName}(ref NetShiftBitReader reader)");
                sb.AppendLine("        {");
                sb.AppendLine($"            {fullName} input = default;");
                if (hasFixedBuffers)
                {
                    sb.AppendLine($"            fixed ({fullName}* pB = &input)");
                    sb.AppendLine("            {");
                }
                else
                {
                    sb.AppendLine($"            {fullName}* pB = &input;");
                }
                foreach (var unit in units)
                {
                    GenerateReadUnit(sb, unit, "input", null, null, codec, getPtr, "return input;");
                }
                if (hasFixedBuffers)
                {
                    sb.AppendLine("            }");
                }
                sb.AppendLine("            return input;");
                sb.AppendLine("        }");
                sb.AppendLine("");
            }

            sb.AppendLine("    }");
            sb.AppendLine("}");

            context.AddSource("NetShiftStateGenerated.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
        }

        private static bool IsPosition(ISymbol member)
        {
            return member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftPositionAttribute" || a.AttributeClass?.Name == "NetShiftPosition");
        }

        private static bool IsPosition2D(ISymbol member)
        {
            return member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftPosition2DAttribute" || a.AttributeClass?.Name == "NetShiftPosition2D");
        }

        private static bool IsDirection(ISymbol member)
        {
            return member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftDirectionAttribute" || a.AttributeClass?.Name == "NetShiftDirection");
        }

        private static bool IsRotation(ISymbol member)
        {
            return member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftRotationAttribute" || a.AttributeClass?.Name == "NetShiftRotation");
        }

        private static float GetFloat(object val)
        {
            if (val == null) return 0f;
            try
            {
                return System.Convert.ToSingle(val);
            }
            catch
            {
                return 0f;
            }
        }

        private static string GetPositionParams(ISymbol member)
        {
            float minX = float.MinValue, maxX = float.MaxValue, minY = float.MinValue, maxY = float.MaxValue, minZ = float.MinValue, maxZ = float.MaxValue, precision = 0.01f;
            var posAttr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftPositionAttribute" || a.AttributeClass?.Name == "NetShiftPosition");
            if (posAttr != null)
            {
                if (posAttr.ConstructorArguments.Length == 3)
                {
                    float min = GetFloat(posAttr.ConstructorArguments[0].Value);
                    float max = GetFloat(posAttr.ConstructorArguments[1].Value);
                    float prec = GetFloat(posAttr.ConstructorArguments[2].Value);
                    minX = minY = minZ = min;
                    maxX = maxY = maxZ = max;
                    precision = prec;
                }
                foreach (var arg in posAttr.NamedArguments)
                {
                    if (arg.Key == "MinX") minX = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MaxX") maxX = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MinY") minY = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MaxY") maxY = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MinZ") minZ = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MaxZ") maxZ = GetFloat(arg.Value.Value);
                    else if (arg.Key == "Precision") precision = GetFloat(arg.Value.Value);
                }
            }
            string sMinX = (minX == float.MinValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMinX.Data" : $"{minX}f";
            string sMaxX = (maxX == float.MaxValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMaxX.Data" : $"{maxX}f";
            string sMinY = (minY == float.MinValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMinY.Data" : $"{minY}f";
            string sMaxY = (maxY == float.MaxValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMaxY.Data" : $"{maxY}f";
            string sMinZ = (minZ == float.MinValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMinZ.Data" : $"{minZ}f";
            string sMaxZ = (maxZ == float.MaxValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMaxZ.Data" : $"{maxZ}f";
            return $"{sMinX}, {sMaxX}, {sMinY}, {sMaxY}, {sMinZ}, {sMaxZ}, {precision}f";
        }

        private static string GetPosition2DParams(ISymbol member)
        {
            float minX = float.MinValue, maxX = float.MaxValue, minY = float.MinValue, maxY = float.MaxValue, precision = 0.01f;
            var posAttr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftPosition2DAttribute" || a.AttributeClass?.Name == "NetShiftPosition2D");
            if (posAttr != null)
            {
                if (posAttr.ConstructorArguments.Length == 3)
                {
                    float min = GetFloat(posAttr.ConstructorArguments[0].Value);
                    float max = GetFloat(posAttr.ConstructorArguments[1].Value);
                    float prec = GetFloat(posAttr.ConstructorArguments[2].Value);
                    minX = minY = min;
                    maxX = maxY = max;
                    precision = prec;
                }
                foreach (var arg in posAttr.NamedArguments)
                {
                    if (arg.Key == "MinX") minX = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MaxX") maxX = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MinY") minY = GetFloat(arg.Value.Value);
                    else if (arg.Key == "MaxY") maxY = GetFloat(arg.Value.Value);
                    else if (arg.Key == "Precision") precision = GetFloat(arg.Value.Value);
                }
            }
            string sMinX = (minX == float.MinValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMinX.Data" : $"{minX}f";
            string sMaxX = (maxX == float.MaxValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMaxX.Data" : $"{maxX}f";
            string sMinY = (minY == float.MinValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMinY.Data" : $"{minY}f";
            string sMaxY = (maxY == float.MaxValue) ? "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftCompressionUtils.WorldMaxY.Data" : $"{maxY}f";
            return $"{sMinX}, {sMaxX}, {sMinY}, {sMaxY}, {precision}f";
        }

        private static bool HasNetShiftVars(INamedTypeSymbol symbol)
        {
            foreach (var member in symbol.GetMembers())
            {
                if (member is IFieldSymbol || member is IPropertySymbol)
                {
                    if (member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftVarAttribute" || a.AttributeClass?.Name == "NetShiftVar"))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private sealed class InterpolatedMember
        {
            public ISymbol Member;
            /// <summary>Blend between the parameters named `a` and `b`.</summary>
            public string LerpExpression;
            /// <summary>Blend between `p1` and `p2`, with `p0`/`p3` as tangent sources.</summary>
            public string CatmullExpression;
        }

        /// <summary>
        /// Members opted into remote interpolation, each paired with the C# expression for both
        /// blending rungs.
        ///
        /// A member whose type cannot be meaningfully blended is skipped rather than diagnosed here:
        /// it keeps the step behaviour of every unmarked field, so a mislabelled field degrades to
        /// the current behaviour instead of emitting code that will not compile inside the user's
        /// assembly.
        /// </summary>
        private static List<InterpolatedMember> GetInterpolatedMembers(INamedTypeSymbol symbol)
        {
            var result = new List<InterpolatedMember>();

            foreach (var member in symbol.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared) continue;

                ITypeSymbol memberType;
                if (member is IFieldSymbol f && !f.IsConst) memberType = f.Type;
                else if (member is IPropertySymbol p && p.SetMethod != null) memberType = p.Type;
                else continue;

                var attr = member.GetAttributes().FirstOrDefault(a =>
                    a.AttributeClass?.Name == "NetShiftInterpolateAttribute" ||
                    a.AttributeClass?.Name == "NetShiftInterpolate");
                if (attr == null) continue;

                // NetShiftInterpolationMode: 0 = Auto, 1 = Linear, 2 = Spherical.
                int mode = 0;
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int m) mode = m;

                string typeName = memberType.ToDisplayString();
                string lerp = BuildInterpolationExpression(typeName, member.Name, mode, "a", "b");
                if (lerp == null) continue;

                // Every type that can lerp can also spline, and quaternions slerp on both rungs -
                // so this never returns null where the lerp expression did not. It is still checked
                // rather than assumed, because a null here would emit `result.X = ;`.
                string catmull = BuildCatmullExpression(typeName, member.Name, mode);
                if (catmull == null) continue;

                result.Add(new InterpolatedMember
                {
                    Member = member,
                    LerpExpression = lerp,
                    CatmullExpression = catmull
                });
            }

            return result;
        }

        private static bool IsQuaternionType(string typeName)
            => typeName == "UnityEngine.Quaternion" || typeName == "Unity.Mathematics.quaternion";

        private static bool IsVectorType(string typeName)
            => typeName == "UnityEngine.Vector2" || typeName == "UnityEngine.Vector3" || typeName == "UnityEngine.Vector4" ||
               typeName == "Unity.Mathematics.float2" || typeName == "Unity.Mathematics.float3" || typeName == "Unity.Mathematics.float4";

        private static bool IsScalarType(string typeName)
            => typeName == "float" || typeName == "double" || typeName == "System.Single" || typeName == "System.Double";

        private static bool IsDoubleType(string typeName)
            => typeName == "double" || typeName == "System.Double";

        /// <summary>
        /// Maps (field type, requested mode) to a linear blend expression between two named
        /// parameters. Returns null when the pairing has no sensible meaning - a spherical blend of
        /// a float, or any blend of an int - so the caller can leave the field stepping.
        /// </summary>
        private static string BuildInterpolationExpression(string typeName, string memberName, int mode, string aName, string bName)
        {
            const int Linear = 1, Spherical = 2;

            if (IsQuaternionType(typeName))
            {
                // Spherical for quaternions under Auto as well as when asked: a component-wise lerp of
                // two rotations more than a few degrees apart is not a rotation on the unit sphere and
                // reads as a swing through the wrong arc.
                if (mode == Linear) return null;
                return typeName == "UnityEngine.Quaternion"
                    ? $"UnityEngine.Quaternion.Slerp({aName}.{memberName}, {bName}.{memberName}, _t)"
                    : $"Unity.Mathematics.math.slerp({aName}.{memberName}, {bName}.{memberName}, _t)";
            }

            if (mode == Spherical) return null; // spherical is meaningless off a quaternion

            if (IsVectorType(typeName))
            {
                if (typeName.StartsWith("UnityEngine."))
                {
                    string vec = typeName.Substring("UnityEngine.".Length);
                    return $"UnityEngine.{vec}.Lerp({aName}.{memberName}, {bName}.{memberName}, _t)";
                }
                return $"Unity.Mathematics.math.lerp({aName}.{memberName}, {bName}.{memberName}, _t)";
            }

            if (IsScalarType(typeName))
            {
                return IsDoubleType(typeName)
                    ? $"{aName}.{memberName} + ({bName}.{memberName} - {aName}.{memberName}) * (double)_t"
                    : $"{aName}.{memberName} + ({bName}.{memberName} - {aName}.{memberName}) * _t";
            }

            // ints, bools, enums, fixed buffers, custom structs: step.
            return null;
        }

        /// <summary>
        /// The Catmull-Rom counterpart, over the four control points named p0..p3.
        ///
        /// Rotation SLERPS p1→p2 here rather than splining. That is not a shortcut - it is the
        /// contract: lag_comp.rs slerps rotation on every rung of the ladder including the
        /// Catmull one, and a squad/quaternion-spline on this side would put the client on a curve
        /// the server never rewinds to.
        /// </summary>
        private static string BuildCatmullExpression(string typeName, string memberName, int mode)
        {
            const int Linear = 1, Spherical = 2;
            const string Math = "BATTLEOVERRIDE.NetShift.LLAPI.Prediction.NetShiftInterpolationMath";

            if (IsQuaternionType(typeName))
            {
                if (mode == Linear) return null;
                return typeName == "UnityEngine.Quaternion"
                    ? $"UnityEngine.Quaternion.Slerp(p1.{memberName}, p2.{memberName}, _t)"
                    : $"Unity.Mathematics.math.slerp(p1.{memberName}, p2.{memberName}, _t)";
            }

            if (mode == Spherical) return null;

            if (IsVectorType(typeName) || IsScalarType(typeName))
            {
                return $"{Math}.CatmullRom(p0.{memberName}, p1.{memberName}, p2.{memberName}, p3.{memberName}, _t)";
            }

            return null;
        }

        private static List<(ISymbol member, string callbackMethod)> GetNetShiftVars(INamedTypeSymbol symbol)
        {
            var list = new List<(ISymbol member, string callbackMethod)>();
            foreach (var member in symbol.GetMembers())
            {
                if (member is IFieldSymbol || member is IPropertySymbol)
                {
                    var attr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftVarAttribute" || a.AttributeClass?.Name == "NetShiftVar");
                    if (attr != null)
                    {
                        string onChange = null;
                        if (attr.ConstructorArguments.Length > 0)
                        {
                            onChange = attr.ConstructorArguments[0].Value?.ToString();
                        }
                        else
                        {
                            var namedArg = attr.NamedArguments.FirstOrDefault(na => na.Key == "OnChange");
                            if (namedArg.Value.Value != null)
                            {
                                onChange = namedArg.Value.Value.ToString();
                            }
                        }

                        if (!string.IsNullOrEmpty(onChange))
                        {
                            int lastDot = onChange.LastIndexOf('.');
                            if (lastDot >= 0)
                            {
                                onChange = onChange.Substring(lastDot + 1);
                            }
                            list.Add((member, onChange));
                        }
                    }
                }
            }
            return list;
        }

        private static INamedTypeSymbol FindBehaviourTypeForState(Compilation compilation, INamedTypeSymbol stateSymbol)
        {
            var stack = new Stack<INamespaceSymbol>();
            stack.Push(compilation.GlobalNamespace);
            while (stack.Count > 0)
            {
                var ns = stack.Pop();
                foreach (var member in ns.GetMembers())
                {
                    if (member is INamespaceSymbol nestedNs)
                    {
                        stack.Push(nestedNs);
                    }
                    else if (member is INamedTypeSymbol typeSymbol)
                    {
                        var current = typeSymbol.BaseType;
                        while (current != null)
                        {
                            if (current.IsGenericType && current.Name.StartsWith("NetShiftPredictedBehaviour"))
                            {
                                var args = current.TypeArguments;
                                if (args.Length >= 2 && SymbolEqualityComparer.Default.Equals(args[1], stateSymbol))
                                {
                                    return typeSymbol;
                                }
                            }
                            current = current.BaseType;
                        }
                    }
                }
            }
            return null;
        }

        private static bool IsControllerOnly(ISymbol member)
        {
            var attr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftVarAttribute" || a.AttributeClass?.Name == "NetShiftVar");
            if (attr != null)
            {
                foreach (var arg in attr.NamedArguments)
                {
                    if (arg.Key == "ControllerOnly" && arg.Value.Value is bool b && b) return true;
                }
            }
            return false;
        }

        private class SerializationUnit
        {
            public bool IsPackedGroup;
            public List<BoundedFieldInfo> PackedFields;
            public ISymbol SingleMember;
            public bool IsControllerOnly;
        }

        /// <summary>
        /// How the delta emitters name the baseline copy of whatever they are writing or reading.
        /// Null everywhere else, and null IS the instruction to emit the absolute encoding — so a
        /// keyframe, an input struct and any field type without a value-delta form all keep exactly
        /// the code they had.
        ///
        /// <para>Two parts for the same reason the current side has two (<c>typedVar</c> and
        /// <c>memberAccessor</c>): at the top of a struct only the variable is known and the member
        /// name completes it, while a recursion into a nested struct already holds a fully resolved
        /// path and must not have a member name appended twice.</para>
        /// </summary>
        private sealed class BaselineRef
        {
            /// <summary>The baseline struct's identifier — `b` on the write side, `baseline` on the read side.</summary>
            public string Var;

            /// <summary>A resolved accessor, or null to build one from <see cref="Var"/> and the member name.</summary>
            public string Accessor;

            public string Resolve(ISymbol member) => Accessor ?? $"{Var}.{member.Name}";

            public BaselineRef Nested(string accessor) => new BaselineRef { Var = Var, Accessor = accessor };
        }

        /// <summary>
        /// Whether a unit's encoding may be a difference against the baseline rather than the value.
        ///
        /// <para><b>ControllerOnly units are excluded, and it is not a size decision.</b>
        /// <c>SerializeKeyframe</c> writes <c>default(TState)</c> for such a unit when the receiver
        /// is not the controller, and <c>SerializeDelta</c> never sets its mask bit for one — so a
        /// non-controlling peer's copy of that field is a zero the server's baseline knows nothing
        /// about. That is harmless while every record carries the absolute value, because the first
        /// send after control transfers overwrites it. A delta against a baseline the peer does not
        /// hold is instead wrong by the whole difference, forever. The uncompromised fix is to force
        /// a keyframe for the entity on every controller change; this is the carve-out that does not
        /// need one, and it costs the bandwidth of one field on one entity per player.</para>
        /// </summary>
        private static bool UnitAllowsValueDelta(SerializationUnit unit)
        {
            return !unit.IsControllerOnly;
        }

        /// <summary>
        /// The baseline the delta emitters should difference <paramref name="unit"/> against, or
        /// null to keep the absolute encoding.
        ///
        /// <para>Writer and reader both call this with the same unit, so the two cannot disagree
        /// about which form a field took — which they would have to, since the record carries no
        /// per-field flag saying so and <c>DeserializeDelta</c> is not told whether its recipient is
        /// the controller.</para>
        /// </summary>
        private static BaselineRef DeltaBaselineFor(SerializationUnit unit, string baselineVar)
        {
            return UnitAllowsValueDelta(unit) ? new BaselineRef { Var = baselineVar } : null;
        }

        private static Dictionary<string, int> BuildShortNameCounts(IEnumerable<INamedTypeSymbol> symbols)
        {
            var counts = new Dictionary<string, int>();
            foreach (var s in symbols)
            {
                counts.TryGetValue(s.Name, out int existing);
                counts[s.Name] = existing + 1;
            }
            return counts;
        }

        /// <summary>
        /// Identifier fragment used to name a type's generated members. Returns the short name when
        /// it is unique among the types being generated, and a mangled fully-qualified name when it
        /// is not — so a collision resolves itself instead of emitting duplicate members, while the
        /// ordinary case keeps a short identifier callers can reference by hand. Qualifying also
        /// covers nested types and generic arity, which the short name alone discards.
        /// </summary>
        private static string SafeMemberName(INamedTypeSymbol symbol, Dictionary<string, int> shortNameCounts)
        {
            if (!shortNameCounts.TryGetValue(symbol.Name, out int count) || count <= 1)
            {
                return symbol.Name;
            }

            var mangled = new StringBuilder();
            foreach (char c in symbol.ToDisplayString())
            {
                mangled.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return mangled.ToString();
        }

        private struct BoundedFieldInfo
        {
            public ISymbol Member;
            public int Min;
            public int Max;
            public int Bits;
            public ulong Mask;
            public int Shift;
        }

        private static bool IsBounded(ISymbol member)
        {
            return member.GetAttributes().Any(a => a.AttributeClass?.Name == "NetShiftRangeAttribute" || a.AttributeClass?.Name == "NetShiftRange");
        }

        private static (int min, int max, int bits, ulong mask) GetBounds(ISymbol member)
        {
            int min = 0, max = 0;
            var attr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftRangeAttribute" || a.AttributeClass?.Name == "NetShiftRange");
            if (attr != null && attr.ConstructorArguments.Length == 2)
            {
                min = (int)attr.ConstructorArguments[0].Value;
                max = (int)attr.ConstructorArguments[1].Value;
            }
            int range = max - min;
            if (range < 0) range = 0;
            // Compute in 64-bit and cap at 32. `1 << 31` is int.MinValue, so a bare int
            // comparison stays true forever once range reaches 2^30 and the generator spins
            // inside the compiler - an ordinary [NetShiftRange] value would hang the build.
            int bits = 1;
            while (bits < 32 && (1L << bits) <= (long)range)
            {
                bits++;
            }
            ulong mask = (1UL << bits) - 1;
            return (min, max, bits, mask);
        }

        private static bool IsDefaultInteger(ISymbol member, string typeName)
        {
            if (IsBounded(member)) return false;
            return typeName == "int" || typeName == "System.Int32" ||
                   typeName == "uint" || typeName == "System.UInt32" ||
                   typeName == "short" || typeName == "System.Int16" ||
                   typeName == "ushort" || typeName == "System.UInt16";
        }

        private static bool IsFixedBufferWithLength(ISymbol member, out string lengthFieldName)
        {
            lengthFieldName = null;
            if (member is IFieldSymbol field && field.IsFixedSizeBuffer)
            {
                var attr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NetShiftFixedBufferAttribute" || a.AttributeClass?.Name == "NetShiftFixedBuffer");
                if (attr != null && attr.ConstructorArguments.Length == 1)
                {
                    lengthFieldName = attr.ConstructorArguments[0].Value?.ToString();
                    return !string.IsNullOrEmpty(lengthFieldName);
                }
            }
            return false;
        }

        private static bool IsFixedString(string typeName, out string stringTypeSuffix)
        {
            stringTypeSuffix = null;
            if (typeName == "Unity.Collections.FixedString32Bytes" || typeName == "Unity.Collections.FixedString32")
            {
                stringTypeSuffix = "32";
                return true;
            }
            if (typeName == "Unity.Collections.FixedString64Bytes" || typeName == "Unity.Collections.FixedString64")
            {
                stringTypeSuffix = "64";
                return true;
            }
            if (typeName == "Unity.Collections.FixedString128Bytes" || typeName == "Unity.Collections.FixedString128")
            {
                stringTypeSuffix = "128";
                return true;
            }
            if (typeName == "Unity.Collections.FixedString512Bytes" || typeName == "Unity.Collections.FixedString512")
            {
                stringTypeSuffix = "512";
                return true;
            }
            return false;
        }

        private static bool IsNullable(string typeName, out string underlyingType)
        {
            if (typeName.StartsWith("System.Nullable<") && typeName.EndsWith(">"))
            {
                underlyingType = typeName.Substring(16, typeName.Length - 17);
                return true;
            }
            if (typeName.EndsWith("?"))
            {
                underlyingType = typeName.Substring(0, typeName.Length - 1);
                return true;
            }
            underlyingType = null;
            return false;
        }

        private static int GetFixedBufferCapacity(ISymbol member)
        {
            if (member is IFieldSymbol field && field.IsFixedSizeBuffer)
            {
                return field.FixedSize;
            }
            return 0;
        }

        // IFieldSymbol.FixedSize is an ELEMENT count, not a byte count - it only happens
        // to coincide with bytes for `fixed byte`/`fixed sbyte`/`fixed bool`. Every other
        // element type (fixed ushort[56] is 112 bytes, fixed float[8] is 32 bytes, etc.)
        // was previously truncated to FixedSize BYTES, silently dropping the tail of the
        // buffer on the wire and out of the dirty-check MemCmp. This returns the true
        // byte size of the whole fixed buffer.
        private static int GetFixedBufferByteSize(IFieldSymbol field)
        {
            if (!field.IsFixedSizeBuffer) return 0;
            var elem = ((IPointerTypeSymbol)field.Type).PointedAtType;
            int elemSize = elem.SpecialType switch
            {
                SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Boolean => 1,
                SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char => 2,
                SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 4,
                SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double => 8,
                _ => 1,
            };
            return field.FixedSize * elemSize;
        }

        private static int GetFixedBufferElementSize(IFieldSymbol field)
        {
            if (!field.IsFixedSizeBuffer || field.FixedSize == 0) return 1;
            return GetFixedBufferByteSize(field) / field.FixedSize;
        }

        private static bool IsCustomStruct(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol namedType && namedType.IsValueType)
            {
                if (namedType.SpecialType != SpecialType.None) return false;
                // Enums are value types with SpecialType.None, so without this check they
                // fell through as a "custom struct". GetSerializableMembers only returns
                // static/const fields for an enum (the constants), all of which are
                // filtered out, so the write/read branch for IsCustomStruct emitted
                // nothing at all: the field silently serialized to zero bytes and
                // deserialized to default(TEnum). Routing enums out here sends them to
                // the raw-bytes fallback instead, which writes/reads the enum's
                // underlying value directly.
                if (namedType.TypeKind == TypeKind.Enum) return false;
                string fullName = namedType.ToDisplayString();
                // Unity.Mathematics types (float3, float4, quaternion, ...) declare settable
                // swizzle properties that return their OWN type (float3.xyz is a float3), so
                // treating them as "custom structs" to recurse into is an infinite cycle:
                // float3 -> member xyz : float3 -> recurse -> member xyz : float3 -> ...
                // This crashes the compiler with an uncatchable StackOverflowException the
                // first time anyone writes e.g. `public float3 Position;` in a state struct.
                // Routing them to the raw-bytes fallback (like other blittable library types)
                // is both correct and terminates.
                if (fullName.StartsWith("UnityEngine.") || fullName.StartsWith("Unity.Collections.") || fullName.StartsWith("Unity.Mathematics.") || fullName.StartsWith("System.")) return false;
                if (fullName == "BATTLEOVERRIDE.NetShift.LLAPI.Core.NetworkTimer") return false;
                return true;
            }
            return false;
        }

        private static bool HasFixedBuffers(ITypeSymbol type, HashSet<ITypeSymbol> visitedTypes = null)
        {
            if (type == null) return false;
            // Backstop against any self-referential custom struct slipping past
            // IsCustomStruct's known-namespace exclusions (e.g. Unity.Mathematics above) -
            // without this, a cycle here is an uncatchable StackOverflowException that
            // kills the compiler process outright with no diagnostic. Re-visiting a type
            // just means "no NEW fixed buffers found by going further down this cycle",
            // which is a safe, conservative answer for a presence check.
            visitedTypes ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (!visitedTypes.Add(type)) return false;

            var members = GetSerializableMembers(type);
            foreach (var m in members)
            {
                if (m is IFieldSymbol f)
                {
                    if (f.IsFixedSizeBuffer) return true;
                    var fType = f.Type;
                    if (fType is INamedTypeSymbol named && named.OriginalDefinition.ToString() == "System.Nullable<T>")
                    {
                        fType = named.TypeArguments[0];
                    }
                    if (IsCustomStruct(fType) && HasFixedBuffers(fType, visitedTypes)) return true;
                }
                else if (m is IPropertySymbol p)
                {
                    var pType = p.Type;
                    if (pType is INamedTypeSymbol named && named.OriginalDefinition.ToString() == "System.Nullable<T>")
                    {
                        pType = named.TypeArguments[0];
                    }
                    if (IsCustomStruct(pType) && HasFixedBuffers(pType, visitedTypes)) return true;
                }
            }
            return false;
        }

        private static List<ISymbol> GetSerializableMembers(ITypeSymbol type)
        {
            var members = new List<ISymbol>();
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol field && !field.IsStatic && !field.IsConst && !field.IsImplicitlyDeclared)
                {
                    members.Add(field);
                }
                else if (member is IPropertySymbol prop && !prop.IsStatic && !prop.IsIndexer && prop.GetMethod != null && prop.SetMethod != null)
                {
                    members.Add(prop);
                }
            }
            return members;
        }
        private static void GenerateWriteUnit(StringBuilder sb, SerializationUnit unit, string typedVar, string memberAccessor, string overrideTypeName, CodecProfile codec, Func<string, string> getPtr, HashSet<ITypeSymbol> visitedTypes = null, BaselineRef baseline = null)
        {
            string packingBackingType = codec.PackingBackingType;
            // Backstop against a self-referential custom struct that slipped past
            // IsCustomStruct's namespace exclusions: without this, recursing into the
            // same type forever is an uncatchable StackOverflowException that kills the
            // compiler process. visitedTypes.Add(...) returning false (already seen)
            // makes the `IsCustomStruct(memberType) && visitedTypes.Add(memberType)`
            // condition below false, so control falls through to the raw-bytes fallback
            // branch instead of recursing again - the same safe behaviour a type gets if
            // it were excluded from IsCustomStruct in the first place.
            visitedTypes ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (unit.IsPackedGroup)
            {
                sb.AppendLine($"            {{");
                sb.AppendLine($"                {packingBackingType} packedVal = 0;");
                foreach (var f in unit.PackedFields)
                {
                    // Saturate before packing. Masking alone wraps an out-of-range value modulo
                    // 2^bits, so [NetShiftRange(0, 100)] given 130 would arrive as 2 - a silent
                    // change to a different in-range value. Clamping matches what the float
                    // quantizer already does. Widened to long so the comparison is valid for
                    // every backing type the field might have.
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    long __packSrc = (long)({typedVar}.{f.Member.Name});");
                    sb.AppendLine($"                    if (__packSrc < {f.Min}L) __packSrc = {f.Min}L;");
                    sb.AppendLine($"                    else if (__packSrc > {f.Max}L) __packSrc = {f.Max}L;");
                    sb.AppendLine($"                    packedVal |= ({packingBackingType})((({packingBackingType})(__packSrc - {f.Min}L) & ({packingBackingType}){f.Mask}) << {f.Shift});");
                    sb.AppendLine($"                }}");
                }
                // The whole point of the bit path: the group costs its accumulated width, not the
                // width of the smallest primitive that contains it. Three [NetShiftRange] fields
                // totalling 9 bits used to be rounded up to a ushort.
                if (codec.BitPacked)
                    sb.AppendLine($"                writer.WriteBits64(packedVal, {codec.PackingBits});");
                else
                    sb.AppendLine($"                writer.{codec.PackingWriteMethod}(packedVal);");
                sb.AppendLine($"            }}");
            }
            else
            {
                var member = unit.SingleMember;
                var typeName = overrideTypeName ?? (member is IFieldSymbol f1 ? f1.Type.ToString() : ((IPropertySymbol)member).Type.ToString());
                var acc = memberAccessor ?? $"{typedVar}.{member.Name}";
                // Null means "write the absolute value", which is what every non-delta caller wants
                // and what every field type without a value-delta form falls back to below.
                var bacc = baseline?.Resolve(member);
                var memberType = member is IFieldSymbol fField ? fField.Type : ((IPropertySymbol)member).Type;
                if (memberType is INamedTypeSymbol named && named.OriginalDefinition.ToString() == "System.Nullable<T>")
                {
                    memberType = named.TypeArguments[0];
                }

                if (IsNullable(typeName, out var underlyingType))
                {
                    // No value-delta through a nullable: the baseline may be absent where the current
                    // value is present, so there is not always a baseline to difference against, and
                    // a per-record branch on that would have the reader guessing which form it is
                    // looking at from a bit the writer chose for reasons the reader cannot see.
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                const byte HAS_VALUE = 1;");
                    sb.AppendLine($"                const byte NULL_VALUE = 0;");
                    sb.AppendLine($"                writer.WriteByte({acc}.HasValue ? HAS_VALUE : NULL_VALUE);");
                    sb.AppendLine($"                if ({acc}.HasValue)");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    var tempVal = {acc}.Value;");
                    sb.AppendLine($"                    {underlyingType}* pInner = &tempVal;");
                    var innerUnit = new SerializationUnit { IsPackedGroup = false, SingleMember = member };
                    GenerateWriteUnit(sb, innerUnit, typedVar, "tempVal", underlyingType, codec, (tVar) => "pInner", visitedTypes);
                    sb.AppendLine($"                }}");
                    sb.AppendLine($"            }}");
                }
                else if (IsPosition(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {codec.WriteCall("WriteQuantizedVector3Delta", $"in {acc}, in {bacc}, {GetPositionParams(member)}")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteQuantizedVector3", $"in {acc}, {GetPositionParams(member)}")};");
                }
                else if (IsPosition2D(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {codec.WriteCall("WriteQuantizedVector2Delta", $"in {acc}, in {bacc}, {GetPosition2DParams(member)}")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteQuantizedVector2", $"in {acc}, {GetPosition2DParams(member)}")};");
                }
                else if (IsRotation(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {codec.WriteCall("WriteCompressedRotationDelta", $"in {acc}, in {bacc}")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteCompressedRotation", $"in {acc}")};");
                }
                else if (IsDirection(member))
                {
                    if (typeName == "UnityEngine.Vector2")
                        sb.AppendLine($"            {codec.WriteCall("WriteNormalizedVector2", $"in {acc}")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteNormalizedVector3", $"in {acc}")};");
                }
                else if (IsFixedBufferWithLength(member, out var lenField))
                {
                    // The length field and the ushort on the wire count ELEMENTS (matching
                    // what a caller assigns to {lenField}); WriteBytesUnsafe needs BYTES.
                    int elemSize = GetFixedBufferElementSize((IFieldSymbol)member);
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                int maxLen = {GetFixedBufferCapacity(member)};");
                    sb.AppendLine($"                int activeLen = (int){typedVar}.{lenField};");
                    sb.AppendLine($"                activeLen = activeLen < 0 ? 0 : (activeLen > maxLen ? maxLen : activeLen);");
                    sb.AppendLine($"                writer.WriteUShort((ushort)activeLen);");
                    sb.AppendLine($"                writer.WriteBytesUnsafe((byte*)({getPtr(typedVar)}->{member.Name}), activeLen * {elemSize});");
                    sb.AppendLine($"            }}");
                }
                else if (member is IFieldSymbol f && f.IsFixedSizeBuffer)
                {
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                writer.WriteBytesUnsafe((byte*)({getPtr(typedVar)}->{member.Name}), {GetFixedBufferByteSize(f)});");
                    sb.AppendLine($"            }}");
                }
                else if (IsDefaultInteger(member, typeName))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {codec.WriteCall("WriteVarInt32Delta", $"(int){acc}, (int){bacc}")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteVarInt32", $"(int){acc}")};");
                }
                else if (IsFixedString(typeName, out var stringSuffix))
                {
                    sb.AppendLine($"            {codec.WriteCall($"WriteFixedString{stringSuffix}", $"in {acc}")};");
                }
                else if (typeName == "BATTLEOVERRIDE.NetShift.LLAPI.Core.NetworkTimer")
                {
                    if (bacc != null)
                        sb.AppendLine($"            {codec.WriteCall("WriteVarInt32Delta", $"(int){acc}.EndTick, (int){bacc}.EndTick")};");
                    else
                        sb.AppendLine($"            {codec.WriteCall("WriteVarInt32", $"(int){acc}.EndTick")};");
                }
                else if (IsCustomStruct(memberType) && visitedTypes.Add(memberType))
                {
                    var subMembers = GetSerializableMembers(memberType);
                    foreach (var subMember in subMembers)
                    {
                        var subUnit = new SerializationUnit { IsPackedGroup = false, SingleMember = subMember };
                        var subTypeName = subMember is IFieldSymbol fSub ? fSub.Type.ToString() : ((IPropertySymbol)subMember).Type.ToString();
                        GenerateWriteUnit(sb, subUnit, typedVar, $"{acc}.{subMember.Name}", subTypeName, codec, getPtr, visitedTypes,
                            baseline?.Nested($"{bacc}.{subMember.Name}"));
                    }
                }
                else
                {
                    sb.AppendLine($"            {{ var val = {acc}; writer.WriteBytesUnsafe((byte*)Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AddressOf(ref val), Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<{typeName}>()); }}");
                }
            }
        }

        private static void GenerateReadUnit(StringBuilder sb, SerializationUnit unit, string typedVar, string memberAccessor, string overrideTypeName, CodecProfile codec, Func<string, string> getPtr, string fallbackReturn = "return;", HashSet<ITypeSymbol> visitedTypes = null, BaselineRef baseline = null)
        {
            string packingBackingType = codec.PackingBackingType;
            // See the matching comment in GenerateWriteUnit - same cycle backstop.
            visitedTypes ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (unit.IsPackedGroup)
            {
                sb.AppendLine($"            {{");
                sb.AppendLine($"                {packingBackingType} packedVal = 0;");
                if (codec.BitPacked)
                    sb.AppendLine($"                if ({codec.HasBits(codec.PackingBits)}) packedVal = reader.ReadBits64({codec.PackingBits});");
                else
                    sb.AppendLine($"                if ({codec.HasBytes(codec.PackingSize)}) packedVal = reader.{codec.PackingReadMethod}();");
                sb.AppendLine($"                else {fallbackReturn}");
                foreach (var f in unit.PackedFields)
                {
                    var fTypeName = f.Member is IFieldSymbol fSym ? fSym.Type.ToString() : ((IPropertySymbol)f.Member).Type.ToString();
                    sb.AppendLine($"                {typedVar}.{f.Member.Name} = ({fTypeName})({f.Min} + (int)((packedVal >> {f.Shift}) & ({packingBackingType}){f.Mask}));");
                }
                sb.AppendLine($"            }}");
            }
            else
            {
                var member = unit.SingleMember;
                var typeName = overrideTypeName ?? (member is IFieldSymbol f2 ? f2.Type.ToString() : ((IPropertySymbol)member).Type.ToString());
                var acc = memberAccessor ?? $"{typedVar}.{member.Name}";
                // Read off the DeserializeDelta parameter, not off `typed`. `typed = baseline` at the
                // top of that method makes the two equal until this unit is assigned, so either would
                // work today - and one of them stops working the moment a field is decoded in two
                // steps or written twice. Naming the parameter cannot go stale.
                var bacc = baseline?.Resolve(member);
                var memberType = member is IFieldSymbol fField ? fField.Type : ((IPropertySymbol)member).Type;
                if (memberType is INamedTypeSymbol named && named.OriginalDefinition.ToString() == "System.Nullable<T>")
                {
                    memberType = named.TypeArguments[0];
                }

                if (IsNullable(typeName, out var underlyingType))
                {
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                const byte HAS_VALUE = 1;");
                    sb.AppendLine($"                if ({codec.HasBytes(1)})");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    bool hasValue = reader.ReadByte() == HAS_VALUE;");
                    sb.AppendLine($"                    if (hasValue)");
                    sb.AppendLine($"                    {{");
                    sb.AppendLine($"                        {underlyingType} innerVal = default;");
                    sb.AppendLine($"                        {underlyingType}* pInner = &innerVal;");
                    var innerUnit = new SerializationUnit { IsPackedGroup = false, SingleMember = member };
                    GenerateReadUnit(sb, innerUnit, "innerVal", "innerVal", underlyingType, codec, (tVar) => "pInner", fallbackReturn, visitedTypes);
                    sb.AppendLine($"                        {acc} = innerVal;");
                    sb.AppendLine($"                    }}");
                    sb.AppendLine($"                    else");
                    sb.AppendLine($"                    {{");
                    sb.AppendLine($"                        {acc} = null;");
                    sb.AppendLine($"                    }}");
                    sb.AppendLine($"                }}");
                    sb.AppendLine($"                else {fallbackReturn}");
                    sb.AppendLine($"            }}");
                }
                else if (IsPosition(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadQuantizedVector3Delta", $"in {bacc}, {GetPositionParams(member)}, out temp")}; {acc} = temp; }}");
                    else
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadQuantizedVector3", $"{GetPositionParams(member)}, out temp")}; {acc} = temp; }}");
                }
                else if (IsPosition2D(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadQuantizedVector2Delta", $"in {bacc}, {GetPosition2DParams(member)}, out temp")}; {acc} = temp; }}");
                    else
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadQuantizedVector2", $"{GetPosition2DParams(member)}, out temp")}; {acc} = temp; }}");
                }
                else if (IsRotation(member))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadCompressedRotationDelta", $"in {bacc}, out temp")}; {acc} = temp; }}");
                    else
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadCompressedRotation", "out temp")}; {acc} = temp; }}");
                }
                else if (IsDirection(member))
                {
                    if (typeName == "UnityEngine.Vector2")
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadNormalizedVector2", "out temp")}; {acc} = temp; }}");
                    else
                        sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall("ReadNormalizedVector3", "out temp")}; {acc} = temp; }}");
                }
                else if (IsFixedBufferWithLength(member, out var lenField))
                {
                    // activeLen/safeLen count ELEMENTS off the wire (matching the write
                    // side); the bounds check and ReadBytesUnsafe need BYTES, or a
                    // non-byte element type both under-guards the bounds check and
                    // truncates the actual read to the tail of the buffer.
                    int elemSize = GetFixedBufferElementSize((IFieldSymbol)member);
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                int maxLen = {GetFixedBufferCapacity(member)};");
                    sb.AppendLine($"                int activeLen = 0;");
                    sb.AppendLine($"                if ({codec.HasBytes(2)}) activeLen = reader.ReadUShort();");
                    sb.AppendLine($"                else {fallbackReturn}");
                    sb.AppendLine($"                int safeLen = activeLen > maxLen ? maxLen : activeLen;");
                    sb.AppendLine($"                int safeLenBytes = safeLen * {elemSize};");
                    sb.AppendLine($"                if ({codec.HasBytesExpr("safeLenBytes")})");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    reader.ReadBytesUnsafe((byte*)({getPtr(typedVar)}->{member.Name}), safeLenBytes);");
                    sb.AppendLine($"                }}");
                    sb.AppendLine($"                else {fallbackReturn}");
                    sb.AppendLine($"            }}");
                }
                else if (member is IFieldSymbol f && f.IsFixedSizeBuffer)
                {
                    sb.AppendLine($"            {{");
                    sb.AppendLine($"                int size = {GetFixedBufferByteSize(f)};");
                    sb.AppendLine($"                if ({codec.HasBytesExpr("size")})");
                    sb.AppendLine($"                {{");
                    sb.AppendLine($"                    reader.ReadBytesUnsafe((byte*)({getPtr(typedVar)}->{member.Name}), size);");
                    sb.AppendLine($"                }}");
                    sb.AppendLine($"                else {fallbackReturn}");
                    sb.AppendLine($"            }}");
                }
                else if (IsDefaultInteger(member, typeName))
                {
                    if (bacc != null)
                        sb.AppendLine($"            {{ {codec.ReadCall("ReadVarInt32Delta", $"(int){bacc}, out int val")}; {acc} = ({typeName})val; }}");
                    else
                        sb.AppendLine($"            {{ {codec.ReadCall("ReadVarInt32", "out int val")}; {acc} = ({typeName})val; }}");
                }
                else if (IsFixedString(typeName, out var stringSuffix))
                {
                    sb.AppendLine($"            {{ {typeName} temp = default; {codec.ReadCall($"ReadFixedString{stringSuffix}", "out temp")}; {acc} = temp; }}");
                }
                else if (typeName == "BATTLEOVERRIDE.NetShift.LLAPI.Core.NetworkTimer")
                {
                    if (bacc != null)
                        sb.AppendLine($"            {{ {codec.ReadCall("ReadVarInt32Delta", $"(int){bacc}.EndTick, out int val")}; {acc} = new BATTLEOVERRIDE.NetShift.LLAPI.Core.NetworkTimer {{ EndTick = (uint)val }}; }}");
                    else
                        sb.AppendLine($"            {{ {codec.ReadCall("ReadVarInt32", "out int val")}; {acc} = new BATTLEOVERRIDE.NetShift.LLAPI.Core.NetworkTimer {{ EndTick = (uint)val }}; }}");
                }
                else if (IsCustomStruct(memberType) && visitedTypes.Add(memberType))
                {
                    var subMembers = GetSerializableMembers(memberType);
                    foreach (var subMember in subMembers)
                    {
                        var subUnit = new SerializationUnit { IsPackedGroup = false, SingleMember = subMember };
                        var subTypeName = subMember is IFieldSymbol fSub ? fSub.Type.ToString() : ((IPropertySymbol)subMember).Type.ToString();
                        GenerateReadUnit(sb, subUnit, typedVar, $"{acc}.{subMember.Name}", subTypeName, codec, getPtr, fallbackReturn, visitedTypes,
                            baseline?.Nested($"{bacc}.{subMember.Name}"));
                    }
                }
                else
                {
                    sb.AppendLine($"            {{ int size = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<{typeName}>(); if ({codec.HasBytesExpr("size")}) {{ var val = default({typeName}); reader.ReadBytesUnsafe((byte*)Unity.Collections.LowLevel.Unsafe.UnsafeUtility.AddressOf(ref val), size); {acc} = val; }} else {fallbackReturn} }}");
                }
            }
        }
    }
}









