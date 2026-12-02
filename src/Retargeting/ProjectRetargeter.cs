using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Common;
using Oxide.Patcher.Fields;
using Oxide.Patcher.Hooks;
using Oxide.Patcher.Modifiers;
using Oxide.Patcher.Patching;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Oxide.Patcher.Retargeting
{
    internal sealed class ProjectRetargeter
    {
        private static readonly Regex ShortLocalOpCode = new Regex(@"^(ld|st)loc_([0-3])$", RegexOptions.Compiled);

        private static readonly Regex LocalArgument = new Regex(@"(?<=^|[\s,>=])([lLvV])(\d+)(?=$|[\s,.=])", RegexOptions.Compiled);

        private readonly Project _source;
        private readonly Project _target;
        private readonly Patching.Patcher _sourcePatcher;
        private readonly Patching.Patcher _targetPatcher;
        private readonly TypeLocator _targetTypes;
        private readonly Dictionary<MethodDefinition, string> _originalHashes = new Dictionary<MethodDefinition, string>();

        public List<string> Report { get; } = new List<string>();

        public ProjectRetargeter(Project source, Project target)
        {
            _source = source;
            _target = target;
            _sourcePatcher = new Patching.Patcher(source, true);
            _targetPatcher = new Patching.Patcher(target, true);
            _targetTypes = new TypeLocator(target.TargetDirectory);
        }

        public void Retarget()
        {
            for (int i = 0; i < _target.Manifests.Count; i++)
            {
                RetargetManifest(_source.Manifests[i], _target.Manifests[i]);
            }
        }

        private void RetargetManifest(Manifest source, Manifest target)
        {
            RetargetFields(target.Fields);
            RetargetModifyOperands(target.Hooks.OfType<Modify>());

            Program.PatchProject = _source;
            AssemblyDefinition sourceAssembly = _sourcePatcher.PatchSingleAssembly(source.AssemblyName);
            Program.PatchProject = _target;
            AssemblyDefinition targetAssembly = _targetPatcher.PatchSingleAssembly(target.AssemblyName);
            if (sourceAssembly == null || targetAssembly == null)
            {
                Flag(target.Hooks, $"{target.AssemblyName} is missing");
                return;
            }

            HashSet<Hook> baseHooks = new HashSet<Hook>(source.Hooks.Where(hook => hook.BaseHook != null).Select(hook => hook.BaseHook));
            for (int i = 0; i < source.Hooks.Count; i++)
            {
                if (!baseHooks.Contains(source.Hooks[i]))
                {
                    RetargetChain(Chain(source.Hooks[i]), Chain(target.Hooks[i]), sourceAssembly, targetAssembly);
                }
            }

            foreach (Modifier modifier in target.Modifiers)
            {
                RetargetModifier(modifier, targetAssembly);
            }
        }

        private void RetargetChain(List<Hook> sourceChain, List<Hook> targetChain, AssemblyDefinition sourceAssembly, AssemblyDefinition targetAssembly)
        {
            Hook leaf = targetChain[targetChain.Count - 1];
            MethodDefinition sourceMethod = FindMethod(sourceAssembly, sourceChain[0].TypeName, sourceChain[0].Signature);
            if (sourceMethod == null)
            {
                Flag(targetChain, "Retarget: method missing in the source assembly");
                return;
            }

            MethodDefinition targetMethod = FindTargetMethod(targetAssembly, sourceMethod, sourceChain[0]);
            if (targetMethod == null)
            {
                Flag(targetChain, "Retarget: method missing in the target assembly");
                return;
            }

            string hash = OriginalHash(targetMethod);
            foreach (Hook hook in targetChain)
            {
                hook.TypeName = targetMethod.DeclaringType.FullName;
                hook.Signature = Utility.GetMethodSignature(targetMethod);
                hook.MSILHash = hash;
            }

            ILWeaver sourceWeaver = new ILWeaver(sourceMethod.Body, sourceMethod.Module);
            ILWeaver targetWeaver = new ILWeaver(targetMethod.Body, targetMethod.Module);
            bool targetFailed = false;
            bool targetPatched = false;
            for (int i = 0; i < sourceChain.Count; i++)
            {
                Hook sourceHook = sourceChain[i];
                Hook targetHook = targetChain[i];
                string failure = targetFailed ? null : MapOnto(sourceHook, targetHook, sourceWeaver, targetWeaver);

                Program.PatchProject = _source;
                if (!TryApply(sourceHook, sourceMethod, sourceWeaver, _sourcePatcher))
                {
                    Flag(targetChain.Skip(i), "Retarget: hook doesn't apply to the source assembly");
                    Report.Add($"FLAGGED {targetHook.Name} ({leaf.TypeName}::{leaf.Signature.Name}): doesn't apply to the source assembly");
                    return;
                }

                if (targetFailed)
                {
                    continue;
                }

                if (failure != null)
                {
                    targetFailed = true;
                    Flag(targetChain.Skip(i), $"Retarget: {failure}");
                    Report.Add($"FLAGGED {targetHook.Name} ({leaf.TypeName}::{leaf.Signature.Name}): {failure}");
                    continue;
                }

                Program.PatchProject = _target;
                if (!TryApply(targetHook, targetMethod, targetWeaver, _targetPatcher))
                {
                    targetFailed = true;
                    targetPatched = false;
                    Flag(targetChain.Skip(i), "Retarget: hook doesn't apply to the target assembly");
                    Report.Add($"FLAGGED {targetHook.Name} ({leaf.TypeName}::{leaf.Signature.Name}): doesn't apply to the target assembly");
                    continue;
                }

                targetPatched = true;
            }

            sourceWeaver.Apply(sourceMethod.Body);
            if (targetPatched)
            {
                targetWeaver.Apply(targetMethod.Body);
            }
        }

        private bool TryApply(Hook hook, MethodDefinition method, ILWeaver weaver, Patching.Patcher patcher)
        {
            try
            {
                return hook.ApplyPatch(method, weaver, patcher);
            }
            catch (Exception exception)
            {
                Report.Add($"{hook.Name} threw on {patcher.PatchProject.TargetDirectory}: {exception.GetType().Name}: {exception.Message}");
                return false;
            }
        }

        private string MapOnto(Hook source, Hook target, ILWeaver sourceWeaver, ILWeaver targetWeaver)
        {
            IlAlignment alignment = IlAlignment.Between(sourceWeaver.Instructions, targetWeaver.Instructions);
            return alignment.Complete ? MapHook(source, target, alignment, sourceWeaver, targetWeaver) : "method changed too much to align";
        }

        private string MapHook(Hook source, Hook target, IlAlignment alignment, ILWeaver sourceWeaver, ILWeaver targetWeaver)
        {
            switch (target)
            {
                case InitOxide initOxide:
                {
                    int? index = alignment.MapInsertionPoint(((InitOxide)source).InjectionIndex);
                    if (index == null)
                    {
                        return "injection point changed";
                    }

                    initOxide.InjectionIndex = index.Value;
                    return null;
                }

                case Simple simple:
                {
                    int? index = alignment.MapInsertionPoint(((Simple)source).InjectionIndex);
                    if (index == null)
                    {
                        return "injection point changed";
                    }

                    simple.InjectionIndex = index.Value;
                    if (simple.ArgumentBehavior != ArgumentBehavior.UseArgumentString || string.IsNullOrEmpty(simple.ArgumentString))
                    {
                        return null;
                    }

                    LocalMap locals = new LocalMap(alignment, sourceWeaver, targetWeaver);
                    string failure = null;
                    simple.ArgumentString = LocalArgument.Replace(((Simple)source).ArgumentString, match =>
                    {
                        int? mapped = locals.Map(int.Parse(match.Groups[2].Value));
                        if (mapped == null)
                        {
                            failure = $"local {match.Value} changed";
                            return match.Value;
                        }

                        return match.Groups[1].Value + mapped.Value;
                    });

                    return failure;
                }

                case Modify modify:
                    return MapModify((Modify)source, modify, alignment, sourceWeaver, targetWeaver);

                default:
                    return $"unsupported hook type {target.GetType().Name}";
            }
        }

        private static string MapModify(Modify source, Modify target, IlAlignment alignment, ILWeaver sourceWeaver, ILWeaver targetWeaver)
        {
            int? index;
            if (source.RemoveCount > 0)
            {
                if (!alignment.MapsContiguously(source.InjectionIndex, source.RemoveCount, out int removeStart))
                {
                    return "removed instructions changed";
                }

                index = removeStart;
            }
            else
            {
                index = alignment.MapInsertionPoint(source.InjectionIndex);
            }

            if (index == null)
            {
                return "injection point changed";
            }

            target.InjectionIndex = index.Value;
            LocalMap locals = new LocalMap(alignment, sourceWeaver, targetWeaver);
            for (int i = 0; i < source.Instructions.Count; i++)
            {
                Modify.InstructionData sourceInstruction = source.Instructions[i];
                Modify.InstructionData targetInstruction = target.Instructions[i];
                switch (sourceInstruction.OpType)
                {
                    case Modify.OpType.None when ShortLocalOpCode.IsMatch(sourceInstruction.OpCode):
                    {
                        if (!RetargetShortLocal(sourceInstruction.OpCode, targetInstruction, locals))
                        {
                            return $"local {sourceInstruction.OpCode} changed";
                        }

                        break;
                    }

                    case Modify.OpType.Instruction when !sourceInstruction.ReferencesNewInstruction:
                    {
                        int? mapped = alignment.MapInstruction(Convert.ToInt32(sourceInstruction.Operand));
                        if (mapped == null)
                        {
                            return $"referenced instruction {sourceInstruction.Operand} changed";
                        }

                        targetInstruction.Operand = mapped.Value;
                        break;
                    }

                    case Modify.OpType.Variable:
                    case Modify.OpType.VariableIndex:
                    {
                        int? mapped = locals.Map(Convert.ToInt32(sourceInstruction.Operand));
                        if (mapped == null)
                        {
                            return $"local {sourceInstruction.Operand} changed";
                        }

                        targetInstruction.Operand = mapped.Value;
                        break;
                    }
                }
            }

            return null;
        }

        private static bool RetargetShortLocal(string sourceOpCode, Modify.InstructionData target, LocalMap locals)
        {
            Match shortLocal = ShortLocalOpCode.Match(sourceOpCode);
            string direction = shortLocal.Groups[1].Value;
            int? mapped = locals.Map(int.Parse(shortLocal.Groups[2].Value));
            if (mapped == null)
            {
                return false;
            }

            if (mapped.Value <= 3)
            {
                target.OpCode = $"{direction}loc_{mapped.Value}";
                return true;
            }

            target.OpCode = direction + "loc_s";
            target.OpType = Modify.OpType.Variable;
            target.Operand = mapped.Value;
            return true;
        }

        private MethodDefinition FindTargetMethod(AssemblyDefinition targetAssembly, MethodDefinition sourceMethod, Hook hook)
        {
            TypeDefinition targetType = FindType(targetAssembly, hook.TypeName) ?? FindRenamedStateMachine(targetAssembly, sourceMethod.DeclaringType);
            if (targetType == null)
            {
                return null;
            }

            MethodDefinition exact = targetType.Methods.FirstOrDefault(method => Utility.GetMethodSignature(method).Equals(hook.Signature));
            if (exact != null)
            {
                return exact;
            }

            List<MethodDefinition> sameShape = targetType.Methods.Where(method => SameShape(method, sourceMethod)).ToList();
            if (sameShape.Count == 1)
            {
                Report.Add($"{hook.TypeName}::{hook.Signature.Name} matched by shape as {Describe(sameShape[0])}");
                return sameShape[0];
            }

            List<MethodDefinition> extended = targetType.Methods.Where(method => ExtendsParameters(method, sourceMethod)
                && !sourceMethod.DeclaringType.Methods.Any(other => SameShape(method, other))).ToList();
            if (extended.Count == 1)
            {
                Report.Add($"{hook.TypeName}::{hook.Signature.Name} gained parameters: {Describe(extended[0])}");
                return extended[0];
            }

            return null;
        }

        private TypeDefinition FindRenamedStateMachine(AssemblyDefinition targetAssembly, TypeDefinition sourceType)
        {
            int marker = sourceType.Name.IndexOf(">d__", StringComparison.Ordinal);
            if (sourceType.DeclaringType == null || marker < 0)
            {
                return null;
            }

            TypeDefinition targetParent = FindType(targetAssembly, sourceType.DeclaringType.FullName);
            string prefix = sourceType.Name.Substring(0, marker + 4);
            List<TypeDefinition> candidates = targetParent?.NestedTypes.Where(type => type.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (candidates == null || candidates.Count != 1)
            {
                return null;
            }

            Report.Add($"{sourceType.FullName} renamed to {candidates[0].FullName}");
            return candidates[0];
        }

        private void RetargetModifier(Modifier modifier, AssemblyDefinition targetAssembly)
        {
            TypeDefinition type = FindType(targetAssembly, modifier.TypeName);
            IMemberDefinition member = type == null ? null : FindModifierTarget(type, modifier);
            if (member == null)
            {
                modifier.Flagged = true;
                modifier.FlagReason = "Retarget: member missing in the target assembly";
                Report.Add($"FLAGGED modifier {modifier.TypeName}::{modifier.Name}: missing in the target assembly");
                return;
            }

            modifier.Signature = Utility.GetModifierSignature((MemberReference)member);
        }

        private static IMemberDefinition FindModifierTarget(TypeDefinition type, Modifier modifier)
        {
            switch (modifier.Type)
            {
                case ModifierType.Field:
                    return type.Fields.FirstOrDefault(field => field.Name == modifier.Signature.Name);
                case ModifierType.Property:
                    return type.Properties.FirstOrDefault(property => property.Name == modifier.Signature.Name);
                case ModifierType.Method:
                {
                    MethodDefinition exact = type.Methods.FirstOrDefault(method => Utility.GetModifierSignature(method).Equals(modifier.Signature));
                    if (exact != null)
                    {
                        return exact;
                    }

                    List<MethodDefinition> sameShape = type.Methods.Where(method => method.Name == modifier.Signature.Name
                        && method.Parameters.Select(p => IlAlignment.NormalizeTypeName(p.ParameterType.FullName))
                            .SequenceEqual(modifier.Signature.Parameters.Select(IlAlignment.NormalizeTypeName))).ToList();
                    return sameShape.Count == 1 ? sameShape[0] : null;
                }
                default:
                    return type;
            }
        }

        private void RetargetFields(IEnumerable<Field> fields)
        {
            foreach (Field field in fields)
            {
                field.FieldType = _targetTypes.RetargetTypeReferences(field.FieldType, change => Report.Add($"field {field.Name}: {change}"));
            }
        }

        private void RetargetModifyOperands(IEnumerable<Modify> hooks)
        {
            foreach (Modify hook in hooks)
            {
                foreach (Modify.InstructionData instruction in hook.Instructions)
                {
                    if (instruction.OpType == Modify.OpType.Method || instruction.OpType == Modify.OpType.Type || instruction.OpType == Modify.OpType.Field)
                    {
                        instruction.Operand = _targetTypes.RetargetTypeReferences(Convert.ToString(instruction.Operand), change => Report.Add($"{hook.Name}: {change}"));
                    }
                }
            }
        }

        private string OriginalHash(MethodDefinition method)
        {
            if (!_originalHashes.TryGetValue(method, out string hash))
            {
                hash = new ILWeaver(method.Body).Hash;
                _originalHashes[method] = hash;
            }

            return hash;
        }

        private static MethodDefinition FindMethod(AssemblyDefinition assembly, string typeName, MethodSignature signature)
        {
            return FindType(assembly, typeName)?.Methods.FirstOrDefault(method => Utility.GetMethodSignature(method).Equals(signature));
        }

        private static TypeDefinition FindType(AssemblyDefinition assembly, string typeName)
        {
            return assembly.Modules.SelectMany(module => module.GetTypes()).FirstOrDefault(type => type.FullName == typeName);
        }

        private static bool SameShape(MethodDefinition candidate, MethodDefinition source)
        {
            return candidate.Name == source.Name
                   && candidate.Parameters.Count == source.Parameters.Count
                   && ExtendsParameters(candidate, source);
        }

        private static bool ExtendsParameters(MethodDefinition candidate, MethodDefinition source)
        {
            return candidate.Name == source.Name
                   && candidate.Parameters.Count >= source.Parameters.Count
                   && source.Parameters.Select((parameter, i) => IlAlignment.NormalizeTypeName(parameter.ParameterType.FullName)
                       == IlAlignment.NormalizeTypeName(candidate.Parameters[i].ParameterType.FullName)).All(same => same);
        }

        private static string Describe(MethodDefinition method)
        {
            return $"{method.Name}({string.Join(", ", method.Parameters.Select(p => p.ParameterType.Name))})";
        }

        private static List<Hook> Chain(Hook leaf)
        {
            List<Hook> chain = new List<Hook>();
            for (Hook hook = leaf; hook != null; hook = hook.BaseHook)
            {
                chain.Insert(0, hook);
            }

            return chain;
        }

        private static void Flag(IEnumerable<Hook> hooks, string reason)
        {
            foreach (Hook hook in hooks)
            {
                hook.Flagged = true;
                hook.FlagReason = reason;
            }
        }
    }
}
