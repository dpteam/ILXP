using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP.Deobfuscation
{
    /// <summary>
    /// Rewrites <c>ldftn M; calli sig</c> into a direct <c>call M</c> when the call site
    /// signature matches <c>M</c> exactly. Ported from the Unscrambler
    /// <c>CalliReplace</c> feature.
    ///
    /// <c>ldftn</c> pushes a function pointer on top of the arguments (and the instance
    /// reference for an instance method); <c>calli</c> then pops the pointer, the
    /// arguments and the instance reference. Replacing the pair with <c>call M</c> keeps
    /// the stack shape identical because <c>call</c> pops the same arguments and instance
    /// reference and pushes the same return value.
    ///
    /// Safety rules:
    /// <list type="bullet">
    /// <item>Only <c>ldftn</c> is handled. <c>ldvirtftn</c> is left alone: it consumes
    /// the instance reference, so a plain <c>callvirt</c> would not see the same stack
    /// and a <c>callvirt</c> also adds a null check the original code did not have.</item>
    /// <item><c>call</c> is emitted, never <c>callvirt</c>, because <c>ldftn</c> already
    /// selected the exact method (no virtual dispatch).</item>
    /// <item>Return type, parameter count, parameter types and <c>HasThis</c> of the
    /// <see cref="CallSite"/> must match the target method. Generic methods, generic
    /// declaring types and non-default calling conventions are skipped.</item>
    /// <item>Intervening NOPs are tolerated, but any branch target, switch target or
    /// exception handler boundary inside the rewritten window makes the pass skip the
    /// site, so no path can enter the middle of the sequence.</item>
    /// </list>
    /// </summary>
    internal sealed class CalliReplacePass : IIlPass
    {
        public string Name
        {
            get { return "calli replacement"; }
        }

        public int Run(AssemblyDefinition assembly)
        {
            if (assembly == null)
            {
                throw new ArgumentNullException("assembly");
            }

            int changed = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    changed += ProcessType(type);
                }
            }
            return changed;
        }

        private static int ProcessType(TypeDefinition type)
        {
            int changed = 0;
            foreach (MethodDefinition method in type.Methods)
            {
                changed += ProcessMethod(method);
            }

            foreach (TypeDefinition nested in type.NestedTypes)
            {
                changed += ProcessType(nested);
            }
            return changed;
        }

        private static int ProcessMethod(MethodDefinition method)
        {
            if (!method.HasBody || method.Body.Instructions.Count < 2)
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
                    Instruction load = instructions[i];
                    if (load.OpCode != OpCodes.Ldftn)
                    {
                        continue;
                    }

                    MethodReference target = load.Operand as MethodReference;
                    if (target == null)
                    {
                        continue;
                    }

                    // The pointer must be consumed by the very next non-NOP instruction.
                    int callIndex = i + 1;
                    while (callIndex < instructions.Count && instructions[callIndex].OpCode == OpCodes.Nop)
                    {
                        callIndex++;
                    }
                    if (callIndex >= instructions.Count)
                    {
                        continue;
                    }

                    Instruction calli = instructions[callIndex];
                    if (calli.OpCode != OpCodes.Calli)
                    {
                        continue;
                    }

                    CallSite site = calli.Operand as CallSite;
                    if (site == null || !IsSupported(target, site))
                    {
                        Log.Info("calli replacement: left an unsupported calli site in '" +
                                 method.FullName + "'.");
                        continue;
                    }

                    if (HasTargetInside(targets, instructions, i, callIndex))
                    {
                        Log.Info("calli replacement: skipped a protected/branch target in '" +
                                 method.FullName + "'.");
                        continue;
                    }

                    // ldftn already pushed the pointer; call consumes it, so the two
                    // instructions collapse into one call to the same method.
                    load.OpCode = OpCodes.Call;
                    load.Operand = target;
                    calli.OpCode = OpCodes.Nop;
                    calli.Operand = null;
                    changed++;
                    i = callIndex;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("calli replacement skipped method '" + method.FullName + "'.", ex);
            }
            return changed;
        }

        /// <summary>
        /// True when the function pointer can be replaced by a direct call: the target is
        /// a concrete method and the call site signature is identical.
        /// </summary>
        private static bool IsSupported(MethodReference target, CallSite site)
        {
            if (target is MethodSpecification || target.HasGenericParameters || target.ContainsGenericParameter)
            {
                return false;
            }
            if (target.DeclaringType != null && target.DeclaringType.ContainsGenericParameter)
            {
                return false;
            }
            if (site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }
            if (site.HasThis != target.HasThis)
            {
                return false;
            }
            if (site.Parameters.Count != target.Parameters.Count)
            {
                return false;
            }
            if (!SameType(site.ReturnType, target.ReturnType))
            {
                return false;
            }

            for (int i = 0; i < site.Parameters.Count; i++)
            {
                if (!SameType(site.Parameters[i].ParameterType, target.Parameters[i].ParameterType))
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

        private static bool HasTargetInside(HashSet<Instruction> targets, IList<Instruction> instructions,
            int start, int end)
        {
            for (int i = start; i <= end; i++)
            {
                if (targets.Contains(instructions[i]))
                {
                    return true;
                }
            }
            return false;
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
    }
}
