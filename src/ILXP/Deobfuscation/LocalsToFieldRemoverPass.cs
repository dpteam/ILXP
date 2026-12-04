using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Undoes the "locals to fields" obfuscation: a local variable is hoisted into a
    /// private static field so that the method body no longer shows a local and two
    /// methods can be made to share storage.
    ///
    /// A field is converted back into a local only when all of the following hold:
    ///
    /// <list type="bullet">
    /// <item><description>it is a private static field without a constant value;</description></item>
    /// <item><description>it is referenced by exactly one method in the whole assembly, and
    /// only through <c>ldsfld</c> and <c>stsfld</c> (taking its address keeps it);</description></item>
    /// <item><description>every read is preceded by a write on every path through the method,
    /// including paths that enter through an exception handler;</description></item>
    /// <item><description>no call happens between a write and a read, so a re-entrant call
    /// (or a callback) cannot observe or overwrite the value in between.</description></item>
    /// </list>
    ///
    /// Together those conditions mean the field never holds a value across a method
    /// boundary that anybody could observe, so replacing it by a real local is exact.
    /// The field is removed once it has no reference left.
    /// </summary>
    internal sealed class LocalsToFieldRemoverPass : IIlPass
    {
        public string Name
        {
            get { return "locals-to-fields remover"; }
        }

        /// <summary>All accesses of one candidate field, grouped by the method that uses it.</summary>
        private sealed class FieldUse
        {
            public FieldDefinition Field;
            public MethodDefinition Method;
            public List<Instruction> Loads = new List<Instruction>();
            public List<Instruction> Stores = new List<Instruction>();
            public bool HasAddress;
            public bool UsedByAnotherMethod;
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                return 0;
            }

            int changes = 0;
            List<FieldDefinition> emptied = new List<FieldDefinition>();
            foreach (ModuleDefinition module in assembly.Modules)
            {
                changes += ProcessModule(module, emptied);
            }

            foreach (FieldDefinition field in emptied)
            {
                try
                {
                    if (field.DeclaringType != null && field.DeclaringType.Fields.Contains(field))
                    {
                        field.DeclaringType.Fields.Remove(field);
                        Log.Info("locals-to-fields: removed field " + field.FullName);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("locals-to-fields: cannot remove " + field.FullName + ": " + ex.Message);
                }
            }
            return changes;
        }

        private static int ProcessModule(ModuleDefinition module, List<FieldDefinition> emptied)
        {
            HashSet<FieldDefinition> candidates = CollectCandidates(module);
            if (candidates.Count == 0)
            {
                return 0;
            }

            Dictionary<FieldDefinition, FieldUse> uses = CollectUses(module, candidates);
            int changes = 0;
            foreach (KeyValuePair<FieldDefinition, FieldUse> pair in uses)
            {
                FieldUse use = pair.Value;
                if (use.UsedByAnotherMethod || use.HasAddress)
                {
                    continue;
                }
                if (use.Stores.Count == 0 || use.Loads.Count == 0)
                {
                    continue;
                }

                try
                {
                    if (!IsDefinitelyAssignedBeforeEveryRead(use))
                    {
                        continue;
                    }

                    Rewrite(use);
                    changes += use.Loads.Count + use.Stores.Count;
                    emptied.Add(use.Field);
                }
                catch (Exception ex)
                {
                    Log.Warn("locals-to-fields: skipped " + use.Field.FullName + ": " + ex.Message);
                }
            }
            return changes;
        }

        private static HashSet<FieldDefinition> CollectCandidates(ModuleDefinition module)
        {
            HashSet<FieldDefinition> candidates = new HashSet<FieldDefinition>();
            foreach (TypeDefinition type in AllTypes(module))
            {
                if (type.HasGenericParameters)
                {
                    // A static field of a generic type is per instantiation; its type may
                    // mention type parameters, which is not a valid local type here.
                    continue;
                }

                foreach (FieldDefinition field in type.Fields)
                {
                    if (!field.IsStatic || !field.IsPrivate)
                    {
                        continue;
                    }
                    if (field.IsLiteral || field.IsInitOnly || field.HasConstant)
                    {
                        continue;
                    }
                    if (field.FieldType == null || field.FieldType.IsByReference)
                    {
                        continue;
                    }
                    if (field.FieldType.MetadataType == MetadataType.Void)
                    {
                        continue;
                    }
                    if (HasThreadStaticAttribute(field))
                    {
                        continue;
                    }
                    candidates.Add(field);
                }
            }
            return candidates;
        }

        private static Dictionary<FieldDefinition, FieldUse> CollectUses(ModuleDefinition module,
            HashSet<FieldDefinition> candidates)
        {
            Dictionary<FieldDefinition, FieldUse> uses = new Dictionary<FieldDefinition, FieldUse>();
            foreach (TypeDefinition type in AllTypes(module))
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                    {
                        continue;
                    }

                    foreach (Instruction instruction in method.Body.Instructions)
                    {
                        Code code = instruction.OpCode.Code;
                        if (code != Code.Ldsfld && code != Code.Stsfld && code != Code.Ldsflda)
                        {
                            continue;
                        }

                        FieldReference reference = instruction.Operand as FieldReference;
                        if (reference == null)
                        {
                            continue;
                        }

                        FieldDefinition field = ResolveField(reference);
                        if (field == null || !candidates.Contains(field))
                        {
                            continue;
                        }

                        FieldUse use;
                        if (!uses.TryGetValue(field, out use))
                        {
                            use = new FieldUse();
                            use.Field = field;
                            use.Method = method;
                            uses.Add(field, use);
                        }
                        else if (!ReferenceEquals(use.Method, method))
                        {
                            use.UsedByAnotherMethod = true;
                        }

                        if (code == Code.Ldsflda)
                        {
                            use.HasAddress = true;
                        }
                        else if (code == Code.Ldsfld)
                        {
                            use.Loads.Add(instruction);
                        }
                        else
                        {
                            use.Stores.Add(instruction);
                        }
                    }
                }
            }
            return uses;
        }

        /// <summary>
        /// Forward data-flow over the method body. Two facts are tracked: the field has
        /// been written on every path that reaches this instruction, and no call has
        /// happened since the last write. A read is only safe when both hold.
        /// </summary>
        private static bool IsDefinitelyAssignedBeforeEveryRead(FieldUse use)
        {
            MethodBody body = use.Method.Body;
            int count = body.Instructions.Count;
            if (count == 0)
            {
                return false;
            }

            Dictionary<Instruction, int> index = new Dictionary<Instruction, int>(count);
            for (int i = 0; i < count; i++)
            {
                index[body.Instructions[i]] = i;
            }

            bool[] assigned = new bool[count];
            bool[] clean = new bool[count];
            bool[] seen = new bool[count];
            Stack<int> work = new Stack<int>();

            Seed(0, assigned, clean, seen, work);

            // A handler (and a filter) can be entered from any point of the protected
            // region, so it starts out as "nothing is known to be assigned".
            foreach (ExceptionHandler handler in body.ExceptionHandlers)
            {
                int start;
                if (handler.HandlerStart != null && index.TryGetValue(handler.HandlerStart, out start))
                {
                    Seed(start, assigned, clean, seen, work);
                }
                if (handler.FilterStart != null && index.TryGetValue(handler.FilterStart, out start))
                {
                    Seed(start, assigned, clean, seen, work);
                }
            }

            while (work.Count > 0)
            {
                int position = work.Pop();
                Instruction instruction = body.Instructions[position];
                bool isAssigned = assigned[position];
                bool isClean = clean[position];

                if (IsFieldStore(instruction, use.Field))
                {
                    isAssigned = true;
                    isClean = true;
                }
                else if (IsFieldLoad(instruction, use.Field))
                {
                    if (!isAssigned || !isClean)
                    {
                        return false;
                    }
                }
                else if (IsCallLike(instruction))
                {
                    isClean = false;
                }

                Instruction branch = instruction.Operand as Instruction;
                if (branch != null &&
                    (instruction.OpCode.OperandType == OperandType.InlineBrTarget ||
                     instruction.OpCode.OperandType == OperandType.ShortInlineBrTarget))
                {
                    int target;
                    if (index.TryGetValue(branch, out target))
                    {
                        Propagate(target, isAssigned, isClean, assigned, clean, seen, work);
                    }
                    continue;
                }

                Instruction[] table = instruction.Operand as Instruction[];
                if (table != null)
                {
                    foreach (Instruction item in table)
                    {
                        int target;
                        if (item != null && index.TryGetValue(item, out target))
                        {
                            Propagate(target, isAssigned, isClean, assigned, clean, seen, work);
                        }
                    }
                }

                if (EndsBlock(instruction))
                {
                    continue;
                }

                if (position + 1 < count)
                {
                    Propagate(position + 1, isAssigned, isClean, assigned, clean, seen, work);
                }
            }

            // Reads that the walk never reached are unreachable code; converting them
            // would produce a body whose locals are not obviously initialised, so bail.
            foreach (Instruction load in use.Loads)
            {
                int position;
                if (!index.TryGetValue(load, out position) || !seen[position])
                {
                    return false;
                }
            }
            foreach (Instruction store in use.Stores)
            {
                int position;
                if (!index.TryGetValue(store, out position) || !seen[position])
                {
                    return false;
                }
            }
            return true;
        }

        private static void Seed(int position, bool[] assigned, bool[] clean, bool[] seen,
            Stack<int> work)
        {
            if (seen[position])
            {
                return;
            }
            seen[position] = true;
            assigned[position] = false;
            clean[position] = false;
            work.Push(position);
        }

        private static void Propagate(int position, bool assignedValue, bool cleanValue,
            bool[] assigned, bool[] clean, bool[] seen, Stack<int> work)
        {
            if (position < 0 || position >= assigned.Length)
            {
                return;
            }

            if (!seen[position])
            {
                seen[position] = true;
                assigned[position] = assignedValue;
                clean[position] = cleanValue;
                work.Push(position);
                return;
            }

            // Merging only ever removes knowledge, which makes the walk terminate.
            bool mergedAssigned = assigned[position] && assignedValue;
            bool mergedClean = clean[position] && cleanValue;
            if (mergedAssigned != assigned[position] || mergedClean != clean[position])
            {
                assigned[position] = mergedAssigned;
                clean[position] = mergedClean;
                work.Push(position);
            }
        }

        private static void Rewrite(FieldUse use)
        {
            MethodBody body = use.Method.Body;
            VariableDefinition local = new VariableDefinition(use.Field.FieldType);
            local.Name = "V_" + body.Variables.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            body.Variables.Add(local);

            foreach (Instruction load in use.Loads)
            {
                load.OpCode = OpCodes.Ldloc;
                load.Operand = local;
            }
            foreach (Instruction store in use.Stores)
            {
                store.OpCode = OpCodes.Stloc;
                store.Operand = local;
            }
        }

        private static bool IsFieldStore(Instruction instruction, FieldDefinition field)
        {
            if (instruction.OpCode.Code != Code.Stsfld)
            {
                return false;
            }
            return ReferenceEquals(ResolveField(instruction.Operand as FieldReference), field);
        }

        private static bool IsFieldLoad(Instruction instruction, FieldDefinition field)
        {
            if (instruction.OpCode.Code != Code.Ldsfld)
            {
                return false;
            }
            return ReferenceEquals(ResolveField(instruction.Operand as FieldReference), field);
        }

        private static bool IsCallLike(Instruction instruction)
        {
            Code code = instruction.OpCode.Code;
            return code == Code.Call ||
                   code == Code.Callvirt ||
                   code == Code.Calli ||
                   code == Code.Newobj ||
                   code == Code.Jmp;
        }

        private static bool EndsBlock(Instruction instruction)
        {
            switch (instruction.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                case FlowControl.Return:
                case FlowControl.Throw:
                    return true;
                default:
                    Code code = instruction.OpCode.Code;
                    return code == Code.Throw ||
                           code == Code.Rethrow ||
                           code == Code.Endfinally ||
                           code == Code.Endfilter;
            }
        }

        private static FieldDefinition ResolveField(FieldReference reference)
        {
            if (reference == null)
            {
                return null;
            }

            FieldDefinition definition = reference as FieldDefinition;
            if (definition != null)
            {
                return definition;
            }

            try
            {
                return reference.Resolve();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool HasThreadStaticAttribute(FieldDefinition field)
        {
            if (!field.HasCustomAttributes)
            {
                return false;
            }

            foreach (CustomAttribute attribute in field.CustomAttributes)
            {
                TypeReference type = attribute.AttributeType;
                if (type == null)
                {
                    continue;
                }
                if (type.FullName == "System.ThreadStaticAttribute")
                {
                    return true;
                }
            }
            return false;
        }

        private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
        {
            foreach (TypeDefinition type in module.Types)
            {
                foreach (TypeDefinition item in Expand(type))
                {
                    yield return item;
                }
            }
        }

        private static IEnumerable<TypeDefinition> Expand(TypeDefinition type)
        {
            yield return type;
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                foreach (TypeDefinition item in Expand(nested))
                {
                    yield return item;
                }
            }
        }
    }
}
