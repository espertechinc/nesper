using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using com.espertech.esper.compat;

#if NETCOREAPP3_0_OR_GREATER
#endif

using com.espertech.esper.compat.logging;

namespace com.espertech.esper.common.client.artifact
{
    public class DefaultArtifactRepositoryManager : IArtifactRepositoryManager,
        IDisposable
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private readonly IDictionary<string, IArtifactRepository> _repositoryTable;
        private readonly TypeResolver _parentTypeResolver;
        private readonly AssemblyResolver _assemblyResolver;

#if NETCOREAPP3_0_OR_GREATER
        public DefaultArtifactRepositoryManager(
            TypeResolver parentTypeResolver,
            AssemblyResolver assemblyResolver)
#else
        public DefaultArtifactRepositoryManager(TypeResolver parentTypeResolver)
#endif
        {
            _parentTypeResolver = parentTypeResolver;
            _assemblyResolver = assemblyResolver;
            _repositoryTable = new Dictionary<string, IArtifactRepository>();

#if NETCOREAPP3_0_OR_GREATER
            // fire-and-forget queries run from the default repository and may reference deployed assemblies
            DefaultRepository = new ArtifactRepositoryAssemblyLoadContext(
                _parentTypeResolver,
                ResolveSharedAssembly);
#else
            DefaultRepository = new ArtifactRepositoryAppDomain(AppDomain.CurrentDomain);
#endif
        }

        /// <summary>
        /// Clean up and dispose of the repository manager
        /// </summary>
        public void Dispose()
        {
            List<IArtifactRepository> repositories;
            lock (_repositoryTable) {
                // Copy the repositories into a temporary list
                repositories = _repositoryTable.Values.ToList();
                // Clear the repositories table to avoid lingering references
                _repositoryTable.Clear();
            }

            Log.Info($"Dispose(): cleaning up {repositories.Count} repositories");
            // Dispose of all repositories that were created by this manager, then the default repository
            foreach (var repository in repositories) {
                repository.Dispose();
            }

            DefaultRepository.Dispose();
        }

        /// <summary>
        /// Resolves an assembly that a deployment references but does not contain itself, such as one from a module
        /// it depends on through the path.  An assembly another deployment has already loaded is preferred, so that
        /// both deployments bind to the same types; then any deployment that holds it; then the default repository.
        /// </summary>
        private Assembly ResolveSharedAssembly(AssemblyName assemblyName)
        {
            var artifactId = assemblyName.Name;

            List<IArtifactRepository> repositories;
            lock (_repositoryTable) {
                repositories = _repositoryTable.Values.ToList();
            }

            var candidates = repositories
                .Select(_ => _.Resolve(artifactId))
                .Where(_ => _ != null)
                .ToList();
            var artifact =
                candidates.FirstOrDefault(_ => _.HasMaterializedAssembly) ??
                candidates.FirstOrDefault() ??
                DefaultRepository.Resolve(artifactId);

            return artifact?.Assembly ?? _assemblyResolver?.Invoke(assemblyName);
        }

        /// <summary>
        /// The default artifact repository
        /// </summary>
        public IArtifactRepository DefaultRepository { get; }

        /// <summary>
        /// Returns a named repository (based on deployment)
        /// </summary>
        /// <param name="deploymentId"></param>
        /// <param name="createIfMissing"></param>
        public IArtifactRepository GetArtifactRepository(
            string deploymentId,
            bool createIfMissing)
        {
            lock (_repositoryTable) {
                if (!_repositoryTable.TryGetValue(deploymentId, out var artifactRepository) && createIfMissing) {
                    artifactRepository = CreateArtifactRepository(deploymentId);
                    _repositoryTable[deploymentId] = artifactRepository;
                }

                return artifactRepository;
            }
        }

        public IArtifactRepository CreateArtifactRepository(string name)
        {
#if NETCOREAPP3_0_OR_GREATER
            return new ArtifactRepositoryAssemblyLoadContext(
                name,
                _parentTypeResolver,
                ResolveSharedAssembly);
#else
            return new ArtifactRepositoryAppDomain(AppDomain.CurrentDomain);
#endif
        }

        public void RemoveArtifactRepository(string deploymentId)
        {
            lock (_repositoryTable) {
                if (_repositoryTable.TryGetValue(deploymentId, out var artifactRepository)) {
                    _repositoryTable.Remove(deploymentId);
                    artifactRepository.Dispose();
                }
            }
        }
    }
}