using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP
{
    /// <summary>
    /// One instruction of a method body together with a plain-English meaning. The
    /// instruction text follows the layout of <see cref="IlWriter"/> (an <c>IL_xxxx:</c>
    /// label followed by the opcode and its operand) without any markup tags.
    /// </summary>
    internal sealed class ExplainLine
    {
        /// <summary>IL offset of the instruction (0 when the offset is unknown).</summary>
        public int Offset;

        /// <summary>The rendered instruction, for example "IL_0001: ldfld ILXP.CodeToken::text".</summary>
        public string Instruction;

        /// <summary>A short description of what the instruction does.</summary>
        public string Meaning;

        /// <summary>Nesting depth in the pseudocode: 0 is a direct method-body statement.</summary>
        public int Indent;
    }

    /// <summary>
    /// The result of <see cref="MethodExplainer.Explain(MethodDefinition)"/>: a summary, a
    /// pseudocode sketch, observations and the instruction-by-instruction listing.
    ///
    /// The text is deliberately phrased as an explanation, not as a decompilation: the
    /// shapes are heuristics and the wording says so ("probably", "looks like").
    /// </summary>
    internal sealed class MethodExplanation
    {
        /// <summary>"Namespace.Type::Method(args)".</summary>
        public string Title;

        /// <summary>A C#-ish signature, for example "public string get_Text()".</summary>
        public string Signature;

        /// <summary>Every instruction with its meaning, in IL order.</summary>
        public List<ExplainLine> Lines;

        /// <summary>A readable pseudo-C# sketch with indentation for the detected blocks.</summary>
        public string Pseudocode;

        /// <summary>One to three sentences about what the method appears to do.</summary>
        public string Summary;

        /// <summary>Conservative heuristics (fields, strings, calls, loops, constants).</summary>
        public List<string> Observations;

        /// <summary>
        /// Renders the whole report as plain text. Never throws: a broken explanation still
        /// produces a readable document.
        /// </summary>
        public string ToText()
        {
            try
            {
                StringBuilder text = new StringBuilder();
                text.AppendLine("Method explanation");
                text.AppendLine("==================");
                text.AppendLine();
                text.AppendLine("Method    : " + (Title == null ? "?" : Title));
                text.AppendLine("Signature : " + (Signature == null ? "?" : Signature));
                text.AppendLine();
                text.AppendLine("Summary");
                text.AppendLine("-------");
                text.AppendLine(Summary == null ? string.Empty : Summary.TrimEnd());
                text.AppendLine();
                text.AppendLine("Pseudocode");
                text.AppendLine("----------");
                text.AppendLine(Pseudocode == null ? "// (not available)" : Pseudocode.TrimEnd());

                if (Observations != null && Observations.Count > 0)
                {
                    text.AppendLine();
                    text.AppendLine("Observations");
                    text.AppendLine("------------");
                    for (int i = 0; i < Observations.Count; i++)
                    {
                        text.AppendLine("- " + Observations[i]);
                    }
                }

                text.AppendLine();
                text.AppendLine("Instruction by instruction");
                text.AppendLine("--------------------------");
                if (Lines == null || Lines.Count == 0)
                {
                    text.AppendLine("(no instructions)");
                    return text.ToString();
                }

                int width = 0;
                for (int i = 0; i < Lines.Count; i++)
                {
                    ExplainLine line = Lines[i];
                    if (line == null)
                    {
                        continue;
                    }
                    int length = Math.Max(0, line.Indent) * 2 +
                                 (line.Instruction == null ? 0 : line.Instruction.Length);
                    if (length > width)
                    {
                        width = length;
                    }
                }
                if (width > 64)
                {
                    width = 64;
                }

                for (int i = 0; i < Lines.Count; i++)
                {
                    ExplainLine line = Lines[i];
                    if (line == null)
                    {
                        continue;
                    }
                    string instruction = new string(' ', Math.Max(0, line.Indent) * 2) +
                                         (line.Instruction == null ? "?" : line.Instruction);
                    text.Append(instruction);
                    if (instruction.Length < width)
                    {
                        text.Append(' ', width - instruction.Length);
                    }
                    text.Append("  ");
                    text.AppendLine(line.Meaning == null ? string.Empty : line.Meaning);
                }
                return text.ToString();
            }
            catch (Exception ex)
            {
                return "Method explanation" + Environment.NewLine +
                       "==================" + Environment.NewLine + Environment.NewLine +
                       "The explanation could not be rendered: " + ex.Message + Environment.NewLine;
            }
        }
    }

    /// <summary>
    /// Explains a method in three layers: what every IL instruction does, a nested
    /// pseudo-C# sketch of the control flow, and a plain-English summary built from
    /// conservative heuristics.
    ///
    /// This is not a decompiler. It never claims certainty: every shape ("loop", "if",
    /// "property getter") is a pattern match over the instruction stream, and a damaged
    /// body degrades into notes instead of an exception.
    /// </summary>
    internal static class MethodExplainer
    {
        /// <summary>Upper bound for the pseudocode, so a huge body cannot flood the dialog.</summary>
        private const int MaxPseudoLines = 2000;

        /// <summary>Maximum number of distinct names listed in one observation.</summary>
        private const int MaxListedNames = 4;

        // ------------------------------------------------------------------
        // Public entry points
        // ------------------------------------------------------------------

        /// <summary>
        /// Explains one method. Never throws: a method without a body, a broken instruction
        /// stream and an unresolvable operand all produce a report that says what is wrong.
        /// </summary>
        internal static MethodExplanation Explain(MethodDefinition method)
        {
            MethodExplanation explanation = new MethodExplanation();
            explanation.Lines = new List<ExplainLine>();
            explanation.Observations = new List<string>();
            explanation.Pseudocode = string.Empty;
            explanation.Summary = string.Empty;
            explanation.Signature = string.Empty;
            explanation.Title = string.Empty;

            if (method == null)
            {
                explanation.Title = "(no method)";
                explanation.Signature = "(no method)";
                explanation.Summary = "No method was selected, so there is nothing to explain.";
                explanation.Pseudocode = "// no method selected";
                return explanation;
            }

            try
            {
                Build(method, explanation);
            }
            catch (Exception ex)
            {
                // Last line of defence: the dialog and the CLI must still show something.
                explanation.Title = SafeTitle(method);
                explanation.Summary = "The method could not be fully explained: " + OneLine(ex.Message);
                explanation.Pseudocode = "// the explanation failed: " + OneLine(ex.Message);
                explanation.Observations.Add("The metadata of this method could not be read completely.");
            }

            if (explanation.Lines == null)
            {
                explanation.Lines = new List<ExplainLine>();
            }
            if (explanation.Observations == null)
            {
                explanation.Observations = new List<string>();
            }
            return explanation;
        }

        /// <summary>
        /// Explains a method found by name. <paramref name="methodName"/> may be empty, in
        /// which case the first method with a body is explained. Throws
        /// <see cref="ArgumentException"/> when the type or the method cannot be found.
        /// </summary>
        internal static MethodExplanation Explain(AssemblyDefinition assembly, string typeName, string methodName)
        {
            if (assembly == null)
            {
                throw new ArgumentNullException("assembly");
            }
            if (string.IsNullOrEmpty(typeName))
            {
                throw new ArgumentException("A type name is required.", "typeName");
            }

            TypeDefinition type = FindType(assembly, typeName);
            if (type == null)
            {
                throw new ArgumentException("Type not found: " + typeName);
            }

            MethodDefinition method = FindMethod(type, methodName);
            if (method == null)
            {
                if (string.IsNullOrEmpty(methodName))
                {
                    throw new ArgumentException("Type '" + type.FullName + "' has no methods.");
                }
                throw new ArgumentException("Method not found: " + type.FullName + "::" + methodName);
            }

            return Explain(method);
        }

        // ------------------------------------------------------------------
        // Building the explanation
        // ------------------------------------------------------------------

        private static void Build(MethodDefinition method, MethodExplanation explanation)
        {
            explanation.Title = SafeTitle(method);
            explanation.Signature = BuildSignature(method, false);

            if (!HasBody(method))
            {
                BuildNoBody(method, explanation);
                return;
            }

            Facts facts = new Facts();
            List<Instruction> instructions = ReadInstructions(method, facts);
            if (instructions.Count == 0)
            {
                explanation.Summary = "This method has an empty body: it does nothing.";
                explanation.Pseudocode = "// empty method body";
                explanation.Observations.Add("The method body contains no instructions.");
                if (!string.IsNullOrEmpty(facts.ReadProblem))
                {
                    explanation.Observations.Add(facts.ReadProblem);
                }
                return;
            }

            Dictionary<int, int> indexByOffset = new Dictionary<int, int>();
            for (int i = 0; i < instructions.Count; i++)
            {
                Instruction instruction = instructions[i];
                if (instruction == null)
                {
                    continue;
                }
                try
                {
                    if (!indexByOffset.ContainsKey(instruction.Offset))
                    {
                        indexByOffset.Add(instruction.Offset, i);
                    }
                }
                catch (Exception)
                {
                    // A damaged instruction without a readable offset is simply not a target.
                }
            }

            CollectFacts(method, instructions, facts);

            Region root = BuildRegionTree(method, instructions, indexByOffset, facts);
            int[] depth = ComputeDepth(root, instructions.Count);

            explanation.Lines = BuildLines(method, instructions, depth);
            explanation.Pseudocode = BuildPseudocode(method, instructions, root);
            explanation.Summary = BuildSummary(method, facts, instructions.Count);
            explanation.Observations = BuildObservations(method, facts, instructions.Count);
        }

        private static bool HasBody(MethodDefinition method)
        {
            try
            {
                return method.HasBody && method.Body != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Explains the absence of a body instead of failing on it.</summary>
        private static void BuildNoBody(MethodDefinition method, MethodExplanation explanation)
        {
            string reason;
            string detail;

            try
            {
                if (method.IsAbstract)
                {
                    reason = "the method is abstract";
                    detail = "The implementation is supplied by a derived type.";
                }
                else if (method.IsPInvokeImpl)
                {
                    reason = "the method is a P/Invoke declaration";
                    detail = "The code lives in a native library, not in IL.";
                    try
                    {
                        if (method.PInvokeInfo != null && method.PInvokeInfo.Module != null)
                        {
                            detail += " Target module: " + method.PInvokeInfo.Module.Name + ".";
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                else if (method.IsRuntime)
                {
                    reason = "the method is marked runtime";
                    detail = "The runtime provides the implementation.";
                }
                else
                {
                    reason = "the metadata contains no method body";
                    detail = "This can happen for extern methods or for a damaged file.";
                }
            }
            catch (Exception ex)
            {
                reason = "the method flags could not be read";
                detail = OneLine(ex.Message);
            }

            explanation.Summary = "This method has no IL body (" + reason + "), so there is " +
                                  "nothing to explain instruction by instruction.";
            explanation.Pseudocode = "// no method body: " + reason;
            explanation.Observations.Add(detail);
            explanation.Lines = new List<ExplainLine>();
        }

        private static List<Instruction> ReadInstructions(MethodDefinition method, Facts facts)
        {
            List<Instruction> instructions = new List<Instruction>();
            try
            {
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    instructions.Add(instruction);
                }
            }
            catch (Exception ex)
            {
                facts.ReadProblem = "The instruction stream could not be read: " + OneLine(ex.Message);
            }
            return instructions;
        }

        /// <summary>Collects the conservative facts used by the summary and observations.</summary>
        private static void CollectFacts(MethodDefinition method, List<Instruction> instructions, Facts facts)
        {
            HashSet<string> readFields = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> writtenFields = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> calledMethods = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> createdTypes = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> strings = new HashSet<string>(StringComparer.Ordinal);

            facts.InstructionCount = instructions.Count;
            try
            {
                facts.LocalCount = method.Body.Variables.Count;
            }
            catch (Exception)
            {
            }

            try
            {
                foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
                {
                    if (handler == null)
                    {
                        continue;
                    }
                    facts.HandlerCount++;
                    facts.HandlerTypes.Add(HandlerText(handler));
                }
            }
            catch (Exception)
            {
            }

            for (int i = 0; i < instructions.Count; i++)
            {
                Instruction instruction = instructions[i];
                if (instruction == null)
                {
                    continue;
                }

                Code code;
                try
                {
                    code = instruction.OpCode.Code;
                }
                catch (Exception)
                {
                    continue;
                }

                FlowControl flow;
                try
                {
                    flow = instruction.OpCode.FlowControl;
                }
                catch (Exception)
                {
                    flow = FlowControl.Next;
                }

                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                {
                    // A jump to the immediately following instruction is a no-op left behind
                    // by the debug compiler; it is not a branch worth reporting.
                    if (IsJumpToNext(instructions, i, instruction))
                    {
                        continue;
                    }

                    facts.BranchCount++;
                    if (flow == FlowControl.Cond_Branch && code != Code.Switch)
                    {
                        facts.ConditionalBranchCount++;
                    }
                }
                if (code == Code.Switch)
                {
                    facts.SwitchCount++;
                }

                if (code == Code.Call || code == Code.Callvirt)
                {
                    facts.CallCount++;
                    if (code == Code.Callvirt)
                    {
                        facts.VirtualCallCount++;
                    }
                    MethodReference target = instruction.Operand as MethodReference;
                    if (target != null)
                    {
                        string name = MethodText(target);
                        if (calledMethods.Add(name))
                        {
                            facts.CalledMethods.Add(name);
                        }
                        try
                        {
                            if (target.Name == "Concat" && target.DeclaringType != null &&
                                target.DeclaringType.Name == "String")
                            {
                                facts.ConcatCount++;
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                if (code == Code.Newobj)
                {
                    facts.NewObjectCount++;
                    MethodReference constructor = instruction.Operand as MethodReference;
                    if (constructor != null && constructor.DeclaringType != null)
                    {
                        string name = TypeText(constructor.DeclaringType);
                        if (createdTypes.Add(name))
                        {
                            facts.CreatedTypes.Add(name);
                        }
                    }
                }

                if (code == Code.Ldfld || code == Code.Ldflda || code == Code.Ldsfld || code == Code.Ldsflda)
                {
                    facts.FieldReadCount++;
                    FieldReference field = instruction.Operand as FieldReference;
                    if (field != null)
                    {
                        string name = field.Name;
                        if (readFields.Add(name))
                        {
                            facts.FieldsRead.Add(name);
                        }
                        if (code == Code.Ldsfld || code == Code.Ldsflda)
                        {
                            facts.StaticFieldCount++;
                        }
                    }
                }

                if (code == Code.Stfld || code == Code.Stsfld)
                {
                    facts.FieldWriteCount++;
                    FieldReference field = instruction.Operand as FieldReference;
                    if (field != null)
                    {
                        string name = field.Name;
                        if (writtenFields.Add(name))
                        {
                            facts.FieldsWritten.Add(name);
                        }
                        if (code == Code.Stsfld)
                        {
                            facts.StaticFieldCount++;
                        }
                    }
                }

                if (code == Code.Ldstr)
                {
                    facts.StringCount++;
                    string value = instruction.Operand as string;
                    if (value != null)
                    {
                        string quoted = Quote(value);
                        if (strings.Add(quoted))
                        {
                            facts.Strings.Add(quoted);
                        }
                    }
                }

                if (code == Code.Ldc_I4 || code == Code.Ldc_I4_S || code == Code.Ldc_I8 ||
                    code == Code.Ldc_R4 || code == Code.Ldc_R8 ||
                    (code >= Code.Ldc_I4_M1 && code <= Code.Ldc_I4_8))
                {
                    facts.ConstantCount++;
                }

                if (code == Code.Throw)
                {
                    facts.ThrowCount++;
                }

                if (code == Code.Ret)
                {
                    facts.ReturnCount++;
                }
            }
        }

        // ------------------------------------------------------------------
        // Instruction list
        // ------------------------------------------------------------------

        private static List<ExplainLine> BuildLines(MethodDefinition method, List<Instruction> instructions, int[] depth)
        {
            List<ExplainLine> lines = new List<ExplainLine>(instructions.Count);
            for (int i = 0; i < instructions.Count; i++)
            {
                Instruction instruction = instructions[i];
                ExplainLine line = new ExplainLine();
                line.Indent = depth != null && i < depth.Length ? depth[i] : 0;

                if (instruction == null)
                {
                    line.Offset = 0;
                    line.Instruction = "(missing instruction)";
                    line.Meaning = "The instruction stream contains a null entry here.";
                    lines.Add(line);
                    continue;
                }

                try
                {
                    line.Offset = instruction.Offset;
                }
                catch (Exception)
                {
                    line.Offset = 0;
                }

                try
                {
                    line.Instruction = FormatInstruction(instruction);
                }
                catch (Exception ex)
                {
                    line.Instruction = "(unreadable instruction)";
                    line.Meaning = "The instruction could not be read: " + OneLine(ex.Message);
                    lines.Add(line);
                    continue;
                }

                try
                {
                    line.Meaning = Meaning(instruction, method);
                }
                catch (Exception ex)
                {
                    line.Meaning = "The meaning could not be determined: " + OneLine(ex.Message);
                }

                lines.Add(line);
            }
            return lines;
        }

        private static string FormatInstruction(Instruction instruction)
        {
            StringBuilder text = new StringBuilder();
            text.Append(Label(OffsetOf(instruction)));
            text.Append(": ");
            text.Append(OpcodeName(instruction));

            string operand;
            try
            {
                operand = FormatOperand(instruction);
            }
            catch (Exception ex)
            {
                operand = "(operand unreadable: " + OneLine(ex.Message) + ")";
            }
            if (!string.IsNullOrEmpty(operand))
            {
                text.Append(' ').Append(operand);
            }
            return text.ToString();
        }

        private static string FormatOperand(Instruction instruction)
        {
            object operand = instruction.Operand;
            if (operand == null)
            {
                return null;
            }

            if (operand is string)
            {
                return Quote((string)operand);
            }
            if (operand is Instruction)
            {
                return Label(OffsetOf((Instruction)operand));
            }
            if (operand is Instruction[])
            {
                Instruction[] targets = (Instruction[])operand;
                StringBuilder text = new StringBuilder();
                for (int i = 0; i < targets.Length; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(targets[i] == null ? "?" : Label(OffsetOf(targets[i])));
                }
                return text.ToString();
            }
            if (operand is TypeReference)
            {
                return TypeText((TypeReference)operand);
            }
            if (operand is MethodReference)
            {
                return MethodTextFull((MethodReference)operand);
            }
            if (operand is FieldReference)
            {
                return FieldTextFull((FieldReference)operand);
            }
            if (operand is VariableDefinition)
            {
                VariableDefinition variable = (VariableDefinition)operand;
                return "V_" + variable.Index + " (" + TypeText(variable.VariableType) + ")";
            }
            if (operand is ParameterDefinition)
            {
                ParameterDefinition parameter = (ParameterDefinition)operand;
                return SafeText(parameter.Name, "arg") + " (" + TypeText(parameter.ParameterType) + ")";
            }

            // Anything else is not a normal operand: print it honestly instead of guessing.
            IFormattable formattable = operand as IFormattable;
            if (formattable != null)
            {
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            }
            return "(" + operand.GetType().Name + ") " + operand;
        }

        /// <summary>A short description of one instruction.</summary>
        private static string Meaning(Instruction instruction, MethodDefinition method)
        {
            Code code = instruction.OpCode.Code;
            object operand = instruction.Operand;

            switch (code)
            {
                case Code.Nop:
                    return "do nothing (padding)";
                case Code.Break:
                    return "break into the debugger";
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                {
                    int argument = (int)code - (int)Code.Ldarg_0;
                    return "load argument " + argument + " (" + ArgumentName(method, argument) + ")";
                }
                case Code.Ldarg:
                case Code.Ldarg_S:
                    return "load argument " + ArgumentIndex(instruction) + " (" +
                           ArgumentName(method, ArgumentIndex(instruction)) + ")";
                case Code.Ldarga:
                case Code.Ldarga_S:
                    return "load the address of argument " + ArgumentIndex(instruction);
                case Code.Starg:
                case Code.Starg_S:
                    return "store into argument " + ArgumentIndex(instruction);
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                    return "load local " + ((int)code - (int)Code.Ldloc_0);
                case Code.Ldloc:
                case Code.Ldloc_S:
                    return "load local " + LocalIndex(instruction);
                case Code.Ldloca:
                case Code.Ldloca_S:
                    return "load the address of local " + LocalIndex(instruction);
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                    return "store into local " + ((int)code - (int)Code.Stloc_0);
                case Code.Stloc:
                case Code.Stloc_S:
                    return "store into local " + LocalIndex(instruction);
                case Code.Ldnull:
                    return "push null";
                case Code.Ldc_I4_M1:
                    return "push the constant -1";
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                    return "push the constant " + ((int)code - (int)Code.Ldc_I4_0);
                case Code.Ldc_I4_S:
                case Code.Ldc_I4:
                case Code.Ldc_I8:
                case Code.Ldc_R4:
                case Code.Ldc_R8:
                    return "push the constant " + ConstantText(operand);
                case Code.Ldstr:
                {
                    string value = operand as string;
                    if (value == null)
                    {
                        return "push a string operand that could not be read";
                    }
                    return "push the string " + Quote(value);
                }
                case Code.Dup:
                    return "duplicate the value on top of the stack";
                case Code.Pop:
                    return "discard the value on top of the stack";
                case Code.Jmp:
                    return "jump to " + MethodText(operand as MethodReference) + " (tail call)";
                case Code.Call:
                    return "call " + CallText(operand as MethodReference);
                case Code.Callvirt:
                    return "call " + CallText(operand as MethodReference) + " virtually";
                case Code.Calli:
                    return "call the function pointer on the stack";
                case Code.Ret:
                    return ReturnsVoid(method) ? "return from the method" : "return the value on the stack";
                case Code.Br:
                case Code.Br_S:
                    return "jump to " + Label(TargetOffset(instruction));
                case Code.Brtrue:
                case Code.Brtrue_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the value is true (non-zero)";
                case Code.Brfalse:
                case Code.Brfalse_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the value is false (zero or null)";
                case Code.Beq:
                case Code.Beq_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the two values are equal";
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the two values differ";
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the first value is greater or equal";
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the first value is greater";
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the first value is smaller or equal";
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                    return "jump to " + Label(TargetOffset(instruction)) + " if the first value is smaller";
                case Code.Switch:
                {
                    Instruction[] targets = operand as Instruction[];
                    return "switch over " + (targets == null ? 0 : targets.Length) + " case(s)";
                }
                case Code.Ldind_I1:
                case Code.Ldind_U1:
                case Code.Ldind_I2:
                case Code.Ldind_U2:
                case Code.Ldind_I4:
                case Code.Ldind_U4:
                case Code.Ldind_I8:
                case Code.Ldind_I:
                case Code.Ldind_R4:
                case Code.Ldind_R8:
                case Code.Ldind_Ref:
                    return "read a value through the pointer on the stack";
                case Code.Stind_Ref:
                case Code.Stind_I1:
                case Code.Stind_I2:
                case Code.Stind_I4:
                case Code.Stind_I8:
                case Code.Stind_R4:
                case Code.Stind_R8:
                case Code.Stind_I:
                    return "store a value through the pointer on the stack";
                case Code.Add:
                    return "add the two values on top of the stack";
                case Code.Sub:
                    return "subtract the two values on top of the stack";
                case Code.Mul:
                    return "multiply the two values on top of the stack";
                case Code.Div:
                case Code.Div_Un:
                    return "divide the two values on top of the stack";
                case Code.Rem:
                case Code.Rem_Un:
                    return "take the remainder of the two values on top of the stack";
                case Code.And:
                    return "bitwise and the two values on top of the stack";
                case Code.Or:
                    return "bitwise or the two values on top of the stack";
                case Code.Xor:
                    return "bitwise exclusive or the two values on top of the stack";
                case Code.Shl:
                    return "shift the value left";
                case Code.Shr:
                case Code.Shr_Un:
                    return "shift the value right";
                case Code.Neg:
                    return "negate the value on top of the stack";
                case Code.Not:
                    return "bitwise complement the value on top of the stack";
                case Code.Ceq:
                    return "compare the two values for equality (push true or false)";
                case Code.Cgt:
                case Code.Cgt_Un:
                    return "compare the two values (push true if the first is greater)";
                case Code.Clt:
                case Code.Clt_Un:
                    return "compare the two values (push true if the first is smaller)";
                case Code.Throw:
                    return "throw the exception on top of the stack";
                case Code.Rethrow:
                    return "rethrow the current exception";
                case Code.Ldfld:
                    return "read field '" + FieldName(operand as FieldReference) + "' of the object on the stack";
                case Code.Ldflda:
                    return "load the address of field '" + FieldName(operand as FieldReference) + "'";
                case Code.Stfld:
                    return "store the value into field '" + FieldName(operand as FieldReference) + "' of the object";
                case Code.Ldsfld:
                    return "read static field '" + FieldText(operand as FieldReference) + "'";
                case Code.Ldsflda:
                    return "load the address of static field '" + FieldText(operand as FieldReference) + "'";
                case Code.Stsfld:
                    return "store the value into static field '" + FieldText(operand as FieldReference) + "'";
                case Code.Stobj:
                    return "store a value at the address on the stack";
                case Code.Ldobj:
                    return "read a value from the address on the stack";
                case Code.Cpobj:
                    return "copy the value type at the address on the stack";
                case Code.Newobj:
                    return "create a new " + NewObjectText(operand as MethodReference);
                case Code.Castclass:
                    return "cast the object on the stack to " + TypeText(operand as TypeReference);
                case Code.Isinst:
                    return "check whether the object on the stack is a " + TypeText(operand as TypeReference);
                case Code.Box:
                    return "box the value as " + TypeText(operand as TypeReference);
                case Code.Unbox:
                    return "unbox the object as " + TypeText(operand as TypeReference);
                case Code.Unbox_Any:
                    return "unbox the object as " + TypeText(operand as TypeReference);
                case Code.Newarr:
                    return "create a new array of " + TypeText(operand as TypeReference);
                case Code.Ldlen:
                    return "push the length of the array on the stack";
                case Code.Ldelema:
                    return "load the address of an array element";
                case Code.Ldelem_I1:
                case Code.Ldelem_U1:
                case Code.Ldelem_I2:
                case Code.Ldelem_U2:
                case Code.Ldelem_I4:
                case Code.Ldelem_U4:
                case Code.Ldelem_I8:
                case Code.Ldelem_I:
                case Code.Ldelem_R4:
                case Code.Ldelem_R8:
                case Code.Ldelem_Ref:
                case Code.Ldelem_Any:
                    return "read an array element";
                case Code.Stelem_I:
                case Code.Stelem_I1:
                case Code.Stelem_I2:
                case Code.Stelem_I4:
                case Code.Stelem_I8:
                case Code.Stelem_R4:
                case Code.Stelem_R8:
                case Code.Stelem_Ref:
                case Code.Stelem_Any:
                    return "write an array element";
                case Code.Localloc:
                    return "allocate memory on the stack";
                case Code.Sizeof:
                    return "push the size of " + TypeText(operand as TypeReference);
                case Code.Ldtoken:
                    return "push the metadata token of " + TokenText(operand);
                case Code.Ldftn:
                    return "load the address of method " + MethodText(operand as MethodReference);
                case Code.Ldvirtftn:
                    return "load the address of the virtual method " + MethodText(operand as MethodReference);
                case Code.Initobj:
                    return "initialize a " + TypeText(operand as TypeReference) + " at the address on the stack";
                case Code.Leave:
                case Code.Leave_S:
                    return "leave the protected region, jumping to " + Label(TargetOffset(instruction));
                case Code.Endfinally:
                    return "end of the finally block";
                case Code.Endfilter:
                    return "end of the exception filter";
                case Code.Arglist:
                    return "push the argument list handle";
                case Code.Ckfinite:
                    return "throw if the value on the stack is not finite";
                case Code.Mkrefany:
                    return "make a typed reference";
                case Code.Refanyval:
                    return "extract the address from a typed reference";
                case Code.Refanytype:
                    return "extract the type from a typed reference";
                case Code.Cpblk:
                    return "copy a block of memory";
                case Code.Initblk:
                    return "initialize a block of memory";
                case Code.Unaligned:
                case Code.Volatile:
                case Code.Tail:
                case Code.Constrained:
                case Code.Readonly:
                case Code.No:
                    return "prefix for the next instruction";
                default:
                    if (IsConversion(code))
                    {
                        return "convert the value on the stack to " + ConversionName(code);
                    }
                    return "execute " + OpcodeName(instruction);
            }
        }

        // ------------------------------------------------------------------
        // Control-flow regions
        // ------------------------------------------------------------------

        private enum RegionKind
        {
            Root,
            If,
            Loop,
            Try
        }

        /// <summary>A nested control-flow block discovered in the instruction stream.</summary>
        private sealed class Region
        {
            public RegionKind Kind;
            public int Start;
            public int End;
            public int BranchIndex;
            public Instruction HeaderInstruction;
            public List<Region> Children = new List<Region>();
            public List<TrySegment> Segments;
        }

        /// <summary>One part of a try construct (the protected body or one handler).</summary>
        private sealed class TrySegment
        {
            public int Start;
            public int End;
            public string Header;
            public bool IsCatch;
            public Instruction HeaderInstruction;
        }

        /// <summary>
        /// Finds the blocks worth drawing: try regions from the handler table, loops from
        /// backward branches and if-blocks from forward conditional branches. The regions
        /// are then nested into a tree; overlapping candidates (damaged IL) are clamped or
        /// dropped rather than allowed to break the rendering.
        /// </summary>
        private static Region BuildRegionTree(MethodDefinition method, List<Instruction> instructions,
            Dictionary<int, int> indexByOffset, Facts facts)
        {
            Region root = new Region();
            root.Kind = RegionKind.Root;
            root.Start = 0;
            root.End = instructions.Count;

            List<Region> candidates = new List<Region>();

            try
            {
                AddTryRegions(method, instructions, indexByOffset, candidates);
            }
            catch (Exception)
            {
                // A damaged handler table must not hide the rest of the method.
            }

            for (int i = 0; i < instructions.Count; i++)
            {
                Instruction instruction = instructions[i];
                if (instruction == null)
                {
                    continue;
                }

                FlowControl flow;
                try
                {
                    flow = instruction.OpCode.FlowControl;
                }
                catch (Exception)
                {
                    continue;
                }

                if (flow != FlowControl.Branch && flow != FlowControl.Cond_Branch)
                {
                    continue;
                }

                if (IsLeave(instruction))
                {
                    continue;
                }

                Instruction target = null;
                try
                {
                    target = instruction.Operand as Instruction;
                }
                catch (Exception)
                {
                }
                if (target == null)
                {
                    continue;
                }

                int targetIndex;
                if (!indexByOffset.TryGetValue(TargetOffset(instruction), out targetIndex))
                {
                    continue;
                }

                if (targetIndex < i)
                {
                    // A backward branch is a loop back edge, whether it is conditional
                    // (the usual while/for shape) or unconditional.
                    Region loop = new Region();
                    loop.Kind = RegionKind.Loop;
                    loop.Start = targetIndex;
                    loop.End = i + 1;
                    loop.BranchIndex = i;
                    loop.HeaderInstruction = instructions[targetIndex];
                    candidates.Add(loop);
                }
                else if (flow == FlowControl.Cond_Branch && targetIndex > i + 1)
                {
                    Region block = new Region();
                    block.Kind = RegionKind.If;
                    block.Start = i;
                    block.End = targetIndex;
                    block.BranchIndex = i;
                    block.HeaderInstruction = instruction;
                    candidates.Add(block);
                }
            }

            candidates.Sort(delegate(Region a, Region b)
            {
                int result = a.Start.CompareTo(b.Start);
                if (result != 0)
                {
                    return result;
                }
                result = b.End.CompareTo(a.End);
                if (result != 0)
                {
                    return result;
                }
                return KindOrder(a.Kind).CompareTo(KindOrder(b.Kind));
            });

            for (int i = 0; i < candidates.Count; i++)
            {
                Region candidate = candidates[i];
                if (candidate.End - candidate.Start < 2)
                {
                    continue;
                }

                Region parent = FindParent(root, candidate);
                if (candidate.Start < parent.Start)
                {
                    candidate.Start = parent.Start;
                }
                if (candidate.End > parent.End)
                {
                    candidate.End = parent.End;
                }
                if (candidate.End - candidate.Start < 2)
                {
                    continue;
                }

                bool fits = true;
                for (int c = 0; c < parent.Children.Count; c++)
                {
                    Region sibling = parent.Children[c];
                    if (candidate.End <= sibling.Start || candidate.Start >= sibling.End)
                    {
                        continue;
                    }

                    // Partial overlap: move the candidate to the free side, or drop it.
                    if (candidate.Start >= sibling.Start)
                    {
                        candidate.Start = sibling.End;
                    }
                    else if (candidate.End <= sibling.End)
                    {
                        candidate.End = sibling.Start;
                    }
                    else
                    {
                        fits = false;
                        break;
                    }
                }

                if (!fits || candidate.End - candidate.Start < 2)
                {
                    continue;
                }

                parent.Children.Add(candidate);
                parent.Children.Sort(delegate(Region a, Region b) { return a.Start.CompareTo(b.Start); });
            }

            facts.LoopCount = CountKind(root, RegionKind.Loop);
            facts.IfCount = CountKind(root, RegionKind.If);
            return root;
        }

        private static void AddTryRegions(MethodDefinition method, List<Instruction> instructions,
            Dictionary<int, int> indexByOffset, List<Region> candidates)
        {
            List<ExceptionHandler> handlers = new List<ExceptionHandler>();
            foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
            {
                if (handler != null)
                {
                    handlers.Add(handler);
                }
            }
            if (handlers.Count == 0)
            {
                return;
            }

            // Handlers that share a try range describe one try construct with several
            // handlers, so they are grouped by the try start offset.
            List<int> order = new List<int>();
            Dictionary<int, List<ExceptionHandler>> groups = new Dictionary<int, List<ExceptionHandler>>();
            for (int i = 0; i < handlers.Count; i++)
            {
                ExceptionHandler handler = handlers[i];
                if (handler.TryStart == null || handler.TryEnd == null || handler.HandlerStart == null)
                {
                    continue;
                }

                int key = OffsetOf(handler.TryStart);
                List<ExceptionHandler> group;
                if (!groups.TryGetValue(key, out group))
                {
                    group = new List<ExceptionHandler>();
                    groups.Add(key, group);
                    order.Add(key);
                }
                group.Add(handler);
            }

            for (int g = 0; g < order.Count; g++)
            {
                List<ExceptionHandler> group = groups[order[g]];
                if (group.Count == 0)
                {
                    continue;
                }

                ExceptionHandler first = group[0];
                int tryStart;
                int tryEnd;
                if (!indexByOffset.TryGetValue(OffsetOf(first.TryStart), out tryStart) ||
                    !indexByOffset.TryGetValue(OffsetOf(first.TryEnd), out tryEnd))
                {
                    continue;
                }

                Region region = new Region();
                region.Kind = RegionKind.Try;
                region.Start = tryStart;
                region.HeaderInstruction = instructions[tryStart];
                region.Segments = new List<TrySegment>();

                TrySegment body = new TrySegment();
                body.Start = tryStart;
                body.End = tryEnd;
                body.Header = "try";
                body.HeaderInstruction = first.TryStart;
                region.Segments.Add(body);

                int regionEnd = tryEnd;
                for (int h = 0; h < group.Count; h++)
                {
                    ExceptionHandler handler = group[h];
                    int handlerStart;
                    if (!indexByOffset.TryGetValue(OffsetOf(handler.HandlerStart), out handlerStart))
                    {
                        continue;
                    }

                    int handlerEnd = instructions.Count;
                    if (handler.HandlerEnd != null)
                    {
                        if (!indexByOffset.TryGetValue(OffsetOf(handler.HandlerEnd), out handlerEnd))
                        {
                            handlerEnd = instructions.Count;
                        }
                    }
                    if (handlerEnd < handlerStart)
                    {
                        handlerEnd = handlerStart;
                    }

                    TrySegment segment = new TrySegment();
                    segment.Start = handlerStart;
                    segment.End = handlerEnd;
                    segment.Header = HandlerText(handler);
                    segment.IsCatch = handler.HandlerType == ExceptionHandlerType.Catch;
                    segment.HeaderInstruction = handler.HandlerStart;
                    region.Segments.Add(segment);

                    if (handlerEnd > regionEnd)
                    {
                        regionEnd = handlerEnd;
                    }
                }

                if (regionEnd > tryEnd)
                {
                    region.End = regionEnd;
                    candidates.Add(region);
                }
            }
        }

        private static int KindOrder(RegionKind kind)
        {
            switch (kind)
            {
                case RegionKind.Try:
                    return 0;
                case RegionKind.Loop:
                    return 1;
                case RegionKind.If:
                    return 2;
                default:
                    return 3;
            }
        }

        private static Region FindParent(Region root, Region candidate)
        {
            Region parent = root;
            bool moved = true;
            while (moved)
            {
                moved = false;
                for (int i = 0; i < parent.Children.Count; i++)
                {
                    Region child = parent.Children[i];
                    if (candidate.Start >= child.Start && candidate.End <= child.End &&
                        (child.End - child.Start) > (candidate.End - candidate.Start))
                    {
                        parent = child;
                        moved = true;
                        break;
                    }
                }
            }
            return parent;
        }

        private static int CountKind(Region region, RegionKind kind)
        {
            int count = 0;
            for (int i = 0; i < region.Children.Count; i++)
            {
                Region child = region.Children[i];
                if (child.Kind == kind)
                {
                    count++;
                }
                count += CountKind(child, kind);
            }
            return count;
        }

        /// <summary>Depth of every instruction: 0 is a direct method-body statement.</summary>
        private static int[] ComputeDepth(Region root, int count)
        {
            int[] depth = new int[count];
            AssignDepth(root, 0, depth);
            return depth;
        }

        private static void AssignDepth(Region region, int level, int[] depth)
        {
            for (int i = 0; i < region.Children.Count; i++)
            {
                Region child = region.Children[i];
                for (int index = child.Start; index < child.End && index < depth.Length; index++)
                {
                    if (level > depth[index])
                    {
                        depth[index] = level;
                    }
                }
                AssignDepth(child, level + 1, depth);
            }
        }

        private static string BuildPseudocode(MethodDefinition method, List<Instruction> instructions,
            Region root)
        {
            try
            {
                PseudoWriter writer = new PseudoWriter(method, instructions);
                return writer.Write(root);
            }
            catch (Exception ex)
            {
                return "// the pseudocode could not be built: " + OneLine(ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // Summary and observations
        // ------------------------------------------------------------------

        private static string BuildSummary(MethodDefinition method, Facts facts, int instructionCount)
        {
            StringBuilder text = new StringBuilder();
            string kind = MethodKind(method);
            string subject = Subject(method, facts, kind);

            text.Append(subject);
            if (text.Length > 0 && text[text.Length - 1] != '.')
            {
                text.Append('.');
            }
            text.Append(' ');
            text.Append(ShapeSentence(facts, instructionCount));
            return text.ToString();
        }

        /// <summary>The noun used in the summary ("Property getter", "Constructor", ...).</summary>
        private static string Subject(MethodDefinition method, Facts facts, string kind)
        {
            string typeName = method.DeclaringType == null ? "?" : TypeText(method.DeclaringType);

            if (kind == "Constructor")
            {
                StringBuilder text = new StringBuilder();
                text.Append("Constructor for ").Append(typeName);
                if (facts.FieldWriteCount > 0)
                {
                    text.Append(" that stores ").Append(facts.FieldWriteCount);
                    text.Append(facts.FieldWriteCount == 1 ? " field" : " fields");
                }
                if (facts.CallCount > 0)
                {
                    if (facts.FieldWriteCount > 0)
                    {
                        text.Append(" and");
                    }
                    text.Append(" calls ").Append(facts.CallCount);
                    text.Append(facts.CallCount == 1 ? " method" : " methods");
                }
                return text.ToString();
            }

            if (kind == "Property getter")
            {
                if (facts.FieldReadCount == 1 && facts.FieldWriteCount == 0 && facts.CallCount == 0 &&
                    facts.FieldsRead.Count > 0)
                {
                    return "Property getter that returns field '" + facts.FieldsRead[0] + "'";
                }
                if (facts.StaticFieldCount > 0 && facts.CallCount == 0)
                {
                    return "Property getter that reads static state";
                }
                return "Property getter that computes its return value";
            }

            if (kind == "Property setter")
            {
                if (facts.FieldWriteCount == 1 && facts.CallCount == 0 && facts.FieldsWritten.Count > 0)
                {
                    return "Property setter that stores its argument in field '" + facts.FieldsWritten[0] + "'";
                }
                return "Property setter that updates the object's state";
            }

            if (kind == "Event accessor")
            {
                return "Event accessor that " + (facts.CallCount > 0 ? "forwards the call" : "changes a field");
            }

            if (kind == "Factory")
            {
                return "Factory method that creates " + TypeText(method.ReturnType);
            }

            StringBuilder summary = new StringBuilder("Method");
            if (facts.CallCount > 0)
            {
                summary.Append(" that calls ").Append(facts.CallCount);
                summary.Append(facts.CallCount == 1 ? " method" : " methods");
                if (facts.FieldReadCount + facts.FieldWriteCount > 0)
                {
                    summary.Append(" and touches ")
                        .Append(facts.FieldReadCount + facts.FieldWriteCount)
                        .Append(" field(s)");
                }
            }
            else if (facts.FieldReadCount + facts.FieldWriteCount > 0)
            {
                summary.Append(" that reads or writes ")
                    .Append(facts.FieldReadCount + facts.FieldWriteCount)
                    .Append(" field(s)");
            }
            else if (facts.StringCount > 0 && facts.ConstantCount > 0)
            {
                summary.Append(" that works with string and numeric constants");
            }
            else if (facts.StringCount > 0)
            {
                summary.Append(" that works with strings");
            }
            else if (facts.ThrowCount > 0 && facts.ReturnCount == 0)
            {
                summary.Append(" that always throws");
            }
            else
            {
                summary.Append(" that neither calls anything nor touches a field");
            }
            return summary.ToString();
        }

        private static string ShapeSentence(Facts facts, int instructionCount)
        {
            StringBuilder text = new StringBuilder();
            text.Append("The body has ").Append(instructionCount);
            text.Append(instructionCount == 1 ? " instruction" : " instructions");

            List<string> parts = new List<string>();
            if (facts.HandlerCount > 0)
            {
                parts.Add(facts.HandlerCount == 1 ? "one exception handler" : facts.HandlerCount + " exception handlers");
            }
            if (facts.LoopCount > 0)
            {
                parts.Add(facts.LoopCount == 1 ? "one loop" : facts.LoopCount + " loops");
            }
            if (facts.IfCount > 0)
            {
                parts.Add(facts.IfCount == 1 ? "one conditional block" : facts.IfCount + " conditional blocks");
            }
            if (facts.SwitchCount > 0)
            {
                parts.Add(facts.SwitchCount == 1 ? "one switch" : facts.SwitchCount + " switches");
            }

            if (parts.Count == 0)
            {
                if (facts.BranchCount == 0)
                {
                    text.Append(" and no branches (straight-line)");
                }
                else
                {
                    text.Append(", ").Append(facts.BranchCount);
                    text.Append(facts.BranchCount == 1 ? " branch" : " branches");
                }
            }
            else
            {
                text.Append(", ");
                for (int i = 0; i < parts.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(i == parts.Count - 1 ? " and " : ", ");
                    }
                    text.Append(parts[i]);
                }
            }

            text.Append('.');
            return text.ToString();
        }

        private static List<string> BuildObservations(MethodDefinition method, Facts facts, int instructionCount)
        {
            List<string> observations = new List<string>();

            if (!string.IsNullOrEmpty(facts.ReadProblem))
            {
                observations.Add(facts.ReadProblem);
            }

            string kind = MethodKind(method);
            if (kind == "Property getter" || kind == "Property setter" || kind == "Event accessor")
            {
                observations.Add("The name '" + SafeText(method.Name, "?") + "' suggests a " +
                                 kind.ToLowerInvariant() + "; this is a naming heuristic, not a guarantee.");
            }
            if (kind == "Factory")
            {
                observations.Add("Looks like a factory: it is static, returns its own type and creates " +
                                 ListText(facts.CreatedTypes) + ".");
            }
            if (!string.IsNullOrEmpty(method.Name) && method.Name[0] == '<')
            {
                observations.Add("The name starts with '<': this is probably compiler-generated code " +
                                 "(a lambda, iterator or state machine).");
            }

            if (facts.FieldsRead.Count > 0)
            {
                observations.Add("Reads " + (facts.FieldsRead.Count == 1 ? "field " : "fields ") +
                                 ListText(facts.FieldsRead) + ".");
            }
            if (facts.FieldsWritten.Count > 0)
            {
                observations.Add("Writes " + (facts.FieldsWritten.Count == 1 ? "field " : "fields ") +
                                 ListText(facts.FieldsWritten) + ".");
            }
            if (facts.StaticFieldCount > 0)
            {
                observations.Add("Touches static state " + facts.StaticFieldCount + " time(s).");
            }
            if (facts.CalledMethods.Count > 0)
            {
                observations.Add("Calls " + facts.CallCount + " method(s): " +
                                 ListText(facts.CalledMethods) + ".");
            }
            if (facts.ConcatCount > 0)
            {
                observations.Add("Uses String.Concat " + facts.ConcatCount +
                                 " time(s): probably string concatenation.");
            }
            if (facts.CreatedTypes.Count > 0)
            {
                observations.Add("Creates " + facts.NewObjectCount + " object(s) with newobj: " +
                                 ListText(facts.CreatedTypes) + ".");
            }
            if (facts.Strings.Count > 0)
            {
                observations.Add("Uses " + facts.StringCount + " string literal(s): " +
                                 ListText(facts.Strings) + ".");
            }
            if (facts.ConstantCount > 0)
            {
                observations.Add("Pushes " + facts.ConstantCount + " numeric constant(s).");
            }
            if (facts.LocalCount > 0)
            {
                observations.Add("Declares " + facts.LocalCount + " local variable(s).");
            }
            if (facts.HandlerCount > 0)
            {
                observations.Add("Exception handling: " + ListText(facts.HandlerTypes) + ".");
            }
            if (facts.LoopCount > 0)
            {
                observations.Add("Branches backwards " + facts.LoopCount +
                                 " time(s): probably a loop.");
            }
            if (facts.IfCount > 0)
            {
                observations.Add("Branches forwards " + facts.IfCount +
                                 " time(s): probably an if/else or a guard clause.");
            }
            if (facts.SwitchCount > 0)
            {
                observations.Add("Contains a switch over several targets.");
            }
            if (facts.BranchCount == 0)
            {
                observations.Add("No branches: the instructions run from top to bottom.");
            }
            if (facts.CallCount == 0 && facts.FieldReadCount + facts.FieldWriteCount == 0 &&
                facts.BranchCount == 0 && instructionCount <= 8 && kind == "Method")
            {
                observations.Add("Very small and self-contained: probably a constant, a default value " +
                                 "or a trivial forwarding method.");
            }
            if (facts.ThrowCount > 0 && facts.ReturnCount == 0)
            {
                observations.Add("No ret instruction: every path seems to end with throw.");
            }
            else if (facts.ReturnCount == 0)
            {
                observations.Add("No ret instruction: the body may have been read only in part.");
            }

            if (observations.Count > 12)
            {
                observations.RemoveRange(12, observations.Count - 12);
            }
            return observations;
        }

        // ------------------------------------------------------------------
        // Naming helpers
        // ------------------------------------------------------------------

        private static string MethodKind(MethodDefinition method)
        {
            if (method.IsConstructor)
            {
                return "Constructor";
            }
            if (IsStaticFactory(method))
            {
                return "Factory";
            }

            string name = method.Name ?? string.Empty;
            if (name.StartsWith("get_", StringComparison.Ordinal) && name.Length > 4)
            {
                return "Property getter";
            }
            if (name.StartsWith("set_", StringComparison.Ordinal) && name.Length > 4)
            {
                return "Property setter";
            }
            if ((name.StartsWith("add_", StringComparison.Ordinal) ||
                 name.StartsWith("remove_", StringComparison.Ordinal)) && name.Length > 4)
            {
                return "Event accessor";
            }
            return "Method";
        }

        /// <summary>
        /// A static method that returns its own type and creates an object of it is probably
        /// a factory. The check is intentionally narrow so that ordinary methods are not
        /// mislabelled.
        /// </summary>
        private static bool IsStaticFactory(MethodDefinition method)
        {
            try
            {
                if (!method.IsStatic || method.IsConstructor || method.DeclaringType == null)
                {
                    return false;
                }
                if (method.ReturnType == null || method.ReturnType.MetadataType == MetadataType.Void)
                {
                    return false;
                }
                if (!string.Equals(TypeText(method.ReturnType), TypeText(method.DeclaringType),
                        StringComparison.Ordinal))
                {
                    return false;
                }

                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction == null)
                    {
                        continue;
                    }
                    if (instruction.OpCode.Code != Code.Newobj)
                    {
                        continue;
                    }
                    MethodReference constructor = instruction.Operand as MethodReference;
                    if (constructor != null && constructor.DeclaringType != null &&
                        string.Equals(TypeText(constructor.DeclaringType), TypeText(method.DeclaringType),
                            StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static string SafeTitle(MethodDefinition method)
        {
            try
            {
                string type = method.DeclaringType == null ? "?" : method.DeclaringType.FullName;
                string name = SafeText(method.Name, "?");
                StringBuilder parameters = new StringBuilder();
                for (int i = 0; i < method.Parameters.Count; i++)
                {
                    if (i > 0)
                    {
                        parameters.Append(", ");
                    }
                    parameters.Append(TypeText(method.Parameters[i].ParameterType));
                }
                return type + "::" + name + "(" + parameters + ")";
            }
            catch (Exception)
            {
                return "(unreadable method)";
            }
        }

        private static string BuildSignature(MethodDefinition method, bool includeDeclaringType)
        {
            try
            {
                StringBuilder text = new StringBuilder();
                text.Append(Visibility(method)).Append(' ');
                if (method.IsStatic)
                {
                    text.Append("static ");
                }
                if (method.IsAbstract)
                {
                    text.Append("abstract ");
                }
                else if (method.IsVirtual && !method.IsFinal)
                {
                    text.Append("virtual ");
                }

                string name = method.Name ?? "?";
                if (method.IsConstructor)
                {
                    name = method.DeclaringType == null ? "?" : TypeText(method.DeclaringType);
                }
                else
                {
                    text.Append(TypeText(method.ReturnType)).Append(' ');
                    if (includeDeclaringType && method.DeclaringType != null)
                    {
                        text.Append(TypeText(method.DeclaringType)).Append('.');
                    }
                }

                text.Append(name).Append('(');
                for (int i = 0; i < method.Parameters.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(TypeText(method.Parameters[i].ParameterType)).Append(' ');
                    text.Append(SafeText(method.Parameters[i].Name, "arg" + i));
                }
                text.Append(')');
                return text.ToString();
            }
            catch (Exception)
            {
                return "(unreadable signature)";
            }
        }

        private static string Visibility(MethodDefinition method)
        {
            if (method.IsPublic)
            {
                return "public";
            }
            if (method.IsFamilyOrAssembly)
            {
                return "protected internal";
            }
            if (method.IsFamilyAndAssembly)
            {
                return "private protected";
            }
            if (method.IsFamily)
            {
                return "protected";
            }
            if (method.IsAssembly)
            {
                return "internal";
            }
            if (method.IsPrivate)
            {
                return "private";
            }
            return "internal";
        }

        private static string TypeText(TypeReference type)
        {
            if (type == null)
            {
                return "?";
            }

            try
            {
                if (type.IsGenericParameter)
                {
                    return type.Name;
                }

                ByReferenceType byReference = type as ByReferenceType;
                if (byReference != null)
                {
                    return TypeText(byReference.ElementType) + "&";
                }

                PointerType pointer = type as PointerType;
                if (pointer != null)
                {
                    return TypeText(pointer.ElementType) + "*";
                }

                ArrayType array = type as ArrayType;
                if (array != null)
                {
                    StringBuilder brackets = new StringBuilder("[");
                    for (int i = 1; i < array.Rank; i++)
                    {
                        brackets.Append(',');
                    }
                    brackets.Append(']');
                    return TypeText(array.ElementType) + brackets;
                }

                OptionalModifierType optional = type as OptionalModifierType;
                if (optional != null)
                {
                    return TypeText(optional.ElementType);
                }
                RequiredModifierType required = type as RequiredModifierType;
                if (required != null)
                {
                    return TypeText(required.ElementType);
                }
                PinnedType pinned = type as PinnedType;
                if (pinned != null)
                {
                    return TypeText(pinned.ElementType);
                }
                SentinelType sentinel = type as SentinelType;
                if (sentinel != null)
                {
                    return TypeText(sentinel.ElementType);
                }

                GenericInstanceType generic = type as GenericInstanceType;
                if (generic != null)
                {
                    StringBuilder text = new StringBuilder(StripArity(TypeText(generic.ElementType)));
                    text.Append('<');
                    for (int i = 0; i < generic.GenericArguments.Count; i++)
                    {
                        if (i > 0)
                        {
                            text.Append(", ");
                        }
                        text.Append(TypeText(generic.GenericArguments[i]));
                    }
                    text.Append('>');
                    return text.ToString();
                }

                switch (type.MetadataType)
                {
                    case MetadataType.Void:
                        return "void";
                    case MetadataType.Boolean:
                        return "bool";
                    case MetadataType.Char:
                        return "char";
                    case MetadataType.SByte:
                        return "sbyte";
                    case MetadataType.Byte:
                        return "byte";
                    case MetadataType.Int16:
                        return "short";
                    case MetadataType.UInt16:
                        return "ushort";
                    case MetadataType.Int32:
                        return "int";
                    case MetadataType.UInt32:
                        return "uint";
                    case MetadataType.Int64:
                        return "long";
                    case MetadataType.UInt64:
                        return "ulong";
                    case MetadataType.Single:
                        return "float";
                    case MetadataType.Double:
                        return "double";
                    case MetadataType.String:
                        return "string";
                    case MetadataType.Object:
                        return "object";
                    case MetadataType.IntPtr:
                        return "IntPtr";
                    case MetadataType.UIntPtr:
                        return "UIntPtr";
                }

                string name = StripArity(type.Name);
                if (type.DeclaringType != null)
                {
                    return TypeText(type.DeclaringType) + "." + name;
                }
                return name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string StripArity(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "?";
            }
            int tick = name.LastIndexOf('`');
            if (tick > 0)
            {
                return name.Substring(0, tick);
            }
            return name;
        }

        private static string MethodText(MethodReference method)
        {
            if (method == null)
            {
                return "?";
            }
            try
            {
                StringBuilder text = new StringBuilder(MethodNameText(method));
                text.Append('(');
                for (int i = 0; i < method.Parameters.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(TypeText(method.Parameters[i].ParameterType));
                }
                text.Append(')');
                return text.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>"Type.Method" without the parameter list (constructors use "Type::.ctor").</summary>
        private static string MethodNameText(MethodReference method)
        {
            if (method == null)
            {
                return "?";
            }
            try
            {
                string type = method.DeclaringType == null ? "?" : TypeText(method.DeclaringType);
                string name = SafeText(method.Name, "?");
                if (name.Length > 0 && name[0] == '.')
                {
                    return type + "::" + name;
                }
                return type + "." + name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string MethodTextFull(MethodReference method)
        {
            if (method == null)
            {
                return "?";
            }
            try
            {
                StringBuilder text = new StringBuilder();
                text.Append(method.DeclaringType == null ? "?" : TypeText(method.DeclaringType));
                text.Append("::").Append(SafeText(method.Name, "?"));
                text.Append('(');
                for (int i = 0; i < method.Parameters.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(TypeText(method.Parameters[i].ParameterType));
                }
                text.Append(')');
                return text.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string CallText(MethodReference method)
        {
            if (method == null)
            {
                return "? (the call target could not be read)";
            }
            return MethodText(method) + " (" + method.Parameters.Count + " argument" +
                   (method.Parameters.Count == 1 ? string.Empty : "s") + ")";
        }

        private static string NewObjectText(MethodReference constructor)
        {
            if (constructor == null || constructor.DeclaringType == null)
            {
                return "object (the constructor could not be read)";
            }
            return TypeText(constructor.DeclaringType) + " (constructor with " +
                   constructor.Parameters.Count + " argument" +
                   (constructor.Parameters.Count == 1 ? string.Empty : "s") + ")";
        }

        private static string FieldText(FieldReference field)
        {
            if (field == null)
            {
                return "?";
            }
            try
            {
                return TypeText(field.DeclaringType) + "." + SafeText(field.Name, "?");
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string FieldName(FieldReference field)
        {
            return field == null ? "?" : SafeText(field.Name, "?");
        }

        private static string FieldTextFull(FieldReference field)
        {
            if (field == null)
            {
                return "?";
            }
            try
            {
                return TypeText(field.DeclaringType) + "::" + SafeText(field.Name, "?");
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string TokenText(object operand)
        {
            if (operand == null)
            {
                return "?";
            }
            if (operand is TypeReference)
            {
                return TypeText((TypeReference)operand);
            }
            if (operand is MethodReference)
            {
                return MethodText((MethodReference)operand);
            }
            if (operand is FieldReference)
            {
                return FieldText((FieldReference)operand);
            }
            return SafeText(operand.ToString(), "?");
        }

        private static string HandlerText(ExceptionHandler handler)
        {
            if (handler == null)
            {
                return "handler";
            }
            try
            {
                switch (handler.HandlerType)
                {
                    case ExceptionHandlerType.Catch:
                        return "catch (" + TypeText(handler.CatchType) + ")";
                    case ExceptionHandlerType.Finally:
                        return "finally";
                    case ExceptionHandlerType.Filter:
                        return "filter at " + Label(handler.FilterStart == null ? -1 : handler.FilterStart.Offset);
                    default:
                        return "handler";
                }
            }
            catch (Exception)
            {
                return "handler";
            }
        }

        private static string ArgumentName(MethodDefinition method, int index)
        {
            try
            {
                if (method.HasThis && index == 0)
                {
                    return "this";
                }
                int parameterIndex = method.HasThis ? index - 1 : index;
                if (parameterIndex >= 0 && parameterIndex < method.Parameters.Count)
                {
                    return SafeText(method.Parameters[parameterIndex].Name, "arg" + index);
                }
            }
            catch (Exception)
            {
            }
            return "arg" + index;
        }

        private static string LocalName(MethodDefinition method, int index)
        {
            try
            {
                if (method.Body != null && index >= 0 && index < method.Body.Variables.Count)
                {
                    string name = method.Body.Variables[index].Name;
                    if (!string.IsNullOrEmpty(name))
                    {
                        return name;
                    }
                }
            }
            catch (Exception)
            {
            }
            return "V_" + index;
        }

        private static int ArgumentIndex(Instruction instruction)
        {
            try
            {
                ParameterDefinition parameter = instruction.Operand as ParameterDefinition;
                if (parameter != null)
                {
                    int sequence = parameter.Sequence;
                    return sequence >= 0 ? sequence : Math.Max(0, parameter.Index);
                }
            }
            catch (Exception)
            {
            }
            return 0;
        }

        private static int LocalIndex(Instruction instruction)
        {
            try
            {
                VariableDefinition variable = instruction.Operand as VariableDefinition;
                if (variable != null)
                {
                    return Math.Max(0, variable.Index);
                }
            }
            catch (Exception)
            {
            }
            return 0;
        }

        private static bool ReturnsVoid(MethodReference method)
        {
            try
            {
                return method.ReturnType == null || method.ReturnType.MetadataType == MetadataType.Void;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool IsLeave(Instruction instruction)
        {
            try
            {
                Code code = instruction.OpCode.Code;
                return code == Code.Leave || code == Code.Leave_S;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True when a branch targets the instruction that follows it. The debug compiler
        /// emits such jumps around local stores; they carry no meaning for a reader.
        /// </summary>
        private static bool IsJumpToNext(List<Instruction> instructions, int index, Instruction instruction)
        {
            if (instruction == null || index < 0 || index + 1 >= instructions.Count)
            {
                return false;
            }

            Instruction target;
            try
            {
                target = instruction.Operand as Instruction;
            }
            catch (Exception)
            {
                return false;
            }

            return target != null && ReferenceEquals(target, instructions[index + 1]);
        }

        private static bool IsConversion(Code code)
        {
            switch (code)
            {
                case Code.Conv_I1:
                case Code.Conv_I2:
                case Code.Conv_I4:
                case Code.Conv_I8:
                case Code.Conv_R4:
                case Code.Conv_R8:
                case Code.Conv_U4:
                case Code.Conv_U8:
                case Code.Conv_R_Un:
                case Code.Conv_Ovf_I1_Un:
                case Code.Conv_Ovf_I2_Un:
                case Code.Conv_Ovf_I4_Un:
                case Code.Conv_Ovf_I8_Un:
                case Code.Conv_Ovf_U1_Un:
                case Code.Conv_Ovf_U2_Un:
                case Code.Conv_Ovf_U4_Un:
                case Code.Conv_Ovf_U8_Un:
                case Code.Conv_Ovf_I_Un:
                case Code.Conv_Ovf_U_Un:
                case Code.Conv_Ovf_I1:
                case Code.Conv_Ovf_U1:
                case Code.Conv_Ovf_I2:
                case Code.Conv_Ovf_U2:
                case Code.Conv_Ovf_I4:
                case Code.Conv_Ovf_U4:
                case Code.Conv_Ovf_I8:
                case Code.Conv_Ovf_U8:
                case Code.Conv_U2:
                case Code.Conv_U1:
                case Code.Conv_I:
                case Code.Conv_Ovf_I:
                case Code.Conv_Ovf_U:
                case Code.Conv_U:
                    return true;
                default:
                    return false;
            }
        }

        private static string ConversionName(Code code)
        {
            switch (code)
            {
                case Code.Conv_I1:
                case Code.Conv_Ovf_I1:
                case Code.Conv_Ovf_I1_Un:
                    return "sbyte";
                case Code.Conv_I2:
                case Code.Conv_Ovf_I2:
                case Code.Conv_Ovf_I2_Un:
                    return "short";
                case Code.Conv_I4:
                case Code.Conv_Ovf_I4:
                case Code.Conv_Ovf_I4_Un:
                    return "int";
                case Code.Conv_I8:
                case Code.Conv_Ovf_I8:
                case Code.Conv_Ovf_I8_Un:
                    return "long";
                case Code.Conv_R4:
                    return "float";
                case Code.Conv_R8:
                case Code.Conv_R_Un:
                    return "double";
                case Code.Conv_U1:
                case Code.Conv_Ovf_U1:
                case Code.Conv_Ovf_U1_Un:
                    return "byte";
                case Code.Conv_U2:
                case Code.Conv_Ovf_U2:
                case Code.Conv_Ovf_U2_Un:
                    return "ushort";
                case Code.Conv_U4:
                case Code.Conv_Ovf_U4:
                case Code.Conv_Ovf_U4_Un:
                    return "uint";
                case Code.Conv_U8:
                case Code.Conv_Ovf_U8:
                case Code.Conv_Ovf_U8_Un:
                    return "ulong";
                case Code.Conv_I:
                case Code.Conv_Ovf_I:
                case Code.Conv_Ovf_I_Un:
                    return "IntPtr";
                case Code.Conv_U:
                case Code.Conv_Ovf_U:
                case Code.Conv_Ovf_U_Un:
                    return "UIntPtr";
                default:
                    return "?";
            }
        }

        // ------------------------------------------------------------------
        // Small formatting helpers
        // ------------------------------------------------------------------

        private static int OffsetOf(Instruction instruction)
        {
            try
            {
                return instruction == null ? -1 : instruction.Offset;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string Label(int offset)
        {
            return offset < 0 ? "IL_????" : "IL_" + offset.ToString("x4", CultureInfo.InvariantCulture);
        }

        private static int TargetOffset(Instruction instruction)
        {
            try
            {
                Instruction target = instruction == null ? null : instruction.Operand as Instruction;
                return target == null ? -1 : target.Offset;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string OpcodeName(Instruction instruction)
        {
            try
            {
                return instruction.OpCode.Name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string ConstantText(object operand)
        {
            if (operand == null)
            {
                return "?";
            }
            if (operand is bool)
            {
                return ((bool)operand) ? "true" : "false";
            }
            if (operand is char)
            {
                return "'" + Escape(operand.ToString()) + "'";
            }
            IFormattable formattable = operand as IFormattable;
            if (formattable != null)
            {
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            }
            return SafeText(operand.ToString(), "?");
        }

        private static string Quote(string value)
        {
            if (value == null)
            {
                return "null";
            }
            string text = value;
            if (text.Length > 60)
            {
                text = text.Substring(0, 60) + "...";
            }
            return "\"" + Escape(text) + "\"";
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }
            StringBuilder text = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\r':
                        text.Append("\\r");
                        break;
                    case '\n':
                        text.Append("\\n");
                        break;
                    case '\t':
                        text.Append("\\t");
                        break;
                    case '"':
                        text.Append("\\\"");
                        break;
                    case '\\':
                        text.Append("\\\\");
                        break;
                    default:
                        text.Append(c);
                        break;
                }
            }
            return text.ToString();
        }

        private static string SafeText(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        private static string OneLine(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "?";
            }
            string text = value.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length > 160 ? text.Substring(0, 160) + "..." : text;
        }

        private static string ListText(List<string> values)
        {
            if (values == null || values.Count == 0)
            {
                return "nothing";
            }
            StringBuilder text = new StringBuilder();
            int count = Math.Min(values.Count, MaxListedNames);
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    text.Append(", ");
                }
                text.Append(values[i]);
            }
            if (values.Count > count)
            {
                text.Append(" and ").Append(values.Count - count).Append(" more");
            }
            return text.ToString();
        }

        /// <summary>Everything the summary and the observations need to know.</summary>
        private sealed class Facts
        {
            public int InstructionCount;
            public int BranchCount;
            public int ConditionalBranchCount;
            public int SwitchCount;
            public int LoopCount;
            public int IfCount;
            public int HandlerCount;
            public int CallCount;
            public int VirtualCallCount;
            public int NewObjectCount;
            public int FieldReadCount;
            public int FieldWriteCount;
            public int StaticFieldCount;
            public int StringCount;
            public int ConstantCount;
            public int ConcatCount;
            public int LocalCount;
            public int ThrowCount;
            public int ReturnCount;
            public string ReadProblem;
            public readonly List<string> FieldsRead = new List<string>();
            public readonly List<string> FieldsWritten = new List<string>();
            public readonly List<string> CalledMethods = new List<string>();
            public readonly List<string> CreatedTypes = new List<string>();
            public readonly List<string> Strings = new List<string>();
            public readonly List<string> HandlerTypes = new List<string>();
        }

        // ------------------------------------------------------------------
        // Pseudocode renderer
        // ------------------------------------------------------------------

        /// <summary>
        /// Renders the nested pseudo-C# sketch. A tiny symbolic stack folds the common
        /// instructions into expressions ("return this.text;"), while everything else falls
        /// back to an honest comment. The renderer is deliberately forgiving: an unbalanced
        /// or unreadable instruction produces "?" and a note instead of an exception.
        /// </summary>
        private sealed class PseudoWriter
        {
            private readonly MethodDefinition method;
            private readonly List<Instruction> instructions;
            private readonly StringBuilder output = new StringBuilder();
            private readonly List<string> stack = new List<string>();
            private int emitted;

            public PseudoWriter(MethodDefinition method, List<Instruction> instructions)
            {
                this.method = method;
                this.instructions = instructions;
            }

            public string Write(Region root)
            {
                output.AppendLine(BuildSignature(method, false));
                output.AppendLine("{");
                RenderContent(root.Start, root.End, 0, root.Children);

                if (emitted == 0 && instructions.Count > 0)
                {
                    output.AppendLine("    // the body only rearranges the evaluation stack; " +
                                      "nothing worth a statement");
                }
                output.AppendLine("}");

                if (emitted >= MaxPseudoLines)
                {
                    output.AppendLine("// ... the body is too large; the listing was truncated");
                }
                return output.ToString();
            }

            private void RenderContent(int start, int end, int depth, List<Region> children)
            {
                int index = start;
                for (int i = 0; i < children.Count; i++)
                {
                    Region child = children[i];
                    if (child.Start < start || child.End > end)
                    {
                        continue;
                    }

                    while (index < child.Start)
                    {
                        EmitInstruction(index, depth);
                        index++;
                    }

                    RenderRegion(child, depth);
                    index = child.End;
                }

                while (index < end)
                {
                    EmitInstruction(index, depth);
                    index++;
                }
            }

            private void RenderRegion(Region region, int depth)
            {
                switch (region.Kind)
                {
                    case RegionKind.If:
                        RenderIf(region, depth);
                        break;
                    case RegionKind.Loop:
                        RenderLoop(region, depth);
                        break;
                    case RegionKind.Try:
                        RenderTry(region, depth);
                        break;
                    default:
                        RenderContent(region.Start, region.End, depth, region.Children);
                        break;
                }
            }

            private void RenderIf(Region region, int depth)
            {
                Instruction branch = InstructionAt(region.BranchIndex);

                string condition = InvertBranchCondition(branch);
                if (condition == null)
                {
                    condition = "the branch at " + Label(OffsetOf(branch)) + " is not taken";
                }

                EmitLine(depth, "if (" + condition + ") {", branch);
                RenderContent(region.BranchIndex + 1, region.End, depth + 1, region.Children);
                EmitLine(depth, "}", null);

                // The stack is not restored: a block may legitimately leave a value behind
                // (the compiler's lazy-initialisation pattern pushes the cached object).
            }

            private void RenderLoop(Region region, int depth)
            {
                List<string> entry = new List<string>(stack);

                // The back edge is kept in the body on purpose: "if (condition) goto ..."
                // is exactly what the IL does, while a "while (...)" header would pretend
                // to know which instruction evaluates the condition.
                EmitLine(depth, "loop {", region.HeaderInstruction);
                RenderContent(region.Start, region.End, depth + 1, region.Children);
                EmitLine(depth, "}", null);

                stack.Clear();
                stack.AddRange(entry);
            }

            private void RenderTry(Region region, int depth)
            {
                List<string> entry = new List<string>(stack);

                if (region.Segments == null || region.Segments.Count == 0)
                {
                    EmitLine(depth, "try {", region.HeaderInstruction);
                    RenderContent(region.Start, region.End, depth + 1, region.Children);
                    EmitLine(depth, "}", null);
                }
                else
                {
                    for (int i = 0; i < region.Segments.Count; i++)
                    {
                        TrySegment segment = region.Segments[i];
                        if (i == 0)
                        {
                            EmitLine(depth, "try", segment.HeaderInstruction);
                        }
                        else
                        {
                            EmitLine(depth, "}", null);
                            EmitLine(depth, segment.Header, segment.HeaderInstruction);
                        }
                        EmitLine(depth, "{", null);

                        stack.Clear();
                        if (segment.IsCatch)
                        {
                            Push("exception");
                        }
                        RenderContent(segment.Start, segment.End, depth + 1, region.Children);
                    }
                    EmitLine(depth, "}", null);
                }

                stack.Clear();
                stack.AddRange(entry);
            }

            private void EmitInstruction(int index, int depth)
            {
                Instruction instruction = InstructionAt(index);
                if (instruction == null)
                {
                    EmitLine(depth, "// the instruction stream has a null entry here", null);
                    return;
                }

                string statement;
                try
                {
                    statement = Simulate(index, instruction);
                }
                catch (Exception ex)
                {
                    EmitLine(depth, "// could not read this instruction: " + OneLine(ex.Message), instruction);
                    return;
                }

                if (statement != null)
                {
                    EmitLine(depth, statement, instruction);
                }
            }

            private void EmitLine(int depth, string text, Instruction instruction)
            {
                if (emitted >= MaxPseudoLines)
                {
                    return;
                }
                emitted++;

                for (int i = 0; i <= depth; i++)
                {
                    output.Append("    ");
                }
                output.Append(text);

                if (instruction != null && !text.StartsWith("//", StringComparison.Ordinal))
                {
                    output.Append("    // ");
                    output.Append(Label(OffsetOf(instruction)));
                    output.Append(": ");
                    output.Append(OpcodeName(instruction));
                }
                output.AppendLine();
            }

            // ----------------------------------------------------------
            // Symbolic stack
            // ----------------------------------------------------------

            private void Push(string value)
            {
                stack.Add(stack.Count < 64 ? value : "?");
            }

            private string Pop()
            {
                if (stack.Count == 0)
                {
                    return "?";
                }
                string value = stack[stack.Count - 1];
                stack.RemoveAt(stack.Count - 1);
                return value;
            }

            private string Peek()
            {
                return stack.Count == 0 ? "?" : stack[stack.Count - 1];
            }

            /// <summary>
            /// Turns one instruction into a pseudo-C# statement (or null when the instruction
            /// only changes the symbolic stack) and updates the stack.
            /// </summary>
            private string Simulate(int index, Instruction instruction)
            {
                Code code = instruction.OpCode.Code;
                object operand = instruction.Operand;

                if (IsJumpToNext(instructions, index, instruction))
                {
                    return null;
                }

                if (IsConversion(code))
                {
                    Push("(" + ConversionName(code) + ")" + Wrap(Pop()));
                    return null;
                }

                switch (code)
                {
                    case Code.Nop:
                    case Code.Break:
                        return null;
                    case Code.Ldarg_0:
                        Push(ArgumentName(method, 0));
                        return null;
                    case Code.Ldarg_1:
                        Push(ArgumentName(method, 1));
                        return null;
                    case Code.Ldarg_2:
                        Push(ArgumentName(method, 2));
                        return null;
                    case Code.Ldarg_3:
                        Push(ArgumentName(method, 3));
                        return null;
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                        Push(ArgumentName(method, ArgumentIndex(instruction)));
                        return null;
                    case Code.Ldarga:
                    case Code.Ldarga_S:
                        Push("&" + ArgumentName(method, ArgumentIndex(instruction)));
                        return null;
                    case Code.Starg:
                    case Code.Starg_S:
                        return ArgumentName(method, ArgumentIndex(instruction)) + " = " + Pop() + ";";
                    case Code.Ldloc_0:
                        Push(LocalName(method, 0));
                        return null;
                    case Code.Ldloc_1:
                        Push(LocalName(method, 1));
                        return null;
                    case Code.Ldloc_2:
                        Push(LocalName(method, 2));
                        return null;
                    case Code.Ldloc_3:
                        Push(LocalName(method, 3));
                        return null;
                    case Code.Ldloc:
                    case Code.Ldloc_S:
                        Push(LocalName(method, LocalIndex(instruction)));
                        return null;
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                        Push("&" + LocalName(method, LocalIndex(instruction)));
                        return null;
                    case Code.Stloc_0:
                        return LocalName(method, 0) + " = " + Pop() + ";";
                    case Code.Stloc_1:
                        return LocalName(method, 1) + " = " + Pop() + ";";
                    case Code.Stloc_2:
                        return LocalName(method, 2) + " = " + Pop() + ";";
                    case Code.Stloc_3:
                        return LocalName(method, 3) + " = " + Pop() + ";";
                    case Code.Stloc:
                    case Code.Stloc_S:
                        return LocalName(method, LocalIndex(instruction)) + " = " + Pop() + ";";
                    case Code.Ldnull:
                        Push("null");
                        return null;
                    case Code.Ldc_I4_M1:
                        Push("-1");
                        return null;
                    case Code.Ldc_I4_0:
                        Push("0");
                        return null;
                    case Code.Ldc_I4_1:
                        Push("1");
                        return null;
                    case Code.Ldc_I4_2:
                        Push("2");
                        return null;
                    case Code.Ldc_I4_3:
                        Push("3");
                        return null;
                    case Code.Ldc_I4_4:
                        Push("4");
                        return null;
                    case Code.Ldc_I4_5:
                        Push("5");
                        return null;
                    case Code.Ldc_I4_6:
                        Push("6");
                        return null;
                    case Code.Ldc_I4_7:
                        Push("7");
                        return null;
                    case Code.Ldc_I4_8:
                        Push("8");
                        return null;
                    case Code.Ldc_I4_S:
                    case Code.Ldc_I4:
                    case Code.Ldc_I8:
                    case Code.Ldc_R4:
                    case Code.Ldc_R8:
                        Push(ConstantText(operand));
                        return null;
                    case Code.Ldstr:
                        Push(Quote(operand as string));
                        return null;
                    case Code.Dup:
                        Push(Peek());
                        return null;
                    case Code.Pop:
                        Pop();
                        return null;
                    case Code.Jmp:
                        return "jump to " + MethodText(operand as MethodReference) + ";";
                    case Code.Call:
                    case Code.Callvirt:
                    {
                        MethodReference target = operand as MethodReference;
                        if (target == null)
                        {
                            Push("?");
                            return null;
                        }

                        int argumentCount;
                        try
                        {
                            argumentCount = target.Parameters.Count + (target.HasThis ? 1 : 0);
                        }
                        catch (Exception)
                        {
                            argumentCount = 0;
                        }
                        List<string> arguments = new List<string>();
                        for (int i = 0; i < argumentCount && i < 32; i++)
                        {
                            arguments.Insert(0, Pop());
                        }

                        string call;
                        if (target.HasThis && arguments.Count > 0)
                        {
                            // Instance calls read best as "object.Method(arguments)".
                            string instance = arguments[0];
                            arguments.RemoveAt(0);
                            if (instance.Length > 0 && instance[0] == '&')
                            {
                                // "ldloca" passes the address of a value type; the call itself
                                // is still an ordinary instance call on that value.
                                instance = instance.Substring(1);
                            }

                            string name = SafeText(target.Name, "?");
                            if (name.Length > 0 && name[0] == '.')
                            {
                                // A constructor call on "this" is constructor chaining:
                                // either "base(...)" or "this(...)" in the original source.
                                bool sameType = target.DeclaringType != null && method.DeclaringType != null &&
                                                string.Equals(TypeText(target.DeclaringType),
                                                    TypeText(method.DeclaringType), StringComparison.Ordinal);
                                call = (sameType ? "this" : "base") + "(" + Join(arguments) + ")";
                            }
                            else
                            {
                                call = instance + "." + name + "(" + Join(arguments) + ")";
                            }
                        }
                        else
                        {
                            call = MethodNameText(target) + "(" + Join(arguments) + ")";
                        }

                        if (ReturnsVoid(target))
                        {
                            return call + ";";
                        }
                        Push(call);
                        return null;
                    }
                    case Code.Calli:
                        return "call the function pointer on the stack;";
                    case Code.Ret:
                        if (ReturnsVoid(method))
                        {
                            if (stack.Count > 0)
                            {
                                Pop();
                            }
                            return "return;";
                        }
                        if (stack.Count == 0)
                        {
                            return "return; // the return value is missing";
                        }
                        return "return " + Pop() + ";";
                    case Code.Br:
                    case Code.Br_S:
                        return "goto " + Label(TargetOffset(instruction)) + ";";
                    case Code.Brtrue:
                    case Code.Brtrue_S:
                        return "if (" + Pop() + ") goto " + Label(TargetOffset(instruction)) + ";";
                    case Code.Brfalse:
                    case Code.Brfalse_S:
                        return "if (!" + Wrap(Pop()) + ") goto " + Label(TargetOffset(instruction)) + ";";
                    case Code.Beq:
                    case Code.Beq_S:
                        return CompareJump(instruction, "==");
                    case Code.Bne_Un:
                    case Code.Bne_Un_S:
                        return CompareJump(instruction, "!=");
                    case Code.Bge:
                    case Code.Bge_S:
                    case Code.Bge_Un:
                    case Code.Bge_Un_S:
                        return CompareJump(instruction, ">=");
                    case Code.Bgt:
                    case Code.Bgt_S:
                    case Code.Bgt_Un:
                    case Code.Bgt_Un_S:
                        return CompareJump(instruction, ">");
                    case Code.Ble:
                    case Code.Ble_S:
                    case Code.Ble_Un:
                    case Code.Ble_Un_S:
                        return CompareJump(instruction, "<=");
                    case Code.Blt:
                    case Code.Blt_S:
                    case Code.Blt_Un:
                    case Code.Blt_Un_S:
                        return CompareJump(instruction, "<");
                    case Code.Switch:
                    {
                        Instruction[] targets = operand as Instruction[];
                        return "switch (" + Pop() + ") over " + (targets == null ? 0 : targets.Length) + " case(s);";
                    }
                    case Code.Ldind_I1:
                    case Code.Ldind_U1:
                    case Code.Ldind_I2:
                    case Code.Ldind_U2:
                    case Code.Ldind_I4:
                    case Code.Ldind_U4:
                    case Code.Ldind_I8:
                    case Code.Ldind_I:
                    case Code.Ldind_R4:
                    case Code.Ldind_R8:
                    case Code.Ldind_Ref:
                        Push("*" + Wrap(Pop()));
                        return null;
                    case Code.Stind_Ref:
                    case Code.Stind_I1:
                    case Code.Stind_I2:
                    case Code.Stind_I4:
                    case Code.Stind_I8:
                    case Code.Stind_R4:
                    case Code.Stind_R8:
                    case Code.Stind_I:
                    {
                        string value = Pop();
                        string pointer = Pop();
                        return "*" + Wrap(pointer) + " = " + value + ";";
                    }
                    case Code.Add:
                        return Binary("+");
                    case Code.Sub:
                        return Binary("-");
                    case Code.Mul:
                        return Binary("*");
                    case Code.Div:
                    case Code.Div_Un:
                        return Binary("/");
                    case Code.Rem:
                    case Code.Rem_Un:
                        return Binary("%");
                    case Code.And:
                        return Binary("&");
                    case Code.Or:
                        return Binary("|");
                    case Code.Xor:
                        return Binary("^");
                    case Code.Shl:
                        return Binary("<<");
                    case Code.Shr:
                    case Code.Shr_Un:
                        return Binary(">>");
                    case Code.Neg:
                        Push("-" + Wrap(Pop()));
                        return null;
                    case Code.Not:
                        Push("~" + Wrap(Pop()));
                        return null;
                    case Code.Ceq:
                        Push(CompareExpression("=="));
                        return null;
                    case Code.Cgt:
                    case Code.Cgt_Un:
                        Push(CompareExpression(">"));
                        return null;
                    case Code.Clt:
                    case Code.Clt_Un:
                        Push(CompareExpression("<"));
                        return null;
                    case Code.Throw:
                        return "throw " + Pop() + ";";
                    case Code.Rethrow:
                        return "rethrow;";
                    case Code.Ldfld:
                    {
                        string target = Pop();
                        Push(target + "." + FieldName(operand as FieldReference));
                        return null;
                    }
                    case Code.Ldflda:
                    {
                        string target = Pop();
                        Push("&" + target + "." + FieldName(operand as FieldReference));
                        return null;
                    }
                    case Code.Stfld:
                    {
                        string value = Pop();
                        string target = Pop();
                        return target + "." + FieldName(operand as FieldReference) + " = " + value + ";";
                    }
                    case Code.Ldsfld:
                        Push(FieldText(operand as FieldReference));
                        return null;
                    case Code.Ldsflda:
                        Push("&" + FieldText(operand as FieldReference));
                        return null;
                    case Code.Stsfld:
                        return FieldText(operand as FieldReference) + " = " + Pop() + ";";
                    case Code.Stobj:
                    {
                        string value = Pop();
                        string pointer = Pop();
                        return "*" + Wrap(pointer) + " = " + value + ";";
                    }
                    case Code.Ldobj:
                        Push("*" + Wrap(Pop()));
                        return null;
                    case Code.Cpobj:
                    {
                        string source = Pop();
                        string target = Pop();
                        return "copy " + source + " to " + target + ";";
                    }
                    case Code.Newobj:
                    {
                        MethodReference constructor = operand as MethodReference;
                        if (constructor == null || constructor.DeclaringType == null)
                        {
                            Push("new ?()");
                            return null;
                        }

                        int count;
                        try
                        {
                            count = constructor.Parameters.Count;
                        }
                        catch (Exception)
                        {
                            count = 0;
                        }
                        List<string> arguments = new List<string>();
                        for (int i = 0; i < count && i < 32; i++)
                        {
                            arguments.Insert(0, Pop());
                        }
                        Push("new " + TypeText(constructor.DeclaringType) + "(" + Join(arguments) + ")");
                        return null;
                    }
                    case Code.Castclass:
                        Push("(" + TypeText(operand as TypeReference) + ")" + Wrap(Pop()));
                        return null;
                    case Code.Isinst:
                        Push("(" + Pop() + " as " + TypeText(operand as TypeReference) + ")");
                        return null;
                    case Code.Unbox:
                    case Code.Unbox_Any:
                        Push("(" + TypeText(operand as TypeReference) + ")" + Wrap(Pop()));
                        return null;
                    case Code.Box:
                        Push("(object)" + Wrap(Pop()));
                        return null;
                    case Code.Newarr:
                        Push("new " + TypeText(operand as TypeReference) + "[" + Pop() + "]");
                        return null;
                    case Code.Ldlen:
                        Push(Pop() + ".Length");
                        return null;
                    case Code.Ldelema:
                    {
                        string elementIndex = Pop();
                        string array = Pop();
                        Push("&" + array + "[" + elementIndex + "]");
                        return null;
                    }
                    case Code.Ldelem_I1:
                    case Code.Ldelem_U1:
                    case Code.Ldelem_I2:
                    case Code.Ldelem_U2:
                    case Code.Ldelem_I4:
                    case Code.Ldelem_U4:
                    case Code.Ldelem_I8:
                    case Code.Ldelem_I:
                    case Code.Ldelem_R4:
                    case Code.Ldelem_R8:
                    case Code.Ldelem_Ref:
                    case Code.Ldelem_Any:
                    {
                        string elementIndex = Pop();
                        string array = Pop();
                        Push(array + "[" + elementIndex + "]");
                        return null;
                    }
                    case Code.Stelem_I:
                    case Code.Stelem_I1:
                    case Code.Stelem_I2:
                    case Code.Stelem_I4:
                    case Code.Stelem_I8:
                    case Code.Stelem_R4:
                    case Code.Stelem_R8:
                    case Code.Stelem_Ref:
                    case Code.Stelem_Any:
                    {
                        string value = Pop();
                        string elementIndex = Pop();
                        string array = Pop();
                        return array + "[" + elementIndex + "] = " + value + ";";
                    }
                    case Code.Localloc:
                        Push("stackalloc byte[" + Pop() + "]");
                        return null;
                    case Code.Sizeof:
                        Push("sizeof(" + TypeText(operand as TypeReference) + ")");
                        return null;
                    case Code.Ldtoken:
                        Push("token(" + TokenText(operand) + ")");
                        return null;
                    case Code.Ldftn:
                        Push("&" + MethodText(operand as MethodReference));
                        return null;
                    case Code.Ldvirtftn:
                        Pop();
                        Push("&" + MethodText(operand as MethodReference));
                        return null;
                    case Code.Initobj:
                        return "initialize " + TypeText(operand as TypeReference) + " at " + Pop() + ";";
                    case Code.Leave:
                    case Code.Leave_S:
                        return "goto " + Label(TargetOffset(instruction)) + "; // leave the protected region";
                    case Code.Endfinally:
                        return "// end of the finally block";
                    case Code.Endfilter:
                        return "// end of the exception filter";
                    case Code.Arglist:
                        Push("__arglist");
                        return null;
                    case Code.Ckfinite:
                        Push("checked(" + Pop() + ")");
                        return null;
                    case Code.Mkrefany:
                    {
                        Pop();
                        Push("typedref(" + Pop() + ")");
                        return null;
                    }
                    case Code.Refanyval:
                    case Code.Refanytype:
                        Push("?typedref");
                        return null;
                    case Code.Cpblk:
                        Pop();
                        Pop();
                        Pop();
                        return "copy a block of memory;";
                    case Code.Initblk:
                        Pop();
                        Pop();
                        Pop();
                        return "initialize a block of memory;";
                    case Code.Unaligned:
                    case Code.Volatile:
                    case Code.Tail:
                    case Code.Constrained:
                    case Code.Readonly:
                    case Code.No:
                        return null;
                    default:
                        return null;
                }
            }

            private string Binary(string operatorText)
            {
                string right = Pop();
                string left = Pop();
                Push("(" + left + " " + operatorText + " " + right + ")");
                return null;
            }

            private string CompareJump(Instruction instruction, string operatorText)
            {
                string right = Pop();
                string left = Pop();
                return "if (" + left + " " + operatorText + " " + right + ") goto " +
                       Label(TargetOffset(instruction)) + ";";
            }

            private string CompareExpression(string operatorText)
            {
                string right = Pop();
                string left = Pop();
                return "(" + left + " " + operatorText + " " + right + ")";
            }

            /// <summary>The condition under which the following block runs (the branch is NOT taken).</summary>
            private string InvertBranchCondition(Instruction instruction)
            {
                if (instruction == null)
                {
                    return null;
                }

                Code code = instruction.OpCode.Code;
                switch (code)
                {
                    case Code.Brtrue:
                    case Code.Brtrue_S:
                        return "!" + Wrap(Pop());
                    case Code.Brfalse:
                    case Code.Brfalse_S:
                        return Pop();
                    case Code.Beq:
                    case Code.Beq_S:
                        return CompareCondition("!=");
                    case Code.Bne_Un:
                    case Code.Bne_Un_S:
                        return CompareCondition("==");
                    case Code.Bge:
                    case Code.Bge_S:
                    case Code.Bge_Un:
                    case Code.Bge_Un_S:
                        return CompareCondition("<");
                    case Code.Bgt:
                    case Code.Bgt_S:
                    case Code.Bgt_Un:
                    case Code.Bgt_Un_S:
                        return CompareCondition("<=");
                    case Code.Ble:
                    case Code.Ble_S:
                    case Code.Ble_Un:
                    case Code.Ble_Un_S:
                        return CompareCondition(">");
                    case Code.Blt:
                    case Code.Blt_S:
                    case Code.Blt_Un:
                    case Code.Blt_Un_S:
                        return CompareCondition(">=");
                    default:
                        return null;
                }
            }

            private string CompareCondition(string operatorText)
            {
                string right = Pop();
                string left = Pop();
                return left + " " + operatorText + " " + right;
            }

            private Instruction InstructionAt(int index)
            {
                if (index < 0 || index >= instructions.Count)
                {
                    return null;
                }
                return instructions[index];
            }

            private static string Join(List<string> values)
            {
                StringBuilder text = new StringBuilder();
                for (int i = 0; i < values.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(values[i]);
                }
                return text.ToString();
            }

            /// <summary>Wraps an expression that is not a single identifier or literal.</summary>
            private static string Wrap(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return "?";
                }
                if (IsSimpleExpression(value))
                {
                    return value;
                }
                return "(" + value + ")";
            }

            private static bool IsSimpleExpression(string value)
            {
                if (value.Length == 0)
                {
                    return false;
                }
                if (value[0] == '"' || (value[0] >= '0' && value[0] <= '9') || value[0] == '-')
                {
                    for (int i = 0; i < value.Length; i++)
                    {
                        char c = value[i];
                        if (c == ' ' || c == '(' || c == ')')
                        {
                            return false;
                        }
                    }
                    return true;
                }
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    bool simple = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                                  (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '&' ||
                                  c == '"' || c == ':';
                    if (!simple)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        // ------------------------------------------------------------------
        // Assembly lookup
        // ------------------------------------------------------------------

        private static TypeDefinition FindType(AssemblyDefinition assembly, string typeName)
        {
            string dotted = typeName.Replace('/', '.');
            foreach (ModuleDefinition module in assembly.Modules)
            {
                TypeDefinition found = FindType(module.Types, typeName, dotted);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        private static TypeDefinition FindType(IEnumerable<TypeDefinition> types, string typeName, string dotted)
        {
            foreach (TypeDefinition type in types)
            {
                if (string.Equals(type.FullName, typeName, StringComparison.Ordinal) ||
                    string.Equals(type.FullName, dotted, StringComparison.Ordinal) ||
                    string.Equals(type.Name, typeName, StringComparison.Ordinal))
                {
                    return type;
                }

                TypeDefinition nested = FindType(type.NestedTypes, typeName, dotted);
                if (nested != null)
                {
                    return nested;
                }
            }
            return null;
        }

        private static MethodDefinition FindMethod(TypeDefinition type, string methodName)
        {
            if (type.Methods.Count == 0)
            {
                return null;
            }

            if (string.IsNullOrEmpty(methodName))
            {
                MethodDefinition fallback = null;
                foreach (MethodDefinition method in type.Methods)
                {
                    if (fallback == null)
                    {
                        fallback = method;
                    }
                    if (!HasBody(method) || (!string.IsNullOrEmpty(method.Name) && method.Name[0] == '<'))
                    {
                        continue;
                    }
                    return method;
                }
                return fallback;
            }

            foreach (MethodDefinition method in type.Methods)
            {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                {
                    return method;
                }
            }
            foreach (MethodDefinition method in type.Methods)
            {
                if (string.Equals(method.Name, methodName, StringComparison.OrdinalIgnoreCase))
                {
                    return method;
                }
            }
            return null;
        }
    }
}
