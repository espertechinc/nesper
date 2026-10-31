using System;
using System.Linq;

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.client.util
{
    public class ArtifactTypeResolver : TypeResolver
    {
        private readonly TypeResolver _parent;

        /// <summary>
        /// Finds a type exported by this scope's own assemblies, or returns null.
        /// </summary>
        private readonly Func<string, Type> _findOwnType;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="artifactRepository">Repository of artifacts that are relevant (and exposed) for this classLoader scope</param>
        /// <param name="parent">The parent classLoader scope</param>
        public ArtifactTypeResolver(
            IArtifactRepository artifactRepository,
            TypeResolver parent)
            : this(typeName => FindType(artifactRepository, typeName), parent)
        {
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="loadContext">Load context whose assemblies are relevant (and exposed) for this classLoader scope</param>
        /// <param name="parent">The parent classLoader scope</param>
        public ArtifactTypeResolver(
            ModuleLoadContext loadContext,
            TypeResolver parent)
            : this(loadContext.FindType, parent)
        {
        }

        private ArtifactTypeResolver(
            Func<string, Type> findOwnType,
            TypeResolver parent)
        {
            _parent = parent;
            _findOwnType = findOwnType;
        }

        public virtual Type ResolveType(
            string typeName,
            bool resolve)
        {
            typeName = typeName.Replace('$', '+');

            // A user-supplied parent (for example a deployment type resolver option) is consulted first, as with
            // parent-first class loading.  The runtime's own parent chain is not: it ends in the default repository,
            // which holds a copy of every compiled artifact and would load this scope's assemblies into its own load
            // context, which is never unloaded, and give this scope a different Type than its own assemblies bind to.
            var isRuntimeParent = _parent is ParentTypeResolver || _parent is ArtifactTypeResolver;
            if (!isRuntimeParent) {
                var parentType = _parent.ResolveType(typeName, false);
                if (parentType != null) {
                    return parentType;
                }
            }

            // Types from this scope's own assemblies are resolved here, loading the assembly into this scope's load
            // context if needed.
            var ownType = _findOwnType.Invoke(typeName);
            if (ownType != null || !isRuntimeParent) {
                return ownType;
            }

            return _parent.ResolveType(typeName, false);
        }

        private static Type FindType(
            IArtifactRepository artifactRepository,
            string typeName)
        {
            var artifacts = artifactRepository.Artifacts
                .OfType<IRuntimeArtifact>()
                .Where(_ => _.Contains(typeName))
                .ToList();

            // prefer an assembly that is already materialized
            return artifacts
                .Where(_ => _.HasMaterializedAssembly)
                .Concat(artifacts.Where(_ => !_.HasMaterializedAssembly))
                .Select(_ => _.Assembly.GetType(typeName, false, false))
                .FirstOrDefault(_ => _ != null);
        }
    }
}
