using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Oxide.Patcher.Patching
{
    internal static class ProtectedReturns
    {
        public static void LeaveInsteadOfReturn(IEnumerable<AssemblyDefinition> assemblies, Action<string> log)
        {
            foreach (MethodDefinition method in assemblies.SelectMany(assembly => assembly.MainModule.GetTypes()).SelectMany(type => type.Methods))
            {
                if (!method.HasBody || !method.Body.HasExceptionHandlers)
                {
                    continue;
                }

                List<Instruction> protectedReturns = method.Body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Ret && IsProtected(method.Body, instruction)).ToList();
                if (protectedReturns.Count == 0)
                {
                    continue;
                }

                if (protectedReturns.Any(instruction => IsInFinallyOrFault(method.Body, instruction)))
                {
                    log($"Left returns in {method.DeclaringType.FullName}::{method.Name} as one is inside a finally or fault block");
                    continue;
                }

                RewriteAsLeave(method, protectedReturns);
                UseLongBranches(method.Body);
                log($"Replaced {protectedReturns.Count} returns inside protected blocks of {method.DeclaringType.FullName}::{method.Name}");
            }
        }

        private static void RewriteAsLeave(MethodDefinition method, List<Instruction> protectedReturns)
        {
            ILProcessor processor = method.Body.GetILProcessor();
            Instruction exit = Instruction.Create(OpCodes.Ret);
            if (method.ReturnType.MetadataType == MetadataType.Void)
            {
                processor.Append(exit);
                foreach (Instruction instruction in protectedReturns)
                {
                    instruction.OpCode = OpCodes.Leave;
                    instruction.Operand = exit;
                }

                return;
            }

            VariableDefinition returnValue = new VariableDefinition(method.ReturnType);
            method.Body.Variables.Add(returnValue);
            Instruction loadReturnValue = Instruction.Create(OpCodes.Ldloc, returnValue);
            processor.Append(loadReturnValue);
            processor.Append(exit);
            foreach (Instruction instruction in protectedReturns)
            {
                instruction.OpCode = OpCodes.Stloc;
                instruction.Operand = returnValue;
                processor.InsertAfter(instruction, Instruction.Create(OpCodes.Leave, loadReturnValue));
            }
        }

        private static void UseLongBranches(MethodBody body)
        {
            foreach (Instruction instruction in body.Instructions)
            {
                instruction.OpCode = ILWeaver.LongSubstituteOf(instruction.OpCode);
            }
        }

        private static bool IsProtected(MethodBody body, Instruction instruction)
        {
            return body.ExceptionHandlers.Any(handler => Contains(body, handler.TryStart, handler.TryEnd, instruction)
                                                         || Contains(body, handler.HandlerStart, handler.HandlerEnd, instruction));
        }

        private static bool IsInFinallyOrFault(MethodBody body, Instruction instruction)
        {
            return body.ExceptionHandlers.Any(handler => (handler.HandlerType == ExceptionHandlerType.Finally || handler.HandlerType == ExceptionHandlerType.Fault)
                                                         && Contains(body, handler.HandlerStart, handler.HandlerEnd, instruction));
        }

        private static bool Contains(MethodBody body, Instruction start, Instruction end, Instruction instruction)
        {
            int index = body.Instructions.IndexOf(instruction);
            int endIndex = end == null ? body.Instructions.Count : body.Instructions.IndexOf(end);
            return index >= body.Instructions.IndexOf(start) && index < endIndex;
        }
    }
}
