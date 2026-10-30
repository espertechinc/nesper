using System;
using System.Linq;

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.client.util
{
    public class ArtifactTypeResolver : TypeResolver
    {
        private readonly TypeResolver _parent;

        /// <summary>
        /// Artifacts that are relevant (and exposed) for this scope.
        /// </summary>
        private readonly IArtifactRepository _artifactRepository;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="artifactRepository">Repository of artifacts that are relevant (and exposed) for this classLoader scope</param>
        /// <param name="parent">The parent classLoader scope</param>
        public ArtifactTypeResolver(
            IArtifactRepository artifactRepository,
            TypeResolver parent)
        {
            _parent = parent;
            _artifactRepository = artifactRepository;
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

            // Types from this scope's own artifacts are resolved here, materializing the assembly into this scope's
            // load context if needed.
            var artifacts = _artifactRepository.Artifacts
                .OfType<IRuntimeArtifact>()
                .Where(_ => _.Contains(typeName))
                .ToList();

            // prefer an assembly that is already materialized
            var ownType = artifacts
                .Where(_ => _.HasMaterializedAssembly)
                .Concat(artifacts.Where(_ => !_.HasMaterializedAssembly))
                .Select(_ => _.Assembly.GetType(typeName, false, false))
                .FirstOrDefault(_ => _ != null);
            if (ownType != null || !isRuntimeParent) {
                return ownType;
            }

            return _parent.ResolveType(typeName, false);
        }
    }
}