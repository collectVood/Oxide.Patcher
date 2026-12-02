using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Oxide.Patcher.Retargeting
{
    internal sealed class IlAlignment
    {
        private const long MaxAlignmentCells = 25_000_000;

        private static readonly Regex NamespacePrefix = new Regex(@"\b(?:[A-Za-z_]\w*\.)+", RegexOptions.Compiled);

        private readonly IList<Instruction> _source;
        private readonly IList<Instruction> _target;
        private readonly int[] _sourceToTarget;

        public bool Complete { get; }

        private IlAlignment(IList<Instruction> source, IList<Instruction> target, int[] sourceToTarget, bool complete)
        {
            _source = source;
            _target = target;
            _sourceToTarget = sourceToTarget;
            Complete = complete;
        }

        public static IlAlignment Between(IList<Instruction> source, IList<Instruction> target)
        {
            string[] sourceTokens = source.Select(Token).ToArray();
            string[] targetTokens = target.Select(Token).ToArray();
            int[] sourceToTarget = Enumerable.Repeat(-1, sourceTokens.Length).ToArray();

            int prefix = 0;
            while (prefix < sourceTokens.Length && prefix < targetTokens.Length && sourceTokens[prefix] == targetTokens[prefix])
            {
                sourceToTarget[prefix] = prefix;
                prefix++;
            }

            int suffix = 0;
            while (suffix < sourceTokens.Length - prefix && suffix < targetTokens.Length - prefix
                   && sourceTokens[sourceTokens.Length - 1 - suffix] == targetTokens[targetTokens.Length - 1 - suffix])
            {
                sourceToTarget[sourceTokens.Length - 1 - suffix] = targetTokens.Length - 1 - suffix;
                suffix++;
            }

            bool complete = AlignMiddle(sourceTokens, targetTokens, prefix, sourceTokens.Length - suffix, prefix, targetTokens.Length - suffix, sourceToTarget);
            return new IlAlignment(source, target, sourceToTarget, complete);
        }

        public int? MapInstruction(int sourceIndex)
        {
            int mapped = _sourceToTarget[sourceIndex];
            return mapped < 0 ? (int?)null : mapped;
        }

        public int? MapInsertionPoint(int sourceIndex)
        {
            if (sourceIndex == 0)
            {
                return 0;
            }

            if (sourceIndex == _source.Count)
            {
                return _sourceToTarget[sourceIndex - 1] == _target.Count - 1 ? _target.Count : (int?)null;
            }

            int before = _sourceToTarget[sourceIndex - 1];
            int at = _sourceToTarget[sourceIndex];
            if (before < 0 || at < 0 || at <= before)
            {
                return null;
            }

            return at - before == 1 || IsStackNeutral(before + 1, at) ? at : (int?)null;
        }

        public bool MapsContiguously(int sourceIndex, int count, out int targetIndex)
        {
            targetIndex = -1;
            if (count == 0)
            {
                return true;
            }

            int first = _sourceToTarget[sourceIndex];
            for (int i = 0; i < count; i++)
            {
                if (sourceIndex + i >= _sourceToTarget.Length || _sourceToTarget[sourceIndex + i] != first + i || first < 0)
                {
                    return false;
                }
            }

            targetIndex = first;
            return true;
        }

        public IEnumerable<KeyValuePair<Instruction, Instruction>> AlignedPairs()
        {
            for (int i = 0; i < _sourceToTarget.Length; i++)
            {
                if (_sourceToTarget[i] >= 0)
                {
                    yield return new KeyValuePair<Instruction, Instruction>(_source[i], _target[_sourceToTarget[i]]);
                }
            }
        }

        public static string NormalizeTypeName(string typeName) => NamespacePrefix.Replace(typeName, string.Empty);

        private bool IsStackNeutral(int start, int end)
        {
            int depth = 0;
            for (int i = start; i < end; i++)
            {
                Instruction instruction = _target[i];
                if (instruction.OpCode.FlowControl == FlowControl.Branch || instruction.OpCode.FlowControl == FlowControl.Cond_Branch
                    || instruction.OpCode.FlowControl == FlowControl.Return || instruction.OpCode.FlowControl == FlowControl.Throw)
                {
                    return false;
                }

                depth -= Pops(instruction);
                if (depth < 0)
                {
                    return false;
                }

                depth += Pushes(instruction);
            }

            return depth == 0;
        }

        private static int Pops(Instruction instruction)
        {
            switch (instruction.OpCode.StackBehaviourPop)
            {
                case StackBehaviour.Pop0: return 0;
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref: return 1;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi: return 2;
                case StackBehaviour.Popi_popi_popi:
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref: return 3;
                case StackBehaviour.Varpop:
                    return instruction.Operand is MethodReference method
                        ? method.Parameters.Count + (method.HasThis && instruction.OpCode.Code != Code.Newobj ? 1 : 0)
                        : int.MaxValue / 2;
                default: return int.MaxValue / 2;
            }
        }

        private static int Pushes(Instruction instruction)
        {
            switch (instruction.OpCode.StackBehaviourPush)
            {
                case StackBehaviour.Push0: return 0;
                case StackBehaviour.Push1_push1: return 2;
                case StackBehaviour.Varpush:
                    return instruction.Operand is MethodReference method && method.ReturnType.MetadataType == MetadataType.Void && instruction.OpCode.Code != Code.Newobj ? 0 : 1;
                default: return 1;
            }
        }

        private static bool AlignMiddle(string[] source, string[] target, int sourceStart, int sourceEnd, int targetStart, int targetEnd, int[] sourceToTarget)
        {
            int n = sourceEnd - sourceStart;
            int m = targetEnd - targetStart;
            if (n == 0 || m == 0)
            {
                return true;
            }

            if ((long)(n + 1) * (m + 1) > MaxAlignmentCells)
            {
                return false;
            }

            int[,] lengths = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    lengths[i, j] = source[sourceStart + i] == target[targetStart + j]
                        ? lengths[i + 1, j + 1] + 1
                        : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
                }
            }

            int a = 0;
            int b = 0;
            while (a < n && b < m)
            {
                if (source[sourceStart + a] == target[targetStart + b])
                {
                    sourceToTarget[sourceStart + a] = targetStart + b;
                    a++;
                    b++;
                }
                else if (lengths[a + 1, b] >= lengths[a, b + 1])
                {
                    a++;
                }
                else
                {
                    b++;
                }
            }

            return true;
        }

        private static string Token(Instruction instruction)
        {
            Code code = instruction.OpCode.Code;
            switch (code)
            {
                case Code.Ldloc_0: case Code.Ldloc_1: case Code.Ldloc_2: case Code.Ldloc_3: case Code.Ldloc_S: case Code.Ldloc:
                    return "ldloc";
                case Code.Stloc_0: case Code.Stloc_1: case Code.Stloc_2: case Code.Stloc_3: case Code.Stloc_S: case Code.Stloc:
                    return "stloc";
                case Code.Ldloca_S: case Code.Ldloca:
                    return "ldloca";
                case Code.Ldarg_0: return "Ldarg 0";
                case Code.Ldarg_1: return "Ldarg 1";
                case Code.Ldarg_2: return "Ldarg 2";
                case Code.Ldarg_3: return "Ldarg 3";
                case Code.Ldc_I4_M1: return "ldc.i4 -1";
                case Code.Ldc_I4_0: return "ldc.i4 0";
                case Code.Ldc_I4_1: return "ldc.i4 1";
                case Code.Ldc_I4_2: return "ldc.i4 2";
                case Code.Ldc_I4_3: return "ldc.i4 3";
                case Code.Ldc_I4_4: return "ldc.i4 4";
                case Code.Ldc_I4_5: return "ldc.i4 5";
                case Code.Ldc_I4_6: return "ldc.i4 6";
                case Code.Ldc_I4_7: return "ldc.i4 7";
                case Code.Ldc_I4_8: return "ldc.i4 8";
                case Code.Ldc_I4_S: case Code.Ldc_I4:
                    return "ldc.i4 " + Convert.ToString(instruction.Operand, CultureInfo.InvariantCulture);
            }

            string opcode = code.ToString();
            if (opcode.EndsWith("_S"))
            {
                opcode = opcode.Substring(0, opcode.Length - 2);
            }

            return opcode + " " + OperandToken(instruction.Operand);
        }

        private static string OperandToken(object operand)
        {
            switch (operand)
            {
                case null:
                case Instruction _:
                case Instruction[] _:
                case VariableDefinition _:
                    return string.Empty;
                case ParameterDefinition parameter:
                    return parameter.Sequence.ToString(CultureInfo.InvariantCulture);
                case MethodReference method:
                    return NormalizeTypeName(method.DeclaringType.Name) + "::" + method.Name + "/" + method.Parameters.Count;
                case FieldReference field:
                    return NormalizeTypeName(field.DeclaringType.Name) + "::" + field.Name;
                case TypeReference type:
                    return NormalizeTypeName(type.Name);
                default:
                    return Convert.ToString(operand, CultureInfo.InvariantCulture);
            }
        }
    }
}
