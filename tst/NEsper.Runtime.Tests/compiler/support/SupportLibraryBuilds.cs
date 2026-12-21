using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace com.espertech.esper.runtime.compiler.support
{
    /// <summary>
    /// A library emitted by a test.  Two builds made with the same name and version and different source are
    /// "two builds of one library".  Names are unique per test, so that no build of one test is visible to another.
    /// </summary>
    public sealed class SupportLibrary
    {
        private SupportLibrary(string name, string path)
        {
            Name = name;
            Path = path;
        }

        public string Name { get; }

        public string Path { get; }

        public static string NewName(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N");

        public static SupportLibrary Emit(
            string name,
            string source,
            string version = "1.0.0.0",
            params SupportLibrary[] references)
        {
            // a tree of its own, so that the source may start with using directives
            var versionSource = $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]";
            var platform = ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(System.IO.Path.PathSeparator)
                .Where(_ => System.IO.Path.GetFileName(_).StartsWith("System.", StringComparison.Ordinal) ||
                            System.IO.Path.GetFileName(_) == "netstandard.dll");
            var metadata = platform
                .Concat(new[] {
                    typeof(com.espertech.esper.common.client.EventBean).Assembly.Location,
                    typeof(com.espertech.esper.compat.collections.LinkedHashMap<string, string>).Assembly.Location
                })
                .Concat(references.Select(_ => _.Path))
                .Select(_ => (MetadataReference) MetadataReference.CreateFromFile(_));
            var compilation = CSharpCompilation.Create(
                name,
                new[] { CSharpSyntaxTree.ParseText(versionSource), CSharpSyntaxTree.ParseText(source) },
                metadata,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SupportLibrary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, name + ".dll");
            var result = compilation.Emit(path);
            if (!result.Success) {
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            }

            return new SupportLibrary(name, path);
        }

        /// <summary>Loads the build into the default load context, where it stays for the life of the process.</summary>
        public Assembly LoadInDefaultContext()
        {
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(Path);
        }

        /// <summary>Loads the build into a load context of its own.</summary>
        public SupportLoadContext LoadInOwnContext()
        {
            var context = new AssemblyLoadContext("support-" + Name + "-" + Guid.NewGuid().ToString("N"));
            return new SupportLoadContext(context, context.LoadFromAssemblyPath(Path));
        }
    }

    public sealed class SupportLoadContext
    {
        public SupportLoadContext(AssemblyLoadContext context, Assembly assembly)
        {
            Context = context;
            Assembly = assembly;
        }

        public AssemblyLoadContext Context { get; }

        public Assembly Assembly { get; }
    }

    /// <summary>
    /// What an application does to supply assemblies that default probing cannot find: while this object lives, a
    /// by-name load of a registered name is answered with the registered build.
    /// </summary>
    public sealed class SupportResolvingHook : IDisposable
    {
        private readonly Dictionary<string, Assembly> _assemblies = new Dictionary<string, Assembly>();

        public SupportResolvingHook()
        {
            AssemblyLoadContext.Default.Resolving += OnResolving;
        }

        public void Supply(Assembly assembly)
        {
            _assemblies[assembly.GetName().Name] = assembly;
        }

        public void Dispose()
        {
            AssemblyLoadContext.Default.Resolving -= OnResolving;
        }

        private Assembly OnResolving(AssemblyLoadContext context, AssemblyName name)
        {
            return _assemblies.TryGetValue(name.Name, out var assembly) ? assembly : null;
        }
    }
}
