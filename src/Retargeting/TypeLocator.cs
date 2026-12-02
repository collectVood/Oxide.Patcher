using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Oxide.Patcher.Retargeting
{
    internal sealed class TypeLocator
    {
        private const string PreferredCoreAssembly = "System.Runtime";

        private static readonly Regex AssemblyTypePair = new Regex(@"([\w.\-]+)\|([\w.`/<>]+)", RegexOptions.Compiled);

        private static readonly Dictionary<string, string> NamespaceRenames = new Dictionary<string, string>
        {
            ["UnityEngine."] = "Ferrite.",
            ["Unity.Mathematics."] = "Ferrite.Mathematics.",
        };

        private readonly Dictionary<string, List<string>> _assembliesByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        public TypeLocator(string directory)
        {
            foreach (string file in Directory.GetFiles(directory, "*.dll"))
            {
                IndexAssembly(file);
            }
        }

        public string RetargetTypeReferences(string text, Action<string> report)
        {
            return AssemblyTypePair.Replace(text, match =>
            {
                string assemblyName = match.Groups[1].Value;
                string typeName = match.Groups[2].Value;
                if (Defines(assemblyName, typeName))
                {
                    return match.Value;
                }

                foreach (string candidate in CandidateNames(typeName))
                {
                    string definingAssembly = FindDefiningAssembly(candidate);
                    if (definingAssembly != null)
                    {
                        string retargeted = definingAssembly + "|" + candidate;
                        report($"{match.Value} -> {retargeted}");
                        return retargeted;
                    }
                }

                report($"{match.Value} has no definition in the target");
                return match.Value;
            });
        }

        private bool Defines(string assemblyName, string typeName)
        {
            return _assembliesByType.TryGetValue(typeName, out List<string> assemblies) && assemblies.Contains(assemblyName);
        }

        private string FindDefiningAssembly(string typeName)
        {
            if (!_assembliesByType.TryGetValue(typeName, out List<string> assemblies))
            {
                return null;
            }

            return assemblies.Contains(PreferredCoreAssembly) ? PreferredCoreAssembly : assemblies.Count == 1 ? assemblies[0] : null;
        }

        private static IEnumerable<string> CandidateNames(string typeName)
        {
            yield return typeName;
            foreach (KeyValuePair<string, string> rename in NamespaceRenames)
            {
                if (typeName.StartsWith(rename.Key, StringComparison.Ordinal))
                {
                    yield return rename.Value + typeName.Substring(rename.Key.Length);
                }
            }
        }

        private void IndexAssembly(string file)
        {
            try
            {
                ModuleDefinition module = ModuleDefinition.ReadModule(file, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
                string assemblyName = Path.GetFileNameWithoutExtension(file);
                foreach (TypeDefinition type in module.GetTypes())
                {
                    if (!_assembliesByType.TryGetValue(type.FullName, out List<string> assemblies))
                    {
                        assemblies = new List<string>();
                        _assembliesByType[type.FullName] = assemblies;
                    }

                    assemblies.Add(assemblyName);
                }
            }
            catch (BadImageFormatException)
            {
            }
        }
    }
}
