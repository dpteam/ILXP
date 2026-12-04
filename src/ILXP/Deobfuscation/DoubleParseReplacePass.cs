using System;
using System.Collections.Generic;
using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Folds <c>double.Parse("...")</c> and <c>Convert.ToDouble("...")</c> into
    /// <c>ldc.r8</c>, and folds calls to trivial parse wrappers that are called with a
    /// constant string. Ported from the Unscrambler <c>DoubleParseReplace</c> feature.
    ///
    /// The original implementation invoked the resolved BCL method through reflection,
    /// which made the result depend on the culture of the deobfuscator process and could
    /// execute arbitrary overloads. This port is explicit and conservative:
    /// <list type="bullet">
    /// <item>Only the one-argument <c>Double.Parse(string)</c> and
    /// <c>Convert.ToDouble(string)</c> overloads are recognised.</item>
    /// <item>The literal must be a plain decimal number (optional sign, digits, optional
    /// fraction, optional exponent). Separators, currency symbols, whitespace,
    /// <c>NaN</c> and infinities are rejected, so no rounding or grouping rules can
    /// change the value.</item>
    /// <item>Parsing uses <see cref="CultureInfo.InvariantCulture"/> and
    /// <see cref="NumberStyles.Float"/> as required by the deobfuscation pipeline.</item>
    /// <item>Loads that are branch or handler targets are never rewritten.</item>
    /// </list>
    /// </summary>
    internal sealed class DoubleParseReplacePass : IIlPass
    {
        public string Name
        {
            get { return "Double.Parse replacement"; }
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                throw new ArgumentNullException("assembly");
            }

            int changed = 0;
            Dictionary<string, MethodDefinition> helpers = CollectHelpers(assembly);

            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    changed += ProcessType(type, helpers);
                }
            }

            if (helpers.Count != 0)
            {
                changed += RemoveUnusedHelpers(assembly, helpers);
            }
            return changed;
        }

        private static int ProcessType(TypeDefinition type, Dictionary<string, MethodDefinition> helpers)
        {
            int changed = 0;
            foreach (MethodDefinition method in type.Methods)
            {
                changed += ProcessMethod(method, helpers);
            }

            foreach (TypeDefinition nested in type.NestedTypes)
            {
                changed += ProcessType(nested, helpers);
            }
            return changed;
        }

        private static int ProcessMethod(MethodDefinition method, Dictionary<string, MethodDefinition> helpers)
        {
            if (!method.HasBody || method.Body.Instructions.Count == 0)
            {
                return 0;
            }

            int changed = 0;
            try
            {
                MethodBody body = method.Body;
                IList<Instruction> instructions = body.Instructions;
                HashSet<Instruction> targets = CollectTargets(body);

                for (int i = 0; i < instructions.Count; i++)
                {
                    Instruction instruction = instructions[i];
                    if (instruction.OpCode != OpCodes.Call || i < 1)
                    {
                        continue;
                    }

                    MethodReference reference = instruction.Operand as MethodReference;
                    if (reference == null)
                    {
                        continue;
                    }

                    bool isParse = IsParseCall(reference);
                    bool isHelper = !isParse && helpers.ContainsKey(reference.FullName);
                    if (!isParse && !isHelper)
                    {
                        continue;
                    }

                    if (HasPrefixBefore(instructions, i))
                    {
                        continue;
                    }

                    Instruction load = instructions[i - 1];
                    if (load.OpCode != OpCodes.Ldstr || !(load.Operand is string))
                    {
                        // Not a literal: nothing to fold. Do not log, this is the common case.
                        continue;
                    }

                    double value;
                    if (!TryParseInvariant((string)load.Operand, out value))
                    {
                        Log.Info("Double.Parse replacement: left a non-plain literal in '" +
                                 method.FullName + "'.");
                        continue;
                    }

                    if (targets.Contains(load) || targets.Contains(instruction))
                    {
                        Log.Info("Double.Parse replacement: skipped branch target in '" + method.FullName + "'.");
                        continue;
                    }

                    load.OpCode = OpCodes.Nop;
                    load.Operand = null;
                    instruction.OpCode = OpCodes.Ldc_R8;
                    instruction.Operand = value;
                    changed++;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Double.Parse replacement skipped method '" + method.FullName + "'.", ex);
            }
            return changed;
        }

        /// <summary>
        /// Recognises private/internal static helpers whose body is exactly
        /// <c>ldarg.0; call Double.Parse(string); ret</c> (or <c>Convert.ToDouble</c>).
        /// </summary>
        private static bool IsParseHelper(MethodDefinition method)
        {
            if (method == null || !method.HasBody || !method.IsStatic)
            {
                return false;
            }
            if (!method.IsPrivate && !method.IsAssembly)
            {
                return false;
            }
            if (method.IsVirtual || method.IsAbstract || method.IsPInvokeImpl || method.IsRuntime)
            {
                return false;
            }
            if (method.IsConstructor || method.IsSpecialName || method.HasGenericParameters)
            {
                return false;
            }
            if (method.Parameters.Count != 1 || method.ReturnType == null ||
                method.ReturnType.MetadataType != MetadataType.Double ||
                method.Parameters[0].ParameterType.MetadataType != MetadataType.String)
            {
                return false;
            }

            List<Instruction> body = StripNops(method.Body.Instructions);
            if (body.Count != 3 || body[0].OpCode != OpCodes.Ldarg_0 || body[2].OpCode != OpCodes.Ret)
            {
                return false;
            }

            return body[1].OpCode == OpCodes.Call && IsParseCall(body[1].Operand as MethodReference);
        }

        private static Dictionary<string, MethodDefinition> CollectHelpers(AssemblyDefinition assembly)
        {
            Dictionary<string, MethodDefinition> helpers =
                new Dictionary<string, MethodDefinition>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    CollectHelpers(type, helpers);
                }
            }
            return helpers;
        }

        private static void CollectHelpers(TypeDefinition type, Dictionary<string, MethodDefinition> helpers)
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (IsParseHelper(method))
                {
                    helpers[method.FullName] = method;
                }
            }

            foreach (TypeDefinition nested in type.NestedTypes)
            {
                CollectHelpers(nested, helpers);
            }
        }

        /// <summary>
        /// Removes parse helpers that are no longer referenced anywhere in the assembly.
        /// </summary>
        private static int RemoveUnusedHelpers(AssemblyDefinition assembly,
            Dictionary<string, MethodDefinition> helpers)
        {
            ReferenceIndex referenced = CollectReferencedMethods(assembly);
            int removed = 0;
            foreach (MethodDefinition method in helpers.Values)
            {
                if (referenced.Contains(method) || IsEntryPoint(assembly, method))
                {
                    continue;
                }

                TypeDefinition declaring = method.DeclaringType;
                if (declaring == null)
                {
                    continue;
                }

                if (declaring.Methods.Remove(method))
                {
                    removed++;
                    Log.Info("Double.Parse replacement: removed unused helper '" + method.FullName + "'.");
                }
            }
            return removed;
        }

        private static ReferenceIndex CollectReferencedMethods(AssemblyDefinition assembly)
        {
            ReferenceIndex referenced = new ReferenceIndex();
            foreach (ModuleDefinition module in assembly.Modules)
            {
                if (module.EntryPoint != null)
                {
                    referenced.Add(module.EntryPoint);
                }

                foreach (TypeDefinition type in AllTypes(module))
                {
                    foreach (MethodDefinition method in type.Methods)
                    {
                        foreach (MethodReference over in method.Overrides)
                        {
                            referenced.Add(over);
                        }

                        if (!method.HasBody)
                        {
                            continue;
                        }

                        foreach (Instruction instruction in method.Body.Instructions)
                        {
                            referenced.Add(instruction.Operand as MethodReference);
                        }
                    }

                    foreach (CustomAttribute attribute in type.CustomAttributes)
                    {
                        referenced.Add(attribute.Constructor);
                    }
                }
            }
            return referenced;
        }

        /// <summary>
        /// Method names are compared with single quotes removed: the managed IL
        /// assembler keeps the quotes of names written as <c>'Type'::'Method'</c>, so a
        /// reference created from disassembled IL does not carry the metadata spelling.
        /// Quote stripping can only make the scan keep more methods, never remove one
        /// that is still referenced.
        /// </summary>
        private static string Normalize(string text)
        {
            return text == null ? string.Empty : text.Replace("'", string.Empty);
        }

        private static string LooseKey(MethodReference method)
        {
            string declaring = method.DeclaringType == null ? string.Empty : Normalize(method.DeclaringType.Name);
            return declaring + "::" + Normalize(method.Name) + "/" + method.Parameters.Count;
        }

        private static bool IsEntryPoint(AssemblyDefinition assembly, MethodDefinition method)
        {
            foreach (ModuleDefinition module in assembly.Modules)
            {
                if (module.EntryPoint == method)
                {
                    return true;
                }
            }
            return false;
        }

        private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
        {
            List<TypeDefinition> types = new List<TypeDefinition>();
            foreach (TypeDefinition type in module.Types)
            {
                AddType(types, type);
            }
            return types;
        }

        private static void AddType(List<TypeDefinition> types, TypeDefinition type)
        {
            types.Add(type);
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                AddType(types, nested);
            }
        }

        /// <summary>
        /// Matches <c>System.Double.Parse(string)</c> and
        /// <c>System.Convert.ToDouble(string)</c> only.
        /// </summary>
        private static bool IsParseCall(MethodReference reference)
        {
            if (reference == null || reference.HasThis || reference.Parameters.Count != 1 ||
                reference.ReturnType == null || reference.ReturnType.MetadataType != MetadataType.Double ||
                reference.Parameters[0].ParameterType.MetadataType != MetadataType.String)
            {
                return false;
            }

            TypeReference declaring = reference.DeclaringType;
            if (declaring == null)
            {
                return false;
            }

            if (declaring.Namespace == "System" && declaring.Name == "Double" &&
                reference.Name == "Parse")
            {
                return true;
            }

            return declaring.Namespace == "System" && declaring.Name == "Convert" &&
                   reference.Name == "ToDouble";
        }

        /// <summary>
        /// Parses with the invariant culture. Only plain decimal literals are accepted,
        /// so the result cannot depend on grouping or currency rules.
        /// </summary>
        private static bool TryParseInvariant(string text, out double value)
        {
            value = 0.0;
            if (text == null || text.Length == 0 || text.Length > 64 || !IsPlainNumber(text))
            {
                return false;
            }

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return false;
            }
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// Accepts <c>[+-]digits[.digits][e[+-]digits]</c> and nothing else.
        /// </summary>
        private static bool IsPlainNumber(string text)
        {
            int index = 0;
            if (text[index] == '+' || text[index] == '-')
            {
                index++;
            }

            int digits = 0;
            while (index < text.Length && IsDigit(text[index]))
            {
                index++;
                digits++;
            }

            if (index < text.Length && text[index] == '.')
            {
                index++;
                while (index < text.Length && IsDigit(text[index]))
                {
                    index++;
                    digits++;
                }
            }

            if (digits == 0)
            {
                return false;
            }

            if (index < text.Length && (text[index] == 'e' || text[index] == 'E'))
            {
                index++;
                if (index < text.Length && (text[index] == '+' || text[index] == '-'))
                {
                    index++;
                }

                int exponentDigits = 0;
                while (index < text.Length && IsDigit(text[index]))
                {
                    index++;
                    exponentDigits++;
                }
                if (exponentDigits == 0)
                {
                    return false;
                }
            }

            return index == text.Length;
        }

        private static bool IsDigit(char value)
        {
            return value >= '0' && value <= '9';
        }

        private static bool HasPrefixBefore(IList<Instruction> instructions, int index)
        {
            return index > 0 && instructions[index - 1].OpCode.OpCodeType == OpCodeType.Prefix;
        }

        private static HashSet<Instruction> CollectTargets(MethodBody body)
        {
            HashSet<Instruction> targets = new HashSet<Instruction>();
            foreach (Instruction instruction in body.Instructions)
            {
                Instruction target = instruction.Operand as Instruction;
                if (target != null)
                {
                    targets.Add(target);
                }

                Instruction[] array = instruction.Operand as Instruction[];
                if (array != null)
                {
                    foreach (Instruction item in array)
                    {
                        if (item != null)
                        {
                            targets.Add(item);
                        }
                    }
                }
            }

            foreach (ExceptionHandler handler in body.ExceptionHandlers)
            {
                AddIfNotNull(targets, handler.TryStart);
                AddIfNotNull(targets, handler.TryEnd);
                AddIfNotNull(targets, handler.HandlerStart);
                AddIfNotNull(targets, handler.HandlerEnd);
                AddIfNotNull(targets, handler.FilterStart);
            }
            return targets;
        }

        private static void AddIfNotNull(HashSet<Instruction> targets, Instruction instruction)
        {
            if (instruction != null)
            {
                targets.Add(instruction);
            }
        }

        private static List<Instruction> StripNops(IList<Instruction> instructions)
        {
            List<Instruction> result = new List<Instruction>(instructions.Count);
            foreach (Instruction instruction in instructions)
            {
                if (instruction.OpCode != OpCodes.Nop)
                {
                    result.Add(instruction);
                }
            }
            return result;
        }

        /// <summary>
        /// Index of every method reference in the assembly. Two keys are kept: the
        /// exact (quote-normalised) full name and a loose key that ignores parameter
        /// types. A candidate is considered referenced when either key matches, so an
        /// unusual reference spelling can only keep a helper alive.
        /// </summary>
        private sealed class ReferenceIndex
        {
            private readonly HashSet<string> exact;
            private readonly HashSet<string> loose;

            public ReferenceIndex()
            {
                exact = new HashSet<string>(StringComparer.Ordinal);
                loose = new HashSet<string>(StringComparer.Ordinal);
            }

            public void Add(MethodReference reference)
            {
                if (reference == null)
                {
                    return;
                }

                exact.Add(Normalize(reference.FullName));
                loose.Add(LooseKey(reference));
            }

            public bool Contains(MethodDefinition method)
            {
                if (method == null)
                {
                    return true;
                }
                return exact.Contains(Normalize(method.FullName)) || loose.Contains(LooseKey(method));
            }
        }
    }
}
