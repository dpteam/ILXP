using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Removes the "interface loop" obfuscation. The obfuscator makes a type implement
    /// itself as an interface, which turns every interface lookup into a cycle, and it
    /// routes calls through that cycle so that a decompiler has to resolve an interface
    /// method that resolves back to the method it started from.
    ///
    /// The pass works in two steps and only keeps a rewrite when it is provably exact:
    ///
    /// <list type="bullet">
    /// <item><description>
    /// Calls that reach a self-implementing class through a member reference are collapsed
    /// to the method definition of that class. Same declaring type, same method, so the
    /// dispatch is identical; only the indirection disappears.
    /// </description></item>
    /// <item><description>
    /// A non-public helper interface that has exactly one implementer - a sealed type that
    /// provides a public virtual method for every interface method - is bypassed: a
    /// <c>callvirt</c> on the interface where the receiver is statically that sealed type
    /// becomes a <c>callvirt</c> on the class method. Both dispatch to the same body.
    /// </description></item>
    /// </list>
    ///
    /// The self-referencing interface entry, and the helper interface itself, are only
    /// dropped when nothing else in the module uses them; otherwise they are kept and the
    /// skip is logged.
    /// </summary>
    internal sealed class InterfaceLoopRemoverPass : IIlPass
    {
        public string Name
        {
            get { return "interface-loop remover"; }
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                return 0;
            }

            int changes = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                try
                {
                    changes += ProcessModule(module);
                }
                catch (Exception ex)
                {
                    Log.Warn("interface-loop: skipped module " + module.Name + ": " + ex.Message);
                }
            }
            return changes;
        }

        private static int ProcessModule(ModuleDefinition module)
        {
            int changes = 0;

            List<TypeDefinition> loopTypes = FindSelfImplementingTypes(module);
            for (int i = 0; i < loopTypes.Count; i++)
            {
                try
                {
                    changes += CollapseIndirections(module, loopTypes[i]);
                }
                catch (Exception ex)
                {
                    Log.Warn("interface-loop: skipped " + loopTypes[i].FullName + ": " + ex.Message);
                }
            }

            Dictionary<MethodDefinition, MethodDefinition> helperMap =
                new Dictionary<MethodDefinition, MethodDefinition>();
            Dictionary<MethodDefinition, TypeDefinition> helperOwners =
                new Dictionary<MethodDefinition, TypeDefinition>();
            List<TypeDefinition> helpers = FindHelperInterfaces(module, helperMap, helperOwners);
            if (helpers.Count > 0)
            {
                try
                {
                    changes += CollapseHelperCalls(module, helperMap, helperOwners);
                }
                catch (Exception ex)
                {
                    Log.Warn("interface-loop: skipped helper calls: " + ex.Message);
                }
            }

            for (int i = 0; i < loopTypes.Count; i++)
            {
                changes += DropSelfImplementation(module, loopTypes[i]);
            }

            for (int i = 0; i < helpers.Count; i++)
            {
                changes += DropHelperInterface(module, helpers[i], helperOwners);
            }

            return changes;
        }

        // ------------------------------------------------------------------
        // self-implementing types
        // ------------------------------------------------------------------

        private static List<TypeDefinition> FindSelfImplementingTypes(ModuleDefinition module)
        {
            List<TypeDefinition> result = new List<TypeDefinition>();
            foreach (TypeDefinition type in AllTypes(module))
            {
                if (!type.HasInterfaces || type.HasGenericParameters)
                {
                    continue;
                }

                foreach (TypeReference reference in type.Interfaces)
                {
                    if (ResolvesTo(reference, type))
                    {
                        result.Add(type);
                        break;
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Replaces a member reference that points at a method of a self-implementing class
        /// by the method definition itself. Only classes qualify: for an interface a method
        /// definition token would mean a direct call instead of a dispatched one.
        /// </summary>
        private static int CollapseIndirections(ModuleDefinition module, TypeDefinition loopType)
        {
            if (loopType.IsInterface)
            {
                return 0;
            }

            int changes = 0;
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
                        if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt)
                        {
                            continue;
                        }

                        MethodReference reference = instruction.Operand as MethodReference;
                        if (reference == null || reference is MethodDefinition)
                        {
                            continue;
                        }

                        TypeReference declaringType = reference.DeclaringType;
                        if (declaringType == null || !ResolvesTo(declaringType, loopType))
                        {
                            continue;
                        }

                        MethodDefinition resolved = Resolve(reference);
                        if (resolved == null || resolved.DeclaringType == null)
                        {
                            continue;
                        }
                        if (!ReferenceEquals(resolved.DeclaringType, loopType))
                        {
                            continue;
                        }
                        if (!SameSignature(reference, resolved))
                        {
                            continue;
                        }

                        instruction.Operand = resolved;
                        changes++;
                    }
                }
            }
            return changes;
        }

        private static int DropSelfImplementation(ModuleDefinition module, TypeDefinition loopType)
        {
            if (IsUsedAsInterface(module, loopType))
            {
                Log.Info("interface-loop: kept self-implementation of " + loopType.FullName +
                         " because the type is used as an interface elsewhere");
                return 0;
            }

            int removed = 0;
            for (int i = loopType.Interfaces.Count - 1; i >= 0; i--)
            {
                if (ResolvesTo(loopType.Interfaces[i], loopType))
                {
                    loopType.Interfaces.RemoveAt(i);
                    removed++;
                }
            }
            if (removed > 0)
            {
                Log.Info("interface-loop: removed self-implementation of " + loopType.FullName);
            }
            return removed;
        }

        // ------------------------------------------------------------------
        // helper interfaces with a single sealed implementer
        // ------------------------------------------------------------------

        private static List<TypeDefinition> FindHelperInterfaces(ModuleDefinition module,
            Dictionary<MethodDefinition, MethodDefinition> map,
            Dictionary<MethodDefinition, TypeDefinition> owners)
        {
            List<TypeDefinition> helpers = new List<TypeDefinition>();
            foreach (TypeDefinition candidate in AllTypes(module))
            {
                if (!candidate.IsInterface || candidate.HasGenericParameters || !IsInternal(candidate))
                {
                    continue;
                }

                TypeDefinition implementer = FindSingleImplementer(module, candidate);
                if (implementer == null || implementer.IsInterface || !implementer.IsSealed ||
                    implementer.IsValueType || implementer.HasGenericParameters)
                {
                    continue;
                }

                Dictionary<MethodDefinition, MethodDefinition> localMap =
                    new Dictionary<MethodDefinition, MethodDefinition>();
                if (!TryMapMethods(candidate, implementer, localMap))
                {
                    continue;
                }

                helpers.Add(candidate);
                foreach (KeyValuePair<MethodDefinition, MethodDefinition> pair in localMap)
                {
                    map[pair.Key] = pair.Value;
                    owners[pair.Key] = implementer;
                }
            }
            return helpers;
        }

        private static TypeDefinition FindSingleImplementer(ModuleDefinition module, TypeDefinition contract)
        {
            TypeDefinition found = null;
            foreach (TypeDefinition type in AllTypes(module))
            {
                if (ReferenceEquals(type, contract) || !type.HasInterfaces)
                {
                    continue;
                }

                foreach (TypeReference reference in type.Interfaces)
                {
                    if (!ResolvesTo(reference, contract))
                    {
                        continue;
                    }
                    if (found != null)
                    {
                        return null;
                    }
                    found = type;
                    break;
                }
            }
            return found;
        }

        private static bool TryMapMethods(TypeDefinition contract, TypeDefinition implementer,
            Dictionary<MethodDefinition, MethodDefinition> map)
        {
            foreach (MethodDefinition item in contract.Methods)
            {
                if (!item.IsAbstract || item.IsStatic || item.HasGenericParameters ||
                    item.IsConstructor || item.IsGetter || item.IsSetter || item.IsAddOn ||
                    item.IsRemoveOn || item.IsFire)
                {
                    return false;
                }

                MethodDefinition match = null;
                foreach (MethodDefinition candidate in implementer.Methods)
                {
                    if (candidate.IsStatic || !candidate.IsPublic || !candidate.IsVirtual ||
                        candidate.HasGenericParameters || candidate.IsConstructor)
                    {
                        continue;
                    }
                    if (candidate.Name != item.Name || !SameSignature(item, candidate))
                    {
                        continue;
                    }
                    if (match != null)
                    {
                        return false;
                    }
                    match = candidate;
                }

                if (match == null)
                {
                    return false;
                }
                map[item] = match;
            }
            return map.Count > 0;
        }

        private static int CollapseHelperCalls(ModuleDefinition module,
            Dictionary<MethodDefinition, MethodDefinition> map,
            Dictionary<MethodDefinition, TypeDefinition> owners)
        {
            int changes = 0;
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
                        if (instruction.OpCode != OpCodes.Callvirt)
                        {
                            continue;
                        }

                        MethodReference reference = instruction.Operand as MethodReference;
                        if (reference == null)
                        {
                            continue;
                        }

                        MethodDefinition resolved = Resolve(reference);
                        MethodDefinition target;
                        TypeDefinition owner;
                        if (resolved == null ||
                            !map.TryGetValue(resolved, out target) ||
                            !owners.TryGetValue(resolved, out owner))
                        {
                            continue;
                        }

                        // Only rewrite when the receiver is statically the sealed implementer,
                        // so the emitted call is as verifiable as the original one.
                        TypeReference receiver;
                        if (!TryGetStaticType(instruction, method, out receiver))
                        {
                            continue;
                        }
                        if (!SameType(receiver, owner))
                        {
                            continue;
                        }

                        if (instruction.Previous != null && instruction.Previous.OpCode.Code == Code.Constrained)
                        {
                            continue;
                        }

                        MethodReference imported;
                        if (!TryImport(method, target, out imported))
                        {
                            continue;
                        }

                        instruction.Operand = imported;
                        changes++;
                    }
                }
            }
            return changes;
        }

        private static int DropHelperInterface(ModuleDefinition module, TypeDefinition contract,
            Dictionary<MethodDefinition, TypeDefinition> owners)
        {
            TypeDefinition implementer = null;
            foreach (KeyValuePair<MethodDefinition, TypeDefinition> pair in owners)
            {
                if (pair.Key.DeclaringType != null && ReferenceEquals(pair.Key.DeclaringType, contract))
                {
                    implementer = pair.Value;
                    break;
                }
            }
            if (implementer == null)
            {
                return 0;
            }

            if (IsTypeReferenced(module, contract))
            {
                Log.Info("interface-loop: kept helper interface " + contract.FullName +
                         " because it is still referenced");
                return 0;
            }

            int changes = 0;
            for (int i = implementer.Interfaces.Count - 1; i >= 0; i--)
            {
                if (ResolvesTo(implementer.Interfaces[i], contract))
                {
                    implementer.Interfaces.RemoveAt(i);
                    changes++;
                }
            }

            TypeDefinition owner = contract.DeclaringType;
            if (owner != null)
            {
                if (owner.NestedTypes.Contains(contract))
                {
                    owner.NestedTypes.Remove(contract);
                    changes++;
                }
            }
            else if (module.Types.Contains(contract))
            {
                module.Types.Remove(contract);
                changes++;
            }

            if (changes > 0)
            {
                Log.Info("interface-loop: removed helper interface " + contract.FullName);
            }
            return changes;
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private static bool IsUsedAsInterface(ModuleDefinition module, TypeDefinition target)
        {
            foreach (TypeDefinition type in AllTypes(module))
            {
                if (ReferenceEquals(type, target) || !type.HasInterfaces)
                {
                    continue;
                }

                foreach (TypeReference reference in type.Interfaces)
                {
                    if (ResolvesTo(reference, target))
                    {
                        return true;
                    }
                }
            }

            foreach (TypeDefinition type in AllTypes(module))
            {
                foreach (GenericParameter parameter in type.GenericParameters)
                {
                    if (HasConstraint(parameter, target))
                    {
                        return true;
                    }
                }
                foreach (MethodDefinition method in type.Methods)
                {
                    foreach (GenericParameter parameter in method.GenericParameters)
                    {
                        if (HasConstraint(parameter, target))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool HasConstraint(GenericParameter parameter, TypeDefinition target)
        {
            foreach (TypeReference constraint in parameter.Constraints)
            {
                if (ResolvesTo(constraint, target))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when any metadata in the module still mentions <paramref name="target"/>,
        /// ignoring the interface lists that are about to be cleaned up.
        /// </summary>
        private static bool IsTypeReferenced(ModuleDefinition module, TypeDefinition target)
        {
            foreach (TypeDefinition type in AllTypes(module))
            {
                if (ReferenceEquals(type, target))
                {
                    continue;
                }

                // The single "implements <target>" entry is the one this pass removes, and
                // FindSingleImplementer has already proved that there is only one, so an
                // interface list never keeps the helper alive on its own.
                if (type.BaseType != null && ResolvesTo(type.BaseType, target))
                {
                    return true;
                }

                foreach (GenericParameter parameter in type.GenericParameters)
                {
                    if (HasConstraint(parameter, target))
                    {
                        return true;
                    }
                }

                foreach (FieldDefinition field in type.Fields)
                {
                    if (ReferencesType(field.FieldType, target))
                    {
                        return true;
                    }
                }

                foreach (MethodDefinition method in type.Methods)
                {
                    if (ReferencesType(method.ReturnType, target))
                    {
                        return true;
                    }
                    foreach (ParameterDefinition parameter in method.Parameters)
                    {
                        if (ReferencesType(parameter.ParameterType, target))
                        {
                            return true;
                        }
                    }
                    foreach (GenericParameter parameter in method.GenericParameters)
                    {
                        if (HasConstraint(parameter, target))
                        {
                            return true;
                        }
                    }
                    if (method.HasOverrides)
                    {
                        foreach (MethodReference item in method.Overrides)
                        {
                            if (ReferencesType(item.DeclaringType, target))
                            {
                                return true;
                            }
                        }
                    }

                    if (!method.HasBody)
                    {
                        continue;
                    }

                    foreach (VariableDefinition variable in method.Body.Variables)
                    {
                        if (ReferencesType(variable.VariableType, target))
                        {
                            return true;
                        }
                    }
                    foreach (Instruction instruction in method.Body.Instructions)
                    {
                        if (ReferencesOperand(instruction.Operand, target))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool ReferencesOperand(object operand, TypeDefinition target)
        {
            TypeReference type = operand as TypeReference;
            if (type != null)
            {
                return ReferencesType(type, target);
            }

            MethodReference method = operand as MethodReference;
            if (method != null)
            {
                if (ReferencesType(method.DeclaringType, target) || ReferencesType(method.ReturnType, target))
                {
                    return true;
                }
                foreach (ParameterDefinition parameter in method.Parameters)
                {
                    if (ReferencesType(parameter.ParameterType, target))
                    {
                        return true;
                    }
                }
                return false;
            }

            FieldReference field = operand as FieldReference;
            if (field != null)
            {
                return ReferencesType(field.DeclaringType, target) || ReferencesType(field.FieldType, target);
            }

            CallSite site = operand as CallSite;
            if (site != null)
            {
                if (ReferencesType(site.ReturnType, target))
                {
                    return true;
                }
                foreach (ParameterDefinition parameter in site.Parameters)
                {
                    if (ReferencesType(parameter.ParameterType, target))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool ReferencesType(TypeReference type, TypeDefinition target)
        {
            if (type == null)
            {
                return false;
            }

            if (ResolvesTo(type, target))
            {
                return true;
            }

            GenericInstanceType instance = type as GenericInstanceType;
            if (instance != null)
            {
                foreach (TypeReference argument in instance.GenericArguments)
                {
                    if (ReferencesType(argument, target))
                    {
                        return true;
                    }
                }
            }

            TypeSpecification specification = type as TypeSpecification;
            if (specification != null && specification.ElementType != null)
            {
                return ReferencesType(specification.ElementType, target);
            }
            return false;
        }

        /// <summary>
        /// Static type of the value that the call will use as its receiver, for the small
        /// set of load instructions where the answer is unambiguous.
        /// </summary>
        private static bool TryGetStaticType(Instruction call, MethodDefinition method, out TypeReference type)
        {
            type = null;
            Instruction previous = call.Previous;
            while (previous != null && previous.OpCode == OpCodes.Nop)
            {
                previous = previous.Previous;
            }
            if (previous == null)
            {
                return false;
            }

            switch (previous.OpCode.Code)
            {
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                {
                    int index = (int)previous.OpCode.Code - (int)Code.Ldarg_0;
                    return TryGetArgumentType(method, index, out type);
                }
                case Code.Ldarg_S:
                case Code.Ldarg:
                {
                    ParameterDefinition parameter = previous.Operand as ParameterDefinition;
                    if (parameter == null)
                    {
                        return false;
                    }
                    type = parameter.ParameterType;
                    return type != null;
                }
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                {
                    int index = (int)previous.OpCode.Code - (int)Code.Ldloc_0;
                    if (index >= method.Body.Variables.Count)
                    {
                        return false;
                    }
                    type = method.Body.Variables[index].VariableType;
                    return type != null;
                }
                case Code.Ldloc_S:
                case Code.Ldloc:
                {
                    VariableDefinition variable = previous.Operand as VariableDefinition;
                    if (variable == null)
                    {
                        return false;
                    }
                    type = variable.VariableType;
                    return type != null;
                }
                case Code.Ldfld:
                case Code.Ldsfld:
                {
                    FieldReference field = previous.Operand as FieldReference;
                    if (field == null)
                    {
                        return false;
                    }
                    type = field.FieldType;
                    return type != null;
                }
                case Code.Newobj:
                {
                    MethodReference constructor = previous.Operand as MethodReference;
                    if (constructor == null)
                    {
                        return false;
                    }
                    type = constructor.DeclaringType;
                    return type != null;
                }
                case Code.Castclass:
                case Code.Isinst:
                {
                    type = previous.Operand as TypeReference;
                    return type != null;
                }
                default:
                    return false;
            }
        }

        private static bool TryGetArgumentType(MethodDefinition method, int index, out TypeReference type)
        {
            type = null;
            if (!method.IsStatic)
            {
                if (index == 0)
                {
                    type = method.DeclaringType;
                    return type != null;
                }
                index--;
            }

            if (index < 0 || index >= method.Parameters.Count)
            {
                return false;
            }
            type = method.Parameters[index].ParameterType;
            return type != null;
        }

        private static bool SameSignature(MethodReference left, MethodReference right)
        {
            if (left.Name != right.Name)
            {
                return false;
            }
            if (HasThis(left) != HasThis(right) || left.ExplicitThis != right.ExplicitThis)
            {
                return false;
            }
            if (left.Parameters.Count != right.Parameters.Count)
            {
                return false;
            }
            if (!SameType(left.ReturnType, right.ReturnType))
            {
                return false;
            }
            for (int i = 0; i < left.Parameters.Count; i++)
            {
                if (!SameType(left.Parameters[i].ParameterType, right.Parameters[i].ParameterType))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool SameType(TypeReference left, TypeReference right)
        {
            if (left == null || right == null)
            {
                return false;
            }
            return string.Equals(left.FullName, right.FullName, StringComparison.Ordinal);
        }

        /// <summary>
        /// <c>MethodDefinition.HasThis</c> is not kept in sync with the method attributes by
        /// this Cecil build, so the static flag is the only reliable source for a definition.
        /// </summary>
        private static bool HasThis(MethodReference reference)
        {
            MethodDefinition definition = reference as MethodDefinition;
            if (definition != null)
            {
                return !definition.IsStatic;
            }
            return reference.HasThis;
        }

        private static bool ResolvesTo(TypeReference reference, TypeDefinition target)
        {
            if (reference == null)
            {
                return false;
            }

            TypeDefinition definition = reference as TypeDefinition;
            if (definition != null)
            {
                return ReferenceEquals(definition, target);
            }

            try
            {
                TypeDefinition resolved = reference.Resolve();
                if (resolved != null)
                {
                    return ReferenceEquals(resolved, target);
                }
            }
            catch (Exception)
            {
                return false;
            }

            return string.Equals(reference.FullName, target.FullName, StringComparison.Ordinal) &&
                   ReferenceEquals(reference.Module, target.Module);
        }

        private static MethodDefinition Resolve(MethodReference reference)
        {
            try
            {
                return reference.Resolve();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TryImport(MethodDefinition context, MethodReference reference,
            out MethodReference imported)
        {
            imported = null;
            try
            {
                imported = context.Module.Import(reference);
                return imported != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>True when the type (and every enclosing type) is not visible outside the assembly.</summary>
        private static bool IsInternal(TypeDefinition type)
        {
            TypeDefinition current = type;
            while (current != null)
            {
                if (current.IsPublic || current.IsNestedPublic || current.IsNestedFamily ||
                    current.IsNestedFamilyOrAssembly)
                {
                    return false;
                }
                current = current.DeclaringType;
            }
            return true;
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
