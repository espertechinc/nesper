using System;
using System.Collections.Generic;
using System.Reflection;

using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.compat.function;

using Microsoft.CodeAnalysis;

namespace com.espertech.esper.common.client.artifact
{
    /// <summary>
    /// The artifact produced by a compilation.
    /// </summary>
    public class DefaultArtifact : ICompileArtifact,
        IRuntimeArtifact
    {
        private Assembly _assembly;

        private readonly ModuleLoadContext _loadContext;

        public DefaultArtifact(CompiledAssembly compiled)
        {
            Compiled = compiled;
        }

        /// <summary>
        /// An artifact whose assembly is loaded into, and held by, the given load context.  The artifact does not
        /// keep the assembly itself, so it does not keep the context alive once its owner disposes it; asking for
        /// the assembly after that fails.
        /// </summary>
        /// <param name="compiled">the compiled assembly</param>
        /// <param name="loadContext">the load context that loads it</param>
        public DefaultArtifact(
            CompiledAssembly compiled,
            ModuleLoadContext loadContext)
        {
            Compiled = compiled;
            _loadContext = loadContext;
        }

        /// <summary>
        /// The compiled assembly (name, image and type names) this artifact is for.
        /// </summary>
        public CompiledAssembly Compiled { get; }

        /// <summary>
        /// A unique identifier for the artifact (within a given repository).
        /// </summary>
        public string Id => Compiled.Name;

        /// <summary>
        /// The byte array of the image for the assembly
        /// </summary>
        public byte[] Image => Compiled.Image;

        /// <summary>
        /// Deploy the artifact within the repository it was created in.
        /// </summary>
        /// <value></value>
        public IRuntimeArtifact Runtime => this;

        /// <summary>
        /// Returns true if the artifact has materialized the assembly.
        /// </summary>
        public bool HasMaterializedAssembly {
            get {
                if (_loadContext != null) {
                    return _loadContext.IsLoaded(Compiled.Name);
                }

                lock (this) {
                    return _assembly != null;
                }
            }
        }

        /// <summary>
        /// The assembly for this image.
        /// </summary>

        public Assembly Assembly {
            get {
                if (_loadContext != null) {
                    return _loadContext.Load(Compiled);
                }

                lock (this) {
                    if (_assembly == null) {
                        _assembly = AssemblySupplier.Invoke();
                    }
                }

                return _assembly;
            }
        }

        public Supplier<Assembly> AssemblySupplier { get; set; }

        /// <summary>
        /// Internal use only
        /// </summary>
        public MetadataReference MetadataReference => Compiled.MetadataReference;

        /// <summary>
        /// The set of unique type names exported by compilation.
        /// </summary>
        public ICollection<Type> ExportedTypes => Assembly.GetExportedTypes();

        public IEnumerable<string> TypeNames => Compiled.TypeNames;

        /// <summary>
        /// Returns true if the artifact contains the given type name.
        /// </summary>
        /// <param name="typeName"></param>
        /// <returns></returns>
        public bool Contains(string typeName)
        {
            return Compiled.Contains(typeName);
        }

        protected bool Equals(DefaultArtifact other)
        {
            return Id == other.Id;
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) {
                return false;
            }

            if (ReferenceEquals(this, obj)) {
                return true;
            }

            if (obj.GetType() != GetType()) {
                return false;
            }

            return Equals((DefaultArtifact)obj);
        }

        public override int GetHashCode()
        {
            return Id != null ? Id.GetHashCode() : 0;
        }
    }
}
