using Mono.Cecil.Cil;
using Oxide.Patcher.Patching;
using System.Collections.Generic;
using System.Linq;

namespace Oxide.Patcher.Retargeting
{
    internal sealed class LocalMap
    {
        private readonly ILWeaver _source;
        private readonly ILWeaver _target;
        private readonly Dictionary<int, int> _mapping;

        public LocalMap(IlAlignment alignment, ILWeaver source, ILWeaver target)
        {
            _source = source;
            _target = target;

            Dictionary<int, Dictionary<int, int>> votes = new Dictionary<int, Dictionary<int, int>>();
            foreach (KeyValuePair<Instruction, Instruction> pair in alignment.AlignedPairs())
            {
                int? sourceLocal = LocalIndex(pair.Key, source);
                int? targetLocal = LocalIndex(pair.Value, target);
                if (sourceLocal == null || targetLocal == null)
                {
                    continue;
                }

                if (!votes.TryGetValue(sourceLocal.Value, out Dictionary<int, int> candidates))
                {
                    candidates = new Dictionary<int, int>();
                    votes[sourceLocal.Value] = candidates;
                }

                candidates.TryGetValue(targetLocal.Value, out int count);
                candidates[targetLocal.Value] = count + 1;
            }

            _mapping = votes.ToDictionary(vote => vote.Key, vote => vote.Value.OrderByDescending(candidate => candidate.Value).First().Key);
        }

        public int? Map(int sourceIndex)
        {
            if (_mapping.TryGetValue(sourceIndex, out int mapped))
            {
                return mapped;
            }

            if (sourceIndex >= _source.Variables.Count)
            {
                return _target.Variables.Count + sourceIndex - _source.Variables.Count;
            }

            bool sameSlot = sourceIndex < _target.Variables.Count
                            && IlAlignment.NormalizeTypeName(_source.Variables[sourceIndex].VariableType.FullName)
                            == IlAlignment.NormalizeTypeName(_target.Variables[sourceIndex].VariableType.FullName);
            return sameSlot ? sourceIndex : (int?)null;
        }

        private static int? LocalIndex(Instruction instruction, ILWeaver weaver)
        {
            switch (instruction.OpCode.Code)
            {
                case Code.Ldloc_0: case Code.Stloc_0: return 0;
                case Code.Ldloc_1: case Code.Stloc_1: return 1;
                case Code.Ldloc_2: case Code.Stloc_2: return 2;
                case Code.Ldloc_3: case Code.Stloc_3: return 3;
            }

            if (!(instruction.Operand is VariableDefinition variable))
            {
                return null;
            }

            int index = weaver.Variables.IndexOf(variable);
            return index >= 0 ? index : variable.Index;
        }
    }
}
