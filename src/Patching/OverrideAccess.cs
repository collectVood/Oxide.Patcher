using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Oxide.Patcher.Patching
{
    internal static class OverrideAccess
    {
        public static void MatchPublicBaseMethods(IEnumerable<AssemblyDefinition> assemblies, Action<string> log)
        {
            foreach (MethodDefinition method in assemblies.SelectMany(assembly => assembly.MainModule.GetTypes()).SelectMany(type => type.Methods))
            {
                if (method.IsVirtual && !method.IsNewSlot && !method.IsPublic && OverridesPublicMethod(method))
                {
                    method.IsPublic = true;
                    log($"Made {method.DeclaringType.FullName}::{method.Name} public to match its public base method");
                }
            }
        }

        private static bool OverridesPublicMethod(MethodDefinition method)
        {
            for (TypeReference baseReference = method.DeclaringType.BaseType; baseReference != null;)
            {
                TypeDefinition baseType = baseReference.Resolve();
                if (baseType == null)
                {
                    return false;
                }

                MethodDefinition overridden = baseType.Methods.FirstOrDefault(candidate => candidate.IsVirtual && candidate.Name == method.Name && SameParameters(candidate, method));
                if (overridden != null && overridden.IsPublic)
                {
                    return true;
                }

                if (overridden != null && overridden.IsNewSlot)
                {
                    return false;
                }

                baseReference = baseType.BaseType;
            }

            return false;
        }

        private static bool SameParameters(MethodDefinition baseMethod, MethodDefinition method)
        {
            return baseMethod.Parameters.Count == method.Parameters.Count
                   && baseMethod.Parameters.Zip(method.Parameters, (baseParameter, parameter) =>
                       SameParameterType(baseParameter.ParameterType, parameter.ParameterType)).All(same => same);
        }

        private static bool SameParameterType(TypeReference baseParameterType, TypeReference parameterType)
        {
            if (baseParameterType.IsGenericParameter)
            {
                return true;
            }

            return baseParameterType.IsGenericInstance ? baseParameterType.Name == parameterType.Name : baseParameterType.FullName == parameterType.FullName;
        }
    }
}
