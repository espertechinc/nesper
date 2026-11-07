using System;

using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.client.util
{
    /// <summary>
    /// Resolves types for one owner of compiled assemblies (a deployment, a fire-and-forget query, a compile or a
    /// path-cache entry): the types its load context's assemblies export, and through its parent resolver
    /// everything else.
    /// </summary>
    public class ArtifactTypeResolver : TypeResolver
    {
        private readonly TypeResolver _parent;
        private readonly ModuleLoadContext _loadContext;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="loadContext">Load context whose assemblies are relevant (and exposed) for this classLoader scope</param>
        /// <param name="parent">The parent classLoader scope</param>
        public ArtifactTypeResolver(
            ModuleLoadContext loadContext,
            TypeResolver parent)
        {
            _parent = parent;
            _loadContext = loadContext;
        }

        public virtual Type ResolveType(
            string typeName,
            bool resolve)
        {
            typeName = typeName.Replace('$', '+');

            // A user-supplied parent (for example a deployment type resolver option) is consulted first, as with
            // parent-first class loading.  The runtime's own parent chain is consulted last: it is shared by every
            // deployment of the runtime, so a same-named class there must not shadow this scope's own copy.
            var isRuntimeParent = _parent is ParentTypeResolver || _parent is ArtifactTypeResolver;
            if (!isRuntimeParent) {
                var parentType = _parent.ResolveType(typeName, false);
                if (parentType != null) {
                    return parentType;
                }
            }

            // Types from this scope's own assemblies are resolved here, loading the assembly into this scope's load
            // context if needed.
            var ownType = _loadContext.FindType(typeName);
            if (ownType != null || !isRuntimeParent) {
                return ownType;
            }

            return _parent.ResolveType(typeName, false);
        }
    }
}
