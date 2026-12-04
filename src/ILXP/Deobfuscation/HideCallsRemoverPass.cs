using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Removes the two "hide calls" shapes that obfuscators use to keep a call out of
    /// the metadata tables that a decompiler walks:
    ///
    /// <list type="bullet">
    /// <item><description>
    /// A call is replaced by a function pointer and an indirect call, i.e.
    /// <c>ldftn M; calli</c> or <c>ldtoken M; call GetFunctionPointer(); calli</c>.
    /// Both are collapsed back into a single <c>call M</c>.
    /// </description></item>
    /// <item><description>
    /// A call is routed through a generated proxy whose whole body forwards its
    /// arguments to the real method. Every call to such a proxy is redirected to the
    /// real method, and the proxy is deleted once nothing references it any more.
    /// </description></item>
    /// </list>
    ///
    /// Everything is skipped unless it is provably equivalent: the call site signature
    /// must match the target exactly, and no instruction that is deleted may be a branch
    /// target or an exception-handler boundary. Proxies are only deleted when they are
    /// private, carry no attributes, are not the entry point and have no reference left.
    /// </summary>
    internal sealed class HideCallsRemoverPass : IIlPass
    {
        public string Name
        {
            get { return "hide-calls remover"; }
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                return 0;
            }

            int changes = CollapseCalliIndirections(assembly);
            changes += CollapseForwarders(assembly);
            return changes;
        }

        // ------------------------------------------------------------------
        // ldftn / ldtoken + calli  ->  call
        // ------------------------------------------------------------------

        private static int CollapseCalliIndirections(AssemblyDefinition assembly)
        {
            int changes = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in AllTypes(module))
                {
                    foreach (MethodDefinition method in type.Methods)
                    {
                        if (!method.HasBody)
                        {
                            continue;
                        }

                        try
                        {
                            changes += CollapseCalli(method);
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("hide-calls: skipped " + method.FullName + ": " + ex.Message);
                        }
                    }
                }
            }
            return changes;
        }

        private static int CollapseCalli(MethodDefinition method)
        {
            MethodBody body = method.Body;
            if (body.Instructions.Count == 0)
            {
                return 0;
            }

            HashSet<Instruction> targets = CollectTargets(body);
            int changes = 0;
            for (int i = 0; i < body.Instructions.Count; i++)
            {
                Instruction calli = body.Instructions[i];
                if (calli.OpCode != OpCodes.Calli)
                {
                    continue;
                }

                CallSite site = calli.Operand as CallSite;
                if (site == null)
                {
                    continue;
                }

                Instruction first;
                MethodReference callee;
                int length;
                if (!TryGetIndirectCallee(calli, out first, out callee, out length))
                {
                    continue;
                }

                if (!SignatureMatches(site, callee))
                {
                    continue;
                }

                // A prefix such as "constrained." changes what the function pointer means,
                // so the sequence is not a plain call in disguise.
                if (first.Previous != null && IsPrefix(first.Previous.OpCode))
                {
                    continue;
                }

                // Only the first instruction survives; everything after it is blanked out.
                // Blanking an instruction that a branch or handler boundary points at would
                // silently change where that edge lands, so bail out instead.
                bool removable = true;
                for (int k = i - length + 1; k <= i; k++)
                {
                    if (targets.Contains(body.Instructions[k]))
                    {
                        removable = false;
                        break;
                    }
                }
                if (!removable)
                {
                    continue;
                }

                MethodReference imported;
                if (!TryImport(method, callee, out imported))
                {
                    continue;
                }

                first.OpCode = OpCodes.Call;
                first.Operand = imported;
                for (int k = i - length + 1; k <= i; k++)
                {
                    body.Instructions[k].OpCode = OpCodes.Nop;
                    body.Instructions[k].Operand = null;
                }
                changes++;
            }
            return changes;
        }

        /// <summary>
        /// Recognises the instruction run that produces the function pointer handed to
        /// <c>calli</c> and reports the instruction that can become the direct call.
        /// </summary>
        private static bool TryGetIndirectCallee(Instruction calli, out Instruction first,
            out MethodReference callee, out int length)
        {
            first = null;
            callee = null;
            length = 0;

            Instruction previous = calli.Previous;
            if (previous == null)
            {
                return false;
            }

            if (previous.OpCode == OpCodes.Ldftn)
            {
                MethodReference method = previous.Operand as MethodReference;
                if (method == null)
                {
                    return false;
                }

                first = previous;
                callee = method;
                length = 1;
                return true;
            }

            // ldtoken M; call native int [mscorlib]System.RuntimeMethodHandle::GetFunctionPointer()
            if (previous.OpCode != OpCodes.Call)
            {
                return false;
            }

            MethodReference getter = previous.Operand as MethodReference;
            if (!IsGetFunctionPointer(getter))
            {
                return false;
            }

            Instruction token = previous.Previous;
            if (token == null || token.OpCode != OpCodes.Ldtoken)
            {
                return false;
            }

            MethodReference method2 = token.Operand as MethodReference;
            if (method2 == null)
            {
                return false;
            }

            // A runtime handle for an open generic method cannot be turned into a
            // function pointer, so those stay untouched.
            if (method2.HasGenericParameters || method2 is GenericInstanceMethod)
            {
                return false;
            }
            if (method2.DeclaringType != null && method2.DeclaringType.HasGenericParameters)
            {
                return false;
            }

            first = token;
            callee = method2;
            length = 2;
            return true;
        }

        private static bool IsGetFunctionPointer(MethodReference reference)
        {
            return reference != null &&
                   reference.Name == "GetFunctionPointer" &&
                   reference.HasThis &&
                   reference.Parameters.Count == 0 &&
                   reference.DeclaringType != null &&
                   reference.DeclaringType.FullName == "System.RuntimeMethodHandle";
        }

        private static bool SignatureMatches(CallSite site, MethodReference callee)
        {
            MethodReference signature = callee.GetElementMethod();
            if (signature.CallingConvention == MethodCallingConvention.VarArg ||
                site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            if (site.HasThis != HasThis(signature) || site.ExplicitThis != signature.ExplicitThis)
            {
                return false;
            }

            if (site.Parameters.Count != signature.Parameters.Count)
            {
                return false;
            }

            if (!SameType(site.ReturnType, signature.ReturnType))
            {
                return false;
            }

            for (int i = 0; i < signature.Parameters.Count; i++)
            {
                if (!SameType(site.Parameters[i].ParameterType, signature.Parameters[i].ParameterType))
                {
                    return false;
                }
            }
            return true;
        }

        // ------------------------------------------------------------------
        // proxy method  ->  direct call
        // ------------------------------------------------------------------

        private static int CollapseForwarders(AssemblyDefinition assembly)
        {
            Dictionary<MethodDefinition, MethodReference> proxies =
                new Dictionary<MethodDefinition, MethodReference>();

            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in AllTypes(module))
                {
                    foreach (MethodDefinition method in type.Methods)
                    {
                        MethodReference target;
                        try
                        {
                            if (TryGetForwardTarget(method, out target))
                            {
                                proxies.Add(method, target);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("hide-calls: cannot inspect " + method.FullName + ": " + ex.Message);
                        }
                    }
                }
            }

            if (proxies.Count == 0)
            {
                return 0;
            }

            int changes = RedirectCalls(assembly, proxies);
            changes += DeleteUnusedProxies(assembly, proxies);
            return changes;
        }

        private static int RedirectCalls(AssemblyDefinition assembly,
            Dictionary<MethodDefinition, MethodReference> proxies)
        {
            int changes = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in AllTypes(module))
                {
                    foreach (MethodDefinition method in type.Methods)
                    {
                        if (!method.HasBody)
                        {
                            continue;
                        }

                        try
                        {
                            foreach (Instruction instruction in method.Body.Instructions)
                            {
                                if (instruction.OpCode != OpCodes.Call)
                                {
                                    continue;
                                }

                                MethodReference reference = instruction.Operand as MethodReference;
                                if (reference == null)
                                {
                                    continue;
                                }

                                MethodDefinition resolved = Resolve(reference);
                                MethodReference target;
                                if (resolved == null || !proxies.TryGetValue(resolved, out target))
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
                        catch (Exception ex)
                        {
                            Log.Warn("hide-calls: skipped call sites of " + method.FullName + ": " + ex.Message);
                        }
                    }
                }
            }
            return changes;
        }

        private static int DeleteUnusedProxies(AssemblyDefinition assembly,
            Dictionary<MethodDefinition, MethodReference> proxies)
        {
            int removed = 0;
            foreach (KeyValuePair<MethodDefinition, MethodReference> pair in proxies)
            {
                MethodDefinition proxy = pair.Key;
                try
                {
                    if (!proxy.IsPrivate || proxy.IsVirtual || proxy.IsAbstract)
                    {
                        continue;
                    }
                    if (proxy.HasCustomAttributes || proxy.HasSecurityDeclarations)
                    {
                        continue;
                    }
                    if (proxy.DeclaringType == null || proxy.DeclaringType.Methods.Contains(proxy) == false)
                    {
                        continue;
                    }
                    if (IsEntryPoint(assembly, proxy))
                    {
                        continue;
                    }
                    if (CountReferences(assembly, proxy) != 0)
                    {
                        continue;
                    }

                    proxy.DeclaringType.Methods.Remove(proxy);
                    removed++;
                }
                catch (Exception ex)
                {
                    Log.Warn("hide-calls: cannot delete proxy " + proxy.FullName + ": " + ex.Message);
                }
            }
            return removed;
        }

        /// <summary>
        /// Accepts a method whose body is only "load every argument in order, call one
        /// method, return". Such a body is a pure forwarding stub: replacing the call to
        /// it by a call to the target is exact, including the evaluation-stack effect.
        /// </summary>
        private static bool TryGetForwardTarget(MethodDefinition method, out MethodReference target)
        {
            target = null;
            if (!method.HasBody || !method.IsStatic || method.IsVirtual || method.IsAbstract)
            {
                return false;
            }
            if (method.IsPInvokeImpl || method.HasGenericParameters || method.DeclaringType == null)
            {
                return false;
            }
            if (method.DeclaringType.HasGenericParameters || method.DeclaringType.IsValueType)
            {
                return false;
            }
            if ((method.ImplAttributes & MethodImplAttributes.Synchronized) != 0)
            {
                return false;
            }

            MethodBody body = method.Body;
            if (body.HasExceptionHandlers || body.Instructions.Count < 2)
            {
                return false;
            }
            if (body.Instructions[body.Instructions.Count - 1].OpCode != OpCodes.Ret)
            {
                return false;
            }

            int expected = 0;
            MethodReference call = null;
            for (int i = 0; i < body.Instructions.Count - 1; i++)
            {
                Instruction instruction = body.Instructions[i];
                if (instruction.OpCode == OpCodes.Nop)
                {
                    continue;
                }
                if (call != null)
                {
                    return false;
                }

                int index;
                if (TryGetArgumentIndex(instruction, out index))
                {
                    if (index != expected)
                    {
                        return false;
                    }
                    expected++;
                    continue;
                }

                if (instruction.OpCode == OpCodes.Call && instruction.Operand is MethodReference)
                {
                    call = (MethodReference)instruction.Operand;
                    continue;
                }

                return false;
            }

            if (call == null || expected != method.Parameters.Count)
            {
                return false;
            }

            if (IsSelfForward(method, call))
            {
                return false;
            }

            MethodReference signature = call.GetElementMethod();
            if (signature.CallingConvention == MethodCallingConvention.VarArg)
            {
                return false;
            }
            if (signature.Parameters.Count + (HasThis(signature) ? 1 : 0) != method.Parameters.Count)
            {
                return false;
            }
            if (!SameType(signature.ReturnType, method.ReturnType))
            {
                return false;
            }

            int offset = HasThis(signature) ? 1 : 0;
            for (int i = 0; i < signature.Parameters.Count; i++)
            {
                if (!SameType(signature.Parameters[i].ParameterType,
                        method.Parameters[i + offset].ParameterType))
                {
                    return false;
                }
            }

            target = call;
            return true;
        }

        /// <summary>True when the forwarding target is the proxy itself (endless recursion).</summary>
        private static bool IsSelfForward(MethodDefinition method, MethodReference call)
        {
            MethodDefinition resolved = Resolve(call);
            return resolved != null && ReferenceEquals(resolved, method);
        }

        private static bool TryGetArgumentIndex(Instruction instruction, out int index)
        {
            index = -1;
            switch (instruction.OpCode.Code)
            {
                case Code.Ldarg_0:
                    index = 0;
                    return true;
                case Code.Ldarg_1:
                    index = 1;
                    return true;
                case Code.Ldarg_2:
                    index = 2;
                    return true;
                case Code.Ldarg_3:
                    index = 3;
                    return true;
                case Code.Ldarg_S:
                case Code.Ldarg:
                {
                    ParameterDefinition parameter = instruction.Operand as ParameterDefinition;
                    if (parameter == null)
                    {
                        return false;
                    }
                    index = parameter.Index;
                    return true;
                }
                default:
                    return false;
            }
        }

        // ------------------------------------------------------------------
        // reference counting and small helpers
        // ------------------------------------------------------------------

        private static int CountReferences(AssemblyDefinition assembly, MethodDefinition target)
        {
            int count = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in AllTypes(module))
                {
                    foreach (MethodDefinition method in type.Methods)
                    {
                        if (method.HasOverrides)
                        {
                            foreach (MethodReference item in method.Overrides)
                            {
                                if (References(item, target))
                                {
                                    count++;
                                }
                            }
                        }

                        if (!method.HasBody)
                        {
                            continue;
                        }

                        foreach (Instruction instruction in method.Body.Instructions)
                        {
                            MethodReference reference = instruction.Operand as MethodReference;
                            if (reference != null && References(reference, target))
                            {
                                count++;
                            }
                        }
                    }
                }
            }
            return count;
        }

        private static bool References(MethodReference reference, MethodDefinition target)
        {
            MethodDefinition resolved = Resolve(reference);
            if (resolved != null)
            {
                return ReferenceEquals(resolved, target);
            }
            return string.Equals(reference.FullName, target.FullName, StringComparison.Ordinal);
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

        private static bool IsEntryPoint(AssemblyDefinition assembly, MethodDefinition method)
        {
            foreach (ModuleDefinition module in assembly.Modules)
            {
                if (module.EntryPoint == null)
                {
                    continue;
                }
                if (ReferenceEquals(module.EntryPoint, method))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPrefix(OpCode opcode)
        {
            Code code = opcode.Code;
            return code == Code.Constrained ||
                   code == Code.Tail ||
                   code == Code.Readonly ||
                   code == Code.Volatile ||
                   code == Code.Unaligned;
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

        /// <summary>
        /// Instructions that a branch, a switch entry or an exception-handler boundary
        /// refers to. They must stay at their position, so they are never blanked out.
        /// </summary>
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

                Instruction[] table = instruction.Operand as Instruction[];
                if (table != null)
                {
                    foreach (Instruction item in table)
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
                Add(targets, handler.TryStart);
                Add(targets, handler.TryEnd);
                Add(targets, handler.HandlerStart);
                Add(targets, handler.HandlerEnd);
                Add(targets, handler.FilterStart);
            }
            return targets;
        }

        private static void Add(HashSet<Instruction> targets, Instruction instruction)
        {
            if (instruction != null)
            {
                targets.Add(instruction);
            }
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
