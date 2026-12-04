using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Replaces conversions to <see cref="int"/> whose operand is a compile-time
    /// constant with the resulting constant, and inlines tiny conversion helpers.
    ///
    /// The pass is ported from the Unscrambler <c>ConvertToIntReplace</c> feature but
    /// deliberately stricter:
    /// <list type="bullet">
    /// <item><c>ldc.r8 c; call Convert::ToInt32(double)</c> becomes <c>ldc.i4</c> only
    /// when <see cref="Convert.ToInt32(double)"/> is known not to throw for <c>c</c>.
    /// NaN, infinities and values outside the <see cref="int"/> range are left alone
    /// because folding them would silently drop an <see cref="OverflowException"/>.</item>
    /// <item>The two-constant arithmetic form (<c>ldc.r8 a; ldc.r8 b; add; call
    /// Convert::ToInt32</c>) is folded with real IEEE arithmetic, so a division by
    /// zero or an overflow is rejected instead of folded.</item>
    /// <item>Private/internal static helpers whose body is exactly
    /// <c>ldarg.0; conv.i4; ret</c> are inlined as <c>conv.i4</c> at every call site.
    /// Helpers whose body is <c>ldarg.0; call Convert::ToInt32; ret</c> are folded at
    /// call sites that pass a constant.</item>
    /// <item>Any instruction that is a branch target, a switch target or an exception
    /// handler boundary is never touched, so no path can enter the middle of a folded
    /// expression.</item>
    /// </list>
    ///
    /// The pass never removes a helper that is still referenced from any module of the
    /// assembly (IL operands, overrides, entry points).
    /// </summary>
    internal sealed class ConvertToIntReplacePass : IIlPass
    {
        public string Name
        {
            get { return "Convert.ToInt32 replacement"; }
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                throw new ArgumentNullException("assembly");
            }

            int changed = 0;
            Dictionary<string, ConversionHelper> helpers = CollectHelpers(assembly);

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

        private static int ProcessType(TypeDefinition type, Dictionary<string, ConversionHelper> helpers)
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

        private static int ProcessMethod(MethodDefinition method, Dictionary<string, ConversionHelper> helpers)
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
                    if (instruction.OpCode != OpCodes.Call)
                    {
                        continue;
                    }

                    MethodReference reference = instruction.Operand as MethodReference;
                    if (reference == null)
                    {
                        continue;
                    }

                    bool single;
                    if (IsConversionCall(reference, out single))
                    {
                        int value;
                        if (TryFoldConstantCall(instructions, i, single, targets, out value))
                        {
                            SetInt32(instruction, value);
                            changed++;
                        }
                        continue;
                    }

                    ConversionHelper helper;
                    if (!helpers.TryGetValue(reference.FullName, out helper))
                    {
                        continue;
                    }

                    if (helper.Inline)
                    {
                        if (HasPrefixBefore(instructions, i))
                        {
                            Log.Info("Convert.ToInt32 replacement: skipped prefixed call in '" + method.FullName + "'.");
                            continue;
                        }

                        instruction.OpCode = helper.ConvOpCode;
                        instruction.Operand = null;
                        changed++;
                        continue;
                    }

                    if (helper.FoldConstants && i >= 1 && !HasPrefixBefore(instructions, i))
                    {
                        double constant;
                        int value;
                        if (TryGetFloatingConstant(instructions[i - 1], helper.Single, out constant) &&
                            TryConvertToInt32(constant, out value) &&
                            !targets.Contains(instructions[i - 1]) &&
                            !targets.Contains(instruction))
                        {
                            instructions[i - 1].OpCode = OpCodes.Nop;
                            instructions[i - 1].Operand = null;
                            SetInt32(instruction, value);
                            changed++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Convert.ToInt32 replacement skipped method '" + method.FullName + "'.", ex);
            }
            return changed;
        }

        /// <summary>
        /// Folds a direct conversion call. <paramref name="index"/> points at the call
        /// instruction; on success the call is left for the caller to rewrite and the
        /// consumed loads have already been turned into NOPs.
        /// </summary>
        private static bool TryFoldConstantCall(IList<Instruction> instructions, int index, bool single,
            HashSet<Instruction> targets, out int value)
        {
            value = 0;
            if (HasPrefixBefore(instructions, index))
            {
                return false;
            }

            // ldc.r8 a; ldc.r8 b; add|sub|mul|div|rem; call Convert.ToInt32(double)
            if (!single && index >= 3 && IsArithmetic(instructions[index - 1].OpCode))
            {
                double left;
                double right;
                if (TryGetFloatingConstant(instructions[index - 3], false, out left) &&
                    TryGetFloatingConstant(instructions[index - 2], false, out right))
                {
                    double combined;
                    if (TryCombine(instructions[index - 1].OpCode, left, right, out combined) &&
                        TryConvertToInt32(combined, out value) &&
                        !IsTarget(targets, instructions[index - 3]) &&
                        !IsTarget(targets, instructions[index - 2]) &&
                        !IsTarget(targets, instructions[index - 1]) &&
                        !IsTarget(targets, instructions[index]))
                    {
                        Nop(instructions[index - 3]);
                        Nop(instructions[index - 2]);
                        Nop(instructions[index - 1]);
                        return true;
                    }
                }
            }

            // ldc.r8 c; call Convert.ToInt32(double)
            if (index >= 1)
            {
                Instruction load = instructions[index - 1];
                double constant;
                if (TryGetFloatingConstant(load, single, out constant) &&
                    TryConvertToInt32(constant, out value) &&
                    !IsTarget(targets, load) &&
                    !IsTarget(targets, instructions[index]))
                {
                    Nop(load);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Recognises the conversion helpers emitted by obfuscators. Only private or
        /// internal static methods with a single floating point parameter are considered.
        /// </summary>
        private static bool TryGetConversionHelper(MethodDefinition method, out ConversionHelper helper)
        {
            helper = null;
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
                method.ReturnType.MetadataType != MetadataType.Int32)
            {
                return false;
            }

            MetadataType parameterType = method.Parameters[0].ParameterType.MetadataType;
            bool single;
            if (parameterType == MetadataType.Double)
            {
                single = false;
            }
            else if (parameterType == MetadataType.Single)
            {
                single = true;
            }
            else
            {
                return false;
            }

            List<Instruction> body = StripNops(method.Body.Instructions);
            if (body.Count != 3 || body[0].OpCode != OpCodes.Ldarg_0 || body[2].OpCode != OpCodes.Ret)
            {
                return false;
            }

            OpCode middle = body[1].OpCode;
            if (middle == OpCodes.Conv_I4 || middle == OpCodes.Conv_Ovf_I4)
            {
                helper = new ConversionHelper();
                helper.Method = method;
                helper.Inline = true;
                helper.ConvOpCode = middle;
                helper.Single = single;
                return true;
            }

            if (middle == OpCodes.Call)
            {
                MethodReference called = body[1].Operand as MethodReference;
                bool calledSingle;
                if (IsConversionCall(called, out calledSingle) && calledSingle == single)
                {
                    helper = new ConversionHelper();
                    helper.Method = method;
                    helper.FoldConstants = true;
                    helper.Single = single;
                    return true;
                }
            }
            return false;
        }

        private static Dictionary<string, ConversionHelper> CollectHelpers(AssemblyDefinition assembly)
        {
            Dictionary<string, ConversionHelper> helpers =
                new Dictionary<string, ConversionHelper>(StringComparer.Ordinal);
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    CollectHelpers(type, helpers);
                }
            }
            return helpers;
        }

        private static void CollectHelpers(TypeDefinition type, Dictionary<string, ConversionHelper> helpers)
        {
            foreach (MethodDefinition method in type.Methods)
            {
                ConversionHelper helper;
                if (TryGetConversionHelper(method, out helper))
                {
                    helpers[method.FullName] = helper;
                }
            }

            foreach (TypeDefinition nested in type.NestedTypes)
            {
                CollectHelpers(nested, helpers);
            }
        }

        /// <summary>
        /// Deletes recognised helpers that no longer have any reference in the assembly.
        /// The reference scan covers every instruction operand, method override, entry
        /// point and custom attribute constructor of every module.
        /// </summary>
        private static int RemoveUnusedHelpers(AssemblyDefinition assembly,
            Dictionary<string, ConversionHelper> helpers)
        {
            ReferenceIndex referenced = CollectReferencedMethods(assembly);
            int removed = 0;
            foreach (ConversionHelper helper in helpers.Values)
            {
                MethodDefinition method = helper.Method;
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
                    Log.Info("Convert.ToInt32 replacement: removed unused helper '" + method.FullName + "'.");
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

        /// <summary>Matches <c>System.Convert.ToInt32</c> and the VB conversion helpers.</summary>
        private static bool IsConversionCall(MethodReference reference, out bool single)
        {
            single = false;
            if (reference == null || reference.HasThis || reference.Parameters.Count != 1 ||
                reference.ReturnType == null || reference.ReturnType.MetadataType != MetadataType.Int32)
            {
                return false;
            }

            TypeReference declaring = reference.DeclaringType;
            if (declaring == null)
            {
                return false;
            }

            bool convert = declaring.Namespace == "System" && declaring.Name == "Convert" &&
                           reference.Name == "ToInt32";
            bool visualBasic = declaring.Namespace == "Microsoft.VisualBasic.CompilerServices" &&
                               declaring.Name == "Conversions" && reference.Name == "ToInteger";
            if (!convert && !visualBasic)
            {
                return false;
            }

            MetadataType parameterType = reference.Parameters[0].ParameterType.MetadataType;
            if (parameterType == MetadataType.Double)
            {
                return true;
            }
            if (parameterType == MetadataType.Single)
            {
                single = true;
                return true;
            }
            return false;
        }

        private static bool IsArithmetic(OpCode opcode)
        {
            Code code = opcode.Code;
            return code == Code.Add || code == Code.Sub || code == Code.Mul ||
                   code == Code.Div || code == Code.Rem;
        }

        private static bool TryCombine(OpCode opcode, double left, double right, out double value)
        {
            value = 0.0;
            switch (opcode.Code)
            {
                case Code.Add:
                    value = left + right;
                    return true;
                case Code.Sub:
                    value = left - right;
                    return true;
                case Code.Mul:
                    value = left * right;
                    return true;
                case Code.Div:
                    value = left / right;
                    return true;
                case Code.Rem:
                    value = left % right;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Mirrors <see cref="Convert.ToInt32(double)"/> exactly, including banker's
        /// rounding. Returns false when the runtime call would throw, so the original
        /// throwing instruction is preserved.
        /// </summary>
        private static bool TryConvertToInt32(double value, out int result)
        {
            result = 0;
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return false;
            }

            try
            {
                result = Convert.ToInt32(value);
                return true;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static bool TryGetFloatingConstant(Instruction instruction, bool single, out double value)
        {
            value = 0.0;
            if (single)
            {
                if (instruction.OpCode.Code != Code.Ldc_R4 || !(instruction.Operand is float))
                {
                    return false;
                }
                value = (float)instruction.Operand;
                return true;
            }

            if (instruction.OpCode.Code != Code.Ldc_R8 || !(instruction.Operand is double))
            {
                return false;
            }
            value = (double)instruction.Operand;
            return true;
        }

        private static bool HasPrefixBefore(IList<Instruction> instructions, int index)
        {
            return index > 0 && instructions[index - 1].OpCode.OpCodeType == OpCodeType.Prefix;
        }

        private static bool IsTarget(HashSet<Instruction> targets, Instruction instruction)
        {
            return targets.Contains(instruction);
        }

        private static void Nop(Instruction instruction)
        {
            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
        }

        /// <summary>Writes the constant with the smallest valid <c>ldc.i4</c> encoding.</summary>
        private static void SetInt32(Instruction instruction, int value)
        {
            switch (value)
            {
                case -1:
                    instruction.OpCode = OpCodes.Ldc_I4_M1;
                    instruction.Operand = null;
                    return;
                case 0:
                    instruction.OpCode = OpCodes.Ldc_I4_0;
                    instruction.Operand = null;
                    return;
                case 1:
                    instruction.OpCode = OpCodes.Ldc_I4_1;
                    instruction.Operand = null;
                    return;
                case 2:
                    instruction.OpCode = OpCodes.Ldc_I4_2;
                    instruction.Operand = null;
                    return;
                case 3:
                    instruction.OpCode = OpCodes.Ldc_I4_3;
                    instruction.Operand = null;
                    return;
                case 4:
                    instruction.OpCode = OpCodes.Ldc_I4_4;
                    instruction.Operand = null;
                    return;
                case 5:
                    instruction.OpCode = OpCodes.Ldc_I4_5;
                    instruction.Operand = null;
                    return;
                case 6:
                    instruction.OpCode = OpCodes.Ldc_I4_6;
                    instruction.Operand = null;
                    return;
                case 7:
                    instruction.OpCode = OpCodes.Ldc_I4_7;
                    instruction.Operand = null;
                    return;
                case 8:
                    instruction.OpCode = OpCodes.Ldc_I4_8;
                    instruction.Operand = null;
                    return;
                default:
                    if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
                    {
                        instruction.OpCode = OpCodes.Ldc_I4_S;
                        instruction.Operand = (sbyte)value;
                        return;
                    }
                    instruction.OpCode = OpCodes.Ldc_I4;
                    instruction.Operand = value;
                    return;
            }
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

        /// <summary>A recognised conversion helper in the processed assembly.</summary>
        private sealed class ConversionHelper
        {
            public MethodDefinition Method;

            /// <summary>True when every call can be replaced by <see cref="ConvOpCode"/>.</summary>
            public bool Inline;

            /// <summary>The conversion instruction used when <see cref="Inline"/> is set.</summary>
            public OpCode ConvOpCode;

            /// <summary>True when constant arguments can be folded.</summary>
            public bool FoldConstants;

            /// <summary>True when the helper takes a <see cref="float"/> instead of a <see cref="double"/>.</summary>
            public bool Single;
        }
    }
}
